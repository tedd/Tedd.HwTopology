using System.Globalization;
using System.Text;
using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology;

/// <summary>
/// An immutable snapshot of the machine topology: logical processors, physical cores, caches, L3 domains, packages and
/// NUMA nodes.
/// </summary>
/// <remarks>
/// <para><see cref="Current"/> reads the OS one time and keeps the result for the life of the process. These facts do
/// not change without a restart of the machine. All lookups after the first are array reads.</para>
/// <para>The topology describes the machine, not the process. The processors that the process can use are a separate,
/// refreshable value: see <see cref="ProcessAffinity"/>.</para>
/// <para>Sources: <c>GetLogicalProcessorInformationEx</c> on Windows, <c>/sys/devices/system</c> on Linux. On other
/// systems, or when the source is not available, the library makes an estimate and sets <see cref="IsFallback"/>.</para>
/// </remarks>
public sealed class HardwareTopology
{
    private static readonly Lazy<HardwareTopology> s_current = new(Discover, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly LogicalProcessor[] _processors;
    private readonly PhysicalCore[] _cores;
    private readonly CacheDescriptor[] _caches;
    private readonly L3Domain[] _l3Domains;
    private readonly NumaNode[] _numaNodes;
    // Flat lookup tables, indexed by global logical processor index. -1 is "no such processor".
    private readonly int[] _denseByIndex;
    private readonly short[] _l3ByIndex;
    private readonly short[] _nodeByIndex;

    /// <summary>The topology of this machine. The first read does the OS query. Later reads return the same instance.</summary>
    public static HardwareTopology Current => s_current.Value;

    internal static bool IsCurrent(HardwareTopology topology) => s_current.IsValueCreated && ReferenceEquals(s_current.Value, topology);

    /// <summary>Reads the OS again and returns a new instance. <see cref="Current"/> does not change.</summary>
    public static HardwareTopology Discover()
    {
        TopologyDescription? description = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                description = WindowsTopologyReader.Read();
            }
            else if (OperatingSystem.IsLinux())
            {
                description = LinuxTopologyReader.Read(SysFs.Real);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A sandbox or a restricted container can refuse the query. The estimate is always safe.
            description = null;
        }

        description ??= TopologyDescription.CreateFallback(Environment.ProcessorCount);
        if (description.Vendor == CpuVendor.Unknown) description.Vendor = CpuInfo.Current.Vendor;
        return Create(description);
    }

    /// <summary>Makes a topology from a description. Use this for tests and simulations.</summary>
    public static HardwareTopology Create(TopologyDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        return new HardwareTopology(description);
    }

