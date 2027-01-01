namespace Tedd.HwTopology;

/// <summary>Which L3 domain gets the workers first.</summary>
public enum L3Preference
{
    /// <summary>
    /// The last (highest-indexed) L3 domain. It is the most distant from logical processor 0, where the OS runs most
    /// interrupt and DPC work. On a dual-CCD AMD X3D CPU this is usually the CCD with the higher clock frequency.
    /// Processors with no L3 cache (<see cref="L3Domain.IsSynthetic"/>, for example the low-power E-cores of Intel Core
    /// Ultra) are selected only when no domain with an L3 cache is available.
    /// </summary>
    Last = 0,
    /// <summary>The L3 domain with the largest cache (for example the V-Cache CCD). Use it for working sets that are larger than the smaller L3.</summary>
    Largest,
    /// <summary>The first L3 domain. It contains logical processor 0. Use it as a contrast in measurements.</summary>
    First,
}

/// <summary>What the planner does when the workers do not fit in one L3 domain.</summary>
public enum SpilloverMode
{
    /// <summary>
    /// Fill the primary L3 domain fully, then the subsequent domain. Workers <c>0..k-1</c> stay in the primary domain
    /// for each <c>k</c> that fits. Use it for pools that start workers in index sequence as load increases.
    /// </summary>
    FillInOrder = 0,
    /// <summary>
    /// Use the smallest number of L3 domains that holds all workers, and divide the workers between them in proportion
    /// to capacity. Use it when all workers run at the same time and must make progress at the same rate.
    /// </summary>
    Balanced,
    /// <summary>Do not pin when the workers do not fit in one L3 domain. The OS scheduler places the threads.</summary>
    None,
}

/// <summary>Options for <see cref="WorkerPlacement.Plan"/>.</summary>
public sealed record PlacementOptions
{
    /// <summary>The default options: last L3 domain, P-cores first, physical cores first, no processor 0, fill in sequence.</summary>
    public static PlacementOptions Default { get; } = new();

    /// <summary>Which L3 domain gets the workers first.</summary>
    public L3Preference L3Preference { get; init; } = L3Preference.Last;

    /// <summary>On a hybrid CPU, use the P-cores of a domain before its E-cores.</summary>
    public bool PreferPerformanceCores { get; init; } = true;

    /// <summary>Use one hardware thread for each core before the SMT siblings.</summary>
    public bool PreferPhysicalCores { get; init; } = true;

    /// <summary>Keep workers off the core of logical processor 0 while other processors have sufficient capacity.</summary>
    public bool AvoidProcessorZero { get; init; } = true;

    /// <summary>What to do when the workers do not fit in one L3 domain.</summary>
    public SpilloverMode Spillover { get; init; } = SpilloverMode.FillInOrder;

    /// <summary>Restrict the plan to one NUMA node (index into <see cref="HardwareTopology.NumaNodes"/>), or null for all nodes.</summary>
    public int? NumaNodeIndex { get; init; }

    /// <summary>
    /// The processors that the plan can use. Null uses <see cref="ProcessAffinity.Allowed"/> for
    /// <see cref="HardwareTopology.Current"/> and all processors for a topology made with <see cref="HardwareTopology.Create"/>.
    /// </summary>
    public CpuSet? AllowedProcessors { get; init; }
}

/// <summary>One logical processor in an activation order. See <see cref="WorkerPlacement.GetActivationOrder"/>.</summary>
/// <param name="ProcessorIndex">The global index of the logical processor.</param>
/// <param name="L3DomainIndex">The index of its L3 domain, or -1 when unknown.</param>
/// <param name="IsPrimaryThread">True for the first hardware thread of its core.</param>
/// <param name="IsOnProcessorZeroCore">True when the processor is on the core of logical processor 0.</param>
/// <param name="EfficiencyClass">The efficiency class of the core. A larger value is a faster core.</param>
public readonly record struct ProcessorSlot(int ProcessorIndex, int L3DomainIndex, bool IsPrimaryThread, bool IsOnProcessorZeroCore, byte EfficiencyClass)
{
    /// <summary>The slot as a set of one processor, for <see cref="ThreadAffinity"/>.</summary>
    public CpuSet ToCpuSet() => CpuSet.FromIndices(ProcessorIndex);
}

