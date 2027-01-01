using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology.Tests;

public class CpuSetTests
{
    [Fact]
    public void ParseAndFormatRoundTrip()
    {
        CpuSet set = CpuSet.Parse("0-3, 8,10-11,130");
        Assert.Equal(8, set.Count);
        Assert.Equal("0-3,8,10-11,130", set.ToString());
        Assert.Equal(0, set.Lowest);
        Assert.Equal(130, set.Highest);
        Assert.Equal(3, set.GroupSpan);
        Assert.Equal(1UL << 2, set.GetGroupMask(2));
        Assert.True(set.Contains(130));
        Assert.False(set.Contains(9));
        Assert.Equal(new[] { 0, 1, 2, 3, 8, 10, 11, 130 }, set.ToArray());
    }

    [Fact]
    public void SetOperations()
    {
        CpuSet a = CpuSet.FromRange(0, 16);
        CpuSet b = CpuSet.FromRange(8, 100);
        Assert.Equal("8-15", (a & b).ToString());
        Assert.Equal("0-107", (a | b).ToString());
        Assert.Equal("0-7", a.Except(b).ToString());
        Assert.True(a.Overlaps(b));
        Assert.True((a & b).IsSubsetOf(a));
        Assert.True(a.Except(a).IsEmpty);
        Assert.Equal(CpuSet.Empty, a.Except(a));
        Assert.Equal("0-2", a.TakeLowest(3).ToString());
        Assert.Equal(CpuSet.FromGroupMask(1, 0b101), CpuSet.FromIndices(64, 66));
        Assert.True(CpuSet.FromIndices(64, 66).TryGetSingleGroup(out int group, out ulong mask));
        Assert.Equal((1, 0b101UL), (group, mask));
        Assert.False(b.TryGetSingleGroup(out _, out _));
        Assert.Equal(-1, CpuSet.Empty.Lowest);
        Assert.Equal(string.Empty, CpuSet.Empty.ToString());
    }
}

public class WindowsParserTests
{
    [Fact]
    public void DualCcdX3D()
    {
        HardwareTopology t = Machines.DualCcdX3D();
        Assert.Equal(32, t.LogicalProcessorCount);
        Assert.Equal(16, t.PhysicalCoreCount);
        Assert.True(t.SmtEnabled);
        Assert.False(t.IsHybrid);
        Assert.Equal(2, t.L3Domains.Length);
        Assert.Equal("16-31", t.LastL3Domain.Processors.ToString());
        Assert.Equal(8, t.LastL3Domain.PhysicalCoreCount);
        Assert.Equal("16,18,20,22,24,26,28,30", t.LastL3Domain.PrimaryThreads.ToString());
        Assert.True(t.HasAsymmetricL3Cache);
        Assert.Equal(0, t.LargestL3Domain.Index);
        Assert.Equal(96L * 1024 * 1024, t.L3CacheSizeBytes);
        Assert.True(t.HasSplitL3WithinPackage);
        Assert.True(t.HasInfinityFabricBoundary);
        Assert.False(t.IsNuma);
        Assert.Equal(64, t.CacheLineSize);
        Assert.Equal(32 * 1024, t.L1DataCacheSizeBytes);
        Assert.Equal(1024 * 1024, t.L2CacheSizeBytes);
        Assert.Equal("0-1", t.ProcessorZeroSiblings.ToString());
        Assert.Equal(1, t.GetL3DomainIndex(17));
        Assert.Equal(-1, t.GetL3DomainIndex(99));
        Assert.True(t.TryGetProcessor(17, out LogicalProcessor p));
        Assert.Equal((8, false), (p.CoreIndex, p.IsPrimaryThread));
        Assert.Equal(1024 * 1024, t.FindCache(5, 2)!.SizeBytes);
        Assert.Contains("L3[1]", t.Describe());
    }

    [Fact]
    public void IntelHybridSharesOneL3()
    {
        HardwareTopology t = Machines.IntelHybrid();
        Assert.Equal(32, t.LogicalProcessorCount);
        Assert.Equal(24, t.PhysicalCoreCount);
        Assert.True(t.IsHybrid);
        Assert.Single(t.L3Domains.ToArray());
        Assert.True(t.L3Domains[0].IsHybrid);
        Assert.Equal("0-15", t.PerformanceProcessors.ToString());
        Assert.Equal("16-31", t.EfficiencyProcessors.ToString());
        Assert.False(t.HasInfinityFabricBoundary);
        Assert.True(t.TryGetProcessor(20, out LogicalProcessor e));
        Assert.False(e.IsPerformanceCore);
    }

