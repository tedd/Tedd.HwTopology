namespace Tedd.HwTopology.Tests;

/// <summary>Rules that each plan must obey, on each machine, for each worker count and each combination of options.</summary>
public class PlacementInvariantTests
{
    public static TheoryData<string> Names => MachineCatalog.Names;

    private static IEnumerable<PlacementOptions> AllOptions(HardwareTopology t)
    {
        CpuSet all = t.AllProcessors;
        CpuSet odd = CpuSet.FromIndices([.. all.Where(static (_, i) => i % 3 != 1)]);
        CpuSet few = all.TakeLowest(3);
        foreach (L3Preference preference in Enum.GetValues<L3Preference>())
        foreach (SpilloverMode spillover in Enum.GetValues<SpilloverMode>())
        foreach (CpuSet allowed in new[] { all, odd, few })
        for (int flags = 0; flags < 8; flags++)
        {
            yield return new PlacementOptions
            {
                L3Preference = preference,
                Spillover = spillover,
                AllowedProcessors = allowed,
                PreferPerformanceCores = (flags & 1) != 0,
                PreferPhysicalCores = (flags & 2) != 0,
                AvoidProcessorZero = (flags & 4) != 0,
            };
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Plans(string name)
    {
        HardwareTopology t = MachineCatalog.All[name]();
        foreach (PlacementOptions options in AllOptions(t))
        {
            CpuSet allowed = options.AllowedProcessors!.Value;
            int step = Math.Max(1, allowed.Count / 24);
            for (int count = 1; count <= allowed.Count * 2; count += step) CheckPlan(t, options, allowed, count);
            CheckPlan(t, options, allowed, allowed.Count);
        }
    }

    private static void CheckPlan(HardwareTopology t, PlacementOptions options, CpuSet allowed, int count)
    {
        string context = $"{count} workers, {options}";
        WorkerPlacement plan = t.PlanWorkers(count, options);
        Assert.Equal(count, plan.WorkerCount);
        if (!plan.IsPinned)
        {
            Assert.True(options.Spillover == SpilloverMode.None, context);
            Assert.True(plan.Processors.IsEmpty, context);
            Assert.Equal(-1, plan.PrimaryL3DomainIndex);
            Assert.False(plan.ConfinedToSingleL3Domain || plan.SpansMultipleL3Domains, context);
            return;
        }

        Assert.Equal(plan.GetL3DomainIndex(0), plan.PrimaryL3DomainIndex);
        CpuSet union = CpuSet.Empty;
        var runs = new List<int>();
        var byWorkerSet = new Dictionary<CpuSet, int>();
        for (int w = 0; w < count; w++)
        {
            CpuSet set = plan.GetProcessors(w);
            int domain = plan.GetL3DomainIndex(w);
            Assert.False(set.IsEmpty, context);
            Assert.True(set.IsSubsetOf(allowed), context);
            Assert.True(set.IsSubsetOf(t.L3Domains[domain].Processors), context);
            if (runs.Count == 0 || runs[^1] != domain) runs.Add(domain);
            byWorkerSet[set] = byWorkerSet.GetValueOrDefault(set) + 1;
            union |= set;
        }
        Assert.Equal(union, plan.Processors);
        Assert.Equal(runs.Distinct().Count() > 1, plan.SpansMultipleL3Domains);
        Assert.Equal(!plan.SpansMultipleL3Domains, plan.ConfinedToSingleL3Domain);
        if (plan.PhysicalCoresOnly) Assert.True(plan.Processors.IsSubsetOf(t.PrimaryThreads), context);

        if (count <= allowed.Count)
        {
            // Each domain is one continuous run of workers, thus a prefix of the workers stays together.
            Assert.True(runs.Count == runs.Distinct().Count(), context);
            // No set has more workers (its own, and those of its subsets) than processors.
            foreach (CpuSet set in byWorkerSet.Keys)
            {
                int load = byWorkerSet.Where(pair => pair.Key.IsSubsetOf(set)).Sum(static pair => pair.Value);
                Assert.True(load <= set.Count, $"{load} workers on {set}: {context}");
            }
            if (plan.SpansMultipleL3Domains && options.AvoidProcessorZero && allowed.Except(t.ProcessorZeroSiblings).Count >= count)
            {
                Assert.False(plan.Processors.Overlaps(t.ProcessorZeroSiblings), context);
            }
        }

        for (int d = 0; d < t.L3Domains.Length; d++)
        {
            int domain = d;
            Assert.Equal(Enumerable.Range(0, count).Where(w => plan.GetL3DomainIndex(w) == domain), plan.GetWorkersInL3Domain(d));
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void CapacityFitsInOneDomain(string name)
    {
        HardwareTopology t = MachineCatalog.All[name]();
        foreach (PlacementOptions options in AllOptions(t))
        {
            int capacity = WorkerPlacement.GetSingleDomainCapacity(t, options);
            int physical = WorkerPlacement.GetSingleDomainCapacity(t, options, physicalCoresOnly: true);
            Assert.InRange(physical, 1, capacity);
            Assert.True(t.PlanWorkers(capacity, options).ConfinedToSingleL3Domain, $"{capacity}: {options}");
            if (options.PreferPhysicalCores) Assert.True(t.PlanWorkers(physical, options).ConfinedToSingleL3Domain);
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void ActivationOrderIsAPermutationOfTheAllowedSet(string name)
    {
        HardwareTopology t = MachineCatalog.All[name]();
        foreach (PlacementOptions options in AllOptions(t))
        {
            ProcessorSlot[] slots = WorkerPlacement.GetActivationOrder(t, options);
            Assert.Equal(options.AllowedProcessors!.Value.ToArray(), slots.Select(static s => s.ProcessorIndex).Order());
            foreach (ProcessorSlot slot in slots)
            {
                Assert.True(t.TryGetProcessor(slot.ProcessorIndex, out LogicalProcessor p));
                Assert.Equal((p.L3DomainIndex, p.IsPrimaryThread, p.EfficiencyClass), (slot.L3DomainIndex, slot.IsPrimaryThread, slot.EfficiencyClass));
                Assert.Equal(t.ProcessorZeroSiblings.Contains(p.Index), slot.IsOnProcessorZeroCore);
                Assert.Equal(CpuSet.FromIndices(p.Index), slot.ToCpuSet());
            }
            // All slots of the first domain are before the slots of the other domains.
            int first = slots[0].L3DomainIndex;
            int lastOfFirst = Array.FindLastIndex(slots, s => s.L3DomainIndex == first);
            Assert.All(slots[..(lastOfFirst + 1)], s => Assert.Equal(first, s.L3DomainIndex));
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void RelaxedSetIsAllowedAndNotEmpty(string name)
    {
        HardwareTopology t = MachineCatalog.All[name]();
        foreach (PlacementOptions options in AllOptions(t))
        {
            CpuSet relaxed = WorkerPlacement.GetRelaxedProcessors(t, options);
            CpuSet allowed = options.AllowedProcessors!.Value;
            Assert.False(relaxed.IsEmpty);
            Assert.True(relaxed.IsSubsetOf(allowed));
            CpuSet withoutZero = allowed.Except(t.ProcessorZeroSiblings);
            Assert.Equal(options.AvoidProcessorZero && withoutZero.Count >= 2 ? withoutZero : allowed, relaxed);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(8, 1)]
    [InlineData(16, 1)]
    [InlineData(17, 2)]
    [InlineData(32, 2)]
    [InlineData(33, 3)]
    [InlineData(126, 8)]
    [InlineData(128, 8)]
    public void EpycUsesTheSmallestNumberOfDomains(int workers, int domains)
    {
        HardwareTopology t = MachineCatalog.EpycNps4();
        foreach (SpilloverMode mode in new[] { SpilloverMode.FillInOrder, SpilloverMode.Balanced })
        {
            WorkerPlacement plan = t.PlanWorkers(workers, new PlacementOptions { Spillover = mode });
            Assert.Equal(domains, Enumerable.Range(0, workers).Select(plan.GetL3DomainIndex).Distinct().Count());
            Assert.Equal(7, plan.GetL3DomainIndex(0));
        }
    }

    [Fact]
    public void BalancedOnEqualDomainsGivesEqualCounts()
    {
        WorkerPlacement plan = MachineCatalog.EpycNps4().PlanWorkers(36, new PlacementOptions { Spillover = SpilloverMode.Balanced });
        Assert.Equal([12, 12, 12], new[] { 7, 6, 5 }.Select(d => plan.GetWorkersInL3Domain(d).Length));
    }

    [Fact]
    public void NumaNodeRestrictsAllPlannerFunctions()
    {
        HardwareTopology t = MachineCatalog.EpycNps4();
        var options = new PlacementOptions { NumaNodeIndex = 2 };
        CpuSet node = t.NumaNodes[2].Processors;
        Assert.True(t.PlanWorkers(40, options).Processors.IsSubsetOf(node));
        Assert.Equal(16, WorkerPlacement.GetSingleDomainCapacity(t, options));
        Assert.Equal(node, WorkerPlacement.GetRelaxedProcessors(t, options));
        Assert.Equal(node.ToArray(), WorkerPlacement.GetActivationOrder(t, options).Select(static s => s.ProcessorIndex).Order());
    }

    [Fact]
    public void InterleavedSmtUsesOneThreadForEachCore()
    {
        HardwareTopology t = MachineCatalog.InterleavedSmt();
        Assert.Equal("8-15", t.PlanWorkers(8).Processors.ToString());
        Assert.True(t.PlanWorkers(8).PhysicalCoresOnly);
        Assert.Equal("8-15,24-31", t.PlanWorkers(9).Processors.ToString());
        Assert.Equal([8, 9], WorkerPlacement.GetActivationOrder(t).Take(2).Select(static s => s.ProcessorIndex));
        Assert.Equal(24, WorkerPlacement.GetActivationOrder(t)[8].ProcessorIndex);
    }

    [Fact]
    public void WorkerIndicesWrapAround()
    {
        WorkerPlacement plan = Machines.DualCcdX3D().PlanWorkers(20);
        Assert.Equal(plan.GetProcessors(3), plan.GetProcessors(23));
        Assert.Equal(plan.GetL3DomainIndex(19), plan.GetL3DomainIndex(39));
        Assert.Equal(20, plan.Workers.Length);
        Assert.Empty(plan.GetWorkersInL3Domain(99));
    }

    [Fact]
    public void ArgumentsAreChecked()
    {
        HardwareTopology t = MachineCatalog.SingleProcessor();
        Assert.Throws<ArgumentNullException>(() => WorkerPlacement.Plan(null!, 1));
        Assert.Throws<ArgumentNullException>(() => WorkerPlacement.GetSingleDomainCapacity(null!));
        Assert.Throws<ArgumentNullException>(() => WorkerPlacement.GetRelaxedProcessors(null!));
        Assert.Throws<ArgumentNullException>(() => WorkerPlacement.GetActivationOrder(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => t.PlanWorkers(-1));
        Assert.Equal("0", t.PlanWorkers(3).Processors.ToString());
    }

    [Fact]
    public void AnEstimateIsNotPinned()
    {
        HardwareTopology t = HardwareTopology.Create(TopologyDescription.CreateFallback(8));
        WorkerPlacement plan = t.PlanWorkers(8);
        Assert.Equal(-1, plan.PrimaryL3DomainIndex);
        Assert.Equal(-1, plan.GetL3DomainIndex(0));
        Assert.True(WorkerPlacement.GetRelaxedProcessors(t).IsEmpty);
        Assert.Equal(8, WorkerPlacement.GetActivationOrder(t).Length);
    }
}
