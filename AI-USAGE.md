# Tedd.HwTopology — instructions for AI coding agents

Read this file before you write code that uses `Tedd.HwTopology`, or before you write hardware-detection code by hand
in a .NET project. It tells you what the library is for, when to use it, and the rules that keep the result correct.

- Package id: `Tedd.HwTopology` (`dotnet add package Tedd.HwTopology`), namespace `Tedd.HwTopology`, .NET 10, Windows and Linux, NativeAOT compatible.
- Source: <https://github.com/tedd/Tedd.HwTopology>

## 1. What the library is for

Use it when .NET code must know the hardware or act on it:

| Need | Use |
| --- | --- |
| Count physical cores, SMT threads, packages, processor groups | `HardwareTopology.Current` |
| Find L3 (last-level) cache domains, AMD CCDs, cache sizes, cache line size | `HardwareTopology.Current.L3Domains`, `.Caches`, `.CacheLineSize` |
| Detect Intel P/E-cores or Arm big.LITTLE | `.IsHybrid`, `.PerformanceProcessors`, `.EfficiencyProcessors` |
| Detect a multi-CCD AMD CPU (Infinity Fabric boundary), asymmetric X3D cache | `.HasInfinityFabricBoundary`, `.HasAsymmetricL3Cache`, `.LargestL3Domain` |
| Find NUMA nodes, node memory, node distances | `.NumaNodes`, `.IsNuma`, `NumaMemory` |
| Know which CPUs the process can use (affinity, container cpuset) | `ProcessAffinity.Allowed` |
| Decide where worker threads run | `topology.PlanWorkers(n, options)` |
| Pin a dedicated thread and put the affinity back | `ThreadAffinity.Pin(set)` |
| Allocate cache-line-aligned, page-aligned or NUMA-local buffers | `AlignedBuffer`, `NumaMemory`, `CachePadded<T>` |
| CPU vendor, model, SIMD support | `CpuInfo.Current` |
| Installed DIMMs, memory speed, estimate of populated memory channels | `MemoryInfo.Current` |

Do not write new P/Invoke code for `GetLogicalProcessorInformationEx`, `SetThreadGroupAffinity`, `sched_setaffinity`,
`/sys/devices/system/cpu` or `/sys/devices/system/node`. This library contains that code, with tests for hardware that
you do not have (dual-CCD X3D, Intel hybrid, more than 64 CPUs, multi-node NUMA, sparse container CPU ids, VMs).

Do not use it when:

- `Environment.ProcessorCount` is sufficient (for example a default degree of parallelism with no pinning).
- You only need SIMD dispatch in a hot path. Use `Avx2.IsSupported`, `Vector256.IsHardwareAccelerated` and similar
  directly: the JIT makes them constants. `CpuInfo.Features` is for logs, diagnostics and configuration.

## 2. Mental model

There are four layers. Keep them apart.

1. **Machine facts** — `HardwareTopology`, `CpuInfo`, `MemoryInfo`. Read one time, cached for the process, immutable.
   The first access to `.Current` does the OS query (some hundred microseconds to some milliseconds). Each later
   access returns the same object. Lookups by processor index are array reads and do not allocate.
2. **Process limits** — `ProcessAffinity.Allowed`. Cached, but it can change while the process runs. Call
   `ProcessAffinity.Refresh()` when you must have a new value.
3. **Policy** — `WorkerPlacement` makes a plan from layers 1 and 2. It does not change thread state.
4. **Actions** — `ThreadAffinity`, `AlignedBuffer`, `NumaMemory` change thread affinity or allocate memory.

Processor identity: each logical processor has one **global index**. On Windows it is `group * 64 + number`. On Linux
it is the kernel CPU id. `CpuSet` is an immutable set of global indices with no 64-processor limit. An empty `CpuSet`
means "no explicit affinity".

L3 domains are sorted by lowest processor index. `LastL3Domain` is the most distant from logical processor 0.
It can have no L3 cache (`IsSynthetic`): use `PlanWorkers` to select processors for threads.

## 3. Rules

1. **Never hardcode** core counts, masks, CCD layouts or "CPU 16-31". Get all of them from the topology.
2. **Pin only threads that you own**: threads that you made with `new Thread(...)` for one job. Do not pin thread-pool
   threads, `Task.Run` bodies, `async` continuations or the threads of your caller. The affinity stays on the thread.
3. **All affinity calls are best-effort.** They return `false` and do not throw. Code must be correct when pinning fails.
4. **Do not pin when `topology.IsFallback` is true.** `PlanWorkers` already returns an unpinned plan in that case.
5. **A worker set is a set of permitted processors**, not one processor. Let the OS scheduler select the processor
   in the set. Pin to one processor only for measurements.
