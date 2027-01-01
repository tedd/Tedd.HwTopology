using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology;

/// <summary>
/// Sets and reads the processor affinity of the calling OS thread.
/// </summary>
/// <remarks>
/// <para>Use these functions only on threads that your code owns (dedicated worker threads). Do not change the
/// affinity of thread-pool threads or of threads of the caller: the change stays on the thread after your work ends.</para>
/// <para>All functions are best-effort. They return false and do not throw when the OS refuses the operation.</para>
/// </remarks>
public static unsafe class ThreadAffinity
{
    /// <summary>True when the OS has a thread affinity interface that this library can use (Windows, Linux).</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>
    /// Returns the global index of the logical processor on which the calling thread runs at this moment.
    /// The value is exact at the time of the call (<c>GetCurrentProcessorNumberEx</c> / <c>sched_getcpu</c>),
    /// but the OS can move the thread immediately after.
    /// </summary>
    public static int GetCurrentProcessorIndex()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                NativeMethods.ProcessorNumber number;
                NativeMethods.GetCurrentProcessorNumberEx(&number);
                return (number.Group << 6) | number.Number;
            }
            if (OperatingSystem.IsLinux())
            {
                int cpu = NativeMethods.SchedGetCpu();
                if (cpu >= 0) return cpu;
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
        }
        return Thread.GetCurrentProcessorId();
    }

    /// <summary>Restricts the calling thread to the given processors. An empty set is not applied and gives false.</summary>
    public static bool TrySetCurrentThread(CpuSet processors) => TrySetCore(processors, out _);

    /// <summary>Gets the affinity of the calling thread. On Windows, the result is the affinity in the primary group of the thread.</summary>
    public static bool TryGetCurrentThread(out CpuSet processors)
    {
        processors = CpuSet.Empty;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                NativeMethods.GroupAffinity affinity;
                if (!NativeMethods.GetThreadGroupAffinity(NativeMethods.CurrentThread, &affinity)) return false;
                processors = CpuSet.FromGroupMask(affinity.Group, affinity.Mask);
                return !processors.IsEmpty;
            }
            if (OperatingSystem.IsLinux()) return LinuxAffinity.TryGet(0, out processors);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
        }
        return false;
    }

    /// <summary>Sets the affinity of the calling thread to all processors that the process can use.</summary>
    public static bool TryResetCurrentThread()
    {
        CpuSet allowed = ProcessAffinity.Allowed;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // Remove a CPU-set selection from a multi-group pin. The call does not exist before Windows 11.
                NativeMethods.SetThreadSelectedCpuSetMasks(NativeMethods.CurrentThread, null, 0);
            }
            catch (EntryPointNotFoundException)
            {
            }
            // A Windows thread has one primary group. Restore the part of the allowed set in the current group.
            if (!allowed.TryGetSingleGroup(out _, out _) && TryGetCurrentThread(out CpuSet current) && current.TryGetSingleGroup(out int group, out _))
            {
                allowed = CpuSet.FromGroupMask(group, allowed.GetGroupMask(group));
            }
        }
        return TrySetCore(allowed, out _);
    }

    /// <summary>
    /// Restricts the calling thread to the given processors and returns a scope that puts back the previous affinity
    /// when it is disposed. When the set is empty or the OS refuses the operation, the scope does nothing.
    /// </summary>
    /// <example><code>
    /// using (ThreadAffinity.Pin(HardwareTopology.Current.PlanWorkers(1).Processors))
    /// {
    ///     RunWorkerLoop();
    /// }
    /// </code></example>
    public static AffinityScope Pin(CpuSet processors)
    {
        Thread.BeginThreadAffinity();
        bool applied = TrySetCore(processors, out Restore restore);
        return new AffinityScope(applied, restore);
    }

    internal enum RestoreKind : byte
    {
        None,
        WindowsGroupAffinity,
        WindowsCpuSetMasks,
        LinuxSet,
    }

    internal struct Restore
    {
        public RestoreKind Kind;
        public NativeMethods.GroupAffinity Previous;
        public CpuSet PreviousSet;
    }

    private static bool TrySetCore(CpuSet processors, out Restore restore)
    {
        restore = default;
        if (processors.IsEmpty) return false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (processors.TryGetSingleGroup(out int group, out ulong mask))
                {
                    if (nuint.Size == 4 && mask > uint.MaxValue) return false;
                    var desired = new NativeMethods.GroupAffinity { Group = (ushort)group, Mask = (nuint)mask };
                    NativeMethods.GroupAffinity previous;
                    if (!NativeMethods.SetThreadGroupAffinity(NativeMethods.CurrentThread, &desired, &previous)) return false;
                    restore = new Restore { Kind = RestoreKind.WindowsGroupAffinity, Previous = previous };
                    return true;
                }

                // More than one processor group: CPU-set masks (Windows 11 / Server 2022 and later).
                ReadOnlySpan<ulong> words = processors.Words;
                NativeMethods.GroupAffinity* masks = stackalloc NativeMethods.GroupAffinity[words.Length];
                ushort count = 0;
                for (int g = 0; g < words.Length; g++)
                {
                    if (words[g] == 0) continue;
                    masks[count++] = new NativeMethods.GroupAffinity { Group = (ushort)g, Mask = (nuint)words[g] };
                }
                if (!NativeMethods.SetThreadSelectedCpuSetMasks(NativeMethods.CurrentThread, masks, count)) return false;
                restore = new Restore { Kind = RestoreKind.WindowsCpuSetMasks };
                return true;
            }

            if (OperatingSystem.IsLinux())
            {
                bool hadPrevious = LinuxAffinity.TryGet(0, out CpuSet previous);
                if (!LinuxAffinity.TrySet(processors)) return false;
                restore = new Restore { Kind = hadPrevious ? RestoreKind.LinuxSet : RestoreKind.None, PreviousSet = previous };
                return true;
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            // Affinity is a performance hint. A missing OS function must not stop the program.
        }
        return false;
    }

    internal static void Undo(in Restore restore)
    {
        try
        {
            switch (restore.Kind)
            {
                case RestoreKind.WindowsGroupAffinity when OperatingSystem.IsWindows():
                    NativeMethods.GroupAffinity previous = restore.Previous;
                    NativeMethods.SetThreadGroupAffinity(NativeMethods.CurrentThread, &previous, null);
                    break;
                case RestoreKind.WindowsCpuSetMasks when OperatingSystem.IsWindows():
                    NativeMethods.SetThreadSelectedCpuSetMasks(NativeMethods.CurrentThread, null, 0);
                    break;
                case RestoreKind.LinuxSet when OperatingSystem.IsLinux():
                    LinuxAffinity.TrySet(restore.PreviousSet);
                    break;
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }
}

/// <summary>
/// The result of <see cref="ThreadAffinity.Pin"/>. Dispose it on the same thread to put back the previous affinity.
/// </summary>
public struct AffinityScope : IDisposable
{
    private ThreadAffinity.Restore _restore;
    private bool _active;

    internal AffinityScope(bool applied, ThreadAffinity.Restore restore)
    {
        IsApplied = applied;
        _restore = restore;
        _active = true;
    }

    /// <summary>True when the OS accepted the affinity.</summary>
    public bool IsApplied { get; }

    /// <summary>Puts back the previous affinity. Call this on the thread that made the scope.</summary>
    public void Dispose()
    {
        if (!_active) return;
        _active = false;
        ThreadAffinity.Undo(in _restore);
        Thread.EndThreadAffinity();
    }
}
