using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Vimeu.Ipc;

namespace Vimeu.Tsf;

/// <summary>
/// Thin in-process TSF Text Input Processor (<c>VimeuTip.dll</c>).
/// Forwards keystrokes to <c>VimeuHost.exe</c> over Named Pipe, applies TSF compositions
/// via <see cref="ITfEditSession"/>, and renders the candidate popup in-process.
/// </summary>
[GeneratedComClass]
public sealed partial class VimeuTextService :
    ITfTextInputProcessorEx,
    ITfThreadMgrEventSink,
    ITfKeyEventSink,
    ITfCompositionSink,
    ITfCompartmentEventSink,
    ITfDisplayAttributeProvider
{
    private static long _nextSessionCounter;

    private readonly ulong _sessionId = (ulong)(((long)Environment.ProcessId << 24) ^ Interlocked.Increment(ref _nextSessionCounter));
    private readonly ConcurrentQueue<IpcResponse> _pendingAsyncUpdates = new();

    private ITfThreadMgr? _threadMgr;
    private uint _clientId;
    private uint _threadMgrSinkCookie = TsfConstants.TF_INVALID_COOKIE;
    private uint _openCloseSinkCookie = TsfConstants.TF_INVALID_COOKIE;
    private uint _inputAttrAtom;
    private uint _convertedAttrAtom;
    private ITfLangBarItemMgr? _langBarMgr;
    private LangBarIndicator? _langBarIndicator;
    private ITfComposition? _composition;
    private ITfContext? _focusedContext;
    private PipeClient? _pipe;
    private CandidateWindow? _candidateWindow;
    private bool _isOpen = true;
    private ulong _lastAppliedGeneration;

    // ── ITfDisplayAttributeProvider ─────────────────────────────────────────

    public int EnumDisplayAttributeInfo(out IEnumTfDisplayAttributeInfo ppEnum)
    {
        ppEnum = new VimeuEnumDisplayAttributeInfo();
        return TsfConstants.S_OK;
    }

    public int GetDisplayAttributeInfo(in Guid guid, out ITfDisplayAttributeInfo? ppInfo)
    {
        if (guid == VimeuGuids.DisplayAttrInput)
        {
            ppInfo = VimeuDisplayAttributeInfo.CreateInput();
            return TsfConstants.S_OK;
        }
        if (guid == VimeuGuids.DisplayAttrConverted)
        {
            ppInfo = VimeuDisplayAttributeInfo.CreateConverted();
            return TsfConstants.S_OK;
        }
        ppInfo = null;
        return TsfConstants.E_INVALIDARG;
    }

    private void RegisterDisplayAttributeAtoms()
    {
        Guid clsidCatMgr = new("A4B544A1-438D-4B41-9325-869523E2D6C7");
        Guid iidCatMgr = new("C3ACEFB5-F69D-4905-938F-FCADCF4BE830");
        if (CoCreateInstance(in clsidCatMgr, 0, 1 /* CLSCTX_INPROC_SERVER */, in iidCatMgr, out nint pCatMgr) == TsfConstants.S_OK &&
            pCatMgr != 0)
        {
            try
            {
                var catMgr = (ITfCategoryMgr)DllExports.ComWrappers.GetOrCreateObjectForComInstance(pCatMgr, CreateObjectFlags.None);
                _ = catMgr.RegisterGUID(in VimeuGuids.DisplayAttrInput, out _inputAttrAtom);
                _ = catMgr.RegisterGUID(in VimeuGuids.DisplayAttrConverted, out _convertedAttrAtom);
            }
            finally
            {
                Marshal.Release(pCatMgr);
            }
        }
    }

    private static void ApplyDisplayAttribute(uint ec, ITfContext context, ITfRange range, uint atom)
    {
        if (atom == 0) return;
        if (context.GetProperty(in VimeuGuids.PropAttribute, out ITfProperty? prop) == TsfConstants.S_OK && prop is not null)
        {
            var val = VariantInt32.FromInt32((int)atom);
            _ = prop.SetValue(ec, range, in val);
        }
    }

    private static void ClearDisplayAttribute(uint ec, ITfContext context, ITfRange range)
    {
        if (context.GetProperty(in VimeuGuids.PropAttribute, out ITfProperty? prop) == TsfConstants.S_OK && prop is not null)
        {
            _ = prop.Clear(ec, range);
        }
    }

    // ── ITfTextInputProcessor / Ex ──────────────────────────────────────────

    public int Activate(ITfThreadMgr ptim, uint tid) => ActivateEx(ptim, tid, 0);

    public int ActivateEx(ITfThreadMgr ptim, uint tid, uint dwFlags)
    {
        _threadMgr = ptim;
        _clientId = tid;

        _candidateWindow = new CandidateWindow(ProcessPendingAsyncUpdates);
        _pipe = new PipeClient();
        _pipe.StartAsyncSubscription(_sessionId, push =>
        {
            _pendingAsyncUpdates.Enqueue(push);
            _candidateWindow?.PostAsyncNotification();
        });

        // Advise ThreadMgrEventSink
        if (ptim is ITfSource source)
        {
            nint punk = DllExports.ComWrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
            try
            {
                _ = source.AdviseSink(in VimeuGuids.IidITfThreadMgrEventSink, punk, out _threadMgrSinkCookie);
            }
            finally
            {
                Marshal.Release(punk);
            }
        }

        // Advise KeyEventSink
        if (ptim is ITfKeystrokeMgr keyMgr)
        {
            _ = keyMgr.AdviseKeyEventSink(tid, this, true);
        }

        // Register display attribute GUID atoms (Input = dotted underline, Converted = solid underline)
        RegisterDisplayAttributeAtoms();

        // Sync initial IME Open/Close compartment ("あ" / "A")
        SyncOpenCloseFromCompartment();
        SetConversionModeCompartment();
        InitLangBarIndicator();

        if (ptim.GetFocus(out ITfDocumentMgr? docMgr) == TsfConstants.S_OK && docMgr is not null)
        {
            _ = docMgr.GetTop(out _focusedContext);
        }

        return TsfConstants.S_OK;
    }

    public int Deactivate()
    {
        if (_threadMgr is ITfKeystrokeMgr keyMgr)
            _ = keyMgr.UnadviseKeyEventSink(_clientId);

        if (_threadMgr is ITfSource source && _threadMgrSinkCookie != TsfConstants.TF_INVALID_COOKIE)
        {
            _ = source.UnadviseSink(_threadMgrSinkCookie);
            _threadMgrSinkCookie = TsfConstants.TF_INVALID_COOKIE;
        }

        if (_threadMgr is ITfCompartmentMgr compMgr &&
            _openCloseSinkCookie != TsfConstants.TF_INVALID_COOKIE &&
            compMgr.GetCompartment(in VimeuGuids.CompartmentKeyboardOpenClose, out ITfCompartment comp) == TsfConstants.S_OK &&
            comp is ITfSource compSource)
        {
            _ = compSource.UnadviseSink(_openCloseSinkCookie);
            _openCloseSinkCookie = TsfConstants.TF_INVALID_COOKIE;
        }

        if (_langBarMgr is not null && _langBarIndicator is not null)
        {
            _ = _langBarMgr.RemoveItem(_langBarIndicator);
            _langBarIndicator = null;
            _langBarMgr = null;
        }

        _composition = null;
        _focusedContext = null;
        _threadMgr = null;

        _pipe?.Send(new IpcRequest(0, IpcRequestKind.CloseSession, SessionId: _sessionId));
        _pipe?.Dispose();
        _pipe = null;

        StaComDispatcher.DrainCurrentThread();
        _candidateWindow?.Dispose();
        _candidateWindow = null;

        return TsfConstants.S_OK;
    }

    // ── ITfThreadMgrEventSink ───────────────────────────────────────────────

    public int OnInitDocumentMgr(ITfDocumentMgr pdim) => TsfConstants.S_OK;
    public int OnUninitDocumentMgr(ITfDocumentMgr pdim) => TsfConstants.S_OK;

    public int OnSetFocus(ITfDocumentMgr? pdimFocus, ITfDocumentMgr? pdimPrevFocus)
    {
        if (_focusedContext is not null && _composition is not null)
        {
            IpcResponse? res = _pipe?.Send(new IpcRequest(0, IpcRequestKind.EndSession, SessionId: _sessionId, Flag: true));
            if (res is not null)
                RunEditSession(_focusedContext, ec => ApplyUpdate(ec, _focusedContext, res));
        }

        _candidateWindow?.Hide();
        _pipe?.Send(new IpcRequest(0, IpcRequestKind.FocusLost, SessionId: _sessionId));
        _focusedContext = null;
        if (pdimFocus is not null)
            _ = pdimFocus.GetTop(out _focusedContext);

        return TsfConstants.S_OK;
    }

    public int OnPushContext(ITfContext pic) => TsfConstants.S_OK;
    public int OnPopContext(ITfContext pic) => TsfConstants.S_OK;

    // ── ITfKeyEventSink ─────────────────────────────────────────────────────

    public int OnSetFocus(bool fForeground) => TsfConstants.S_OK;

    public int OnTestKeyDown(ITfContext pic, nuint wParam, nint lParam, out int pfEaten)
    {
        pfEaten = 0;
        _focusedContext = pic;

        (ushort vk, char? ch, byte mods) = TranslateKey(wParam, lParam);
        // Fast path when IME is OFF and key is neither Ctrl+; nor IME toggle key
        if (!_isOpen && !IsPossibleWakeKey(vk, mods))
            return TsfConstants.S_OK;

        IpcResponse? res = _pipe?.Send(new IpcRequest(
            0, IpcRequestKind.TestKeyDown, _sessionId, vk, ch, mods));
        if (res is { Handled: true })
            pfEaten = 1;
        return TsfConstants.S_OK;
    }

    public int OnTestKeyUp(ITfContext pic, nuint wParam, nint lParam, out int pfEaten)
    {
        pfEaten = 0;
        return TsfConstants.S_OK;
    }

    public int OnKeyDown(ITfContext pic, nuint wParam, nint lParam, out int pfEaten)
    {
        pfEaten = 0;
        _focusedContext = pic;

        (ushort vk, char? ch, byte mods) = TranslateKey(wParam, lParam);
        if (!_isOpen && !IsPossibleWakeKey(vk, mods))
            return TsfConstants.S_OK;

        IpcResponse? res = _pipe?.Send(new IpcRequest(
            0, IpcRequestKind.KeyDown, _sessionId, vk, ch, mods));
        if (res is null) return TsfConstants.S_OK;

        bool eaten = res.Handled;
        if (res.PendingReconvertExpectedText is string expected)
        {
            bool reconverted = false;
            RunEditSession(pic, ec => reconverted = TryReconvertBeforeCaret(ec, pic, expected));
            eaten = reconverted;
        }
        else
        {
            if (res.OpenStateChanged is bool newOpen)
            {
                _isOpen = newOpen;
                WriteOpenCloseCompartment(newOpen);
                _langBarIndicator?.NotifyUpdated();
            }
            if (NeedsEditSession(res))
            {
                IpcResponse captured = res;
                RunEditSession(pic, ec =>
                {
                    DrainPendingAsyncUpdates(ec, pic, captured.Generation);
                    if (captured.Generation >= _lastAppliedGeneration)
                    {
                        _lastAppliedGeneration = captured.Generation;
                        ApplyUpdate(ec, pic, captured);
                    }
                }, allowAsync: true);
            }
            else
            {
                if (res.Generation > _lastAppliedGeneration)
                    _lastAppliedGeneration = res.Generation;
                if (res.HideCandidates)
                    _candidateWindow?.Hide();
            }
        }

        pfEaten = eaten ? 1 : 0;
        return TsfConstants.S_OK;
    }

    public int OnKeyUp(ITfContext pic, nuint wParam, nint lParam, out int pfEaten)
    {
        pfEaten = 0;
        return TsfConstants.S_OK;
    }

    public int OnPreservedKey(ITfContext pic, in Guid rguid, out int pfEaten)
    {
        pfEaten = 0;
        return TsfConstants.S_OK;
    }

    // ── ITfCompositionSink ──────────────────────────────────────────────────

    public int OnCompositionTerminated(uint ecWrite, ITfComposition pComposition)
    {
        _composition = null;
        _candidateWindow?.Hide();
        _pipe?.Send(new IpcRequest(0, IpcRequestKind.FocusLost, SessionId: _sessionId));
        return TsfConstants.S_OK;
    }

    // ── ITfCompartmentEventSink ─────────────────────────────────────────────

    public int OnChange(in Guid rguid)
    {
        if (rguid == VimeuGuids.CompartmentKeyboardOpenClose)
            SyncOpenCloseFromCompartment();
        return TsfConstants.S_OK;
    }

    // ── Async Push Handling (Live Conversion / Partial Commit / Auto-Commit) ─

    private void ProcessPendingAsyncUpdates()
    {
        StaComDispatcher.DrainCurrentThread();
        if (_pendingAsyncUpdates.IsEmpty || _focusedContext is not ITfContext ctx)
            return;

        RunEditSession(ctx, ec => DrainPendingAsyncUpdates(ec, ctx), allowAsync: true);
    }

    private void DrainPendingAsyncUpdates(uint ec, ITfContext ctx, ulong maxGeneration = ulong.MaxValue)
    {
        while (_pendingAsyncUpdates.TryPeek(out IpcResponse? res))
        {
            if (res.Generation > maxGeneration)
                break;

            _ = _pendingAsyncUpdates.TryDequeue(out _);
            if (res.Generation < _lastAppliedGeneration)
                continue;

            _lastAppliedGeneration = res.Generation;
            ApplyUpdate(ec, ctx, res);
        }
    }

    // ── TSF EditSession Execution ───────────────────────────────────────────

    private void RunEditSession(ITfContext context, Action<uint> work, bool allowAsync = false)
    {
        var session = new LambdaEditSession(work);
        uint flags = (allowAsync ? TsfConstants.TF_ES_ASYNCDONTCARE : TsfConstants.TF_ES_SYNC) | TsfConstants.TF_ES_READWRITE;
        _ = context.RequestEditSession(_clientId, session, flags, out _);
    }

    private unsafe void ApplyUpdate(uint ec, ITfContext context, IpcResponse res)
    {
        if (res.CommitText is string commitText)
        {
            if (_composition is not null && _composition.GetRange(out ITfRange? compRange) == TsfConstants.S_OK && compRange is not null)
            {
                ClearDisplayAttribute(ec, context, compRange);
                fixed (char* pText = commitText)
                    _ = compRange.SetText(ec, 0, pText, commitText.Length);

                ITfRange? endCaret = null;
                if (compRange.Clone(out ITfRange cloned) == TsfConstants.S_OK)
                {
                    _ = cloned.Collapse(ec, 1 /* TF_ANCHOR_END */);
                    endCaret = cloned;
                }

                ITfComposition comp = _composition;
                _composition = null;
                _ = comp.EndComposition(ec);

                if (endCaret is not null)
                    SetCaretToRange(ec, context, endCaret);
            }
            else if (context is ITfInsertAtSelection insertAtSel)
            {
                fixed (char* pText = commitText)
                {
                    if (insertAtSel.InsertTextAtSelection(ec, 0, pText, commitText.Length, out ITfRange? inserted) == TsfConstants.S_OK &&
                        inserted is not null)
                    {
                        _ = inserted.Collapse(ec, 1 /* TF_ANCHOR_END */);
                        SetCaretToRange(ec, context, inserted);
                    }
                }
            }
        }

        if (res.ClearComposition && _composition is not null)
        {
            if (_composition.GetRange(out ITfRange? compRange) == TsfConstants.S_OK && compRange is not null)
            {
                ClearDisplayAttribute(ec, context, compRange);
                char empty = '\0';
                _ = compRange.SetText(ec, 0, &empty, 0);
            }
            ITfComposition comp = _composition;
            _composition = null;
            _ = comp.EndComposition(ec);
        }

        if (res.ComposingText is string composingText)
        {
            ITfRange? range = null;
            if (_composition is not null)
            {
                _ = _composition.GetRange(out range);
            }

            if (range is null &&
                context is ITfInsertAtSelection insertAtSel &&
                context is ITfContextComposition ctxComp)
            {
                if (insertAtSel.InsertTextAtSelection(ec, TsfConstants.TF_IAS_QUERYONLY, null, 0, out ITfRange? queryRange) == TsfConstants.S_OK &&
                    queryRange is not null)
                {
                    if (ctxComp.StartComposition(ec, queryRange, this, out ITfComposition? newComp) == TsfConstants.S_OK && newComp is not null)
                    {
                        _composition = newComp;
                        SetCaretToRange(ec, context, queryRange);
                        _ = newComp.GetRange(out range);
                    }
                }
            }

            if (range is not null)
            {
                fixed (char* pText = composingText)
                    _ = range.SetText(ec, 0, pText, composingText.Length);

                // Dotted underline while Composing, solid underline while Converting (candidates open)
                uint attrAtom = res.Candidates is not null ? _convertedAttrAtom : _inputAttrAtom;
                ApplyDisplayAttribute(ec, context, range, attrAtom);

                if (range.Clone(out ITfRange caretRange) == TsfConstants.S_OK)
                {
                    _ = caretRange.Collapse(ec, 1 /* TF_ANCHOR_END */);
                    SetCaretToRange(ec, context, caretRange);
                }

                if (res.Candidates is IpcCandidatePage page)
                {
                    if (context.GetActiveView(out ITfContextView? view) == TsfConstants.S_OK &&
                        view is not null &&
                        view.GetTextExt(ec, range, out Win32Rect rect, out _) == TsfConstants.S_OK)
                    {
                        _candidateWindow?.Show(page, rect);
                    }
                }
            }
        }

        if (res.HideCandidates || res.Candidates is null)
        {
            _candidateWindow?.Hide();
        }
    }

    private unsafe bool TryReconvertBeforeCaret(uint ec, ITfContext context, string expected)
    {
        if (context.GetSelection(ec, TsfConstants.TF_DEFAULT_SELECTION, 1, out TfSelection sel, out uint fetched) != TsfConstants.S_OK ||
            fetched == 0 || sel.Range == 0)
        {
            _pipe?.Send(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
            return false;
        }

        var selRange = (ITfRange)DllExports.ComWrappers.GetOrCreateObjectForComInstance(sel.Range, CreateObjectFlags.Unwrap);
        try
        {
            if (selRange.IsEmpty(ec, out int isEmpty) != TsfConstants.S_OK || isEmpty == 0)
            {
                _pipe?.Send(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                return false;
            }

            if (selRange.Clone(out ITfRange checkRange) != TsfConstants.S_OK)
                return false;

            if (checkRange.ShiftStart(ec, -expected.Length, out int shifted, 0) != TsfConstants.S_OK ||
                Math.Abs(shifted) != expected.Length)
            {
                _pipe?.Send(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                return false;
            }

            char[] buf = new char[expected.Length];
            uint readLen;
            fixed (char* pBuf = buf)
            {
                if (checkRange.GetText(ec, 0, pBuf, (uint)buf.Length, out readLen) != TsfConstants.S_OK)
                {
                    _pipe?.Send(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                    return false;
                }
            }

            if (readLen != expected.Length || !buf.AsSpan().SequenceEqual(expected.AsSpan()))
            {
                _pipe?.Send(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                return false;
            }

            // Confirmed match! Start a TSF composition directly over the committed range.
            IpcResponse? restored = _pipe?.Send(new IpcRequest(0, IpcRequestKind.ConfirmReconvert, SessionId: _sessionId));
            if (restored is null || context is not ITfContextComposition ctxComp)
                return false;

            if (ctxComp.StartComposition(ec, checkRange, this, out ITfComposition? newComp) == TsfConstants.S_OK && newComp is not null)
            {
                _composition = newComp;
                _lastAppliedGeneration = restored.Generation;
                ApplyUpdate(ec, context, restored);
                return true;
            }
            return false;
        }
        finally
        {
            Marshal.Release(sel.Range);
        }
    }

    private static unsafe void SetCaretToRange(uint ec, ITfContext context, ITfRange range)
    {
        void* pRange = StaComInterfaceMarshaller<ITfRange>.ConvertToUnmanaged(range);
        if (pRange == null) return;
        try
        {
            var sel = new TfSelection
            {
                Range = (nint)pRange,
                Style = new TfSelectionStyle { ActiveSelectionEnd = 0 /* TF_AE_NONE */, InterimChar = 0 },
            };
            _ = context.SetSelection(ec, 1, in sel);
        }
        finally
        {
            StaComInterfaceMarshaller<ITfRange>.Free(pRange);
        }
    }

    private static bool NeedsEditSession(IpcResponse res) =>
        res.CommitText is not null || res.ComposingText is not null || res.ClearComposition;

    // ── Compartments ────────────────────────────────────────────────────────

    private void SyncOpenCloseFromCompartment()
    {
        if (_threadMgr is not ITfCompartmentMgr compMgr) return;
        if (compMgr.GetCompartment(in VimeuGuids.CompartmentKeyboardOpenClose, out ITfCompartment comp) != TsfConstants.S_OK)
            return;

        if (_openCloseSinkCookie == TsfConstants.TF_INVALID_COOKIE && comp is ITfSource compSource)
        {
            nint punk = DllExports.ComWrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
            try { _ = compSource.AdviseSink(in VimeuGuids.IidITfCompartmentEventSink, punk, out _openCloseSinkCookie); }
            finally { Marshal.Release(punk); }
        }

        if (comp.GetValue(out VariantInt32 val) == TsfConstants.S_OK && val.Vt == VariantInt32.VtI4)
        {
            _isOpen = val.IntVal != 0;
            _pipe?.Send(new IpcRequest(0, IpcRequestKind.SetOpen, SessionId: _sessionId, Flag: _isOpen));
            _langBarIndicator?.NotifyUpdated();
        }
    }

    private void InitLangBarIndicator()
    {
        if (_threadMgr is ITfLangBarItemMgr mgr)
        {
            _langBarMgr = mgr;
            _langBarIndicator = new LangBarIndicator(() => _isOpen, ToggleOpenFromLangBar);
            _ = _langBarMgr.AddItem(_langBarIndicator);
            _langBarIndicator.NotifyUpdated();
        }
    }

    private void ToggleOpenFromLangBar()
    {
        bool next = !_isOpen;
        if (!next && _focusedContext is not null && _composition is not null)
        {
            IpcResponse? res = _pipe?.Send(new IpcRequest(0, IpcRequestKind.EndSession, SessionId: _sessionId, Flag: true));
            if (res is not null)
                RunEditSession(_focusedContext, ec => ApplyUpdate(ec, _focusedContext, res));
        }
        _isOpen = next;
        _pipe?.Send(new IpcRequest(0, IpcRequestKind.SetOpen, SessionId: _sessionId, Flag: next));
        WriteOpenCloseCompartment(next);
        _langBarIndicator?.NotifyUpdated();
    }

    private void WriteOpenCloseCompartment(bool isOpen)
    {
        if (_threadMgr is not ITfCompartmentMgr compMgr) return;
        if (compMgr.GetCompartment(in VimeuGuids.CompartmentKeyboardOpenClose, out ITfCompartment comp) == TsfConstants.S_OK)
        {
            var v = VariantInt32.FromInt32(isOpen ? 1 : 0);
            _ = comp.SetValue(_clientId, in v);
        }
    }

    private void SetConversionModeCompartment()
    {
        if (_threadMgr is not ITfCompartmentMgr compMgr) return;
        if (compMgr.GetCompartment(in VimeuGuids.CompartmentKeyboardInputModeConversion, out ITfCompartment comp) == TsfConstants.S_OK)
        {
            var v = VariantInt32.FromInt32(
                TsfConstants.TF_CONVERSIONMODE_NATIVE |
                TsfConstants.TF_CONVERSIONMODE_FULLSHAPE |
                TsfConstants.TF_CONVERSIONMODE_ROMAN);
            _ = comp.SetValue(_clientId, in v);
        }
    }

    // ── Keyboard Translation ────────────────────────────────────────────────

    private static unsafe (ushort Vk, char? Ch, byte Mods) TranslateKey(nuint wParam, nint lParam)
    {
        ushort vk = (ushort)(wParam & 0xFFFF);
        byte* kbState = stackalloc byte[256];
        _ = GetKeyboardState(kbState);

        byte mods = 0;
        if ((kbState[0x10] & 0x80) != 0) mods |= 1 << 0; // Shift
        if ((kbState[0x11] & 0x80) != 0) mods |= 1 << 1; // Control
        if ((kbState[0x12] & 0x80) != 0) mods |= 1 << 2; // Alt
        if (((kbState[0x5B] | kbState[0x5C]) & 0x80) != 0) mods |= 1 << 3; // Win

        uint scanCode = (uint)((lParam >> 16) & 0xFF);
        char* chars = stackalloc char[4];
        // Clear Ctrl/Alt temporarily so Ctrl+; resolves to ';' cleanly across JIS & US layouts.
        byte savedCtrl = kbState[0x11];
        byte savedAlt = kbState[0x12];
        kbState[0x11] = 0;
        kbState[0x12] = 0;
        int count = ToUnicode(vk, scanCode, kbState, chars, 4, 0);
        kbState[0x11] = savedCtrl;
        kbState[0x12] = savedAlt;

        char? ch = count == 1 ? chars[0] : null;
        return (vk, ch, mods);
    }

    private static bool IsPossibleWakeKey(ushort vk, byte mods) =>
        vk is 0x15 or 0x16 or 0x19 or 0x1A or 0x1C or 0xF0 or 0xF2 or 0xF3 or 0xF4 or 0xC0 or 0xBA or 0xBB ||
        (mods & (1 << 1)) != 0;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [DllImport("user32.dll")]
    private static extern unsafe bool GetKeyboardState(byte* lpKeyState);

    [DllImport("user32.dll")]
    private static extern unsafe int ToUnicode(
        uint wVirtKey, uint wScanCode, byte* lpKeyState, char* pwszBuff, int cchBuff, uint wFlags);

    [GeneratedComClass]
    private sealed partial class LambdaEditSession(Action<uint> work) : ITfEditSession
    {
        public int DoEditSession(uint ec)
        {
            work(ec);
            return TsfConstants.S_OK;
        }
    }
}
