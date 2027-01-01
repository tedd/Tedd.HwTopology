using System.Runtime.InteropServices;

namespace Tedd.HwTopology.Tests;

/// <summary>Tests of OS functions. All affinity changes are on threads that the test owns.</summary>
public unsafe class MachineRuntimeTests
{
    private static bool CanPin => ThreadAffinity.IsSupported && !HardwareTopology.Current.IsFallback;

    private static void OnThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { failure = e; }
        });
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    [Fact]
    public void ConcurrentFirstReadsGiveOneInstance()
    {
        var seen = new HardwareTopology[32];
        Parallel.For(0, seen.Length, i => seen[i] = HardwareTopology.Current);
        Assert.All(seen, static t => Assert.Same(HardwareTopology.Current, t));
        Assert.Same(CpuInfo.Current, CpuInfo.Current);
        Assert.Same(MemoryInfo.Current, MemoryInfo.Current);
    }

    [Fact]
    public void DiscoverGivesANewEqualTopology()
    {
        HardwareTopology again = HardwareTopology.Discover();
        Assert.NotSame(HardwareTopology.Current, again);
        Assert.Equal(HardwareTopology.Current.AllProcessors, again.AllProcessors);
        Assert.Equal(HardwareTopology.Current.L3Domains.Length, again.L3Domains.Length);
        Assert.Equal(HardwareTopology.Current.PhysicalCoreCount, again.PhysicalCoreCount);
    }

    [Fact]
    public void PinToEachAllowedProcessor()
    {
        if (!CanPin) return;
        foreach (int cpu in ProcessAffinity.Allowed)
        {
            OnThread(() =>
            {
                using AffinityScope scope = ThreadAffinity.Pin(CpuSet.FromIndices(cpu));
                Assert.True(scope.IsApplied);
                Assert.Equal(cpu, ThreadAffinity.GetCurrentProcessorIndex());
                HardwareTopology t = HardwareTopology.Current;
                Assert.Equal(t.GetL3DomainIndex(cpu), t.GetCurrentL3Domain()!.Index);
                Assert.Equal(t.GetNumaNodeIndex(cpu), t.GetCurrentNumaNode()!.Index);
            });
        }
    }

    [Fact]
    public void NestedScopesRestoreInSequence()
    {
        if (!CanPin) return;
        OnThread(() =>
        {
            CpuSet low = CpuSet.FromIndices(ProcessAffinity.Allowed.Lowest), high = CpuSet.FromIndices(ProcessAffinity.Allowed.Highest);
            AffinityScope outer = ThreadAffinity.Pin(low);
            AffinityScope inner = ThreadAffinity.Pin(high);
            Assert.True(ThreadAffinity.TryGetCurrentThread(out CpuSet now));
            Assert.Equal(high, now);
            inner.Dispose();
            Assert.True(ThreadAffinity.TryGetCurrentThread(out now));
            Assert.Equal(low, now);
            inner.Dispose(); // The second call does nothing.
            Assert.True(ThreadAffinity.TryGetCurrentThread(out now));
            Assert.Equal(low, now);
            outer.Dispose();
        });
    }

    [Fact]
    public void ResetGivesAllAllowedProcessors()
    {
        if (!CanPin) return;
        OnThread(() =>
        {
            CpuSet allowed = ProcessAffinity.Allowed;
            Assert.True(ThreadAffinity.TrySetCurrentThread(CpuSet.FromIndices(allowed.Lowest)));
            Assert.True(ThreadAffinity.TryResetCurrentThread());
            Assert.True(ThreadAffinity.TryGetCurrentThread(out CpuSet now));
            Assert.True(now.IsSubsetOf(allowed));
            if (allowed.TryGetSingleGroup(out _, out _)) Assert.Equal(allowed, now);
        });
    }

    [Fact]
    public void ProcessorsThatDoNotExistAreRefused()
    {
        OnThread(() =>
        {
            bool had = ThreadAffinity.TryGetCurrentThread(out CpuSet before);
            Assert.False(ThreadAffinity.TrySetCurrentThread(CpuSet.FromIndices(4095)));
            Assert.False(ThreadAffinity.TrySetCurrentThread(CpuSet.Empty));
            Assert.Equal(had, ThreadAffinity.TryGetCurrentThread(out CpuSet after));
            Assert.Equal(before, after);
        });
    }

    [Fact]
    public void APlanForThisMachineUsesAllowedProcessorsAndCanBeApplied()
    {
        WorkerPlacement plan = HardwareTopology.Current.PlanWorkers(2);
        Assert.True(plan.Processors.IsSubsetOf(ProcessAffinity.Allowed));
        if (!CanPin) return;
        for (int w = 0; w < plan.WorkerCount; w++)
        {
            int worker = w;
            OnThread(() =>
            {
                using AffinityScope scope = plan.Pin(worker);
                Assert.True(scope.IsApplied);
                Assert.True(plan.GetProcessors(worker).Contains(ThreadAffinity.GetCurrentProcessorIndex()));
            });
            OnThread(() => Assert.True(plan.TryApplyToCurrentThread(worker)));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(4096)]
    [InlineData(65536)]
    public void AlignedBufferAlignment(int alignment)
    {
        foreach (int length in new[] { 0, 1, 7, 64, 5000 })
        {
            using AlignedBuffer<int> buffer = AlignedBuffer.Allocate<int>(length, alignment);
            Assert.Equal(0u, (nuint)buffer.Pointer % (nuint)alignment);
            Assert.Equal(length, buffer.Length);
            Assert.Equal(length, buffer.Span.Length);
            Assert.True(buffer.ByteCapacity >= length * 4L && buffer.ByteCapacity > 0);
            Assert.Equal(0, buffer.ByteCapacity % alignment);
            Assert.False(buffer.Span.ContainsAnyExcept(0));
        }
    }

    [Fact]
    public void AlignedBufferArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AlignedBuffer.Allocate<int>(-1, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => AlignedBuffer.Allocate<int>(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AlignedBuffer.Allocate<int>(1, -64));
        Assert.Throws<ArgumentException>(() => AlignedBuffer.Allocate<int>(1, 3));
        using AlignedBuffer<int> buffer = AlignedBuffer.Allocate<int>(2, 64);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer[2]);
    }

    [Fact]
    public void NumaBuffers()
    {
        int page = Environment.SystemPageSize;
        foreach (int node in new[] { HardwareTopology.Current.NumaNodes[0].Id, 1000, 5000 })
        {
            // A node that does not exist gives memory with no node preference.
            using NumaBuffer<byte> buffer = NumaMemory.Allocate<byte>(page + 1, node);
            Assert.Equal(node, buffer.NodeId);
            Assert.Equal(0u, (nuint)buffer.Pointer % (nuint)page);
            Assert.Equal(2L * page, buffer.ByteCapacity);
            Assert.False(buffer.Span.ContainsAnyExcept((byte)0));
            buffer.Span.Fill(0xA5);
            NumaMemory.FirstTouch(buffer.Span);
            Assert.False(buffer.Span.ContainsAnyExcept((byte)0xA5));
        }
        using NumaBuffer<long> empty = NumaMemory.AllocateOnCurrentNode<long>(0);
        Assert.Equal((0, (long)page), (empty.Length, empty.ByteCapacity));
        empty.Dispose();
        empty.Dispose();
        Assert.Throws<ObjectDisposedException>(() => empty.Span.Length);
        NumaMemory.FirstTouch(Span<int>.Empty);
        Assert.Throws<ArgumentOutOfRangeException>(() => NumaMemory.Allocate<int>(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NumaMemory.Allocate<int>(1, -1));
    }

    [Fact]
    public void FreeNodeMemory()
    {
        Assert.False(NumaMemory.TryGetAvailableBytes(-1, out long none));
        Assert.Equal(0, none);
        Assert.False(NumaMemory.TryGetAvailableBytes(60_000, out _));
        bool available = NumaMemory.TryGetAvailableBytes(HardwareTopology.Current.NumaNodes[0].Id, out long bytes);
        if (OperatingSystem.IsWindows()) Assert.True(available);
        Assert.Equal(available, bytes > 0);
    }

    [Fact]
    public void CpuFeaturesAreConsistent()
    {
        CpuInfo cpu = CpuInfo.Current;
        Assert.Equal(RuntimeInformation.ProcessArchitecture, cpu.Architecture);
        Assert.True(cpu.Has(CpuFeatures.None));
        if (cpu.Architecture == Architecture.X64)
        {
            Assert.True(cpu.Has(CpuFeatures.Sse2));
            Assert.Equal(12, cpu.VendorString.Length);
            Assert.True(cpu.Family > 0);
        }
        if (cpu.Architecture == Architecture.Arm64)
        {
            Assert.True(cpu.Has(CpuFeatures.AdvSimd));
            Assert.Equal((CpuVendor.Arm, ""), (cpu.Vendor, cpu.VendorString));
        }
        if (cpu.Has(CpuFeatures.Avx2)) Assert.True(cpu.Has(CpuFeatures.Avx | CpuFeatures.Sse42));
        Assert.Contains(cpu.MaxVectorBits, new[] { 0, 128, 256, 512 });
        Assert.Contains(cpu.Architecture.ToString(), cpu.ToString());
    }
}

