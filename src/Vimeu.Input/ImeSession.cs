using System.Text;
using Vimeu.Engine;

namespace Vimeu.Input;

[Flags]
public enum KeyModifiers : byte
{
    None = 0,
    Shift = 1 << 0,
    Control = 1 << 1,
    Alt = 1 << 2,
    Win = 1 << 3,
}

public static class VirtualKeys
{
    public const ushort Back = 0x08;
    public const ushort Return = 0x0D;
    public const ushort Escape = 0x1B;
    public const ushort Kana = 0x15;
    public const ushort ImeOn = 0x16;
    public const ushort Kanji = 0x19;
    public const ushort ImeOff = 0x1A;
    public const ushort Convert = 0x1C;
    public const ushort NonConvert = 0x1D;
    public const ushort Space = 0x20;
    public const ushort Up = 0x26;
    public const ushort Down = 0x28;
    public const ushort F6 = 0x75;
    public const ushort F7 = 0x76;
    public const ushort Oem1 = 0xBA;      // ';' on US, ':' on JIS
    public const ushort OemPlus = 0xBB;   // ';' on JIS, '=' on US
    public const ushort Oem3 = 0xC0;      // '`' / '~' on US
    public const ushort OemAttn = 0xF0;   // Eisu / Alphanumeric (VK_DBE_ALPHANUMERIC)
    public const ushort OemFinish = 0xF1; // Katakana (VK_DBE_KATAKANA)
    public const ushort OemCopy = 0xF2;   // Hiragana/Katakana
    public const ushort OemAuto = 0xF3;   // Hankaku/Zenkaku
    public const ushort OemEnlw = 0xF4;   // Hankaku/Zenkaku
}

public readonly record struct ImeKeyEvent(ushort VirtualKey, char? Character, KeyModifiers Modifiers);

public sealed record CandidatePage(
    IReadOnlyList<string> Items,
    int SelectedInPage,
    int PageIndex,
    int TotalPages,
    int TotalCandidates);

public sealed record AsyncConversionRequest(
    ulong Generation,
    string Reading,
    int? PreviousRightId,
    int DelayMilliseconds);

public sealed record AutoCommitRequest(
    ulong Generation,
    string Reading,
    int DelayMilliseconds);

/// <summary>
/// Declarative result of processing one keystroke or async event in <see cref="ImeSession"/>.
/// Consumed by Vimeu.Host / Vimeu.Tsf to drive TSF EditSessions and the candidate popup.
/// </summary>
public sealed record SessionAction
{
    public bool Handled { get; init; }
    public string? CommitText { get; init; }
    public string? ComposingText { get; init; }
    public bool ClearComposition { get; init; }
    public bool HideCandidates { get; init; }
    public CandidatePage? Candidates { get; init; }
    public bool? OpenStateChanged { get; init; }
    public string? OpenAdjustmentReading { get; init; }
    /// <summary>
    /// Non-null when Backspace / Ctrl+Backspace in Direct state should ask TSF to verify
    /// that the text immediately before the caret equals this string, and if so call
    /// <see cref="ImeSession.ConfirmReconvert"/>.
    /// </summary>
    public string? PendingReconvertExpectedText { get; init; }
    public AsyncConversionRequest? ScheduleConversion { get; init; }
    public AutoCommitRequest? ScheduleAutoCommit { get; init; }
    public bool CancelPendingTimers { get; init; }

    public static readonly SessionAction PassThrough = new() { Handled = false };
}

public enum ImeStateKind
{
    Direct,
    Composing,
    Converting,
}

/// <summary>
/// Pure, OS-independent Windows IME session state machine.
/// Mirrors macOS VimeuInputController with Windows IME ON/OFF and confirmed keybindings:
/// - Direct / Composing: Shift+Space inserts U+3000
/// - Converting: Shift+Space selects previous candidate
/// - Ctrl+J / Ctrl+U / F6: Hiragana, Ctrl+K / Ctrl+I / F7: Katakana, Ctrl+;: Adjustment Window, Ctrl+M: Commit
/// </summary>
public sealed class ImeSession
{
    public const int PageSize = 10;

    private sealed class ConvertingState(string reading, IReadOnlyList<string> candidates, int selected, int? previousRightId)
    {
        public string Reading { get; } = reading;
        public IReadOnlyList<string> Candidates { get; } = candidates;
        public int Selected { get; set; } = selected;
        public int? PreviousRightId { get; } = previousRightId;
    }