/// <summary>
/// A thread placement plan: one processor set for each worker. The plan is immutable, thus you can make it one time and
/// keep it.
/// </summary>
/// <remarks>
/// <para>The default policy puts communicating workers in one L3 domain when they fit. Threads in one L3 domain share
/// queues, atomics and metadata without cache-line transfers across the package interconnect (Infinity Fabric on AMD),
/// and the last domain is the most distant from the interrupt work on logical processor 0.</para>
/// <para>A worker set is a set of permitted processors, not one processor. The OS scheduler selects the processor in
/// the set. An empty set means "do not pin this worker".</para>
/// </remarks>
public sealed class WorkerPlacement
{
    private readonly CpuSet[] _workers;
    private readonly int[] _domains;

    private WorkerPlacement(CpuSet[] workers, int[] domains, int primaryDomain, bool physicalOnly)
    {
        _workers = workers;
        _domains = domains;
        PrimaryL3DomainIndex = primaryDomain;
        PhysicalCoresOnly = physicalOnly;

        var union = new CpuSet.Builder();
        int first = -2;
        bool multiple = false, pinned = false;
        for (int i = 0; i < workers.Length; i++)
        {
            union.Add(workers[i]);
            if (!workers[i].IsEmpty) pinned = true;
            if (first == -2) first = domains[i];
            else if (domains[i] != first) multiple = true;
        }
        Processors = union.ToCpuSet();
        IsPinned = pinned;
        SpansMultipleL3Domains = multiple;
        ConfinedToSingleL3Domain = pinned && !multiple && first >= 0;
    }

    /// <summary>The number of workers in the plan.</summary>
    public int WorkerCount => _workers.Length;

    /// <summary>The processor set of each worker. An empty set means "not pinned".</summary>
    public ReadOnlySpan<CpuSet> Workers => _workers;

    /// <summary>The union of all worker sets.</summary>
    public CpuSet Processors { get; }

    /// <summary>True when one worker or more has a processor set.</summary>
    public bool IsPinned { get; }

    /// <summary>True when all workers are in one L3 domain.</summary>
    public bool ConfinedToSingleL3Domain { get; }

    /// <summary>True when the workers are in two or more L3 domains.</summary>
    public bool SpansMultipleL3Domains { get; }

    /// <summary>True when the plan uses one hardware thread for each core only (no SMT siblings).</summary>
    public bool PhysicalCoresOnly { get; }

    /// <summary>The index of the L3 domain that gets the workers first, or -1 when the plan is not pinned.</summary>
    public int PrimaryL3DomainIndex { get; }

    /// <summary>Returns the processor set of one worker. Worker indices above the count wrap around.</summary>
    public CpuSet GetProcessors(int workerIndex) => _workers[(int)((uint)workerIndex % (uint)_workers.Length)];

    /// <summary>Returns the L3 domain index of one worker, or -1 when the worker is not pinned.</summary>
    public int GetL3DomainIndex(int workerIndex) => _domains[(int)((uint)workerIndex % (uint)_domains.Length)];

    /// <summary>
    /// Returns the indices of the workers in one L3 domain, in ascending sequence. Use it with
    /// <see cref="HardwareTopology.GetL3DomainIndex(int)"/> and <see cref="ThreadAffinity.GetCurrentProcessorIndex"/>
    /// to wake a helper that shares the L3 cache of the caller.
    /// </summary>
    public int[] GetWorkersInL3Domain(int l3DomainIndex)
    {
        int count = 0;
        foreach (int domain in _domains) if (domain == l3DomainIndex) count++;
        var result = new int[count];
        for (int i = 0, at = 0; i < _domains.Length; i++)
        {
            if (_domains[i] == l3DomainIndex) result[at++] = i;
        }
        return result;
    }

    /// <summary>Applies the set of one worker to the calling thread. Call this at the start of a dedicated worker thread.</summary>
    /// <returns>True when the OS accepted the affinity. False when the worker is not pinned or the OS refused.</returns>
    public bool TryApplyToCurrentThread(int workerIndex) => ThreadAffinity.TrySetCurrentThread(GetProcessors(workerIndex));

    /// <summary>Applies the set of one worker to the calling thread and returns a scope that puts back the previous affinity.</summary>
    public AffinityScope Pin(int workerIndex) => ThreadAffinity.Pin(GetProcessors(workerIndex));

