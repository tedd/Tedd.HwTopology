using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Tedd.HwTopology;

/// <summary>
/// An immutable set of logical processors, addressed by global logical processor index.
/// </summary>
/// <remarks>
/// <para>The global index is <c>group * 64 + number</c> on Windows (processor groups) and the kernel CPU id on Linux.
/// The set has no 64-processor limit.</para>
/// <para>The default value is the empty set. For affinity calls, the empty set means "no explicit affinity".</para>
/// </remarks>
public readonly struct CpuSet : IEquatable<CpuSet>, IEnumerable<int>
{
    // Normalized: null when empty, otherwise the last word is non-zero.
    private readonly ulong[]? _words;

    private CpuSet(ulong[]? words) => _words = words;

    /// <summary>The empty set.</summary>
    public static CpuSet Empty => default;

    /// <summary>True when the set contains no processor.</summary>
    public bool IsEmpty => _words is null;

    /// <summary>The number of processors in the set.</summary>
    public int Count
    {
        get
        {
            int count = 0;
            if (_words is not null)
            {
                foreach (ulong w in _words) count += BitOperations.PopCount(w);
            }
            return count;
        }
    }

    /// <summary>The lowest processor index in the set, or -1 when the set is empty.</summary>
    public int Lowest
    {
        get
        {
            if (_words is null) return -1;
            for (int i = 0; i < _words.Length; i++)
            {
                if (_words[i] != 0) return (i << 6) + BitOperations.TrailingZeroCount(_words[i]);
            }
            return -1;
        }
    }

    /// <summary>The highest processor index in the set, or -1 when the set is empty.</summary>
    public int Highest =>
        _words is null ? -1 : ((_words.Length - 1) << 6) + 63 - BitOperations.LeadingZeroCount(_words[^1]);

    /// <summary>The number of 64-processor groups that the set spans, counted from group 0 to the highest used group.</summary>
    public int GroupSpan => _words?.Length ?? 0;

    internal ReadOnlySpan<ulong> Words => _words;

    /// <summary>Creates a set from 64-bit words. Word <c>n</c> holds processors <c>n * 64</c> to <c>n * 64 + 63</c>.</summary>
    public static CpuSet FromWords(ReadOnlySpan<ulong> words)
    {
        int length = words.Length;
        while (length > 0 && words[length - 1] == 0) length--;
        return length == 0 ? default : new CpuSet(words[..length].ToArray());
    }

    /// <summary>Creates a set from one processor group (or one 64-processor block) and its bitmask.</summary>
    public static CpuSet FromGroupMask(int group, ulong mask)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(group);
        if (mask == 0) return default;
        var words = new ulong[group + 1];
        words[group] = mask;
        return new CpuSet(words);
    }

    /// <summary>Creates a set that contains <paramref name="count"/> consecutive processors from <paramref name="start"/>.</summary>
    public static CpuSet FromRange(int start, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var builder = new Builder();
        for (int i = 0; i < count; i++) builder.Add(start + i);
        return builder.ToCpuSet();
    }

    /// <summary>Creates a set from processor indices.</summary>
    public static CpuSet FromIndices(params ReadOnlySpan<int> indices)
    {
        var builder = new Builder();
        foreach (int index in indices) builder.Add(index);
        return builder.ToCpuSet();
    }

    /// <summary>Returns true when the set contains the processor.</summary>
    public bool Contains(int processor)
    {
        if (_words is null || processor < 0) return false;
        int word = processor >> 6;
        return word < _words.Length && (_words[word] & (1UL << (processor & 63))) != 0;
    }

    /// <summary>Returns the bitmask of one processor group (or one 64-processor block).</summary>
    public ulong GetGroupMask(int group) =>
        _words is not null && (uint)group < (uint)_words.Length ? _words[group] : 0UL;

    /// <summary>Returns true when all processors of the set are in one group, and gives that group and its mask.</summary>
    public bool TryGetSingleGroup(out int group, out ulong mask)
    {
        group = 0;
        mask = 0;
        if (_words is null) return false;
        for (int i = 0; i < _words.Length - 1; i++)
        {
            if (_words[i] != 0) return false;
        }
        group = _words.Length - 1;
        mask = _words[^1];
        return true;
    }

    /// <summary>Returns the processors that are in both sets.</summary>
    public CpuSet Intersect(CpuSet other)
    {
        if (_words is null || other._words is null) return default;
        int length = Math.Min(_words.Length, other._words.Length);
        Span<ulong> result = length <= 32 ? stackalloc ulong[length] : new ulong[length];
        for (int i = 0; i < length; i++) result[i] = _words[i] & other._words[i];
        return FromWords(result);
    }

    /// <summary>Returns the processors that are in one or both sets.</summary>
    public CpuSet Union(CpuSet other)
    {
        if (_words is null) return other;
        if (other._words is null) return this;
        ulong[] longer = _words.Length >= other._words.Length ? _words : other._words;
        ulong[] shorter = ReferenceEquals(longer, _words) ? other._words : _words;
        var result = (ulong[])longer.Clone();
        for (int i = 0; i < shorter.Length; i++) result[i] |= shorter[i];
        return new CpuSet(result);
    }

    /// <summary>Returns the processors of this set that are not in <paramref name="other"/>.</summary>
    public CpuSet Except(CpuSet other)
    {
        if (_words is null || other._words is null) return this;
        Span<ulong> result = _words.Length <= 32 ? stackalloc ulong[_words.Length] : new ulong[_words.Length];
        for (int i = 0; i < _words.Length; i++)
        {
            result[i] = i < other._words.Length ? _words[i] & ~other._words[i] : _words[i];
        }
        return FromWords(result);
    }

    /// <summary>Returns true when the two sets have one or more processors in common.</summary>
    public bool Overlaps(CpuSet other)
    {
        if (_words is null || other._words is null) return false;
        int length = Math.Min(_words.Length, other._words.Length);
        for (int i = 0; i < length; i++)
        {
            if ((_words[i] & other._words[i]) != 0) return true;
        }
        return false;
    }

    /// <summary>Returns true when each processor of this set is also in <paramref name="other"/>.</summary>
    public bool IsSubsetOf(CpuSet other) => Except(other).IsEmpty;

    /// <summary>Returns the <paramref name="count"/> lowest processors of the set (or the full set when it is smaller).</summary>
    public CpuSet TakeLowest(int count)
    {
        if (count <= 0 || _words is null) return default;
        var builder = new Builder();
        foreach (int cpu in this)
        {
            builder.Add(cpu);
            if (--count == 0) break;
        }
        return builder.ToCpuSet();
    }

    /// <summary>Returns the processor indices in ascending order.</summary>
    public int[] ToArray()
    {
        var result = new int[Count];
        int i = 0;
        foreach (int cpu in this) result[i++] = cpu;
        return result;
    }

    /// <summary>Intersection operator. See <see cref="Intersect"/>.</summary>
    public static CpuSet operator &(CpuSet left, CpuSet right) => left.Intersect(right);

    /// <summary>Union operator. See <see cref="Union"/>.</summary>
    public static CpuSet operator |(CpuSet left, CpuSet right) => left.Union(right);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(CpuSet left, CpuSet right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(CpuSet left, CpuSet right) => !left.Equals(right);

    /// <inheritdoc />
    public bool Equals(CpuSet other) => Words.SequenceEqual(other.Words);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is CpuSet other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (ulong w in Words) hash.Add(w);
        return hash.ToHashCode();
    }

    /// <summary>Returns the set in Linux cpulist format, for example <c>0-7,16-23</c>. The empty set gives an empty string.</summary>
    public override string ToString()
    {
        if (_words is null) return string.Empty;
        var sb = new StringBuilder();
        int rangeStart = -1;
        int previous = -2;
        foreach (int cpu in this)
        {
            if (cpu != previous + 1)
            {
                AppendRange(sb, rangeStart, previous);
                rangeStart = cpu;
            }
            previous = cpu;
        }
        AppendRange(sb, rangeStart, previous);
        return sb.ToString();

        static void AppendRange(StringBuilder sb, int start, int end)
        {
            if (start < 0) return;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(start.ToString(CultureInfo.InvariantCulture));
            if (end > start) sb.Append('-').Append(end.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Parses a Linux cpulist such as <c>0-7,16-23</c>. Entries that are not valid are ignored.</summary>
    public static CpuSet Parse(ReadOnlySpan<char> cpuList)
    {
        var builder = new Builder();
        foreach (Range partRange in cpuList.Split(','))
        {
            ReadOnlySpan<char> part = cpuList[partRange].Trim();
            if (part.IsEmpty) continue;
            int dash = part.IndexOf('-');
            if (dash < 0)
            {
                if (TryParseIndex(part, out int single)) builder.Add(single);
            }
            else if (TryParseIndex(part[..dash], out int start) && TryParseIndex(part[(dash + 1)..], out int end))
            {
                for (int cpu = start; cpu <= end; cpu++) builder.Add(cpu);
            }
        }
        return builder.ToCpuSet();

        static bool TryParseIndex(ReadOnlySpan<char> text, out int value) =>
            int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value < MaxIndex;
    }

    /// <summary>Returns an enumerator of the processor indices in ascending order. It does not allocate.</summary>
    public Enumerator GetEnumerator() => new(_words);

    IEnumerator<int> IEnumerable<int>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // A safety limit for input that is not valid (65 536 logical processors).
    internal const int MaxIndex = 1 << 16;

    /// <summary>Enumerates the processor indices of a <see cref="CpuSet"/>.</summary>
    public struct Enumerator : IEnumerator<int>
    {
        private readonly ulong[]? _words;
        private int _wordIndex;
        private ulong _remaining;
        private int _current;

        internal Enumerator(ulong[]? words)
        {
            _words = words;
            _wordIndex = -1;
            _remaining = 0;
            _current = -1;
        }

        /// <inheritdoc />
        public readonly int Current => _current;

        readonly object IEnumerator.Current => _current;

        /// <inheritdoc />
        public bool MoveNext()
        {
            if (_words is null) return false;
            while (_remaining == 0)
            {
                if (++_wordIndex >= _words.Length) return false;
                _remaining = _words[_wordIndex];
            }
            _current = (_wordIndex << 6) + BitOperations.TrailingZeroCount(_remaining);
            _remaining &= _remaining - 1;
            return true;
        }

        /// <inheritdoc />
        public void Reset()
        {
            _wordIndex = -1;
            _remaining = 0;
            _current = -1;
        }

        /// <inheritdoc />
        public readonly void Dispose() { }
    }

    /// <summary>A mutable builder for <see cref="CpuSet"/>.</summary>
    public struct Builder
    {
        private ulong[]? _words;

        /// <summary>Adds one processor. Negative indices and indices above the safety limit are ignored.</summary>
        public void Add(int processor)
        {
            if ((uint)processor >= MaxIndex) return;
            int word = processor >> 6;
            if (_words is null || word >= _words.Length)
            {
                Array.Resize(ref _words, Math.Max(word + 1, (_words?.Length ?? 0) * 2));
            }
            _words![word] |= 1UL << (processor & 63);
        }

        /// <summary>Adds all processors of a set.</summary>
        public void Add(CpuSet set)
        {
            ReadOnlySpan<ulong> words = set.Words;
            if (words.IsEmpty) return;
            if (_words is null || words.Length > _words.Length) Array.Resize(ref _words, words.Length);
            for (int i = 0; i < words.Length; i++) _words![i] |= words[i];
        }

        /// <summary>Returns the immutable set.</summary>
        public readonly CpuSet ToCpuSet() => FromWords(_words);
    }
}
