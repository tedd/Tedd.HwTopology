namespace Tedd.HwTopology.Tests;

public class HardwareTopologyTests
{
    public static TheoryData<string> Names => MachineCatalog.Names;

    /// <summary>Facts that must agree on each machine.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void CollectionsSetsAndLookupsAgree(string name)
    {
        HardwareTopology t = MachineCatalog.All[name]();
        Assert.Equal(t.AllProcessors.Count, t.LogicalProcessorCount);
        Assert.Equal(t.PrimaryThreads.Count, t.PhysicalCoreCount);
        Assert.Equal(t.AllProcessors, t.PerformanceProcessors | t.EfficiencyProcessors);
        Assert.False(t.PerformanceProcessors.Overlaps(t.EfficiencyProcessors));
        Assert.Equal(t.IsHybrid, !t.EfficiencyProcessors.IsEmpty);
        Assert.True(t.ProcessorZeroSiblings.Contains(t.AllProcessors.Lowest));

        CpuSet cores = CpuSet.Empty;
        for (int i = 0; i < t.Cores.Length; i++)
        {
            PhysicalCore core = t.Cores[i];
            Assert.Equal(i, core.Index);
            Assert.False(core.Processors.Overlaps(cores));
            Assert.Equal(core.Processors.Lowest, core.PrimaryProcessor);
            Assert.Equal(core.Processors.Count, core.ThreadCount);
            cores |= core.Processors;
        }
        Assert.Equal(t.AllProcessors, cores);

        CpuSet domains = CpuSet.Empty;
        for (int i = 0; i < t.L3Domains.Length; i++)
        {
            L3Domain domain = t.L3Domains[i];
            Assert.Equal(i, domain.Index);
            Assert.False(domain.Processors.Overlaps(domains));
            Assert.Equal(domain.Processors & t.PrimaryThreads, domain.PrimaryThreads);
            Assert.Equal(domain.Processors & t.PerformanceProcessors, domain.PerformanceProcessors);
            Assert.Equal(domain.Processors.Count, domain.LogicalProcessorCount);
            Assert.Equal(domain.Processors.Contains(0), domain.ContainsProcessorZero);
            if (i > 0) Assert.True(domain.Processors.Lowest > t.L3Domains[i - 1].Processors.Lowest);
            domains |= domain.Processors;
        }
        Assert.Equal(t.AllProcessors, domains);
        Assert.Same(t.L3Domains[0], t.FirstL3Domain);
        Assert.Same(t.L3Domains[^1], t.LastL3Domain);

        int previous = -1;
        foreach (LogicalProcessor p in t.Processors)
        {
            Assert.True(p.Index > previous);
            previous = p.Index;
            Assert.Equal(p.Index, p.Group * 64 + p.GroupNumber);
            Assert.True(t.TryGetProcessor(p.Index, out LogicalProcessor found));
            Assert.Equal(p, found);
            Assert.Equal(p.L3DomainIndex, t.GetL3DomainIndex(p.Index));
            Assert.Equal(p.NumaNodeIndex, t.GetNumaNodeIndex(p.Index));
            Assert.True(t.L3Domains[p.L3DomainIndex].Processors.Contains(p.Index));
            Assert.True(t.Cores[p.CoreIndex].Processors.Contains(p.Index));
            Assert.Equal(t.PrimaryThreads.Contains(p.Index), p.IsPrimaryThread);
            Assert.Equal(t.PerformanceProcessors.Contains(p.Index), p.IsPerformanceCore);
            Assert.InRange(p.PackageIndex, 0, t.PackageCount - 1);
        }
        Assert.Contains(t.Source, t.Describe());
        Assert.Contains($"{t.LogicalProcessorCount} logical", t.ToString());
    }

    [Fact]
    public void LookupsForUnknownProcessors()
    {
        HardwareTopology t = MachineCatalog.Sparse();
        foreach (int index in new[] { -1, 0, 4, 195, int.MaxValue, int.MinValue })
        {
            Assert.False(t.TryGetProcessor(index, out LogicalProcessor p));
            Assert.Equal(default, p);
            Assert.Equal(-1, t.GetL3DomainIndex(index));
            Assert.Equal(-1, t.GetNumaNodeIndex(index));
            Assert.Null(t.FindCache(index, 3));
        }
        Assert.Equal("3,67", t.ProcessorZeroSiblings.ToString());
        Assert.Equal(4, t.ProcessorGroupCount);
    }

