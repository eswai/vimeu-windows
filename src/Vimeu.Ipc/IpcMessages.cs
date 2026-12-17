using System.Security.Principal;

namespace Vimeu.Ipc;

public static class VimeuPipeNames
{
    public static string GetCommandPipeName()
    {
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity id = WindowsIdentity.GetCurrent();
            string sid = id.User?.Value ?? Environment.UserName;
            return $"VimeuIme_{sid}";
        }
        return $"VimeuIme_{Environment.UserName}";
    }
}

public enum IpcRequestKind : byte
{
    Ping = 1,
    TestKeyDown = 2,
    KeyDown = 3,
    ConfirmReconvert = 4,
    CancelReconvert = 5,
    EndSession = 6,
    FocusLost = 7,
    SetOpen = 8,
    OpenAdjustment = 9,
    CloseSession = 10,
    SubscribeAsync = 11,
}

public enum IpcResponseKind : byte
{
    Pong = 1,
    TestKeyResult = 2,
    SessionUpdate = 3,
    Ack = 4,
    Error = 255,
}

public static class IpcModifierFlags
{
    public const byte KeyMask = 0x0F;
    /// <summary>
    /// Set on <see cref="IpcRequest.Modifiers"/> by updated TSF clients to indicate
    /// <see cref="IpcRequest.Flag"/> carries the client thread's authoritative IME Open/Close state.
    /// </summary>
    public const byte HasOpenState = 0x80;
}

public readonly record struct IpcRequest(
    ulong RequestId,
    IpcRequestKind Kind,
    ulong SessionId = 0,
    ushort VirtualKey = 0,
    char? Character = null,
    byte Modifiers = 0,
    bool Flag = false,
    string? Text = null);

public sealed record IpcCandidatePage(
    string[] Items,
    int SelectedInPage,
    int PageIndex,
    int TotalPages,
    int TotalCandidates);

public sealed record IpcResponse(
    ulong RequestId,
    IpcResponseKind Kind,
    ulong SessionId = 0,
    ulong Generation = 0,
    bool Handled = false,
    string? CommitText = null,
    string? ComposingText = null,
    bool ClearComposition = false,
    bool HideCandidates = false,
    IpcCandidatePage? Candidates = null,
    bool? OpenStateChanged = null,
    string? PendingReconvertExpectedText = null,
    int HostProcessId = 0,
    string? ErrorMessage = null);
