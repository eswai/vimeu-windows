using Vimeu.Ipc;
using Xunit;

namespace Vimeu.Ipc.Tests;

public sealed class IpcCodecTests
{
    [Fact]
    public void RequestRoundTripsOverStream()
    {
        var original = new IpcRequest(
            RequestId: 42,
            Kind: IpcRequestKind.KeyDown,
            SessionId: 99,
            VirtualKey: 0x20,
            Character: ' ',
            Modifiers: 1,
            Flag: true,
            Text: "きょう");

        using var ms = new MemoryStream();
        IpcCodec.WriteFrame(ms, IpcCodec.EncodeRequest(original));
        ms.Position = 0;

        byte[]? frame = IpcCodec.ReadFrame(ms);
        Assert.NotNull(frame);
        IpcRequest decoded = IpcCodec.DecodeRequest(frame);
        Assert.Equal(original, decoded);
    }

    [Fact]
    public void ResponseWithCandidatesRoundTripsOverStream()
    {
        var original = new IpcResponse(
            RequestId: 7,
            Kind: IpcResponseKind.SessionUpdate,
            SessionId: 12,
            Generation: 5,
            Handled: true,
            CommitText: "今日",
            ComposingText: "天気",
            ClearComposition: false,
            HideCandidates: false,
            Candidates: new IpcCandidatePage(["天気", "転機"], 1, 0, 1, 2),
            OpenStateChanged: true,
            PendingReconvertExpectedText: null,
            HostProcessId: 12345,
            ErrorMessage: null);

        using var ms = new MemoryStream();
        IpcCodec.WriteFrame(ms, IpcCodec.EncodeResponse(original));
        ms.Position = 0;

        byte[]? frame = IpcCodec.ReadFrame(ms);
        Assert.NotNull(frame);
        IpcResponse decoded = IpcCodec.DecodeResponse(frame);

        Assert.Equal(original.RequestId, decoded.RequestId);
        Assert.Equal(original.Kind, decoded.Kind);
        Assert.Equal(original.SessionId, decoded.SessionId);
        Assert.Equal(original.Generation, decoded.Generation);
        Assert.Equal(original.Handled, decoded.Handled);
        Assert.Equal(original.CommitText, decoded.CommitText);
        Assert.Equal(original.ComposingText, decoded.ComposingText);
        Assert.Equal(original.OpenStateChanged, decoded.OpenStateChanged);
        Assert.Equal(original.HostProcessId, decoded.HostProcessId);
        Assert.NotNull(decoded.Candidates);
        Assert.Equal(original.Candidates!.Items, decoded.Candidates!.Items);
        Assert.Equal(original.Candidates.SelectedInPage, decoded.Candidates.SelectedInPage);
    }
}
