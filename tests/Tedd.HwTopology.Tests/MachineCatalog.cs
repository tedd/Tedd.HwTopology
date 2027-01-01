namespace Tedd.HwTopology.Tests;

/// <summary>More machines, and a catalog of all machines for tests that must be true on each one.</summary>
internal static class MachineCatalog
{
    private const long MiB = 1024 * 1024;

    /// <summary>Two sockets, 4 CCDs of 8 cores / 16 threads each socket, 4 NUMA nodes each socket (NPS4). 128 processors.</summary>
    public static HardwareTopology EpycNps4()
    {
        var d = new TopologyDescription { Vendor = CpuVendor.Amd };
        for (int ccd = 0; ccd < 8; ccd++)
        {
            CpuSet set = d.AddCores(ccd * 16, 8, 2, packageId: ccd / 4);
            d.AddCache(3, CacheType.Unified, 32 * MiB, 64, set);
            int from = ccd;
            int[] distances = [.. Enumerable.Range(0, 8).Select(to => to == from ? 10 : to / 4 == from / 4 ? 12 : 32)];
            d.AddNumaNode(ccd, set, 64L * 1024 * MiB, distances);
        }
        return HardwareTopology.Create(d);
    }

    /// <summary>Linux numbering: the first threads of all cores are 0-15, the SMT siblings are 16-31. Two L3 domains.</summary>
    public static HardwareTopology InterleavedSmt()
    {
        var d = new TopologyDescription { Vendor = CpuVendor.Amd };
        for (int c = 0; c < 16; c++) d.AddCore(CpuSet.FromIndices(c, c + 16));
        d.AddCache(3, CacheType.Unified, 32 * MiB, 64, CpuSet.Parse("0-7,16-23"));
        d.AddCache(3, CacheType.Unified, 32 * MiB, 64, CpuSet.Parse("8-15,24-31"));
        return HardwareTopology.Create(d);
    }

    /// <summary>
    /// Intel Core Ultra 7 155H: 6 P-cores with SMT (0-11), 8 E-cores (12-19), and 2 low-power E-cores (20-21) on the
    /// SoC tile. The low-power cores have no L3 cache.
    /// </summary>
    public static HardwareTopology IntelLowPowerIsland()
    {
        var d = new TopologyDescription { Vendor = CpuVendor.Intel };
        CpuSet main = d.AddCores(0, 6, 2, efficiencyClass: 2) | d.AddCores(12, 8, 1, efficiencyClass: 1);
        d.AddCores(20, 2, 1, efficiencyClass: 0);
        d.AddCache(3, CacheType.Unified, 24 * MiB, 64, main);
        return HardwareTopology.Create(d);
    }

    /// <summary>A virtual machine with two packages and no cache data.</summary>
    public static HardwareTopology VirtualMachine()
    {
        var d = new TopologyDescription();
        d.AddCores(0, 4, 1, packageId: 0);
        d.AddCores(4, 4, 1, packageId: 1);
        return HardwareTopology.Create(d);
    }

    public static HardwareTopology SingleProcessor()
    {
        var d = new TopologyDescription();
        d.AddCache(3, CacheType.Unified, 8 * MiB, 64, d.AddCores(0, 1));
        return HardwareTopology.Create(d);
    }

    /// <summary>Processor indices that are not consecutive and do not include 0.</summary>
    public static HardwareTopology Sparse()
    {
        var d = new TopologyDescription { Vendor = CpuVendor.Amd };
        d.AddCore(CpuSet.Parse("3,67")).AddCore(CpuSet.Parse("9,73")).AddCore(CpuSet.Parse("130,194"));
        d.AddCache(3, CacheType.Unified, 16 * MiB, 64, CpuSet.Parse("3,9,67,73"));
        d.AddCache(3, CacheType.Unified, 16 * MiB, 64, CpuSet.Parse("130,194"));
        return HardwareTopology.Create(d);
    }

    public static readonly Dictionary<string, Func<HardwareTopology>> All = new()
    {
        ["DualCcdX3D"] = Machines.DualCcdX3D,
        ["IntelHybrid"] = Machines.IntelHybrid,
        ["TwoGroupServer"] = Machines.TwoGroupServer,
        ["EpycNps4"] = EpycNps4,
        ["InterleavedSmt"] = InterleavedSmt,
        ["IntelLowPowerIsland"] = IntelLowPowerIsland,
        ["VirtualMachine"] = VirtualMachine,
        ["SingleProcessor"] = SingleProcessor,
        ["Sparse"] = Sparse,
    };

    public static TheoryData<string> Names => [.. All.Keys];
}
