using System.Buffers.Binary;
using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology.Tests;

/// <summary>Makes SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX buffers for machines that are not available to the test host.</summary>
internal sealed class WindowsBufferBuilder(int pointerSize = 8)
{
    private readonly MemoryStream _stream = new();
    private int GroupAffinitySize => pointerSize + 8;

    public byte[] ToArray() => _stream.ToArray();

    public WindowsBufferBuilder Core(byte efficiencyClass, params (int Group, ulong Mask)[] masks) =>
        Processor(0, efficiencyClass, masks);

    public WindowsBufferBuilder Package(params (int Group, ulong Mask)[] masks) => Processor(3, 0, masks);

    private WindowsBufferBuilder Processor(int relationship, byte efficiencyClass, (int Group, ulong Mask)[] masks)
    {
        byte[] record = new byte[32 + masks.Length * GroupAffinitySize];
        Header(record, relationship);
        record[8] = (byte)(masks.Length == 1 && ulong.PopCount(masks[0].Mask) > 1 ? 1 : 0);
        record[9] = efficiencyClass;
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(30), (ushort)masks.Length);
        WriteMasks(record, 32, masks);
        _stream.Write(record);
        return this;
    }

    public WindowsBufferBuilder Cache(int level, int type, uint sizeBytes, ushort lineSize, (int Group, ulong Mask) mask, bool legacyZeroGroupCount = false)
    {
        byte[] record = new byte[40 + GroupAffinitySize];
        Header(record, 2);
        record[8] = (byte)level;
        record[9] = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(10), lineSize);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(12), sizeBytes);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(16), type);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(38), (ushort)(legacyZeroGroupCount ? 0 : 1));
        WriteMasks(record, 40, [mask]);
        _stream.Write(record);
        return this;
    }

    public WindowsBufferBuilder Numa(int node, params (int Group, ulong Mask)[] masks)
    {
        byte[] record = new byte[32 + masks.Length * GroupAffinitySize];
        Header(record, 1);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(8), node);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(30), (ushort)masks.Length);
        WriteMasks(record, 32, masks);
        _stream.Write(record);
        return this;
    }

    /// <summary>Adds cores with consecutive hardware threads in one group.</summary>
    public WindowsBufferBuilder Cores(int group, int firstBit, int coreCount, int threadsPerCore, byte efficiencyClass = 0)
    {
        for (int c = 0; c < coreCount; c++)
        {
            ulong mask = ((1UL << threadsPerCore) - 1) << (firstBit + c * threadsPerCore);
            Core(efficiencyClass, (group, mask));
        }
        return this;
    }

    private static void Header(byte[] record, int relationship)
    {
        BinaryPrimitives.WriteInt32LittleEndian(record, relationship);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), record.Length);
    }

    private void WriteMasks(byte[] record, int offset, (int Group, ulong Mask)[] masks)
    {
        for (int i = 0; i < masks.Length; i++)
        {
            Span<byte> at = record.AsSpan(offset + i * GroupAffinitySize);
            if (pointerSize == 8) BinaryPrimitives.WriteUInt64LittleEndian(at, masks[i].Mask);
            else BinaryPrimitives.WriteUInt32LittleEndian(at, (uint)masks[i].Mask);
            BinaryPrimitives.WriteUInt16LittleEndian(at[pointerSize..], (ushort)masks[i].Group);
        }
    }
}

internal static class Machines
{
    public static ulong Bits(int first, int count) => count == 64 ? ulong.MaxValue : ((1UL << count) - 1) << first;

    /// <summary>AMD Ryzen 9 7950X3D: 2 CCDs of 8 cores / 16 threads. CCD0 has 96 MiB L3, CCD1 has 32 MiB.</summary>
    public static HardwareTopology DualCcdX3D()
    {
        var b = new WindowsBufferBuilder().Cores(0, 0, 16, 2).Package((0, Bits(0, 32)));
        for (int c = 0; c < 16; c++)
        {
            b.Cache(1, 2, 32 * 1024, 64, (0, Bits(c * 2, 2)));
            b.Cache(2, 0, 1024 * 1024, 64, (0, Bits(c * 2, 2)));
        }
        b.Cache(3, 0, 96 * 1024 * 1024, 64, (0, Bits(0, 16)));
        b.Cache(3, 0, 32 * 1024 * 1024, 64, (0, Bits(16, 16)));
        b.Numa(0, (0, Bits(0, 32)));
        TopologyDescription d = WindowsTopologyReader.Parse(b.ToArray(), default, 8);
        d.Vendor = CpuVendor.Amd;
        return HardwareTopology.Create(d);
    }

