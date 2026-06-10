using System.Net.WebSockets;
using System.Text;
using Axon.Core;

namespace Axon;

/// <summary>
/// One paired phone's live WebSocket session. Text turns and voice turns both funnel into the SAME §12 turn
/// pipeline (CompanionManager.RunRemoteTurnAsync via the App-supplied marshalled delegate); replies return as
/// text + MP3 (the phone plays its own voice) + the turn's board HTML. Voice-in arrives as raw 16k PCM16
/// binary frames (the phone's worklet already resampled) and feeds a dedicated ASR instance — inheriting the
/// pre-Begin buffer and frame coalescer. Confirmations for gated tools render as a card ON the phone
/// (fail-closed: 120s silence = deny); the full-screen review tools (run_powershell, delegate_build) are
/// remote-denied by §12 policy.
/// </summary>
public sealed class RemoteSessionService
{
    private static readonly string[] PcOnlyTools = { "run_powershell", "delegate_build" };
    private const int ConfirmTimeoutMs = 120_000;

    private readonly WebSocket _ws;
    private readonly PairedDevice _device;
    private readonly Func<string, Task<CompanionManager.RemoteTurnResult?>> _runTurn;
    private readonly Func<string, Task<RemoteAudio>> _synthesize;
    private readonly Func<ISttProvider> _sttFactory;
    private readonly Func<string, string, Task> _audit;
    private readonly Action<string, string, string>? _storeSub; // (endpoint, p256dh, auth) for THIS device
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private volatile bool _turnInFlight;
    private ISttProvider? _asr;
    private TaskCompletionSource<string>? _finalTcs;
    private readonly List<string> _finals = new();

    // Pending phone confirmation: id → the gate's tcs.
    private readonly object _confirmGate = new();
    private (string Id, TaskCompletionSource<bool> Tcs)? _pendingConfirm;

    public RemoteSessionService(
        WebSocket ws, PairedDevice device,
        Func<string, Task<CompanionManager.RemoteTurnResult?>> runTurn,
        Func<string, Task<RemoteAudio>> synthesize,
        Func<ISttProvider> sttFactory,
        Func<string, string, Task> audit,
        Action<string, string, string>? storeSub = null)
    {
        _ws = ws;
        _device = device;
        _runTurn = runTurn;
        _synthesize = synthesize;
        _sttFactory = sttFactory;
        _audit = audit;
        _storeSub = storeSub;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await SendAsync(RemoteProtocol.State("idle"), ct);
        var buffer = new byte[32 * 1024];
        var textAssembly = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                WebSocketReceiveResult r = await _ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                    break;

                if (r.MessageType == WebSocketMessageType.Binary)
                {
                    // Raw 16k PCM16 mic audio — straight into the dedicated ASR (its coalescer handles framing).
                    if (_asr is { } asr)
                        await asr.SendAudioAsync(buffer.AsSpan(0, r.Count).ToArray());
                    continue;
                }

                textAssembly.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage)
                    continue;
                string json = Encoding.UTF8.GetString(textAssembly.ToArray());
                textAssembly.SetLength(0);
                if (RemoteProtocol.Parse(json) is { } msg)
                    await HandleAsync(msg, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { /* phone went away — normal */ }
        finally
        {
            await TeardownAsrAsync();
            // A confirmation stranded by a dropped connection MUST fail closed.
            lock (_confirmGate)
            {
                _pendingConfirm?.Tcs.TrySetResult(false);
                _pendingConfirm = null;
            }
        }
    }

