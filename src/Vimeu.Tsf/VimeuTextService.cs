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
    private readonly Func<IpcRequest, IpcResponse?>? _ipcOverride;

    private ITfThreadMgr? _threadMgr;
    private uint _clientId;
    private uint _threadMgrSinkCookie = TsfConstants.TF_INVALID_COOKIE;
    private uint _openCloseSinkCookie = TsfConstants.TF_INVALID_COOKIE;
    private uint _inputAttrAtom;
    private uint _convertedAttrAtom;
    private ITfLangBarItemMgr? _langBarMgr;
    private LangBarIndicator? _langBarIndicator;
    private ITfComposition? _composition;
    private ITfContext? _compositionContext;
    private ITfContext? _focusedContext;
    private PipeClient? _pipe;
    private CandidateWindow? _candidateWindow;
    private bool _isOpen = true;
    private ulong _lastAppliedGeneration;

    public VimeuTextService()
    {
    }

    internal VimeuTextService(Func<IpcRequest, IpcResponse?> ipcOverride)
    {
        _ipcOverride = ipcOverride;
    }

    private IpcResponse? SendIpc(IpcRequest req) =>
        _ipcOverride is not null ? _ipcOverride(req) : _pipe?.Send(req);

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
        if (_ipcOverride is null)
        {
            _pipe = new PipeClient();
            _pipe.StartAsyncSubscription(_sessionId, () => _isOpen, push =>
            {
                _pendingAsyncUpdates.Enqueue(push);
                _candidateWindow?.PostAsyncNotification();
            });
        }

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
        _compositionContext = null;
        _focusedContext = null;
        _threadMgr = null;
        ClearPendingAsyncUpdates();

        SendIpc(new IpcRequest(0, IpcRequestKind.CloseSession, SessionId: _sessionId));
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
        ITfContext? prevCtx = _compositionContext ?? _focusedContext;
        ITfComposition? prevComp = _composition;
        _composition = null;
        _compositionContext = null;
        ClearPendingAsyncUpdates();
        _candidateWindow?.Hide();

        if (prevComp is not null)
        {
            IpcResponse? res = SendIpc(new IpcRequest(0, IpcRequestKind.EndSession, SessionId: _sessionId, Flag: true));
            if (prevCtx is not null)
                TerminateCompositionOnContext(prevCtx, prevComp, res?.CommitText);
        }

        SendIpc(new IpcRequest(0, IpcRequestKind.FocusLost, SessionId: _sessionId));
        _focusedContext = null;
        if (pdimFocus is not null)
            _ = pdimFocus.GetTop(out _focusedContext);

        return TsfConstants.S_OK;
    }

    public int OnPushContext(ITfContext pic) => TsfConstants.S_OK;

    public int OnPopContext(ITfContext pic)
    {
        if (_compositionContext is not null && StaComWrappers.AreSameComObject(_compositionContext, pic))
        {
            _composition = null;
            _compositionContext = null;
            ClearPendingAsyncUpdates();
            _candidateWindow?.Hide();
            SendIpc(new IpcRequest(0, IpcRequestKind.FocusLost, SessionId: _sessionId));
        }
        if (_focusedContext is not null && StaComWrappers.AreSameComObject(_focusedContext, pic))
        {
            _focusedContext = null;
        }
        return TsfConstants.S_OK;
    }

    // ── ITfKeyEventSink ─────────────────────────────────────────────────────

    public int OnSetFocus(bool fForeground) => TsfConstants.S_OK;

    public int OnTestKeyDown(ITfContext pic, nuint wParam, nint lParam, out int pfEaten)
    {
        pfEaten = 0;
        EnsureActiveContext(pic);

        (ushort vk, char? ch, byte mods) = TranslateKey(wParam, lParam);
        // Fast path when IME is OFF and key is neither Ctrl+; nor IME toggle key
        if (!_isOpen && !IsPossibleWakeKey(vk, mods))
            return TsfConstants.S_OK;

        // Never start or continue compositions in disabled / empty / read-only contexts (e.g. Edge empty_document_manager_)
        if (IsContextCompositionDisabled(pic) && !IsGlobalOrModeKey(vk, mods))
            return TsfConstants.S_OK;

        IpcResponse? res = SendIpc(new IpcRequest(
            0, IpcRequestKind.TestKeyDown, _sessionId, vk, ch,
            (byte)(mods | IpcModifierFlags.HasOpenState), Flag: _isOpen));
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
        EnsureActiveContext(pic);

        (ushort vk, char? ch, byte mods) = TranslateKey(wParam, lParam);
        if (!_isOpen && !IsPossibleWakeKey(vk, mods))
            return TsfConstants.S_OK;

        if (IsContextCompositionDisabled(pic) && !IsGlobalOrModeKey(vk, mods))
            return TsfConstants.S_OK;

        IpcResponse? res = SendIpc(new IpcRequest(
            0, IpcRequestKind.KeyDown, _sessionId, vk, ch,
            (byte)(mods | IpcModifierFlags.HasOpenState), Flag: _isOpen));
        if (res is null) return TsfConstants.S_OK;

        bool eaten = res.Handled;
        if (res.PendingReconvertExpectedText is string expected)
        {
            bool reconverted = false;
            _ = TryRunEditSession(pic, ec => reconverted = TryReconvertBeforeCaret(ec, pic, expected));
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
                bool scheduled = TryRunEditSession(pic, ec =>
                {
                    DrainPendingAsyncUpdates(ec, pic, captured.Generation);
                    if (captured.Generation >= _lastAppliedGeneration)
                    {
                        _lastAppliedGeneration = captured.Generation;
                        ApplyUpdate(ec, pic, captured);
                    }
                }, allowAsync: true);

                if (!scheduled)
                {
                    _composition = null;
                    _compositionContext = null;
                    ClearPendingAsyncUpdates();
                    _candidateWindow?.Hide();
                    SendIpc(new IpcRequest(0, IpcRequestKind.FocusLost, SessionId: _sessionId));
                    eaten = false;
                }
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
        if (pComposition.GetRange(out ITfRange? range) == TsfConstants.S_OK &&
            range is not null &&
            range.GetContext(out ITfContext? ctx) == TsfConstants.S_OK &&
            ctx is not null)
        {
            ClearDisplayAttribute(ecWrite, ctx, range);
        }

        if (_composition is not null && StaComWrappers.AreSameComObject(_composition, pComposition))
        {
            _composition = null;
            _compositionContext = null;
            ClearPendingAsyncUpdates();
            _candidateWindow?.Hide();
            SendIpc(new IpcRequest(0, IpcRequestKind.FocusLost, SessionId: _sessionId));
        }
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

    internal void EnqueueAsyncPushForTest(IpcResponse push) => _pendingAsyncUpdates.Enqueue(push);

    private void ClearPendingAsyncUpdates()
    {
        while (_pendingAsyncUpdates.TryDequeue(out _)) { }
    }

    private void ProcessPendingAsyncUpdates()
    {
        StaComDispatcher.DrainCurrentThread();
        if (_pendingAsyncUpdates.IsEmpty)
            return;

        ITfContext? targetCtx = _compositionContext ?? _focusedContext;
        if (targetCtx is null)
        {
            ClearPendingAsyncUpdates();
            return;
        }

        _ = TryRunEditSession(targetCtx, ec => DrainPendingAsyncUpdates(ec, targetCtx), allowAsync: true);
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

    // ── Context & TSF EditSession Execution ─────────────────────────────────

    private void EnsureActiveContext(ITfContext pic)
    {
        if (_composition is not null &&
            _compositionContext is not null &&
            !StaComWrappers.AreSameComObject(_compositionContext, pic))
        {
            ITfContext oldCtx = _compositionContext;
            ITfComposition oldComp = _composition;
            _composition = null;
            _compositionContext = null;
            ClearPendingAsyncUpdates();
            _candidateWindow?.Hide();

            IpcResponse? res = SendIpc(new IpcRequest(0, IpcRequestKind.EndSession, SessionId: _sessionId, Flag: true));
            TerminateCompositionOnContext(oldCtx, oldComp, res?.CommitText);
            SendIpc(new IpcRequest(0, IpcRequestKind.FocusLost, SessionId: _sessionId));
        }
        _focusedContext = pic;
    }

    private unsafe void TerminateCompositionOnContext(ITfContext oldCtx, ITfComposition oldComp, string? commitText)
    {
        _ = TryRunEditSession(oldCtx, ec =>
        {
            if (oldComp.GetRange(out ITfRange? compRange) == TsfConstants.S_OK && compRange is not null)
            {
                ClearDisplayAttribute(ec, oldCtx, compRange);
                if (commitText is not null)
                {
                    fixed (char* pText = commitText)
                        _ = compRange.SetText(ec, 0, pText, commitText.Length);
                }
            }
            _ = oldComp.EndComposition(ec);
        }, allowAsync: true);
    }

    internal static bool IsContextCompositionDisabled(ITfContext? pic)
    {
        if (pic is null) return true;

        if (pic.GetStatus(out ulong status) == TsfConstants.S_OK &&
            (status & (TsfConstants.TS_SD_READONLY | TsfConstants.TS_SD_LOADING)) != 0)
        {
            return true;
        }

        if (pic is ITfCompartmentMgr compMgr)
        {
            if (compMgr.GetCompartment(in VimeuGuids.CompartmentKeyboardDisabled, out ITfCompartment? disabledComp) == TsfConstants.S_OK &&
                disabledComp is not null &&
                disabledComp.GetValue(out VariantInt32 dv) == TsfConstants.S_OK &&
                dv.Vt == VariantInt32.VtI4 &&
                dv.IntVal != 0)
            {
                return true;
            }

            if (compMgr.GetCompartment(in VimeuGuids.CompartmentEmptyContext, out ITfCompartment? emptyComp) == TsfConstants.S_OK &&
                emptyComp is not null &&
                emptyComp.GetValue(out VariantInt32 ev) == TsfConstants.S_OK &&
                ev.Vt == VariantInt32.VtI4 &&
                ev.IntVal != 0)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryRunEditSession(ITfContext context, Action<uint> work, bool allowAsync = false)
    {
        var session = new LambdaEditSession(work);
        uint flags = (allowAsync ? TsfConstants.TF_ES_ASYNCDONTCARE : TsfConstants.TF_ES_SYNC) | TsfConstants.TF_ES_READWRITE;
        int hr = context.RequestEditSession(_clientId, session, flags, out int hrSession);
        return hr == TsfConstants.S_OK && hrSession >= 0;
    }

    private bool TryGetValidCompositionRange(ITfContext context, out ITfComposition? comp, out ITfRange? range)
    {
        comp = null;
        range = null;
        if (_composition is null)
            return false;

        if (_compositionContext is not null && !StaComWrappers.AreSameComObject(_compositionContext, context))
        {
            _composition = null;
            _compositionContext = null;
            return false;
        }

        if (_composition.GetRange(out ITfRange? r) != TsfConstants.S_OK || r is null)
        {
            _composition = null;
            _compositionContext = null;
            return false;
        }

        if (r.GetContext(out ITfContext? rangeCtx) == TsfConstants.S_OK &&
            rangeCtx is not null &&
            !StaComWrappers.AreSameComObject(rangeCtx, context))
        {
            _composition = null;
            _compositionContext = null;
            return false;
        }

        comp = _composition;
        range = r;
        return true;
    }

    private unsafe void ApplyUpdate(uint ec, ITfContext context, IpcResponse res)
    {
        if (res.CommitText is string commitText)
        {
            bool committedViaComposition = false;
            if (TryGetValidCompositionRange(context, out ITfComposition? comp, out ITfRange? compRange) &&
                comp is not null && compRange is not null)
            {
                ClearDisplayAttribute(ec, context, compRange);
                int hrSet;
                fixed (char* pText = commitText)
                    hrSet = compRange.SetText(ec, 0, pText, commitText.Length);

                ITfRange? endCaret = null;
                if (hrSet == TsfConstants.S_OK && compRange.Clone(out ITfRange cloned) == TsfConstants.S_OK)
                {
                    _ = cloned.Collapse(ec, 1 /* TF_ANCHOR_END */);
                    endCaret = cloned;
                }

                _composition = null;
                _compositionContext = null;
                _ = comp.EndComposition(ec);

                if (hrSet == TsfConstants.S_OK)
                {
                    committedViaComposition = true;
                    if (endCaret is not null)
                        SetCaretToRange(ec, context, endCaret);
                }
            }

            if (!committedViaComposition && context is ITfInsertAtSelection insertAtSel)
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
            if (TryGetValidCompositionRange(context, out ITfComposition? comp, out ITfRange? compRange) &&
                comp is not null)
            {
                if (compRange is not null)
                {
                    ClearDisplayAttribute(ec, context, compRange);
                    char empty = '\0';
                    _ = compRange.SetText(ec, 0, &empty, 0);
                }
                _composition = null;
                _compositionContext = null;
                _ = comp.EndComposition(ec);
            }
            else
            {
                _composition = null;
                _compositionContext = null;
            }
        }

        if (res.ComposingText is string composingText)
        {
            _ = TryGetValidCompositionRange(context, out _, out ITfRange? range);

            bool textWritten = false;
            if (range is not null)
            {
                fixed (char* pText = composingText)
                    textWritten = range.SetText(ec, 0, pText, composingText.Length) == TsfConstants.S_OK;

                if (!textWritten)
                {
                    // Existing composition became invalid externally without OnCompositionTerminated; start fresh.
                    _composition = null;
                    _compositionContext = null;
                    range = null;
                }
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
                        _compositionContext = context;
                        if (newComp.GetRange(out range) == TsfConstants.S_OK && range is not null)
                        {
                            fixed (char* pText = composingText)
                                textWritten = range.SetText(ec, 0, pText, composingText.Length) == TsfConstants.S_OK;
                        }
                    }
                }
            }

            if (range is not null && textWritten)
            {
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
            SendIpc(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
            return false;
        }

        var selRange = (ITfRange)DllExports.ComWrappers.GetOrCreateObjectForComInstance(sel.Range, CreateObjectFlags.Unwrap);
        try
        {
            if (selRange.IsEmpty(ec, out int isEmpty) != TsfConstants.S_OK || isEmpty == 0)
            {
                SendIpc(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                return false;
            }

            if (selRange.Clone(out ITfRange checkRange) != TsfConstants.S_OK)
                return false;

            if (checkRange.ShiftStart(ec, -expected.Length, out int shifted, 0) != TsfConstants.S_OK ||
                Math.Abs(shifted) != expected.Length)
            {
                SendIpc(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                return false;
            }

            char[] buf = new char[expected.Length];
            uint readLen;
            fixed (char* pBuf = buf)
            {
                if (checkRange.GetText(ec, 0, pBuf, (uint)buf.Length, out readLen) != TsfConstants.S_OK)
                {
                    SendIpc(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                    return false;
                }
            }

            if (readLen != expected.Length || !buf.AsSpan().SequenceEqual(expected.AsSpan()))
            {
                SendIpc(new IpcRequest(0, IpcRequestKind.CancelReconvert, SessionId: _sessionId));
                return false;
            }

            // Confirmed match! Start a TSF composition directly over the committed range.
            IpcResponse? restored = SendIpc(new IpcRequest(0, IpcRequestKind.ConfirmReconvert, SessionId: _sessionId));
            if (restored is null || context is not ITfContextComposition ctxComp)
                return false;

            if (ctxComp.StartComposition(ec, checkRange, this, out ITfComposition? newComp) == TsfConstants.S_OK && newComp is not null)
            {
                _composition = newComp;
                _compositionContext = context;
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
        }
        else
        {
            // Compartment is uninitialized (S_FALSE / VT_EMPTY) on this thread: initialize it to match _isOpen.
            WriteOpenCloseCompartment(_isOpen);
        }

        SendIpc(new IpcRequest(0, IpcRequestKind.SetOpen, SessionId: _sessionId, Flag: _isOpen));
        _langBarIndicator?.NotifyUpdated();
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
        if (!next)
        {
            ITfContext? prevCtx = _compositionContext ?? _focusedContext;
            ITfComposition? prevComp = _composition;
            _composition = null;
            _compositionContext = null;
            ClearPendingAsyncUpdates();
            _candidateWindow?.Hide();

            if (prevComp is not null)
            {
                IpcResponse? res = SendIpc(new IpcRequest(0, IpcRequestKind.EndSession, SessionId: _sessionId, Flag: true));
                if (prevCtx is not null)
                    TerminateCompositionOnContext(prevCtx, prevComp, res?.CommitText);
            }
        }
        _isOpen = next;
        SendIpc(new IpcRequest(0, IpcRequestKind.SetOpen, SessionId: _sessionId, Flag: next));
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
        const uint MENU_FLAG_DO_NOT_CHANGE_STATE = 0x00000004;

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
        byte savedLCtrl = kbState[0xA2];
        byte savedRCtrl = kbState[0xA3];
        byte savedLAlt = kbState[0xA4];
        byte savedRAlt = kbState[0xA5];
        kbState[0x11] = 0;
        kbState[0x12] = 0;
        kbState[0xA2] = 0;
        kbState[0xA3] = 0;
        kbState[0xA4] = 0;
        kbState[0xA5] = 0;
        int count = ToUnicode(vk, scanCode, kbState, chars, 4, MENU_FLAG_DO_NOT_CHANGE_STATE);
        kbState[0x11] = savedCtrl;
        kbState[0x12] = savedAlt;
        kbState[0xA2] = savedLCtrl;
        kbState[0xA3] = savedRCtrl;
        kbState[0xA4] = savedLAlt;
        kbState[0xA5] = savedRAlt;

        char? ch = count == 1 ? chars[0] : null;
        return (vk, ch, mods);
    }

    private static bool IsPossibleWakeKey(ushort vk, byte mods) =>
        vk is 0x15 or 0x16 or 0x19 or 0x1A or 0x1C or 0xF0 or 0xF1 or 0xF2 or 0xF3 or 0xF4 or 0xC0 or 0xBA or 0xBB ||
        (mods & (1 << 1)) != 0;

    private bool IsGlobalOrModeKey(ushort vk, byte mods) =>
        vk is 0x15 or 0x16 or 0x19 or 0x1A or 0xF0 or 0xF1 or 0xF2 or 0xF3 or 0xF4 ||
        (vk == 0xC0 && mods == (1 << 2)) ||
        (mods == (1 << 1) && vk is 0xBA or 0xBB) ||
        (!_isOpen && vk == 0x1C && mods == 0);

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
