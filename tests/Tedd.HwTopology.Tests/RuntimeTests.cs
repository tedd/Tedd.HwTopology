using System.Runtime.CompilerServices;

namespace Tedd.HwTopology.Tests;

/// <summary>Tests that use the real machine. They make weak assertions that are true on all hosts and containers.</summary>
public unsafe class RuntimeTests
{
    [Fact]
    public void CurrentTopologyIsConsistent()
    {
        HardwareTopology t = HardwareTopology.Current;
        Assert.Same(t, HardwareTopology.Current);
        Assert.True(t.LogicalProcessorCount >= 1);
        Assert.True(t.PhysicalCoreCount >= 1 && t.PhysicalCoreCount <= t.LogicalProcessorCount);
        Assert.True(t.L3Domains.Length >= 1);
        Assert.True(t.NumaNodes.Length >= 1);
        Assert.True(t.CacheLineSize is >= 16 and <= 1024);
        Assert.Equal(t.LogicalProcessorCount, t.AllProcessors.Count);

        CpuSet union = CpuSet.Empty;
        int total = 0;
        foreach (L3Domain domain in t.L3Domains)
        {
            Assert.False(domain.Processors.Overlaps(union));
            union |= domain.Processors;
            total += domain.PhysicalCoreCount;
        }
        Assert.Equal(t.AllProcessors, union);
        Assert.Equal(t.PhysicalCoreCount, total);
        foreach (LogicalProcessor p in t.Processors)
        {
            Assert.True(t.L3Domains[p.L3DomainIndex].Processors.Contains(p.Index));
            Assert.True(t.Cores[p.CoreIndex].Processors.Contains(p.Index));
        }
        Assert.NotEmpty(t.Describe());
        Assert.NotEmpty(CpuInfo.Current.ToString());
    }

    [Fact]
    public void AllowedProcessorsAreASubsetOfTheMachine()
    {
        CpuSet allowed = ProcessAffinity.Refresh();
        Assert.False(allowed.IsEmpty);
        Assert.True(allowed.IsSubsetOf(HardwareTopology.Current.AllProcessors));
        Assert.Equal(allowed, ProcessAffinity.Allowed);
    }

    [Fact]
    public void PinScopeRestoresAffinity()
    {
        if (!ThreadAffinity.IsSupported || HardwareTopology.Current.IsFallback) return;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assert.True(ThreadAffinity.TryGetCurrentThread(out CpuSet before));
                CpuSet target = CpuSet.FromIndices(ProcessAffinity.Allowed.Highest);
                using (AffinityScope scope = ThreadAffinity.Pin(target))
                {
                    Assert.True(scope.IsApplied);
                    Assert.True(ThreadAffinity.TryGetCurrentThread(out CpuSet during));
                    Assert.Equal(target, during);
                    Thread.Yield();
                    Assert.Equal(target.Lowest, ThreadAffinity.GetCurrentProcessorIndex());
                }
                Assert.True(ThreadAffinity.TryGetCurrentThread(out CpuSet after));
                Assert.Equal(before, after);
                Assert.False(ThreadAffinity.Pin(CpuSet.Empty).IsApplied);
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public void AlignedAndNumaBuffers()
    {
        using (AlignedBuffer<long> buffer = AlignedBuffer.AllocateCacheAligned<long>(100))
        {
            Assert.Equal(0u, (nuint)buffer.Pointer % (nuint)HardwareTopology.Current.CacheLineSize);
            Assert.Equal(0, buffer.ByteCapacity % buffer.Alignment);
            Assert.True(buffer.Span.IndexOfAnyExcept(0L) < 0);
            buffer[99] = 42;
            Assert.Equal(42, buffer.Span[99]);
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer[100]);
        }
        using (AlignedBuffer<byte> page = AlignedBuffer.AllocatePageAligned<byte>(1))
        {
            Assert.Equal(0u, (nuint)page.Pointer % (nuint)Environment.SystemPageSize);
        }
        Assert.Throws<ArgumentException>(() => AlignedBuffer.Allocate<int>(4, 48));

        NumaNode node = HardwareTopology.Current.NumaNodes[0];
        using (NumaBuffer<int> numa = NumaMemory.Allocate<int>(100_000, node.Id))
        {
            NumaMemory.FirstTouch(numa.Span);
            Assert.True(numa.Span.IndexOfAnyExcept(0) < 0);
            numa.Span[^1] = 7;
            Assert.Equal(7, numa.Span[99_999]);
            Assert.True(numa.ByteCapacity >= 400_000);
        }
        var disposed = AlignedBuffer.Allocate<int>(1, 64);
        disposed.Dispose();
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => disposed.Span.Length);
    }

    [Fact]
    public void CachePaddedHasPaddingOnBothSides()
    {
        Assert.True(Unsafe.SizeOf<CachePadded<long>>() >= 264);
        var padded = new CachePadded<long>(5);
        Assert.Equal(5, padded.Value);
        nint offset = Unsafe.ByteOffset(ref Unsafe.As<CachePadded<long>, byte>(ref padded), ref Unsafe.As<long, byte>(ref padded.Value));
        Assert.Equal(128, offset);
    }
}

