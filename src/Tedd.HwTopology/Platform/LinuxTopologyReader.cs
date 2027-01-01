using System.Globalization;

namespace Tedd.HwTopology.Platform;

/// <summary>Reads the topology from Linux sysfs (<c>/sys/devices/system/cpu</c> and <c>/sys/devices/system/node</c>).</summary>
/// <remarks>
/// The reader uses the kernel list of online CPUs, not <c>Environment.ProcessorCount</c>. CPU ids can be sparse, and a
/// container can see fewer CPUs than the machine has.
/// </remarks>
internal static class LinuxTopologyReader
{
    private const string CpuRoot = "/sys/devices/system/cpu";
    private const string NodeRoot = "/sys/devices/system/node";

    internal static TopologyDescription? Read(SysFs fs)
    {
        CpuSet online = ReadCpuList(fs, $"{CpuRoot}/online");
        if (online.IsEmpty)
        {
            var builder = new CpuSet.Builder();
            foreach (string name in fs.ListDirectories(CpuRoot))
            {
                if (TryParseSuffix(name, "cpu", out int cpu)) builder.Add(cpu);
            }
            online = builder.ToCpuSet();
        }
        if (online.IsEmpty) return null;

        var description = new TopologyDescription { Source = "linux-sysfs" };

        // ---- Hybrid detection: cpu_capacity (Arm, some x86 kernels), then the Intel hybrid PMU lists.
        var capacities = new Dictionary<int, int>();
        foreach (int cpu in online)
        {
            if (fs.ReadInt($"{CpuRoot}/cpu{cpu}/cpu_capacity") is int capacity and > 0) capacities[cpu] = capacity;
        }
        int[] capacityRanks = [.. capacities.Values.Distinct().Order()];
        CpuSet intelPerformance = ReadCpuList(fs, "/sys/devices/cpu_core/cpus");
        CpuSet intelEfficiency = ReadCpuList(fs, "/sys/devices/cpu_atom/cpus");
        bool useIntelLists = capacityRanks.Length <= 1 && !intelPerformance.IsEmpty && !intelEfficiency.IsEmpty;

        byte EfficiencyClassOf(int cpu)
        {
            if (capacityRanks.Length > 1 && capacities.TryGetValue(cpu, out int capacity))
            {
                return (byte)Math.Min(255, Array.IndexOf(capacityRanks, capacity));
            }
            return useIntelLists && intelPerformance.Contains(cpu) ? (byte)1 : (byte)0;
        }

        // ---- Cores and caches.
        var seenCores = CpuSet.Empty;
        var cacheCoverage = new CpuSet[12];
        foreach (int cpu in online)
        {
            string cpuDir = $"{CpuRoot}/cpu{cpu}";
            if (!seenCores.Contains(cpu))
            {
                CpuSet siblings = ReadCpuList(fs, $"{cpuDir}/topology/thread_siblings_list");
                if (siblings.IsEmpty) siblings = ReadCpuList(fs, $"{cpuDir}/topology/core_cpus_list");
                siblings &= online;
                if (!siblings.Contains(cpu)) siblings |= CpuSet.FromIndices(cpu);
                seenCores |= siblings;
                int package = Math.Max(0, fs.ReadInt($"{cpuDir}/topology/physical_package_id") ?? 0);
                description.AddCore(siblings, package, EfficiencyClassOf(siblings.Lowest));
            }

            for (int index = 0; index < cacheCoverage.Length; index++)
            {
                // All processors that share a cache report the same index directory. Read it one time only.
                if (cacheCoverage[index].Contains(cpu)) continue;
                string cacheDir = $"{cpuDir}/cache/index{index}";
                if (fs.ReadInt($"{cacheDir}/level") is not int level) break;

                CpuSet shared = ReadCpuList(fs, $"{cacheDir}/shared_cpu_list") & online;
                if (!shared.Contains(cpu)) shared |= CpuSet.FromIndices(cpu);
                cacheCoverage[index] |= shared;
                CacheType type = fs.ReadText($"{cacheDir}/type") switch
                {
                    "Data" => CacheType.Data,
                    "Instruction" => CacheType.Instruction,
                    _ => CacheType.Unified,
                };
                description.AddCache(
                    level,
                    type,
                    ParseSize(fs.ReadText($"{cacheDir}/size")),
                    fs.ReadInt($"{cacheDir}/coherency_line_size") ?? 0,
                    shared,
                    fs.ReadInt($"{cacheDir}/ways_of_associativity") ?? 0);
            }
        }

        // ---- NUMA nodes.
        var nodeIds = new List<int>();
        foreach (string name in fs.ListDirectories(NodeRoot))
        {
            if (TryParseSuffix(name, "node", out int id)) nodeIds.Add(id);
        }
        nodeIds.Sort();
        foreach (int id in nodeIds)
        {
            string nodeDir = $"{NodeRoot}/node{id}";
            CpuSet processors = ReadCpuList(fs, $"{nodeDir}/cpulist") & online;
            description.AddNumaNode(id, processors, ParseMemTotal(fs.ReadText($"{nodeDir}/meminfo")), ParseDistances(fs.ReadText($"{nodeDir}/distance")));
        }

        return description;
    }

    private static CpuSet ReadCpuList(SysFs fs, string path) =>
        fs.ReadText(path) is { Length: > 0 } text ? CpuSet.Parse(text) : CpuSet.Empty;

    private static bool TryParseSuffix(string name, string prefix, out int value)
    {
        value = 0;
        return name.Length > prefix.Length
            && name.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Parses a sysfs cache size such as <c>32768K</c> or <c>1M</c> to bytes.</summary>
    internal static long ParseSize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        long multiplier = char.ToUpperInvariant(text[^1]) switch
        {
            'K' => 1024L,
            'M' => 1024L * 1024,
            'G' => 1024L * 1024 * 1024,
            _ => 1L,
        };
        ReadOnlySpan<char> number = multiplier == 1 ? text : text.AsSpan(0, text.Length - 1);
        return long.TryParse(number.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value * multiplier : 0;
    }

    /// <summary>Gets <c>MemTotal</c> in bytes from a node <c>meminfo</c> file.</summary>
    internal static long ParseMemTotal(string? meminfo) => ParseMemInfo(meminfo, "MemTotal:");

    /// <summary>Gets one value in bytes from a node <c>meminfo</c> file. The key includes the colon.</summary>
    internal static long ParseMemInfo(string? meminfo, string key)
    {
        if (meminfo is null) return 0;
        foreach (ReadOnlySpan<char> line in meminfo.AsSpan().EnumerateLines())
        {
            int at = line.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) continue;
            ReadOnlySpan<char> rest = line[(at + key.Length)..].Trim();
            int space = rest.IndexOf(' ');
            ReadOnlySpan<char> number = space < 0 ? rest : rest[..space];
            return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long kib) ? kib * 1024 : 0;
        }
        return 0;
    }

    private static int[] ParseDistances(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out result[i])) return [];
        }
        return result;
    }
}
