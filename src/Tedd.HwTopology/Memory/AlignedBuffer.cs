using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.HwTopology;

/// <summary>
/// A native buffer with a specified alignment (cache line, SIMD vector or page). The GC does not move or scan it.
/// </summary>
/// <remarks>
/// <para>Dispose the buffer to release the memory. A buffer that is not disposed is released by its finalizer.</para>
/// <para>Do not use <see cref="Span"/> or <see cref="Pointer"/> after <see cref="Dispose()"/>.</para>
/// </remarks>
/// <typeparam name="T">An unmanaged element type.</typeparam>
public sealed unsafe class AlignedBuffer<T> : IDisposable where T : unmanaged
{
    private T* _pointer;

    internal AlignedBuffer(int length, nuint alignment, bool zero)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (!BitOperations.IsPow2(alignment)) throw new ArgumentException("Alignment must be a power of two.", nameof(alignment));
        alignment = Math.Max(alignment, (nuint)sizeof(nuint));

        // The byte count is a multiple of the alignment, thus the buffer owns all cache lines that it touches.
        nuint bytes = checked((nuint)length * (nuint)sizeof(T));
        nuint padded = checked((bytes + alignment - 1) & ~(alignment - 1));
        if (padded == 0) padded = alignment;

        _pointer = (T*)NativeMemory.AlignedAlloc(padded, alignment);
        if (zero) NativeMemory.Clear(_pointer, padded);
        Length = length;
        Alignment = (int)alignment;
        ByteCapacity = (long)padded;
        GC.AddMemoryPressure(ByteCapacity);
    }

    /// <summary>The number of elements.</summary>
    public int Length { get; }

    /// <summary>The alignment of the first element in bytes.</summary>
    public int Alignment { get; }

    /// <summary>The allocated size in bytes (a multiple of <see cref="Alignment"/>).</summary>
    public long ByteCapacity { get; }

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

    /// <summary>A reference to one element. The index is checked.</summary>
    public ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Length, nameof(index));
            return ref Pointer[index];
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases the native memory if <see cref="Dispose()"/> was not called.</summary>
    ~AlignedBuffer() => Release();

    private void Release()
    {
        T* pointer = _pointer;
        if (pointer is null) return;
        _pointer = null;
        NativeMemory.AlignedFree(pointer);
        GC.RemoveMemoryPressure(ByteCapacity);
    }
}

/// <summary>Factory functions for <see cref="AlignedBuffer{T}"/>.</summary>
public static class AlignedBuffer
{
    /// <summary>Allocates a buffer with a specified power-of-two alignment in bytes.</summary>
    /// <param name="length">The number of elements.</param>
    /// <param name="alignment">The alignment in bytes (a power of two).</param>
    /// <param name="zero">True to set the memory to zero.</param>
    public static AlignedBuffer<T> Allocate<T>(int length, int alignment, bool zero = true) where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(alignment, 1);
        return new AlignedBuffer<T>(length, (nuint)alignment, zero);
    }

    /// <summary>
    /// Allocates a buffer that starts on a cache-line boundary of this machine and ends on one. Two such buffers never
    /// share a cache line, thus writes from different threads to different buffers cause no false sharing.
    /// </summary>
    public static AlignedBuffer<T> AllocateCacheAligned<T>(int length, bool zero = true) where T : unmanaged =>
        new(length, (nuint)HardwareTopology.Current.CacheLineSize, zero);

    /// <summary>Allocates a buffer that starts on a page boundary (<see cref="Environment.SystemPageSize"/>).</summary>
    public static AlignedBuffer<T> AllocatePageAligned<T>(int length, bool zero = true) where T : unmanaged =>
        new(length, (nuint)Environment.SystemPageSize, zero);
}

/// <summary>
/// A value with 128 bytes of padding before and after it. Put per-thread counters and queue heads in this type to keep
/// them off the cache lines of adjacent data.
/// </summary>
/// <remarks>
/// 128 bytes is sufficient for 64-byte lines with the adjacent-line prefetcher of x86 and for 128-byte lines of some
/// Arm64 CPUs. The padding is a constant because the layout of a managed type cannot change at run time.
/// </remarks>
/// <typeparam name="T">The value type.</typeparam>
[StructLayout(LayoutKind.Sequential)]
public struct CachePadded<T> where T : struct
{
    private readonly Padding128 _before;

    /// <summary>The value.</summary>
    public T Value;

    private readonly Padding128 _after;

    /// <summary>Makes a padded value.</summary>
    public CachePadded(T value) => Value = value;

    [InlineArray(16)]
    private struct Padding128
    {
        private long _element;
    }
}
