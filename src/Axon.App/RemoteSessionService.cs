using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// One paired phone's live WebSocket session. Text turns and voice turns both funnel into the SAME §12 turn
/// pipeline (CompanionManager.RunRemoteTurnAsync via the App-supplied marshalled delegate); replies return as
/// text + MP3 (the phone plays its own voice) + the turn's board HTML. Voice-in arrives EITHER as raw 16k
/// PCM16 binary frames (LAN WebSocket — the phone's worklet already resampled) OR as base64
/// {t:"voice_chunk",seq,b} text frames (the WebRTC DataChannel is text-only); both feed the SAME dedicated
/// ASR instance — inheriting the pre-Begin buffer and frame coalescer. Confirmations for gated tools render
/// as a card ON the phone (fail-closed: 120s silence = deny); the full-screen review tools (run_powershell,
/// delegate_build) are remote-denied by §12 policy. Board browsing: boards_list / board_get let the phone
/// list and re-render SAVED boards through the App-injected store seams (read-only recall — no BoardHost
/// runtime side effects on the desktop).
/// </summary>
public sealed class RemoteSessionService
{
    // PC-only tools: their confirmation must NEVER route to a phone (a phone-initiated turn could otherwise
    // trigger a high-consequence action confirmed on an unattended desktop). run_powershell + delegate_build
    // are full-screen review surfaces; the tier-4 UIA actuation tools synthesize real clicks/keystrokes on
    // the desktop (security review cond. 8 — the phone path must not reach computer-use).
    private static readonly string[] PcOnlyTools =
    {
        "run_powershell", "delegate_build",
        "ui_click", "ui_set_text", "ui_toggle", "ui_select", "ui_invoke_menu",
    };
    private const int ConfirmTimeoutMs = 120_000;

    /// <summary>
    /// Hard cap on a single reassembled TEXT message (256 KB). Binary audio is already capped by the
    /// VoiceChunkReassembler/VoiceFraming framing; this bounds the raw text-fragment reassembly path so an
    /// endless non-final WebSocket message from an authed peer cannot exhaust memory. Exposed for the regression test.
    /// </summary>
    internal const int MaxTextMessageBytes = 256 * 1024;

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
    private readonly VoiceChunkReassembler _voiceReassembler = new();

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

    // ── board browsing seams (App wires these to SqliteBoardStore; null ⇒ browsing off) ──

    /// <summary>Lists the saved boards, most recently updated first (only metadata goes on the wire).</summary>
    public Func<IReadOnlyList<BoardRecord>>? ListBoards { get; set; }

    /// <summary>Fetches one saved board by name (case-insensitive via the store); null ⇒ no such board.</summary>
    public Func<string, BoardRecord?>? GetBoard { get; set; }

    /// <summary>
    /// F4 phone→PC share seam (App wires this to open/copy the item). Invoked with (kind, value) ONLY after
    /// the kind allowlist, size cap, and rate limit all pass — the callback never sees a rejected payload.
    /// </summary>
    public Action<string, string>? PhoneShareReceived { get; set; }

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
                // DoS guard: a single TEXT message is reassembled across WebSocket fragments before EndOfMessage.
                // Without a cap, an (authenticated) peer streaming an endless non-final message would grow this
                // buffer unbounded and exhaust memory. Every legitimate frame (turn text, voice_chunk, board_action)
                // is far below this — board_action itself is hard-capped at 4 KB by BoardActionRouter. On overflow,
                // drop the message and reset the socket so the abusive stream cannot continue.
                if (textAssembly.Length > MaxTextMessageBytes)
                {
                    Logger.Log($"[Remote] text frame exceeded {MaxTextMessageBytes} bytes — dropping message + closing session");
                    _ = _audit("remote.frame.oversize_drop", _device.Name);
                    break;
                }
                if (!r.EndOfMessage)
                    continue;
                string json = Encoding.UTF8.GetString(textAssembly.ToArray());
                textAssembly.SetLength(0);

