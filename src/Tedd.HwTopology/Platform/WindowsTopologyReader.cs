using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Tedd.HwTopology.Platform;

/// <summary>
/// Reads the topology from <c>GetLogicalProcessorInformationEx</c>. The parser takes a byte buffer, thus tests can
/// supply a buffer for hardware that is not available.
/// </summary>
internal static unsafe class WindowsTopologyReader
{
    [SupportedOSPlatform("windows")]
    internal static TopologyDescription? Read()
    {
        byte[]? all = Query(NativeMethods.RelationAll);
        if (all is null) return null;
        // RelationNumaNodeEx gives the full group list of each node (Windows 11 / Server 2022). Older systems refuse it.
        byte[]? numaEx = Query(NativeMethods.RelationNumaNodeEx);
        TopologyDescription description = Parse(all, numaEx, nint.Size);
        if (description.Cores.Count == 0) return null;

        if (description.Nodes.Count == 1)
        {
            // Windows has no per-node total. With one node, the node total is the machine total.
            var node = description.Nodes[0];
            description.Nodes[0] = (node.Id, node.Processors, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, node.Distances);
        }
        return description;
    }

    [SupportedOSPlatform("windows")]
    private static byte[]? Query(int relationship)
    {
        uint length = 0;
        NativeMethods.GetLogicalProcessorInformationEx(relationship, null, ref length);
        if (Marshal.GetLastPInvokeError() != NativeMethods.ErrorInsufficientBuffer || length == 0 || length > 64 * 1024 * 1024)
        {
            return null;
        }

        // The necessary size can increase between the two calls (CPU hot-add). Try again a small number of times.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            byte[] buffer = new byte[length];
            fixed (byte* ptr = buffer)
            {
                if (NativeMethods.GetLogicalProcessorInformationEx(relationship, ptr, ref length))
                {
                    return length < buffer.Length ? buffer.AsSpan(0, (int)length).ToArray() : buffer;
                }
            }
            if (Marshal.GetLastPInvokeError() != NativeMethods.ErrorInsufficientBuffer) return null;
        }
        return null;
    }

    /// <summary>Parses <c>SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX</c> records.</summary>
    /// <param name="all">The <c>RelationAll</c> buffer.</param>
    /// <param name="numaEx">The <c>RelationNumaNodeEx</c> buffer, or null. When it has nodes, they replace the nodes of <paramref name="all"/>.</param>
    /// <param name="pointerSize">4 or 8. It sets the size of <c>KAFFINITY</c>.</param>
    internal static TopologyDescription Parse(ReadOnlySpan<byte> all, ReadOnlySpan<byte> numaEx, int pointerSize)
    {
        var description = new TopologyDescription { Source = "windows" };
        var cores = new List<(CpuSet Processors, byte EfficiencyClass)>();
        var packages = new List<CpuSet>();
        var nodes = new List<(int Id, CpuSet Processors)>();
        int groupAffinitySize = pointerSize + 8;

        ParseRecords(all, groupAffinitySize, pointerSize, description, cores, packages, nodes);
        if (!numaEx.IsEmpty)
        {
            var fullNodes = new List<(int Id, CpuSet Processors)>();
            ParseRecords(numaEx, groupAffinitySize, pointerSize, null, null, null, fullNodes);
            if (fullNodes.Count > 0) nodes = fullNodes;
        }

        foreach (var core in cores)
        {
            int package = packages.FindIndex(p => p.Overlaps(core.Processors));
            description.AddCore(core.Processors, Math.Max(0, package), core.EfficiencyClass);
        }

        // One node can be given in more than one record. Merge the records by node id.
        foreach (var group in nodes.GroupBy(static n => n.Id).OrderBy(static g => g.Key))
        {
            CpuSet processors = CpuSet.Empty;
            foreach (var node in group) processors |= node.Processors;
            description.AddNumaNode(group.Key, processors);
        }
        return description;
    }

    private static void ParseRecords(
        ReadOnlySpan<byte> buffer,
        int groupAffinitySize,
        int pointerSize,
        TopologyDescription? description,
        List<(CpuSet Processors, byte EfficiencyClass)>? cores,
        List<CpuSet>? packages,
        List<(int Id, CpuSet Processors)> nodes)
    {
        int offset = 0;
        while (offset + 8 <= buffer.Length)
        {
            int relationship = BinaryPrimitives.ReadInt32LittleEndian(buffer[offset..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(buffer[(offset + 4)..]);
            if (size < 8 || offset + size > buffer.Length) break;
            ReadOnlySpan<byte> record = buffer.Slice(offset, size);
            offset += size;

            switch (relationship)
            {
                // PROCESSOR_RELATIONSHIP: +8 Flags, +9 EfficiencyClass, +10 Reserved[20], +30 GroupCount, +32 GROUP_AFFINITY[]
                case NativeMethods.RelationProcessorCore when cores is not null && size >= 32:
                    {
                        CpuSet set = ReadGroupMasks(record, 30, 32, groupAffinitySize, pointerSize);
                        if (!set.IsEmpty) cores.Add((set, record[9]));
                        break;
                    }
                case NativeMethods.RelationProcessorPackage when packages is not null && size >= 32:
                    {
                        CpuSet set = ReadGroupMasks(record, 30, 32, groupAffinitySize, pointerSize);
                        if (!set.IsEmpty) packages.Add(set);
                        break;
                    }
                // CACHE_RELATIONSHIP: +8 Level, +9 Associativity, +10 LineSize, +12 CacheSize, +16 Type, +20 Reserved[18],
                // +38 GroupCount (0 on older Windows 10 = one mask), +40 GROUP_AFFINITY[]
                case NativeMethods.RelationCache when description is not null && size >= 40:
                    {
                        CpuSet set = ReadGroupMasks(record, 38, 40, groupAffinitySize, pointerSize);
                        int type = BinaryPrimitives.ReadInt32LittleEndian(record[16..]);
                        description.AddCache(
                            level: record[8],
                            type: (uint)type <= 3 ? (CacheType)type : CacheType.Unified,
                            sizeBytes: BinaryPrimitives.ReadUInt32LittleEndian(record[12..]),
                            lineSizeBytes: BinaryPrimitives.ReadUInt16LittleEndian(record[10..]),
                            sharedBy: set,
                            associativity: record[9]);
                        break;
                    }
                // NUMA_NODE_RELATIONSHIP: +8 NodeNumber, +12 Reserved[18], +30 GroupCount (0 = one mask), +32 GROUP_AFFINITY[]
                case NativeMethods.RelationNumaNode or NativeMethods.RelationNumaNodeEx when size >= 32:
                    {
                        CpuSet set = ReadGroupMasks(record, 30, 32, groupAffinitySize, pointerSize);
                        nodes.Add((BinaryPrimitives.ReadInt32LittleEndian(record[8..]), set));
                        break;
                    }
            }
        }
    }

    private static CpuSet ReadGroupMasks(ReadOnlySpan<byte> record, int countOffset, int firstOffset, int groupAffinitySize, int pointerSize)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(record[countOffset..]);
        if (count == 0) count = 1;
        var builder = new CpuSet.Builder();
        for (int i = 0; i < count; i++)
        {
            int at = firstOffset + i * groupAffinitySize;
            if (at + groupAffinitySize > record.Length) break;
            ulong mask = pointerSize == 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(record[at..])
                : BinaryPrimitives.ReadUInt32LittleEndian(record[at..]);
            int group = BinaryPrimitives.ReadUInt16LittleEndian(record[(at + pointerSize)..]);
            builder.Add(CpuSet.FromGroupMask(group, mask));
        }
        return builder.ToCpuSet();
    }
}