6. **Do not cache `ProcessAffinity.Allowed` in your own static field.** Read it from the library.
7. **Measure.** Placement policy is a hypothesis. Compare unpinned, first-L3, last-L3 (logical and physical-only) and
   spillover before you keep a policy. Virtual machines often report a synthetic topology
   (`CpuInfo.Current.IsHypervisorPresent`).
8. **Dispose native buffers.** `AlignedBuffer<T>` and `NumaBuffer<T>` hold native memory. Do not use `Span` or
   `Pointer` after `Dispose`.
9. `MemoryInfo.PopulatedChannelCount` is an **estimate** from firmware slot names, and `null` when there is no data.
   On Linux, SMBIOS data usually needs root. Do not make correctness depend on it.
10. `HasInfinityFabricBoundary` is a **derived** fact (AMD vendor and more than one L3 domain in a package). No OS
    interface reports the interconnect directly.

## 4. Recipes

### Report the hardware

```csharp
using Tedd.HwTopology;

HardwareTopology hw = HardwareTopology.Current;
Console.WriteLine(CpuInfo.Current);      // brand, family, model, vector width
Console.Write(hw.Describe());            // cores, caches, L3 domains, NUMA nodes
int physical = hw.PhysicalCoreCount;
bool smt = hw.SmtEnabled;
int line = hw.CacheLineSize;             // 64 on x86, 64 or 128 on Arm64
long l3 = hw.L3CacheSizeBytes;           // largest L3 instance
```

### Select a degree of parallelism that stays in one L3 domain

```csharp
int dop = Math.Min(workItems, WorkerPlacement.GetSingleDomainCapacity(hw, physicalCoresOnly: true));
```

### Start dedicated workers in the last L3 domain

```csharp
WorkerPlacement plan = HardwareTopology.Current.PlanWorkers(workerCount);   // default policy

for (int i = 0; i < workerCount; i++)
{
    int worker = i;
    new Thread(() =>
    {
        plan.TryApplyToCurrentThread(worker);   // false = not pinned; continue
        RunWorker(worker);
    }) { IsBackground = true, Name = $"worker-{worker}" }.Start();
}
```

Default policy: all workers in the last L3 domain when they fit; P-cores before E-cores; one thread for each core
before SMT siblings; not on the core of processor 0 when other processors are sufficient; when the workers do not
fit, fill the last domain fully and continue with the previous domain.

### Change the policy

```csharp
var options = new PlacementOptions
{
    L3Preference = L3Preference.Largest,        // X3D: working set larger than the small L3
    Spillover = SpilloverMode.Balanced,         // all workers active at the same time
    PreferPhysicalCores = true,
    AvoidProcessorZero = true,
    NumaNodeIndex = null,                       // or one node index
};
WorkerPlacement plan = hw.PlanWorkers(24, options);
```

- `SpilloverMode.FillInOrder` (default): workers `0..k-1` are in the primary domain for each `k` that fits. Use it
  for pools that start workers in index sequence as load increases.
- `SpilloverMode.Balanced`: the smallest number of domains, workers divided in proportion to capacity.
- `SpilloverMode.None`: no pinning when the workers do not fit in one domain.

### Pin temporarily and put the affinity back

```csharp
using (ThreadAffinity.Pin(hw.PlanWorkers(1).Processors))
{
    RunMeasurement();
}   // previous affinity is back
```

### Wake a helper in the L3 domain of the caller

```csharp
int domain = hw.GetL3DomainIndex(ThreadAffinity.GetCurrentProcessorIndex());   // array read, -1 = unknown
```

### Start one-processor workers in the best sequence

```csharp
ProcessorSlot[] order = WorkerPlacement.GetActivationOrder(hw);   // best processor first
// Worker k uses order[k]: last L3 domain physical cores, then its SMT siblings, then the other domains.
ThreadAffinity.TrySetCurrentThread(order[worker].ToCpuSet());
```

### Wake helpers that share the L3 cache of the caller

```csharp
int[] helpers = plan.GetWorkersInL3Domain(domain);   // make this table one time for each domain
```

### Leave the L3 domain when a different process saturates it

```csharp
CpuSet wide = WorkerPlacement.GetRelaxedProcessors(hw);   // all allowed processors, not the core of processor 0
ThreadAffinity.TrySetCurrentThread(wide);
```

### No false sharing