    private HardwareTopology(TopologyDescription description)
    {
        IsFallback = description.IsFallback;
        Source = description.Source;
        Vendor = description.Vendor;

        // ---- Cores (each logical processor belongs to exactly one core; the first claim is used).
        var rawCores = new List<(CpuSet Processors, int PackageId, byte EfficiencyClass)>(description.Cores);
        if (rawCores.Count == 0)
        {
            rawCores.AddRange(TopologyDescription.CreateFallback(Environment.ProcessorCount).Cores);
            IsFallback = true;
        }
        rawCores.Sort(static (a, b) => a.Processors.Lowest.CompareTo(b.Processors.Lowest));

        var allBuilder = new CpuSet.Builder();
        var claimed = CpuSet.Empty;
        var cleanCores = new List<(CpuSet Processors, int PackageId, byte EfficiencyClass)>(rawCores.Count);
        foreach (var core in rawCores)
        {
            CpuSet own = core.Processors.Except(claimed);
            if (own.IsEmpty) continue;
            claimed |= own;
            allBuilder.Add(own);
            cleanCores.Add((own, core.PackageId, core.EfficiencyClass));
        }
        AllProcessors = allBuilder.ToCpuSet();
        int tableLength = AllProcessors.Highest + 1;

        byte minClass = byte.MaxValue, maxClass = 0;
        foreach (var core in cleanCores)
        {
            minClass = Math.Min(minClass, core.EfficiencyClass);
            maxClass = Math.Max(maxClass, core.EfficiencyClass);
        }
        IsHybrid = maxClass > minClass;

        var packageIndexById = new Dictionary<int, int>();
        foreach (var core in cleanCores)
        {
            if (!packageIndexById.ContainsKey(core.PackageId)) packageIndexById.Add(core.PackageId, packageIndexById.Count);
        }
        PackageCount = packageIndexById.Count;

        // ---- Caches.
        var caches = new List<CacheDescriptor>();
        foreach (CacheDescriptor cache in description.Caches)
        {
            CpuSet shared = cache.SharedBy & AllProcessors;
            if (shared.IsEmpty) continue;
            int existing = caches.FindIndex(c => c.Level == cache.Level && c.Type == cache.Type && c.SharedBy == shared);
            if (existing < 0)
            {
                caches.Add(cache with { SharedBy = shared });
            }
            else if (cache.SizeBytes > caches[existing].SizeBytes)
            {
                caches[existing] = cache with { SharedBy = shared };
            }
        }
        caches.Sort(static (a, b) =>
        {
            int c = a.Level.CompareTo(b.Level);
            if (c == 0) c = a.Type.CompareTo(b.Type);
            return c != 0 ? c : a.SharedBy.Lowest.CompareTo(b.SharedBy.Lowest);
        });
        _caches = [.. caches];

        // ---- L3 domains. A processor with no reported L3 gets a domain made from its package.
        var l3Raw = new List<(CpuSet Processors, long Size, int Line, bool Synthetic)>();
        var l3Covered = CpuSet.Empty;
        foreach (CacheDescriptor cache in _caches)
        {
            if (cache.Level != 3 || cache.Type is not (CacheType.Unified or CacheType.Data)) continue;
            CpuSet own = cache.SharedBy.Except(l3Covered);
            if (own.IsEmpty) continue;
            l3Covered |= own;
            l3Raw.Add((own, cache.SizeBytes, cache.LineSizeBytes, false));
        }
        CpuSet uncovered = AllProcessors.Except(l3Covered);
        if (!uncovered.IsEmpty)
        {
            var byPackage = new SortedDictionary<int, CpuSet.Builder>();
            foreach (var core in cleanCores)
            {
                CpuSet part = core.Processors & uncovered;
                if (part.IsEmpty) continue;
                int package = packageIndexById[core.PackageId];
                byPackage.TryGetValue(package, out CpuSet.Builder builder);
                builder.Add(part);
                byPackage[package] = builder;
            }
            foreach (CpuSet.Builder builder in byPackage.Values) l3Raw.Add((builder.ToCpuSet(), 0, 0, true));
        }
        l3Raw.Sort(static (a, b) => a.Processors.Lowest.CompareTo(b.Processors.Lowest));

        // ---- NUMA nodes.
        var nodesRaw = new List<(int Id, CpuSet Processors, long TotalMemoryBytes, int[] Distances)>();
        foreach (var node in description.Nodes)
        {
            nodesRaw.Add((node.Id, node.Processors & AllProcessors, node.TotalMemoryBytes, node.Distances));
        }
        if (nodesRaw.Count == 0) nodesRaw.Add((0, AllProcessors, 0, []));
        nodesRaw.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        _numaNodes = new NumaNode[nodesRaw.Count];
        for (int i = 0; i < nodesRaw.Count; i++)
        {
            var node = nodesRaw[i];
            int[] distances = node.Distances.Length == nodesRaw.Count ? node.Distances : [];
            _numaNodes[i] = new NumaNode(i, node.Id, node.Processors, node.TotalMemoryBytes, distances);
        }

        // ---- Flat tables.
        _denseByIndex = new int[tableLength];
        _l3ByIndex = new short[tableLength];
        _nodeByIndex = new short[tableLength];
        Array.Fill(_denseByIndex, -1);
        Array.Fill(_l3ByIndex, (short)-1);
        Array.Fill(_nodeByIndex, (short)-1);

        for (int n = 0; n < _numaNodes.Length; n++)
        {
            foreach (int cpu in _numaNodes[n].Processors)
            {
                if (_nodeByIndex[cpu] < 0) _nodeByIndex[cpu] = (short)n;
            }
        }
        for (int d = 0; d < l3Raw.Count; d++)
        {
            foreach (int cpu in l3Raw[d].Processors) _l3ByIndex[cpu] = (short)d;
        }

        // ---- Cores and logical processors.
        _cores = new PhysicalCore[cleanCores.Count];
        var processors = new List<LogicalProcessor>(AllProcessors.Count);
        var primaryBuilder = new CpuSet.Builder();
        var performanceBuilder = new CpuSet.Builder();
        bool smt = false;
        for (int c = 0; c < cleanCores.Count; c++)
        {
            var core = cleanCores[c];
            int primary = core.Processors.Lowest;
            int package = packageIndexById[core.PackageId];
            int node = Math.Max(0, (int)_nodeByIndex[primary]);
            int l3 = _l3ByIndex[primary];
            bool performance = core.EfficiencyClass == maxClass;
            _cores[c] = new PhysicalCore(c, core.Processors, primary, package, node, l3, core.EfficiencyClass, performance);
            primaryBuilder.Add(primary);
            if (performance) performanceBuilder.Add(core.Processors);
            if (core.Processors.Count > 1) smt = true;
            foreach (int cpu in core.Processors)
            {
                if (_nodeByIndex[cpu] < 0) _nodeByIndex[cpu] = (short)node;
                processors.Add(new LogicalProcessor(cpu, c, package, _nodeByIndex[cpu], _l3ByIndex[cpu],
                    core.EfficiencyClass, cpu == primary, performance));
            }
        }
        processors.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        _processors = [.. processors];
        for (int i = 0; i < _processors.Length; i++) _denseByIndex[_processors[i].Index] = i;

        PrimaryThreads = primaryBuilder.ToCpuSet();
        PerformanceProcessors = performanceBuilder.ToCpuSet();
        EfficiencyProcessors = AllProcessors.Except(PerformanceProcessors);
        SmtEnabled = smt;
        ProcessorZeroSiblings = _cores[0].Processors;

        // ---- L3 domain objects.
        _l3Domains = new L3Domain[l3Raw.Count];
        for (int d = 0; d < l3Raw.Count; d++)
        {
            var raw = l3Raw[d];
            var domainPrimary = new CpuSet.Builder();
            foreach (PhysicalCore core in _cores)
            {
                CpuSet overlap = core.Processors & raw.Processors;
                if (!overlap.IsEmpty) domainPrimary.Add(overlap.Lowest);
            }
            int lowest = raw.Processors.Lowest;
            ref readonly LogicalProcessor first = ref _processors[_denseByIndex[lowest]];
            _l3Domains[d] = new L3Domain(d, raw.Processors, domainPrimary.ToCpuSet(), raw.Processors & PerformanceProcessors,
                raw.Size, raw.Line, first.PackageIndex, first.NumaNodeIndex, raw.Synthetic);
        }

        // ---- Derived facts.
        long minL3 = long.MaxValue, maxL3 = 0, totalL3 = 0;
        int largest = _l3Domains.Length - 1;
        var realDomainsPerPackage = new int[PackageCount];
        for (int d = 0; d < _l3Domains.Length; d++)
        {
            L3Domain domain = _l3Domains[d];
            if (!domain.IsSynthetic) realDomainsPerPackage[domain.PackageIndex]++;
            if (domain.CacheSizeBytes <= 0) continue;
            totalL3 += domain.CacheSizeBytes;
            minL3 = Math.Min(minL3, domain.CacheSizeBytes);
            // ">=" makes the highest-indexed domain win a tie. That domain is the most distant from processor 0.
            if (domain.CacheSizeBytes >= maxL3)
            {
                maxL3 = domain.CacheSizeBytes;
                largest = d;
            }
        }
        LargestL3Domain = _l3Domains[largest];
        HasAsymmetricL3Cache = _l3Domains.Length > 1 && maxL3 > 0 && minL3 < maxL3;
        TotalL3CacheBytes = totalL3;
        HasSplitL3WithinPackage = realDomainsPerPackage.Any(static n => n > 1);

        int lineSize = 0;
        foreach (CacheDescriptor cache in _caches)
        {
            if (cache.Type is CacheType.Data or CacheType.Unified) lineSize = Math.Max(lineSize, cache.LineSizeBytes);
        }
        CacheLineSize = lineSize > 0 ? lineSize : 64;
        L1DataCacheSizeBytes = LargestCache(1);
        L2CacheSizeBytes = LargestCache(2);
        L3CacheSizeBytes = maxL3;

        int nodesWithProcessors = 0;
        foreach (NumaNode node in _numaNodes)
        {
            if (!node.Processors.IsEmpty) nodesWithProcessors++;
        }
        IsNuma = nodesWithProcessors > 1;
    }

