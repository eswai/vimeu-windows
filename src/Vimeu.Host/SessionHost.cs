using System.Collections.Concurrent;
using System.Diagnostics;
using Vimeu.Engine;
using Vimeu.Input;
using Vimeu.Ipc;

namespace Vimeu.Host;

/// <summary>
/// Manages per-client <see cref="ImeSession"/> instances, debounced background live conversion,
/// auto-commit timers, and async push notifications to subscribed TSF clients.
/// </summary>
public sealed class SessionHost : IDisposable
{
    private sealed class ClientEntry : IDisposable
    {
        public readonly Lock Gate = new();
        public readonly ImeSession Session;
        public CancellationTokenSource? ConversionCts;
        public CancellationTokenSource? AutoCommitCts;
        public Action<IpcResponse>? AsyncPush;

        public ClientEntry(ImeSession session) => Session = session;

        public void CancelTimers()
        {
            ConversionCts?.Cancel();
            ConversionCts?.Dispose();
            ConversionCts = null;

            AutoCommitCts?.Cancel();
            AutoCommitCts?.Dispose();
            AutoCommitCts = null;
        }

        public void Dispose() => CancelTimers();
    }

    private readonly HostEngine _engine;
    private readonly Action<string?> _openAdjustmentWindow;
    private readonly ConcurrentDictionary<ulong, ClientEntry> _sessions = new();
    private readonly int _hostPid = Environment.ProcessId;

    public event Action<bool>? OpenStateChanged;

    public SessionHost(HostEngine engine, Action<string?> openAdjustmentWindow)
    {
        _engine = engine;
        _openAdjustmentWindow = openAdjustmentWindow;
    }

    public void RegisterAsyncPush(ulong sessionId, Action<IpcResponse>? pushCallback, bool? initialIsOpen = null)
    {
        ClientEntry entry = GetOrCreate(sessionId);
        bool notifyChange = false;
        lock (entry.Gate)
        {
            entry.AsyncPush = pushCallback;
            if (initialIsOpen is bool isOpen && entry.Session.IsOpen != isOpen)
            {
                entry.Session.SetOpen(isOpen);
                notifyChange = true;
            }
        }
        if (notifyChange && initialIsOpen is bool changedOpen)
            OpenStateChanged?.Invoke(changedOpen);
    }

