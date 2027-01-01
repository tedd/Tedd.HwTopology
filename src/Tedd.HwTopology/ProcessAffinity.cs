using System.Runtime.InteropServices;
using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology;

/// <summary>
/// The logical processors that this process can use (process affinity, Windows job limits of the primary group,
/// Linux cpuset / <c>taskset</c>).
/// </summary>
/// <remarks>
/// This value is not a hardware fact: an administrator or a container runtime can change it while the process runs.
/// The library thus keeps it apart from <see cref="HardwareTopology"/>. <see cref="Allowed"/> is a cached snapshot;
/// call <see cref="Refresh"/> when a new read is necessary.
/// </remarks>
public static unsafe class ProcessAffinity
{
    private sealed class Box(CpuSet value)
    {
        public readonly CpuSet Value = value;
    }

    private static volatile Box? s_allowed;

    /// <summary>The cached set of allowed processors. The first read does the OS query.</summary>
    public static CpuSet Allowed => (s_allowed ?? RefreshBox()).Value;

    /// <summary>The number of allowed processors.</summary>
    public static int AllowedCount => Allowed.Count;

    /// <summary>Reads the allowed processors from the OS again, updates the cache, and returns the new set.</summary>
    public static CpuSet Refresh() => RefreshBox().Value;

    private static Box RefreshBox()
    {
        var box = new Box(Read(HardwareTopology.Current));
        s_allowed = box;
        return box;
    }

    /// <summary>Reads the allowed processors from the OS. The result is a subset of the topology. It is never empty.</summary>
    internal static CpuSet Read(HardwareTopology topology)
    {
        CpuSet all = topology.AllProcessors;
        CpuSet allowed = CpuSet.Empty;
        try
        {
            if (OperatingSystem.IsWindows()) allowed = ReadWindows(all);
            else if (OperatingSystem.IsLinux()) allowed = ReadLinux();
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            allowed = CpuSet.Empty;
        }

        allowed &= all;
        return allowed.IsEmpty ? all : allowed;
    }

    private static CpuSet ReadWindows(CpuSet all)
    {
        nint process = NativeMethods.CurrentProcess;
        ushort groupCount = 0;
        NativeMethods.GetProcessGroupAffinity(process, ref groupCount, null);
        if (groupCount == 0) groupCount = 1;

        ushort* groups = stackalloc ushort[groupCount];
        if (!NativeMethods.GetProcessGroupAffinity(process, ref groupCount, groups))
        {
            groupCount = 1;
            groups[0] = 0;
        }

        if (groupCount == 1)
        {
            // The process mask is valid only for a process in one group.
            return NativeMethods.GetProcessAffinityMask(process, out nuint mask, out _) && mask != 0
                ? CpuSet.FromGroupMask(groups[0], mask)
                : CpuSet.FromGroupMask(groups[0], all.GetGroupMask(groups[0]));
        }

        // A multi-group process can use all processors of its groups.
        var builder = new CpuSet.Builder();
        for (int i = 0; i < groupCount; i++) builder.Add(CpuSet.FromGroupMask(groups[i], all.GetGroupMask(groups[i])));
        return builder.ToCpuSet();
    }

    // The main thread (thread id = process id) carries the process-wide mask. The calling thread can be pinned.
    private static CpuSet ReadLinux() => LinuxAffinity.TryGet(Environment.ProcessId, out CpuSet set) ? set : CpuSet.Empty;
}

/// <summary>Linux <c>sched_getaffinity</c> / <c>sched_setaffinity</c> with a mask of the necessary size.</summary>
internal static unsafe class LinuxAffinity
{
    internal static bool TryGet(int threadId, out CpuSet set)
    {
        // The kernel refuses a buffer that is smaller than its CPU mask. Increase the size until the call is accepted.
        for (int bytes = 128; bytes <= 8192; bytes *= 2)
        {
            ulong[] words = new ulong[bytes / 8];
            fixed (ulong* ptr = words)
            {
                if (NativeMethods.SchedGetAffinity(threadId, (nuint)bytes, (byte*)ptr) == 0)
                {
                    set = CpuSet.FromWords(words);
                    return !set.IsEmpty;
                }
            }
            const int EINVAL = 22;
            if (Marshal.GetLastPInvokeError() != EINVAL) break;
        }
        set = CpuSet.Empty;
        return false;
    }

    internal static bool TrySet(CpuSet set)
    {
        ReadOnlySpan<ulong> words = set.Words;
        if (words.IsEmpty) return false;
        fixed (ulong* ptr = words)
        {
            return NativeMethods.SchedSetAffinity(0, (nuint)(words.Length * 8), (byte*)ptr) == 0;
        }
    }
}
