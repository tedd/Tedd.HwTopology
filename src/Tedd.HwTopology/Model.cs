namespace Tedd.HwTopology;

/// <summary>The type of a processor cache.</summary>
public enum CacheType
{
    /// <summary>One cache for data and instructions.</summary>
    Unified = 0,
    /// <summary>Instruction cache.</summary>
    Instruction = 1,
    /// <summary>Data cache.</summary>
    Data = 2,
    /// <summary>Trace cache.</summary>
    Trace = 3,
}

/// <summary>One logical processor (hardware thread).</summary>
/// <param name="Index">Global index: <c>group * 64 + number</c> on Windows, the kernel CPU id on Linux.</param>
/// <param name="CoreIndex">Index into <see cref="HardwareTopology.Cores"/>.</param>
/// <param name="PackageIndex">Zero-based physical package (socket) index.</param>
/// <param name="NumaNodeIndex">Index into <see cref="HardwareTopology.NumaNodes"/>.</param>
/// <param name="L3DomainIndex">Index into <see cref="HardwareTopology.L3Domains"/>.</param>
/// <param name="EfficiencyClass">Relative performance class. A higher value is a faster core. All zero on homogeneous CPUs.</param>
/// <param name="IsPrimaryThread">True for the lowest-indexed hardware thread of its core.</param>
/// <param name="IsPerformanceCore">True when the core is in the highest efficiency class (always true on homogeneous CPUs).</param>
public readonly record struct LogicalProcessor(
    int Index,
    int CoreIndex,
    int PackageIndex,
    int NumaNodeIndex,
    int L3DomainIndex,
    byte EfficiencyClass,
    bool IsPrimaryThread,
    bool IsPerformanceCore)
{
    /// <summary>The Windows processor group (or the 64-processor block on Linux).</summary>
    public int Group => Index >> 6;

    /// <summary>The processor number inside <see cref="Group"/> (0 to 63).</summary>
    public int GroupNumber => Index & 63;
}

/// <summary>One physical core and its hardware threads.</summary>
/// <param name="Index">Zero-based core index, in the sequence of the lowest hardware thread.</param>
/// <param name="Processors">All hardware threads of the core.</param>
/// <param name="PrimaryProcessor">The lowest-indexed hardware thread.</param>
/// <param name="PackageIndex">Zero-based physical package (socket) index.</param>
/// <param name="NumaNodeIndex">Index into <see cref="HardwareTopology.NumaNodes"/>.</param>
/// <param name="L3DomainIndex">Index into <see cref="HardwareTopology.L3Domains"/>.</param>
/// <param name="EfficiencyClass">Relative performance class. A higher value is a faster core.</param>
/// <param name="IsPerformanceCore">True when the core is in the highest efficiency class.</param>
public sealed record PhysicalCore(
    int Index,
    CpuSet Processors,
    int PrimaryProcessor,
    int PackageIndex,
    int NumaNodeIndex,
    int L3DomainIndex,
    byte EfficiencyClass,
    bool IsPerformanceCore)
{
    /// <summary>The number of hardware threads (2 or more with SMT).</summary>
    public int ThreadCount => Processors.Count;
}

/// <summary>One cache instance and the processors that share it.</summary>
/// <param name="Level">Cache level (1, 2, 3 or 4).</param>
/// <param name="Type">Cache type.</param>
/// <param name="SizeBytes">Cache size in bytes, or 0 when the OS does not report it.</param>
/// <param name="LineSizeBytes">Cache line size in bytes, or 0 when the OS does not report it.</param>
/// <param name="Associativity">Number of ways. 0 is unknown, 255 is fully associative (Windows convention).</param>
/// <param name="SharedBy">The logical processors that share this cache instance.</param>
public sealed record CacheDescriptor(
    int Level,
    CacheType Type,
    long SizeBytes,
    int LineSizeBytes,
    int Associativity,
    CpuSet SharedBy);