public class MemoryInfoTests
{
    private static byte[] MemoryDevice(ushort size, string device, string bank, byte type = 0x1A, ushort speed = 3200)
    {
        byte[] formatted = new byte[0x22];
        formatted[0] = 17;
        formatted[1] = (byte)formatted.Length;
        BitConverter.TryWriteBytes(formatted.AsSpan(0x0C), size);
        formatted[0x10] = 1;
        formatted[0x11] = 2;
        formatted[0x12] = type;
        BitConverter.TryWriteBytes(formatted.AsSpan(0x15), speed);
        BitConverter.TryWriteBytes(formatted.AsSpan(0x20), (ushort)(speed - 200));
        return [.. formatted, .. System.Text.Encoding.ASCII.GetBytes(device), 0, .. System.Text.Encoding.ASCII.GetBytes(bank), 0, 0];
    }

    [Fact]
    public void ParsesMemoryDevicesAndEstimatesChannels()
    {
        byte[] bios = [0, 4, 0, 0, (byte)'X', 0, 0];
        byte[] table =
        [
            .. bios,
            .. MemoryDevice(16384, "DIMM_A1", "BANK 0"),
            .. MemoryDevice(0, "DIMM_A2", "BANK 1"),
            .. MemoryDevice(16384, "DIMM_B1", "BANK 2"),
            .. MemoryDevice(0, "DIMM_B2", "BANK 3"),
            127, 4, 0, 0, 0, 0,
        ];
        var info = new MemoryInfo(MemoryInfo.ParseSmbios(table), available: true);
        Assert.Equal(4, info.SlotCount);
        Assert.Equal(2, info.PopulatedSlotCount);
        Assert.Equal(32L << 30, info.InstalledBytes);
        Assert.Equal(3000, info.ConfiguredSpeedMHz);
        Assert.Equal(2, info.PopulatedChannelCount);
        Assert.Equal("DDR4", info.Modules[0].MemoryTypeName);
        Assert.Equal("BANK 2", info.Modules[2].BankLocator);
    }

    [Theory]
    [InlineData("DIMM 0", "P0 CHANNEL A", "DIMM 1", "P0 CHANNEL A", 1)]
    [InlineData("DIMM 0", "P0 CHANNEL A", "DIMM 0", "P1 CHANNEL A", 2)]
    [InlineData("ChannelA-DIMM0", "BANK 0", "ChannelB-DIMM0", "BANK 2", 2)]
    [InlineData("CPU1_DIMM_A1", "NODE 1", "CPU1_DIMM_A2", "NODE 1", 1)]
    public void ChannelNames(string device1, string bank1, string device2, string bank2, int expected)
    {
        MemoryModule[] modules = [new(device1, bank1, 1 << 30, 0x22, 4800, 4800), new(device2, bank2, 1 << 30, 0x22, 4800, 4800)];
        Assert.Equal(expected, MemoryInfo.EstimateChannels(modules));
    }

    [Fact]
    public void UnknownNamesGiveNoEstimate()
    {
        MemoryModule[] modules = [new("Slot 1", "Board", 1 << 30, 0x1A, 0, 0)];
        Assert.Null(MemoryInfo.EstimateChannels(modules));
        Assert.Null(new MemoryInfo([], available: false).PopulatedChannelCount);
        _ = MemoryInfo.Current.SlotCount;
        Assert.True(MemoryInfo.TotalAvailableBytes > 0);
    }
}