    private long LargestCache(int level)
    {
        long size = 0;
        foreach (CacheDescriptor cache in _caches)
        {
            if (cache.Level == level && cache.Type is (CacheType.Data or CacheType.Unified))
            {
                size = Math.Max(size, cache.SizeBytes);
            }
        }
        return size;
    }

    // ------------------------------------------------------------------ Collections

    /// <summary>All logical processors, sorted by <see cref="LogicalProcessor.Index"/>.</summary>
    public ReadOnlySpan<LogicalProcessor> Processors => _processors;

    /// <summary>All physical cores, sorted by their lowest logical processor.</summary>
    public ReadOnlySpan<PhysicalCore> Cores => _cores;

    /// <summary>All cache instances (L1 to L4), sorted by level, type and lowest processor.</summary>
    public ReadOnlySpan<CacheDescriptor> Caches => _caches;

    /// <summary>All L3 cache domains, sorted by lowest processor. There is always one domain or more.</summary>
    public ReadOnlySpan<L3Domain> L3Domains => _l3Domains;

    /// <summary>All NUMA nodes, sorted by OS node id. There is always one node or more.</summary>
    public ReadOnlySpan<NumaNode> NumaNodes => _numaNodes;

    // ------------------------------------------------------------------ Sets

    /// <summary>All logical processors of the machine.</summary>
    public CpuSet AllProcessors { get; }