    [Fact]
    public void TwoProcessorGroupsAndNuma()
    {
        HardwareTopology t = Machines.TwoGroupServer();
        Assert.Equal(128, t.LogicalProcessorCount);
        Assert.Equal(64, t.PhysicalCoreCount);
        Assert.Equal(2, t.ProcessorGroupCount);
        Assert.Equal(2, t.PackageCount);
        Assert.True(t.IsNuma);
        Assert.Equal("64-127", t.NumaNodes[1].Processors.ToString());
        Assert.Equal(1, t.GetNumaNodeIndex(100));
        Assert.True(t.TryGetProcessor(100, out LogicalProcessor p));
        Assert.Equal((1, 36, 1), (p.Group, p.GroupNumber, p.PackageIndex));
        Assert.False(t.HasSplitL3WithinPackage);
        Assert.Equal(1, t.LastL3Domain.NumaNodeIndex);
    }

    [Fact]
    public void NumaExRecordsReplaceAndMergeNodes()
    {
        byte[] all = new WindowsBufferBuilder().Cores(0, 0, 4, 1).Cores(1, 0, 4, 1).Numa(0, (0, 0xF)).ToArray();
        byte[] ex = new WindowsBufferBuilder().Numa(0, (0, 0xF), (1, 0x3)).Numa(1, (1, 0xC)).ToArray();
        HardwareTopology t = HardwareTopology.Create(WindowsTopologyReader.Parse(all, ex, 8));
        Assert.Equal(2, t.NumaNodes.Length);
        Assert.Equal("0-3,64-65", t.NumaNodes[0].Processors.ToString());
        Assert.Equal("66-67", t.NumaNodes[1].Processors.ToString());
    }

    [Fact]
    public void ThirtyTwoBitLayoutAndTruncatedBuffer()
    {
        byte[] buffer = new WindowsBufferBuilder(pointerSize: 4).Cores(0, 0, 4, 2).Cache(3, 0, 8 << 20, 64, (0, 0xFF)).ToArray();
        HardwareTopology t = HardwareTopology.Create(WindowsTopologyReader.Parse(buffer, default, 4));
        Assert.Equal((8, 4, 1), (t.LogicalProcessorCount, t.PhysicalCoreCount, t.L3Domains.Length));

        // A damaged buffer must not throw. The records before the damage stay valid.
        TopologyDescription partial = WindowsTopologyReader.Parse(buffer.AsSpan(0, buffer.Length - 5), default, 4);
        Assert.Equal(4, HardwareTopology.Create(partial).PhysicalCoreCount);
        Assert.True(HardwareTopology.Create(WindowsTopologyReader.Parse(default, default, 8)).IsFallback);
    }
}

public class LinuxReaderTests
{
    [Fact]
    public void SparseContainerIdsAndTwoL3Domains()
    {
        // A container that sees CPUs 4-7 and 20-23 of a larger machine, SMT pairs (n, n+16).
        int[][] cores = [[4, 20], [5, 21], [6, 22], [7, 23]];
        InMemorySysFs fs = Machines.Linux("4-7,20-23", cores, l3Of: cpu => (cpu % 16 < 6 ? "4-5,20-21" : "6-7,22-23", "32768K"));
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.Equal(8, t.LogicalProcessorCount);
        Assert.Equal(4, t.PhysicalCoreCount);
        Assert.True(t.SmtEnabled);
        Assert.Equal(2, t.L3Domains.Length);
        Assert.Equal("6-7,22-23", t.LastL3Domain.Processors.ToString());
        Assert.Equal("6-7", t.LastL3Domain.PrimaryThreads.ToString());
        Assert.Equal(32768L * 1024, t.L3CacheSizeBytes);
        Assert.Equal(48 * 1024, t.L1DataCacheSizeBytes);
        Assert.Equal("4,20", t.ProcessorZeroSiblings.ToString());
        Assert.False(t.TryGetProcessor(0, out _));
        Assert.Equal(-1, t.GetL3DomainIndex(0));
        Assert.Single(t.NumaNodes.ToArray());
    }

    [Fact]
    public void VirtualMachineWithNoL3GetsSyntheticDomains()
    {
        InMemorySysFs fs = Machines.Linux("0-7", Enumerable.Range(0, 8).Select(i => new[] { i }), packageOf: cpu => cpu / 4);
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.Equal(2, t.L3Domains.Length);
        Assert.True(t.L3Domains[0].IsSynthetic);
        Assert.Equal("4-7", t.LastL3Domain.Processors.ToString());
        Assert.Equal(0, t.L3CacheSizeBytes);
        Assert.False(t.HasSplitL3WithinPackage);
        Assert.False(t.IsFallback);
    }