    private async Task HandleAsync(RemoteProtocol.Msg msg, CancellationToken ct)
    {
        switch (msg.T)
        {
            case "ping":
                await SendAsync(RemoteProtocol.Pong(), ct);
                break;

            case "text" when !string.IsNullOrWhiteSpace(msg.Text):
                _ = RunTurnAndReplyAsync(msg.Text!, ct); // serialized inside; don't block the receive loop
                break;

            case "voice_start":
                await StartVoiceAsync(ct);
                break;

            case "voice_end":
                _ = FinishVoiceAsync(ct);
                break;

            case "push_sub" when !string.IsNullOrWhiteSpace(msg.Endpoint):
                // The phone enabled notifications — bind its push subscription to THIS authenticated device.
                Logger.Log($"[Remote] push_sub received from {_device.Name}");
                _storeSub?.Invoke(msg.Endpoint!, msg.P256dh ?? "", msg.Auth ?? "");
                await SendAsync(RemoteProtocol.PushOk(), ct); // tell the phone its subscription is live
                break;

            case "confirm" when msg.Id is not null:
                lock (_confirmGate)
                {
                    if (_pendingConfirm is { } p && p.Id == msg.Id)
                    {
                        p.Tcs.TrySetResult(msg.Approved == true);
                        _pendingConfirm = null;
                    }
                }
                break;

            case "board_action" when !string.IsNullOrWhiteSpace(msg.Json):
                // Phone's board iframe posted an action — route it through the shared router.
                HandleBoardAction(msg.Json!);
                break;
        }
    }

    /// <summary>
    /// Invoked by the app to forward a board data update to THIS phone session.
    /// The payload is a pre-serialised JSON string sent verbatim (no re-encoding).
    /// </summary>
    public void PushBoardData(string boardDataFrameJson)
    {
        if (_ws.State != WebSocketState.Open) return;
        _ = SendRawAsync(boardDataFrameJson, CancellationToken.None);
    }