    /// <summary>
    /// Returns the number of workers that fit in the preferred L3 domain with the given options. Use it to select a
    /// degree of parallelism that stays in one L3 domain.
    /// </summary>
    /// <param name="topology">The topology.</param>
    /// <param name="options">The options, or null for the defaults.</param>
    /// <param name="physicalCoresOnly">True to count one hardware thread for each core.</param>
    public static int GetSingleDomainCapacity(HardwareTopology topology, PlacementOptions? options = null, bool physicalCoresOnly = false)
    {
        ArgumentNullException.ThrowIfNull(topology);
        options ??= PlacementOptions.Default;
        List<(int Index, CpuSet Set)> domains = UsableDomains(topology, options);
        if (domains.Count == 0) return Math.Max(1, ResolveAllowed(topology, options).Count);

        CpuSet candidate = domains[SelectPrimary(topology, domains, options.L3Preference)].Set;
        if (options.PreferPerformanceCores)
        {
            CpuSet performance = candidate & topology.PerformanceProcessors;
            if (!performance.IsEmpty) candidate = performance;
        }
        if (options.AvoidProcessorZero)
        {
            CpuSet trimmed = candidate.Except(topology.ProcessorZeroSiblings);
            if (!trimmed.IsEmpty) candidate = trimmed;
        }
        if (physicalCoresOnly)
        {
            CpuSet physical = candidate & topology.PrimaryThreads;
            if (!physical.IsEmpty) candidate = physical;
        }
        return Math.Max(1, candidate.Count);
    }

    /// <summary>
    /// Returns the wide processor set for workers that must leave their L3 domain, for example when a different
    /// process saturates that domain: all allowed processors, without the core of processor 0 when two or more
    /// other processors remain.
    /// </summary>
    /// <returns>The set. An empty set (no pinning) when the topology is an estimate.</returns>
    public static CpuSet GetRelaxedProcessors(HardwareTopology topology, PlacementOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        options ??= PlacementOptions.Default;
        if (topology.IsFallback) return CpuSet.Empty;

        CpuSet allowed = ResolveAllowed(topology, options);
        if (options.AvoidProcessorZero)
        {
            CpuSet trimmed = allowed.Except(topology.ProcessorZeroSiblings);
            if (trimmed.Count >= 2) return trimmed;
        }
        return allowed;
    }

    /// <summary>
    /// Returns one slot for each allowed logical processor, in the sequence in which a pool must start or wake
    /// one-processor workers as load increases.
    /// </summary>
    /// <remarks>
    /// <para>Sequence: the preferred L3 domain first (one hardware thread for each core, then the SMT siblings), then
    /// one hardware thread for each core of the other domains (from the last domain to the first), then the SMT siblings
    /// of the other domains. In each step, P-cores are before E-cores and the core of processor 0 is last, when the
    /// options request it. Thus the first <c>k</c> slots are the best <c>k</c> processors for each <c>k</c>.</para>
    /// <para>The result is an order only. When <see cref="HardwareTopology.IsFallback"/> is true, do not pin to the slots.</para>
    /// </remarks>
    public static ProcessorSlot[] GetActivationOrder(HardwareTopology topology, PlacementOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        options ??= PlacementOptions.Default;

        CpuSet allowed = ResolveAllowed(topology, options);
        List<(int Index, CpuSet Set)> domains = UsableDomains(topology, options);
        int primaryIndex = domains.Count == 0 ? -1 : domains[SelectPrimary(topology, domains, options.L3Preference)].Index;
        CpuSet zero = topology.ProcessorZeroSiblings;

        var slots = new List<(long Key, ProcessorSlot Slot)>(allowed.Count);
        foreach (int index in allowed)
        {
            if (!topology.TryGetProcessor(index, out LogicalProcessor processor)) continue;
            bool inPrimary = processor.L3DomainIndex == primaryIndex;
            bool onZeroCore = zero.Contains(index);
            bool sibling = options.PreferPhysicalCores && !processor.IsPrimaryThread;

            long key = inPrimary ? 0 : 1;
            key = key * 2 + (sibling ? 1 : 0);
            key = key * 2 + (options.AvoidProcessorZero && onZeroCore ? 1 : 0);
            key = key * 2 + (options.PreferPerformanceCores && !processor.IsPerformanceCore ? 1 : 0);
            // The other domains: from the last to the first.
            key = key * 0x10000 + (inPrimary ? 0 : 0xFFFF - Math.Clamp(processor.L3DomainIndex, 0, 0xFFFF));
            key = key * 0x100000 + index;

            slots.Add((key, new ProcessorSlot(index, processor.L3DomainIndex, processor.IsPrimaryThread, onZeroCore, processor.EfficiencyClass)));
        }
        slots.Sort(static (a, b) => a.Key.CompareTo(b.Key));

        var result = new ProcessorSlot[slots.Count];
        for (int i = 0; i < result.Length; i++) result[i] = slots[i].Slot;
        return result;
    }