    [Fact]
    public void IntelHybridFromPmuLists()
    {
        IEnumerable<int[]> cores = Enumerable.Range(0, 4).Select(i => new[] { i * 2, i * 2 + 1 }).Concat(Enumerable.Range(8, 8).Select(i => new[] { i }));
        InMemorySysFs fs = Machines.Linux("0-15", cores, l3Of: _ => ("0-15", "24M"))
            .Add("/sys/devices/cpu_core/cpus", "0-7").Add("/sys/devices/cpu_atom/cpus", "8-15");
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.True(t.IsHybrid);
        Assert.Equal("0-7", t.PerformanceProcessors.ToString());
        Assert.Equal(24L * 1024 * 1024, t.L3CacheSizeBytes);
    }

    [Fact]
    public void ArmCapacityClasses()
    {
        InMemorySysFs fs = Machines.Linux("0-7", Enumerable.Range(0, 8).Select(i => new[] { i }));
        for (int cpu = 0; cpu < 8; cpu++) fs.Add($"/sys/devices/system/cpu/cpu{cpu}/cpu_capacity", cpu < 4 ? "430" : cpu < 7 ? "840" : "1024");
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.True(t.IsHybrid);
        Assert.Equal("7", t.PerformanceProcessors.ToString());
        Assert.True(t.TryGetProcessor(5, out LogicalProcessor mid));
        Assert.Equal(1, mid.EfficiencyClass);
    }

    [Fact]
    public void NumaNodesWithMemoryAndDistances()
    {
        InMemorySysFs fs = Machines.Linux("0-7", Enumerable.Range(0, 8).Select(i => new[] { i }), packageOf: cpu => cpu / 4,
                l3Of: cpu => (cpu < 4 ? "0-3" : "4-7", "16M"))
            .Add("/sys/devices/system/node/node0/cpulist", "0-3").Add("/sys/devices/system/node/node0/distance", "10 21")
            .Add("/sys/devices/system/node/node0/meminfo", "Node 0 MemTotal:       65804692 kB\nNode 0 MemFree:        1000 kB")
            .Add("/sys/devices/system/node/node1/cpulist", "4-7").Add("/sys/devices/system/node/node1/distance", "21 10")
            .Add("/sys/devices/system/node/node1/meminfo", "Node 1 MemTotal:       32000000 kB");
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.True(t.IsNuma);
        Assert.Equal(65804692L * 1024, t.NumaNodes[0].TotalMemoryBytes);
        Assert.Equal(new[] { 21, 10 }, t.NumaNodes[1].Distances.ToArray());
        Assert.Equal(1, t.LastL3Domain.NumaNodeIndex);
        Assert.Equal(1, t.FindNumaNodeById(1)!.Index);
        Assert.Equal(1000L * 1024, LinuxTopologyReader.ParseMemInfo(fs.ReadText("/sys/devices/system/node/node0/meminfo"), "MemFree:"));
    }

    [Fact]
    public void MissingSysfsGivesNull() => Assert.Null(LinuxTopologyReader.Read(new InMemorySysFs()));
}

public class PlacementTests
{
    private static PlacementOptions Options(PlacementOptions? o = null) => o ?? PlacementOptions.Default;

    [Fact]
    public void FitsInLastL3UsesPhysicalCoresFirst()
    {
        HardwareTopology t = Machines.DualCcdX3D();
        WorkerPlacement p = t.PlanWorkers(8);
        Assert.True(p.ConfinedToSingleL3Domain);
        Assert.True(p.PhysicalCoresOnly);
        Assert.Equal(1, p.PrimaryL3DomainIndex);
        Assert.Equal("16,18,20,22,24,26,28,30", p.Processors.ToString());

        p = t.PlanWorkers(12);
        Assert.True(p.ConfinedToSingleL3Domain);
        Assert.False(p.PhysicalCoresOnly);
        Assert.Equal("16-31", p.Processors.ToString());
    }