    /// <summary>One logical processor for each physical core (no SMT siblings).</summary>
    public CpuSet PrimaryThreads { get; }

    /// <summary>The logical processors of the highest efficiency class (P-cores). All processors on a homogeneous CPU.</summary>
    public CpuSet PerformanceProcessors { get; }

    /// <summary>The logical processors of the lower efficiency classes (E-cores). Empty on a homogeneous CPU.</summary>
    public CpuSet EfficiencyProcessors { get; }

    /// <summary>
    /// The hardware threads of the core that contains the lowest logical processor (usually CPU 0 and its SMT sibling).
    /// The OS runs most timer, interrupt and DPC work there.
    /// </summary>
    public CpuSet ProcessorZeroSiblings { get; }

    // ------------------------------------------------------------------ Counts and flags

    /// <summary>Number of logical processors of the machine.</summary>
    public int LogicalProcessorCount => _processors.Length;

    /// <summary>Number of physical cores of the machine.</summary>
    public int PhysicalCoreCount => _cores.Length;

    /// <summary>Number of physical packages (sockets).</summary>
    public int PackageCount { get; }

    /// <summary>Number of 64-processor groups (Windows processor groups).</summary>
    public int ProcessorGroupCount => AllProcessors.GroupSpan;

    /// <summary>True when one core or more has two or more hardware threads.</summary>
    public bool SmtEnabled { get; }