    public IpcResponse HandleRequest(IpcRequest req)
    {
        switch (req.Kind)
        {
            case IpcRequestKind.Ping:
                return new IpcResponse(req.RequestId, IpcResponseKind.Pong, HostProcessId: _hostPid);

            case IpcRequestKind.CloseSession:
                if (_sessions.TryRemove(req.SessionId, out ClientEntry? removed))
                    removed.Dispose();
                return new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, HostProcessId: _hostPid);

            case IpcRequestKind.OpenAdjustment:
            {
                string? seed = !string.IsNullOrEmpty(req.Text) ? req.Text : null;
                if (seed is null && _sessions.TryGetValue(req.SessionId, out ClientEntry? existing))
                {
                    lock (existing.Gate) seed = existing.Session.ActiveReading;
                }
                _openAdjustmentWindow(seed);
                return new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, Handled: true, HostProcessId: _hostPid);
            }
        }

        ClientEntry entry = GetOrCreate(req.SessionId);
        bool? syncedOpenNotification = null;
        IpcResponse response;
        lock (entry.Gate)
        {
            switch (req.Kind)
            {
                case IpcRequestKind.TestKeyDown:
                {
                    if ((req.Modifiers & IpcModifierFlags.HasOpenState) != 0 && entry.Session.IsOpen != req.Flag)
                    {
                        entry.Session.SetOpen(req.Flag);
                        syncedOpenNotification = req.Flag;
                    }
                    var mods = (KeyModifiers)(req.Modifiers & IpcModifierFlags.KeyMask);
                    bool willHandle = entry.Session.WillHandleKey(new ImeKeyEvent(req.VirtualKey, req.Character, mods));
                    response = new IpcResponse(req.RequestId, IpcResponseKind.TestKeyResult, req.SessionId, entry.Session.Generation, Handled: willHandle, HostProcessId: _hostPid);
                    break;
                }

                case IpcRequestKind.KeyDown:
                {
                    if ((req.Modifiers & IpcModifierFlags.HasOpenState) != 0 && entry.Session.IsOpen != req.Flag)
                    {
                        entry.Session.SetOpen(req.Flag);
                        syncedOpenNotification = req.Flag;
                    }
                    var mods = (KeyModifiers)(req.Modifiers & IpcModifierFlags.KeyMask);
                    SessionAction action = entry.Session.HandleKeyDown(new ImeKeyEvent(req.VirtualKey, req.Character, mods));
                    response = ApplyAndBuildResponse(req.RequestId, req.SessionId, entry, action);
                    break;
                }

                case IpcRequestKind.ConfirmReconvert:
                {
                    SessionAction action = entry.Session.ConfirmReconvert();
                    response = ApplyAndBuildResponse(req.RequestId, req.SessionId, entry, action);
                    break;
                }

                case IpcRequestKind.CancelReconvert:
                    entry.Session.CancelReconvert();
                    response = new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, entry.Session.Generation, HostProcessId: _hostPid);
                    break;

                case IpcRequestKind.EndSession:
                {
                    SessionAction action = entry.Session.EndSession(commit: req.Flag);
                    response = ApplyAndBuildResponse(req.RequestId, req.SessionId, entry, action);
                    break;
                }

                case IpcRequestKind.FocusLost:
                    entry.CancelTimers();
                    entry.Session.OnFocusLostOrExternalTerminate();
                    response = new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, entry.Session.Generation, HideCandidates: true, HostProcessId: _hostPid);
                    break;

                case IpcRequestKind.SetOpen:
                    entry.Session.SetOpen(req.Flag);
                    syncedOpenNotification = req.Flag;
                    response = new IpcResponse(req.RequestId, IpcResponseKind.Ack, req.SessionId, entry.Session.Generation, HostProcessId: _hostPid);
                    break;

                default:
                    response = new IpcResponse(req.RequestId, IpcResponseKind.Error, req.SessionId, ErrorMessage: $"Unknown request kind {req.Kind}");
                    break;
            }
        }

        if (syncedOpenNotification is bool openNotify && response.OpenStateChanged is null)
            OpenStateChanged?.Invoke(openNotify);
        return response;
    }

    private IpcResponse ApplyAndBuildResponse(ulong requestId, ulong sessionId, ClientEntry entry, SessionAction action)
    {
        if (action.CancelPendingTimers)
            entry.CancelTimers();

        if (action.OpenAdjustmentReading is not null)
            _openAdjustmentWindow(action.OpenAdjustmentReading.Length > 0 ? action.OpenAdjustmentReading : null);

        if (action.OpenStateChanged is bool openState)
            OpenStateChanged?.Invoke(openState);

        if (action.ScheduleConversion is AsyncConversionRequest convReq)
            ScheduleConversionLocked(sessionId, entry, convReq);

        if (action.ScheduleAutoCommit is AutoCommitRequest autoReq)
            ScheduleAutoCommitLocked(sessionId, entry, autoReq);

        return ToIpcResponse(requestId, sessionId, entry.Session.Generation, action);
    }

    private void ScheduleConversionLocked(ulong sessionId, ClientEntry entry, AsyncConversionRequest req)
    {
        entry.ConversionCts?.Cancel();
        entry.ConversionCts?.Dispose();
        var cts = new CancellationTokenSource();
        entry.ConversionCts = cts;
        CancellationToken ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (req.DelayMilliseconds > 0)
                    await Task.Delay(req.DelayMilliseconds, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                List<Candidate> candidates = _engine.ConvertNow(req.Reading, limit: 1, req.PreviousRightId);
                if (ct.IsCancellationRequested) return;

                IpcResponse? push = null;
                Action<IpcResponse>? callback = null;
                lock (entry.Gate)
                {
                    if (ct.IsCancellationRequested) return;
                    SessionAction result = entry.Session.HandleAsyncConversionResult(req.Generation, req.Reading, candidates);
                    if (result.Handled)
                    {
                        push = ApplyAndBuildResponse(0, sessionId, entry, result);
                        callback = entry.AsyncPush;
                    }
                }
                if (push is not null && callback is not null)
                    callback(push);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Vimeu async conversion error: {ex}");
            }
        }, ct);
    }

    private void ScheduleAutoCommitLocked(ulong sessionId, ClientEntry entry, AutoCommitRequest req)
    {
        entry.AutoCommitCts?.Cancel();
        entry.AutoCommitCts?.Dispose();
        var cts = new CancellationTokenSource();
        entry.AutoCommitCts = cts;
        CancellationToken ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(req.DelayMilliseconds, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                IpcResponse? push = null;
                Action<IpcResponse>? callback = null;
                lock (entry.Gate)
                {
                    if (ct.IsCancellationRequested) return;
                    SessionAction result = entry.Session.HandleAutoCommitTimer(req.Generation, req.Reading);
                    if (result.Handled)
                    {
                        push = ApplyAndBuildResponse(0, sessionId, entry, result);
                        callback = entry.AsyncPush;
                    }
                }
                if (push is not null && callback is not null)
                    callback(push);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Vimeu auto-commit error: {ex}");
            }
        }, ct);
    }

    private ClientEntry GetOrCreate(ulong sessionId) =>
        _sessions.GetOrAdd(sessionId, _ => new ClientEntry(new ImeSession(
            convertNow: (r, lim, prev) => _engine.ConvertNow(r, lim, prev),
            getBoundaryRules: () => _engine.BoundaryRules,
            getSettings: () => _engine.Settings,
            onRecordLastReading: r => _engine.RecordLastReading(r))));

    private IpcResponse ToIpcResponse(ulong requestId, ulong sessionId, ulong generation, SessionAction action)
    {
        IpcCandidatePage? page = action.Candidates is CandidatePage cp
            ? new IpcCandidatePage([.. cp.Items], cp.SelectedInPage, cp.PageIndex, cp.TotalPages, cp.TotalCandidates)
            : null;

        return new IpcResponse(
            RequestId: requestId,
            Kind: IpcResponseKind.SessionUpdate,
            SessionId: sessionId,
            Generation: generation,
            Handled: action.Handled,
            CommitText: action.CommitText,
            ComposingText: action.ComposingText,
            ClearComposition: action.ClearComposition,
            HideCandidates: action.HideCandidates,
            Candidates: page,
            OpenStateChanged: action.OpenStateChanged,
            PendingReconvertExpectedText: action.PendingReconvertExpectedText,
            HostProcessId: _hostPid);
    }

    public void Dispose()
    {
        foreach (ClientEntry entry in _sessions.Values)
            entry.Dispose();
        _sessions.Clear();
    }
}