public class MemoryModuleTests
{
    private static MemoryModule Module(long size, int speed = 0, int configured = 0, string device = "DIMM_A1", string bank = "") =>
        new(device, bank, size, 0x22, speed, configured);

    [Theory]
    [InlineData(0x18, "DDR3")]
    [InlineData(0x1A, "DDR4")]
    [InlineData(0x1E, "LPDDR4")]
    [InlineData(0x22, "DDR5")]
    [InlineData(0x23, "LPDDR5")]
    [InlineData(2, "Type 2")]
    public void TypeNames(int type, string expected) => Assert.Equal(expected, new MemoryModule("", "", 1, type, 0, 0).MemoryTypeName);

    [Fact]
    public void TheSpeedIsTheLowestKnownSpeedOfInstalledModules()
    {
        var info = new MemoryInfo([Module(1, 6000, 5600), Module(2, 5200), Module(4), Module(0, 100, 100)], available: true);
        Assert.Equal((5200, 3, 7L, 4), (info.ConfiguredSpeedMHz, info.PopulatedSlotCount, info.InstalledBytes, info.SlotCount));
    }

    [Fact]
    public void EmptySlotsGiveNoChannelData()
    {
        Assert.Null(MemoryInfo.EstimateChannels([]));
        Assert.Null(MemoryInfo.EstimateChannels([Module(0)]));
        Assert.Equal(1, MemoryInfo.EstimateChannels([Module(1), Module(0, device: "Slot 9")]));
    }

    [Theory]
    [InlineData(0x4000, 0u, 16384L * 1024 * 1024)]
    [InlineData(0x7FFF, 65536u, 64L * 1024 * 1024 * 1024)]
    [InlineData(0x8200, 0u, 512L * 1024)]
    [InlineData(0xFFFF, 0u, 0L)]
    [InlineData(0, 0u, 0L)]
    public void SizeFields(int size, uint extended, long expected)
    {
        byte[] device = new byte[0x22];
        device[0] = 17;
        device[1] = 0x22;
        BitConverter.TryWriteBytes(device.AsSpan(0x0C), (ushort)size);
        BitConverter.TryWriteBytes(device.AsSpan(0x15), ushort.MaxValue);
        BitConverter.TryWriteBytes(device.AsSpan(0x1C), extended);
        BitConverter.TryWriteBytes(device.AsSpan(0x20), ushort.MaxValue);
        MemoryModule module = Assert.Single(MemoryInfo.ParseSmbios([.. device, 0, 0]));
        Assert.Equal((expected, 0, 0), (module.SizeBytes, module.SpeedMHz, module.ConfiguredSpeedMHz));
        Assert.Equal(expected > 0, module.IsPopulated);
    }
}
