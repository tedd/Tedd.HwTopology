using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology.Tests;

/// <summary>The readers must accept data that is truncated or damaged.</summary>
public class ReaderRobustnessTests
{
    private static byte[] WindowsBuffer(int pointerSize = 8) => new WindowsBufferBuilder(pointerSize)
        .Cores(0, 0, 4, 2, efficiencyClass: 1).Package((0, 0xFF))
        .Cache(1, 2, 32 * 1024, 64, (0, 0x3)).Cache(1, 1, 32 * 1024, 64, (0, 0x3)).Cache(3, 0, 16 * 1024 * 1024, 64, (0, 0xFF))
        .Numa(0, (0, 0xFF)).ToArray();

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void WindowsBufferTruncatedAtEachLength(int pointerSize)
    {
        byte[] full = WindowsBuffer(pointerSize);
        int previousCores = 0;
        for (int length = 0; length <= full.Length; length++)
        {
            TopologyDescription d = WindowsTopologyReader.Parse(full.AsSpan(0, length), default, pointerSize);
            Assert.InRange(d.Cores.Count, previousCores, 4);
            previousCores = d.Cores.Count;
            if (d.Cores.Count > 0) Assert.False(HardwareTopology.Create(d).AllProcessors.IsEmpty);
        }
        Assert.Equal(4, previousCores);
    }

    [Fact]
    public void WindowsRecordsOfUnknownTypeAreIgnored()
    {
        byte[] unknown = new byte[24];
        BitConverter.TryWriteBytes(unknown.AsSpan(0), 99);
        BitConverter.TryWriteBytes(unknown.AsSpan(4), unknown.Length);
        HardwareTopology t = HardwareTopology.Create(WindowsTopologyReader.Parse([.. unknown, .. WindowsBuffer(), .. unknown], default, 8));
        Assert.Equal(8, t.LogicalProcessorCount);
        Assert.Equal(16L * 1024 * 1024, t.L3CacheSizeBytes);
    }

    [Fact]
    public void WindowsRecordWithZeroSizeStopsTheParser()
    {
        byte[] zero = new byte[16];
        Assert.Empty(WindowsTopologyReader.Parse([.. zero, .. WindowsBuffer()], default, 8).Cores);
    }