    [Fact]
    public void LargestCachePreferenceSelectsVCacheAndAvoidsProcessorZero()
    {
        HardwareTopology t = Machines.DualCcdX3D();
        WorkerPlacement p = t.PlanWorkers(6, new PlacementOptions { L3Preference = L3Preference.Largest });
        Assert.Equal(0, p.PrimaryL3DomainIndex);
        Assert.Equal("2,4,6,8,10,12,14", p.Processors.ToString());

        // 16 workers need the full domain, with processor 0.
        p = t.PlanWorkers(16, new PlacementOptions { L3Preference = L3Preference.Largest });
        Assert.Equal("0-15", p.Processors.ToString());
        Assert.True(p.ConfinedToSingleL3Domain);
    }

    [Fact]
    public void FillInOrderKeepsPrefixInPrimaryDomain()
    {
        HardwareTopology t = Machines.DualCcdX3D();
        WorkerPlacement p = t.PlanWorkers(24);
        Assert.True(p.SpansMultipleL3Domains);
        for (int i = 0; i < 16; i++) Assert.Equal(1, p.GetL3DomainIndex(i));
        for (int i = 16; i < 24; i++) Assert.Equal(0, p.GetL3DomainIndex(i));
        Assert.Equal("16,18,20,22,24,26,28,30", p.GetProcessors(0).ToString());
        Assert.Equal("16-31", p.GetProcessors(8).ToString());
        Assert.False(p.Processors.Overlaps(t.ProcessorZeroSiblings));

        // All 32 processors are necessary: processor 0 is used, and extra workers share the domains.
        p = t.PlanWorkers(40);
        Assert.Equal("0-31", p.Processors.ToString());
        Assert.Equal(1, p.GetL3DomainIndex(32));
    }

    [Fact]
    public void BalancedDividesByCapacity()
    {
        HardwareTopology t = Machines.DualCcdX3D();
        WorkerPlacement p = t.PlanWorkers(24, new PlacementOptions { Spillover = SpilloverMode.Balanced, AvoidProcessorZero = false });
        int last = 0, first = 0;
        for (int i = 0; i < 24; i++)
        {
            if (p.GetL3DomainIndex(i) == 1) last++;
            else first++;
        }
        Assert.Equal((12, 12), (last, first));
    }

    [Fact]
    public void SpilloverNoneLeavesWorkersUnpinned()
    {
        WorkerPlacement p = Machines.DualCcdX3D().PlanWorkers(24, new PlacementOptions { Spillover = SpilloverMode.None });
        Assert.False(p.IsPinned);
        Assert.True(p.GetProcessors(0).IsEmpty);
        Assert.False(p.TryApplyToCurrentThread(0));
    }

    [Fact]
    public void HybridPrefersPerformanceCores()
    {
        HardwareTopology t = Machines.IntelHybrid();
        WorkerPlacement p = t.PlanWorkers(6);
        Assert.True(p.Processors.IsSubsetOf(t.PerformanceProcessors & t.PrimaryThreads));
        Assert.False(p.Processors.Contains(0));

        p = t.PlanWorkers(16);
        Assert.Equal("0-15", p.Processors.ToString());

        // More workers than P-core threads: E-cores are added, P-core primary threads are first.
        p = t.PlanWorkers(20);
        Assert.True(p.ConfinedToSingleL3Domain);
        Assert.Equal(20, p.WorkerCount);
        Assert.True(p.Processors.Overlaps(t.EfficiencyProcessors));

        Assert.Equal(14, WorkerPlacement.GetSingleDomainCapacity(t));
        Assert.Equal(7, WorkerPlacement.GetSingleDomainCapacity(t, physicalCoresOnly: true));
        Assert.Equal(32, WorkerPlacement.GetSingleDomainCapacity(t, new PlacementOptions { PreferPerformanceCores = false, AvoidProcessorZero = false }));
    }

    [Fact]
    public void NumaNodeAndAllowedSetRestrictThePlan()
    {
        HardwareTopology t = Machines.TwoGroupServer();
        WorkerPlacement p = t.PlanWorkers(100, new PlacementOptions { NumaNodeIndex = 0 });
        Assert.True(p.Processors.IsSubsetOf(t.NumaNodes[0].Processors));
        Assert.True(p.ConfinedToSingleL3Domain);

        p = t.PlanWorkers(4, new PlacementOptions { AllowedProcessors = CpuSet.Parse("8-11,70-71") });
        Assert.Equal("8,10,70-71", p.Processors.ToString());
        Assert.Equal("70", p.GetProcessors(0).ToString());
        Assert.Equal("8,10", p.GetProcessors(3).ToString());
        p = t.PlanWorkers(2, new PlacementOptions { AllowedProcessors = CpuSet.Parse("8-11,70-71") });
        Assert.Equal("70-71", p.Processors.ToString());
        p = t.PlanWorkers(6, new PlacementOptions { AllowedProcessors = CpuSet.Parse("8-11,70-71") });
        Assert.Equal("8-11,70-71", p.Processors.ToString());
        Assert.Equal(1, p.GetL3DomainIndex(0));
        Assert.Equal(0, p.GetL3DomainIndex(5));
    }