    /// <summary>Makes a placement plan for <paramref name="workerCount"/> workers.</summary>
    /// <remarks>
    /// <para>Sequence of decisions:</para>
    /// <list type="number">
    /// <item>When the topology is an estimate (<see cref="HardwareTopology.IsFallback"/>), no worker is pinned.</item>
    /// <item>When the workers fit in the preferred L3 domain, all workers get the same set in that domain: P-cores only
    /// when they are sufficient, without the core of processor 0 when the remainder is sufficient, physical cores only
    /// when they are sufficient.</item>
    /// <item>If not, the workers go to more domains as <see cref="PlacementOptions.Spillover"/> specifies.</item>
    /// <item>Workers above the total capacity share the domains in rotation.</item>
    /// </list>
    /// </remarks>
    public static WorkerPlacement Plan(HardwareTopology topology, int workerCount, PlacementOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        options ??= PlacementOptions.Default;

        var workers = new CpuSet[workerCount];
        var workerDomains = new int[workerCount];
        Array.Fill(workerDomains, -1);

        List<(int Index, CpuSet Set)> domains = topology.IsFallback ? [] : UsableDomains(topology, options);
        if (domains.Count == 0) return new WorkerPlacement(workers, workerDomains, -1, false);

        int primaryAt = SelectPrimary(topology, domains, options.L3Preference);
        (int primaryIndex, CpuSet primarySet) = domains[primaryAt];
        CpuSet zero = options.AvoidProcessorZero ? topology.ProcessorZeroSiblings : CpuSet.Empty;

        // ---- 1. All workers in the preferred L3 domain.
        CpuSet candidate = primarySet;
        if (options.PreferPerformanceCores)
        {
            CpuSet performance = candidate & topology.PerformanceProcessors;
            if (performance.Count >= workerCount) candidate = performance;
        }
        CpuSet withoutZero = candidate.Except(zero);
        if (withoutZero.Count >= workerCount) candidate = withoutZero;

        if (candidate.Count >= workerCount)
        {
            bool physicalOnly = false;
            if (options.PreferPhysicalCores)
            {
                CpuSet physical = candidate & topology.PrimaryThreads;
                if (physical.Count >= workerCount)
                {
                    candidate = physical;
                    physicalOnly = true;
                }
            }
            Array.Fill(workers, candidate);
            Array.Fill(workerDomains, primaryIndex);
            return new WorkerPlacement(workers, workerDomains, primaryIndex, physicalOnly);
        }

        if (options.Spillover == SpilloverMode.None)
        {
            return new WorkerPlacement(workers, workerDomains, -1, false);
        }

        // ---- 2. More than one L3 domain. Sequence: the primary domain, then the other domains from the last to the first.
        var order = new List<(int Index, CpuSet Set)>(domains.Count) { domains[primaryAt] };
        for (int i = domains.Count - 1; i >= 0; i--)
        {
            if (i != primaryAt) order.Add(domains[i]);
        }

        int total = 0;
        foreach (var domain in order) total += domain.Set.Count;
        bool trimZero = !zero.IsEmpty && total - CountOverlap(order, zero) >= workerCount;
        for (int i = 0; i < order.Count; i++)
        {
            if (!trimZero) break;
            CpuSet trimmed = order[i].Set.Except(zero);
            order[i] = (order[i].Index, trimmed);
        }
        order.RemoveAll(static d => d.Set.IsEmpty);
        // The preferred domain can be empty after the removal of the core of processor 0.
        primaryIndex = order[0].Index;

        int assigned = 0;
        if (options.Spillover == SpilloverMode.Balanced)
        {
            // The smallest prefix of the sequence that holds all workers.
            int used = 0, capacity = 0;
            while (used < order.Count && capacity < workerCount) capacity += order[used++].Set.Count;

            int remainingWorkers = Math.Min(workerCount, capacity);
            int remainingCapacity = capacity;
            for (int i = 0; i < used; i++)
            {
                CpuSet set = order[i].Set;
                int domainCapacity = set.Count;
                int take = i == used - 1
                    ? remainingWorkers
                    : (int)(((long)remainingWorkers * domainCapacity + remainingCapacity - 1) / remainingCapacity);
                take = Math.Min(take, Math.Min(domainCapacity, remainingWorkers));
                // The domains after this one must be able to hold the remainder.
                take = Math.Max(take, remainingWorkers - (remainingCapacity - domainCapacity));

                CpuSet chosen = set;
                if (options.PreferPhysicalCores)
                {
                    CpuSet physical = set & topology.PrimaryThreads;
                    if (physical.Count >= take) chosen = physical;
                }
                for (int k = 0; k < take; k++)
                {
                    workers[assigned] = chosen;
                    workerDomains[assigned++] = order[i].Index;
                }
                remainingWorkers -= take;
                remainingCapacity -= domainCapacity;
            }
        }
        else
        {
            foreach (var domain in order)
            {
                if (assigned >= workerCount) break;
                // Tiers in one domain: P-core primary threads, all primary threads, all threads.
                Span<CpuSet> tiers =
                [
                    options.PreferPhysicalCores && options.PreferPerformanceCores
                        ? domain.Set & topology.PrimaryThreads & topology.PerformanceProcessors
                        : CpuSet.Empty,
                    options.PreferPhysicalCores
                        ? domain.Set & topology.PrimaryThreads
                        : options.PreferPerformanceCores ? domain.Set & topology.PerformanceProcessors : CpuSet.Empty,
                    domain.Set,
                ];
                int consumed = 0;
                foreach (CpuSet tier in tiers)
                {
                    int tierCapacity = tier.Count - consumed;
                    for (int k = 0; k < tierCapacity && assigned < workerCount; k++)
                    {
                        workers[assigned] = tier;
                        workerDomains[assigned++] = domain.Index;
                    }
                    consumed = Math.Max(consumed, tier.Count);
                }
            }
        }

        // ---- 3. More workers than processors: share the domains in rotation.
        for (int i = 0; assigned < workerCount; i++)
        {
            var domain = order[i % order.Count];
            workers[assigned] = domain.Set;
            workerDomains[assigned++] = domain.Index;
        }

        return new WorkerPlacement(workers, workerDomains, primaryIndex, false);
    }