```csharp
// Per-thread counters: each value has its own cache lines.
var counters = new CachePadded<long>[workerCount];
counters[worker].Value++;

// A buffer that starts and ends on a cache-line boundary.
using AlignedBuffer<float> data = AlignedBuffer.AllocateCacheAligned<float>(length);
Span<float> span = data.Span;
```

### NUMA-local memory

```csharp
if (hw.IsNuma)
{
    NumaNode node = hw.NumaNodes[nodeIndex];
    using NumaBuffer<byte> buffer = NumaMemory.Allocate<byte>(bytes, node.Id);   // node is a preference
    WorkerPlacement plan = hw.PlanWorkers(n, new PlacementOptions { NumaNodeIndex = node.Index });
}

// Alternative for managed or existing memory: initialize it on the thread that will use it.
NumaMemory.FirstTouch(span);
```

Use `NumaNode.Id` (OS node number) for `NumaMemory`. Use `NumaNode.Index` for `PlacementOptions.NumaNodeIndex` and
for the `NumaNodes` span.

### Unit tests with hardware that you do not have

```csharp
var d = new TopologyDescription { Vendor = CpuVendor.Amd };
CpuSet ccd0 = d.AddCores(firstProcessor: 0, coreCount: 8, threadsPerCore: 2);
CpuSet ccd1 = d.AddCores(firstProcessor: 16, coreCount: 8, threadsPerCore: 2);
d.AddCache(3, CacheType.Unified, 96 << 20, 64, ccd0);
d.AddCache(3, CacheType.Unified, 32 << 20, 64, ccd1);
HardwareTopology x3d = HardwareTopology.Create(d);

WorkerPlacement plan = x3d.PlanWorkers(8);   // uses all processors of the description, not the real process affinity
```

Write your own code against a `HardwareTopology` parameter (default `HardwareTopology.Current`) so that tests can
supply a description.

## 5. Behavior that you must know

| Situation | Result |
| --- | --- |
| OS source not available (sandbox, macOS, unknown OS) | `IsFallback = true`, one core for each processor, one synthetic L3 domain, plans are not pinned |
| Some cores have no L3 cache (low-power E-cores of Intel Core Ultra) | These cores get a synthetic domain. It is not the preferred domain while a domain with an L3 cache is available (exception: `L3Preference.First`) |
| VM reports no L3 cache | One synthetic L3 domain for each package (`L3Domain.IsSynthetic`), cache size 0 |
| Windows with more than 64 logical processors | Global indices above 63; a set in one group uses `SetThreadGroupAffinity`; a set in more than one group uses CPU-set masks (Windows 11 / Server 2022 and later), or gives `false` |
| Container with a cpuset, `taskset`, Windows process affinity | `ProcessAffinity.Allowed` is smaller than the machine; plans use only allowed processors |
| Homogeneous CPU | `IsHybrid = false`, `PerformanceProcessors` = all processors |
| More workers than processors | The extra workers share the domains in rotation |
| Cache size or line size not reported | 0 for sizes; `CacheLineSize` is 64 |
| Windows NUMA node total memory, more than one node | `NumaNode.TotalMemoryBytes = 0` (not reported); use `NumaMemory.TryGetAvailableBytes` |

## 6. API summary

