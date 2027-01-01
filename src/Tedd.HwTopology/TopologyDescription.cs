namespace Tedd.HwTopology;

/// <summary>
/// A raw, mutable description of a machine. The OS readers fill it, and <see cref="HardwareTopology.Create"/> makes an
/// immutable <see cref="HardwareTopology"/> from it.
/// </summary>
/// <remarks>
/// Use this type in unit tests to make a deterministic topology (for example a dual-CCD X3D CPU or an Intel hybrid CPU)
/// and to test placement code without that hardware.
/// </remarks>
public sealed class TopologyDescription
{
    internal readonly List<(CpuSet Processors, int PackageId, byte EfficiencyClass)> Cores = [];
    internal readonly List<CacheDescriptor> Caches = [];
    internal readonly List<(int Id, CpuSet Processors, long TotalMemoryBytes, int[] Distances)> Nodes = [];

    /// <summary>True when the OS topology query was not available and the description is an estimate.</summary>
    public bool IsFallback { get; set; }

    /// <summary>A short name of the data source, for example <c>windows</c>, <c>linux-sysfs</c> or <c>fallback</c>.</summary>
    public string Source { get; set; } = "custom";

    /// <summary>The CPU vendor. It is used for vendor-specific derived facts such as the Infinity Fabric boundary.</summary>
    public CpuVendor Vendor { get; set; } = CpuVendor.Unknown;

    /// <summary>Adds one physical core with its hardware threads.</summary>
    /// <param name="processors">Global logical processor indices of the core.</param>
    /// <param name="packageId">Physical package (socket) id.</param>
    /// <param name="efficiencyClass">Relative performance class. A higher value is a faster core.</param>
    public TopologyDescription AddCore(CpuSet processors, int packageId = 0, byte efficiencyClass = 0)
    {
        if (!processors.IsEmpty) Cores.Add((processors, packageId, efficiencyClass));
        return this;
    }

    /// <summary>Adds one cache instance.</summary>
    public TopologyDescription AddCache(int level, CacheType type, long sizeBytes, int lineSizeBytes, CpuSet sharedBy, int associativity = 0)
    {
        if (!sharedBy.IsEmpty) Caches.Add(new CacheDescriptor(level, type, sizeBytes, lineSizeBytes, associativity, sharedBy));
        return this;
    }

    /// <summary>Adds one NUMA node.</summary>
    /// <param name="id">The OS node number.</param>
    /// <param name="processors">The logical processors of the node.</param>
    /// <param name="totalMemoryBytes">Total memory of the node, or 0 when unknown.</param>
    /// <param name="distances">Distances to all nodes in the sequence of ascending node id, or null.</param>
    public TopologyDescription AddNumaNode(int id, CpuSet processors, long totalMemoryBytes = 0, int[]? distances = null)
    {
        Nodes.Add((id, processors, totalMemoryBytes, distances ?? []));
        return this;
    }

    /// <summary>
    /// Adds <paramref name="coreCount"/> cores with <paramref name="threadsPerCore"/> consecutive hardware threads each,
    /// from <paramref name="firstProcessor"/>. Returns the set of all added processors.
    /// </summary>
    public CpuSet AddCores(int firstProcessor, int coreCount, int threadsPerCore = 1, int packageId = 0, byte efficiencyClass = 0)
    {
        var all = new CpuSet.Builder();
        for (int c = 0; c < coreCount; c++)
        {
            CpuSet core = CpuSet.FromRange(firstProcessor + c * threadsPerCore, threadsPerCore);
            AddCore(core, packageId, efficiencyClass);
            all.Add(core);
        }
        return all.ToCpuSet();
    }

    /// <summary>Makes the estimate that is used when no OS topology source is available: one core for each processor, no cache data.</summary>
    public static TopologyDescription CreateFallback(int logicalProcessorCount)
    {
        var description = new TopologyDescription { IsFallback = true, Source = "fallback" };
        description.AddCores(0, Math.Max(1, logicalProcessorCount));
        return description;
    }
}