                // Voice-over-RTC fast path: PCM chunks are hot (~8/s while the mic is held) and ride the
                // text-only DataChannel as {t:"voice_chunk",seq,b:"<base64-PCM16>"} frames (the phone's
                // JSON.stringify puts "t" first, so the prefix check is exact). Parse with the dedicated
                // zero-reflection parser — the reflection Msg parser has no "b" field — and feed the SAME
                // ASR instance the LAN binary path feeds. LAN phones keep sending raw binary frames
                // (handled above), so this path never fires there.
                if (json.StartsWith("{\"t\":\"voice_chunk\"", StringComparison.Ordinal))
                {
                    if (_asr is { } voiceAsr &&
                        VoiceFraming.TryParseVoiceChunk(json, out int voiceSeq, out byte[] pcm) && pcm.Length > 0)
                    {
                        foreach (byte[] chunk in _voiceReassembler.TryAcceptChunk(voiceSeq, pcm))
                            await voiceAsr.SendAudioAsync(chunk);
                    }
                    continue;
                }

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

            // NOTE: "voice_chunk" is handled by the fast path in RunAsync (the phone's wire field is
            // "b", which the reflection Msg parser does not map — VoiceFraming.TryParseVoiceChunk is
            // the single wire-format authority). It never reaches this switch.

            case "voice_end":
                _ = FinishVoiceAsync(ct);
                break;

            case "voice_cancel":
                // Phone barge-in: abandon the current voice utterance and cancel any in-progress
                // outbound audio chunk stream so the phone doesn't receive a stale reply.
                _voiceReassembler.Abandon();
                (_ws as DataChannelWebSocket)?.CancelAudioSend();
                await TeardownAsrAsync();
                await SendAsync(RemoteProtocol.State("idle"), ct);
                break;

            case "boards_list":
                await SendBoardsListAsync(ct);
                break;

            case "board_get" when !string.IsNullOrWhiteSpace(msg.Id):
                await SendSavedBoardAsync(msg.Id!, ct);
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