    /// <summary>Intel Core i9-13900K: 8 P-cores with SMT (CPUs 0-15), 16 E-cores (CPUs 16-31), one 36 MiB L3.</summary>
    public static HardwareTopology IntelHybrid()
    {
        var b = new WindowsBufferBuilder().Cores(0, 0, 8, 2, efficiencyClass: 1).Cores(0, 16, 16, 1, efficiencyClass: 0)
            .Package((0, Bits(0, 32)))
            .Cache(3, 0, 36 * 1024 * 1024, 64, (0, Bits(0, 32)), legacyZeroGroupCount: true)
            .Numa(0, (0, Bits(0, 32)));
        TopologyDescription d = WindowsTopologyReader.Parse(b.ToArray(), default, 8);
        d.Vendor = CpuVendor.Intel;
        return HardwareTopology.Create(d);
    }

    /// <summary>Two sockets of 32 cores / 64 threads. Each socket is one processor group, one NUMA node and one L3 domain.</summary>
    public static HardwareTopology TwoGroupServer()
    {
        var b = new WindowsBufferBuilder();
        for (int g = 0; g < 2; g++)
        {
            b.Cores(g, 0, 32, 2).Package((g, ulong.MaxValue)).Cache(3, 0, 64 * 1024 * 1024, 64, (g, ulong.MaxValue)).Numa(g, (g, ulong.MaxValue));
        }
        TopologyDescription d = WindowsTopologyReader.Parse(b.ToArray(), default, 8);
        d.Vendor = CpuVendor.Intel;
        return HardwareTopology.Create(d);
    }

    /// <summary>A Linux sysfs tree. Each core is a set of CPU ids; caches and nodes are optional.</summary>
    public static InMemorySysFs Linux(string online, IEnumerable<int[]> cores, Func<int, int>? packageOf = null,
        Func<int, (string List, string Size)?>? l3Of = null)
    {
        var fs = new InMemorySysFs().Add("/sys/devices/system/cpu/online", online);
        foreach (int[] core in cores)
        {
            string siblings = CpuSet.FromIndices(core).ToString();
            foreach (int cpu in core)
            {
                string dir = $"/sys/devices/system/cpu/cpu{cpu}";
                fs.Add($"{dir}/topology/thread_siblings_list", siblings);
                fs.Add($"{dir}/topology/physical_package_id", (packageOf?.Invoke(cpu) ?? 0).ToString());
                fs.Add($"{dir}/cache/index0/level", "1").Add($"{dir}/cache/index0/type", "Data").Add($"{dir}/cache/index0/size", "48K")
                    .Add($"{dir}/cache/index0/coherency_line_size", "64").Add($"{dir}/cache/index0/shared_cpu_list", siblings);
                fs.Add($"{dir}/cache/index1/level", "1").Add($"{dir}/cache/index1/type", "Instruction").Add($"{dir}/cache/index1/size", "32K")
                    .Add($"{dir}/cache/index1/coherency_line_size", "64").Add($"{dir}/cache/index1/shared_cpu_list", siblings);
                fs.Add($"{dir}/cache/index2/level", "2").Add($"{dir}/cache/index2/type", "Unified").Add($"{dir}/cache/index2/size", "2048K")
                    .Add($"{dir}/cache/index2/coherency_line_size", "64").Add($"{dir}/cache/index2/shared_cpu_list", siblings);
                if (l3Of?.Invoke(cpu) is { } l3)
                {
                    fs.Add($"{dir}/cache/index3/level", "3").Add($"{dir}/cache/index3/type", "Unified").Add($"{dir}/cache/index3/size", l3.Size)
                        .Add($"{dir}/cache/index3/coherency_line_size", "64").Add($"{dir}/cache/index3/shared_cpu_list", l3.List);
                }
            }
        }
        return fs;
    }
}
