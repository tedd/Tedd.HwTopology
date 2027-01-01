using System.Runtime.InteropServices;
using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology;

/// <summary>
/// A page-aligned native buffer whose physical pages the OS is requested to take from one NUMA node.
/// </summary>
/// <remarks>
/// The node is a preference, not a guarantee: when the node has no free memory, the OS uses a different node.
/// The OS assigns physical pages at the first write to each page.
/// </remarks>
/// <typeparam name="T">An unmanaged element type.</typeparam>
public sealed unsafe class NumaBuffer<T> : IDisposable where T : unmanaged
{
    private T* _pointer;
    private readonly nuint _bytes;
    private readonly NumaMemory.Backing _backing;

    internal NumaBuffer(T* pointer, int length, nuint bytes, int nodeId, bool isNodeBound, NumaMemory.Backing backing)
    {
        _pointer = pointer;
        _bytes = bytes;
        _backing = backing;
        Length = length;
        NodeId = nodeId;
        IsNodeBound = isNodeBound;
        GC.AddMemoryPressure((long)bytes);
    }

    /// <summary>The number of elements.</summary>
    public int Length { get; }

    /// <summary>The OS node id that was requested.</summary>
    public int NodeId { get; }

    /// <summary>
    /// True when the OS accepted the node preference. False when the system has no NUMA interface that this library can
    /// use; the buffer is then ordinary page-aligned memory and the first-touch policy of the OS applies.
    /// </summary>
    public bool IsNodeBound { get; }

    /// <summary>The allocated size in bytes (a multiple of the page size).</summary>
    public long ByteCapacity => (long)_bytes;

    /// <summary>The address of the first element.</summary>
    public T* Pointer
    {
        get
        {
            ObjectDisposedException.ThrowIf(_pointer is null, this);
            return _pointer;
        }
    }

    /// <summary>The buffer as a span.</summary>
    public Span<T> Span => new(Pointer, Length);

    /// <inheritdoc />
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases the native memory if <see cref="Dispose()"/> was not called.</summary>
    ~NumaBuffer() => Release();

    private void Release()
    {
        T* pointer = _pointer;
        if (pointer is null) return;
        _pointer = null;
        NumaMemory.Free(pointer, _bytes, _backing);
        GC.RemoveMemoryPressure((long)_bytes);
    }
}

/// <summary>NUMA-local memory allocation and node memory queries.</summary>
public static unsafe class NumaMemory
{
    internal enum Backing : byte
    {
        NativeAligned,
        WindowsVirtual,
        LinuxMap,
    }

