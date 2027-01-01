using System.Runtime.InteropServices;

namespace Tedd.HwTopology.Platform;

/// <summary>Direct OS calls. All imports use <c>LibraryImport</c>, thus they are NativeAOT compatible.</summary>
internal static unsafe partial class NativeMethods
{
    // ------------------------------------------------------------------ Windows (kernel32)

    internal const int ErrorInsufficientBuffer = 122;
    internal const int RelationProcessorCore = 0;
    internal const int RelationNumaNode = 1;
    internal const int RelationCache = 2;
    internal const int RelationProcessorPackage = 3;
    internal const int RelationNumaNodeEx = 6;
    internal const int RelationAll = 0xFFFF;

    internal const uint MemCommit = 0x1000;
    internal const uint MemReserve = 0x2000;
    internal const uint MemRelease = 0x8000;
    internal const uint PageReadWrite = 0x04;

    /// <summary>The pseudo handle of the current process.</summary>
    internal static nint CurrentProcess => -1;

    /// <summary>The pseudo handle of the current thread.</summary>
    internal static nint CurrentThread => -2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct GroupAffinity
    {
        public nuint Mask;
        public ushort Group;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessorNumber
    {
        public ushort Group;
        public byte Number;
        public byte Reserved;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetLogicalProcessorInformationEx(int relationshipType, byte* buffer, ref uint returnedLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetProcessAffinityMask(nint process, out nuint processMask, out nuint systemMask);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetProcessGroupAffinity(nint process, ref ushort groupCount, ushort* groupArray);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetThreadGroupAffinity(nint thread, GroupAffinity* affinity, GroupAffinity* previous);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetThreadGroupAffinity(nint thread, GroupAffinity* affinity);

    // Windows 11 / Windows Server 2022 and later.
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetThreadSelectedCpuSetMasks(nint thread, GroupAffinity* masks, ushort count);

    [LibraryImport("kernel32.dll")]
    internal static partial void GetCurrentProcessorNumberEx(ProcessorNumber* processorNumber);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNumaAvailableMemoryNodeEx(ushort node, out ulong availableBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial void* VirtualAllocExNuma(nint process, void* address, nuint size, uint allocationType, uint protect, uint preferredNode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool VirtualFree(void* address, nuint size, uint freeType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint GetSystemFirmwareTable(uint providerSignature, uint tableId, byte* buffer, uint bufferSize);

    // ------------------------------------------------------------------ Linux (libc)

    internal const int ProtReadWrite = 0x1 | 0x2;
    internal const int MapPrivateAnonymous = 0x02 | 0x20;
    internal const int MpolPreferred = 1;

    [LibraryImport("libc", EntryPoint = "sched_getaffinity", SetLastError = true)]
    internal static partial int SchedGetAffinity(int pid, nuint cpuSetSize, byte* mask);

    [LibraryImport("libc", EntryPoint = "sched_setaffinity", SetLastError = true)]
    internal static partial int SchedSetAffinity(int pid, nuint cpuSetSize, byte* mask);

    [LibraryImport("libc", EntryPoint = "sched_getcpu")]
    internal static partial int SchedGetCpu();

    [LibraryImport("libc", EntryPoint = "mmap", SetLastError = true)]
    internal static partial void* MMap(void* address, nuint length, int protection, int flags, int fileDescriptor, nint offset);

    [LibraryImport("libc", EntryPoint = "munmap", SetLastError = true)]
    internal static partial int MUnmap(void* address, nuint length);

    // glibc and musl do not export mbind (it is in libnuma). The raw system call has no such dependency.
    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    internal static partial nint SysCall6(nint number, nint arg1, nint arg2, nint arg3, nint arg4, nint arg5, nint arg6);

    /// <summary>The <c>mbind</c> system call number for the process architecture, or -1 when it is not known.</summary>
    internal static int MbindSysCallNumber => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 237,
        Architecture.Arm64 => 235,
        Architecture.X86 => 274,
        Architecture.Arm => 319,
        Architecture.RiscV64 => 235,
        Architecture.LoongArch64 => 235,
        _ => -1,
    };
}