    private sealed record LiveState(string Reading, string BestText);

    private static readonly Dictionary<char, string> Punctuation = new()
    {
        [','] = "、",
        ['.'] = "。",
        ['/'] = "・",
        ['-'] = "ー",
    };

    private readonly Func<string, int, int?, List<Candidate>> _convertNow;
    private readonly Func<PartialCommitBoundaryRules?> _getBoundaryRules;
    private readonly Func<VimeuSettings> _getSettings;
    private readonly Action<string>? _onRecordLastReading;

    private readonly InputBuffer _buffer = new();
    private readonly PartialCommitStability _stability = new();
    private readonly CommitUndo _commitUndo = new();
    private ConvertingState? _converting;
    private LiveState? _liveState;
    private int? _previousRightId;
    private CommitUndo.Entry? _armedReconvert;
    private ulong _generation;

    public bool IsOpen { get; private set; } = true;
    public ulong Generation => _generation;
    public ImeStateKind State =>
        _converting is not null ? ImeStateKind.Converting :
        !_buffer.IsEmpty ? ImeStateKind.Composing :
        ImeStateKind.Direct;

    public string? ActiveReading
    {
        get
        {
            if (_converting is not null) return _converting.Reading;
            if (_buffer.IsEmpty) return null;
            string kana = _buffer.PeekKanaReading();
            return kana.Length > 0 ? kana : null;
        }
    }

    public ImeSession(
        Func<string, int, int?, List<Candidate>> convertNow,
        Func<PartialCommitBoundaryRules?> getBoundaryRules,
        Func<VimeuSettings> getSettings,
        Action<string>? onRecordLastReading = null)
    {
        _convertNow = convertNow;
        _getBoundaryRules = getBoundaryRules;
        _getSettings = getSettings;
        _onRecordLastReading = onRecordLastReading;
    }

    public void SetOpen(bool open)
    {
        IsOpen = open;
    }

    /// <summary>
    /// Fast-path test (for TSF OnTestKeyDown) that checks whether a key *would* be consumed
    /// without mutating session state.
    /// </summary>
    public bool WillHandleKey(ImeKeyEvent key)
    {
        if (IsOpenAdjustmentShortcut(key)) return true;

        if (!IsOpen)
        {
            return IsToggleImeKey(key) || IsForceOnKey(key) || IsDedicatedImeOffKey(key);
        }

        if (IsToggleImeKey(key) || IsDedicatedImeOffKey(key) || IsDedicatedImeOnKey(key)) return true;
        if (State == ImeStateKind.Direct && key.VirtualKey == VirtualKeys.NonConvert && key.Modifiers == KeyModifiers.None)
            return true;

        bool ctrlOnly = (key.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Win)) == KeyModifiers.Control;
        if (ctrlOnly)
        {
            if (key.VirtualKey == 'M') return State != ImeStateKind.Direct;
            if (key.VirtualKey is 'J' or 'K' or 'U' or 'I') return State != ImeStateKind.Direct;
            if (key.VirtualKey == VirtualKeys.Back && (key.Modifiers & KeyModifiers.Shift) == 0 && State == ImeStateKind.Direct)
                return _commitUndo.Current is not null;
            return false;
        }