    [Fact]
    public void WindowsCoreKeepsEfficiencyClassAndPackage()
    {
        byte[] buffer = new WindowsBufferBuilder().Core(3, (0, 0x1)).Core(7, (1, 0x1)).Package((0, 0x1)).Package((1, 0x1)).ToArray();
        HardwareTopology t = HardwareTopology.Create(WindowsTopologyReader.Parse(buffer, default, 8));
        Assert.Equal((3, 0), (t.Cores[0].EfficiencyClass, t.Cores[0].PackageIndex));
        Assert.Equal((7, 1), (t.Cores[1].EfficiencyClass, t.Cores[1].PackageIndex));
        Assert.Equal("64", t.PerformanceProcessors.ToString());
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("K", 0)]
    [InlineData("abc", 0)]
    [InlineData("-5K", 0)]
    [InlineData("512", 512)]
    [InlineData("48K", 48 * 1024)]
    [InlineData("48k", 48 * 1024)]
    [InlineData("2M", 2 * 1024 * 1024)]
    [InlineData("1G", 1024L * 1024 * 1024)]
    public void LinuxCacheSizes(string? text, long expected) => Assert.Equal(expected, LinuxTopologyReader.ParseSize(text));

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("Node 0 MemFree: 5 kB", 0)]
    [InlineData("Node 0 MemTotal: x kB", 0)]
    [InlineData("Node 0 MemTotal:       32768 kB\nNode 0 MemFree: 5 kB", 32768 * 1024)]
    [InlineData("MemTotal: 7", 7 * 1024)]
    public void LinuxMemInfo(string? text, long expected) => Assert.Equal(expected, LinuxTopologyReader.ParseMemTotal(text));

    [Fact]
    public void LinuxFindsProcessorsFromDirectoriesWhenOnlineIsMissing()
    {
        InMemorySysFs fs = new InMemorySysFs()
            .Add("/sys/devices/system/cpu/cpu0/topology/core_cpus_list", "0,2")
            .Add("/sys/devices/system/cpu/cpu2/topology/core_cpus_list", "0,2")
            .Add("/sys/devices/system/cpu/cpu5/x", "")
            .Add("/sys/devices/system/cpu/cpufreq/x", "")
            .Add("/sys/devices/system/cpu/cpuidle/x", "");
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.Equal("0,2,5", t.AllProcessors.ToString());
        Assert.Equal(2, t.PhysicalCoreCount);
        Assert.Equal("linux-sysfs", t.Source);
    }

    [Fact]
    public void LinuxIgnoresOfflineSiblingsAndDamagedFiles()
    {
        InMemorySysFs fs = Machines.Linux("0-1", [[0, 8], [1, 9]], l3Of: _ => ("0-1,8-9", "junk"))
            .Add("/sys/devices/system/cpu/cpu0/topology/physical_package_id", "-1")
            .Add("/sys/devices/system/cpu/cpu1/topology/physical_package_id", "zz")
            .Add("/sys/devices/system/cpu/cpu0/cache/index3/coherency_line_size", "?")
            .Add("/sys/devices/system/node/node0/cpulist", "0-1,8-9")
            .Add("/sys/devices/system/node/node0/distance", "10 x");
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.Equal("0-1", t.AllProcessors.ToString());
        Assert.False(t.SmtEnabled);
        Assert.Equal(1, t.PackageCount);
        Assert.Equal(0, t.L3CacheSizeBytes);
        Assert.False(t.L3Domains[0].IsSynthetic);
        Assert.Equal("0-1", t.NumaNodes[0].Processors.ToString());
        Assert.True(t.NumaNodes[0].Distances.IsEmpty);
    }

    [Fact]
    public void LinuxThreeCapacityClassesGiveThreeEfficiencyClasses()
    {
        InMemorySysFs fs = Machines.Linux("0-7", Enumerable.Range(0, 8).Select(static c => new[] { c }));
        for (int cpu = 0; cpu < 8; cpu++)
        {
            fs.Add($"/sys/devices/system/cpu/cpu{cpu}/cpu_capacity", cpu < 4 ? "250" : cpu < 7 ? "700" : "1024");
        }
        HardwareTopology t = HardwareTopology.Create(LinuxTopologyReader.Read(fs)!);
        Assert.True(t.IsHybrid);
        Assert.Equal("7", t.PerformanceProcessors.ToString());
        Assert.Equal([0, 1, 2], new[] { t.Cores[0].EfficiencyClass, t.Cores[5].EfficiencyClass, t.Cores[7].EfficiencyClass }.Select(static b => (int)b));
    }

    [Fact]
    public void LinuxEqualCapacitiesAreNotHybrid()
    {
        InMemorySysFs fs = Machines.Linux("0-1", [[0], [1]]);
        fs.Add("/sys/devices/system/cpu/cpu0/cpu_capacity", "1024").Add("/sys/devices/system/cpu/cpu1/cpu_capacity", "1024");
        Assert.False(HardwareTopology.Create(LinuxTopologyReader.Read(fs)!).IsHybrid);
    }

    [Fact]
    public void SmbiosTruncatedAtEachLengthAndRandomData()
    {
        byte[] device = new byte[0x22];
        device[0] = 17;
        device[1] = 0x22;
        device[0x0C] = 0x00;
        device[0x0D] = 0x40;
        device[0x10] = 1;
        device[0x11] = 9; // A string number that does not exist.
        byte[] table = [.. device, (byte)'A', 0, 0, .. device, 0, 0, 127, 4, 0, 0, 0, 0];
        for (int length = 0; length <= table.Length; length++) Assert.InRange(MemoryInfo.ParseSmbios(table.AsSpan(0, length)).Length, 0, 2);

        MemoryModule[] modules = MemoryInfo.ParseSmbios(table);
        Assert.Equal(2, modules.Length);
        Assert.Equal(("A", ""), (modules[0].DeviceLocator, modules[0].BankLocator));
        Assert.Equal("", modules[1].DeviceLocator);

        var random = new Random(11);
        byte[] noise = new byte[400];
        for (int i = 0; i < 2000; i++)
        {
            random.NextBytes(noise);
            noise[0] = 17;
            noise[1] = (byte)random.Next(4, 60);
            _ = MemoryInfo.ParseSmbios(noise);
        }
    }
}
