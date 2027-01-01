using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology.Tests;

/// <summary>Regression tests for planner and reader defects in version 0.1.1.</summary>
public class PlannerContractTests
{
    [Fact]
    public void APlanThatIsNotPinnedHasNoPrimaryDomain()
    {
        WorkerPlacement plan = Machines.DualCcdX3D().PlanWorkers(24, new PlacementOptions { Spillover = SpilloverMode.None });
        Assert.False(plan.IsPinned);
        Assert.Equal(-1, plan.PrimaryL3DomainIndex);
    }

    [Theory]
    [InlineData(SpilloverMode.FillInOrder)]
    [InlineData(SpilloverMode.Balanced)]
    public void ThePrimaryDomainIsTheDomainOfTheFirstWorker(SpilloverMode mode)
    {
        // The preferred domain has only the core of processor 0. The planner removes that core, thus the domain gets no worker.
        WorkerPlacement plan = Machines.DualCcdX3D().PlanWorkers(4, new PlacementOptions
        {
            L3Preference = L3Preference.First,
            Spillover = mode,
            AllowedProcessors = CpuSet.Parse("0-1,16-23"),
        });
        Assert.Equal(1, plan.GetL3DomainIndex(0));
        Assert.Equal(1, plan.PrimaryL3DomainIndex);
    }

    [Theory]
    [InlineData(L3Preference.Last)]
    [InlineData(L3Preference.Largest)]
    public void CoresWithNoL3CacheAreNotThePreferredDomain(L3Preference preference)
    {
        HardwareTopology t = MachineCatalog.IntelLowPowerIsland();
        var options = new PlacementOptions { L3Preference = preference };
        WorkerPlacement plan = t.PlanWorkers(2, options);
        Assert.Equal(0, plan.PrimaryL3DomainIndex);
        Assert.True(plan.Processors.IsSubsetOf(t.PerformanceProcessors), plan.Processors.ToString());
        Assert.Equal(0, WorkerPlacement.GetActivationOrder(t, options)[0].L3DomainIndex);
        Assert.Equal(10, WorkerPlacement.GetSingleDomainCapacity(t, options));

        // When only the low-power cores are allowed, they are used.
        Assert.Equal("20-21", t.PlanWorkers(2, options with { AllowedProcessors = CpuSet.Parse("20-21") }).Processors.ToString());
    }

    [Fact]
    public void AVeryLargeRecordSizeStopsTheWindowsParser()
    {
        byte[] bad = new byte[16];
        BitConverter.TryWriteBytes(bad.AsSpan(4), int.MaxValue);
        byte[] buffer = [.. new WindowsBufferBuilder().Cores(0, 0, 2, 1).ToArray(), .. bad];
        Assert.Equal(2, WindowsTopologyReader.Parse(buffer, default, 8).Cores.Count);
    }
}
