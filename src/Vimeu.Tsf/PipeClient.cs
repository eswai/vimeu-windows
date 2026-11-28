using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Vimeu.Ipc;

namespace Vimeu.Tsf;

/// <summary>
/// Lightweight Named Pipe client used inside <c>VimeuTip.dll</c> (NativeAOT).
/// Fails open (returns null) if <c>VimeuHost.exe</c> is unreachable so client apps never hang.
/// </summary>
internal sealed class PipeClient : IDisposable
{
    private const int ConnectTimeoutMs = 50;

    private readonly string _pipeName = VimeuPipeNames.GetCommandPipeName();
    private readonly Lock _cmdLock = new();
    private NamedPipeClientStream? _cmdPipe;
    private ulong _nextRequestId = 1;

    private CancellationTokenSource? _subCts;
    private Thread? _subThread;
    private bool _disposed;

    public IpcResponse? Send(IpcRequest req)
    {
        lock (_cmdLock)
        {
            if (_disposed) return null;
            ulong id = _nextRequestId++;
            IpcRequest tagged = req with { RequestId = id };

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (!EnsureConnectedLocked())
                    {
                        if (attempt == 0) TryLaunchHostIfNotRunning();
                        return null;
                    }

                    IpcCodec.WriteFrame(_cmdPipe!, IpcCodec.EncodeRequest(tagged));
                    byte[]? frame = IpcCodec.ReadFrame(_cmdPipe!);
                    if (frame is null)
                    {
                        ResetCommandPipeLocked();
                        continue;
                    }
                    IpcResponse res = IpcCodec.DecodeResponse(frame);
                    if (res.HostProcessId > 0 && req.Kind == IpcRequestKind.KeyDown)
                    {
                        // Allow host to bring AdjustmentWindow to foreground when triggered.
                        _ = AllowSetForegroundWindow(res.HostProcessId);
                    }
                    return res;
                }
                catch
                {
                    ResetCommandPipeLocked();
                }
            }
            return null;
        }
    }

    public void StartAsyncSubscription(ulong sessionId, Action<IpcResponse> onPush)
    {
        StopAsyncSubscription();
        _subCts = new CancellationTokenSource();
        CancellationToken ct = _subCts.Token;

        _subThread = new Thread(() =>
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeClientStream? pipe = null;
                try
                {
                    pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.None);
                    pipe.Connect(500);
                    var subReq = new IpcRequest(1, IpcRequestKind.SubscribeAsync, SessionId: sessionId);
                    IpcCodec.WriteFrame(pipe, IpcCodec.EncodeRequest(subReq));

                    // Read initial Ack
                    _ = IpcCodec.ReadFrame(pipe);

                    while (!ct.IsCancellationRequested && pipe.IsConnected)
                    {
                        byte[]? frame = IpcCodec.ReadFrame(pipe);
                        if (frame is null) break;
                        IpcResponse push = IpcCodec.DecodeResponse(frame);
                        if (push.Kind == IpcResponseKind.SessionUpdate)
                            onPush(push);
                    }
                }
                catch
                {
                    // Host might not be running yet; retry gently.
                }
                finally
                {
                    pipe?.Dispose();
                }

                if (!ct.IsCancellationRequested)
                    Thread.Sleep(500);
            }
        })
        {
            IsBackground = true,
            Name = "VimeuTip.AsyncSub",
        };
        _subThread.Start();
    }

    public void StopAsyncSubscription()
    {
        _subCts?.Cancel();
        _subCts?.Dispose();
        _subCts = null;
        _subThread = null;
    }

    private bool EnsureConnectedLocked()
    {
        if (_cmdPipe is { IsConnected: true }) return true;
        ResetCommandPipeLocked();
        try
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(ConnectTimeoutMs);
            _cmdPipe = pipe;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ResetCommandPipeLocked()
    {
        try { _cmdPipe?.Dispose(); } catch { }
        _cmdPipe = null;
    }

    private static unsafe void TryLaunchHostIfNotRunning()
    {
        try
        {
            const uint GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 0x00000004;
            const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
            delegate* unmanaged<int> addr = &DllExports.DllCanUnloadNow;
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (nint)addr, out nint hMod))
                return;

            char* pathBuf = stackalloc char[512];
            uint len = GetModuleFileNameW(hMod, pathBuf, 512);
            if (len == 0 || len >= 512) return;

            string dllPath = new(pathBuf, 0, (int)len);
            string? dllDir = Path.GetDirectoryName(dllPath);
            if (string.IsNullOrEmpty(dllDir)) return;
            string hostExe = Path.Combine(dllDir, "VimeuHost.exe");
            if (!File.Exists(hostExe)) return;

            Process.Start(new ProcessStartInfo
            {
                FileName = hostExe,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch
        {
            // Expected to fail inside AppContainer sandboxes; host is started at user logon.
        }
    }

    public void Dispose()
    {
        lock (_cmdLock)
        {
            _disposed = true;
            ResetCommandPipeLocked();
        }
        StopAsyncSubscription();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool GetModuleHandleExW(uint dwFlags, nint lpModuleName, out nint phModule);

    [DllImport("kernel32.dll")]
    private static extern unsafe uint GetModuleFileNameW(nint hModule, char* lpFilename, uint nSize);
}