    [Fact]
    public void FallbackTopologyIsNeverPinned()
    {
        HardwareTopology t = HardwareTopology.Create(TopologyDescription.CreateFallback(8));
        Assert.True(t.IsFallback);
        Assert.Equal(8, t.LogicalProcessorCount);
        Assert.False(t.PlanWorkers(4).IsPinned);
        Assert.Throws<ArgumentOutOfRangeException>(() => t.PlanWorkers(0));
    }
}

public class ActivationOrderTests
{
    private static HardwareTopology DualCcd()
    {
        var d = new TopologyDescription { Vendor = CpuVendor.Amd };
        CpuSet ccd0 = d.AddCores(firstProcessor: 0, coreCount: 8, threadsPerCore: 2);
        CpuSet ccd1 = d.AddCores(firstProcessor: 16, coreCount: 8, threadsPerCore: 2);
        d.AddCache(3, CacheType.Unified, 32 << 20, 64, ccd0);
        d.AddCache(3, CacheType.Unified, 32 << 20, 64, ccd1);
        return HardwareTopology.Create(d);
    }

    [Fact]
    public void OrderIsLastDomainPhysicalThenSiblingsThenOtherDomain()
    {
        HardwareTopology hw = DualCcd();
        ProcessorSlot[] order = WorkerPlacement.GetActivationOrder(hw);

        Assert.Equal(32, order.Length);
        Assert.Equal(32, order.Select(s => s.ProcessorIndex).Distinct().Count());
        // Slots 0-7: primary threads of the last domain. Slots 8-15: their SMT siblings.
        Assert.All(order[..8], s => Assert.True(s.L3DomainIndex == 1 && s.IsPrimaryThread));
        Assert.All(order[8..16], s => Assert.True(s.L3DomainIndex == 1 && !s.IsPrimaryThread));
        // Slots 16-23: primary threads of the first domain, the core of processor 0 last.
        Assert.All(order[16..24], s => Assert.True(s.L3DomainIndex == 0 && s.IsPrimaryThread));
        Assert.Equal(0, order[23].ProcessorIndex);
        Assert.True(order[23].IsOnProcessorZeroCore);
        // The last slot is the SMT sibling of processor 0.
        Assert.Equal(1, order[31].ProcessorIndex);
        Assert.Equal("16", order[0].ToCpuSet().ToString());
    }

    [Fact]
    public void OrderUsesOnlyAllowedProcessors()
    {
        HardwareTopology hw = DualCcd();
        var options = new PlacementOptions { AllowedProcessors = CpuSet.Parse("0-3,20-21") };
        ProcessorSlot[] order = WorkerPlacement.GetActivationOrder(hw, options);
        // Last domain, then the other domain: primary threads (core of processor 0 last), then SMT siblings.
        Assert.Equal([20, 21, 2, 0, 3, 1], order.Select(s => s.ProcessorIndex).ToArray());
    }

    [Fact]
    public void RelaxedSetExcludesTheCoreOfProcessorZero()
    {
        HardwareTopology hw = DualCcd();
        Assert.Equal("2-31", WorkerPlacement.GetRelaxedProcessors(hw).ToString());
        Assert.Equal("0-1", WorkerPlacement.GetRelaxedProcessors(hw, new PlacementOptions { AllowedProcessors = CpuSet.Parse("0-1") }).ToString());
        Assert.True(WorkerPlacement.GetRelaxedProcessors(HardwareTopology.Create(TopologyDescription.CreateFallback(8))).IsEmpty);
    }

    [Fact]
    public void WorkersInDomainMatchThePlan()
    {
        HardwareTopology hw = DualCcd();
        WorkerPlacement plan = hw.PlanWorkers(24);
        int[] last = plan.GetWorkersInL3Domain(1);
        int[] first = plan.GetWorkersInL3Domain(0);
        Assert.Equal(24, last.Length + first.Length);
        Assert.Equal(16, last.Length);
        Assert.All(last, w => Assert.Equal(1, plan.GetL3DomainIndex(w)));
        Assert.Empty(plan.GetWorkersInL3Domain(7));
    }
}