```text
HardwareTopology   Current | Discover() | Create(TopologyDescription)
                   Processors, Cores, Caches, L3Domains, NumaNodes            (ReadOnlySpan)
                   AllProcessors, PrimaryThreads, PerformanceProcessors,
                   EfficiencyProcessors, ProcessorZeroSiblings                 (CpuSet)
                   LogicalProcessorCount, PhysicalCoreCount, PackageCount, ProcessorGroupCount
                   SmtEnabled, IsHybrid, IsNuma, IsFallback, HasMultipleL3Domains,
                   HasAsymmetricL3Cache, HasSplitL3WithinPackage, HasInfinityFabricBoundary
                   CacheLineSize, L1DataCacheSizeBytes, L2CacheSizeBytes, L3CacheSizeBytes, TotalL3CacheBytes
                   FirstL3Domain, LastL3Domain, LargestL3Domain
                   TryGetProcessor, GetL3DomainIndex, GetNumaNodeIndex, GetCurrentL3Domain,
                   GetCurrentNumaNode, FindCache, FindNumaNodeById, PlanWorkers, Describe
L3Domain           Index, Processors, PrimaryThreads, PerformanceProcessors, CacheSizeBytes, LineSizeBytes,
                   PackageIndex, NumaNodeIndex, IsHybrid, IsSynthetic, ContainsProcessorZero
NumaNode           Index, Id, Processors, TotalMemoryBytes, Distances
CpuSet             Parse, FromRange, FromIndices, FromGroupMask, FromWords, Count, Lowest, Highest, Contains,
                   Intersect (&), Union (|), Except, Overlaps, IsSubsetOf, TakeLowest, GetGroupMask,
                   TryGetSingleGroup, ToArray, ToString (Linux cpulist format), foreach
ProcessAffinity    Allowed, AllowedCount, Refresh()
ThreadAffinity     IsSupported, Pin, TrySetCurrentThread, TryGetCurrentThread, TryResetCurrentThread,
                   GetCurrentProcessorIndex
WorkerPlacement    Plan, GetSingleDomainCapacity, GetActivationOrder, GetRelaxedProcessors, Workers, GetProcessors,
                   GetL3DomainIndex, GetWorkersInL3Domain, Processors, IsPinned, ConfinedToSingleL3Domain,
                   SpansMultipleL3Domains, PhysicalCoresOnly, PrimaryL3DomainIndex, TryApplyToCurrentThread, Pin
ProcessorSlot      ProcessorIndex, L3DomainIndex, IsPrimaryThread, IsOnProcessorZeroCore, EfficiencyClass, ToCpuSet
PlacementOptions   L3Preference, PreferPerformanceCores, PreferPhysicalCores, AvoidProcessorZero, Spillover,
                   NumaNodeIndex, AllowedProcessors
AlignedBuffer      Allocate, AllocateCacheAligned, AllocatePageAligned  -> AlignedBuffer<T> (Span, Pointer, Dispose)
NumaMemory         Allocate, AllocateOnCurrentNode, TryGetAvailableBytes, FirstTouch -> NumaBuffer<T>
CachePadded<T>     Value
CpuInfo            Current: Vendor, Brand, Family, Model, Stepping, Architecture, Features, Has, MaxVectorBits,
                   PreferredVectorBits, IsHypervisorPresent, ReportsHybrid
MemoryInfo         Current: Modules, SlotCount, PopulatedSlotCount, InstalledBytes, ConfiguredSpeedMHz,
                   PopulatedChannelCount, IsModuleDataAvailable; static TotalAvailableBytes
```

## 7. Replace hand-written topology code

When you find one of these patterns in a project, replace it with the library and delete the local P/Invoke code.

| Hand-written code | Replacement |
| --- | --- |
| `GetLogicalProcessorInformationEx(RelationCache)` parser, `L3Domain` struct with `ulong` masks | `HardwareTopology.Current.L3Domains` |
| `(ushort Group, ulong Mask)` pairs | `CpuSet` (`FromGroupMask`, `GetGroupMask`, `TryGetSingleGroup`) |
| `TryGetLastL3Confinement(shardCount, ...)` / `PopCount(mask) >= shardCount` | `hw.PlanWorkers(shardCount).ConfinedToSingleL3Domain` |
| `SelectShardPlacement`, `BuildWorkerAffinities`, `WorkerSlots` | `hw.PlanWorkers(n, options)` and `plan.GetProcessors(i)` |
| `WorkerSlots` / `CoreSlot`, `BuildPhysicalFirstWorkerOrder` (one processor for each worker) | `WorkerPlacement.GetActivationOrder(hw)` |
| `TryBuildCallerLocalL3Maps` | `hw.GetL3DomainIndex(cpu)` and `plan.GetWorkersInL3Domain(domain)` |
| `GetRelaxedMaskAvoidingCore0` | `WorkerPlacement.GetRelaxedProcessors(hw)` |
| `ComputeLastL3WorkerCapacity`, `CanConfineToLastL3` | `WorkerPlacement.GetSingleDomainCapacity(hw)` |
| `SelectInteractiveWorkerAffinity` | `hw.PlanWorkers(1).GetProcessors(0)` |
| `Core0LogicalMask` | `hw.ProcessorZeroSiblings` |
| `SetThreadGroupAffinity` / `sched_setaffinity` wrappers | `ThreadAffinity.TrySetCurrentThread`, `ThreadAffinity.Pin` |
| `GetProcessAffinityMask` / `sched_getaffinity` | `ProcessAffinity.Allowed` |
| Loop `for cpu in 0..Environment.ProcessorCount` over sysfs | Not necessary. The library reads the kernel online list and handles sparse ids |
| `[StructLayout(Size = 64)]` padding structs | `CachePadded<T>` |
| `NativeMemory.AlignedAlloc(n, 64)` with manual free | `AlignedBuffer.AllocateCacheAligned<T>(n)` |