            case "phone_share" when !string.IsNullOrWhiteSpace(msg.Kind) && msg.Text is not null:
                // F4: the phone's share box posted a text/url item — validate kind + size + rate before
                // it ever reaches the app-wired callback (see HandlePhoneShare for the full gate).
                HandlePhoneShare(msg.Kind!, msg.Text!);
                break;
        }
    }

    // ── F4: phone → PC share (the phone's share box) ────────────────────────

    /// <summary>
    /// Gates an incoming phone_share frame before it ever reaches <see cref="PhoneShareReceived"/>:
    /// (1) kind must be exactly "text" or "url" — anything else is dropped silently (an unknown kind is
    /// hostile/malformed input, not a session error, so the receive loop keeps running); (2) the value must
    /// fit within <see cref="PhoneShareLimits"/> for its kind — oversize is dropped and audited; (3) the
    /// per-DEVICE rolling-minute rate limit (<see cref="PhoneShareRateLimiter"/>) must have headroom —
    /// over-rate is dropped and audited. The phone is an AUTHENTICATED paired device but its payload is still
    /// DATA: this method never executes, parses, or interprets the value beyond the kind tag — url-vs-text
    /// handling (SanitizeOpenUrl / the PC clipboard) happens entirely in the App-wired callback.
    /// </summary>
    private void HandlePhoneShare(string kind, string value)
    {
        if (kind != "text" && kind != "url")
            return; // not on the allowlist — silently dropped, session keeps running

        int cap = kind == "url" ? PhoneShareLimits.MaxUrlBytes : PhoneShareLimits.MaxTextBytes;
        if (Encoding.UTF8.GetByteCount(value) > cap)
        {
            _ = _audit("remote.phone_share.oversize_drop", _device.Name);
            return;
        }

        if (!PhoneShareRateLimiter.TryConsume(_device))
        {
            _ = _audit("remote.phone_share.rate_limited", _device.Name);
            return;
        }

        // Lengths only — the payload content never hits the log.
        Logger.Log($"[Remote] phone_share received kind={kind} len={value.Length}");
        PhoneShareReceived?.Invoke(kind, value);
    }

    // ── F4: PC → phone item (send_to_phone) ──────────────────────────────────

    /// <summary>
    /// Pushes a send_to_phone item onto this session's tray. Returns false (never throws, never queues)
    /// when this session's socket isn't open — the honest "phone isn't connected" signal PhoneSendTool
    /// relays back to the model, exactly like <see cref="PushBoardData"/>'s liveness check.
    /// </summary>
    public bool PushPhoneItem(string kind, string value)
    {
        if (_ws.State != WebSocketState.Open)
            return false;
        _ = SendAsync(RemoteProtocol.PhoneItem(kind, value), CancellationToken.None);
        return true;
    }

    // ── board browsing (the phone's boards drawer) ──

    /// <summary>
    /// Replies to {t:"boards_list"} with {t:"boards", json:"[{name,title,updated},...]"} — metadata only;
    /// the html (potentially hundreds of KB per board) never rides the list frame.
    /// </summary>
    private async Task SendBoardsListAsync(CancellationToken ct)
    {
        if (ListBoards is null)
        {
            await SendAsync(RemoteProtocol.Error("Board browsing isn't available on this PC."), ct);
            return;
        }
        try
        {
            var items = ListBoards()
                .Select(b => new BoardListItem(b.Name, b.Title,
                    b.UpdatedUtc.ToString("o", CultureInfo.InvariantCulture)))
                .ToArray();
            string json = JsonSerializer.Serialize(items, BoardListJson);
            await SendAsync(new RemoteProtocol.Msg("boards", Json: json), ct);
        }
        catch (Exception ex)
        {
            Logger.Log($"[Remote] boards_list failed: {ex.Message}");
            await SendAsync(RemoteProtocol.Error("Couldn't read the saved boards."), ct);
        }
    }

    /// <summary>
    /// Replies to {t:"board_get", id:"&lt;name&gt;"} with the standard {t:"board", title, html} frame.
    /// Over RTC the transport (DataChannelWebSocket) splits it into board_chunk frames when it exceeds
    /// the DataChannel safe size — exactly as it does for turn-produced boards; on LAN the WebSocket
    /// carries it whole.
    /// </summary>
    private async Task SendSavedBoardAsync(string name, CancellationToken ct)
    {
        if (GetBoard is null)
        {
            await SendAsync(RemoteProtocol.Error("Board browsing isn't available on this PC."), ct);
            return;
        }
        BoardRecord? record = null;
        try { record = GetBoard(name); }
        catch (Exception ex) { Logger.Log($"[Remote] board_get '{name}' failed: {ex.Message}"); }
        if (record is null)
        {
            await SendAsync(RemoteProtocol.Error($"No saved board called '{name}'."), ct);
            return;
        }
        string html = BuildSavedBoardHtml(record);
        Logger.Log($"[Remote] board_get '{record.Name}' → {html.Length} chars");
        await SendAsync(RemoteProtocol.Board(record.Title, html), ct);
    }

    /// <summary>
    /// Rebuilds a saved board into the full self-contained page the phone's iframe renders.
    /// Spec boards re-render through CanvasTemplateSpec.BuildSpec (their stored html is a placeholder —
    /// SpecJson is authoritative); legacy html boards wrap through CanvasTemplate.Build, the same wrap
    /// the turn path uses. Mirrors ShowBoardTool's recall path but display-only: NO BoardHost runtime is
    /// registered for phone browsing, so recalled data is as-of-save and the desktop's live boards stay
    /// untouched.
    /// </summary>
    internal static string BuildSavedBoardHtml(BoardRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.SpecJson))
        {
            try
            {
                return CanvasTemplateSpec.BuildSpec(record.Title, record.SpecJson!, GetSpecMode(record.SpecJson!));
            }
            catch (Exception ex)
            {
                Logger.Log($"[Remote] spec rebuild failed for '{record.Name}' — falling back to stored html: {ex.Message}");
            }
        }
        return CanvasTemplate.Build(record.Title, record.Html);
    }

    /// <summary>Same mode probe as ShowBoardTool: "board" unless the spec says otherwise.</summary>
    private static string GetSpecMode(string specJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(specJson);
            return doc.RootElement.TryGetProperty("mode", out var m) ? m.GetString() ?? "board" : "board";
        }
        catch { return "board"; }
    }

    private sealed record BoardListItem(string Name, string Title, string Updated);
    private static readonly JsonSerializerOptions BoardListJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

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
        _voiceReassembler.Start();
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
        _voiceReassembler.End();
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

