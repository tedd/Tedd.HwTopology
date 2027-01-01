namespace Tedd.HwTopology.Tests;

/// <summary>Compares <see cref="CpuSet"/> with a simple <see cref="HashSet{T}"/> model. The seeds are constant.</summary>
public class CpuSetModelTests
{
    private static (CpuSet Set, HashSet<int> Model) Random(Random random)
    {
        int limit = random.Next(4) switch { 0 => 8, 1 => 64, 2 => 200, _ => 3000 };
        var model = new HashSet<int>();
        int count = random.Next(0, 40);
        for (int i = 0; i < count; i++) model.Add(random.Next(limit));
        return (CpuSet.FromIndices([.. model]), model);
    }

    private static void AssertSame(IEnumerable<int> expected, CpuSet actual)
    {
        int[] sorted = [.. expected.Order()];
        Assert.Equal(sorted, actual.ToArray());
        Assert.Equal(sorted.Length, actual.Count);
        Assert.Equal(sorted.Length == 0, actual.IsEmpty);
        Assert.Equal(sorted.Length == 0 ? -1 : sorted[0], actual.Lowest);
        Assert.Equal(sorted.Length == 0 ? -1 : sorted[^1], actual.Highest);
        // Equality and hash must not depend on how the set was made.
        CpuSet rebuilt = CpuSet.FromIndices(sorted);
        Assert.Equal(rebuilt, actual);
        Assert.Equal(rebuilt.GetHashCode(), actual.GetHashCode());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void AlgebraMatchesTheModel(int seed)
    {
        var random = new Random(seed);
        for (int i = 0; i < 500; i++)
        {
            (CpuSet a, HashSet<int> ma) = Random(random);
            (CpuSet b, HashSet<int> mb) = Random(random);
            AssertSame(ma, a);
            AssertSame(ma.Intersect(mb), a & b);
            AssertSame(ma.Union(mb), a | b);
            AssertSame(ma.Except(mb), a.Except(b));
            Assert.Equal(ma.Overlaps(mb), a.Overlaps(b));
            Assert.Equal(ma.IsSubsetOf(mb), a.IsSubsetOf(b));
            Assert.Equal(ma.SetEquals(mb), a == b);
            Assert.Equal(!ma.SetEquals(mb), a != b);
            int take = random.Next(-1, 45);
            AssertSame(ma.Order().Take(Math.Max(0, take)), a.TakeLowest(take));
            int probe = random.Next(-5, 3200);
            Assert.Equal(ma.Contains(probe), a.Contains(probe));
        }
    }

    [Fact]
    public void TextRoundTrip()
    {
        var random = new Random(5);
        for (int i = 0; i < 500; i++)
        {
            CpuSet set = Random(random).Set;
            Assert.Equal(set, CpuSet.Parse(set.ToString()));
        }
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(",,,", "")]
    [InlineData("a-b", "")]
    [InlineData("3-", "")]
    [InlineData("-3", "")]
    [InlineData("5-3", "")]
    [InlineData("1,x,2", "1-2")]
    [InlineData("4-4", "4")]
    [InlineData("0-3\n", "0-3")]
    [InlineData(" 1 - 3 , 5 ", "1-3,5")]
    [InlineData("65535", "65535")]
    [InlineData("65536", "")]
    [InlineData("0-4294967295", "")]
    [InlineData("63-64", "63-64")]
    public void ParseIgnoresEntriesThatAreNotValid(string text, string expected) => Assert.Equal(expected, CpuSet.Parse(text).ToString());

    [Fact]
    public void WordsAreNormalizedAndCopied()
    {
        ulong[] words = [0b11, 0, 0];
        CpuSet set = CpuSet.FromWords(words);
        words[0] = 0;
        Assert.Equal("0-1", set.ToString());
        Assert.Equal(1, set.GroupSpan);
        Assert.True(CpuSet.FromWords([0, 0]).IsEmpty);
        Assert.Equal(CpuSet.Empty, CpuSet.FromWords([]));
        Assert.Equal(0, CpuSet.Empty.GroupSpan);
    }

    [Fact]
    public void GroupMasks()
    {
        CpuSet set = CpuSet.FromGroupMask(2, 1UL << 63);
        Assert.Equal(191, set.Lowest);
        Assert.Equal(0UL, set.GetGroupMask(0));
        Assert.Equal(1UL << 63, set.GetGroupMask(2));
        Assert.Equal(0UL, set.GetGroupMask(3));
        Assert.Equal(0UL, set.GetGroupMask(-1));
        Assert.True(CpuSet.FromGroupMask(4, 0).IsEmpty);
        Assert.False(CpuSet.Empty.TryGetSingleGroup(out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => CpuSet.FromGroupMask(-1, 1));
    }

    [Fact]
    public void Ranges()
    {
        Assert.True(CpuSet.FromRange(7, 0).IsEmpty);
        Assert.Equal("60-69", CpuSet.FromRange(60, 10).ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => CpuSet.FromRange(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CpuSet.FromRange(0, -1));
    }

    [Fact]
    public void BuilderIgnoresIndicesOutOfRangeAndGivesIndependentSets()
    {
        var builder = new CpuSet.Builder();
        Assert.True(builder.ToCpuSet().IsEmpty);
        builder.Add(-1);
        builder.Add(1 << 16);
        Assert.True(builder.ToCpuSet().IsEmpty);
        builder.Add(5);
        CpuSet first = builder.ToCpuSet();
        builder.Add(CpuSet.FromIndices(200));
        builder.Add(CpuSet.Empty);
        Assert.Equal("5", first.ToString());
        Assert.Equal("5,200", builder.ToCpuSet().ToString());
    }

    [Fact]
    public void Enumerators()
    {
        CpuSet set = CpuSet.Parse("1,64,129");
        Assert.Equal([1, 64, 129], set.Select(static x => x));
        CpuSet.Enumerator e = set.GetEnumerator();
        Assert.True(e.MoveNext());
        Assert.True(e.MoveNext());
        e.Reset();
        Assert.True(e.MoveNext());
        Assert.Equal(1, e.Current);
        Assert.False(CpuSet.Empty.GetEnumerator().MoveNext());
        Assert.False(set.Equals("1,64,129"));
        Assert.True(set.Equals((object)CpuSet.FromIndices(129, 1, 64)));
    }
}