    /// <summary>True when the cores have different efficiency classes (Intel P/E-cores, Arm big.LITTLE).</summary>
    public bool IsHybrid { get; }

    /// <summary>True when there are two or more L3 domains.</summary>
    public bool HasMultipleL3Domains => _l3Domains.Length > 1;

    /// <summary>True when L3 domains have different sizes (for example a dual-CCD AMD X3D CPU).</summary>
    public bool HasAsymmetricL3Cache { get; }

    /// <summary>True when one package contains two or more L3 domains (multi-CCX/CCD AMD, some server CPUs).</summary>
    public bool HasSplitL3WithinPackage { get; }

    /// <summary>
    /// True when threads in different L3 domains of one AMD package communicate through the Infinity Fabric interconnect.
    /// This is a derived fact (AMD vendor and <see cref="HasSplitL3WithinPackage"/>): no OS interface reports it directly.
    /// </summary>
    public bool HasInfinityFabricBoundary => Vendor == CpuVendor.Amd && HasSplitL3WithinPackage;

    /// <summary>True when two or more NUMA nodes have processors.</summary>
    public bool IsNuma { get; }

    /// <summary>True when the OS source was not available and the topology is an estimate. Do not pin threads in this case.</summary>
    public bool IsFallback { get; }

    /// <summary>The data source: <c>windows</c>, <c>linux-sysfs</c>, <c>fallback</c> or a custom name.</summary>
    public string Source { get; }

    /// <summary>The CPU vendor that was recorded with this topology.</summary>
    public CpuVendor Vendor { get; }

    // ------------------------------------------------------------------ Cache facts

    /// <summary>The cache line size in bytes (the largest reported data-cache line size, 64 when unknown).</summary>
    public int CacheLineSize { get; }

    /// <summary>The largest L1 data cache in bytes, or 0 when unknown.</summary>
    public long L1DataCacheSizeBytes { get; }

    /// <summary>The largest L2 cache in bytes, or 0 when unknown.</summary>
    public long L2CacheSizeBytes { get; }

    /// <summary>The largest L3 cache in bytes, or 0 when unknown.</summary>
    public long L3CacheSizeBytes { get; }

    /// <summary>The sum of all L3 caches in bytes.</summary>
    public long TotalL3CacheBytes { get; }

    /// <summary>The L3 domain with the lowest processor indices. It usually contains logical processor 0.</summary>
    public L3Domain FirstL3Domain => _l3Domains[0];

    /// <summary>The L3 domain with the highest processor indices. It is the most distant from logical processor 0.</summary>
    /// <remarks>The domain can have no L3 cache (<see cref="L3Domain.IsSynthetic"/>). To select processors for threads, use <see cref="PlanWorkers"/>.</remarks>
    public L3Domain LastL3Domain => _l3Domains[^1];

    /// <summary>The L3 domain with the largest cache. On a tie, the highest-indexed domain.</summary>
    public L3Domain LargestL3Domain { get; }

    // ------------------------------------------------------------------ Lookups (array reads, no allocation)

    /// <summary>Gets one logical processor by global index.</summary>
    public bool TryGetProcessor(int processorIndex, out LogicalProcessor processor)
    {
        if ((uint)processorIndex < (uint)_denseByIndex.Length)
        {
            int dense = _denseByIndex[processorIndex];
            if (dense >= 0)
            {
                processor = _processors[dense];
                return true;
            }
        }
        processor = default;
        return false;
    }

    /// <summary>Returns the L3 domain index of a logical processor, or -1 when the processor is not known.</summary>
    public int GetL3DomainIndex(int processorIndex) =>
        (uint)processorIndex < (uint)_l3ByIndex.Length ? _l3ByIndex[processorIndex] : -1;

    /// <summary>Returns the NUMA node index of a logical processor, or -1 when the processor is not known.</summary>
    public int GetNumaNodeIndex(int processorIndex) =>
        (uint)processorIndex < (uint)_nodeByIndex.Length ? _nodeByIndex[processorIndex] : -1;

