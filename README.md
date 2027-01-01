# Tedd.HwTopology

Hardware topology discovery and placement for .NET 10. One library for the standard lookups that performance code
needs to understand the hardware and act on it.

- **Discover**: logical processors, physical cores, SMT, hybrid P/E-cores, L1/L2/L3 caches, L3 domains (AMD CCDs),
  packages, NUMA nodes, processor groups above 64 CPUs, CPU vendor and SIMD support, installed memory modules.
- **Decide**: put communicating worker threads in one L3 domain, away from logical processor 0, on P-cores and on
  physical cores first, with controlled spillover when the load is larger than one domain.
- **Act**: pin dedicated threads (and put the affinity back), allocate cache-line-aligned and NUMA-local buffers,
  pad per-thread data against false sharing.

Direct OS calls: `GetLogicalProcessorInformationEx` and related Win32 functions on Windows, `sysfs` and `libc` on
Linux. No dependencies. NativeAOT compatible. Results are cached after the first lookup.

Documentation: <https://tedd.github.io/Tedd.HwTopology/> · AI agent instructions: [AI-USAGE.md](AI-USAGE.md)

## Quick start

```
dotnet add package Tedd.HwTopology
```

```csharp
using Tedd.HwTopology;

HardwareTopology hw = HardwareTopology.Current;       // OS query one time, then cached
Console.Write(hw.Describe());

// 8 communicating workers in the last L3 domain, physical cores first.
WorkerPlacement plan = hw.PlanWorkers(8);
for (int i = 0; i < plan.WorkerCount; i++)
{
    int worker = i;
    new Thread(() =>
    {
        plan.TryApplyToCurrentThread(worker);         // best-effort, never throws
        RunWorker(worker);
    }) { IsBackground = true }.Start();
}

// Buffers and counters with no false sharing.
using AlignedBuffer<float> samples = AlignedBuffer.AllocateCacheAligned<float>(1 << 20);
var counters = new CachePadded<long>[plan.WorkerCount];
```

Output of `hw.Describe()` on an AMD Ryzen 9 5950X (Windows):

```text
Source: windows, vendor: Amd
Logical processors: 32, physical cores: 16, packages: 1, groups: 1
SMT: True, hybrid: False, NUMA: False, split L3 in package: True, Infinity Fabric boundary: True, asymmetric L3: False
Cache line: 64 B, L1d: 32 KiB, L2: 512 KiB, L3: 32768 KiB (total 65536 KiB)
  L3[0] cpus=0-15 cores=8 size=32768 KiB node=0
  L3[1] cpus=16-31 cores=8 size=32768 KiB node=0
  Node[0] cpus=0-31 memory=130976 MiB
```

## Why L3 domains

Threads that share queues, atomics and metadata exchange cache lines. In one L3 domain that exchange stays in the
shared cache. Between L3 domains of one AMD package it goes across the Infinity Fabric interconnect, and between
sockets across the socket link. The OS also runs most timer, interrupt and DPC work on logical processor 0, which
adds tail latency to threads there. The default policy of this library is thus: the last L3 domain first, all workers
in one domain while they fit, and a controlled spillover when they do not.

This is a hypothesis for each workload. Measure it. `PlacementOptions` has the contrasts that you need: first
domain, largest cache (X3D), physical cores only, no pinning.

## Parts

| Type | Function |
| --- | --- |
| `HardwareTopology` | Immutable machine snapshot. `Current` is cached. Lookups by processor index are array reads. |
| `CpuSet` | Immutable set of logical processors with no 64-processor limit. Prints and parses Linux cpulist format. |
| `ProcessAffinity` | The processors that the process can use. Cached, with `Refresh()`. |
| `WorkerPlacement`, `PlacementOptions` | Thread placement plans. |
| `ThreadAffinity`, `AffinityScope` | Pin the calling thread, read its affinity, put it back. |
| `AlignedBuffer<T>`, `CachePadded<T>` | Cache-line-aligned and page-aligned native buffers, padding against false sharing. |
| `NumaMemory`, `NumaBuffer<T>` | NUMA-local allocation, free memory of a node, first-touch helper. |
| `CpuInfo` | Vendor, brand, family/model, SIMD support (from the .NET intrinsics), hypervisor flag. |
| `MemoryInfo` | SMBIOS memory modules, speed, and an estimate of populated channels. |
| `TopologyDescription` | Make a synthetic topology for unit tests. |

## Platform support

| Data | Windows | Linux | Other |
| --- | --- | --- | --- |
| Cores, SMT, caches, L3 domains, packages | `GetLogicalProcessorInformationEx` | `/sys/devices/system/cpu` | Estimate (`IsFallback`) |
| Hybrid cores | `EfficiencyClass` | `cpu_capacity`, `cpu_core` / `cpu_atom` PMU lists | No |
| NUMA nodes | `RelationNumaNode(Ex)` | `/sys/devices/system/node` (memory, distances) | One node |
| Process affinity | `GetProcessGroupAffinity`, `GetProcessAffinityMask` | `sched_getaffinity` (includes cpuset) | All processors |
| Thread affinity | `SetThreadGroupAffinity`, CPU-set masks for multi-group sets | `sched_setaffinity` | Not supported |
| NUMA allocation | `VirtualAllocExNuma` | `mmap` + `mbind` system call | Page-aligned memory, not bound |
| Memory modules | `GetSystemFirmwareTable` | `/sys/firmware/dmi/tables/DMI` (root) | No |

Limits: memory channels are an estimate from firmware slot names. The Infinity Fabric flag is derived (AMD vendor and
more than one L3 domain in a package). A virtual machine can report a synthetic topology. Windows does not report
total memory for each NUMA node.

## Origin

The code unifies five independent implementations of the same L3-aware placement technique:

| Project | Previous type | Equivalent here |
| --- | --- | --- |
| Tedd.Voxtree | `VoxelHardwareTopology`, `VoxelL3Domain` | `HardwareTopology`, `L3Domain`, `FillInOrder` placement, `AffinityScope` |
| Tedd.RTree | `L3Topology` | `HardwareTopology`, `PlanWorkers`, `ThreadAffinity.TryResetCurrentThread` |
| Tedd.Forcecraft | `CpuTopology`, `ShardAffinityPlan` | `HardwareTopology`, `WorkerPlacement`, `GetSingleDomainCapacity`, `ProcessorZeroSiblings` |
| Tedd.QUICLY | `CpuTopology`, `ProcessorMask`, `ShardPlacement` | `HardwareTopology`, `CpuSet`, `SpilloverMode.Balanced` |
| Tedd.FastNoise | `HardwareTopology.WorkerSlots` | `WorkerPlacement.GetActivationOrder` (one processor for each worker), or `WorkerPlacement.Workers` with `FillInOrder` |

Corrections in the unified code: Linux uses the kernel list of online CPUs (sparse and container CPU ids), CPU sets
have no 64-bit limit on Linux, process affinity is apart from the cached machine facts, and NUMA is included.
Those projects are not changed by this repository.

## Build and test

```powershell
dotnet test tests/Tedd.HwTopology.Tests -c Release
```

```powershell
dotnet run --project samples/HwInfo -c Release
```

The tests contain fixtures for a dual-CCD X3D CPU, an Intel hybrid CPU, a two-group server with more than 64
processors, NUMA, sparse container CPU ids and a VM with no L3 cache.

## License

Apache-2.0.
