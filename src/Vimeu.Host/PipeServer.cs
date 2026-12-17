using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Vimeu.Ipc;

namespace Vimeu.Host;

/// <summary>
/// Named Pipe server accessible from Standard, Elevated (Admin), and AppContainer (UWP/Edge) TSF clients.
/// </summary>
public sealed class PipeServer : IDisposable
{
    private readonly string _pipeName;
    private readonly SessionHost _sessionHost;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    public PipeServer(SessionHost sessionHost, string? pipeName = null)
    {
        _sessionHost = sessionHost;
        _pipeName = pipeName ?? VimeuPipeNames.GetCommandPipeName();
    }

    public void Start()
    {
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateAccessiblePipe(_pipeName);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                NamedPipeServerStream clientStream = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(clientStream, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                Debug.WriteLine($"PipeServer accept error: {ex}");
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        ulong subscribedSessionId = 0;
        var writeGate = new SemaphoreSlim(1, 1);

        try
        {
            await using (pipe)
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    byte[]? frame = await IpcCodec.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
                    if (frame is null) break;

                    IpcRequest req = IpcCodec.DecodeRequest(frame);
                    if (req.Kind == IpcRequestKind.SubscribeAsync)
                    {
                        subscribedSessionId = req.SessionId;
                        bool? initialOpen = (req.Modifiers & IpcModifierFlags.HasOpenState) != 0 ? req.Flag : null;
                        _sessionHost.RegisterAsyncPush(subscribedSessionId, push =>
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await writeGate.WaitAsync(ct).ConfigureAwait(false);
                                    try
                                    {
                                        if (pipe.IsConnected)
                                            await IpcCodec.WriteFrameAsync(pipe, IpcCodec.EncodeResponse(push), ct).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        writeGate.Release();
                                    }
                                }
                                catch
                                {
                                }
                            }, ct);
                        }, initialOpen);

                        var ack = new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, HostProcessId: Environment.ProcessId);
                        await writeGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            await IpcCodec.WriteFrameAsync(pipe, IpcCodec.EncodeResponse(ack), ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            writeGate.Release();
                        }
                        continue;
                    }

                    IpcResponse res = _sessionHost.HandleRequest(req);
                    byte[] encoded = IpcCodec.EncodeResponse(res);
                    await writeGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await IpcCodec.WriteFrameAsync(pipe, encoded, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeGate.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"PipeServer client loop ended: {ex.Message}");
        }
        finally
        {
            if (subscribedSessionId != 0)
                _sessionHost.RegisterAsyncPush(subscribedSessionId, null);
            writeGate.Dispose();
        }
    }

    private static NamedPipeServerStream CreateAccessiblePipe(string pipeName)
    {
        var security = new PipeSecurity();
        using (WindowsIdentity current = WindowsIdentity.GetCurrent())
        {
            if (current.User is not null)
            {
                security.AddAccessRule(new PipeAccessRule(
                    current.User,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
        }

        // Allow UWP / AppContainer & Restricted AppContainer clients to connect.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier("S-1-15-2-1"), // ALL APPLICATION PACKAGES
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier("S-1-15-2-2"), // ALL RESTRICTED APPLICATION PACKAGES
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        NamedPipeServerStream pipe = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            security);

        TrySetLowMandatoryLabel(pipe.SafePipeHandle);
        return pipe;
    }

    private static void TrySetLowMandatoryLabel(SafeHandle handle)
    {
        // Grant Low Integrity write access (S:(ML;;NW;;;LW)) so Low-Integrity / AppContainer processes can connect.
        const uint LabelSecurityInformation = 0x00000010;
        const int SeKernelObject = 6;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;;NW;;;LW)", 1, out nint sd, out _))
            return;
        try
        {
            if (GetSecurityDescriptorSacl(sd, out bool saclPresent, out nint sacl, out _) && saclPresent)
            {
                _ = SetSecurityInfo(handle, SeKernelObject, LabelSecurityInformation, 0, 0, 0, sacl);
            }
        }
        finally
        {
            LocalFree(sd);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out nint securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorSacl(
        nint pSecurityDescriptor,
        out bool lpbSaclPresent,
        out nint pSacl,
        out bool lpbSaclDefaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetSecurityInfo(
        SafeHandle handle,
        int objectType,
        uint securityInfo,
        nint psidOwner,
        nint psidGroup,
        nint pDacl,
        nint pSacl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    public void Dispose()
    {
        _cts.Cancel();
        try { _acceptLoop?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        _cts.Dispose();
    }
}
