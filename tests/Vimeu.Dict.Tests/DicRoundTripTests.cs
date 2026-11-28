using System.Buffers.Binary;
using Vimeu.Dict;
using Xunit;

namespace Vimeu.Dict.Tests;

public sealed class DicRoundTripTests : IDisposable
{
    private readonly string _path;

    public DicRoundTripTests()
    {
        _path = Path.Combine(Path.GetTempPath(), $"vimeu-test-{Guid.NewGuid():N}.dic");
    }

    public void Dispose()
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }

    private static readonly string[] PosNames = ["BOS/EOS,*,*", "名詞,一般,*", "助詞,格助詞,*"];
    private const int PosCount = 3;
    private static readonly short[] Connection =
    [
        0, 100, 900,
        200, 700, 10,
        300, 20, 800,
    ];
    private static readonly ushort[] PrefixPenalty = [0, 0, 3000];
    private static readonly ushort[] SuffixPenalty = [0, 500, 0];

    private static readonly (string Reading, string Surface, int Cost, int Lid, int Rid)[] Words =
    [
        ("あおい", "青い", 5000, 1, 1),
        ("あおい", "葵", 6200, 1, 1),
        ("とうきょう", "東京", 4000, 1, 1),
        ("はし", "橋", 5500, 1, 1),
        ("はし", "箸", 5900, 1, 1),
    ];

    private static DicWriter MakeWriter()
    {
        var w = new DicWriter();
        w.SetPosTable(PosNames, Connection, PrefixPenalty, SuffixPenalty);
        return w;
    }

    private DicReader WriteSample()
    {
        DicWriter w = MakeWriter();
        foreach (var (r, s, c, l, rr) in Words)
            w.Add(r, s, c, l, rr);
        w.Write(_path);
        return new DicReader(_path, verifyContentHash: true);
    }

    [Fact]
    public void CountsAndTokens()
    {
        using DicReader dic = WriteSample();
        Assert.Equal(3, dic.ReadingCount);
        Assert.Equal(5, dic.TokenCount);
        Assert.Equal(3, dic.PosCount);

        var found = new Dictionary<string, List<DicToken>>();
        for (int id = 0; id < dic.ReadingCount; id++)
            found[dic.Reading(id)] = dic.Tokens(id);

        Assert.Equal(["青い", "葵"], found["あおい"].Select(t => t.Surface));
        Assert.Equal(["東京"], found["とうきょう"].Select(t => t.Surface));
        Assert.Equal(["橋", "箸"], found["はし"].Select(t => t.Surface));
        Assert.Equal(5000, found["あおい"][0].Cost);
        Assert.Equal(1, found["あおい"][0].Lid);
        Assert.Equal(1, found["あおい"][0].Rid);
    }

    [Fact]
    public void TokensAreSortedByCostAscending()
    {
        DicWriter w = MakeWriter();
        w.Add("てすと", "高い", 9000, 1, 1);
        w.Add("てすと", "安い", 1000, 1, 1);
        w.Add("てすと", "並", 5000, 1, 1);
        w.Write(_path);

        using var dic = new DicReader(_path);
        Assert.Equal(["安い", "並", "高い"], dic.Tokens(0).Select(t => t.Surface));
    }

    [Fact]
    public void CostTiesBreakOnSurfaceUtf8Order()
    {
        DicWriter w = MakeWriter();
        w.Add("を", "ヲ", 3000, 2, 2);
        w.Add("を", "を", 3000, 2, 2);
        w.Write(_path);

        using var dic = new DicReader(_path);
        Assert.Equal(["を", "ヲ"], dic.Tokens(0).Select(t => t.Surface));
    }

    [Fact]
    public void SameSurfaceUnderDifferentPosStaysTwoTokens()
    {
        DicWriter w = MakeWriter();
        w.Add("ああると", "アアルト", 7129, 1, 1);
        w.Add("ああると", "アアルト", 6390, 2, 2);
        w.Write(_path);

        using var dic = new DicReader(_path);
        List<DicToken> tokens = dic.Tokens(0);
        Assert.Equal(2, tokens.Count);
        Assert.Equal([6390, 7129], tokens.Select(t => t.Cost));
        Assert.Equal([2, 1], tokens.Select(t => t.Lid));
        Assert.Equal(2, dic.Tokens("ああると", "アアルト").Count);
    }

    [Fact]
    public void ConnectionMatrixRoundTrips()
    {
        using DicReader dic = WriteSample();
        for (int rid = 0; rid < PosCount; rid++)
        {
            for (int lid = 0; lid < PosCount; lid++)
            {
                Assert.Equal(Connection[rid * PosCount + lid], dic.TransitionCost(rid, lid));
            }
        }
    }

    [Fact]
    public void TransitionCostOutOfRangeIsNeutral()
    {
        using DicReader dic = WriteSample();
        Assert.Equal(0, dic.TransitionCost(9999, 0));
        Assert.Equal(0, dic.TransitionCost(0, -1));
    }

    [Fact]
    public void BoundaryPenaltiesAndPosNames()
    {
        using DicReader dic = WriteSample();
        Assert.Equal(3000, dic.PrefixPenalty(2));
        Assert.Equal(0, dic.PrefixPenalty(1));
        Assert.Equal(500, dic.SuffixPenalty(1));
        Assert.Equal(0, dic.SuffixPenalty(2));

        Assert.Equal("BOS/EOS,*,*", dic.PosName(0));
        Assert.Equal("助詞,格助詞,*", dic.PosName(2));
        Assert.Equal("?", dic.PosName(99));
    }

    [Fact]
    public void CommonPrefixSearch()
    {
        DicWriter w = MakeWriter();
        foreach (var (r, s) in new[] { ("は", "歯"), ("はし", "橋"), ("はしる", "走る"), ("はな", "花") })
            w.Add(r, s, 5000, 1, 1);
        w.Write(_path);

        using var dic = new DicReader(_path);
        var hits = new List<(int Length, string Reading)>();
        byte[] codes = dic.Encode("はしる");
        dic.CommonPrefixSearch(codes, 0, (length, id) => hits.Add((length, dic.Reading(id))));

        Assert.Equal([1, 2, 3], hits.Select(h => h.Length));
        Assert.Equal(["は", "はし", "はしる"], hits.Select(h => h.Reading));

        var fromOffset = new List<int>();
        dic.CommonPrefixSearch(codes, 1, (length, _) => fromOffset.Add(length));
        Assert.Empty(fromOffset);
    }

    [Fact]
    public void CommonPrefixSearchRespectsMaxLength()
    {
        DicWriter w = MakeWriter();
        w.Add("は", "歯", 5000, 1, 1);
        w.Add("はし", "橋", 5000, 1, 1);
        w.Write(_path);

        using var dic = new DicReader(_path);
        var lengths = new List<int>();
        dic.CommonPrefixSearch(dic.Encode("はし"), 0, (l, _) => lengths.Add(l), maxLength: 1);
        Assert.Equal([1], lengths);
    }

    [Fact]
    public void UnknownCharacterEncodesToZero()
    {
        using DicReader dic = WriteSample();
        Assert.Equal([0], dic.Encode("漢"));

        int hits = 0;
        dic.CommonPrefixSearch(dic.Encode("漢字"), 0, (_, _) => hits++);
        Assert.Equal(0, hits);
    }

    [Fact]
    public void ReadingIdLookup()
    {
        using DicReader dic = WriteSample();
        Assert.NotNull(dic.ReadingId("はし"));
        Assert.Null(dic.ReadingId("はしし"));
        Assert.Null(dic.ReadingId(""));
    }

    [Fact]
    public void OverlongReadingsAreDropped()
    {
        DicWriter w = MakeWriter();
        string overlong = new('あ', DicFormat.MaxReadingLength + 1);
        w.Add(overlong, "長", 5000, 1, 1);
        w.Add("あ", "亜", 5000, 1, 1);
        DicWriter.Stats stats = w.Write(_path);

        Assert.Equal(1, stats.DroppedLongReadings);
        Assert.Equal(1, stats.ReadingCount);
    }

    [Fact]
    public void OutputIsDeterministic()
    {
        using (WriteSample()) { }
        byte[] first = File.ReadAllBytes(_path);

        using (WriteSample()) { }
        byte[] second = File.ReadAllBytes(_path);

        Assert.Equal(first, second);
    }

    [Fact]
    public void RejectsGarbage()
    {
        File.WriteAllBytes(_path, new byte[4096]);
        Assert.Throws<DicException>(() => new DicReader(_path));
    }

    [Fact]
    public void RejectsHeaderCountsExceedingSectionLengths()
    {
        using (WriteSample()) { }
        byte[] data = File.ReadAllBytes(_path);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24, 4), 999);
        File.WriteAllBytes(_path, data);

        Assert.Throws<DicException>(() => new DicReader(_path));
    }

    [Fact]
    public void RejectsMismatchedConnectionMatrix()
    {
        var w = new DicWriter();
        Assert.Throws<DicException>(() => w.SetPosTable(PosNames, [0, 1, 2], PrefixPenalty, SuffixPenalty));
    }
}
