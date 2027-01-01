# Changelog

## 0.1.2

- Fixed: on a CPU with cores that have no L3 cache (for example the low-power E-cores of Intel Core Ultra), the default
  plan, the activation order and the single-domain capacity selected those cores first. They are now
  the preferred cores only when no domain with an L3 cache is available.
- Fixed: `WorkerPlacement.PrimaryL3DomainIndex` is -1 when the plan is not pinned (`SpilloverMode.None`), and is the
  domain of worker 0 when the preferred domain contains only the core of processor 0.
- Fixed: a damaged record size in the Windows topology buffer stops the parser and does not cause an exception.

## 0.1.1

- First version. Topology discovery for Windows and Linux (cores, SMT, hybrid cores, caches, L3 domains, packages,
  NUMA nodes, processor groups), process and thread affinity, worker placement, cache-aligned and NUMA-local buffers,
  CPU identification, SMBIOS memory modules.
