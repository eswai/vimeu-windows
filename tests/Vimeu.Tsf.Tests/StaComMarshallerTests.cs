using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Vimeu.Ipc;
using Xunit;

namespace Vimeu.Tsf.Tests;

public sealed unsafe partial class StaComMarshallerTests
{
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidITfEditSession = new("AA80E803-2021-11D2-93E0-0060B067B86E");

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeNativeEditSession
    {
        public void** Vtbl;
        public int RefCount;
        public uint LastReleaseThreadId;
        public uint LastExecutedCookie;
    }

    private static readonly void** NativeEditSessionVtbl = AllocateNativeEditSessionVtbl();

    private static void** AllocateNativeEditSessionVtbl()
    {
        var vtbl = (void**)NativeMemory.Alloc((nuint)(4 * sizeof(void*)));
        vtbl[0] = (delegate* unmanaged[Stdcall]<FakeNativeEditSession*, Guid*, void**, int>)&NativeQueryInterface;
        vtbl[1] = (delegate* unmanaged[Stdcall]<FakeNativeEditSession*, uint>)&NativeAddRef;
        vtbl[2] = (delegate* unmanaged[Stdcall]<FakeNativeEditSession*, uint>)&NativeRelease;
        vtbl[3] = (delegate* unmanaged[Stdcall]<FakeNativeEditSession*, uint, int>)&NativeDoEditSession;
        return vtbl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NativeQueryInterface(FakeNativeEditSession* self, Guid* riid, void** ppv)
    {
        if (ppv == null) return TsfConstants.E_INVALIDARG;
        if (*riid == IidIUnknown || *riid == IidITfEditSession)
        {
            Interlocked.Increment(ref self->RefCount);
            *ppv = self;
            return TsfConstants.S_OK;
        }
        *ppv = null;
        return TsfConstants.E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint NativeAddRef(FakeNativeEditSession* self) =>
        (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint NativeRelease(FakeNativeEditSession* self)
    {
        self->LastReleaseThreadId = StaComDispatcher.GetCurrentThreadId();
        return (uint)Interlocked.Decrement(ref self->RefCount);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NativeDoEditSession(FakeNativeEditSession* self, uint ec)
    {
        self->LastExecutedCookie = ec;
        return TsfConstants.S_OK;
    }

    [Fact]
    public void ConvertToUnmanaged_UnwrapsNativeRcwPreservingPointerIdentityAndRefCount()
    {
        var native = (FakeNativeEditSession*)NativeMemory.AllocZeroed((nuint)sizeof(FakeNativeEditSession));
        try
        {
            native->Vtbl = NativeEditSessionVtbl;
            native->RefCount = 1; // Simulate out-parameter ref returned from native TSF

            ITfEditSession? rcw = StaComInterfaceMarshaller<ITfEditSession>.ConvertToManaged(native);
            Assert.NotNull(rcw);
            // Release caller's initial out-param ref (mimicking source-generated COM out-param marshalling)
            StaComInterfaceMarshaller<ITfEditSession>.Free(native);

            int steadyRefCount = Volatile.Read(ref native->RefCount);
            Assert.True(steadyRefCount >= 1);

            // Passing the RCW back as an input parameter to a native TSF method must return
            // the original native COM pointer (not fail attempting to build a CCW over ComObject).
            void* pRoundTripped = StaComInterfaceMarshaller<ITfEditSession>.ConvertToUnmanaged(rcw);
            Assert.True(pRoundTripped == native);
            Assert.Equal(steadyRefCount + 1, Volatile.Read(ref native->RefCount));

            Assert.Equal(TsfConstants.S_OK, rcw!.DoEditSession(42));
            Assert.Equal(42u, native->LastExecutedCookie);

            StaComInterfaceMarshaller<ITfEditSession>.Free(pRoundTripped);
            Assert.Equal(steadyRefCount, Volatile.Read(ref native->RefCount));

            GC.KeepAlive(rcw);
        }
        finally
        {
            // Drain any pending refs before freeing test fixture memory remains leaked-safe if still referenced;
            // allocate per-test struct only freed after final release test below.
        }
    }

    [Fact]
    public void ManagedComClass_RoundTripsThroughStaComInterfaceMarshaller()
    {
        VimeuDisplayAttributeInfo info = VimeuDisplayAttributeInfo.CreateInput();
        void* pUnmanaged = StaComInterfaceMarshaller<ITfDisplayAttributeInfo>.ConvertToUnmanaged(info);
        Assert.True(pUnmanaged != null);
        try
        {
            ITfDisplayAttributeInfo? unwrapped = StaComInterfaceMarshaller<ITfDisplayAttributeInfo>.ConvertToManaged(pUnmanaged);
            Assert.Same(info, unwrapped);
        }
        finally
        {
            StaComInterfaceMarshaller<ITfDisplayAttributeInfo>.Free(pUnmanaged);
        }
    }

    [Fact]
    public void FinalizedRcw_DefersNativeReleaseToOwningStaThread()
    {
        var native = (FakeNativeEditSession*)NativeMemory.AllocZeroed((nuint)sizeof(FakeNativeEditSession));
        native->Vtbl = NativeEditSessionVtbl;
        native->RefCount = 1;

        uint ownerTid = 0;
        var created = new ManualResetEventSlim(false);
        var drainNow = new ManualResetEventSlim(false);

        var staThread = new Thread(() =>
        {
            ownerTid = StaComDispatcher.GetCurrentThreadId();
            CreateAndAbandonRcw(native);
            created.Set();

            drainNow.Wait();
            StaComDispatcher.DrainCurrentThread();
        })
        {
            IsBackground = true,
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();

        created.Wait();

        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        // The GC Finalizer thread must NOT have called native Release directly off-thread.
        Assert.True(Volatile.Read(ref native->RefCount) >= 1);

        drainNow.Set();
        staThread.Join();

        Assert.Equal(0, Volatile.Read(ref native->RefCount));
        Assert.Equal(ownerTid, native->LastReleaseThreadId);

        NativeMemory.Free(native);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateAndAbandonRcw(FakeNativeEditSession* native)
    {
        ITfEditSession? rcw = StaComInterfaceMarshaller<ITfEditSession>.ConvertToManaged(native);
        StaComInterfaceMarshaller<ITfEditSession>.Free(native);
        Assert.NotNull(rcw);
    }

    [Fact]
    public void VimeuTextService_DisplaysComposingTextBeforeCommit()
    {
        // End-to-end simulation over real COM boundaries (CCW -> RCW -> CCW) verifying that
        // uncommitted text is written via StartComposition + ITfRange.SetText immediately during typing,
        // rather than remaining invisible until CommitText.
        var fakeCtx = new FakeTsfContext();
        void* pCtx = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(fakeCtx);
        Assert.True(pCtx != null);

        try
        {
            // Wrap FakeTsfContext into a genuine RCW (by disabling Unwrap) so every COM interface
            // parameter passed back into StartComposition / SetValue / SetSelection exercises RCW unwrapping.
            var rcwCtx = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pCtx, CreateObjectFlags.None);

            var tip = new VimeuTextService();
            _ = tip.ActivateEx(new FakeThreadMgr(rcwCtx), tid: 7, dwFlags: 0);
            try
            {
                // 1. Typing "あ" -> uncommitted text must appear immediately inside active composition
                InvokeApplyUpdate(tip, rcwCtx, new IpcResponse(
                    RequestId: 1,
                    Kind: IpcResponseKind.SessionUpdate,
                    Generation: 1,
                    Handled: true,
                    ComposingText: "あ"));

                Assert.True(fakeCtx.HasActiveComposition);
                Assert.Equal("あ", fakeCtx.DocumentText);

                // 2. Typing "あい" -> uncommitted text updates in-place inside active composition
                InvokeApplyUpdate(tip, rcwCtx, new IpcResponse(
                    RequestId: 2,
                    Kind: IpcResponseKind.SessionUpdate,
                    Generation: 2,
                    Handled: true,
                    ComposingText: "あい"));

                Assert.True(fakeCtx.HasActiveComposition);
                Assert.Equal("あい", fakeCtx.DocumentText);

                // 3. Converting to "愛" -> uncommitted converted text updates in-place
                InvokeApplyUpdate(tip, rcwCtx, new IpcResponse(
                    RequestId: 3,
                    Kind: IpcResponseKind.SessionUpdate,
                    Generation: 3,
                    Handled: true,
                    ComposingText: "愛",
                    Candidates: new IpcCandidatePage(["愛", "藍"], 0, 0, 1, 2)));

                Assert.True(fakeCtx.HasActiveComposition);
                Assert.Equal("愛", fakeCtx.DocumentText);

                // 4. Pressing Enter (commit) -> composition ends cleanly with committed text
                InvokeApplyUpdate(tip, rcwCtx, new IpcResponse(
                    RequestId: 4,
                    Kind: IpcResponseKind.SessionUpdate,
                    Generation: 4,
                    Handled: true,
                    CommitText: "愛",
                    HideCandidates: true));

                Assert.False(fakeCtx.HasActiveComposition);
                Assert.Equal("愛", fakeCtx.DocumentText);
            }
            finally
            {
                _ = tip.Deactivate();
            }
        }
        finally
        {
            StaComInterfaceMarshaller<ITfContext>.Free(pCtx);
        }
    }

    private static void InvokeApplyUpdate(VimeuTextService tip, ITfContext ctx, IpcResponse response)
    {
        var session = new TestEditSession(ec =>
        {
            typeof(VimeuTextService)
                .GetMethod("ApplyUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(tip, [ec, ctx, response]);
        });
        _ = ctx.RequestEditSession(7, session, TsfConstants.TF_ES_ASYNCDONTCARE | TsfConstants.TF_ES_READWRITE, out int hrSession);
        Assert.Equal(TsfConstants.S_OK, hrSession);
    }

    [GeneratedComClass]
    private sealed partial class TestEditSession(Action<uint> work) : ITfEditSession
    {
        public int DoEditSession(uint ec)
        {
            work(ec);
            return TsfConstants.S_OK;
        }
    }

    [GeneratedComClass]
    private sealed partial class FakeThreadMgr(ITfContext topCtx) : ITfThreadMgr
    {
        private readonly FakeDocumentMgr _docMgr = new(topCtx);
        public int Activate(out uint ptid) { ptid = 7; return TsfConstants.S_OK; }
        public int Deactivate() => TsfConstants.S_OK;
        public int CreateDocumentMgr(out nint ppdim) { ppdim = 0; return TsfConstants.E_NOTIMPL; }
        public int EnumDocumentMgrs(out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
        public int GetFocus(out ITfDocumentMgr? ppdimFocus) { ppdimFocus = _docMgr; return TsfConstants.S_OK; }
        public int SetFocus(ITfDocumentMgr pdimFocus) => TsfConstants.S_OK;
        public int AssociateFocus(nint hwnd, ITfDocumentMgr? pdimNew, out nint ppdimPrev) { ppdimPrev = 0; return TsfConstants.E_NOTIMPL; }
        public int IsThreadFocus(out int pfThreadFocus) { pfThreadFocus = 1; return TsfConstants.S_OK; }
        public int GetFunctionProvider(in Guid clsid, out nint ppFuncProv) { ppFuncProv = 0; return TsfConstants.E_NOTIMPL; }
        public int EnumFunctionProviders(out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
        public int GetGlobalCompartment(out ITfCompartmentMgr ppCompMgr) { ppCompMgr = null!; return TsfConstants.E_NOTIMPL; }
    }

    [GeneratedComClass]
    private sealed partial class FakeDocumentMgr(ITfContext topCtx) : ITfDocumentMgr
    {
        public int CreateContext(uint tidOwner, uint dwFlags, nint punk, out ITfContext ppic, out uint pecTextStore)
        {
            ppic = topCtx;
            pecTextStore = 1;
            return TsfConstants.S_OK;
        }
        public int Push(ITfContext pic) => TsfConstants.S_OK;
        public int Pop(uint dwFlags) => TsfConstants.S_OK;
        public int GetTop(out ITfContext? ppic) { ppic = topCtx; return TsfConstants.S_OK; }
        public int GetBase(out ITfContext? ppic) { ppic = topCtx; return TsfConstants.S_OK; }
        public int EnumContexts(out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
    }

    [GeneratedComClass]
    private sealed partial class FakeTsfContext : ITfContext, ITfInsertAtSelection, ITfContextComposition
    {
        public string DocumentText { get; set; } = "";
        public bool HasActiveComposition { get; set; }
        public int CaretPos { get; set; }
        private readonly FakeProperty _prop = new();

        private ITfRange WrapRangeAsNonUnwrappedRcw(FakeRange range)
        {
            nint pUnk = StaComWrappers.Instance.GetOrCreateComInterfaceForObject(range, CreateComInterfaceFlags.None);
            try
            {
                // Return an actual ComObject RCW (CreateObjectFlags.None) to mimic native msctf.dll CRange!
                return (ITfRange)StaComWrappers.Instance.GetOrCreateObjectForComInstance(pUnk, CreateObjectFlags.None);
            }
            finally
            {
                Marshal.Release(pUnk);
            }
        }

        public int RequestEditSession(uint tid, ITfEditSession pes, uint dwFlags, out int phrSession)
        {
            phrSession = pes.DoEditSession(1);
            return TsfConstants.S_OK;
        }

        public int InsertTextAtSelection(uint ec, uint dwFlags, char* pchText, int cch, out ITfRange? ppRange)
        {
            var r = new FakeRange(this, CaretPos, CaretPos);
            if ((dwFlags & TsfConstants.TF_IAS_QUERYONLY) == 0 && pchText != null && cch > 0)
            {
                _ = r.SetText(ec, 0, pchText, cch);
            }
            ppRange = WrapRangeAsNonUnwrappedRcw(r);
            return TsfConstants.S_OK;
        }

        public int InsertEmbeddedAtSelection(uint ec, uint dwFlags, nint pDataObject, out ITfRange? ppRange)
        {
            ppRange = null;
            return TsfConstants.E_NOTIMPL;
        }

        public int StartComposition(uint ecWrite, ITfRange pCompositionRange, ITfCompositionSink? pSink, out ITfComposition? ppComposition)
        {
            Assert.NotNull(pCompositionRange);
            HasActiveComposition = true;
            var comp = new FakeComposition(this, pCompositionRange);
            nint pUnk = StaComWrappers.Instance.GetOrCreateComInterfaceForObject(comp, CreateComInterfaceFlags.None);
            try
            {
                ppComposition = (ITfComposition)StaComWrappers.Instance.GetOrCreateObjectForComInstance(pUnk, CreateObjectFlags.None);
            }
            finally
            {
                Marshal.Release(pUnk);
            }
            return TsfConstants.S_OK;
        }

        public int EnumCompositions(out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
        public int FindComposition(uint ecRead, ITfRange pTestRange, out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
        public int TakeOwnership(uint ecWrite, nint pCompositionView, ITfCompositionSink? pSink, out ITfComposition? ppComposition)
        {
            ppComposition = null;
            return TsfConstants.E_NOTIMPL;
        }

        public int InWriteSession(uint tid, out int pfWriteSession) { pfWriteSession = 1; return TsfConstants.S_OK; }
        public int GetSelection(uint ec, uint ulIndex, uint ulCount, out TfSelection pSelection, out uint pcFetched)
        {
            pSelection = default;
            pcFetched = 0;
            return TsfConstants.E_NOTIMPL;
        }
        public int SetSelection(uint ec, uint ulCount, in TfSelection pSelection) => TsfConstants.S_OK;
        public int GetStart(uint ec, out ITfRange ppStart) { ppStart = WrapRangeAsNonUnwrappedRcw(new FakeRange(this, 0, 0)); return TsfConstants.S_OK; }
        public int GetEnd(uint ec, out ITfRange ppEnd) { ppEnd = WrapRangeAsNonUnwrappedRcw(new FakeRange(this, DocumentText.Length, DocumentText.Length)); return TsfConstants.S_OK; }
        public int GetActiveView(out ITfContextView? ppView) { ppView = null; return TsfConstants.E_NOTIMPL; }
        public int EnumViews(out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
        public int GetStatus(out ulong pdcs) { pdcs = 0; return TsfConstants.S_OK; }
        public int GetProperty(in Guid guidProp, out ITfProperty? ppProp)
        {
            nint pUnk = StaComWrappers.Instance.GetOrCreateComInterfaceForObject(_prop, CreateComInterfaceFlags.None);
            try
            {
                ppProp = (ITfProperty)StaComWrappers.Instance.GetOrCreateObjectForComInstance(pUnk, CreateObjectFlags.None);
            }
            finally
            {
                Marshal.Release(pUnk);
            }
            return TsfConstants.S_OK;
        }
        public int GetAppProperty(in Guid guidProp, out nint ppProp) { ppProp = 0; return TsfConstants.E_NOTIMPL; }
        public int TrackProperties(nint prgProp, uint cProp, nint prgAppProp, uint cAppProp, out nint ppProperty) { ppProperty = 0; return TsfConstants.E_NOTIMPL; }

        public ITfRange CreateWrappedClone(FakeRange r) => WrapRangeAsNonUnwrappedRcw(r);
    }

    [GeneratedComClass]
    private sealed partial class FakeComposition(FakeTsfContext ctx, ITfRange range) : ITfComposition
    {
        public int GetRange(out ITfRange? ppRange) { ppRange = range; return TsfConstants.S_OK; }
        public int ShiftStart(uint ecWrite, ITfRange pNewStart) => TsfConstants.S_OK;
        public int ShiftEnd(uint ecWrite, ITfRange pNewEnd) => TsfConstants.S_OK;
        public int EndComposition(uint ecWrite)
        {
            ctx.HasActiveComposition = false;
            return TsfConstants.S_OK;
        }
    }

    [GeneratedComClass]
    private sealed partial class FakeProperty : ITfProperty
    {
        public int GetType(out Guid pguid) { pguid = VimeuGuids.PropAttribute; return TsfConstants.S_OK; }
        public int EnumRanges(uint ec, out nint ppEnum, ITfRange? pTargetRange) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
        public int GetValue(uint ec, ITfRange pRange, out VariantInt32 pvarValue) { pvarValue = default; return TsfConstants.S_OK; }
        public int GetContext(out ITfContext ppContext) { ppContext = null!; return TsfConstants.E_NOTIMPL; }
        public int FindRange(uint ec, ITfRange pRange, out ITfRange ppRange, int aPos) { ppRange = pRange; return TsfConstants.S_OK; }
        public int SetValueStore(uint ec, ITfRange pRange, nint pStore) => TsfConstants.E_NOTIMPL;
        public int SetValue(uint ec, ITfRange pRange, in VariantInt32 pvarValue)
        {
            Assert.NotNull(pRange);
            return TsfConstants.S_OK;
        }
        public int Clear(uint ec, ITfRange pRange)
        {
            Assert.NotNull(pRange);
            return TsfConstants.S_OK;
        }
    }

    [GeneratedComClass]
    private sealed partial class FakeRange(FakeTsfContext ctx, int start, int end) : ITfRange
    {
        private int _start = start;
        private int _end = end;

        public int GetText(uint ec, uint dwFlags, char* pchText, uint cchMax, out uint pcch)
        {
            int len = Math.Min((int)cchMax, Math.Max(0, _end - _start));
            ctx.DocumentText.AsSpan(_start, len).CopyTo(new Span<char>(pchText, len));
            pcch = (uint)len;
            return TsfConstants.S_OK;
        }

        public int SetText(uint ec, uint dwFlags, char* pchText, int cch)
        {
            string replacement = pchText != null && cch > 0 ? new string(pchText, 0, cch) : "";
            string doc = ctx.DocumentText;
            int s = Math.Clamp(_start, 0, doc.Length);
            int e = Math.Clamp(_end, s, doc.Length);
            ctx.DocumentText = string.Concat(doc.AsSpan(0, s), replacement, doc.AsSpan(e));
            _start = s;
            _end = s + replacement.Length;
            ctx.CaretPos = _end;
            return TsfConstants.S_OK;
        }

        public int Collapse(uint ec, int aPos)
        {
            if (aPos == 1) _start = _end;
            else _end = _start;
            return TsfConstants.S_OK;
        }

        public int Clone(out ITfRange ppClone)
        {
            ppClone = ctx.CreateWrappedClone(new FakeRange(ctx, _start, _end));
            return TsfConstants.S_OK;
        }

        public int GetFormattedText(uint ec, out nint ppDataObject) { ppDataObject = 0; return TsfConstants.E_NOTIMPL; }
        public int GetEmbedded(uint ec, in Guid rguidService, in Guid riid, out nint ppunk) { ppunk = 0; return TsfConstants.E_NOTIMPL; }
        public int InsertEmbedded(uint ec, uint dwFlags, nint pDataObject) => TsfConstants.E_NOTIMPL;
        public int ShiftStart(uint ec, int cchReq, out int pcch, nint pHalt) { pcch = 0; return TsfConstants.E_NOTIMPL; }
        public int ShiftEnd(uint ec, int cchReq, out int pcch, nint pHalt) { pcch = 0; return TsfConstants.E_NOTIMPL; }
        public int ShiftStartToRange(uint ec, ITfRange pRange, int aPos) => TsfConstants.E_NOTIMPL;
        public int ShiftEndToRange(uint ec, ITfRange pRange, int aPos) => TsfConstants.E_NOTIMPL;
        public int ShiftStartRegion(uint ec, int dir, out int pfNoRegion) { pfNoRegion = 0; return TsfConstants.E_NOTIMPL; }
        public int ShiftEndRegion(uint ec, int dir, out int pfNoRegion) { pfNoRegion = 0; return TsfConstants.E_NOTIMPL; }
        public int IsEmpty(uint ec, out int pfEmpty) { pfEmpty = _start == _end ? 1 : 0; return TsfConstants.S_OK; }
        public int IsEqualStart(uint ec, ITfRange pWith, int aPos, out int pfEqual) { pfEqual = 0; return TsfConstants.E_NOTIMPL; }
        public int IsEqualEnd(uint ec, ITfRange pWith, int aPos, out int pfEqual) { pfEqual = 0; return TsfConstants.E_NOTIMPL; }
        public int CompareStart(uint ec, ITfRange pWith, int aPos, out int plResult) { plResult = 0; return TsfConstants.E_NOTIMPL; }
        public int CompareEnd(uint ec, ITfRange pWith, int aPos, out int plResult) { plResult = 0; return TsfConstants.E_NOTIMPL; }
        public int AdjustForInsert(uint ec, uint cchInsert, out int pfInsertOk) { pfInsertOk = 1; return TsfConstants.S_OK; }
        public int GetGravity(out int pgStart, out int pgEnd) { pgStart = 0; pgEnd = 0; return TsfConstants.S_OK; }
        public int SetGravity(uint ec, int gStart, int gEnd) => TsfConstants.S_OK;
        public int GetContext(out ITfContext ppContext) { ppContext = ctx; return TsfConstants.S_OK; }
    }
}
