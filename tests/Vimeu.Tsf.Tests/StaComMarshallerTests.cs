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

    [Fact]
    public void VimeuTextService_RecoversWhenOldTabRejectsEditSessionOrAutoCommittedBeforeFocusSwitch()
    {
        var tabA = new FakeTsfContext();
        var tabB = new FakeTsfContext();
        void* pA = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(tabA);
        void* pB = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(tabB);

        try
        {
            var rcwA = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pA, CreateObjectFlags.None);
            var rcwB = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pB, CreateObjectFlags.None);
            var docMgrA = new FakeDocumentMgr(rcwA);
            var docMgrB = new FakeDocumentMgr(rcwB);

            ulong gen = 1;
            var tip = new VimeuTextService(req => req.Kind switch
            {
                // Simulate AutoCommit having already transitioned host to Direct: EndSession returns no CommitText/ClearComposition
                IpcRequestKind.EndSession => new IpcResponse(req.RequestId, IpcResponseKind.SessionUpdate, req.SessionId, ++gen, HideCandidates: true),
                IpcRequestKind.TestKeyDown => new IpcResponse(req.RequestId, IpcResponseKind.TestKeyResult, req.SessionId, gen, Handled: true),
                IpcRequestKind.KeyDown => new IpcResponse(req.RequestId, IpcResponseKind.SessionUpdate, req.SessionId, ++gen, Handled: true, ComposingText: "か"),
                _ => new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, gen),
            });

            _ = tip.ActivateEx(new FakeThreadMgr(rcwA), tid: 7, dwFlags: 0);
            try
            {
                // Start composition in Tab A
                InvokeApplyUpdate(tip, rcwA, new IpcResponse(1, IpcResponseKind.SessionUpdate, Generation: gen, Handled: true, ComposingText: "きょう"));
                Assert.True(tabA.HasActiveComposition);
                Assert.Equal("きょう", tabA.DocumentText);

                // Tab A locks/detaches before focus moves to Tab B (simulating Edge tab close/navigation lock)
                tabA.RejectEditSessions = true;
                _ = tip.OnSetFocus(docMgrB, docMgrA);

                // Typing in Tab B must NOT remain stuck on Tab A's zombie composition!
                _ = tip.OnTestKeyDown(rcwB, 'K', 0, out int testEaten);
                Assert.Equal(1, testEaten);
                _ = tip.OnKeyDown(rcwB, 'K', 0, out int keyEaten);
                Assert.Equal(1, keyEaten);

                Assert.True(tabB.HasActiveComposition);
                Assert.Equal("か", tabB.DocumentText);
            }
            finally
            {
                _ = tip.Deactivate();
            }
        }
        finally
        {
            StaComInterfaceMarshaller<ITfContext>.Free(pB);
            StaComInterfaceMarshaller<ITfContext>.Free(pA);
        }
    }

    [Fact]
    public void VimeuTextService_StaleOnCompositionTerminatedFromOldTabDoesNotBreakActiveTab()
    {
        var tabA = new FakeTsfContext();
        var tabB = new FakeTsfContext();
        void* pA = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(tabA);
        void* pB = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(tabB);

        try
        {
            var rcwA = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pA, CreateObjectFlags.None);
            var rcwB = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pB, CreateObjectFlags.None);

            int focusLostCount = 0;
            ulong gen = 1;
            var tip = new VimeuTextService(req =>
            {
                if (req.Kind == IpcRequestKind.FocusLost) focusLostCount++;
                return req.Kind switch
                {
                    IpcRequestKind.EndSession => new IpcResponse(req.RequestId, IpcResponseKind.SessionUpdate, req.SessionId, ++gen, CommitText: "あ"),
                    _ => new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, gen),
                };
            });

            _ = tip.ActivateEx(new FakeThreadMgr(rcwA), tid: 7, dwFlags: 0);
            try
            {
                InvokeApplyUpdate(tip, rcwA, new IpcResponse(1, IpcResponseKind.SessionUpdate, Generation: ++gen, Handled: true, ComposingText: "あ"));
                ITfComposition? oldCompA = tabA.LastCreatedComposition;
                Assert.NotNull(oldCompA);

                // Context switches directly to Tab B without OnSetFocus, starting a new composition in Tab B
                _ = tip.OnTestKeyDown(rcwB, 'K', 0, out _);
                InvokeApplyUpdate(tip, rcwB, new IpcResponse(2, IpcResponseKind.SessionUpdate, Generation: ++gen, Handled: true, ComposingText: "か"));
                Assert.True(tabB.HasActiveComposition);
                Assert.Equal("か", tabB.DocumentText);

                int beforeLateTerminate = focusLostCount;
                // Late OnCompositionTerminated arrives for Tab A's old composition
                _ = tip.OnCompositionTerminated(1, oldCompA!);
                Assert.Equal(beforeLateTerminate, focusLostCount);

                // Tab B's composition must remain intact and continue updating cleanly
                InvokeApplyUpdate(tip, rcwB, new IpcResponse(3, IpcResponseKind.SessionUpdate, Generation: ++gen, Handled: true, ComposingText: "かな"));
                Assert.True(tabB.HasActiveComposition);
                Assert.Equal("かな", tabB.DocumentText);
            }
            finally
            {
                _ = tip.Deactivate();
            }
        }
        finally
        {
            StaComInterfaceMarshaller<ITfContext>.Free(pB);
            StaComInterfaceMarshaller<ITfContext>.Free(pA);
        }
    }

    [Fact]
    public void VimeuTextService_SkipsEmptyOrDisabledEdgeContextAndComposesAfterRealFocus()
    {
        var emptyEdgeCtx = new FakeTsfContext { IsEmptyContext = true };
        var realInputCtx = new FakeTsfContext();
        void* pEmpty = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(emptyEdgeCtx);
        void* pReal = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(realInputCtx);

        try
        {
            var rcwEmpty = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pEmpty, CreateObjectFlags.None);
            var rcwReal = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pReal, CreateObjectFlags.None);

            ulong gen = 1;
            var tip = new VimeuTextService(req => req.Kind switch
            {
                IpcRequestKind.TestKeyDown => new IpcResponse(req.RequestId, IpcResponseKind.TestKeyResult, req.SessionId, gen, Handled: true),
                IpcRequestKind.KeyDown => new IpcResponse(req.RequestId, IpcResponseKind.SessionUpdate, req.SessionId, ++gen, Handled: true, ComposingText: "あ"),
                _ => new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, gen),
            });

            _ = tip.ActivateEx(new FakeThreadMgr(rcwEmpty), tid: 7, dwFlags: 0);
            try
            {
                // Typing while Edge's empty_document_manager_ is focused at startup must NOT eat keys or start a ghost composition
                _ = tip.OnTestKeyDown(rcwEmpty, 'A', 0, out int emptyTestEaten);
                _ = tip.OnKeyDown(rcwEmpty, 'A', 0, out int emptyKeyEaten);
                Assert.Equal(0, emptyTestEaten);
                Assert.Equal(0, emptyKeyEaten);
                Assert.False(emptyEdgeCtx.HasActiveComposition);

                // Once Edge focuses the real TSFTextStore, kana composition works immediately
                _ = tip.OnSetFocus(new FakeDocumentMgr(rcwReal), new FakeDocumentMgr(rcwEmpty));
                _ = tip.OnTestKeyDown(rcwReal, 'A', 0, out int realTestEaten);
                _ = tip.OnKeyDown(rcwReal, 'A', 0, out int realKeyEaten);
                Assert.Equal(1, realTestEaten);
                Assert.Equal(1, realKeyEaten);
                Assert.True(realInputCtx.HasActiveComposition);
                Assert.Equal("あ", realInputCtx.DocumentText);
            }
            finally
            {
                _ = tip.Deactivate();
            }
        }
        finally
        {
            StaComInterfaceMarshaller<ITfContext>.Free(pReal);
            StaComInterfaceMarshaller<ITfContext>.Free(pEmpty);
        }
    }

    [Fact]
    public void VimeuTextService_InitializesEmptyCompartmentAndSelfHealsLostStartupOpenState()
    {
        var ctx = new FakeTsfContext();
        void* pCtx = StaComInterfaceMarshaller<ITfContext>.ConvertToUnmanaged(ctx);
        try
        {
            var rcwCtx = (ITfContext)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)pCtx, CreateObjectFlags.None);

            // Part 1: Uninitialized compartment (S_FALSE / VT_EMPTY) gets initialized to 1 (Open) on ActivateEx
            var uninitThreadMgr = new FakeThreadMgr(rcwCtx, initialOpenCloseState: null);
            var tip1 = new VimeuTextService(req => new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId));
            _ = tip1.ActivateEx(uninitThreadMgr, tid: 7, dwFlags: 0);
            Assert.Equal(1, uninitThreadMgr.OpenCloseCompartment.CurrentValue);
            _ = tip1.Deactivate();

            // Part 2: Compartment starts at 0 (Closed 'A' mode) while Host was unreachable during ActivateEx
            var closedThreadMgr = new FakeThreadMgr(rcwCtx, initialOpenCloseState: 0);
            bool reachable = false;
            bool hostSessionIsOpen = true; // Host defaults new sessions to true!

            var tip2 = new VimeuTextService(req =>
            {
                if (!reachable) return null; // Host still booting during ActivateEx!

                if ((req.Modifiers & IpcModifierFlags.HasOpenState) != 0)
                    hostSessionIsOpen = req.Flag;

                if (req.Kind == IpcRequestKind.TestKeyDown && req.VirtualKey == 0x16 /* VK_IME_ON */)
                    return new IpcResponse(req.RequestId, IpcResponseKind.TestKeyResult, req.SessionId, 1, Handled: true);

                if (req.Kind == IpcRequestKind.KeyDown && req.VirtualKey == 0x16 /* VK_IME_ON */)
                {
                    // Because HasOpenState synced hostSessionIsOpen=false first, VK_IME_ON transitions false -> true!
                    bool? changed = !hostSessionIsOpen ? true : null;
                    hostSessionIsOpen = true;
                    return new IpcResponse(req.RequestId, IpcResponseKind.SessionUpdate, req.SessionId, 2, Handled: true, OpenStateChanged: changed);
                }
                return new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId);
            });

            _ = tip2.ActivateEx(closedThreadMgr, tid: 7, dwFlags: 0);
            try
            {
                // Host finishes booting after ActivateEx
                reachable = true;

                // Pressing dedicated VK_IME_ON (0x16) syncs Flag=false to host and wakes TIP to Open (1)!
                _ = tip2.OnTestKeyDown(rcwCtx, 0x16, 0, out int wakeTestEaten);
                _ = tip2.OnKeyDown(rcwCtx, 0x16, 0, out int wakeKeyEaten);
                Assert.Equal(1, wakeTestEaten);
                Assert.Equal(1, wakeKeyEaten);
                Assert.Equal(1, closedThreadMgr.OpenCloseCompartment.CurrentValue);
            }
            finally
            {
                _ = tip2.Deactivate();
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
    private sealed partial class FakeCompartment(int? initialValue = null) : ITfCompartment
    {
        public int? CurrentValue { get; set; } = initialValue;

        public int SetValue(uint tid, in VariantInt32 pvarValue)
        {
            if (pvarValue.Vt == VariantInt32.VtI4)
                CurrentValue = pvarValue.IntVal;
            return TsfConstants.S_OK;
        }

        public int GetValue(out VariantInt32 pvarValue)
        {
            if (CurrentValue is int val)
            {
                pvarValue = VariantInt32.FromInt32(val);
                return TsfConstants.S_OK;
            }
            pvarValue = default;
            return TsfConstants.S_FALSE;
        }
    }

    [GeneratedComClass]
    private sealed partial class FakeThreadMgr(ITfContext topCtx, int? initialOpenCloseState = 1) : ITfThreadMgr, ITfCompartmentMgr
    {
        private readonly FakeDocumentMgr _docMgr = new(topCtx);
        public FakeCompartment OpenCloseCompartment { get; } = new(initialOpenCloseState);
        public FakeCompartment ConversionModeCompartment { get; } = new(0);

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
        public int GetGlobalCompartment(out ITfCompartmentMgr ppCompMgr) { ppCompMgr = this; return TsfConstants.S_OK; }

        public int GetCompartment(in Guid rguid, out ITfCompartment ppcomp)
        {
            if (rguid == VimeuGuids.CompartmentKeyboardOpenClose)
            {
                ppcomp = OpenCloseCompartment;
                return TsfConstants.S_OK;
            }
            if (rguid == VimeuGuids.CompartmentKeyboardInputModeConversion)
            {
                ppcomp = ConversionModeCompartment;
                return TsfConstants.S_OK;
            }
            ppcomp = null!;
            return TsfConstants.E_NOINTERFACE;
        }
        public int ClearCompartment(uint tid, in Guid rguid) => TsfConstants.S_OK;
        public int EnumCompartments(out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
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
    private sealed partial class FakeTsfContext : ITfContext, ITfInsertAtSelection, ITfContextComposition, ITfCompartmentMgr
    {
        public string DocumentText { get; set; } = "";
        public bool HasActiveComposition { get; set; }
        public bool RejectEditSessions { get; set; }
        public bool IsKeyboardDisabled { get; set; }
        public bool IsEmptyContext { get; set; }
        public ulong DynamicStatusFlags { get; set; }
        public ITfComposition? LastCreatedComposition { get; private set; }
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
            if (RejectEditSessions)
            {
                phrSession = TsfConstants.E_FAIL;
                return TsfConstants.S_OK;
            }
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
                LastCreatedComposition = ppComposition;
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
        public int GetStatus(out ulong pdcs) { pdcs = DynamicStatusFlags; return TsfConstants.S_OK; }
        public int GetCompartment(in Guid rguid, out ITfCompartment ppcomp)
        {
            if (rguid == VimeuGuids.CompartmentKeyboardDisabled)
            {
                ppcomp = new FakeCompartment(IsKeyboardDisabled ? 1 : 0);
                return TsfConstants.S_OK;
            }
            if (rguid == VimeuGuids.CompartmentEmptyContext)
            {
                ppcomp = new FakeCompartment(IsEmptyContext ? 1 : 0);
                return TsfConstants.S_OK;
            }
            ppcomp = null!;
            return TsfConstants.E_NOINTERFACE;
        }
        public int ClearCompartment(uint tid, in Guid rguid) => TsfConstants.S_OK;
        public int EnumCompartments(out nint ppEnum) { ppEnum = 0; return TsfConstants.E_NOTIMPL; }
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