        if ((key.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Win)) != 0)
            return false;

        if (key.VirtualKey == VirtualKeys.Space && key.Modifiers == KeyModifiers.Shift)
            return true;

        if (key.VirtualKey is VirtualKeys.F6 or VirtualKeys.F7 && key.Modifiers == KeyModifiers.None)
            return State != ImeStateKind.Direct;

        if (_converting is not null)
        {
            if (key.VirtualKey is VirtualKeys.Up or VirtualKeys.Down or VirtualKeys.Space or VirtualKeys.Convert
                or VirtualKeys.Return or VirtualKeys.Back or VirtualKeys.Escape)
                return true;
            if (key.Character is char ch)
            {
                if (ch is >= '1' and <= '9' && TryGetPageCandidateIndex(_converting, ch - '1', out _))
                    return true;
                if (InputBuffer.IsComposingCharacter(ch) || Punctuation.ContainsKey(ch))
                    return true;
            }
            return false; // will commit on KeyDown and pass key through
        }

        if (!_buffer.IsEmpty)
        {
            if (key.VirtualKey is VirtualKeys.Space or VirtualKeys.Convert or VirtualKeys.Return
                or VirtualKeys.Back or VirtualKeys.Escape)
                return true;
            if (key.Character is char ch && (InputBuffer.IsComposingCharacter(ch) || Punctuation.ContainsKey(ch)))
                return true;
            return false;
        }

        // Direct
        if (key.VirtualKey == VirtualKeys.Back && key.Modifiers == KeyModifiers.None &&
            _getSettings().ReconvertOnBackspaceAfterCommit && _commitUndo.Current is not null)
            return true;

        if (key.Character is char dch && (InputBuffer.IsComposingCharacter(dch) || Punctuation.ContainsKey(dch)))
            return true;

        return false;
    }

    public SessionAction HandleKeyDown(ImeKeyEvent key)
    {
        _armedReconvert = null;

        if (IsOpenAdjustmentShortcut(key))
        {
            return new SessionAction
            {
                Handled = true,
                OpenAdjustmentReading = ActiveReading ?? "",
            };
        }

        if (!IsOpen)
        {
            if (IsToggleImeKey(key) || IsForceOnKey(key))
            {
                IsOpen = true;
                return new SessionAction { Handled = true, OpenStateChanged = true };
            }
            if (IsDedicatedImeOffKey(key))
            {
                return new SessionAction { Handled = true };
            }
            return SessionAction.PassThrough;
        }

        if (IsToggleImeKey(key) || IsDedicatedImeOffKey(key))
        {
            SessionAction commit = EndSession(commit: true);
            IsOpen = false;
            _commitUndo.Clear();
            return commit with { Handled = true, OpenStateChanged = false };
        }

        if (IsDedicatedImeOnKey(key))
        {
            return new SessionAction { Handled = true };
        }

        if (State == ImeStateKind.Direct && key.VirtualKey == VirtualKeys.NonConvert && key.Modifiers == KeyModifiers.None)
        {
            IsOpen = false;
            _commitUndo.Clear();
            return new SessionAction { Handled = true, OpenStateChanged = false };
        }

        // One-shot CommitUndo: capture and clear before dispatch.
        CommitUndo.Entry? undoable = _commitUndo.Current;
        _commitUndo.Clear();

        SessionAction result = DispatchKey(key, undoable);
        if (!result.Handled)
            _commitUndo.Clear();
        return result;
    }

    private SessionAction DispatchKey(ImeKeyEvent key, CommitUndo.Entry? undoable)
    {
        bool ctrlOnly = (key.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Win)) == KeyModifiers.Control;
        if (ctrlOnly)
        {
            switch (key.VirtualKey)
            {
                case 'M':
                    if (State == ImeStateKind.Direct) return SessionAction.PassThrough;
                    return EndSession(commit: true) with { Handled = true };

                case 'J':
                case 'U':
                    return HandleKanaConversion(toKatakana: false);

                case 'K':
                case 'I':
                    return HandleKanaConversion(toKatakana: true);

                case VirtualKeys.Back when (key.Modifiers & KeyModifiers.Shift) == 0 && State == ImeStateKind.Direct:
                    return ArmReconvert(undoable);

                default:
                    return SessionAction.PassThrough;
            }
        }

        if ((key.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Win)) != 0)
            return SessionAction.PassThrough;

        // Windows Shift+Space:
        //   Converting -> previous candidate
        //   Direct / Composing -> U+3000 full-width space
        if (key.VirtualKey == VirtualKeys.Space && key.Modifiers == KeyModifiers.Shift)
        {
            if (_converting is not null)
                return MoveCandidateSelection(-1);
            return InsertFullWidthSpace();
        }

        if (key.Modifiers == KeyModifiers.None)
        {
            if (key.VirtualKey == VirtualKeys.F6) return HandleKanaConversion(toKatakana: false);
            if (key.VirtualKey == VirtualKeys.F7) return HandleKanaConversion(toKatakana: true);
        }

        if (_converting is not null)
            return HandleConverting(key);

        if (!_buffer.IsEmpty)
            return HandleComposing(key);

        return HandleDirect(key, undoable);
    }

    private SessionAction InsertFullWidthSpace()
    {
        if (_buffer.IsEmpty)
        {
            return new SessionAction
            {
                Handled = true,
                CommitText = InputBuffer.FullWidthSpace,
            };
        }
        _buffer.AcceptKana(InputBuffer.FullWidthSpace);
        return BuildComposingUpdate();
    }

    private SessionAction HandleDirect(ImeKeyEvent key, CommitUndo.Entry? undoable)
    {
        if (key.VirtualKey == VirtualKeys.Back && key.Modifiers == KeyModifiers.None &&
            _getSettings().ReconvertOnBackspaceAfterCommit)
        {
            return ArmReconvert(undoable);
        }

        if (key.Character is not char ch) return SessionAction.PassThrough;

        if (Punctuation.TryGetValue(ch, out string? punct))
        {
            _buffer.AcceptKana(punct);
            return BuildComposingUpdate();
        }

        if (!InputBuffer.IsComposingCharacter(ch))
            return SessionAction.PassThrough;

        _buffer.Accept(char.ToLowerInvariant(ch));
        return BuildComposingUpdate();
    }

    private SessionAction HandleComposing(ImeKeyEvent key)
    {
        switch (key.VirtualKey)
        {
            case VirtualKeys.Space:
            case VirtualKeys.Convert:
                return StartConverting();

            case VirtualKeys.Return:
                return CommitCurrentComposition() with { Handled = true };

            case VirtualKeys.Back:
                _stability.Reset();
                _buffer.DeleteLast();
                if (_buffer.IsEmpty)
                {
                    TeardownComposing();
                    return new SessionAction
                    {
                        Handled = true,
                        ClearComposition = true,
                        CancelPendingTimers = true,
                    };
                }
                return BuildComposingUpdate();

            case VirtualKeys.Escape:
                TeardownComposing();
                return new SessionAction
                {
                    Handled = true,
                    ClearComposition = true,
                    CancelPendingTimers = true,
                };

            default:
                if (key.Character is char ch)
                {
                    if (InputBuffer.IsComposingCharacter(ch))
                    {
                        _buffer.Accept(char.ToLowerInvariant(ch));
                        return BuildComposingUpdate();
                    }
                    if (Punctuation.TryGetValue(ch, out string? punct))
                    {
                        _buffer.AcceptKana(punct);
                        return BuildComposingUpdate();
                    }
                }
                return CommitCurrentComposition() with { Handled = false };
        }
    }

    private SessionAction HandleConverting(ImeKeyEvent key)
    {
        ConvertingState conv = _converting!;
        switch (key.VirtualKey)
        {
            case VirtualKeys.Up:
                return MoveCandidateSelection(-1);

            case VirtualKeys.Down:
            case VirtualKeys.Space:
            case VirtualKeys.Convert:
                return MoveCandidateSelection(+1);

            case VirtualKeys.Return:
                return CommitConverting(conv) with { Handled = true };

            case VirtualKeys.Back:
            case VirtualKeys.Escape:
                return RevertToComposing(conv);

            default:
                if (key.Character is char ch)
                {
                    if (ch is >= '1' and <= '9' && TryGetPageCandidateIndex(conv, ch - '1', out int idx))
                    {
                        conv.Selected = idx;
                        return CommitConverting(conv) with { Handled = true };
                    }
                    if (InputBuffer.IsComposingCharacter(ch))
                    {
                        SessionAction committed = CommitConverting(conv);
                        _buffer.Accept(char.ToLowerInvariant(ch));
                        SessionAction composing = BuildComposingUpdate();
                        return composing with
                        {
                            Handled = true,
                            CommitText = committed.CommitText,
                            HideCandidates = true,
                        };
                    }
                    if (Punctuation.TryGetValue(ch, out string? punct))
                    {
                        SessionAction committed = CommitConverting(conv);
                        _buffer.AcceptKana(punct);
                        SessionAction composing = BuildComposingUpdate();
                        return composing with
                        {
                            Handled = true,
                            CommitText = committed.CommitText,
                            HideCandidates = true,
                        };
                    }
                }
                return CommitConverting(conv) with { Handled = false };
        }
    }

    private SessionAction MoveCandidateSelection(int delta)
    {
        ConvertingState conv = _converting!;
        conv.Selected = Math.Clamp(conv.Selected + delta, 0, conv.Candidates.Count - 1);
        return new SessionAction
        {
            Handled = true,
            ComposingText = conv.Candidates[conv.Selected],
            Candidates = BuildPage(conv),
        };
    }

    private SessionAction StartConverting()
    {
        string reading = _buffer.FlushForConversion();
        if (reading.Length == 0) return SessionAction.PassThrough;
        RecordLastReading(reading);
        int? context = _previousRightId;
        TeardownComposing();

        List<string> converted = _convertNow(reading, NBest.MaxExpansions, context)
            .Select(static c => c.Text)
            .ToList();
        List<string> candidates = BuildConversionCandidates(reading, converted);

        _converting = new ConvertingState(reading, candidates, selected: 0, context);
        return new SessionAction
        {
            Handled = true,
            ComposingText = candidates[0],
            Candidates = BuildPage(_converting),
            CancelPendingTimers = true,
        };
    }

    private SessionAction HandleKanaConversion(bool toKatakana)
    {
        string reading;
        int? context;
        if (_converting is not null)
        {
            reading = _converting.Reading;
            context = _converting.PreviousRightId;
            _converting = null;
        }
        else if (!_buffer.IsEmpty)
        {
            reading = _buffer.FlushForConversion();
            context = _previousRightId;
        }
        else
        {
            return SessionAction.PassThrough;
        }

        if (reading.Length == 0) return SessionAction.PassThrough;
        RecordLastReading(reading);
        TeardownComposing();

        string[] candidates = [reading, HiraganaToKatakana(reading)];
        _converting = new ConvertingState(reading, candidates, selected: toKatakana ? 1 : 0, context);
        return new SessionAction
        {
            Handled = true,
            ComposingText = _converting.Candidates[_converting.Selected],
            Candidates = BuildPage(_converting),
            CancelPendingTimers = true,
        };
    }

    private SessionAction ArmReconvert(CommitUndo.Entry? undoable)
    {
        if (undoable is null) return SessionAction.PassThrough;
        _armedReconvert = undoable;
        return new SessionAction
        {
            Handled = true,
            PendingReconvertExpectedText = undoable.Text,
        };
    }

    /// <summary>
    /// Called by TSF once it has confirmed the preceding text matches <see cref="SessionAction.PendingReconvertExpectedText"/>.
    /// </summary>
    public SessionAction ConfirmReconvert()
    {
        CommitUndo.Entry? entry = _armedReconvert;
        _armedReconvert = null;
        if (entry is null) return SessionAction.PassThrough;

        List<string> converted = _convertNow(entry.Reading, NBest.MaxExpansions, entry.PreviousRightId)
            .Select(static c => c.Text)
            .ToList();
        List<string> all = BuildConversionCandidates(entry.Reading, converted);
        (IReadOnlyList<string> restored, int selected) = CommitUndo.ReconversionCandidates(entry.Text, all);

        TeardownComposing();
        _converting = new ConvertingState(entry.Reading, restored, selected, entry.PreviousRightId);
        return new SessionAction
        {
            Handled = true,
            ComposingText = restored[selected],
            Candidates = BuildPage(_converting),
            CancelPendingTimers = true,
        };
    }

    public void CancelReconvert() => _armedReconvert = null;

    /// <summary>
    /// Called when an asynchronous debounced conversion completes for <paramref name="generation"/>.
    /// </summary>
    public SessionAction HandleAsyncConversionResult(ulong generation, string reading, IReadOnlyList<Candidate> candidates)
    {
        if (generation != _generation || _converting is not null || _buffer.Reading != reading)
            return SessionAction.PassThrough;

        VimeuSettings settings = _getSettings();
        Candidate? best = candidates.Count > 0 ? candidates[0] : null;
        int stableScalars = _stability.Observe(reading, best, settings.PartialCommit);

        PartialCommitBoundaryRules? rules = _getBoundaryRules();
        if (rules is not null &&
            PartialCommitResult.TryCompute(
                rules, reading, best, settings.PartialCommit,
                liveConversion: settings.LiveConversion,
                stablePrefixScalarCount: stableScalars) is PartialCommitResult prefix)
        {
            _generation++;
            _stability.Reset();
            _commitUndo.Clear();
            _buffer.Reading = prefix.RemainingReading;
            _previousRightId = prefix.PreviousRightId;
            _liveState = settings.LiveConversion && best is not null
                ? new LiveState(prefix.RemainingReading, prefix.RemainingText)
                : null;
            RecordLastReading(reading);

            AsyncConversionRequest? nextReq = BuildAsyncRequest(settings);
            return new SessionAction
            {
                Handled = true,
                CommitText = prefix.Text,
                ComposingText = ComposingDisplayString(settings),
                ScheduleConversion = nextReq,
                CancelPendingTimers = nextReq is null,
            };
        }

        if (!settings.LiveConversion)
            return SessionAction.PassThrough;

        _liveState = best is not null ? new LiveState(reading, best.Text) : null;
        AutoCommitRequest? autoCommit = null;
        if (settings.AutoCommitEnabled && _liveState is not null && _buffer.Converter.Pending.Length == 0)
        {
            autoCommit = new AutoCommitRequest(_generation, reading, settings.AutoCommitDelayMilliseconds);
        }

        return new SessionAction
        {
            Handled = true,
            ComposingText = ComposingDisplayString(settings),
            ScheduleAutoCommit = autoCommit,
        };
    }

    public SessionAction HandleAutoCommitTimer(ulong generation, string reading)
    {
        VimeuSettings settings = _getSettings();
        if (generation != _generation ||
            !settings.LiveConversion ||
            !settings.AutoCommitEnabled ||
            _converting is not null ||
            _buffer.Reading != reading ||
            _buffer.Converter.Pending.Length > 0 ||
            _liveState?.Reading != reading)
        {
            return SessionAction.PassThrough;
        }

        return CommitCurrentComposition() with { Handled = true };
    }

    public SessionAction EndSession(bool commit)
    {
        _armedReconvert = null;
        if (_converting is not null)
        {
            ConvertingState conv = _converting;
            if (commit)
                return CommitConverting(conv);
            _converting = null;
            TeardownComposing();
            return new SessionAction { ClearComposition = true, HideCandidates = true, CancelPendingTimers = true };
        }

        if (!_buffer.IsEmpty)
        {
            if (commit)
                return CommitCurrentComposition();
            TeardownComposing();
            return new SessionAction { ClearComposition = true, HideCandidates = true, CancelPendingTimers = true };
        }

        return new SessionAction { HideCandidates = true, CancelPendingTimers = true };
    }

    public void OnFocusLostOrExternalTerminate()
    {
        RecordLastReading(ActiveReading);
        _commitUndo.Clear();
        _armedReconvert = null;
        _converting = null;
        TeardownComposing();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private void RecordLastReading(string? reading)
    {
        if (!string.IsNullOrEmpty(reading))
            _onRecordLastReading?.Invoke(reading);
    }

    private SessionAction BuildComposingUpdate()
    {
        _generation++;
        RecordLastReading(_buffer.PeekKanaReading());
        VimeuSettings settings = _getSettings();
        if (!settings.PartialCommit.ObservesStability)
            _stability.Reset();

        AsyncConversionRequest? req = BuildAsyncRequest(settings);
        return new SessionAction
        {
            Handled = true,
            ComposingText = ComposingDisplayString(settings),
            ScheduleConversion = req,
            CancelPendingTimers = true,
        };
    }

    private AsyncConversionRequest? BuildAsyncRequest(VimeuSettings settings)
    {
        if (_buffer.Reading.Length == 0) return null;
        bool needed = settings.LiveConversion ||
                      settings.PartialCommit.IsNeeded(_buffer.Reading) ||
                      settings.PartialCommit.ObservesStability;
        if (!needed) return null;
        return new AsyncConversionRequest(
            _generation,
            _buffer.Reading,
            _previousRightId,
            settings.LiveConversionDelayMilliseconds);
    }

    private string ComposingDisplayString(VimeuSettings settings)
    {
        if (settings.LiveConversion &&
            _liveState is not null &&
            _buffer.Reading.StartsWith(_liveState.Reading, StringComparison.Ordinal))
        {
            return _liveState.BestText + _buffer.Reading[_liveState.Reading.Length..] + _buffer.Converter.Pending;
        }
        return _buffer.DisplayString;
    }

    private SessionAction CommitCurrentComposition()
    {
        VimeuSettings settings = _getSettings();
        string reading = _buffer.FlushForConversion();
        int? context = _previousRightId;
        string output = reading;
        RecordLastReading(reading);
        if (settings.LiveConversion &&
            _liveState is not null &&
            reading.StartsWith(_liveState.Reading, StringComparison.Ordinal))
        {
            output = _liveState.BestText + reading[_liveState.Reading.Length..];
        }
        TeardownComposing();
        _commitUndo.Record(output, reading, context);
        return new SessionAction
        {
            CommitText = output,
            HideCandidates = true,
            CancelPendingTimers = true,
        };
    }

    private SessionAction CommitConverting(ConvertingState conv)
    {
        string text = conv.Candidates[conv.Selected];
        RecordLastReading(conv.Reading);
        _converting = null;
        TeardownComposing();
        _commitUndo.Record(text, conv.Reading, conv.PreviousRightId);
        return new SessionAction
        {
            CommitText = text,
            HideCandidates = true,
            CancelPendingTimers = true,
        };
    }

    private SessionAction RevertToComposing(ConvertingState conv)
    {
        _stability.Reset();
        _converting = null;
        _buffer.Reset();
        _buffer.Reading = conv.Reading;
        _previousRightId = conv.PreviousRightId;
        _liveState = null;
        _generation++;
        return new SessionAction
        {
            Handled = true,
            ComposingText = _buffer.DisplayString,
            HideCandidates = true,
            CancelPendingTimers = true,
        };
    }

    private void TeardownComposing()
    {
        _generation++;
        _stability.Reset();
        _previousRightId = null;
        _buffer.Reset();
        _liveState = null;
    }

    public static List<string> BuildConversionCandidates(string reading, IReadOnlyList<string> converted)
    {
        var candidates = new List<string>(converted.Count * 2 + 4);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        IEnumerable<string> sources = converted.Append(reading).Append(HiraganaToKatakana(reading));
        foreach (string text in sources)
        {
            string fullWidth = AsciiDigitsToFullWidth(text);
            if (seen.Add(text)) candidates.Add(text);
            if (seen.Add(fullWidth)) candidates.Add(fullWidth);
        }
        return candidates;
    }

    public static string HiraganaToKatakana(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (Rune rune in s.EnumerateRunes())
        {
            if (rune.Value is >= 0x3041 and <= 0x3096)
                sb.Append(new Rune(rune.Value + 0x60));
            else
                sb.Append(rune);
        }
        return sb.ToString();
    }

    private static string AsciiDigitsToFullWidth(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (Rune rune in s.EnumerateRunes())
        {
            if (rune.Value is >= '0' and <= '9')
                sb.Append(new Rune(rune.Value + 0xFEE0));
            else
                sb.Append(rune);
        }
        return sb.ToString();
    }

    private static CandidatePage BuildPage(ConvertingState conv)
    {
        int total = conv.Candidates.Count;
        int pageIndex = conv.Selected / PageSize;
        int start = pageIndex * PageSize;
        int count = Math.Min(PageSize, total - start);
        var items = new string[count];
        for (int i = 0; i < count; i++)
            items[i] = conv.Candidates[start + i];
        int totalPages = (total + PageSize - 1) / PageSize;
        return new CandidatePage(items, conv.Selected - start, pageIndex, totalPages, total);
    }

    private static bool TryGetPageCandidateIndex(ConvertingState conv, int offsetInPage, out int candidateIndex)
    {
        int pageStart = (conv.Selected / PageSize) * PageSize;
        candidateIndex = pageStart + offsetInPage;
        return candidateIndex >= 0 && candidateIndex < conv.Candidates.Count && offsetInPage < PageSize;
    }

    private static bool IsOpenAdjustmentShortcut(ImeKeyEvent key) =>
        key.Modifiers == KeyModifiers.Control &&
        (key.Character == ';' || key.VirtualKey == VirtualKeys.Oem1 || key.VirtualKey == VirtualKeys.OemPlus && key.Character == ';');

    private static bool IsToggleImeKey(ImeKeyEvent key) =>
        key.VirtualKey is VirtualKeys.OemAuto or VirtualKeys.OemEnlw or VirtualKeys.Kanji ||
        (key.VirtualKey == VirtualKeys.Oem3 && key.Modifiers == KeyModifiers.Alt);

    private static bool IsDedicatedImeOnKey(ImeKeyEvent key) =>
        key.Modifiers == KeyModifiers.None &&
        key.VirtualKey is VirtualKeys.ImeOn or VirtualKeys.Kana;

    private static bool IsDedicatedImeOffKey(ImeKeyEvent key) =>
        key.Modifiers == KeyModifiers.None &&
        key.VirtualKey is VirtualKeys.ImeOff or VirtualKeys.OemAttn;

    private static bool IsForceOnKey(ImeKeyEvent key) =>
        (key.Modifiers == KeyModifiers.None &&
         key.VirtualKey is VirtualKeys.ImeOn or VirtualKeys.Kana or VirtualKeys.Convert or VirtualKeys.OemCopy or VirtualKeys.OemFinish) ||
        (key.Modifiers == KeyModifiers.Shift && key.VirtualKey == VirtualKeys.OemFinish);
}
