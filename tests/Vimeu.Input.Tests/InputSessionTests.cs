using Vimeu.Engine;
using Vimeu.Input;
using Xunit;

namespace Vimeu.Input.Tests;

public sealed class InputSessionTests
{
    private static string FeedRomaji(string input)
    {
        var buf = new InputBuffer();
        foreach (char c in input)
            buf.Accept(c);
        return buf.FlushForConversion();
    }

    [Fact]
    public void RomajiConverterHandlesBasicSokuonNAndDigits()
    {
        Assert.Equal("きょうはいいてんき", FeedRomaji("kyouhaiitennki"));
        Assert.Equal("きって", FeedRomaji("kitte"));
        Assert.Equal("かんたん", FeedRomaji("kantan"));
        Assert.Equal("しんい", FeedRomaji("shinn'i".Replace("nn'", "nn")));
        Assert.Equal("ん1", FeedRomaji("n1"));
        Assert.Equal("ぁぃぅぇぉっゃゅょ", FeedRomaji("xaxixuxexoxtuxyaxyuxyo"));
        Assert.Equal("ふぁふぃふぇふぉ", FeedRomaji("fafifefo"));
    }

    [Fact]
    public void ShiftSpaceBehavesAsFullWidthSpaceInDirectAndComposingAndPreviousCandidateInConverting()
    {
        var settings = new VimeuSettings { LiveConversion = false };
        var session = new ImeSession(
            convertNow: (reading, _, _) => [
                new Candidate("川", 100, 100, 0, 0, [], [], []),
                new Candidate("皮", 115, 115, 0, 0, [], [], []),
                new Candidate("河", 130, 130, 0, 0, [], [], []),
            ],
            getBoundaryRules: () => null,
            getSettings: () => settings);

        // 1. Direct + Shift+Space => U+3000 committed directly
        SessionAction directSpace = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Space, ' ', KeyModifiers.Shift));
        Assert.True(directSpace.Handled);
        Assert.Equal("\u3000", directSpace.CommitText);

        // 2. Composing + Shift+Space => U+3000 appended to reading
        session.HandleKeyDown(new ImeKeyEvent('K', 'k', KeyModifiers.None));
        session.HandleKeyDown(new ImeKeyEvent('A', 'a', KeyModifiers.None));
        SessionAction compSpace = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Space, ' ', KeyModifiers.Shift));
        Assert.True(compSpace.Handled);
        Assert.Equal("か\u3000", compSpace.ComposingText);

        // Clear and enter Converting
        session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Escape, null, KeyModifiers.None));
        foreach (char c in "kawa")
            session.HandleKeyDown(new ImeKeyEvent(char.ToUpperInvariant(c), c, KeyModifiers.None));

        SessionAction convStart = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Space, ' ', KeyModifiers.None));
        Assert.Equal("川", convStart.ComposingText);
        Assert.Equal(0, convStart.Candidates!.SelectedInPage);

        // Next candidate via Space
        SessionAction next = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Space, ' ', KeyModifiers.None));
        Assert.Equal("皮", next.ComposingText);
        Assert.Equal(1, next.Candidates!.SelectedInPage);

        // 3. Converting + Shift+Space => Previous candidate!
        SessionAction prev = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Space, ' ', KeyModifiers.Shift));
        Assert.Equal("川", prev.ComposingText);
        Assert.Equal(0, prev.Candidates!.SelectedInPage);
    }

    [Fact]
    public void ConversionCandidatesIncludeFullWidthDigitsImmediatelyAfterAscii()
    {
        List<string> list = ImeSession.BuildConversionCandidates("2026ねん", ["2026年"]);
        Assert.Equal(["2026年", "２０２６年", "2026ねん", "２０２６ねん", "2026ネン", "２０２６ネン"], list);
    }

    [Fact]
    public void CommitUndoReconvertAndF6F7KanaSwitch()
    {
        var settings = new VimeuSettings { LiveConversion = false, ReconvertOnBackspaceAfterCommit = true };
        var session = new ImeSession(
            convertNow: (reading, _, _) => [
                new Candidate("漢字", 100, 100, 0, 0, [], [], []),
                new Candidate("感じ", 120, 120, 0, 0, [], [], []),
            ],
            getBoundaryRules: () => null,
            getSettings: () => settings);

        foreach (char c in "kanji")
            session.HandleKeyDown(new ImeKeyEvent(char.ToUpperInvariant(c), c, KeyModifiers.None));

        // F7 forces Katakana
        SessionAction kata = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.F7, null, KeyModifiers.None));
        Assert.Equal("カンジ", kata.ComposingText);

        // Enter commits "カンジ"
        SessionAction commit = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Return, '\r', KeyModifiers.None));
        Assert.Equal("カンジ", commit.CommitText);

        // Immediate Backspace arms CommitUndo for "カンジ"
        SessionAction arm = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Back, null, KeyModifiers.None));
        Assert.True(arm.Handled);
        Assert.Equal("カンジ", arm.PendingReconvertExpectedText);

        // ConfirmReconvert restores Converting with "カンジ" selected (at index 3 of ["漢字", "感じ", "かんじ", "カンジ"])
        SessionAction restored = session.ConfirmReconvert();
        Assert.Equal("カンジ", restored.ComposingText);
        Assert.Equal(3, restored.Candidates!.SelectedInPage);
        Assert.Equal("カンジ", restored.Candidates.Items[3]);
    }

    [Fact]
    public void CtrlUAndCtrlIKanaConversion()
    {
        var settings = new VimeuSettings { LiveConversion = false };
        var session = new ImeSession(
            convertNow: (_, _, _) => [new Candidate("漢字", 100, 100, 0, 0, [], [], [])],
            getBoundaryRules: () => null,
            getSettings: () => settings);

        // Direct state: Ctrl+U / Ctrl+I pass through
        var ctrlU = new ImeKeyEvent('U', 'u', KeyModifiers.Control);
        var ctrlI = new ImeKeyEvent('I', 'i', KeyModifiers.Control);
        Assert.False(session.WillHandleKey(ctrlU));
        Assert.False(session.WillHandleKey(ctrlI));
        Assert.False(session.HandleKeyDown(ctrlU).Handled);
        Assert.False(session.HandleKeyDown(ctrlI).Handled);

        foreach (char c in "kanji")
            session.HandleKeyDown(new ImeKeyEvent(char.ToUpperInvariant(c), c, KeyModifiers.None));

        // Composing state: Ctrl+I converts to Katakana
        Assert.True(session.WillHandleKey(ctrlI));
        SessionAction kata = session.HandleKeyDown(ctrlI);
        Assert.True(kata.Handled);
        Assert.Equal("カンジ", kata.ComposingText);
        Assert.Equal(ImeStateKind.Converting, session.State);

        // Converting state: Ctrl+U converts to Hiragana
        Assert.True(session.WillHandleKey(ctrlU));
        SessionAction hira = session.HandleKeyDown(ctrlU);
        Assert.True(hira.Handled);
        Assert.Equal("かんじ", hira.ComposingText);
        Assert.Equal(ImeStateKind.Converting, session.State);

        // Converting state: Ctrl+I switches back to Katakana
        SessionAction kataAgain = session.HandleKeyDown(ctrlI);
        Assert.True(kataAgain.Handled);
        Assert.Equal("カンジ", kataAgain.ComposingText);
    }

    [Fact]
    public void PartialCommitRespectsStabilityAndBoundaryRules()
    {
        // POS: 0=BOS/EOS, 1=名詞, 2=助詞
        var rules = new PartialCommitBoundaryRules(["BOS/EOS,*,*,*", "名詞,一般,*", "助詞,格助詞,*"]);
        var settings = new PartialCommitSettings
        {
            Enabled = true,
            Length = 6,
            RequiresStableCandidate = true,
            StableLength = 2,
        };
        var stability = new PartialCommitStability();

        // Reading length 4: "あいうえ" -> [名詞 "あい"(1,1), 助詞 "う"(2,2), 名詞 "え"(1,1)]
        var cand1 = new Candidate(
            "愛う絵", 100, 100, 0, 0, [],
            [new Segment("あい", "愛", 30, 1, 1), new Segment("う", "う", 20, 2, 2), new Segment("え", "絵", 50, 1, 1)],
            []);
        Assert.Equal(0, stability.Observe("あいうえ", cand1, settings));

        // Reading length 6 (+2 chars): "あいうえおか" -> leading words survived +2 chars!
        var cand2 = new Candidate(
            "愛う絵丘", 150, 150, 0, 0, [],
            [
                new Segment("あい", "愛", 30, 1, 1),
                new Segment("う", "う", 20, 2, 2),
                new Segment("え", "絵", 50, 1, 1),
                new Segment("おか", "丘", 50, 1, 1),
            ],
            []);
        int stableScalars = stability.Observe("あいうえおか", cand2, settings);
        Assert.Equal(4, stableScalars); // "あい"+"う"+"え" = 4 scalars survived +2

        // RetainedLength = 6/2 = 3 -> limit is index 3 ("あいう").
        // Boundary after "あい" (1 -> 2 助詞) is disallowed!
        // Boundary after "う" (2 -> 1 名詞) IS allowed and equals limit 3!
        PartialCommitResult? pc = PartialCommitResult.TryCompute(rules, "あいうえおか", cand2, settings, liveConversion: true, stableScalars);
        Assert.NotNull(pc);
        Assert.Equal("あいう", pc.Reading);
        Assert.Equal("愛う", pc.Text);
        Assert.Equal("えおか", pc.RemainingReading);
        Assert.Equal("絵丘", pc.RemainingText);
        Assert.Equal(2, pc.PreviousRightId);
    }

    [Fact]
    public void ImeToggleAndCtrlSemicolonWorkInOffState()
    {
        var session = new ImeSession((_, _, _) => [], () => null, () => new VimeuSettings());

        // Toggle OFF with Hankaku/Zenkaku
        SessionAction off = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.OemAuto, null, KeyModifiers.None));
        Assert.True(off.Handled);
        Assert.Equal(false, off.OpenStateChanged);
        Assert.False(session.IsOpen);

        // Normal key passes through while OFF
        Assert.False(session.HandleKeyDown(new ImeKeyEvent('A', 'a', KeyModifiers.None)).Handled);

        // Ctrl+; still opens Adjustment Window while OFF
        SessionAction adj = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Oem1, ';', KeyModifiers.Control));
        Assert.True(adj.Handled);
        Assert.NotNull(adj.OpenAdjustmentReading);

        // Convert key turns IME back ON
        SessionAction on = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Convert, null, KeyModifiers.None));
        Assert.True(on.Handled);
        Assert.Equal(true, on.OpenStateChanged);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void DedicatedImeOnAndImeOffKeysAreIdempotentAndCommitOnOff()
    {
        var settings = new VimeuSettings { LiveConversion = false };
        var session = new ImeSession((_, _, _) => [], () => null, () => settings);

        // Type "ka" -> Composing "か"
        session.HandleKeyDown(new ImeKeyEvent('K', 'k', KeyModifiers.None));
        session.HandleKeyDown(new ImeKeyEvent('A', 'a', KeyModifiers.None));

        // Dedicated VK_IME_OFF (0x1A) commits "か" and turns IME OFF
        SessionAction off = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.ImeOff, null, KeyModifiers.None));
        Assert.True(off.Handled);
        Assert.Equal("か", off.CommitText);
        Assert.Equal(false, off.OpenStateChanged);
        Assert.False(session.IsOpen);

        // Pressing VK_IME_OFF again while OFF is consumed as no-op
        SessionAction offAgain = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.ImeOff, null, KeyModifiers.None));
        Assert.True(offAgain.Handled);
        Assert.Null(offAgain.OpenStateChanged);
        Assert.False(session.IsOpen);

        // Dedicated VK_IME_ON (0x16) turns IME ON
        SessionAction on = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.ImeOn, null, KeyModifiers.None));
        Assert.True(on.Handled);
        Assert.Equal(true, on.OpenStateChanged);
        Assert.True(session.IsOpen);

        // Pressing VK_IME_ON again while ON is consumed as no-op
        SessionAction onAgain = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.ImeOn, null, KeyModifiers.None));
        Assert.True(onAgain.Handled);
        Assert.Null(onAgain.OpenStateChanged);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void LastInputReadingIsRecordedAsKanaAcrossAllInputPaths()
    {
        var settings = new VimeuSettings { LiveConversion = false };
        string? lastRecorded = null;
        var session = new ImeSession(
            convertNow: (_, _, _) => [new Candidate("漢字", 100, 100, 0, 0, [], [], [])],
            getBoundaryRules: () => null,
            getSettings: () => settings,
            onRecordLastReading: r => lastRecorded = r);

        // 1. Unconverted commit (Enter while Composing with LiveConversion OFF) records kana
        foreach (char c in "ohayou")
            session.HandleKeyDown(new ImeKeyEvent(char.ToUpperInvariant(c), c, KeyModifiers.None));
        SessionAction enter = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Return, '\r', KeyModifiers.None));
        Assert.Equal("おはよう", enter.CommitText);
        Assert.Equal("おはよう", lastRecorded);

        // 2. Ctrl+; while Composing with trailing 'n' passes flushed kana reading
        foreach (char c in "kan")
            session.HandleKeyDown(new ImeKeyEvent(char.ToUpperInvariant(c), c, KeyModifiers.None));
        SessionAction adj = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Oem1, ';', KeyModifiers.Control));
        Assert.True(adj.Handled);
        Assert.Equal("かん", adj.OpenAdjustmentReading);
        Assert.Equal("かん", lastRecorded);

        // 3. Escape cancels composition, but last kana reading remains recorded
        session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Escape, null, KeyModifiers.None));
        Assert.Equal(ImeStateKind.Direct, session.State);
        Assert.Equal("かん", lastRecorded);

        // 4. Katakana conversion (F7) + commit still records hiragana reading
        foreach (char c in "kanji")
            session.HandleKeyDown(new ImeKeyEvent(char.ToUpperInvariant(c), c, KeyModifiers.None));
        session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.F7, null, KeyModifiers.None));
        SessionAction kataCommit = session.HandleKeyDown(new ImeKeyEvent(VirtualKeys.Return, '\r', KeyModifiers.None));
        Assert.Equal("カンジ", kataCommit.CommitText);
        Assert.Equal("かんじ", lastRecorded);

        // 5. Focus lost while Composing keeps last kana reading
        foreach (char c in "nihongo")
            session.HandleKeyDown(new ImeKeyEvent(char.ToUpperInvariant(c), c, KeyModifiers.None));
        session.OnFocusLostOrExternalTerminate();
        Assert.Equal(ImeStateKind.Direct, session.State);
        Assert.Equal("にほんご", lastRecorded);
    }
}
