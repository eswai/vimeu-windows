using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Vimeu.Tsf;

/// <summary>
/// Thread-local STA COM release queue so RCWs finalized on the .NET GC Finalizer thread
/// never call <c>IUnknown::Release()</c> on STA-affinitized TSF/Edge COM objects from a background thread.
/// </summary>
internal sealed class StaThreadReleaseQueue
{
    public const uint WmVimeuReleaseCom = 0x0400 + 102; // WM_USER + 102

    private readonly ConcurrentQueue<nint> _pending = new();
    private nint _msgHwnd;

    public uint OwnerThreadId { get; }

    public StaThreadReleaseQueue(uint ownerThreadId) => OwnerThreadId = ownerThreadId;

    public void AttachWindow(nint msgHwnd)
    {
        Volatile.Write(ref _msgHwnd, msgHwnd);
        Drain();
    }

    public void DetachWindow(nint msgHwnd)
    {
        Drain();
        Interlocked.CompareExchange(ref _msgHwnd, 0, msgHwnd);
    }

    public void EnqueueRelease(nint ptr)
    {
        if (ptr == 0) return;
        _pending.Enqueue(ptr);
        nint hwnd = Volatile.Read(ref _msgHwnd);
        if (hwnd != 0)
        {
            _ = PostMessageW(hwnd, WmVimeuReleaseCom, 0, 0);
        }
    }

    public void Drain()
    {
        if (StaComDispatcher.GetCurrentThreadId() != OwnerThreadId) return;
        while (_pending.TryDequeue(out nint ptr))
        {
            if (ptr != 0)
            {
                try { Marshal.Release(ptr); } catch { }
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);
}

internal static class StaComDispatcher
{
    private static readonly ConcurrentDictionary<uint, StaThreadReleaseQueue> Queues = new();

    public static StaThreadReleaseQueue GetOrCreateForCurrentThread()
    {
        uint tid = GetCurrentThreadId();
        return Queues.GetOrAdd(tid, static id => new StaThreadReleaseQueue(id));
    }

    public static void AttachWindow(nint msgHwnd)
    {
        if (msgHwnd == 0) return;
        GetOrCreateForCurrentThread().AttachWindow(msgHwnd);
    }

    public static void DetachWindow(nint msgHwnd)
    {
        if (msgHwnd == 0) return;
        uint tid = GetCurrentThreadId();
        if (Queues.TryGetValue(tid, out StaThreadReleaseQueue? queue))
        {
            queue.DetachWindow(msgHwnd);
        }
    }

    public static void DrainCurrentThread()
    {
        uint tid = GetCurrentThreadId();
        if (Queues.TryGetValue(tid, out StaThreadReleaseQueue? queue))
        {
            queue.Drain();
        }
    }

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();
}

internal sealed unsafe class StaIUnknownStrategy : IIUnknownStrategy
{
    private readonly StaThreadReleaseQueue _queue;

    public StaIUnknownStrategy(StaThreadReleaseQueue queue) => _queue = queue;

    public void* CreateInstancePointer(void* unknown) =>
        StrategyBasedComWrappers.DefaultIUnknownStrategy.CreateInstancePointer(unknown);

    public int QueryInterface(void* instancePtr, in Guid iid, out void* ppObj) =>
        StrategyBasedComWrappers.DefaultIUnknownStrategy.QueryInterface(instancePtr, in iid, out ppObj);

    public int Release(void* instancePtr)
    {
        if (instancePtr == null) return 0;
        if (StaComDispatcher.GetCurrentThreadId() == _queue.OwnerThreadId)
        {
            return StrategyBasedComWrappers.DefaultIUnknownStrategy.Release(instancePtr);
        }

        // Marshalling Release back to the owning STA thread prevents cross-thread races
        // in msctf.dll and Chromium/Edge TSFTextStore when the .NET Finalizer thread runs.
        _queue.EnqueueRelease((nint)instancePtr);
        return 1;
    }
}

/// <summary>
/// <see cref="StrategyBasedComWrappers"/> subclass that routes off-thread <c>IUnknown::Release()</c>
/// calls back to the STA UI thread that originally wrapped each COM object.
/// </summary>
internal sealed class StaComWrappers : StrategyBasedComWrappers
{
    public static readonly StaComWrappers Instance = new();

    private static readonly ConcurrentDictionary<uint, StaIUnknownStrategy> Strategies = new();

    protected override IIUnknownStrategy GetOrCreateIUnknownStrategy()
    {
        uint tid = StaComDispatcher.GetCurrentThreadId();
        return Strategies.GetOrAdd(tid, static _ => new StaIUnknownStrategy(StaComDispatcher.GetOrCreateForCurrentThread()));
    }

    public static bool AreSameComObject(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (!TryGetComInstance(a, out nint pA))
            return false;
        try
        {
            if (!TryGetComInstance(b, out nint pB))
                return false;
            Marshal.Release(pB);
            return pA == pB;
        }
        finally
        {
            Marshal.Release(pA);
        }
    }
}

/// <summary>
/// Source-generated COM interface marshaller backed by <see cref="StaComWrappers.Instance"/>
/// so every COM interface parameter/return in <c>TsfInterop.cs</c> uses STA-safe release.
/// </summary>
[CustomMarshaller(typeof(CustomMarshallerAttribute.GenericPlaceholder), MarshalMode.Default, typeof(StaComInterfaceMarshaller<>))]
public static unsafe class StaComInterfaceMarshaller<T>
{
    public static void* ConvertToUnmanaged(T? managed)
    {
        if (managed is null) return null;

        if (!ComWrappers.TryGetComInstance(managed, out nint pUnk))
        {
            pUnk = StaComWrappers.Instance.GetOrCreateComInterfaceForObject(managed, CreateComInterfaceFlags.None);
        }

        IIUnknownDerivedDetails? details = StrategyBasedComWrappers.DefaultIUnknownInterfaceDetailsStrategy
            .GetIUnknownDerivedDetails(typeof(T).TypeHandle);
        if (details is not null)
        {
            Guid iid = details.Iid;
            int hr = Marshal.QueryInterface(pUnk, in iid, out nint pInterface);
            Marshal.Release(pUnk);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            return (void*)pInterface;
        }
        return (void*)pUnk;
    }

    public static T? ConvertToManaged(void* unmanaged)
    {
        if (unmanaged == null) return default;
        return (T)StaComWrappers.Instance.GetOrCreateObjectForComInstance((nint)unmanaged, CreateObjectFlags.Unwrap);
    }

    public static void Free(void* unmanaged)
    {
        if (unmanaged != null)
            Marshal.Release((nint)unmanaged);
    }
}