    /// <summary>Returns the L3 domain on which the calling thread runs at this moment, or null when it is not known.</summary>
    public L3Domain? GetCurrentL3Domain()
    {
        int index = GetL3DomainIndex(ThreadAffinity.GetCurrentProcessorIndex());
        return index >= 0 ? _l3Domains[index] : null;
    }

    /// <summary>Returns the NUMA node on which the calling thread runs at this moment, or null when it is not known.</summary>
    public NumaNode? GetCurrentNumaNode()
    {
        int index = GetNumaNodeIndex(ThreadAffinity.GetCurrentProcessorIndex());
        return index >= 0 ? _numaNodes[index] : null;
    }

    /// <summary>Returns the cache of the given level that a logical processor uses, or null when the OS did not report one.</summary>
    /// <param name="processorIndex">Global logical processor index.</param>
    /// <param name="level">Cache level (1 to 4).</param>
    /// <param name="instruction">True for the instruction cache, false for the data or unified cache.</param>
    public CacheDescriptor? FindCache(int processorIndex, int level, bool instruction = false)
    {
        foreach (CacheDescriptor cache in _caches)
        {
            if (cache.Level != level || !cache.SharedBy.Contains(processorIndex)) continue;
            bool isInstruction = cache.Type == CacheType.Instruction;
            if (cache.Type == CacheType.Unified || isInstruction == instruction) return cache;
        }
        return null;
    }

    /// <summary>Returns the NUMA node with the given OS node id, or null.</summary>
    public NumaNode? FindNumaNodeById(int nodeId)
    {
        foreach (NumaNode node in _numaNodes)
        {
            if (node.Id == nodeId) return node;
        }
        return null;
    }

    /// <summary>Plans thread placement for a set of workers. See <see cref="WorkerPlacement.Plan"/>.</summary>
    public WorkerPlacement PlanWorkers(int workerCount, PlacementOptions? options = null) =>
        WorkerPlacement.Plan(this, workerCount, options);

    /// <summary>Returns a multi-line text report of the topology. Use it for logs and diagnostics.</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        CultureInfo inv = CultureInfo.InvariantCulture;
        sb.Append(inv, $"Source: {Source}{(IsFallback ? " (estimate)" : "")}, vendor: {Vendor}\n");
        sb.Append(inv, $"Logical processors: {LogicalProcessorCount}, physical cores: {PhysicalCoreCount}, packages: {PackageCount}, groups: {ProcessorGroupCount}\n");
        sb.Append(inv, $"SMT: {SmtEnabled}, hybrid: {IsHybrid}, NUMA: {IsNuma}, split L3 in package: {HasSplitL3WithinPackage}, Infinity Fabric boundary: {HasInfinityFabricBoundary}, asymmetric L3: {HasAsymmetricL3Cache}\n");
        sb.Append(inv, $"Cache line: {CacheLineSize} B, L1d: {L1DataCacheSizeBytes / 1024} KiB, L2: {L2CacheSizeBytes / 1024} KiB, L3: {L3CacheSizeBytes / 1024} KiB (total {TotalL3CacheBytes / 1024} KiB)\n");
        if (IsHybrid) sb.Append(inv, $"Performance processors: {PerformanceProcessors}; efficiency processors: {EfficiencyProcessors}\n");
        foreach (L3Domain domain in _l3Domains)
        {
            sb.Append(inv, $"  {domain}{(domain.IsSynthetic ? " (synthetic)" : "")}\n");
        }
        foreach (NumaNode node in _numaNodes) sb.Append(inv, $"  {node}\n");
        return sb.ToString();
    }

    /// <inheritdoc />
    public override string ToString() =>
        $"{LogicalProcessorCount} logical / {PhysicalCoreCount} cores / {_l3Domains.Length} L3 / {_numaNodes.Length} NUMA ({Source})";
}