    private async Task SendRawAsync(string json, CancellationToken ct)
    {
        if (_ws.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _sendGate.WaitAsync(ct);
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch (WebSocketException) { /* phone went away */ }
        finally { _sendGate.Release(); }
    }

    private void HandleBoardAction(string actionJson)
    {
        // Validate shape and route via the shared pure router.
        // 'open' on the phone path: send the URL back as a link message (safest, no navigation).
        var action = BoardActionRouter.Parse(actionJson);
        if (action is null) return;

        Logger.Log($"[Remote] board_action route={action.Route}");
        _boardActionHandler?.Invoke(action);
    }

    /// <summary>
    /// Optional callback wired by the app to handle board actions arriving from the phone.
    /// (boardId, action) — the boardId is resolved from the current board state by the caller.
    /// </summary>
    internal Action<BoardAction>? _boardActionHandler;

    // ── turns ──

    private async Task RunTurnAndReplyAsync(string text, CancellationToken ct)
    {
        if (_turnInFlight)
        {
            await SendAsync(RemoteProtocol.Busy(), ct);
            return;
        }
        _turnInFlight = true;
        try
        {
            await SendAsync(RemoteProtocol.State("processing"), ct);
            CompanionManager.RemoteTurnResult? result = await _runTurn(text);
            if (result is null)
            {
                await SendAsync(RemoteProtocol.Busy(), ct);
                return;
            }

            await SendAsync(RemoteProtocol.Reply(result.Reply), ct);
            if (result.Board is { } board)
                await SendAsync(RemoteProtocol.Board(board.Title, CanvasTemplate.Build(board.Title, board.Html)), ct);

            // Voice the reply for the phone via the SAME fallback chain the desk uses (ElevenLabs MP3 when it's
            // the healthy primary, else the FREE local voice as WAV). Skip silently if no audio came back — the
            // text reply already landed, so the phone is never silently voiceless.
            try
            {
                RemoteAudio audio = await _synthesize(result.Reply);
                if (audio.Bytes.Length > 0)
                    await SendAsync(RemoteProtocol.Audio(audio.Bytes, audio.Mime), ct);
            }
            catch (Exception ex) { Logger.Log($"[Remote] reply synth failed (text already sent): {ex.Message}"); }
        }
        finally
        {
            _turnInFlight = false;
            await SendAsync(RemoteProtocol.State("idle"), ct);
        }
    }

    /// <summary>
    /// Pushes a one-line "what Axon is doing now" to the phone DURING a turn (glass box). Fire-and-forget and
    /// best-effort — an activity hiccup must never affect the turn. No-op when the socket is closed.
    /// </summary>
    public void PushActivity(string text)
    {
        if (_ws.State != WebSocketState.Open) return;
        _ = SendAsync(RemoteProtocol.Activity(text), CancellationToken.None);
    }

    // ── voice-in ──

    private async Task StartVoiceAsync(CancellationToken ct)
    {
        if (_asr is not null || _turnInFlight)
            return;
        lock (_finals) _finals.Clear();
        _finalTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asr = _sttFactory();
        asr.InterimTranscriptReceived += t => { if (!string.IsNullOrWhiteSpace(t)) _ = SendAsync(RemoteProtocol.Interim(t), CancellationToken.None); };
        asr.FinalTranscriptReceived += t =>
        {
            if (!string.IsNullOrWhiteSpace(t))
                lock (_finals) _finals.Add(t.Trim());
            _finalTcs?.TrySetResult(t);
        };
        asr.ReceiveLoopEnded += () => _finalTcs?.TrySetResult("");
        try
        {
            await asr.ConnectAsync(ct);
            _asr = asr;
            await SendAsync(RemoteProtocol.State("listening"), ct);
        }
        catch (Exception ex)
        {
            Logger.Error($"[Remote] voice session failed to start: {ex.Message}");
            await SendAsync(RemoteProtocol.Error("Couldn't start listening — check the PC."), ct);
        }
    }

    private async Task FinishVoiceAsync(CancellationToken ct)
    {
        if (_asr is null)
            return;
        try
        {
            try { await _asr.FinalizeAsync(ct); } catch { }
            if (_finalTcs is { } tcs)
                await Task.WhenAny(tcs.Task, Task.Delay(2500, ct));
        }
        finally
        {
            await TeardownAsrAsync();
        }
        string transcript;
        lock (_finals) transcript = string.Join(" ", _finals).Trim();
        if (transcript.Length == 0)
        {
            await SendAsync(RemoteProtocol.State("idle"), ct);
            return;
        }
        await SendAsync(RemoteProtocol.Interim(transcript), ct); // settle the phone's caption on the final text
        await RunTurnAndReplyAsync(transcript, ct);
    }

    private async Task TeardownAsrAsync()
    {
        var asr = _asr;
        _asr = null;
        _finalTcs = null;
        if (asr is IAsyncDisposable iad) { try { await iad.DisposeAsync(); } catch { } }
        else if (asr is IDisposable d) { try { d.Dispose(); } catch { } }
    }

    // ── confirmations on the phone ──

    /// <summary>Routes a §12 confirmation to this phone when ITS turn triggered it. Fail-closed everywhere.</summary>
    public bool TryRouteConfirmation(ConfirmationRequest req, TaskCompletionSource<bool> tcs)
    {
        if (!_turnInFlight || _ws.State != WebSocketState.Open)
            return false;

        // The full-screen review tools stay PC-only: deny remotely (the model explains in its reply).
        if (PcOnlyTools.Contains(req.ToolName, StringComparer.OrdinalIgnoreCase))
        {
            _ = _audit("remote.confirm.pc_only_denied", req.ToolName);
            tcs.TrySetResult(false);
            return true;
        }

        string id = Guid.NewGuid().ToString("N")[..8];
        lock (_confirmGate)
        {
            // One pending confirm at a time (turns are serialized; a second is a logic error — fail closed).
            if (_pendingConfirm is not null)
            {
                tcs.TrySetResult(false);
                return true;
            }
            _pendingConfirm = (id, tcs);
        }
        _ = SendAsync(RemoteProtocol.ConfirmReq(id, req.Title, req.Detail, req.ToolName, req.ArgsPreview), CancellationToken.None);
        _ = Task.Delay(ConfirmTimeoutMs).ContinueWith(_ =>
        {
            lock (_confirmGate)
            {
                if (_pendingConfirm is { } p && p.Id == id)
                {
                    p.Tcs.TrySetResult(false); // silence = no
                    _pendingConfirm = null;
                    _ = _audit("remote.confirm.timeout_denied", req.ToolName);
                }
            }
        }, TaskScheduler.Default);
        _ = _audit("remote.confirm.routed", req.ToolName);
        return true;
    }

    // ── transport ──

    private async Task SendAsync(RemoteProtocol.Msg msg, CancellationToken ct)
    {
        if (_ws.State != WebSocketState.Open)
            return;
        byte[] bytes = Encoding.UTF8.GetBytes(RemoteProtocol.Serialize(msg));
        await _sendGate.WaitAsync(ct);
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch (WebSocketException) { /* phone went away */ }
        finally
        {
            _sendGate.Release();
        }
    }
}