    [Fact]
    public void EpycDerivedFacts()
    {
        HardwareTopology t = MachineCatalog.EpycNps4();
        Assert.Equal((2, 8, 8), (t.PackageCount, t.L3Domains.Length, t.NumaNodes.Length));
        Assert.True(t.IsNuma && t.HasMultipleL3Domains && t.HasSplitL3WithinPackage && t.HasInfinityFabricBoundary);
        Assert.False(t.HasAsymmetricL3Cache);
        Assert.Equal(8L * 32 * 1024 * 1024, t.TotalL3CacheBytes);
        Assert.Equal(7, t.LargestL3Domain.Index); // A tie gives the last domain.
        Assert.Equal(1, t.L3Domains[4].PackageIndex);
        Assert.Equal([32, 32, 32, 32, 12, 10, 12, 12], t.NumaNodes[5].Distances.ToArray());
    }

    [Fact]
    public void LowPowerCoresWithNoL3GetASyntheticDomain()
    {
        HardwareTopology t = MachineCatalog.IntelLowPowerIsland();
        Assert.Equal(2, t.L3Domains.Length);
        Assert.Equal(("0-19", false), (t.L3Domains[0].Processors.ToString(), t.L3Domains[0].IsSynthetic));
        Assert.Equal(("20-21", true), (t.L3Domains[1].Processors.ToString(), t.L3Domains[1].IsSynthetic));
        Assert.Equal(0, t.LargestL3Domain.Index);
        Assert.False(t.HasSplitL3WithinPackage);
        Assert.False(t.HasAsymmetricL3Cache);
        Assert.Equal("0-11", t.PerformanceProcessors.ToString());
    }

    [Fact]
    public void VirtualMachineGetsOneDomainForEachPackage()
    {
        HardwareTopology t = MachineCatalog.VirtualMachine();
        Assert.Equal(["0-3", "4-7"], t.L3Domains.ToArray().Select(static d => d.Processors.ToString()));
        Assert.All(t.L3Domains.ToArray(), static d => Assert.True(d.IsSynthetic));
        Assert.Equal(64, t.CacheLineSize);
        Assert.Equal((0L, 0L, 0L, 0L), (t.L1DataCacheSizeBytes, t.L2CacheSizeBytes, t.L3CacheSizeBytes, t.TotalL3CacheBytes));
        Assert.Contains("(synthetic)", t.Describe());
    }

    [Fact]
    public void AProcessorBelongsToTheFirstCoreThatClaimsIt()
    {
        var d = new TopologyDescription();
        d.AddCore(CpuSet.Parse("0-1")).AddCore(CpuSet.Parse("1-2")).AddCore(CpuSet.Parse("1")).AddCore(CpuSet.Empty);
        HardwareTopology t = HardwareTopology.Create(d);
        Assert.Equal(["0-1", "2"], t.Cores.ToArray().Select(static c => c.Processors.ToString()));
    }

    [Fact]
    public void DuplicateCachesKeepTheLargestSize()
    {
        var d = new TopologyDescription();
        CpuSet all = d.AddCores(0, 2);
        d.AddCache(3, CacheType.Unified, 1000, 64, all).AddCache(3, CacheType.Unified, 2000, 64, all | CpuSet.FromIndices(50))
            .AddCache(3, CacheType.Unified, 500, 64, all).AddCache(2, CacheType.Unified, 1, 64, CpuSet.FromIndices(50));
        HardwareTopology t = HardwareTopology.Create(d);
        CacheDescriptor cache = Assert.Single(t.Caches.ToArray());
        Assert.Equal((2000L, "0-1"), (cache.SizeBytes, cache.SharedBy.ToString()));
    }