    /// <summary>
    /// Allocates zeroed, page-aligned memory with a preference for one NUMA node
    /// (<c>VirtualAllocExNuma</c> on Windows, <c>mmap</c> + <c>mbind(MPOL_PREFERRED)</c> on Linux).
    /// </summary>
    /// <param name="length">The number of elements.</param>
    /// <param name="nodeId">The OS node id (<see cref="NumaNode.Id"/>).</param>
    public static NumaBuffer<T> Allocate<T>(int length, int nodeId) where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegative(nodeId);
        nuint page = (nuint)Environment.SystemPageSize;
        nuint bytes = checked((nuint)length * (nuint)sizeof(T));
        bytes = checked((bytes + page - 1) & ~(page - 1));
        if (bytes == 0) bytes = page;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                void* memory = NativeMethods.VirtualAllocExNuma(NativeMethods.CurrentProcess, null, bytes,
                    NativeMethods.MemReserve | NativeMethods.MemCommit, NativeMethods.PageReadWrite, (uint)nodeId);
                if (memory is not null) return new NumaBuffer<T>((T*)memory, length, bytes, nodeId, true, Backing.WindowsVirtual);
            }
            else if (OperatingSystem.IsLinux())
            {
                void* memory = NativeMethods.MMap(null, bytes, NativeMethods.ProtReadWrite, NativeMethods.MapPrivateAnonymous, -1, 0);
                if (memory is not null && (nint)memory != -1)
                {
                    return new NumaBuffer<T>((T*)memory, length, bytes, nodeId, TryBindLinux(memory, bytes, nodeId), Backing.LinuxMap);
                }
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
        }

        void* fallback = NativeMemory.AlignedAlloc(bytes, page);
        NativeMemory.Clear(fallback, bytes);
        return new NumaBuffer<T>((T*)fallback, length, bytes, nodeId, false, Backing.NativeAligned);
    }

    /// <summary>Allocates memory with a preference for the NUMA node on which the calling thread runs at this moment.</summary>
    public static NumaBuffer<T> AllocateOnCurrentNode<T>(int length) where T : unmanaged =>
        Allocate<T>(length, HardwareTopology.Current.GetCurrentNumaNode()?.Id ?? 0);

    /// <summary>
    /// Gets the free memory of one NUMA node at this moment. The value changes continuously, thus it is not cached.
    /// </summary>
    /// <param name="nodeId">The OS node id (<see cref="NumaNode.Id"/>).</param>
    /// <param name="bytes">The free memory in bytes.</param>
    public static bool TryGetAvailableBytes(int nodeId, out long bytes)
    {
        bytes = 0;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if ((uint)nodeId > ushort.MaxValue || !NativeMethods.GetNumaAvailableMemoryNodeEx((ushort)nodeId, out ulong available)) return false;
                bytes = (long)Math.Min(available, long.MaxValue);
                return true;
            }
            if (OperatingSystem.IsLinux())
            {
                string? meminfo = SysFs.Real.ReadText($"/sys/devices/system/node/node{nodeId}/meminfo");
                bytes = LinuxTopologyReader.ParseMemInfo(meminfo, "MemFree:");
                return meminfo is not null;
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
        }
        return false;
    }

    /// <summary>
    /// Writes to each page of a buffer and keeps its contents. Call it on the thread (or with the affinity) that will
    /// use the memory: with the default first-touch policy of the OS, the pages then come from the NUMA node of that thread.
    /// </summary>
    public static void FirstTouch<T>(Span<T> buffer) where T : unmanaged
    {
        Span<byte> bytes = MemoryMarshal.AsBytes(buffer);
        int page = Environment.SystemPageSize;
        for (int i = 0; i < bytes.Length; i += page)
        {
            Volatile.Write(ref bytes[i], Volatile.Read(ref bytes[i]));
        }
        if (bytes.Length > 0) Volatile.Write(ref bytes[^1], Volatile.Read(ref bytes[^1]));
    }

    private static bool TryBindLinux(void* memory, nuint bytes, int nodeId)
    {
        const int MaskBits = 1024;
        int number = NativeMethods.MbindSysCallNumber;
        if (number < 0 || nodeId >= MaskBits) return false;
        ulong* mask = stackalloc ulong[MaskBits / 64];
        new Span<ulong>(mask, MaskBits / 64).Clear();
        mask[nodeId >> 6] = 1UL << (nodeId & 63);
        // mbind(addr, len, mode, nodemask, maxnode, flags). The kernel reads maxnode - 1 bits.
        return NativeMethods.SysCall6(number, (nint)memory, (nint)bytes, NativeMethods.MpolPreferred, (nint)mask, MaskBits + 1, 0) == 0;
    }

    internal static void Free(void* pointer, nuint bytes, Backing backing)
    {
        switch (backing)
        {
            case Backing.WindowsVirtual when OperatingSystem.IsWindows():
                NativeMethods.VirtualFree(pointer, 0, NativeMethods.MemRelease);
                break;
            case Backing.LinuxMap when OperatingSystem.IsLinux():
                NativeMethods.MUnmap(pointer, bytes);
                break;
            default:
                NativeMemory.AlignedFree(pointer);
                break;
        }
    }
}