    private static int CountOverlap(List<(int Index, CpuSet Set)> domains, CpuSet set)
    {
        int count = 0;
        foreach (var domain in domains) count += (domain.Set & set).Count;
        return count;
    }

    private static CpuSet ResolveAllowed(HardwareTopology topology, PlacementOptions options)
    {
        CpuSet allowed = options.AllowedProcessors
            ?? (HardwareTopology.IsCurrent(topology) ? ProcessAffinity.Allowed : topology.AllProcessors);
        allowed &= topology.AllProcessors;
        if (options.NumaNodeIndex is int node && (uint)node < (uint)topology.NumaNodes.Length)
        {
            allowed &= topology.NumaNodes[node].Processors;
        }
        return allowed;
    }

    private static List<(int Index, CpuSet Set)> UsableDomains(HardwareTopology topology, PlacementOptions options)
    {
        CpuSet allowed = ResolveAllowed(topology, options);
        var result = new List<(int Index, CpuSet Set)>(topology.L3Domains.Length);
        foreach (L3Domain domain in topology.L3Domains)
        {
            CpuSet set = domain.Processors & allowed;
            if (!set.IsEmpty) result.Add((domain.Index, set));
        }
        return result;
    }

    private static int SelectPrimary(HardwareTopology topology, List<(int Index, CpuSet Set)> domains, L3Preference preference)
    {
        if (preference == L3Preference.First) return 0;

        // A synthetic domain has no L3 cache (for example the low-power E-cores of Intel Core Ultra). Use it only when
        // no domain with an L3 cache is available.
        int last = domains.FindLastIndex(d => !topology.L3Domains[d.Index].IsSynthetic);
        if (last < 0) last = domains.Count - 1;

        switch (preference)
        {
            case L3Preference.Largest:
                int best = last;
                for (int i = domains.Count - 1; i >= 0; i--)
                {
                    if (topology.L3Domains[domains[i].Index].CacheSizeBytes > topology.L3Domains[domains[best].Index].CacheSizeBytes) best = i;
                }
                return best;
            default:
                return last;
        }
    }
}