/// <summary>
/// One L3 (last-level) cache domain. On AMD Zen this is one CCX/CCD. On most Intel client CPUs this is the full package.
/// </summary>
/// <remarks>
/// Domains are sorted by lowest processor index. The last domain is thus the domain most distant from logical processor 0,
/// where the OS runs most interrupt and DPC work.
/// </remarks>
public sealed class L3Domain
{
    internal L3Domain(int index, CpuSet processors, CpuSet primaryThreads, CpuSet performanceProcessors,
        long cacheSizeBytes, int lineSizeBytes, int packageIndex, int numaNodeIndex, bool isSynthetic)
    {
        Index = index;
        Processors = processors;
        PrimaryThreads = primaryThreads;
        PerformanceProcessors = performanceProcessors;
        CacheSizeBytes = cacheSizeBytes;
        LineSizeBytes = lineSizeBytes;
        PackageIndex = packageIndex;
        NumaNodeIndex = numaNodeIndex;
        IsSynthetic = isSynthetic;
        LogicalProcessorCount = processors.Count;
        PhysicalCoreCount = primaryThreads.Count;
    }

    /// <summary>Zero-based index into <see cref="HardwareTopology.L3Domains"/>.</summary>
    public int Index { get; }

    /// <summary>All logical processors that share this L3 cache.</summary>
    public CpuSet Processors { get; }

    /// <summary>One logical processor for each physical core (no SMT siblings).</summary>
    public CpuSet PrimaryThreads { get; }

    /// <summary>The logical processors of the highest efficiency class (P-cores). Equal to <see cref="Processors"/> on homogeneous CPUs.</summary>
    public CpuSet PerformanceProcessors { get; }

    /// <summary>L3 size in bytes, or 0 when unknown.</summary>
    public long CacheSizeBytes { get; }

    /// <summary>L3 line size in bytes, or 0 when unknown.</summary>
    public int LineSizeBytes { get; }

    /// <summary>The physical package (socket) of the lowest processor in this domain.</summary>
    public int PackageIndex { get; }

    /// <summary>The NUMA node (index into <see cref="HardwareTopology.NumaNodes"/>) of the lowest processor in this domain.</summary>
    public int NumaNodeIndex { get; }

    /// <summary>True when the OS reported no L3 cache for these processors and the library made the domain from the package.</summary>
    public bool IsSynthetic { get; }

    /// <summary>Number of logical processors.</summary>
    public int LogicalProcessorCount { get; }

    /// <summary>Number of physical cores.</summary>
    public int PhysicalCoreCount { get; }

    /// <summary>True when the domain contains logical processors of more than one efficiency class.</summary>
    public bool IsHybrid => PerformanceProcessors != Processors;

    /// <summary>True when the domain contains logical processor 0.</summary>
    public bool ContainsProcessorZero => Processors.Contains(0);

    /// <inheritdoc />
    public override string ToString() =>
        $"L3[{Index}] cpus={Processors} cores={PhysicalCoreCount} size={CacheSizeBytes / 1024} KiB node={NumaNodeIndex}";
}

/// <summary>One NUMA node.</summary>
public sealed class NumaNode
{
    internal NumaNode(int index, int id, CpuSet processors, long totalMemoryBytes, int[] distances)
    {
        Index = index;
        Id = id;
        Processors = processors;
        TotalMemoryBytes = totalMemoryBytes;
        _distances = distances;
    }

    private readonly int[] _distances;

    /// <summary>Zero-based index into <see cref="HardwareTopology.NumaNodes"/>.</summary>
    public int Index { get; }

    /// <summary>The node number that the OS uses. Use this value for OS calls and for <see cref="NumaMemory"/>.</summary>
    public int Id { get; }

    /// <summary>The logical processors of the node. Empty for a memory-only node.</summary>
    public CpuSet Processors { get; }

    /// <summary>Total memory of the node in bytes, or 0 when the OS does not report it.</summary>
    public long TotalMemoryBytes { get; }

    /// <summary>
    /// Relative distances to all nodes, indexed by <see cref="Index"/> (10 is local, ACPI SLIT convention).
    /// Empty when the OS does not report distances (Windows).
    /// </summary>
    public ReadOnlySpan<int> Distances => _distances;

    /// <inheritdoc />
    public override string ToString() => $"Node[{Id}] cpus={Processors} memory={TotalMemoryBytes / (1024 * 1024)} MiB";
}
