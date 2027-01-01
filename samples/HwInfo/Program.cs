// Prints all data that Tedd.HwTopology reads on this machine, then does a placement and allocation self-check.
using Tedd.HwTopology;

HardwareTopology topology = HardwareTopology.Current;
Console.WriteLine(CpuInfo.Current);
Console.WriteLine($"Features: {CpuInfo.Current.Features}");
Console.WriteLine();
Console.Write(topology.Describe());
Console.WriteLine($"Allowed processors: {ProcessAffinity.Allowed} ({ProcessAffinity.AllowedCount})");
Console.WriteLine($"Current processor: {ThreadAffinity.GetCurrentProcessorIndex()}, L3 domain: {topology.GetCurrentL3Domain()?.Index}, NUMA node: {topology.GetCurrentNumaNode()?.Id}");
Console.WriteLine();

MemoryInfo memory = MemoryInfo.Current;
Console.WriteLine($"Memory: available to process {MemoryInfo.TotalAvailableBytes / (1024 * 1024)} MiB, SMBIOS data: {memory.IsModuleDataAvailable}");
if (memory.IsModuleDataAvailable)
{
    Console.WriteLine($"  Slots: {memory.PopulatedSlotCount}/{memory.SlotCount} populated, installed {memory.InstalledBytes / (1024 * 1024)} MiB, {memory.ConfiguredSpeedMHz} MT/s, populated channels (estimate): {memory.PopulatedChannelCount?.ToString() ?? "unknown"}");
    foreach (MemoryModule module in memory.Modules)
    {
        Console.WriteLine($"  [{module.DeviceLocator} / {module.BankLocator}] {(module.IsPopulated ? $"{module.SizeBytes / (1024 * 1024)} MiB {module.MemoryTypeName}" : "empty")}");
    }
}
foreach (NumaNode node in topology.NumaNodes)
{
    if (NumaMemory.TryGetAvailableBytes(node.Id, out long free)) Console.WriteLine($"  Node {node.Id} free: {free / (1024 * 1024)} MiB");
}
Console.WriteLine();

foreach (int workers in (int[])[1, 4, 8, 16, 24, 32, 48])
{
    WorkerPlacement plan = topology.PlanWorkers(workers);
    Console.WriteLine($"Plan {workers,2}: pinned={plan.IsPinned} singleL3={plan.ConfinedToSingleL3Domain} physicalOnly={plan.PhysicalCoresOnly} primaryL3={plan.PrimaryL3DomainIndex} cpus={plan.Processors}");
}
Console.WriteLine($"Single-domain capacity: {WorkerPlacement.GetSingleDomainCapacity(topology)} logical, {WorkerPlacement.GetSingleDomainCapacity(topology, physicalCoresOnly: true)} physical");

var thread = new Thread(() =>
{
    WorkerPlacement plan = topology.PlanWorkers(2);
    using (AffinityScope scope = plan.Pin(0))
    {
        ThreadAffinity.TryGetCurrentThread(out CpuSet now);
        Thread.Yield();
        Console.WriteLine($"Pin: applied={scope.IsApplied} affinity={now} running on {ThreadAffinity.GetCurrentProcessorIndex()}");
    }
    ThreadAffinity.TryGetCurrentThread(out CpuSet after);
    Console.WriteLine($"After scope: affinity={after}");
});
thread.Start();
thread.Join();

using (AlignedBuffer<long> aligned = AlignedBuffer.AllocateCacheAligned<long>(1000))
unsafe
{
    aligned.Span.Fill(7);
    Console.WriteLine($"Aligned buffer: address % {aligned.Alignment} = {(nuint)aligned.Pointer % (nuint)aligned.Alignment}, capacity {aligned.ByteCapacity} B");
}
using (NumaBuffer<byte> numa = NumaMemory.Allocate<byte>(1 << 20, topology.NumaNodes[^1].Id))
{
    NumaMemory.FirstTouch(numa.Span);
    numa.Span[^1] = 1;
    Console.WriteLine($"NUMA buffer: node {numa.NodeId}, bound={numa.IsNodeBound}, {numa.ByteCapacity} B");
}
