using System.Text;
using Vimeu.Dict;
using Vimeu.Engine;
using Vimeu.UserDict;
using Xunit;

namespace Vimeu.Engine.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string _tempDir;

    public EngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vimeu-engine-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string WriteToyDic(
        string[] posNames,
        short[] connection,
        ushort[] prefixPenalty,
        ushort[] suffixPenalty,
        (string Reading, string Surface, int Cost, int Lid, int Rid)[] words,
        int unknownPosId = 1,
        string name = "toy.dic")
    {
        string path = Path.Combine(_tempDir, name);
        var w = new DicWriter();
        w.SetPosTable(posNames, connection, prefixPenalty, suffixPenalty, unknownPosId);
        foreach (var (r, s, c, l, rr) in words)
            w.Add(r, s, c, l, rr);
        w.Write(path);
        return path;
    }

    private string WriteStandardToyDic()
    {
        // 0: BOS/EOS
        // 1: 名詞,一般,*
        // 2: 助詞,格助詞,*
        // 3: 動詞,自立,*
        // 4: 名詞,接尾,*
        // 5: 接頭詞,名詞接続,*
        string[] pos =
        [
            "BOS/EOS,*,*,*,*,*,*",
            "名詞,一般,*,*,*,*,*",
            "助詞,格助詞,一般,*,*,*,*",
            "動詞,自立,*,*,五段,基本形,*",
            "名詞,接尾,一般,*,*,*,*",
            "接頭詞,名詞接続,*,*,*,*,*",
        ];
        int n = pos.Length;
        short[] conn = new short[n * n];
        Array.Fill(conn, (short)500);
        // Natural transitions
        conn[0 * n + 1] = 100;  // BOS -> 名詞
        conn[0 * n + 3] = 2000; // BOS -> 動詞
        conn[1 * n + 2] = 50;   // 名詞 -> 助詞
        conn[2 * n + 3] = 60;   // 助詞 -> 動詞
        conn[3 * n + 0] = 70;   // 動詞 -> EOS
        conn[1 * n + 0] = 80;   // 名詞 -> EOS
        conn[4 * n + 2] = 50;   // 接尾 -> 助詞

        ushort[] prefix = [0, 0, 3000, 0, 0, 0];
        ushort[] suffix = [0, 0, 1000, 0, 0, 2000];

        (string, string, int, int, int)[] words =
        [
            ("かわ", "川", 1000, 1, 1),
            ("かわ", "皮", 1015, 1, 1),
            ("を", "を", 200, 2, 2),
            ("むく", "向く", 1000, 3, 3),
            ("むく", "剥く", 1950, 3, 3),
            ("むく", "無垢", 6000, 1, 1), // far behind (> 3453 window)
            ("き", "期", 900, 4, 4),      // hostless suffix at start
            ("は", "は", 200, 2, 2),
            ("じゅくした", "熟した", 1000, 3, 3),
            ("したい", "死体", 5160, 1, 1),
            ("したい", "したい", 3219, 3, 3),
        ];

        return WriteToyDic(pos, conn, prefix, suffix, words, unknownPosId: 1);
    }

    [Fact]
    public void NBestMatchesExhaustiveSearchAndCostIdentityHolds()
    {
        string path = WriteStandardToyDic();
        using var dic = new DicReader(path);
        var source = new DicReaderSource(dic);
        var converter = new Converter(source);

        string reading = "かわをむく";
        List<Candidate> nbest = converter.Convert(reading, limit: 20);

        // Exhaustive DFS over lattice
        Rune[] runes = reading.EnumerateRunes().ToArray();
        byte[] codes = source.Encode(reading);
        Lattice lattice = Lattice.Build(runes, codes, source);

        var bestByText = new Dictionary<string, int>(StringComparer.Ordinal);
        void Dfs(int pos, int prevRid, int accCost, string accText)
        {
            if (pos == lattice.Length)
            {
                int total = accCost + source.TransitionCost(prevRid, 0);
                if (!bestByText.TryGetValue(accText, out int prev) || total < prev)
                    bestByText[accText] = total;
                return;
            }
            foreach (int idx in lattice.BeginIndices[pos])
            {
                LatticeNode node = lattice.Nodes[idx];
                int nextCost = accCost + source.TransitionCost(prevRid, node.Lid) + node.WCost;
                Dfs(node.End, node.Rid, nextCost, accText + node.Surface);
            }
        }
        Dfs(0, 0, 0, "");

        var expected = bestByText.OrderBy(static kv => kv.Value).Take(nbest.Count).ToList();
        Assert.Equal(expected.Select(static kv => kv.Value), nbest.Select(static c => c.Cost));
        Assert.Equal("川を向く", nbest[0].Text);

        foreach (Candidate c in nbest)
        {
            Assert.Equal(c.WordCost + c.ConnectionCost + c.CollocationCost, c.Cost);
        }
    }

    [Fact]
    public void ContinuationUsesPreviousRightIdAndSkipsPrefixPenalty()
    {
        string path = WriteStandardToyDic();
        using var dic = new DicReader(path);
        var converter = new Converter(dic);

        // From BOS: 死体 (5160 + 100 + 80 = 5340) vs したい (3219 + 2000 + 70 = 5289) -> let's test prefix penalty on 助詞 "を"
        Candidate fromBos = converter.Convert("を", limit: 1)[0];
        // From 名詞 (rid=1): no prefixPenalty(2)=3000, and trans(1,2)=50 instead of trans(0,2)=500
        Candidate fromNoun = converter.Convert("を", limit: 1, previousRightId: 1)[0];

        Assert.Equal(200 + 3000 + 1000, fromBos.WordCost);
        Assert.Equal(200 + 1000, fromNoun.WordCost);
        Assert.Equal(50, fromNoun.Boundaries[0].Cost);
        Assert.Equal(1, fromNoun.Boundaries[0].Rid);
        Assert.Equal(fromNoun.WordCost + fromNoun.ConnectionCost, fromNoun.Cost);
    }

    [Fact]
    public void CollocationPositiveWindowAndNegativeHardExclusion()
    {
        string dicPath = WriteStandardToyDic();
        string userDir = Path.Combine(_tempDir, "user-coll");
        using var dic = new DicReader(dicPath);
        var editor = new DictionaryEditor(dic, new UserDictionaryStore(userDir));

        // Before collocation: 川を向く wins over 皮を剥く
        var before = new Converter(editor.Dictionary).Convert("かわをむく", limit: 10);
        Assert.Equal("川を向く", before[0].Text);

        // Add positive collocation 皮 -> 剥く (within 3453 window)
        editor.AddPositiveCollocation("皮", "剥く");
        var afterPos = new Converter(editor.Dictionary).Convert("かわをむく", limit: 10);
        Assert.Equal("皮を剥く", afterPos[0].Text);
        Assert.Equal(-UserDictConstants.CollocationBonus, afterPos[0].CollocationCost);
        Assert.Equal(afterPos[0].WordCost + afterPos[0].ConnectionCost + afterPos[0].CollocationCost, afterPos[0].Cost);

        // Window guard: 皮 -> 無垢 is > 3453 behind top, must NOT be promoted
        editor.RemoveCollocation("皮", "剥く");
        editor.AddPositiveCollocation("皮", "無垢");
        var windowCheck = new Converter(editor.Dictionary).Convert("かわをむく", limit: 10);
        Assert.Equal("川を向く", windowCheck[0].Text);

        // Negative collocation (unordered): excludes 川を向く even though it is Viterbi #1
        editor.RemoveCollocation("皮", "無垢");
        editor.AddNegativeCollocation("向く", "川"); // reversed order!
        var afterNeg = new Converter(editor.Dictionary).Convert("かわをむく", limit: 10);
        Assert.DoesNotContain(afterNeg, static c => c.Text == "川を向く");
        Assert.Equal("皮を向く", afterNeg[0].Text);
    }

    [Fact]
    public void HostlessSuffixCanParticipateInCollocation()
    {
        string dicPath = WriteStandardToyDic();
        using var dic = new DicReader(dicPath);
        var source = new DicReaderSource(dic);
        var converter = new Converter(source);

        Candidate top = converter.Convert("きはじゅくした", limit: 1)[0];
        Assert.Equal("期は熟した", top.Text);

        List<CollocationKey> pairs = Collocation.Pairs(top.Segments, source);
        Assert.Equal([new CollocationKey("期", "熟した")], pairs);
    }

    [Fact]
    public void ConnectionEditTouchesExactlyOneCellAndTracksPosNameAcrossRenumbering()
    {
        string dicPath1 = WriteStandardToyDic();
        string userDir = Path.Combine(_tempDir, "user-conn");
        using (var dic1 = new DicReader(dicPath1))
        {
            var editor = new DictionaryEditor(dic1, new UserDictionaryStore(userDir));
            editor.SetConnectionCost(rid: 0, lid: 3, cost: 123);

            // Exactly one cell changed
            OverlaidDictionary overlay = editor.Dictionary;
            for (int r = 0; r < overlay.PosCount; r++)
            {
                for (int l = 0; l < overlay.PosCount; l++)
                {
                    if (r == 0 && l == 3)
                        Assert.Equal(123, overlay.TransitionCost(r, l));
                    else
                        Assert.Equal(dic1.TransitionCost(r, l), overlay.TransitionCost(r, l));
                }
            }
        }

        // Rebuild dictionary with POS IDs shifted (insert extra POS at index 1)
        string[] shiftedPos =
        [
            "BOS/EOS,*,*,*,*,*,*",
            "感動詞,*,*,*,*,*,*",
            "名詞,一般,*,*,*,*,*",
            "助詞,格助詞,一般,*,*,*,*",
            "動詞,自立,*,*,五段,基本形,*", // was 3, now 4!
        ];
        int n = shiftedPos.Length;
        short[] conn2 = new short[n * n];
        Array.Fill(conn2, (short)999);
        string dicPath2 = WriteToyDic(shiftedPos, conn2, new ushort[n], new ushort[n], [("あ", "あ", 100, 2, 2)], unknownPosId: 2, name: "shifted.dic");

        using var dic2 = new DicReader(dicPath2);
        var editor2 = new DictionaryEditor(dic2, new UserDictionaryStore(userDir));
        // The saved POS-name edit must follow "動詞,自立,..." to its new ID (4), leaving old ID (3) untouched!
        Assert.Equal(123, editor2.Dictionary.TransitionCost(0, 4));
        Assert.Equal(999, editor2.Dictionary.TransitionCost(0, 3));
    }

    [Fact]
    public void WordEditOverrideAddDeleteReviveReset()
    {
        string dicPath = WriteStandardToyDic();
        string userDir = Path.Combine(_tempDir, "user-word");
        using var dic = new DicReader(dicPath);
        var editor = new DictionaryEditor(dic, new UserDictionaryStore(userDir));

        // Override: boost 皮 over 川
        editor.BoostWord("かわ", "皮", steps: 1);
        Assert.Equal("皮を向く", new Converter(editor.Dictionary).Best("かわをむく"));

        // Delete system word 皮 -> hidden
        editor.DeleteWord("かわ", "皮");
        Assert.Equal("川を向く", new Converter(editor.Dictionary).Best("かわをむく"));

        // Revive preserves tuned cost
        editor.ReviveWord("かわ", "皮");
        Assert.Equal("皮を向く", new Converter(editor.Dictionary).Best("かわをむく"));

        // Reset restores system cost
        editor.ResetWord("かわ", "皮");
        Assert.Equal("川を向く", new Converter(editor.Dictionary).Best("かわをむく"));

        // Add user word not in system dictionary (reading must use alphabet present in dic)
        Assert.False(editor.CanIndexReading("びみゅ"));
        Assert.True(editor.CanIndexReading("きく"));
        editor.SetWordCost("きく", "菊", 100);
        Assert.Equal("菊", new Converter(editor.Dictionary).Best("きく"));
    }

    [Fact]
    public void PartialCommitBoundaryRulesMatchPosFeatures()
    {
        string dicPath = WriteStandardToyDic();
        using var dic = new DicReader(dicPath);
        var rules = new PartialCommitBoundaryRules(new DicReaderSource(dic));

        Assert.True(rules.Allows(leftRightId: 1, rightLeftId: 1));  // 名詞 | 名詞
        Assert.False(rules.Allows(leftRightId: 1, rightLeftId: 2)); // 名詞 | 助詞 (disallowed)
        Assert.False(rules.Allows(leftRightId: 1, rightLeftId: 4)); // 名詞 | 接尾 (disallowed)
        Assert.False(rules.Allows(leftRightId: 5, rightLeftId: 1)); // 接頭詞 | 名詞 (disallowed)
    }
}