/// <summary>
/// F4 phone→PC share rate limiting, keyed by PAIRED-DEVICE IDENTITY rather than per-connection state.
/// Security-review fix: <see cref="RemoteServer"/> and <see cref="RtcSessionBridge"/> both construct a
/// FRESH <see cref="RemoteSessionService"/> for every new connection, so a per-session counter let an
/// authenticated phone reset its own budget just by dropping and reopening the WebSocket/DataChannel — cheap
/// on a LAN — enabling sustained clipboard-overwrite / canvas-navigation spam. This state deliberately
/// OUTLIVES any one session: a process-wide static map, shared across both transports, so a reconnect from
/// the SAME device never resets its window.
///
/// <para>Bounded: each device's own window self-prunes entries older than 60s on every check (same trailing-
/// window logic the old per-session queue used), and devices that haven't attempted a share in over an hour
/// are evicted opportunistically so long-running-process churn across many distinct pairings cannot grow the
/// outer map without bound.</para>
/// </summary>
internal static class PhoneShareRateLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StaleDeviceTtl = TimeSpan.FromHours(1);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Queue<DateTime>> Windows = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DateTime> LastSeen = new(StringComparer.Ordinal);

    /// <summary>
    /// The device identity a share window is keyed on: the STABLE per-phone <see cref="PairedDevice.DeviceId"/>
    /// when present, else the device NAME for legacy id-less entries (mirrors <c>RemotePairing.IsSamePhone</c>'s
    /// own fallback). Prefixed so an id-keyed and a name-keyed device can never collide on the same string.
    /// </summary>
    internal static string KeyFor(PairedDevice device) =>
        string.IsNullOrEmpty(device.DeviceId) ? "name:" + device.Name : "id:" + device.DeviceId;

    /// <summary>True when <paramref name="device"/> has headroom in its trailing 60s window; consumes one slot if so.</summary>
    internal static bool TryConsume(PairedDevice device)
    {
        string key = KeyFor(device);
        DateTime now = DateTime.UtcNow;
        lock (Gate)
        {
            EvictStaleDevices(now);
            if (!Windows.TryGetValue(key, out Queue<DateTime>? q))
            {
                q = new Queue<DateTime>();
                Windows[key] = q;
            }
            while (q.Count > 0 && now - q.Peek() > Window)
                q.Dequeue();
            LastSeen[key] = now;
            if (q.Count >= PhoneShareLimits.MaxSharesPerMinute)
                return false;
            q.Enqueue(now);
            return true;
        }
    }

    // Runs inside the same lock as every TryConsume call — no separate timer/thread needed to keep the map bounded.
    private static void EvictStaleDevices(DateTime now)
    {
        List<string>? stale = null;
        foreach (KeyValuePair<string, DateTime> entry in LastSeen)
            if (now - entry.Value > StaleDeviceTtl)
                (stale ??= new List<string>()).Add(entry.Key);
        if (stale is null) return;
        foreach (string key in stale)
        {
            Windows.Remove(key);
            LastSeen.Remove(key);
        }
    }
}