    [Fact]
    public void FindCacheSelectsTheType()
    {
        var d = new TopologyDescription();
        CpuSet all = d.AddCores(0, 1, 2);
        d.AddCache(1, CacheType.Instruction, 1, 32, all).AddCache(1, CacheType.Data, 2, 128, all).AddCache(2, CacheType.Unified, 3, 64, all)
            .AddCache(4, CacheType.Unified, 4, 64, all);
        HardwareTopology t = HardwareTopology.Create(d);
        Assert.Equal(2, t.FindCache(1, 1)!.SizeBytes);
        Assert.Equal(1, t.FindCache(1, 1, instruction: true)!.SizeBytes);
        Assert.Equal(3, t.FindCache(1, 2, instruction: true)!.SizeBytes);
        Assert.Null(t.FindCache(1, 3));
        Assert.Equal(4, t.FindCache(1, 4)!.SizeBytes);
        Assert.Equal(128, t.CacheLineSize);
        Assert.True(t.L3Domains[0].IsSynthetic);
    }

    [Fact]
    public void NumaNodesAreSortedAndMemoryOnlyNodesAreKept()
    {
        var d = new TopologyDescription();
        CpuSet all = d.AddCores(0, 4);
        d.AddNumaNode(8, CpuSet.Empty, 99, [20, 10]).AddNumaNode(2, all, 50, [10, 20, 30]);
        HardwareTopology t = HardwareTopology.Create(d);
        Assert.Equal([2, 8], t.NumaNodes.ToArray().Select(static n => n.Id));
        Assert.False(t.IsNuma);
        Assert.True(t.NumaNodes[0].Distances.IsEmpty); // Three distances for two nodes are not valid.
        Assert.Equal([20, 10], t.NumaNodes[1].Distances.ToArray());
        Assert.Same(t.NumaNodes[1], t.FindNumaNodeById(8));
        Assert.Null(t.FindNumaNodeById(1));
        Assert.Equal(0, t.GetNumaNodeIndex(3));
    }

    [Fact]
    public void PackageIdsBecomeConsecutiveIndices()
    {
        var d = new TopologyDescription();
        d.AddCores(0, 1, packageId: 36);
        d.AddCores(1, 1, packageId: 7);
        HardwareTopology t = HardwareTopology.Create(d);
        Assert.Equal(2, t.PackageCount);
        Assert.Equal([0, 1], t.Cores.ToArray().Select(static c => c.PackageIndex));
    }

    [Fact]
    public void InfinityFabricNeedsAmdAndASplitPackage()
    {
        static HardwareTopology Make(CpuVendor vendor, int secondPackage)
        {
            var d = new TopologyDescription { Vendor = vendor };
            d.AddCache(3, CacheType.Unified, 1, 64, d.AddCores(0, 2));
            d.AddCache(3, CacheType.Unified, 1, 64, d.AddCores(2, 2, packageId: secondPackage));
            return HardwareTopology.Create(d);
        }
        Assert.True(Make(CpuVendor.Amd, 0).HasInfinityFabricBoundary);
        Assert.False(Make(CpuVendor.Amd, 1).HasInfinityFabricBoundary);
        Assert.False(Make(CpuVendor.Intel, 0).HasInfinityFabricBoundary);
        Assert.True(Make(CpuVendor.Intel, 0).HasSplitL3WithinPackage);
    }

    [Fact]
    public void EmptyAndFallbackDescriptionsGiveAnEstimate()
    {
        HardwareTopology empty = HardwareTopology.Create(new TopologyDescription());
        Assert.True(empty.IsFallback);
        Assert.Equal(Environment.ProcessorCount, empty.LogicalProcessorCount);
        HardwareTopology one = HardwareTopology.Create(TopologyDescription.CreateFallback(0));
        Assert.Equal(1, one.LogicalProcessorCount);
        Assert.Equal("fallback", one.Source);
        Assert.Contains("(estimate)", one.Describe());
        Assert.Throws<ArgumentNullException>(() => HardwareTopology.Create(null!));
    }

    [Fact]
    public void AChangeOfTheDescriptionDoesNotChangeTheTopology()
    {
        var d = new TopologyDescription();
        d.AddCores(0, 2);
        HardwareTopology t = HardwareTopology.Create(d);
        d.AddCores(2, 2);
        Assert.Equal(2, t.LogicalProcessorCount);
    }
}
