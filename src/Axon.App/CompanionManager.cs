using System.Text.Json;
using Axon.Core;
using Axon.FastPath;
using Axon.Perception;
using Axon.Reasoning;

namespace Axon;

/// <summary>
/// Orchestrates the full voice interaction loop:
/// hotkey press → audio capture → transcription → Claude → overlay + TTS
/// </summary>
public class CompanionManager : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly IAudioCapture _audio;
    private readonly ITtsProvider _tts;
    private readonly ElevenLabsStreamingService _streamingTts; // EXPERIMENTAL low-latency path (EnableStreamingTts) — concrete, not abstracted
    private readonly IReasoningOrchestrator _orchestrator;
    private readonly Func<ISttProvider> _sttFactory; // builds a per-session STT client (real AssemblyAI by default)

    /// <summary>
    /// The FREE, offline local STT service (sherpa-onnx Parakeet). When <see cref="AppSettings.SttProvider"/>
    /// is "local" AND the model is installed, push-to-talk uses this instead of AssemblyAI. Assigned by App
    /// when the model is present or when first-run triggers the download. Null = local STT not wired.
    /// </summary>
    public Axon.Perception.LocalSttService? LocalStt { get; set; }

    // True when a local STT session is currently buffering (key is held on the local path).
    private bool _localSttActive;

    // ── STT idle-unload (Task 2) ─────────────────────────────────────────────────────────────────
    // Track the last moment any listening activity started or a decode succeeded, so a periodic
    // check can unload the ~1 GB recognizer after it has sat idle for SttIdleUnloadMinutes.
    private DateTime _lastVoiceUseUtc = DateTime.UtcNow; // initialise to now so the first poll never fires early
    private System.Windows.Threading.DispatcherTimer? _idleUnloadTimer;

    // ── LOCAL STT energy endpointing (Bug 1) ────────────────────────────────────────────────────────────
    // Observed on the capture thread (the PowerLevelChanged handler — NEVER blocks; see the deadlock lesson),
    // read by the wake/follow-up monitor loop. A wake/follow-up session on the local path has no ASR turn
    // events, so we end the utterance on mic energy: speech = a few consecutive above-floor chunks, end =
    // sustained silence after speech. Interlocked/Volatile because writer (capture thread) ≠ reader (UI loop).
    private long _lastSpeechTicks;        // TickCount64 of the last above-floor chunk (0 = none yet)
    private int _speechRunChunks;         // consecutive above-floor chunks (debounces a single spurious spike)
    private volatile bool _speechDetected; // true once a sustained speech run is observed this session

    /// <summary>Chunks above the floor needed before we trust "speech" (one spike at ~50/s is ~20ms — too short).</summary>
    private const int SpeechConfirmChunks = 3;

    /// <summary>Resets the energy-endpointing observers at the start of every listening session.</summary>
    private void ResetEnergyEndpointing()
    {
        System.Threading.Volatile.Write(ref _lastSpeechTicks, 0);
        _speechRunChunks = 0;
        _speechDetected = false;
    }

    /// <summary>
    /// The FREE, offline backup voice (sherpa-onnx Piper — assigned by App when EnableLocalTtsFallback; null =
    /// off). Speaks whenever ElevenLabs can't: as the last link of the per-turn fallback chain, and DIRECTLY
    /// (skipping the dead WS/HTTP attempts) while the quota backoff below is active. Null-safe like Earcons.
    /// </summary>
    public ITtsProvider? LocalTts { get; set; }

    /// <summary>
    /// PHONE reply-audio synthesizer (ElevenLabs MP3 bytes): a dedicated stateless ElevenLabs HTTP synth wired by
    /// App for the phone companion, kept SEPARATE from the desk <see cref="_tts"/> player. Null until wired. Used
    /// ONLY when ElevenLabs is the healthy primary; otherwise the phone is voiced by the free local WAV seam.
    /// </summary>
    public Func<string, CancellationToken, Task<byte[]>>? RemoteElevenLabsSynth { get; set; }

    /// <summary>
    /// PHONE glass-box: a friendly one-line "what Axon is doing now" pushed to the paired phone DURING a remote
    /// turn (the desk island narrates tool activity; the phone showed nothing between send and reply). App wires
    /// this to the active remote session's WebSocket. Null until wired. Each string is a human label (already
    /// mapped from the tool name) or "" to clear back to the generic processing state.
    /// </summary>
    public Action<string>? RemoteActivity { get; set; }

    // After an ElevenLabs out-of-credits error, don't re-try it every turn (each retry costs the 6s first-audio
    // watchdog + a doomed 401 round-trip): back it off and let the local voice answer instantly. Re-probes
    // automatically when the window lapses (credits may have reset/been topped up).
    private static readonly TimeSpan ElevenLabsQuotaBackoff = TimeSpan.FromMinutes(10);
    private DateTime _elevenLabsBackoffUntil; // UTC

    // True from the moment a turn's reply is surfaced (ReplyReady) until the turn settles back to Idle.
    // The hotkey treats Processing+delivering as barge-in-able: with TTS down, PlaybackStarting never fires,
    // so the state never reaches Speaking even though the island is visibly showing the reply.
    private volatile bool _replyDelivering;

    /// <summary>PURE: does a TTS failure message indicate the ElevenLabs quota is exhausted?</summary>
    internal static bool IsTtsQuotaError(string message) =>
        !string.IsNullOrEmpty(message) && message.Contains("quota", StringComparison.OrdinalIgnoreCase);

    private ISttProvider? _assemblyAI;
    private CancellationTokenSource? _sessionCts;
    // Cancels an in-flight reminder announcement (its own token, separate from the voice-loop _sessionCts) so a
    // hotkey press during a spoken reminder barges in cleanly.
    private CancellationTokenSource? _reminderSpeechCts;
    // SPEAK-GATE: serializes ALL unattended announce paths (reminders, timers, build-done, the daily briefing)
    // through ONE writer so two near-simultaneous background triggers can never both pass their State==Idle
    // check and speak concurrently through the shared player/CTS fields (Bug: six announce sources, one engine).
    private readonly SemaphoreSlim _announceGate = new(1, 1);
    // Single TCS created at key-press time, resolved by FinalTranscriptReceived.
    // Using one TCS for the full lifetime of a session eliminates the race condition
    // where end_of_turn fires between our null-check and TCS subscription.
    private TaskCompletionSource<string>? _transcriptTcs;

    // All finalized AssemblyAI turn utterances for the current hold, joined at release so a
    // multi-turn hold (e.g. stray noise on key-down + the real sentence) is captured whole,
    // not just whichever turn finalized first. _lastTurnTicks tracks the last FINALIZED turn;
    // _lastInterimTicks tracks the last INTERIM. When _lastInterimTicks > _lastTurnTicks the user
    // is still mid-sentence (un-finalized speech) — the release path must wait for the
    // force-endpoint to flush that final turn, or the last sentence is dropped (the cutoff bug).
    private readonly List<string> _turns = new();
    private long _lastTurnTicks;
    private long _lastInterimTicks;

    public event Action<AppState, long>? StateChanged;
    /// <summary>
    /// Fires with an absolute physical-pixel target (x, y) + label so the overlay dot flies to it. Raised by
    /// the tier-5 vision act tools' show-target callback (during the §12 confirm step, BEFORE the dialog) via
    /// <see cref="RaisePoint"/>; MainWindow marshals it to <c>OverlayWindow.ShowTargetAt</c>.
    /// </summary>
    public event Action<double, double, string>? PointReceived;
    public event Action<float>? AudioLevelChanged;
    /// <summary>Fires with a short message when a pipeline stage fails silently.</summary>
    public event Action<string>? FeedbackReceived;
    /// <summary>Fires the instant a final transcript arrives — triggers the spinner pulse.</summary>
    public event System.Action? TranscriptConfirmed;
    /// <summary>
    /// Fires with the final spoken reply text the instant it is produced (BEFORE TTS playback), so a UI
    /// surface (the island) can show re-readable text independent of whether/when TTS speaks it.
    /// </summary>
    public event Action<string>? ReplyReady;
    /// <summary>Fires with each interim (non-final) ASR transcript so the island can show a live caption.</summary>
    public event Action<string>? InterimTranscriptReceived;
    /// <summary>
    /// Fires when a tool's execution starts (started=true) and finishes (started=false) as
    /// (toolName, argsJson, started), purely so a UI surface can show the running action and identify its
    /// target (the island's app-icon badge); observational only — it never affects the §12 gate pipeline.
    /// </summary>
    public event Action<string, string?, bool>? ActionActivity;
    /// <summary>
    /// Fires when the model presents a set of choices via <c>present_options</c> (payload non-null → show the
    /// island options card) or when a new turn begins (payload null → clear it). The island renders/clears from this.
    /// </summary>
    public event Action<OptionsPayload?>? OptionsReady;
    /// <summary>
    /// Fires when the model renders a visual artifact via <c>show_view</c> (payload non-null → show the HTML on the
    /// Axon canvas) or dismisses it via <c>close_view</c> / a new context (payload null → hide). The CanvasWindow renders it.
    /// </summary>
    public event Action<ViewPayload?>? ViewReady;
    /// <summary>
    /// Fires the instant the user MANUALLY opens a session (holds the push-to-talk hotkey) — either a fresh
    /// press from Idle, or a barge-in that redirects an in-flight turn (both are deliberate hotkey presses;
    /// either way nothing has been transcribed yet for the NEW session). Does NOT fire for a wake-word session
    /// (voice-triggered, not a deliberate UI action). App.xaml.cs's ambient-open hook (workstream C3a —
    /// Home-Assistant's summary-card-before-you-ask pattern) renders a silent, zero-LLM status peek from this,
    /// throttled to at most once/hour, so an occasional extra fire from a barge-in is harmless.
    /// </summary>
    public event Action? ManualOpenNoRequest;

    /// <summary>
    /// The earcon layer (instant sound feedback: listen blip, transcript ack, reply done, error thud, build
    /// chime). Assigned by App ONLY when <c>EnableEarcons</c> is on — null is the off switch, so every play site
    /// is a cheap <c>Earcons?.Play(…)</c>. Sound is garnish: the service swallows its own failures.
    /// </summary>
    public EarconService? Earcons { get; set; }

    /// <summary>
    /// The session's ambient event log (assigned by App). The companion writes the moments the user likely
    /// MISSED — a reminder firing while they were busy/away — so the welcome-back peek and the next turn's
    /// away-recap can replay them. Null-safe like Earcons.
    /// </summary>
    public Axon.Core.AmbientLog? Ambient { get; set; }

    /// <summary>Raises <see cref="FeedbackReceived"/> with the error thud — every failure surface sounds + shows.</summary>
    private void RaiseFeedback(string msg)
    {
        Earcons?.Play(Earcon.Error);
        FeedbackReceived?.Invoke(msg);
    }

    /// <summary>
    /// Builds a THROTTLED progress callback for the one-time ~640MB local STT model download so the pull is
    /// visible on the island instead of an invisible multi-minute stall. Surfaces via <see cref="FeedbackReceived"/>
    /// DIRECTLY (no error thud — progress isn't a failure), at ~10% steps (never per-chunk), and stays SILENT on
    /// completion (100% and the freshly-usable voice speak for themselves). Each call returns a fresh closure with
    /// its own step state. Safe to invoke from the download's background thread — the island handler self-marshals.
    /// </summary>
    internal Action<long, long> SttDownloadProgress()
    {
        int lastStep = 0; // last 10% bucket announced (0 = none yet, so 0% is never shown)
        return (downloaded, total) =>
        {
            if (total <= 0) return;                    // no Content-Length — can't compute a percentage
            int step = (int)(downloaded * 100 / total) / 10 * 10; // floor to a 10% bucket
            if (step <= lastStep || step >= 100) return;          // throttle; silent completion
            lastStep = step;
            FeedbackReceived?.Invoke($"Downloading the free voice model — {step}%");
        };
    }

    /// <summary>Episodic capture sink (assigned by App when EnableEpisodicMemory); null = disabled. Writes one
    /// compact digest per turn off the voice path. The Func returns the digest's persist work.</summary>
    public Action<string, string, IReadOnlyList<string>, ViewPayload?>? CaptureEpisode { get; set; }

    // ── FAST PATH (AXON_PRD.md §8 tier-0/1 — the no-LLM router) ──────────────────────────────────────────
    // All four hooks are assigned by App's composition root (BuildCompanion) and are null until then, so the
    // fast path is dormant unless wired — the public ctor + the live loop are byte-identical when they aren't.
    // The router DECIDES (zero side effects); execution still flows through the SAME §12 gate pipeline via
    // FastPathExecute (ReasoningOrchestrator.ExecuteToolGatedAsync), so the safety substrate is reused.

    /// <summary>The pure Tier-0/1 intent router (assigned by App when <c>EnableFastPath</c>); null ⇒ fast path off.</summary>
    public FastIntentRouter? FastRouter { get; set; }

    /// <summary>Runs ONE tool through the orchestrator's §12 gate pipeline with no LLM call (assigned by App).</summary>
    public Func<string, JsonElement, CancellationToken, Task<GatedToolResult>>? FastPathExecute { get; set; }

    /// <summary>
    /// Appends the (userTranscript, spokenReply) of a fast-path turn to the PRIVILEGED conversation history as two
    /// PLAIN-TEXT turns (no tool blocks), so an LLM follow-up ("a bit louder") has context. Assigned by App to
    /// wrap the ConversationStore; plain-text-only keeps turn pairing intact (the history-corruption lesson).
    /// </summary>
    public Action<string, string>? RecordFastPathTurn { get; set; }

    /// <summary>True when Spotify is connected (a refresh token exists) — gates Spotify intents (assigned by App).</summary>
    public Func<bool>? IsSpotifyConfigured { get; set; }

    /// <summary>Longest tool result we will SPEAK verbatim on a fast-path UseToolResult match; longer ⇒ template.</summary>
    private const int MaxSpokenToolResultChars = 280;

    // Distinct tool names used in the CURRENT turn — accumulated from the tool-activity signal, snapshotted into
    // the episodic digest when the turn completes, reset at the start of each turn.
    private readonly List<string> _turnTools = new();

    /// <summary>Raises <see cref="ActionActivity"/>; wired to the orchestrator's OnToolActivity callback.</summary>
    public void RaiseActionActivity(string n, string? argsJson, bool s)
    {
        if (s && !string.IsNullOrWhiteSpace(n))
            lock (_turnTools) { if (!_turnTools.Contains(n)) _turnTools.Add(n); }
        ActionActivity?.Invoke(n, argsJson, s);
    }

    /// <summary>The current reasoning round (1-based) of the in-flight turn — wired to the orchestrator's
    /// OnRoundStarted callback so activity labels can carry "(step N)" context (W6).</summary>
    private int _currentRound;

    /// <summary>Records the in-flight turn's current round for activity-label context.</summary>
    public void SetCurrentRound(int round) => _currentRound = round;

    /// <summary>The in-flight turn's current round (0 when no turn is running).</summary>
    public int CurrentRound => _currentRound;

    /// <summary>Snapshots + clears the current turn's tool list (called once when the turn's reply is known).</summary>
    private IReadOnlyList<string> SnapshotTurnTools()
    {
        lock (_turnTools) { var copy = _turnTools.ToArray(); return copy; }
    }

    // ── PHONE COMPANION: a remote turn through the SAME pipeline, with the reply returned (not spoken at
    // the desk — the phone plays its own TTS). Modeled on TryRunScheduledTaskAsync; Idle-gated. ──

    /// <summary>Result of a remote turn: the reply text + the board produced during it (null = none/unchanged).</summary>
    public sealed record RemoteTurnResult(string Reply, ViewPayload? Board);

    /// <summary>
    /// Runs a full §12 turn for a paired phone. Returns null when the PC is busy (a desk conversation always
    /// wins). No desktop TTS; the island still narrates tool activity (glass box). Must be called on the
    /// Dispatcher (session fields are single-threaded with the hotkey paths).
    /// </summary>
    public async Task<RemoteTurnResult?> RunRemoteTurnAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || State != AppState.Idle || _dictating)
            return null;

        Logger.Info($"Phone turn: \"{Trunc(text, 80)}\"");
        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        State = AppState.Processing;
        lock (_turnTools) _turnTools.Clear();
        ViewPayload? boardBefore = CurrentView;

        // GLASS BOX for the phone: forward each tool's friendly running-action line to the paired phone while the
        // turn runs (mirrors the desk island's Thinking-panel narration). Cleared back to "" when a tool finishes.
        Action<string, string?, bool>? activityRelay = null;
        if (RemoteActivity is { } pushActivity)
        {
            activityRelay = (name, _, started) =>
                pushActivity(started ? IslandLogic.FriendlyAction(name, _currentRound) : "");
            ActionActivity += activityRelay;
        }

        string reply;
        try
        {
            LastRequestText = text; reply = await _orchestrator.RunAsync(text, screenshots: null, _sessionCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error($"[Remote] turn failed: {ex.Message}");
            State = AppState.Idle;
            return new RemoteTurnResult("Something went wrong running that — check the PC.", null);
        }
        finally
        {
            if (activityRelay is not null) ActionActivity -= activityRelay;
        }
        reply = string.IsNullOrWhiteSpace(reply) ? "Done." : reply.Trim();
        CaptureEpisodeSafely(text, reply); // remote turns are first-class history
        ViewPayload? boardAfter = CurrentView;
        State = AppState.Idle;
        return new RemoteTurnResult(reply, ReferenceEquals(boardBefore, boardAfter) ? null : boardAfter);
    }

    // ── COMMAND CENTER: a TYPED desktop turn through the SAME pipeline (workstream W1) ────────────
    // Mirrors RunRemoteTurnAsync (Idle gate, fresh session token, orchestrator RunAsync, capture reply +
    // board) but DELIVERS the reply to the DESKTOP: the island shows it (ReplyReady, its normal handler) and
    // the Command Center transcript consumes TypedTurnCompleted. A typed request is a quiet interaction, so —
    // like the remote turn — there is NO desktop TTS; the island still narrates tool activity (glass box).
    // Must be called on the Dispatcher (the session fields are single-threaded with the hotkey paths), so the
    // Idle check-then-Processing-set is atomic — a voice turn in flight loses the race and this returns null.

    /// <summary>Fires when a typed (Command Center) turn completes: (userText, reply). The transcript pane consumes it.</summary>
    public event Action<string, string>? TypedTurnCompleted;

    /// <summary>The current interaction state (Idle when no turn is running) — the Command Center reads it to gate/annotate.</summary>
    public AppState CurrentState => _state;

    /// <summary>True when a typed/desktop turn cannot start right now (a voice turn or a dictation hold owns the loop).</summary>
    public bool IsBusy => _state != AppState.Idle || _dictating;

    /// <summary>
    /// The text of the most recent user request handed to the reasoning loop (voice transcript, typed text, or
    /// phone turn). W1 uses it as the retry payload for a failure that lands in the Command Center error inbox,
    /// so "Retry" re-runs what the user actually asked. Null until the first turn.
    /// </summary>
    public string? LastRequestText { get; private set; }

    /// <summary>
    /// Runs a full §12 turn for TYPED desktop input (the Command Center composer). Returns the reply text, or
    /// null when the loop is busy (a voice turn / dictation always wins — the caller shows an "Axon is busy"
    /// state). Raises <see cref="TypedTurnCompleted"/> (user + reply) and <see cref="ReplyReady"/> (the island
    /// shows the reply text); it never speaks at the desk.
    /// </summary>
    public async Task<string?> SubmitTypedTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || State != AppState.Idle || _dictating)
            return null;

        text = text.Trim();
        Logger.Info($"Typed turn: \"{Trunc(text, 80)}\"");
        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        State = AppState.Processing;
        lock (_turnTools) _turnTools.Clear();

        string reply;
        try
        {
            LastRequestText = text; reply = await _orchestrator.RunAsync(text, screenshots: null, _sessionCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Barge-in / cancel — settle quietly, nothing to surface.
            State = AppState.Idle;
            return null;
        }
        catch (Exception ex)
        {
            Logger.Error($"[Typed] turn failed: {ex.Message}");
            State = AppState.Idle;
            const string err = "Something went wrong running that.";
            TypedTurnCompleted?.Invoke(text, err);
            return err;
        }

        reply = string.IsNullOrWhiteSpace(reply) ? "Done." : reply.Trim();
        CaptureEpisodeSafely(text, reply); // typed turns are first-class history
        State = AppState.Idle;

        // Deliver to the desktop: transcript first (user line), then the island reply text. No TTS.
        TypedTurnCompleted?.Invoke(text, reply);
        ReplyReady?.Invoke(reply);
        return reply;
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ── DICTATE ANYWHERE: hold the dictation hotkey, speak, release — cleaned text lands at the OS focus. ──
    // A parallel, lightweight session that reuses the idle mic + ASR factory but touches NONE of the
    // conversation state machine (it only runs from Idle; conversation always wins).
    //
    // SEMANTICS: this is a HOLD (push-to-dictate) — the physical key is pressed, the user speaks, and RELEASE
    // injects. A press WHILE already dictating is ignored (the guard below): the hold that owns the mic runs to
    // its own release. There is exactly one dictation session at a time. A held key that never returns a key-up
    // (mic yanked mid-hold) is still ended cleanly by the capture-lost path, not left wedged.
    //
    // §12 POSTURE: dictation injects USER-SPOKEN text into the user's OWN focused app, initiated by a PHYSICAL
    // hotkey the user is holding — the act of speaking IS the authorization. It therefore does NOT inherit the
    // model-facing type_text confirm gate (that gate exists to stop the MODEL from typing unattended). We reuse
    // the same clipboard-paste primitive type_text uses, but with no confirm, because the trust origin is the
    // human at the keyboard, not a model tool call. Nothing here mutates Axon state, so no MutatesState concerns.
    private volatile bool _dictating;
    private ISttProvider? _dictAsr;
    private readonly List<string> _dictFinals = new();
    private TaskCompletionSource<string>? _dictTcs;

    // ── LIVE dictation state (windows / assemblyai providers) ─────────────────────────────────────────────
    // As the recognizer emits cumulative interim hypotheses, text is typed into the focused field WORD BY WORD
    // and self-corrects when a word is revised (the pure Core.LiveDictationInjector computes the minimal
    // backspace/type edit); each settled utterance reconciles to its formatted final and commits. All edits run
    // IN ORDER off the ASR event thread on one serialized task chain so keystrokes never interleave.
    private Core.LiveDictationInjector? _liveInjector;
    private Task _dictInjectChain = Task.CompletedTask;
    private readonly object _dictInjectLock = new();
    private bool _dictStreaming;   // this hold types live (windows/assemblyai) vs. the single-paste batch path
    private bool _dictAnyInjected; // at least one segment reached the cursor (release-time "nothing heard" gate)
    private bool _dictLocalActive; // this hold uses the offline Parakeet batch decode (LocalStt), not an ISttProvider

    /// <summary>True while a dictation hold is active (island chip + wake pause ride this).</summary>
    public event Action<bool>? DictationStateChanged;

    /// <summary>A short, GENTLE dictation notice ("nothing heard", "microphone disconnected") for the island's
    /// status peek — deliberately NOT the red <see cref="FeedbackReceived"/> error beat, since an empty utterance
    /// or an unplugged mic is routine, not a failure to apologize for.</summary>
    public event Action<string>? DictationNotice;

    /// <summary>Cleanup brain: (rawTranscript, tone) → polished text. Set by App (router-model one-shot).</summary>
    public Func<string, string, Task<string>>? DictationCleaner { get; set; }

    /// <summary>TEST SEAM: overrides the OS text insertion (clipboard-paste + restore) so session-state tests can
    /// capture the exact text that would land at the cursor without synthesizing real key input. Null = real paste.</summary>
    internal Func<string, Task>? DictationInsertOverride { get; set; }

    /// <summary>TEST SEAM (streaming path): overrides the OS backspace emulation used by "scratch that" so tests can
    /// observe delete counts without synthesizing real key input. Null = real backspaces.</summary>
    internal Func<int, Task>? DictationDeleteOverride { get; set; }

    public async Task OnDictationPressedAsync()
    {
        if (!_settings.EnableDictation || _dictating || State != AppState.Idle)
            return; // conversation (or another dictation) wins; dictation never preempts
        _dictating = true;
        DictationStateChanged?.Invoke(true);
        Logger.Log("[Dictate] hold started");
        lock (_dictFinals) _dictFinals.Clear();
        ResetDictationStreaming();
        _dictTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Tone (register) drives the deterministic cleanup; read it while the target app still has focus (a global
        // hotkey doesn't steal focus). The streaming path processes each segment as it arrives, so it needs the
        // options NOW; the batch path re-reads tone at release.
        string tone = Core.DictationLogic.ToneFor(Axon.Actions.FocusedApp.ProcessName());
        var opts = tone == "verbatim" ? Core.DictationPostProcessor.Verbatim : Core.DictationPostProcessor.Default;

        string provider = SttProviderForDictation();
        try
        {
            _audio.Start();

            // ── LOCAL (Parakeet) batch path: no partials — buffer PCM, decode + paste ONCE on release ──
            if (provider == "local")
            {
                if (LocalStt is { } localStt)
                {
                    _dictLocalActive = true;
                    localStt.StartUtterance();
                    _audio.AudioChunkAvailable += OnDictLocalAudioChunk;
                    _audio.CaptureLost += OnDictCaptureLost;
                    _ = localStt.PrewarmAsync(); // reload after an idle-unload runs concurrently with the hold
                    Logger.Log("[Dictate] local Parakeet batch dictation started");
                    return;
                }
                // Model install still pending → use the FREE Windows built-in speech, not a doomed cloud attempt.
                provider = "windows";
            }

            // ── STREAMING providers (windows / assemblyai): live interims + per-segment injection ──
            _dictAsr = provider == "windows"
                ? new Axon.Perception.WindowsSttService()
                : _sttFactory(); // assemblyai (the shared per-session factory)

            // Stream per-segment ONLY on a real OS session; the DictationInsertOverride test seam drives the
            // deterministic single-paste BATCH path the session tests assert against.
            _dictStreaming = _settings.DictationStreaming
                             && (provider == "windows" || provider == "assemblyai")
                             && DictationInsertOverride is null;
            if (_dictStreaming) _liveInjector = new Core.LiveDictationInjector();

            if (_dictAsr is Axon.Perception.WindowsSttService win)
                win.ErrorOccurred += OnDictProviderError; // async hard failure (privacy off) → visible notice

            _dictAsr.InterimTranscriptReceived += OnDictInterim;
            _dictAsr.FinalTranscriptReceived += text =>
            {
                if (_dictStreaming && _liveInjector is { } li)
                {
                    // A standalone "scratch that" removes the last thing dictated; otherwise reconcile the field
                    // to the FORMATTED final (spoken punctuation resolved, capitalized) and commit it.
                    if (Core.DictationPostProcessor.IsScratchCommand(text))
                        EnqueueLiveEdits(li.ScratchThat());
                    else
                    {
                        string formatted = Core.DictationPostProcessor.Process(new[] { text ?? "" }, opts);
                        EnqueueLiveEdits(li.OnFinal(formatted));
                    }
                }
                else if (!string.IsNullOrWhiteSpace(text))
                    lock (_dictFinals) _dictFinals.Add(text.Trim()); // batch: gather for the single release paste
                _dictTcs?.TrySetResult(text ?? "");
            };
            _dictAsr.ReceiveLoopEnded += () => _dictTcs?.TrySetResult("");
            await _dictAsr.ConnectAsync(CancellationToken.None);
            _audio.AudioChunkAvailable += OnDictAudioChunk;
            // Mic yanked mid-hold (BT headset drops, USB mic unplugged): end THIS session cleanly. The global
            // OnCaptureLost no-ops during dictation (it early-returns while State==Idle, and dictation runs from
            // Idle), so dictation carries its own capture-lost handler. Removed again in EndDictationAsync.
            _audio.CaptureLost += OnDictCaptureLost;
            Logger.Log($"[Dictate] {provider} dictation started (streaming={_dictStreaming})");
        }
        catch (Axon.Perception.WindowsSpeechUnavailableException wex)
        {
            // Fail CLOSED with the actionable instruction (enable Online speech recognition), never silently.
            Logger.Error($"[Dictate] Windows speech unavailable: {wex.Message}");
            DictationNotice?.Invoke(wex.Message);
            await EndDictationAsync();
        }
        catch (Exception ex)
        {
            Logger.Error($"Dictation couldn't start: {ex.Message}");
            await EndDictationAsync();
        }
    }

    private void OnDictAudioChunk(byte[] pcm16) { if (_dictating) _ = _dictAsr?.SendAudioAsync(pcm16); }

    /// <summary>Audio-chunk handler for the LOCAL (Parakeet) dictation path — buffers PCM16 without blocking.</summary>
    private void OnDictLocalAudioChunk(byte[] pcm16) { if (_dictLocalActive) LocalStt?.AcceptAudio(pcm16, pcm16.Length); }

    /// <summary>Live partials → the island interim caption (same event the voice path uses), while dictating.</summary>
    private void OnDictInterim(string text)
    {
        if (!_dictating) return;
        if (!string.IsNullOrWhiteSpace(text))
            InterimTranscriptReceived?.Invoke(text); // live caption on the island
        // LIVE typing: type each cumulative hypothesis into the focused field, correcting the changed suffix.
        if (_dictStreaming && _liveInjector is { } li)
            EnqueueLiveEdits(li.OnHypothesis(text));
    }

    /// <summary>Async hard failure from a streaming provider (Windows online-speech off) — end with a visible notice.</summary>
    private void OnDictProviderError(string message)
    {
        if (!_dictating) return;
        Logger.Error($"[Dictate] {message}");
        DictationNotice?.Invoke(message);
        _ = EndDictationAsync();
    }

    /// <summary>
    /// Resolves the STT provider for THIS dictation session, honoring <see cref="AppSettings.SttProvider"/>
    /// ("windows"/"assemblyai"/"local"). Fixes the long-standing bug where dictation always used the shared
    /// AssemblyAI factory regardless of the setting. For "local" it prefers the offline Parakeet batch when the
    /// model is ready, else a cloud key, else the FREE Windows built-in speech (no download, no key).
    /// </summary>
    private string SttProviderForDictation()
    {
        string p = (_settings.SttProvider ?? "").ToLowerInvariant();
        if (p == "windows") return "windows";
        if (p == "assemblyai") return "assemblyai";
        if (LocalStt is not null || Axon.Perception.LocalSttService.IsModelInstalled) return "local";
        if (!string.IsNullOrWhiteSpace(_settings.AssemblyAiApiKey)) return "assemblyai";
        return "windows";
    }

    private void ResetDictationStreaming()
    {
        _liveInjector = null;
        _dictStreaming = false;
        _dictAnyInjected = false;
        _dictLocalActive = false;
        lock (_dictInjectLock) _dictInjectChain = Task.CompletedTask;
    }

    /// <summary>Chains one settled utterance onto the serialized injection task so segments land at the cursor in order.</summary>
    /// <summary>Queues a batch of live edits (from OnHypothesis/OnFinal/ScratchThat) onto the serialized inject
    /// chain so keystrokes execute strictly in order and never interleave with a later hypothesis's edits.</summary>
    private void EnqueueLiveEdits(IReadOnlyList<Core.LiveDictationInjector.Edit> edits)
    {
        if (edits.Count == 0) return;
        lock (_dictInjectLock)
            _dictInjectChain = _dictInjectChain
                .ContinueWith(_ => ExecuteLiveEditsAsync(edits), TaskScheduler.Default)
                .Unwrap();
    }

    /// <summary>Executes one batch of live edits at the cursor (backspaces + unicode keystrokes).</summary>
    private async Task ExecuteLiveEditsAsync(IReadOnlyList<Core.LiveDictationInjector.Edit> edits)
    {
        if (!_dictating) return;
        foreach (Core.LiveDictationInjector.Edit edit in edits)
        {
            if (!_dictating) return; // capture-lost / teardown aborts any pending injection
            try
            {
                switch (edit)
                {
                    case Core.LiveDictationInjector.Type t:
                        await ExecuteDictTypeAsync(t.Text).ConfigureAwait(false);
                        _dictAnyInjected = true;
                        break;
                    case Core.LiveDictationInjector.Backspace b:
                        await ExecuteDictDeleteAsync(b.Count).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex) { Logger.Log($"[Dictate] live edit failed: {ex.Message}"); }
        }
    }

    /// <summary>Types <paramref name="text"/> at the caret as direct unicode keystrokes (NOT a clipboard paste —
    /// live typing appends the delta char-by-char, and pasting each hypothesis would clobber the clipboard).</summary>
    private async Task ExecuteDictTypeAsync(string text)
    {
        if (text.Length == 0) return;
        if (DictationInsertOverride is { } insert) { await insert(text); return; } // test seam
        new Axon.Actions.InputInjector().TypeText(text);
        await Task.Delay(6); // let the target consume the keystrokes before the next edit
    }

    private async Task ExecuteDictDeleteAsync(int count)
    {
        if (DictationDeleteOverride is { } del) { await del(count); return; }
        if (DictationInsertOverride is not null) return; // batch test seam without a delete seam — never fire real keys
        await DeleteViaBackspaceAsync(count);
    }

    /// <summary>Emulates <paramref name="count"/> backspaces to remove a scratched-that injected segment.</summary>
    private static async Task DeleteViaBackspaceAsync(int count)
    {
        if (count <= 0) return;
        var injector = new Axon.Actions.InputInjector();
        for (int i = 0; i < count; i++)
            injector.PressKey("Backspace");
        await Task.Delay(30); // let the target consume the deletions before the next segment
    }

    /// <summary>Deterministic post-process (+ optional LLM polish) of gathered finals, then a single paste at the cursor.</summary>
    private async Task InjectBatchAsync(IReadOnlyList<string> finals, string tone)
    {
        var opts = tone == "verbatim" ? Core.DictationPostProcessor.Verbatim : Core.DictationPostProcessor.Default;
        string processed = Core.DictationPostProcessor.Process(finals, opts);
        if (processed.Length == 0)
        {
            Logger.Log("[Dictate] nothing heard");
            DictationNotice?.Invoke("nothing heard");
            return;
        }

        // OPTIONAL LLM polish on top of the deterministic pass — cheap no-tools round-trip, only on longer
        // utterances and only when a cleaner is wired; any failure falls back to the deterministic text. This
        // NEVER runs on the streamed path (streamed segments must not be retro-rewritten).
        string polished = processed;
        if (Core.DictationLogic.ShouldClean(processed) && DictationCleaner is { } clean)
        {
            try { polished = (await clean(processed, tone)).Trim(); }
            catch (Exception ex) { Logger.Log($"[Dictate] cleanup failed — injecting local text: {ex.Message}"); }
            if (polished.Length == 0) polished = processed;
        }

        if (DictationInsertOverride is { } insert)
            await insert(polished);
        else
            await InsertViaPasteAsync(polished);
        Logger.Log($"[Dictate] injected {polished.Length} chars (tone={tone})");
    }

    /// <summary>
    /// The SPOKEN form of a reply: strips markdown to clean prose (the island keeps the rich text via ReplyReady)
    /// and, when a board/window is on screen, caps a long reply to its first two sentences so the voice stays brief
    /// while the detail lives on the canvas. Deterministic; see <see cref="Core.MarkdownToSpeech"/>.
    /// </summary>
    private string ToSpokenReply(string reply)
        => Core.MarkdownToSpeech.ForSpeaking(reply, CurrentView is not null);

    public async Task OnDictationReleasedAsync()
    {
        if (!_dictating) return;
        // The tone signal must be read while the target app still has focus (batch cleanup; the streaming path
        // already captured its options at press-time).
        string tone = Core.DictationLogic.ToneFor(Axon.Actions.FocusedApp.ProcessName());
        try
        {
            _audio.AudioChunkAvailable -= OnDictAudioChunk;
            _audio.AudioChunkAvailable -= OnDictLocalAudioChunk;
            _audio.Stop();

            // ── LOCAL (Parakeet) batch path: decode the buffered PCM and paste ONCE ──
            if (_dictLocalActive && LocalStt is { } localStt)
            {
                _dictLocalActive = false;
                string transcript = "";
                try { transcript = (await localStt.FinishUtteranceAsync(CancellationToken.None)).Transcript; }
                catch (Exception ex) { Logger.Error($"[Dictate] local decode failed: {ex.Message}"); }
                await InjectBatchAsync(new List<string> { transcript }, tone);
                return;
            }

            // ── STREAMING path: segments were injected during the hold; flush the trailing final, then drain ──
            if (_dictStreaming)
            {
                if (_dictAsr is { } sasr)
                {
                    // Fresh TCS so the trailing force-endpoint final (which arrives AFTER release for cloud STT)
                    // is what we wait on — not a mid-hold final that resolved the old one early.
                    _dictTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    try { await sasr.FinalizeAsync(); } catch { }
                    await Task.WhenAny(_dictTcs.Task, Task.Delay(2500)); // trailing final arrives + enqueues
                }
                Task chain;
                lock (_dictInjectLock) chain = _dictInjectChain;
                try { await chain; } catch { }
                if (_dictAnyInjected)
                    Logger.Log("[Dictate] streamed dictation complete");
                else
                {
                    Logger.Log("[Dictate] nothing heard");
                    DictationNotice?.Invoke("nothing heard");
                }
                return;
            }

            // ── BATCH path (ISttProvider without streaming): gather finals, post-process, paste once ──
            if (_dictAsr is { } asr)
            {
                try { await asr.FinalizeAsync(); } catch { }
                if (_dictTcs is { } tcs)
                    await Task.WhenAny(tcs.Task, Task.Delay(2500)); // settle: the force-endpoint final
            }
            List<string> finals;
            lock (_dictFinals) finals = new List<string>(_dictFinals);
            await InjectBatchAsync(finals, tone);
        }
        catch (Exception ex)
        {
            Logger.Error($"Dictation failed: {ex.Message}");
            DictationNotice?.Invoke("dictation failed");
        }
        finally
        {
            await EndDictationAsync();
        }
    }

    /// <summary>
    /// Fast insertion: paste the text (full Unicode, instant even for long dictations — no char-by-char SendInput
    /// latency), preserving the user's clipboard around it. This reuses the SAME primitive as the type_text tool
    /// but WITHOUT its confirm gate: dictation is the user's own spoken words going into the user's own focused
    /// app under a physical hotkey, so the human IS the authorization (see the §12 note on the dictation region).
    /// </summary>
    private static async Task InsertViaPasteAsync(string text)
    {
        string previous = Axon.Actions.ClipboardText.Read();
        Axon.Actions.ClipboardText.Write(text);
        new Axon.Actions.InputInjector().PressKey("Ctrl+V");
        await Task.Delay(250); // let the target consume the paste before we restore the clipboard
        try { if (previous.Length > 0) Axon.Actions.ClipboardText.Write(previous); } catch { }
    }

    /// <summary>
    /// The mic died mid-DICTATION (<see cref="IAudioCapture.CaptureLost"/>): end this hold cleanly with a notice
    /// rather than hanging until the user notices no key-up ever fired. Clearing <c>_dictating</c> first makes a
    /// later real key-release a no-op and stops any further chunks being fed. Runs on the capture thread; the
    /// teardown is independently guarded so it never throws back onto it.
    /// </summary>
    private void OnDictCaptureLost()
    {
        if (!_dictating) return;
        _dictating = false;
        Logger.Error("[Dictate] microphone disconnected mid-dictation — ending the session.");
        DictationNotice?.Invoke("microphone disconnected");
        _ = EndDictationAsync();
    }

    private async Task EndDictationAsync()
    {
        try { _audio.CaptureLost -= OnDictCaptureLost; } catch { }
        try { _audio.AudioChunkAvailable -= OnDictAudioChunk; } catch { }
        try { _audio.AudioChunkAvailable -= OnDictLocalAudioChunk; } catch { }
        try { _audio.Stop(); } catch { }
        if (_dictLocalActive) { try { LocalStt?.CancelUtterance(); } catch { } }
        if (_dictAsr is Axon.Perception.WindowsSttService win) { try { win.ErrorOccurred -= OnDictProviderError; } catch { } }
        if (_dictAsr is IAsyncDisposable iad) { try { await iad.DisposeAsync(); } catch { } }
        else if (_dictAsr is IDisposable d) { try { d.Dispose(); } catch { } }
        _dictAsr = null;
        _dictTcs = null;
        _dictLocalActive = false;
        _dictStreaming = false;
        _liveInjector = null;
        _dictating = false;
        DictationStateChanged?.Invoke(false);
    }

    // ── Empathic Voice: a LOCAL prosody read of how the user sounded (energy from mic RMS + rate from the
    // ASR's word timing). $0, on-device, conservative — EmotionHint.None (the default) is invisible. ──
    private readonly object _prosodyGate = new();
    private float _turnPeakRms;
    private double _turnRmsSum;
    private int _turnRmsCount;
    private int _turnWords;       // Interlocked
    private int _turnSpokenMs;    // Interlocked
    private string? _emotionGuidance; // consume-once turn-context line
    private double _meanRmsBaseline;  // the user's learned "normal" energy (EMA; 0 = not calibrated yet)

    private void ResetProsody()
    {
        lock (_prosodyGate) { _turnPeakRms = 0; _turnRmsSum = 0; _turnRmsCount = 0; }
        System.Threading.Interlocked.Exchange(ref _turnWords, 0);
        System.Threading.Interlocked.Exchange(ref _turnSpokenMs, 0);
    }

    /// <summary>Classifies the finished utterance and arms BOTH adaptation channels: the turn-context guidance
    /// line (Claude adapts its words) and the TTS mood nudge (delivery matches). Called as the turn starts —
    /// BEFORE the streaming prewarm, whose init message snapshots voice_settings.</summary>
    private void ArmEmpathicVoice()
    {
        Core.EmotionHint hint = Core.EmotionHint.None;
        if (_settings.EnableEmpathicVoice)
        {
            float peak; double mean;
            lock (_prosodyGate)
            {
                peak = _turnPeakRms;
                mean = _turnRmsCount > 0 ? _turnRmsSum / _turnRmsCount : 0;
            }
            double wpm = Core.ProsodyMeter.WordsPerMinute(
                System.Threading.Volatile.Read(ref _turnWords), System.Threading.Volatile.Read(ref _turnSpokenMs));
            // Judge this turn against the user's PRIOR norm, then fold it into the baseline (self-calibrating
            // across mics/gains — absolute energy thresholds misread hot arrays as constant shouting).
            hint = Core.ProsodyMeter.Classify(peak, (float)mean, wpm, _meanRmsBaseline);
            _meanRmsBaseline = Core.ProsodyMeter.UpdateBaseline(_meanRmsBaseline, (float)mean);
            if (hint != Core.EmotionHint.None)
                Logger.Log($"[Empathic] user sounds {hint} (peak={peak:0.00} mean={mean:0.00} wpm={wpm:0} baseline={_meanRmsBaseline:0.00})");
        }
        _emotionGuidance = Core.ProsodyMeter.Guidance(hint);
        Core.VoiceNudge? mood = hint == Core.EmotionHint.None ? null : Core.ProsodyMeter.Nudge(hint);
        _streamingTts.Mood = mood;
        if (_tts is ElevenLabsService el) el.Mood = mood; // ITtsProvider stays narrow; fakes unaffected
    }

    /// <summary>Consume-once: the emotion guidance line for this turn's context block (null = neutral).</summary>
    public string? ConsumeEmotionGuidance() => System.Threading.Interlocked.Exchange(ref _emotionGuidance, null);

    /// <summary>Fire-and-forget episodic capture of a completed turn — never blocks or throws onto the voice path.</summary>
    private void CaptureEpisodeSafely(string transcript, string reply)
    {
        var sink = CaptureEpisode;
        if (sink is null) return;
        IReadOnlyList<string> tools = SnapshotTurnTools();
        ViewPayload? board = CurrentView;
        try { sink(transcript, reply, tools, board); }
        catch (Exception ex) { Logger.Log($"[Episodic] capture skipped: {ex.Message}"); }
    }

    /// <summary>Raises <see cref="OptionsReady"/> with a set of choices; wired to the present_options tool's callback.</summary>
    public void RaiseOptions(OptionsPayload payload) => OptionsReady?.Invoke(payload);

    /// <summary>
    /// The view currently displayed on the canvas (null when closed) — kept so the per-turn context can tell the
    /// model what board is on screen (deixis: "open the third one"). Updated by <see cref="RaiseView"/>.
    /// </summary>
    public ViewPayload? CurrentView { get; private set; }

    /// <summary>Fires when the model drives the canvas via <c>control_view</c> (open url / back / scroll).</summary>
    public event Action<CanvasCommand>? ViewCommand;

    /// <summary>Raises <see cref="ViewReady"/> (non-null show / null close); wired to the show_view + close_view tools.</summary>
    public void RaiseView(ViewPayload? payload)
    {
        CurrentView = payload;
        ViewReady?.Invoke(payload);
    }

    /// <summary>
    /// Swaps <see cref="CurrentView"/> for an ENRICHED version of the same board (app-side thumbnail injection)
    /// — but only if the board is still the one on screen (the user may have moved on mid-fetch). Keeps the
    /// deixis context consistent with what's actually displayed.
    /// </summary>
    public bool TryUpdateCurrentView(ViewPayload expected, ViewPayload updated)
    {
        if (!ReferenceEquals(CurrentView, expected))
            return false;
        CurrentView = updated;
        return true;
    }

    /// <summary>Raises <see cref="ViewCommand"/>; wired to the control_view tool's callback.</summary>
    public void RaiseViewCommand(CanvasCommand cmd) => ViewCommand?.Invoke(cmd);

    private AppState _state = AppState.Idle;
    private long _stateGen;
    private AppState State
    {
        get => _state;
        set
        {
            _state = value;
            // Monotonic generation stamped on every transition and carried with the event. The island uses
            // it to DROP a transition that was superseded before its deferred cross-thread render — closing
            // the barge-in race where a cancelled turn's late "→ Idle" melted the island to a dark seed while
            // the new Listening session's mic was already hot. (Direct field writes — e.g. CancelTurn's
            // restoreIdle:false path — intentionally do NOT bump this or raise the event.)
            long gen = System.Threading.Interlocked.Increment(ref _stateGen);
            Logger.Log($"[State] → {value}");
            StateChanged?.Invoke(value, gen);
        }
    }

    /// <summary>The production constructor — unchanged signature. Delegates to the internal seam ctor with the
    /// real TTS + the real per-session AssemblyAI STT factory, so the live App path is byte-for-byte identical.</summary>
    public CompanionManager(AppSettings settings, ReasoningOrchestrator orchestrator)
        : this(settings, orchestrator, tts: null, sttFactory: null, audio: null) { }

    /// <summary>
    /// Test seam: inject a fake TTS player, a per-session STT factory, an audio-capture source, and/or a
    /// scripted <see cref="IReasoningOrchestrator"/> so the full voice-loop state machine can be exercised
    /// offline WITHOUT real audio hardware. Every parameter DEFAULTS to the exact real implementation
    /// (`?? new …`), so the public ctor — and the live voice loop — behave identically when nothing is injected.
    /// </summary>
    internal CompanionManager(
        AppSettings settings,
        IReasoningOrchestrator orchestrator,
        ITtsProvider? tts,
        Func<ISttProvider>? sttFactory,
        IAudioCapture? audio)
    {
        _settings = settings;
        _orchestrator = orchestrator;
        // preferNonBluetooth: session captures must NOT bind a BT headset's hands-free mic — cold-opening HFP
        // takes seconds on common stacks and delivers ZERO audio meanwhile (the "not picking up my voice at
        // all" bug: 'Total chunks sent to ASR: 0'), and holding it degrades all headset audio to call quality.
        // The physical mic array is instant, reliable, and leaves the headset in hi-fi A2DP.
        _audio = audio ?? new AudioCaptureService(preferNonBluetooth: true);
        _tts = tts ?? new ElevenLabsService(settings);
        _streamingTts = new ElevenLabsStreamingService(settings);
        _sttFactory = sttFactory ?? (() => new AssemblyAIService(_settings.AssemblyAiApiKey, _settings.SttKeyterms));

        _audio.PowerLevelChanged += level =>
        {
            // Empathic Voice: accumulate the utterance's energy profile locally ($0, nothing leaves the box).
            // Only meaningful speech levels count toward the mean (silence would drown the signal).
            if (State == AppState.Listening && level > 0.02f)
            {
                lock (_prosodyGate)
                {
                    if (level > _turnPeakRms) _turnPeakRms = level;
                    _turnRmsSum += level;
                    _turnRmsCount++;
                }
            }

            // LOCAL STT energy endpointing (Bug 1): observe per-chunk RMS to decide when a wake/follow-up
            // utterance ended (no ASR turn events on the local path). This runs on the CAPTURE THREAD — it
            // must NEVER block (the push-to-talk-release deadlock lesson): only cheap field writes here.
            if (_localSttActive)
            {
                if (level >= WakeSessionLogic.SpeechRmsFloor)
                {
                    if (++_speechRunChunks >= SpeechConfirmChunks)
                        _speechDetected = true;
                    System.Threading.Volatile.Write(ref _lastSpeechTicks, Environment.TickCount64);
                }
                else
                {
                    _speechRunChunks = 0; // a gap resets the run; _speechDetected stays latched once true
                }
            }

            // Fire-and-forget level meter (the island/overlay waveform). Raised from the CAPTURE LAYER for
            // EVERY session regardless of STT provider, so the listening bars animate on the local path too —
            // marshaled downstream with BeginInvoke (never blocks the capture thread).
            AudioLevelChanged?.Invoke(level);
        };

        // Transition to Speaking only when audio literally starts, not before the HTTP fetch.
        _tts.PlaybackStarting += () => State = AppState.Speaking;
        _streamingTts.PlaybackStarting += () => State = AppState.Speaking;

        // MIC-LOSS RESILIENCE: the capture device can vanish mid-session (a Bluetooth headset drops, a USB mic
        // is unplugged). WASAPI stops delivering audio and the turn would otherwise hang on a dead device — so
        // abort it cleanly with a DISTINCT notice and return to Idle. Raised from the capture thread; State
        // writes self-marshal to the UI via StateChanged (same pattern as the announce paths).
        _audio.CaptureLost += OnCaptureLost;
    }

    /// <summary>
    /// The mic died mid-session (<see cref="IAudioCapture.CaptureLost"/>): cancel the in-flight turn and return
    /// to Idle with a distinct "microphone disconnected" message, so a dropped Bluetooth headset never leaves
    /// the state wedged in Listening/Processing waiting on a device that will never deliver another chunk.
    /// A capture-lost while Idle is irrelevant (no turn to abort) and ignored.
    /// </summary>
    private void OnCaptureLost()
    {
        if (_state == AppState.Idle) return;
        Logger.Error("Microphone disconnected mid-session — aborting the current turn.");
        // CancelTurn cancels _sessionCts (unwinding any in-flight release/decode) and restores Idle; each stop
        // is independently guarded there, so this never throws back onto the capture thread.
        try { CancelTurn(); } catch (Exception ex) { Logger.Log($"[Audio] cancel after capture-loss failed: {ex.Message}"); }
        RaiseFeedback("microphone disconnected");
    }

    /// <summary>
    /// Raises <see cref="PointReceived"/> so the overlay flies its dot to a grounded on-screen target. Called
    /// from the tier-5 vision act tools' show-target callback during the confirm step (the dot lands on the
    /// element BEFORE the user is asked to confirm the click).
    /// </summary>
    public void RaisePoint(int physX, int physY, string label) =>
        PointReceived?.Invoke(physX, physY, label);

    /// <summary>
    /// Announces a fired reminder (wired to <c>ReminderService.ReminderDue</c>): always shows it on the island
    /// (via <see cref="ReplyReady"/>) and, when Axon is IDLE, also speaks it aloud. While the user is
    /// mid-interaction (Listening/Processing/Speaking) it is shown but NOT spoken, so a reminder never talks
    /// over an active turn. Uses its own cancellation token so a hotkey press during the spoken reminder barges
    /// in cleanly. Safe to call from the scheduler's background thread (the island handler self-marshals).
    /// </summary>
    /// <summary>
    /// PROACTIVE notifications chokepoint (title, body) — raised ONLY by unattended sources (reminders/timers,
    /// build-done, scheduled/briefing turns), NEVER by normal desk or phone-companion replies. App wires this
    /// to PushSender so these — and only these — reach the phone.
    /// </summary>
    public event Action<string, string>? ProactiveNotify;

    // Set for the duration of a scheduled-task turn so its reply (and only its) pushes to the phone.
    private volatile bool _proactiveTurn;

    /// <summary>
    /// Speaks an UNATTENDED announcement (a fired reminder/timer or a finished build) through the SAME voice
    /// chain the reply path uses — single-sourced so the announce path can never drift from the reply path
    /// (Bug 2). It respects the ElevenLabs quota backoff (skipping the doomed 401 round-trip and going straight
    /// to the free local voice), and on a quota 401 it ARMS the backoff and falls back to <see cref="LocalTts"/>,
    /// so a timer fires audibly via Kokoro even when ElevenLabs is dead. Manages the shared announce-speech CTS
    /// (<see cref="_reminderSpeechCts"/>) so a hotkey press barges in cleanly, and restores Idle when done.
    /// Must be called only when <see cref="State"/> is Idle (the announce methods gate that before calling).
    /// </summary>
    private async Task SpeakAnnouncementAsync(string spoken, string logTag)
    {
        // SPEAK-GATE: acquire the single announce writer so two near-simultaneous background triggers serialize
        // instead of speaking over each other through the shared player/CTS fields. DEADLOCK-SAFE: this method is
        // called ONLY by the unattended announce paths (reminders/build/briefing) — the main user voice loop
        // NEVER enters here — so the gate can never block a user turn; it is acquired only here and released in
        // finally; and a hotkey barge-in cancels _reminderSpeechCts, unblocking the in-flight SpeakAsync so the
        // gate frees promptly.
        await _announceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // RE-CHECK State inside the gate: while we waited, a user turn (or the previous announce) may have
            // moved us out of Idle — never talk over it. (Callers check Idle too, but that read races with a
            // concurrent trigger; this is the authoritative check.)
            if (_state != AppState.Idle)
            {
                Logger.Log($"[{logTag}] announce skipped — no longer idle ({_state})");
                return;
            }

            var cts = new CancellationTokenSource();
            _reminderSpeechCts = cts; // shared announce-speech CTS (reminders + builds): hotkey barge-in cancels it
            try
            {
                // QUOTA BACKOFF: a recent (or startup-armed) out-of-credits 401 means ElevenLabs is dead — skip
                // it and let the free local voice answer now (mirrors the reply path's DeliverReplyAsync branch).
                if (LocalTts is { } backup && DateTime.UtcNow < _elevenLabsBackoffUntil)
                {
                    Logger.Log($"[{logTag}] ElevenLabs in quota backoff — announcing with the local backup voice");
                    await backup.SpeakAsync(spoken, cts.Token).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        // PlaybackStarting flips State→Speaking; we restore Idle below once playback ends.
                        await _tts.SpeakAsync(spoken, cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; } // barge-in — let the outer catch handle it
                    catch (Exception ex)
                    {
                        // ElevenLabs failed. On a quota 401 arm the backoff (next announcements go straight to local).
                        if (IsTtsQuotaError(ex.Message))
                            _elevenLabsBackoffUntil = DateTime.UtcNow + ElevenLabsQuotaBackoff;
                        if (LocalTts is { } local)
                        {
                            Logger.Log($"[{logTag}] ElevenLabs unavailable ({ex.Message}) — announcing with the local backup voice");
                            await local.SpeakAsync(spoken, cts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            Logger.Error($"[{logTag}] announce TTS failed and no local backup: {ex.Message}");
                        }
                    }
                }
            }
            catch (OperationCanceledException) { /* user barged in */ }
            catch (Exception ex) { Logger.Error($"[{logTag}] announce TTS failed: {ex.Message}"); }
            finally
            {
                if (ReferenceEquals(_reminderSpeechCts, cts))
                    _reminderSpeechCts = null;
                cts.Dispose();
                if (_state == AppState.Speaking)
                    State = AppState.Idle;
            }
        }
        finally
        {
            // Shutdown can overlap an in-flight announcement: DisposeAsync cancels the announce CTS and
            // disposes the gate, so this release may land on a disposed semaphore — swallow that one case.
            try { _announceGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task AnnounceReminderAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        string spoken = $"Reminder: {text}";
        ReplyReady?.Invoke(spoken); // island shows it regardless of state
        ProactiveNotify?.Invoke("Reminder", text); // and reach the phone

        if (State != AppState.Idle)
        {
            Logger.Log($"[Reminders] due while {State} — shown on island, not spoken aloud");
            Ambient?.Add($"reminder fired: {text}"); // likely missed — replay it in the welcome-back recap
            return;
        }

        // Speak through the SHARED voice chain (respects quota backoff + local fallback) — Bug 2: previously
        // this called _tts.SpeakAsync directly, so a fired timer died silently on an ElevenLabs 401.
        await SpeakAnnouncementAsync(spoken, "Reminders").ConfigureAwait(false);
    }

    /// <summary>
    /// Fires the daily briefing with ZERO paid-LLM calls (the budget-smart proactive path): renders the
    /// show_briefing board DIRECTLY via <paramref name="renderBriefing"/> (its sources hydrate raw/free — no
    /// model turn, so the model can't rebuild it or run up calls) and speaks a canned one-liner through the same
    /// shared announce voice-chain as reminders. Gated on Idle like <see cref="TryRunScheduledTaskAsync"/> — if
    /// the user is mid-interaction it defers (returns false) so the proactive engine retries next tick.
    /// </summary>
    public async Task<bool> TryShowBriefingDirectAsync(Func<Task> renderBriefing, string spoken)
    {
        ArgumentNullException.ThrowIfNull(renderBriefing);
        if (State != AppState.Idle)
        {
            Logger.Log($"[Proactive] briefing due while {State} — deferred to next tick");
            return false;
        }

        Earcons?.Play(Earcon.Chime); // presence cue: Axon surfaced this on its own
        try
        {
            await renderBriefing().ConfigureAwait(false); // render the board (0 LLM; board sources hydrate raw)
        }
        catch (Exception ex)
        {
            // The board never rendered — do NOT speak the canned "here's your briefing" line or notify the
            // phone about a briefing that isn't on screen, and return false so the proactive engine does NOT
            // mark today done and retries on the next tick (Bug: a stale success masking a blank board).
            Logger.Log($"[Proactive] briefing render failed: {ex.Message} — not marking today done, will retry");
            return false;
        }

        ReplyReady?.Invoke(spoken);                 // island shows the line regardless of state
        ProactiveNotify?.Invoke("Briefing", spoken); // and reach the phone
        if (State == AppState.Idle)
            await SpeakAnnouncementAsync(spoken, "Briefing").ConfigureAwait(false); // 0 LLM
        return true;
    }

    /// <summary>
    /// Announces a finished delegated build (wired to <c>BuildJobManager.BuildDone</c>): always shows it on the
    /// island (via <see cref="ReplyReady"/>) and, when Axon is IDLE, also speaks it aloud — modeled exactly on
    /// <see cref="AnnounceReminderAsync"/>. While the user is mid-interaction (Listening/Processing/Speaking) it is
    /// shown but NOT spoken, so a completed build never talks over an active turn. Reuses the announce-speech CTS
    /// so a hotkey press barges in cleanly (<see cref="OnPushToTalkPressed"/> already cancels it). The caller
    /// composes <paramref name="spoken"/> from the build outcome. Safe to call from the job manager's background thread.
    /// </summary>
    public async Task AnnounceBuildAsync(string spoken)
    {
        if (string.IsNullOrWhiteSpace(spoken))
            return;

        Earcons?.Play(Earcon.Chime); // the background-job-complete chime sounds even mid-interaction (quiet)
        ReplyReady?.Invoke(spoken); // island shows it regardless of state
        ProactiveNotify?.Invoke("Axon", spoken); // build-done → buzz the phone

        if (State != AppState.Idle)
        {
            Logger.Log($"[Build] finished while {State} — shown on island, not spoken aloud");
            return;
        }

        // Same SHARED voice chain as reminders + the reply path (Bug 2): backoff-aware, local fallback.
        await SpeakAnnouncementAsync(spoken, "Build").ConfigureAwait(false);
    }

    /// <summary>
    /// Handles the user TAPPING a choice on the island options card (wired to <c>IslandWindow.OptionChosen</c>):
    /// runs a normal turn with the chosen label as the input, so the model resolves it exactly as if the user had
    /// SPOKEN that pick. Only fires a turn when Idle (a tap mid-interaction is ignored, like the announce paths).
    /// Clears the options card first (the choice is made). Runs the same orchestrator+TTS path as a voice turn.
    /// </summary>
    public async Task SubmitChoiceAsync(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return;
        if (State != AppState.Idle)
        {
            Logger.Log($"[Options] tap while {State} — ignored (finish the current turn first)");
            return;
        }

        OptionsReady?.Invoke(null); // the choice is made → dismiss the card
        string text = $"I'll go with: {label.Trim()}";
        Logger.Info($"Heard (tap): \"{label.Trim()}\"");

        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        State = AppState.Processing;
        Earcons?.Play(Earcon.Ack); // taps get the same instant acknowledgment as speech
        TranscriptConfirmed?.Invoke();
        await ProcessResponseAsync(text).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles the user TAPPING a [data-ask] chip on the canvas board (wired to <c>CanvasWindow.AskRequested</c>,
    /// behind the §12 board-only gate): runs a normal turn with the chip's self-contained instruction, exactly
    /// like <see cref="SubmitChoiceAsync"/> — Idle-gated, fresh session token, same orchestrator+TTS path. The
    /// instruction was authored by the MODEL when it built the board, so this is the canvas talking back, not
    /// untrusted web content entering the loop.
    /// </summary>
    /// <param name="fromUntrustedBoard">
    /// True when the chip lives on a board that was built FROM untrusted web/news data. Boards are frequently
    /// composed from such content, so a chip's <c>route:message</c> text can be attacker-influenced. Seeds the
    /// turn's §12 untrusted-taint flag (TurnContext.ReadUntrustedThisTurn) so any dangerous model-authored action
    /// THIS turn (run_powershell, launch_app, …) surfaces the "may have been influenced by external content"
    /// banner on its confirmation. Trusted-origin chips (the model authored a self-contained instruction) pass false.
    /// </param>
    public async Task SubmitCanvasAskAsync(string ask, bool fromUntrustedBoard = false)
    {
        if (string.IsNullOrWhiteSpace(ask))
            return;
        if (State != AppState.Idle)
        {
            Logger.Log($"[Canvas] ask chip while {State} — ignored (finish the current turn first)");
            return;
        }

        string text = $"[The user tapped an action on the on-screen board] {ask.Trim()}";
        Logger.Info($"Heard (board chip): \"{ask.Trim()}\"");

        // §12 taint: a board built from untrusted web/news data can carry an attacker-influenced chip. Seed the
        // turn's untrusted flag (consumed at the orchestrator's turn start, before the first await so it flows into
        // that async context) so any dangerous action this turn shows the external-influence warning. Trusted-origin
        // chips pass false and behave exactly as before.
        if (fromUntrustedBoard)
            Axon.Core.TurnContext.SeedUntrustedForNextTurn();

        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        State = AppState.Processing;
        Earcons?.Play(Earcon.Ack);
        TranscriptConfirmed?.Invoke();
        await ProcessResponseAsync(text).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a SCHEDULED task — a fired <c>run_as_task</c> reminder (the daily briefing) or a watcher reaction —
    /// as one normal turn: the instruction is user-authored (they set the schedule), so it enters the loop
    /// exactly like speech and every dangerous action still hits its §12 gate. Returns false WITHOUT running
    /// when Axon is mid-interaction (the caller decides to defer or announce instead) — a scheduled job never
    /// talks over the user.
    /// </summary>
    public async Task<bool> TryRunScheduledTaskAsync(string instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction))
            return true; // nothing to run — consumed
        if (State != AppState.Idle)
        {
            Logger.Log($"[Scheduled] task due while {State} — deferred to the caller");
            return false;
        }

        string text = $"[A task the user scheduled earlier is firing now] {instruction.Trim()}";
        Logger.Info($"Running scheduled task: \"{instruction.Trim()}\"");

        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        State = AppState.Processing;
        Earcons?.Play(Earcon.Chime); // presence cue: Axon is starting work on its own schedule
        TranscriptConfirmed?.Invoke();
        _proactiveTurn = true; // this turn's reply is unattended → it should push to the phone
        try { await ProcessResponseAsync(text).ConfigureAwait(false); }
        finally { _proactiveTurn = false; }
        return true;
    }

    // ── Wake-word session ("hey axon" — no hotkey) ──────────────────────────

    // Interlocked re-entrancy gate: a buffered second wake fire (or any overlap) must not start a second
    // LISTENING phase. 0 = free, 1 = held. Held only through press + the listening monitor — it is RELEASED at
    // the hand-off to OnPushToTalkReleased, because the reply that runs inside it queues the FOLLOW-UP window
    // (itself a wake session): keeping the gate through the reply made the follow-up bounce off its own parent
    // as a "duplicate" (the bug where it never waited for an answer). Re-entry during the reply is still safe:
    // RunWakeSessionAsync's State==Idle entry check rejects any fire while Processing/Speaking.
    private int _wakeGate;

    // Depth (not bool): a follow-up window can begin before its parent session's finally runs; suppression of
    // "didn't catch that" must hold while ANY wake-style session is alive.
    private int _wakeSessionDepth;

    // Hands-free anti-loop: how many FOLLOW-UP windows have auto-chained since the last fresh wake/hotkey. Bounded
    // by WakeSessionLogic.MaxFollowUpStreak so ambient speech can't keep Axon answering the room forever; reset to
    // 0 on every deliberate re-engagement (a wake-word fire or a held hotkey).
    private int _followUpStreak;

    // True when Axon's immediately-preceding reply ended in '?'. Lets the directedness gate pass a bare
    // "yes"/"no"/"sure" follow-up (a genuine answer to the question Axon just asked) instead of dropping it as
    // filler. Reset on every fresh wake/hotkey so it only ever reflects THIS hands-free chain's last reply.
    private bool _lastReplyWasQuestion;

    // True while the CURRENT listening session is an auto-opened FOLLOW-UP window (no wake word, no hotkey —
    // nothing proved the next words are for Axon). Gates the semantic directedness check; explicit sessions
    // (hotkey press, wake-word fire) never run it.
    private bool _sessionIsFollowUp;

    // Compact "user → assistant" summary of the previous turn — the context the directedness classifier uses
    // to judge whether a follow-up utterance continues THIS exchange or belongs to someone else in the room.
    private string? _lastExchange;

    /// <summary>
    /// The tiny semantic classifier for ambiguous follow-up utterances — wired by App to ONE no-tools router
    /// call (~$0.0002): (lastExchange, utterance) → true when the words are for Axon, false when they're for
    /// another person in the room. Null ⇒ heuristics only (everything ambiguous passes — the old behavior).
    /// </summary>
    public Func<string, string, Task<bool>>? HandsFreeDirectednessCheck { get; set; }

    /// <summary>Compact previous-turn summary for the directedness classifier's context.</summary>
    private static string BuildExchangeSummary(string userText, string reply)
    {
        static string Clip(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "…";
        return $"User: \"{Clip(userText, 120)}\" → Assistant: \"{Clip(reply, 160)}\"";
    }

    /// <summary>
    /// Optional "is audio actively playing through the speakers right now?" probe (wired by App from the OS media
    /// session). When it returns true, the post-reply FOLLOW-UP window is skipped — re-opening the mic into
    /// playing music/video just feeds the speakers back into ASR and answers the lyrics, the loop the owner hit.
    /// Null ⇒ treated as "not playing" (no behavior change).
    /// </summary>
    public Func<bool>? IsMediaPlaying { get; set; }

    /// <summary>
    /// Probe for "another app is actively capturing the mic" (a call/meeting/recorder) — assigned by App to
    /// <c>MicrophoneUsage.IsAnotherAppCapturing</c>. When true, the post-reply FOLLOW-UP window stays closed:
    /// the user's next words belong to the call, not to Axon (the wake word remains the explicit way in).
    /// Null ⇒ treated as "mic free" (no behavior change).
    /// </summary>
    public Func<bool>? IsMicInUseElsewhere { get; set; }

    // Redirecting barge-in: set when the user CUTS OFF a spoken reply (hotkey or island tap). The next turn's
    // context carries a consumed-once note so "no — in Celsius" REFINES the interrupted answer instead of
    // being treated as a fresh question. Interlocked: set on UI/pool threads, consumed by the turn-context
    // provider on the orchestrator's thread.
    private int _interruptedFlag;

    /// <summary>Consumed-once "the user just cut my reply off" signal for the next turn's context.</summary>
    public bool ConsumeInterrupted() => System.Threading.Interlocked.Exchange(ref _interruptedFlag, 0) == 1;

    /// <summary>
    /// Runs one full voice session initiated by the WAKE WORD instead of the hotkey, reusing the press and
    /// release paths verbatim. MUST be invoked ON the UI Dispatcher (App marshals the detector-thread event),
    /// which keeps these paths single-threaded with the hotkey — the plain session fields they touch are not
    /// synchronized. With no key to release, a monitor loop ends the listening phase via
    /// <see cref="WakeSessionLogic.ShouldEndUtterance"/> (quiet-after-speech / never-spoke / hard cap); if the
    /// user grabs the hotkey mid-session, the loop yields to it (State leaves Listening) without double-release.
    /// </summary>
    public async Task RunWakeSessionAsync(int noSpeechTimeoutMs = WakeSessionLogic.NoSpeechTimeoutMs)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _wakeGate, 1, 0) != 0)
        {
            Logger.Log("[Wake] session already in flight — duplicate fire ignored");
            return;
        }
        bool gateHeld = true;
        System.Threading.Interlocked.Increment(ref _wakeSessionDepth);
        try
        {
            if (State != AppState.Idle)
            {
                Logger.Log($"[Wake] fired while {State} — ignored");
                return;
            }

            if (noSpeechTimeoutMs != WakeSessionLogic.FollowUpNoSpeechMs)
            {
                // A fresh wake-word fire (not a chained follow-up) starts a new hands-free chain.
                _followUpStreak = 0;
                _lastReplyWasQuestion = false;
            }

            Logger.Log(noSpeechTimeoutMs == WakeSessionLogic.FollowUpNoSpeechMs
                ? "[Wake] follow-up window open"
                : "[Wake] starting voice session");
            await OnPushToTalkPressed(); // no ConfigureAwait(false): stay on the Dispatcher context throughout
            if (State != AppState.Listening)
                return; // ASR connect failed — the press path already surfaced feedback
            // Mark the session kind AFTER the press (which resets it): only an auto-opened follow-up window
            // runs the semantic directedness gate — a wake-word fire is explicit address, like the hotkey.
            _sessionIsFollowUp = noSpeechTimeoutMs == WakeSessionLogic.FollowUpNoSpeechMs;

            long start = Environment.TickCount64;
            while (true)
            {
                await Task.Delay(100);
                if (State != AppState.Listening)
                    return; // the hotkey (or an error path) took the session over — never double-release

                // LOCAL STT path (Bug 1): no ASR turn events fire during buffering, so end the utterance on
                // MIC ENERGY — the capture handler observes per-chunk RMS (above-floor = speech). End after
                // sustained silence FOLLOWING speech, or never-spoke times out, capped at LocalHardCapMs (15s).
                // The release path decodes the buffer and handles an empty result gracefully.
                bool isLocalSession = _localSttActive;
                if (isLocalSession)
                {
                    long nowL = Environment.TickCount64;
                    bool speech = _speechDetected;
                    long lastSpeech = System.Threading.Volatile.Read(ref _lastSpeechTicks);
                    if (WakeSessionLogic.ShouldEndLocalUtterance(
                            speechDetected: speech,
                            msSinceSpeech: speech ? nowL - lastSpeech : 0,
                            msSinceStart: nowL - start,
                            noSpeechTimeoutMs: noSpeechTimeoutMs))
                        break;
                    continue;
                }

                bool anyFinal;
                lock (_turns) anyFinal = _turns.Count > 0;
                long lastTurn = System.Threading.Volatile.Read(ref _lastTurnTicks);
                long lastInterim = System.Threading.Volatile.Read(ref _lastInterimTicks);
                long now = Environment.TickCount64;

                if (WakeSessionLogic.ShouldEndUtterance(
                        anyFinal,
                        interimPending: lastInterim > lastTurn,
                        msSinceFinal: anyFinal ? now - lastTurn : 0,
                        msSinceStart: now - start,
                        everHeardSpeech: lastInterim != 0 || anyFinal,
                        noSpeechTimeoutMs: noSpeechTimeoutMs))
                    break;
            }

            // HAND-OFF: the listening phase is over; the release path owns the turn from here. Free the gate
            // NOW so the follow-up window this reply queues can start — the State==Idle entry check (plus the
            // dispatcher's single thread) covers re-entry for the rest of the turn.
            gateHeld = false;
            System.Threading.Interlocked.Exchange(ref _wakeGate, 0);

            // A TRULY SILENT session (no interim, no final — a false wake / unanswered follow-up window) skips
            // the full release path: its force-endpoint + transcript waits would leave the island on "Thinking"
            // for ~8s over nothing. Tear down directly instead.
            // For the LOCAL STT path, we always proceed to release (it decodes the buffer; an empty result
            // is handled there as "nothing heard" → quiet return).
            bool heardAnything;
            if (_localSttActive)
            {
                heardAnything = true; // let the release path decode and handle empty gracefully
            }
            else
            {
                lock (_turns) heardAnything = _turns.Count > 0;
                heardAnything |= System.Threading.Volatile.Read(ref _lastInterimTicks) != 0;
            }
            if (!heardAnything)
            {
                await AbortSilentSessionAsync();
                return;
            }

            await OnPushToTalkReleased();
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _wakeSessionDepth);
            if (gateHeld)
                System.Threading.Interlocked.Exchange(ref _wakeGate, 0);
        }
    }

    /// <summary>
    /// Tears a SILENT wake-style session down without the release path's transcript machinery: stop the mic,
    /// drop the ASR session, straight back to Idle — no force-endpoint waits, no "Thinking" pill, no feedback.
    /// Only called when nothing was ever heard, so there is provably nothing to process.
    /// </summary>
    private async Task AbortSilentSessionAsync()
    {
        if (State != AppState.Listening)
            return; // someone (hotkey) took the session over — let them run it

        try { _audio.Stop(); } catch (Exception ex) { Logger.Log($"[Audio] stop on silent-abort failed: {ex.Message}"); }
        _audio.AudioChunkAvailable -= OnAudioChunk;
        _audio.AudioChunkAvailable -= OnLocalAudioChunk;
        Logger.Log("[Wake] silent window closed");
        State = AppState.Idle;

        // Local STT path: cancel the buffered utterance (no network to close).
        if (_localSttActive)
        {
            _localSttActive = false;
            LocalStt?.CancelUtterance();
        }

        if (_assemblyAI != null)
        {
            await _assemblyAI.DisposeAsync();
            _assemblyAI = null;
        }
    }

    // ── Push-to-talk lifecycle ──────────────────────────────────────────────

    public async Task OnPushToTalkPressed()
    {
        // BARGE-IN: a hotkey press while the turn is still active cancels it, then starts a fresh Listening
        // session below. This covers BOTH cases through ONE path (CancelTurn) — single-sourced so a fix in one
        // never misses the other:
        //   • Speaking (audio playing) OR Processing with the reply already surfaced (_replyDelivering) — when
        //     the TTS provider is down/out of credits PlaybackStarting never fires, so the state sits in
        //     Processing while the island visibly shows the reply. This is a REDIRECT of a delivered answer, so
        //     mark the next turn (so "no — in Celsius" refines it instead of being a fresh question).
        //   • Plain Processing — the model is still reasoning or a tool is running and NO reply has surfaced
        //     yet. This used to hit the "state=Processing — ignoring" branch, leaving a long multi-round turn
        //     or slow tool UNINTERRUPTIBLE. Now it cancels too (no redirect flag — there is no answer to refine).
        // Listening is deliberately NOT barged here (a fresh press during your own listening window is handled
        // by the press/wake machinery, not a cancel).
        if (State == AppState.Speaking || State == AppState.Processing)
        {
            bool redirectingAReply = State == AppState.Speaking || _replyDelivering;
            Logger.Log(redirectingAReply
                ? "[Hotkey] Interrupting reply delivery — cancel + listen"
                : "[Hotkey] Interrupting an in-flight turn (thinking/tool) — cancel + listen");
            if (redirectingAReply)
                System.Threading.Interlocked.Exchange(ref _interruptedFlag, 1); // the next turn knows it cut a reply off
            // restoreIdle:false — we go straight to Listening below, so suppress the intermediate Idle event
            // (announcing it would collapse then re-expand the island; the original barge-in set _state directly).
            CancelTurn(restoreIdle: false); // stop every TTS player + earcons, cancel the session/announce tokens
            await Task.Delay(80);           // brief pause for the audio device to release before the new capture
        }

        if (State != AppState.Idle)
        {
            Logger.Log($"[Hotkey] Pressed but state={State} — ignoring");
            return;
        }

        Logger.Log("[Hotkey] Push-to-talk PRESSED");
        // Deliberate manual open (held hotkey, not wake-word) with nothing said yet — the ambient-open hook
        // (workstream C3a) listens for this to show its throttled, silent status peek.
        ManualOpenNoRequest?.Invoke();
        // A HELD HOTKEY (not a wake/follow-up session, which run with depth > 0) is a deliberate, explicit
        // interaction → it starts a fresh hands-free chain: clear the follow-up streak + question context.
        if (System.Threading.Volatile.Read(ref _wakeSessionDepth) == 0)
        {
            _followUpStreak = 0;
            _lastReplyWasQuestion = false;
        }
        _sessionIsFollowUp = false; // explicit press — the wake path re-marks follow-up windows after this
        State = AppState.Listening;
        Earcons?.Play(Earcon.Listen); // instant "I'm listening" — sounds before any network round-trip
        OptionsReady?.Invoke(null); // a new turn started → dismiss any pending options card (answered or moved on)
        _sessionCts = new CancellationTokenSource();

        // Create the TCS *before* audio starts so FinalTranscriptReceived can never
        // fire between our check and our subscription — the race condition is gone.
        // RunContinuationsAsynchronously prevents deadlocks if TrySetResult is called
        // from the WebSocket receive-loop thread while we're awaiting on the UI thread.
        _transcriptTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_turns) _turns.Clear();
        // Reset the turn/interim clocks so a stale interim from the PREVIOUS hold can't make this
        // release think speech is still pending.
        System.Threading.Volatile.Write(ref _lastTurnTicks, 0);
        System.Threading.Volatile.Write(ref _lastInterimTicks, 0);
        ResetProsody(); // fresh empathic-voice window for this utterance
        ResetEnergyEndpointing(); // fresh local-STT energy-endpointing window (Bug 1)

        try
        {
            _audio.Start();
        }
        catch (Exception ex)
        {
            // Fresh-machine reality: mic permission denied or no capture device. Fail LOUD and actionable
            // (the error balloon rides Logger.OnError) instead of a session that silently hears nothing.
            Logger.Error("Microphone unavailable — check Windows Settings ▸ Privacy & security ▸ Microphone, " +
                         $"and that a mic is connected. ({ex.Message})");
            State = AppState.Idle;
            // Also surface it on the island (with the error thud) — Listening flashed on for a moment, so a
            // silent revert to Idle looks like nothing happened. Mirrors the AssemblyAI-connect-failed path below.
            RaiseFeedback("microphone unavailable");
            return;
        }
        Logger.Log("[Audio] WASAPI capture started");
        _lastVoiceUseUtc = DateTime.UtcNow; // listening started — reset the idle clock

        // ── LOCAL STT PATH (Phase 2.3): bypass AssemblyAI when provider=local and model is installed ──
        // The local path has no network round-trip, no TCS machinery, no settle loops — on release we
        // simply await FinishUtteranceAsync() which decodes the buffered PCM and returns the transcript.
        bool useLocalStt = UseLocalSttForSession();
        if (useLocalStt && LocalStt is { } localStt)
        {
            _localSttActive = true;
            localStt.StartUtterance();
            _audio.AudioChunkAvailable += OnLocalAudioChunk;
            // Opportunistically pre-warm the recognizer now (no-op when already warm) so any reload
            // triggered by the idle-unload timer runs concurrently with the user's speech.
            _ = localStt.PrewarmAsync();
            Logger.Log("[ASR-local] utterance started — buffering PCM16 (local Parakeet STT)");
            return; // press complete; release path handles the rest
        }
        else if (useLocalStt && LocalStt is null)
        {
            // Local STT selected but service not yet wired (model install in progress or just started).
            // Fall through to AssemblyAI if available, else surface the "download the model" message.
            if (string.IsNullOrWhiteSpace(_settings.AssemblyAiApiKey))
            {
                Logger.Log("[ASR-local] local model not yet installed and no AssemblyAI key — kicking off model install");
                try { _audio.Stop(); } catch (Exception ex) { Logger.Log($"[Audio] stop on model-install fallback failed: {ex.Message}"); }
                State = AppState.Idle;
                RaiseFeedback("Downloading the free voice model — speak again in a moment");
                // Fire-and-forget: the download will complete in the background; App wires LocalStt once done.
                // Progress is surfaced to the island (throttled to ~10% steps) so the ~640MB one-time pull is visible.
                _ = Axon.Perception.LocalSttService.EnsureInstalledAsync(
                    progress: SttDownloadProgress(), ct: System.Threading.CancellationToken.None);
                return;
            }
            Logger.Log("[ASR-local] local model not installed — falling back to AssemblyAI (add AssemblyAI key to Settings)");
            // Fall through to AssemblyAI path below.
        }

        // ── ASSEMBLYAI PATH (streaming, event-driven) ────────────────────────────────────────────────
        _localSttActive = false;
        _assemblyAI = _sttFactory();
        _assemblyAI.InterimTranscriptReceived += text =>
        {
            Logger.Log($"[ASR] Interim: {text}");
            // Mark that un-finalized speech exists (an interim arrived). The release path compares this
            // against _lastTurnTicks to decide whether to wait for a force-endpoint-flushed final turn.
            if (!string.IsNullOrWhiteSpace(text))
                System.Threading.Volatile.Write(ref _lastInterimTicks, Environment.TickCount64);
            InterimTranscriptReceived?.Invoke(text);
        };
        _assemblyAI.FinalTranscriptReceived += text =>
        {
            Logger.Log($"[ASR] Final transcript: \"{text}\"");
            if (!string.IsNullOrWhiteSpace(text))
            {
                lock (_turns) _turns.Add(text);
                System.Threading.Volatile.Write(ref _lastTurnTicks, Environment.TickCount64);
            }
            // Signal that at least one end_of_turn has arrived (empty = silence is fine; handled
            // as "nothing heard" at the await site). The full utterance is read from _turns later.
            _transcriptTcs?.TrySetResult(text);
        };
        // Word timing for the local prosody read (Empathic Voice) — accumulates across the turn's finals.
        // Concrete-type test: ISttProvider stays narrow (timing is an AssemblyAI v3 garnish; fakes unaffected).
        if (_assemblyAI is AssemblyAIService aai)
            aai.TurnTimingReceived += (words, ms) =>
            {
                System.Threading.Interlocked.Add(ref _turnWords, words);
                System.Threading.Interlocked.Add(ref _turnSpokenMs, ms);
            };
        // When the socket closes (cleanly or via 3006 error) without a final Turn,
        // unblock the TCS immediately so we don't wait 5+ seconds for a timeout.
        _assemblyAI.ReceiveLoopEnded += () => _transcriptTcs?.TrySetResult("");

        try
        {
            Logger.Log("[ASR] Connecting to AssemblyAI...");
            await _assemblyAI.ConnectAsync(_sessionCts.Token);
            Logger.Log("[ASR] Connected OK — streaming audio");
            _audio.AudioChunkAvailable += OnAudioChunk;
        }
        catch (Exception ex)
        {
            Logger.Error($"AssemblyAI connection failed: {ex.Message}");
            try { _audio.Stop(); } catch (Exception se) { Logger.Log($"[Audio] stop on connect-fail failed: {se.Message}"); }
            State = AppState.Idle;
            RaiseFeedback("couldn't connect");
        }
    }

    // ── Local STT helpers ──────────────────────────────────────────────────

    /// <summary>
    /// Returns true when this session should use the local Parakeet STT path.
    /// True when SttProvider="local" AND (model is installed OR LocalStt has been assigned).
    /// Falls back to AssemblyAI when model is absent but a key exists (with a hint).
    /// </summary>
    private bool UseLocalSttForSession()
    {
        if (!string.Equals(_settings.SttProvider, "local", StringComparison.OrdinalIgnoreCase))
            return false;
        // The service is non-null only when the model is installed (App assigns it post-install).
        return LocalStt is not null || Axon.Perception.LocalSttService.IsModelInstalled;
    }

    /// <summary>Audio-chunk handler for the LOCAL STT path — feeds PCM16 to the buffer without blocking.</summary>
    private void OnLocalAudioChunk(byte[] pcm16) { if (_localSttActive) LocalStt?.AcceptAudio(pcm16, pcm16.Length); }

    public async Task OnPushToTalkReleased()
    {
        Logger.Log($"[Hotkey] Push-to-talk RELEASED (state={State})");

        if (State != AppState.Listening)
        {
            Logger.Log("[Hotkey] State is not Listening — an error occurred earlier, see log");
            return;
        }

        State = AppState.Processing;
        // Capture the live session BEFORE any await, so the empty-transcript exits below can detect a
        // barge-in that installed a NEW session and NOT clobber its Listening state back to Idle (live bug
        // 13:36: a stale wake-session release wrote Idle over a fresh press → "State is not Listening").
        var turnCts = _sessionCts!;

        // Guarded like the dictation teardown: this method is fire-and-forget from the hotkey handler
        // (MainWindow) and the wake loop, so a throwing Stop() (a mid-release device disconnect) must not
        // escape as an unobserved-task fault and wedge State forever.
        try { _audio.Stop(); } catch (Exception ex) { Logger.Log($"[Audio] stop on release failed: {ex.Message}"); }
        // Unhook whichever capture handler was registered (local or AssemblyAI path).
        _audio.AudioChunkAvailable -= OnAudioChunk;
        _audio.AudioChunkAvailable -= OnLocalAudioChunk;
        Logger.Log("[Audio] Capture stopped");

        // ── LOCAL STT RELEASE PATH ───────────────────────────────────────────────────────────────────
        // The local path has no event machinery — FinishUtteranceAsync decodes the buffer and returns
        // the transcript directly. No TCS, no force-endpoint, no settle loops — bypass ALL of that.
        if (_localSttActive && LocalStt is { } localStt)
        {
            _localSttActive = false;
            string localTranscript = "";
            try
            {
                var result = await localStt.FinishUtteranceAsync(_sessionCts!.Token).ConfigureAwait(false);
                localTranscript = result.Transcript;
                _lastVoiceUseUtc = DateTime.UtcNow; // successful decode — reset the idle clock
                if (!string.IsNullOrWhiteSpace(localTranscript))
                    Logger.Info($"Heard (local STT): \"{localTranscript}\"");
                else
                    Logger.Log("[ASR-local] nothing heard (empty transcript)");
            }
            catch (Axon.Perception.ModelNotInstalledException)
            {
                // Should not normally reach here (the press path checks IsModelInstalled), but guard it.
                Logger.Error("[ASR-local] model vanished after session started — returning to Idle");
                State = AppState.Idle;
                RaiseFeedback("Voice model unavailable — download it in Settings");
                return;
            }
            catch (OperationCanceledException)
            {
                // Barge-in during decode — the interruption path already handled the state.
                return;
            }
            catch (Exception ex)
            {
                Logger.Error($"[ASR-local] decode failed: {ex.Message}");
                State = AppState.Idle;
                RaiseFeedback("didn't catch that");
                return;
            }

            // Same directedness gates as the AssemblyAI path (wake/follow-up sessions).
            if (System.Threading.Volatile.Read(ref _wakeSessionDepth) > 0 &&
                !string.IsNullOrWhiteSpace(localTranscript) &&
                TurnDirectednessFilter.IsAmbientChatter(localTranscript, _lastReplyWasQuestion))
            {
                Logger.Log($"[Wake] ignored ambient chatter (local STT): \"{localTranscript}\"");
                localTranscript = "";
            }
            else if (_sessionIsFollowUp &&
                     !string.IsNullOrWhiteSpace(localTranscript) &&
                     TurnDirectednessFilter.QuickDirectedness(localTranscript, _lastReplyWasQuestion)
                         == TurnDirectednessFilter.HandsFreeDirectedness.NeedsCheck &&
                     HandsFreeDirectednessCheck is { } dir)
            {
                bool forAxon = true;
                try { forAxon = await dir(_lastExchange ?? "(no prior exchange)", localTranscript).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log($"[Wake] directedness check unavailable ({ex.Message}) — assuming it's for Axon"); }
                if (!forAxon)
                {
                    Logger.Log($"[Wake] follow-up speech addressed to someone else — ignored: \"{localTranscript}\"");
                    localTranscript = "";
                }
            }

            if (!string.IsNullOrWhiteSpace(localTranscript))
            {
                Earcons?.Play(Earcon.Ack);
                TranscriptConfirmed?.Invoke();
                if (!await TryFastPathAsync(localTranscript).ConfigureAwait(false))
                    await ProcessResponseAsync(localTranscript);
            }
            else
            {
                bool wakeStyle = System.Threading.Volatile.Read(ref _wakeSessionDepth) > 0;
                if (!_sessionCts!.IsCancellationRequested && !wakeStyle)
                    RaiseFeedback("didn't catch that");
                else if (wakeStyle)
                    Logger.Log("[Wake] silent local STT session — returning quietly");
                ReturnToIdleIfStillActive(turnCts); // don't clobber a barge-in's new Listening session
            }
            return; // local path handled fully
        }

        // ── ASSEMBLYAI RELEASE PATH ──────────────────────────────────────────────────────────────────
        // (unchanged from before — the event machinery, TCS, force-endpoint, settle loop)

        // M1 perception is OFF-SCREEN (files/processes/windows/stats), so we do NOT capture the
        // screen here — it would only add latency. Vision/grounding (WGC) is a later milestone;
        // the orchestrator's screenshots parameter is the seam for it.

        // Unified transcript path — the TCS was subscribed before audio started, so whether
        // end_of_turn fired while the key was held or fires now, TrySetResult already ran or will.
        // No dual code paths, no race window.
        string transcript = "";
        if (_transcriptTcs != null && _assemblyAI != null)
        {
            // Always send force-endpoint after stopping audio to finalize the in-progress turn.
            try
            {
                Logger.Log("[ASR] Sending force-endpoint...");
                await _assemblyAI.FinalizeAsync(_sessionCts!.Token);
            }
            catch (Exception ex)
            {
                Logger.Log($"[ASR] FinalizeAsync failed (non-fatal): {ex.Message}");
            }

            // Ensure at least one end_of_turn has arrived; retry one more force-endpoint if slow.
            bool heard = false;
            try
            {
                await _transcriptTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), _sessionCts!.Token);
                heard = true;
            }
            catch (TimeoutException)
            {
                Logger.Log("[ASR] No transcript after 5s — retrying with second force-endpoint...");
                try
                {
                    await _assemblyAI.FinalizeAsync(_sessionCts!.Token);
                    await _transcriptTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), _sessionCts!.Token);
                    heard = true;
                }
                catch (TimeoutException) { Logger.Error("[ASR] No transcript after 8s total — giving up"); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Logger.Error($"[ASR] Retry error: {ex.Message}"); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Error($"[ASR] Transcription error: {ex.Message}"); }

            if (heard)
            {
                // A push-to-talk hold yields MULTIPLE AssemblyAI turns — it endpoints on every pause —
                // and the user is usually STILL SPEAKING the final sentence when they release. That
                // last turn's end_of_turn only arrives ~250-400ms AFTER our force-endpoint, so we must:
                //   (a) if speech is still un-finalized (an interim landed after the last final turn),
                //       WAIT for the force-endpoint to flush one more final turn (≤1.6s), THEN
                //   (b) settle briefly to catch any further quick turns.
                // Without (a) the user's last sentence is silently dropped — the cutoff bug.
                try
                {
                    // (a) Wait for the in-flight turn to finalize, but ONLY if the user was mid-sentence.
                    if (System.Threading.Volatile.Read(ref _lastInterimTicks) >
                        System.Threading.Volatile.Read(ref _lastTurnTicks))
                    {
                        int finalsBefore;
                        lock (_turns) finalsBefore = _turns.Count;
                        // 900ms cap (speed pack, was 1600): the real force-endpoint flush lands in 250-400ms
                        // measured — 900 is >2x headroom while halving the worst-case stall.
                        long deadline = Environment.TickCount64 + 900;
                        while (Environment.TickCount64 < deadline)
                        {
                            int now;
                            lock (_turns) now = _turns.Count;
                            if (now > finalsBefore)
                                break; // the in-flight turn finalized — the last sentence is captured
                            await Task.Delay(40, _sessionCts!.Token);
                        }
                    }

                    // (b) Quiet-settle: keep waiting while turns are still arriving (<200ms since the
                    //     last one), capped ~0.8s, so a rapid multi-turn burst is joined whole.
                    long cap = Environment.TickCount64 + 800;
                    while (Environment.TickCount64 < cap &&
                           Environment.TickCount64 - System.Threading.Volatile.Read(ref _lastTurnTicks) < 200)
                    {
                        await Task.Delay(50, _sessionCts!.Token);
                    }
                }
                catch (OperationCanceledException) { }

                lock (_turns) transcript = string.Join(" ", _turns).Trim();

                // DIRECTEDNESS GATE — wake/follow-up sessions ONLY (a held hotkey is explicit intent, never gated).
                // A hands-free window routinely catches speech that isn't for Axon: a backchannel to someone else
                // ("yeah", "hmm"), an aside, laughter. Acting on it makes Axon answer the room AND chain another
                // follow-up — the runaway loop. If the utterance is pure chatter (and Axon's last reply didn't
                // invite a one-word answer), drop it here: no Ack, no $-spending LLM call, straight back to Idle —
                // and because ProcessResponseAsync never runs, the follow-up chain STOPS (the loop dies).
                if (System.Threading.Volatile.Read(ref _wakeSessionDepth) > 0 &&
                    !string.IsNullOrWhiteSpace(transcript) &&
                    TurnDirectednessFilter.IsAmbientChatter(transcript, _lastReplyWasQuestion))
                {
                    Logger.Log($"[Wake] ignored ambient chatter (not addressed to Axon): \"{transcript}\"");
                    transcript = "";
                }
                // SEMANTIC LAYER — FOLLOW-UP windows only: the all-filler gate can't catch the owner resuming a
                // REAL conversation with a person in the room (full sentences, content words). Fast lexical
                // shapes (question/command/continuation/answer-to-Axon's-question) pass instantly; anything
                // ambiguous goes to a tiny no-tools LLM check (~$0.0002 — far cheaper than the misfired full
                // turn it prevents, which could even ACT on overheard speech). Fail-open: a classifier error
                // never eats a command. A drop also ends the hands-free chain — the conversation moved on.
                else if (_sessionIsFollowUp &&
                         !string.IsNullOrWhiteSpace(transcript) &&
                         TurnDirectednessFilter.QuickDirectedness(transcript, _lastReplyWasQuestion)
                             == TurnDirectednessFilter.HandsFreeDirectedness.NeedsCheck &&
                         HandsFreeDirectednessCheck is { } directedness)
                {
                    bool forAxon = true;
                    try
                    {
                        forAxon = await directedness(_lastExchange ?? "(no prior exchange)", transcript)
                            .WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"[Wake] directedness check unavailable ({ex.Message}) — assuming it's for Axon");
                    }
                    if (!forAxon)
                    {
                        Logger.Log($"[Wake] follow-up speech addressed to someone else — ignored: \"{transcript}\" " +
                                   "(hands-free chain stops; say the wake word to re-engage)");
                        transcript = "";
                    }
                }

                if (!string.IsNullOrWhiteSpace(transcript))
                {
                    Logger.Info($"Heard: \"{transcript}\"");
                    Earcons?.Play(Earcon.Ack); // the instant acknowledgment — "got it" before the model answers
                    TranscriptConfirmed?.Invoke();
                }
            }
        }

        // Dispose the ASR session NOW — its job ended the moment the transcript settled. It must NOT be
        // disposed after ProcessResponseAsync: the FOLLOW-UP window opens inside that call and assigns a brand-
        // new client to _assemblyAI, and the old tail-dispose then killed the new session's WebSocket
        // mid-connect ("AssemblyAI connection failed: A task was canceled" — the window that closed in 200ms).
        if (_assemblyAI != null)
        {
            await _assemblyAI.DisposeAsync();
            _assemblyAI = null;
        }

        if (!string.IsNullOrWhiteSpace(transcript))
        {
            // FAST PATH FIRST: a known command (play/pause/volume/open/lock/screenshot/time/date/reminder) runs
            // through the §12 gate with ZERO LLM calls and a canned reply. Anything it can't fully handle returns
            // false and the normal LLM path takes over with the SAME transcript (no double-handling).
            if (!await TryFastPathAsync(transcript).ConfigureAwait(false))
                await ProcessResponseAsync(transcript);
        }
        else
        {
            Logger.Log("[Pipeline] No transcript — returning to Idle");
            // Show feedback if the session ended cleanly but with no usable speech — i.e. not a user
            // cancellation, and feedback not already shown by a timeout catch. EXCEPT for a silent WAKE
            // session / follow-up window: a false fire or an unanswered window must die quietly, not nag.
            bool wakeStyle = System.Threading.Volatile.Read(ref _wakeSessionDepth) > 0;
            if (!_sessionCts!.IsCancellationRequested && !wakeStyle)
                RaiseFeedback("didn't catch that");
            else if (wakeStyle)
                Logger.Log("[Wake] silent wake session — returning quietly");
            ReturnToIdleIfStillActive(turnCts); // don't clobber a barge-in's new Listening session
        }
    }

    private void OnAudioChunk(byte[] pcm16)
    {
        _ = _assemblyAI?.SendAudioAsync(pcm16);
    }

    // ── FAST PATH (tier-0/1, no LLM) ─────────────────────────────────────────

    /// <summary>
    /// Attempts to handle this turn through the no-LLM fast path. Returns true when the router matched a known
    /// command AND it was fully resolved here (executed through the §12 gate + spoken) — the caller then skips the
    /// orchestrator entirely (ZERO LLM calls). Returns false to FALL THROUGH to the normal LLM path: fast path off
    /// / not wired, no match, ambiguity, an unmet precondition, or a tool that ERRORED (the LLM re-runs the
    /// original transcript against fresh state). Designed to feel INSTANT — no Thinking state, just a brief acting
    /// beat (State stays Processing) → spoken reply → Done.
    ///
    /// <para><b>Confirmation:</b> none of the allowlisted intents trigger the §12 confirmation gate today
    /// (Spotify/volume/media/screenshot/launch/reminder declare <c>RequiresConfirmation=false</c>; <c>power_state</c>
    /// is only ever routed with <c>action=lock</c>, which its <see cref="IConditionalConfirmation"/> exempts). If
    /// one ever did, <see cref="FastPathExecute"/> runs the SAME gate pipeline as the LLM loop, so the island
    /// confirm-card flow would fire normally and a deny would surface as an error → LLM fall-through — verified by
    /// reuse, not duplicated.</para>
    ///
    /// <para><b>Error fall-through &amp; side effects:</b> when a fast-path tool returns an error we fall through to
    /// the FULL LLM path with the ORIGINAL transcript and DO NOT record any history. This is safe even if the tool
    /// already had a side effect: an allowlisted action that failed cleanly with an error result leaves the system
    /// in a fresh, observable state, and the LLM (which the user expects to "just handle it") sees that state and
    /// re-plans — exactly the recovery behavior the model already does for its own failed tool calls.</para>
    /// </summary>
    private async Task<bool> TryFastPathAsync(string transcript)
    {
        if (!_settings.EnableFastPath || FastRouter is not { } router || FastPathExecute is not { } execute)
            return false; // fast path off or not wired → LLM path

        long t0 = Environment.TickCount64;
        var ctx = new FastPathContext { SpotifyConfigured = IsSpotifyConfigured?.Invoke() ?? false };
        FastRouteResult? route = router.TryRoute(transcript, ctx);
        long matchMs = Environment.TickCount64 - t0;

        if (route is null)
        {
            Logger.Log("[FastPath] no match — LLM path");
            return false;
        }

        // ── Locally-answered intent (time/date): no tool, just speak the canned reply. ──
        if (route.ToolName is null)
        {
            string localReply = string.IsNullOrWhiteSpace(route.TemplateReply) ? "Done." : route.TemplateReply;
            Logger.Log($"[FastPath] tier={route.Tier} intent={route.IntentName} matched in {matchMs}ms; answered locally");
            RecordFastPathTurn?.Invoke(transcript, localReply); // history coherence for LLM follow-ups
            await DeliverReplyAsync(transcript, localReply).ConfigureAwait(false);
            return true;
        }

        // ── Tool intent: execute through the SAME §12 gate pipeline (no LLM). ──
        lock (_turnTools) _turnTools.Clear(); // fresh turn — start the episodic tool tally (RaiseActionActivity fills it)
        ArmEmpathicVoice();                    // match the LLM path: classify how they sounded before speaking

        GatedToolResult result;
        try
        {
            result = await execute(route.ToolName, route.ArgsJson, _sessionCts!.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return true; // barge-in during the action — handled by the interruption path
        }
        catch (Exception ex)
        {
            // An unexpected failure invoking the gated tool — treat like a tool error and fall through to the LLM.
            Logger.Error($"[FastPath] execute threw for {route.IntentName} ({route.ToolName}): {ex.Message} — falling through to LLM path");
            return false;
        }
        long execMs = Environment.TickCount64 - t0 - matchMs;

        if (result.IsError)
        {
            // Fall through to the FULL LLM path (see the method remarks on side effects). No history recorded.
            Logger.Log($"[FastPath] tier={route.Tier} intent={route.IntentName} matched in {matchMs}ms; executed in {execMs}ms — ERROR ({result.Content}); falling through to LLM path");
            return false;
        }

        // Choose the spoken reply: speak the tool result verbatim only when it is trusted, non-error, and short;
        // otherwise the curated TemplateReply (always voice-friendly). Empty TemplateReply ⇒ "Done.".
        string reply = (route.ReplyStrategy == ReplyStrategy.UseToolResult
                        && !result.ContentIsUntrusted
                        && !string.IsNullOrWhiteSpace(result.Content)
                        && result.Content.Length <= MaxSpokenToolResultChars)
            ? result.Content.Trim()
            : (string.IsNullOrWhiteSpace(route.TemplateReply) ? "Done." : route.TemplateReply);

        Logger.Log($"[FastPath] tier={route.Tier} intent={route.IntentName} matched in {matchMs}ms; executed in {execMs}ms");
        RecordFastPathTurn?.Invoke(transcript, reply); // history coherence for LLM follow-ups
        // captureEpisode:true mirrors the LLM path; SnapshotTurnTools picks up the tool name via RaiseActionActivity.
        await DeliverReplyAsync(transcript, reply).ConfigureAwait(false);
        return true;
    }

    // ── Reason (tool loop) + TTS ────────────────────────────────────────────

    private async Task ProcessResponseAsync(string transcript)
    {
        lock (_turnTools) _turnTools.Clear(); // fresh turn — start a new episodic tool tally
        ArmEmpathicVoice(); // classify how they sounded BEFORE the prewarm snapshots voice_settings

        // Streaming TTS is EXPERIMENTAL + opt-in: try it when enabled, but it falls back to the proven
        // non-streaming path on any failure, and that path is the default — so the core voice loop is never at risk.
        if (_settings.EnableStreamingTts)
        {
            if (await TryProcessResponseStreamingAsync(transcript).ConfigureAwait(false))
                return;
            // streaming declined/failed BEFORE speaking → fall through to the normal path
        }
        await ProcessResponseNonStreamingAsync(transcript).ConfigureAwait(false);
    }

    /// <summary>
    /// Streaming path: speaks ONLY the FINAL reply over the ElevenLabs WebSocket, split into sentences so audio
    /// pipelines (sentence 1 generates while we hand over the rest). It deliberately does NOT voice the model's
    /// intermediate tool-round text — that "thinking aloud" preamble must never be spoken, and streaming it live
    /// made the audio diverge from (and run on past) the island's final-reply text and overlap across rounds.
    /// Always returns true (it fully handles the turn: speaks via the WS, falls back to HTTP, surfaces an error,
    /// or has nothing to say); the bool is kept for the dispatcher contract.
    /// </summary>
    private async Task<bool> TryProcessResponseStreamingAsync(string transcript)
    {
        Logger.Log($"[Reason] Handling: \"{transcript}\" (streaming TTS)");

        // PREWARM the TTS socket while the model reasons: its TLS handshake + init (~300-450ms measured) ride
        // under the LLM round instead of delaying first audio. Fire-and-forget; failure ⇒ lazy-open as before.
        _ = _streamingTts.PrewarmAsync(_sessionCts!.Token);

        string reply;
        try
        {
            LastRequestText = transcript; reply = await _orchestrator.RunAsync(transcript, screenshots: null, _sessionCts!.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Deliberately quiet for the USER, but never invisible in the log — two of these in a
            // row look like "Axon silently ignored me" without this line (observed live 12:09).
            Logger.Log("[Reason] turn cancelled (user interrupted / re-asked)");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"Reasoning error: {ex.Message}");
            RaiseFeedback(Axon.Reasoning.LlmErrorClassifier.Classify(ex).SpokenMessage);
            State = AppState.Idle;
            return true;
        }

        Logger.Log($"[Reason] Reply: \"{reply}\"");
        if (string.IsNullOrWhiteSpace(reply))
        {
            State = AppState.Idle;
            return true;
        }

        // Surface the final reply on the island BEFORE playback, then speak EXACTLY that text — so the spoken
        // audio and the island text are identical.
        _lastReplyWasQuestion = reply.TrimEnd().EndsWith('?'); // lets a bare "yes/no" follow-up through the gate
        _lastExchange = BuildExchangeSummary(transcript, reply); // context for the follow-up directedness check
        ReplyReady?.Invoke(reply);
        _replyDelivering = true; // from here until Idle, the hotkey may barge in even if audio never starts
        if (_proactiveTurn) ProactiveNotify?.Invoke("Axon", reply); // scheduled/briefing turn → push to phone
        CaptureEpisodeSafely(transcript, reply); // episodic digest of this turn (off the hot path)

        // Capture THIS turn's session token so the terminal Idle write below can't clobber a barge-in that
        // started a fresh Listening session while we were speaking (the continuation resumes off the UI thread).
        var turnCts = _sessionCts!;
        bool startedSpeaking = false;
        void OnStart() => startedSpeaking = true;

        // QUOTA BACKOFF: a recent out-of-credits 401 means the WS would sit silent for the 6s first-audio
        // watchdog and the HTTP retry would 401 again — skip both and let the free local voice answer NOW.
        if (LocalTts is { } backup && DateTime.UtcNow < _elevenLabsBackoffUntil)
        {
            Logger.Log("[TTS] ElevenLabs in quota backoff — speaking with the local backup voice");
            backup.PlaybackStarting += OnStart;
            try { await backup.SpeakAsync(ToSpokenReply(reply), _sessionCts!.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* barge-in */ }
            catch (Exception ex)
            {
                Logger.Error($"[TTS-local] {ex.Message}");
                RaiseFeedback("Voice playback failed — reply is on screen");
            }
            finally { backup.PlaybackStarting -= OnStart; }
        }
        else
        {
            var channel = System.Threading.Channels.Channel.CreateUnbounded<string>();
            _streamingTts.PlaybackStarting += OnStart;
            try
            {
                // The WS opens lazily on the first chunk; feed the reply split into sentences for pipelined audio.
                Task speakTask = _streamingTts.SpeakStreamAsync(channel.Reader, _sessionCts!.Token);
                var buffer = new SentenceBuffer();
                foreach (string sentence in buffer.Append(ToSpokenReply(reply)))
                    channel.Writer.TryWrite(sentence);
                string? tail = buffer.Flush();
                if (!string.IsNullOrWhiteSpace(tail))
                    channel.Writer.TryWrite(tail!);
                channel.Writer.TryComplete();

                try { await speakTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* barge-in */ }
                catch (Exception ex)
                {
                    // If audio had ALREADY started, a mid-stream WS drop means the TAIL of the reply went unspoken
                    // (the full text is still on the island via ReplyReady). Log that distinctly from the
                    // never-started case (which falls back to HTTP below) so it's diagnosable.
                    Logger.Error(startedSpeaking
                        ? $"[TTS-stream] stream dropped AFTER audio began — the rest of the reply may be unspoken (it's on the island): {ex.Message}"
                        : $"[TTS-stream] {ex.Message}");
                }

                // If the WS produced NO audio (threw, or closed before speaking), fall back to the proven HTTP path
                // so the reply is always heard. Skip on a barge-in cancel.
                if (!startedSpeaking && !_sessionCts!.IsCancellationRequested)
                {
                    Logger.Log("[TTS-stream] no audio from the stream — falling back to HTTP playback for this reply");
                    try { await _tts.SpeakAsync(ToSpokenReply(reply), _sessionCts!.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex2)
                    {
                        Logger.Error($"TTS fallback failed: {ex2.Message}");
                        await SpeakWithLocalBackupAsync(reply, ex2.Message, OnStart).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _streamingTts.PlaybackStarting -= OnStart;
            }
        }
        _replyDelivering = false; // the turn settled — hotkey presses are fresh sessions again
        if (startedSpeaking && !turnCts.IsCancellationRequested)
            Earcons?.Play(Earcon.Done); // the streamed reply finished naturally (not a barge-in)
        ReturnToIdleIfStillActive(turnCts);
        if (startedSpeaking)
            OpenFollowUpWindowIfEnabled(turnCts);
        return true;
    }

    /// <summary>
    /// Arms the ElevenLabs quota backoff for a far-future date so the local backup voice is used as primary
    /// for this session. Called at startup when there is no ElevenLabs key, so every turn goes directly to
    /// the free local voice without attempting a doomed ElevenLabs round-trip first.
    /// The backoff is not persisted — it resets on every restart. If the user later adds an ElevenLabs key
    /// and restarts, the backoff is not armed and ElevenLabs leads again.
    /// </summary>
    public void ArmLocalTtsPrimary()
    {
        _elevenLabsBackoffUntil = DateTime.UtcNow.AddYears(10); // effectively permanent for this session
    }

    /// <summary>
    /// The LAST link of the voice chain, after the ElevenLabs WS *and* its HTTP retry both failed: speak the
    /// reply with the free offline backup voice, arm the quota backoff (so the NEXT turns go local instantly
    /// instead of re-running the 6s watchdog into another 401), and tell the user what happened ONCE — the
    /// silence itself was the confusing part ("why isn't axon speaking?"). With no backup configured, the
    /// reply stays readable on the island and the error peek explains why it wasn't heard.
    /// </summary>
    private async Task<bool> SpeakWithLocalBackupAsync(string reply, string failureMessage, Action onStart)
    {
        bool quota = IsTtsQuotaError(failureMessage);
        if (quota)
            _elevenLabsBackoffUntil = DateTime.UtcNow + ElevenLabsQuotaBackoff;

        bool spokeLocal = false;
        if (LocalTts is { } local)
        {
            Logger.Log("[TTS] speaking with the local backup voice");
            local.PlaybackStarting += onStart;
            try
            {
                await local.SpeakAsync(ToSpokenReply(reply), _sessionCts!.Token).ConfigureAwait(false);
                spokeLocal = true;
            }
            catch (OperationCanceledException) { return false; } // barge-in — the user moved on; no notice
            catch (Exception ex) { Logger.Error($"[TTS-local] backup voice failed too: {ex.Message}"); }
            finally { local.PlaybackStarting -= onStart; }
        }

        // One clear notice on the TRANSITION into degraded voice; the backoff path stays quiet afterwards.
        if (quota && spokeLocal)
            RaiseFeedback("ElevenLabs is out of credits — using the free backup voice");
        else if (!spokeLocal)
            RaiseFeedback(quota
                ? "Voice is out of ElevenLabs credits — reply is on screen"
                : "Voice playback failed — reply is on screen");
        return spokeLocal;
    }

    /// <summary>Reply audio for the phone: the bytes + their media type (so the PWA picks the right data URL).</summary>
    public sealed record PhoneAudio(byte[] Bytes, string Mime)
    {
        public static readonly PhoneAudio None = new(Array.Empty<byte>(), "audio/wav");
    }

    /// <summary>
    /// Synthesizes a phone reply to AUDIO BYTES, mirroring the desk voice's fallback ORDER so the phone is voiced
    /// by exactly what the desk uses: ElevenLabs MP3 ONLY when it is the healthy primary (a key is wired AND the
    /// quota backoff is NOT active — the same backoff <see cref="ArmLocalTtsPrimary"/> sets for TtsProvider=local
    /// or a missing key), otherwise the FREE local voice's WAV via <see cref="IWavTts"/> on the SAME engine the
    /// desk uses (no second model, no PC playback). The phone is NEVER silently voiceless: if every synthesis
    /// path fails or is unavailable, this returns <see cref="PhoneAudio.None"/> (empty bytes) and the caller still
    /// renders the text reply. On an ElevenLabs quota 401 it arms the backoff so subsequent phone turns go
    /// straight to local (no doomed round-trip), exactly like the reply path.
    /// </summary>
    public async Task<PhoneAudio> SynthesizeForPhoneAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return PhoneAudio.None;

        bool elevenLabsPrimaryHealthy =
            RemoteElevenLabsSynth is not null && DateTime.UtcNow >= _elevenLabsBackoffUntil;

        // PRIMARY: ElevenLabs MP3, but only when it is the healthy primary (matches the desk's lead voice).
        if (elevenLabsPrimaryHealthy)
        {
            try
            {
                byte[] mp3 = await RemoteElevenLabsSynth!(text, ct).ConfigureAwait(false);
                if (mp3.Length > 0)
                    return new PhoneAudio(mp3, "audio/mpeg");
                Logger.Log("[Remote] ElevenLabs returned no audio — falling back to the local voice for the phone");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // On a quota 401, arm the backoff so the next phone turns skip the doomed ElevenLabs round-trip.
                if (IsTtsQuotaError(ex.Message))
                    _elevenLabsBackoffUntil = DateTime.UtcNow + ElevenLabsQuotaBackoff;
                Logger.Log($"[Remote] ElevenLabs phone synth failed ({ex.Message}) — using the local voice for the phone");
            }
        }

        // FALLBACK (and the local-first DEFAULT): the active local voice as WAV bytes, reusing its loaded engine.
        if (LocalTts is IWavTts wav)
        {
            try
            {
                byte[] bytes = await wav.GenerateWavAsync(text, ct).ConfigureAwait(false);
                if (bytes.Length > 0)
                    return new PhoneAudio(bytes, "audio/wav");
                Logger.Log("[Remote] local voice produced no WAV for the phone — reply is text-only this turn");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Logger.Error($"[Remote] local phone WAV synth failed: {ex.Message}"); }
        }
        else if (!elevenLabsPrimaryHealthy)
        {
            // No local WAV engine AND ElevenLabs isn't the healthy primary — the phone simply gets text this turn.
            Logger.Log("[Remote] no voice available for the phone (no local engine, ElevenLabs not primary) — text-only reply");
        }

        return PhoneAudio.None; // never throws past here — the text reply already landed on the phone
    }

    /// <summary>
    /// Opens the hands-free FOLLOW-UP window after a reply completed NATURALLY: the mic re-opens for ~4s so
    /// "…and tomorrow?" chains without the hotkey or wake word. Runs the SAME wake-session machinery (listen
    /// earcon, island Listening, natural-end monitor, silent close) with the shorter no-speech budget — and like
    /// the wake path it MUST run on the UI Dispatcher (TTS continuations resume on pool threads; the session
    /// fields are single-threaded). Skipped after barge-ins (the user is already driving) and when disabled.
    /// </summary>
    private void OpenFollowUpWindowIfEnabled(CancellationTokenSource turnCts)
    {
        if (!_settings.EnableFollowUpWindow)
            return;
        if (!ReferenceEquals(_sessionCts, turnCts) || turnCts.IsCancellationRequested)
            return; // barged-in / superseded — a new interaction is already underway

        // DIRECTEDNESS GUARDS: don't re-open the mic when what it would hear isn't addressed to Axon —
        // active media (lyrics become "commands"), a turn that JUST started playback (the song begins right
        // after the reply, before SMTC reports it), or another app holding the mic (the user is on a call and
        // keeps talking — to the call). The wake word remains the explicit way through all three.
        List<string> turnTools;
        lock (_turnTools) turnTools = new List<string>(_turnTools);
        string? skip = WakeSessionLogic.FollowUpSkipReason(
            turnTools, IsMediaPlaying?.Invoke() == true, IsMicInUseElsewhere?.Invoke() == true);
        if (skip is not null)
        {
            Logger.Log($"[Wake] follow-up window skipped — {skip}");
            return;
        }

        // ANTI-LOOP: bound how many follow-ups auto-chain before requiring a fresh wake. A real follow-up
        // exchange is short; an unbounded chain is the "keeps answering until I go silent" loop (e.g. people
        // talking nearby in full sentences the chatter-gate can't catch). At the cap, stop and wait for re-wake.
        if (_followUpStreak >= WakeSessionLogic.MaxFollowUpStreak)
        {
            Logger.Log($"[Wake] follow-up streak hit {_followUpStreak} — pausing hands-free until the next wake/hotkey");
            return;
        }
        _followUpStreak++;

        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            _ = RunWakeSessionAsync(WakeSessionLogic.FollowUpNoSpeechMs));
    }

    private async Task ProcessResponseNonStreamingAsync(string transcript)
    {
        Logger.Log($"[Reason] Handling: \"{transcript}\"");

        string reply;
        try
        {
            // The reasoning plane runs the manual Claude tool-use loop: route → stream →
            // (capability/scope/spend/confirmation + audit BEFORE each tool) → dispatch the
            // read-only perception tools → tool_result → loop, returning the final spoken text.
            // M1 passes no screenshots (off-screen perception); the param is the vision seam.
            LastRequestText = transcript; reply = await _orchestrator.RunAsync(transcript, screenshots: null, _sessionCts!.Token);
        }
        catch (OperationCanceledException)
        {
            // User interrupted (pressed the hotkey again) — handled by the interruption path.
            // Quiet for the USER, visible in the log (two silent deaths in a row read as a hang).
            Logger.Log("[Reason] turn cancelled (user interrupted / re-asked)");
            return;
        }
        catch (Exception ex)
        {
            // Speak a CAUSE-SPECIFIC message (invalid key vs rate-limit vs network) instead of one opaque
            // catch-all, so the user can tell what went wrong. (The orchestrator already retried transient blips.)
            Logger.Error($"Reasoning error: {ex.Message}");
            RaiseFeedback(Axon.Reasoning.LlmErrorClassifier.Classify(ex).SpokenMessage);
            State = AppState.Idle;
            return;
        }

        Logger.Log($"[Reason] Reply: \"{reply}\"");
        await DeliverReplyAsync(transcript, reply).ConfigureAwait(false);
    }

    /// <summary>
    /// Surfaces a finished reply on the island and SPEAKS it through the proven HTTP→local-backup fallback chain,
    /// then returns to Idle and (when it spoke naturally) opens the hands-free follow-up window. Shared by the
    /// non-streaming LLM path AND the FAST PATH so a canned fast-path reply is delivered identically to an LLM one
    /// (same surfacing, episodic capture, TTS chain, barge-in/quota handling, Done earcon, follow-up window) — one
    /// implementation, no duplicate TTS logic. Episodic capture is off the hot path; callers that already recorded
    /// the turn elsewhere pass <paramref name="captureEpisode"/>=false.
    /// </summary>
    private async Task DeliverReplyAsync(string transcript, string reply, bool captureEpisode = true)
    {
        var turnCts = _sessionCts!; // captured so the terminal Idle can't clobber a barge-in's fresh session
        bool spokeNaturally = false;
        if (!string.IsNullOrWhiteSpace(reply))
        {
            // Surface the reply as re-readable text BEFORE TTS so the island shows it regardless of
            // whether/when playback starts (or fails).
            _lastReplyWasQuestion = reply.TrimEnd().EndsWith('?'); // lets a bare "yes/no" follow-up through the gate
            _lastExchange = BuildExchangeSummary(transcript, reply); // context for the follow-up directedness check
            ReplyReady?.Invoke(reply);
            _replyDelivering = true; // from here until Idle, the hotkey may barge in even if audio never starts
            if (_proactiveTurn) ProactiveNotify?.Invoke("Axon", reply); // scheduled/briefing turn → push to phone
            if (captureEpisode) CaptureEpisodeSafely(transcript, reply); // episodic digest of this turn (off the hot path)

            // State transitions to Speaking inside ElevenLabsService.PlaybackStarting
            // (right before Play()), so the spinner runs through the full HTTP fetch.
            if (LocalTts is { } backup && DateTime.UtcNow < _elevenLabsBackoffUntil)
            {
                // Quota backoff: skip the doomed ElevenLabs round-trip; the free local voice answers now.
                Logger.Log("[TTS] ElevenLabs in quota backoff — speaking with the local backup voice");
                try
                {
                    await backup.SpeakAsync(ToSpokenReply(reply), _sessionCts!.Token);
                    Earcons?.Play(Earcon.Done);
                    spokeNaturally = true;
                }
                catch (OperationCanceledException) { /* barge-in */ }
                catch (Exception ex)
                {
                    Logger.Error($"[TTS-local] {ex.Message}");
                    RaiseFeedback("Voice playback failed — reply is on screen");
                }
            }
            else
            {
                try
                {
                    await _tts.SpeakAsync(ToSpokenReply(reply), _sessionCts!.Token);
                    Logger.Log("[TTS] Playback complete");
                    Earcons?.Play(Earcon.Done); // gentle "your turn" — the reply finished naturally
                    spokeNaturally = true;
                }
                catch (OperationCanceledException)
                {
                    // Interrupted by user pressing hotkey again — normal flow
                }
                catch (Exception ex)
                {
                    Logger.Error($"TTS failed: {ex.Message}");
                    // The free backup voice is the last link; it also explains the silence if it can't.
                    spokeNaturally = await SpeakWithLocalBackupAsync(reply, ex.Message, () => { });
                    if (spokeNaturally)
                        Earcons?.Play(Earcon.Done);
                }
            }
        }

        _replyDelivering = false; // the turn settled — hotkey presses are fresh sessions again
        ReturnToIdleIfStillActive(turnCts);
        if (spokeNaturally)
            OpenFollowUpWindowIfEnabled(turnCts); // AFTER the Idle write — the window's entry check needs Idle
    }

    /// <summary>
    /// Returns to Idle ONLY if this turn's session is still the ACTIVE one. A reply's TTS continuation can
    /// resume AFTER the user barged in via the HOTKEY and a NEW Listening session started (different
    /// <c>_sessionCts</c>); writing Idle then would wrongly drop the fresh session, so we no-op in that case.
    ///
    /// <para>Cancellation alone does NOT skip the Idle write: island tap-to-stop cancels the session WITHOUT
    /// starting a new one (same <c>_sessionCts</c> reference), and skipping Idle there left the companion
    /// wedged in Processing forever — every later hotkey press logged "state=Processing — ignoring" (live
    /// incident 2026-06-09). Replaced-reference is the precise "a fresh session took over" signal;
    /// cancelled-but-still-current means "this turn ended early, nobody else owns the state" → Idle.</para>
    /// </summary>
    private void ReturnToIdleIfStillActive(CancellationTokenSource turnCts)
    {
        // The Listening guard closes the cancel→replace interleave: if a hotkey barge-in already moved the
        // companion to Listening, this stale continuation must never clobber it with Idle — even if it read
        // _sessionCts in the microseconds before the new session's CTS was swapped in.
        if (ReferenceEquals(_sessionCts, turnCts) && _state != AppState.Listening)
            State = AppState.Idle;
    }

    /// <summary>
    /// Interrupts whatever Axon is currently saying — wired to the island's tap-to-stop
    /// (<c>StopSpeakingRequested</c>). It MUST stop BOTH playback paths: the streaming WebSocket player (the
    /// default reply path when EnableStreamingTts is on) AND the non-streaming HTTP TTS, and cancel the session +
    /// announce tokens so an in-flight streaming/announce speak loop ends. Previously it only stopped <c>_tts</c>,
    /// so a tap did nothing while a STREAMED reply (the common case) was playing — the reported "can't stop it
    /// talking by clicking the island." Mirrors the hotkey barge-in, minus starting a new listening session.
    /// </summary>
    public void StopSpeaking()
    {
        Logger.Log("[Island] tap-to-stop — interrupting playback");
        if (_state == AppState.Speaking)
            System.Threading.Interlocked.Exchange(ref _interruptedFlag, 1); // next turn = likely a redirect

        // Each stop is INDEPENDENTLY guarded (Bug 3a): one throwing stop must never skip the rest — a tap that
        // half-worked (e.g. _tts throws, so LocalTts/_streamingTts never get stopped) was the unreliable
        // tap-to-stop the owner kept hitting. Tally what was stopped so a live log proves the tap reached
        // every player.
        var stopped = new List<string>(4);
        try { Earcons?.Stop(); stopped.Add("earcons"); } catch (Exception ex) { Logger.Log($"[Island] stop earcons failed: {ex.Message}"); }
        try { _tts.StopPlayback(); stopped.Add("tts"); } catch (Exception ex) { Logger.Log($"[Island] stop tts failed: {ex.Message}"); }
        try { LocalTts?.StopPlayback(); stopped.Add("localTts"); } catch (Exception ex) { Logger.Log($"[Island] stop localTts failed: {ex.Message}"); }
        try { _streamingTts.Stop(); stopped.Add("streamingTts"); } catch (Exception ex) { Logger.Log($"[Island] stop streamingTts failed: {ex.Message}"); }
        try { _reminderSpeechCts?.Cancel(); } catch (Exception ex) { Logger.Log($"[Island] cancel announce CTS failed: {ex.Message}"); }
        try { _sessionCts?.Cancel(); } catch (Exception ex) { Logger.Log($"[Island] cancel session CTS failed: {ex.Message}"); }
        Logger.Log($"[Island] tap-to-stop — stopped: {string.Join(", ", stopped)}");

        if (_state == AppState.Speaking)
            State = AppState.Idle;     // property (not field) so the island/overlay update to Idle
    }

    /// <summary>
    /// Cancels the CURRENT turn while the model is REASONING or a tool is RUNNING (state Processing, island mode
    /// Thinking) — the gap StopSpeaking didn't cover. Wired to the island Thinking-pill tap (<c>CancelRequested</c>)
    /// and used by the hotkey barge-in branch. Mirrors <see cref="StopSpeaking"/>'s shape: stop any TTS already
    /// playing + earcons and cancel the session + announce tokens, but it does NOT start a new listening session.
    ///
    /// <para>The orchestrator's in-flight LLM stream and tool execution observe the cancelled <c>_sessionCts</c>
    /// and unwind; the turn runner's <c>catch (OperationCanceledException) { return; }</c> then leaves the state
    /// untouched (no error beat, no spoken apology — a deliberate cancel is a QUIET outcome), so THIS method is
    /// what restores Idle for the Processing/Listening case (the streaming/non-streaming continuations restore
    /// Idle themselves via ReturnToIdleIfStillActive when they reach it, but a cancel that unwinds straight out of
    /// RunAsync never reaches that). Idle is written from ANY active state — Listening (mic open, nothing said
    /// yet), Processing (thinking / tool running), or Speaking — so a tap/press always lands back at rest.</para>
    ///
    /// <para><paramref name="restoreIdle"/> is true for a STANDALONE cancel (the island Thinking-tap): the island
    /// should visibly melt back to Idle. The hotkey BARGE-IN passes false because it transitions straight to
    /// Listening immediately after — announcing the intermediate Idle would make the island collapse then re-expand
    /// (a visible flicker), so it sets the state field silently and lets the Listening write be the only event
    /// (matching the original barge-in's "set directly to avoid double-firing state events").</para>
    /// </summary>
    public void CancelTurn(bool restoreIdle = true)
    {
        Logger.Log($"[Cancel] cancelling the current turn (state={_state}, restoreIdle={restoreIdle})");

        // Each stop is INDEPENDENTLY guarded (same rationale as StopSpeaking, Bug 3a): one throwing stop must
        // never skip the rest, so a cancel always reaches every player and both cancellation tokens.
        var stopped = new List<string>(4);
        try { Earcons?.Stop(); stopped.Add("earcons"); } catch (Exception ex) { Logger.Log($"[Cancel] stop earcons failed: {ex.Message}"); }
        try { _tts.StopPlayback(); stopped.Add("tts"); } catch (Exception ex) { Logger.Log($"[Cancel] stop tts failed: {ex.Message}"); }
        try { LocalTts?.StopPlayback(); stopped.Add("localTts"); } catch (Exception ex) { Logger.Log($"[Cancel] stop localTts failed: {ex.Message}"); }
        try { _streamingTts.Stop(); stopped.Add("streamingTts"); } catch (Exception ex) { Logger.Log($"[Cancel] stop streamingTts failed: {ex.Message}"); }
        try { _reminderSpeechCts?.Cancel(); } catch (Exception ex) { Logger.Log($"[Cancel] cancel announce CTS failed: {ex.Message}"); }
        try { _sessionCts?.Cancel(); } catch (Exception ex) { Logger.Log($"[Cancel] cancel session CTS failed: {ex.Message}"); }
        Logger.Log($"[Cancel] stopped: {string.Join(", ", stopped)}");

        // A cancel ends turn delivery — clear the barge-in-eligibility flag so a later stale continuation can't
        // re-arm it. Restore Idle from any active state: through the PROPERTY for a standalone cancel (the island
        // updates to Idle), or silently via the FIELD for the barge-in (the caller writes Listening next).
        _replyDelivering = false;
        if (_state == AppState.Idle)
            return;
        if (restoreIdle)
            State = AppState.Idle;        // property → island/overlay melt to Idle
        else
            _state = AppState.Idle;       // field → no StateChanged; the caller's Listening write is the only event
    }

    // ── STT idle-unload helpers (Task 2) ────────────────────────────────────────────────────────

    /// <summary>
    /// PURE decision: should the STT recognizer be unloaded now?
    /// <list type="bullet">
    ///   <item>Returns false when <paramref name="idleMinutes"/> is 0 (feature disabled).</item>
    ///   <item>Returns false when <paramref name="isIdleState"/> is false (never fire mid-interaction).</item>
    ///   <item>Returns true when <c>now - lastUse ≥ idleMinutes</c>.</item>
    /// </list>
    /// PURE — no side effects. Unit-tested.
    /// </summary>
    internal static bool ShouldUnload(DateTime lastUse, DateTime now, int idleMinutes, bool isIdleState)
    {
        if (idleMinutes <= 0) return false;   // feature disabled
        if (!isIdleState) return false;        // never unload mid-interaction
        return (now - lastUse).TotalMinutes >= idleMinutes;
    }

    /// <summary>
    /// Wires up the idle-unload DispatcherTimer (60 s cadence). Called once by App after the companion
    /// is built and the settings are final. Safe to call more than once (subsequent calls are no-ops).
    /// </summary>
    public void StartIdleUnloadTimer()
    {
        if (_idleUnloadTimer is not null) return; // already wired

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(60),
        };
        timer.Tick += (_, _) =>
        {
            // Runs on the UI Dispatcher — same thread as all state transitions, no locking needed.
            if (LocalStt is { } stt && ShouldUnload(_lastVoiceUseUtc, DateTime.UtcNow,
                    _settings.SttIdleUnloadMinutes, _state == AppState.Idle))
            {
                stt.Unload(_settings.SttIdleUnloadMinutes);
            }
        };
        _idleUnloadTimer = timer;
        timer.Start();
    }

    public async ValueTask DisposeAsync()
    {
        _idleUnloadTimer?.Stop();
        _sessionCts?.Cancel();
        // Unwind any in-flight announcement before tearing down the gate it holds (its finally
        // tolerates a disposed gate, but cancelling first lets it exit promptly and cleanly).
        try { _reminderSpeechCts?.Cancel(); } catch { }
        _audio.Dispose();
        _tts.Dispose();
        LocalTts?.Dispose();
        LocalStt?.Dispose();
        if (_assemblyAI != null)
            await _assemblyAI.DisposeAsync();
        _sessionCts?.Dispose();
        _announceGate.Dispose();
    }
}
