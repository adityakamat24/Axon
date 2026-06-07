using Axon.Core;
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
    /// The FREE, offline backup voice (sherpa-onnx Piper — assigned by App when EnableLocalTtsFallback; null =
    /// off). Speaks whenever ElevenLabs can't: as the last link of the per-turn fallback chain, and DIRECTLY
    /// (skipping the dead WS/HTTP attempts) while the quota backoff below is active. Null-safe like Earcons.
    /// </summary>
    public ITtsProvider? LocalTts { get; set; }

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

    public event Action<AppState>? StateChanged;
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

    /// <summary>Episodic capture sink (assigned by App when EnableEpisodicMemory); null = disabled. Writes one
    /// compact digest per turn off the voice path. The Func returns the digest's persist work.</summary>
    public Action<string, string, IReadOnlyList<string>, ViewPayload?>? CaptureEpisode { get; set; }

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
        string reply;
        try
        {
            reply = await _orchestrator.RunAsync(text, screenshots: null, _sessionCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error($"[Remote] turn failed: {ex.Message}");
            State = AppState.Idle;
            return new RemoteTurnResult("Something went wrong running that — check the PC.", null);
        }
        reply = string.IsNullOrWhiteSpace(reply) ? "Done." : reply.Trim();
        CaptureEpisodeSafely(text, reply); // remote turns are first-class history
        ViewPayload? boardAfter = CurrentView;
        State = AppState.Idle;
        return new RemoteTurnResult(reply, ReferenceEquals(boardBefore, boardAfter) ? null : boardAfter);
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ── DICTATE ANYWHERE: hold the dictation hotkey, speak, release — cleaned text lands at the OS focus. ──
    // A parallel, lightweight session that reuses the idle mic + ASR factory but touches NONE of the
    // conversation state machine (it only runs from Idle; conversation always wins).
    private volatile bool _dictating;
    private ISttProvider? _dictAsr;
    private readonly List<string> _dictFinals = new();
    private TaskCompletionSource<string>? _dictTcs;

    /// <summary>True while a dictation hold is active (island chip + wake pause ride this).</summary>
    public event Action<bool>? DictationStateChanged;

    /// <summary>Cleanup brain: (rawTranscript, tone) → polished text. Set by App (router-model one-shot).</summary>
    public Func<string, string, Task<string>>? DictationCleaner { get; set; }

    public async Task OnDictationPressedAsync()
    {
        if (!_settings.EnableDictation || _dictating || State != AppState.Idle)
            return; // conversation (or another dictation) wins; dictation never preempts
        _dictating = true;
        DictationStateChanged?.Invoke(true);
        Logger.Log("[Dictate] hold started");
        lock (_dictFinals) _dictFinals.Clear();
        _dictTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _audio.Start();
            _dictAsr = _sttFactory();
            _dictAsr.FinalTranscriptReceived += text =>
            {
                if (!string.IsNullOrWhiteSpace(text))
                    lock (_dictFinals) _dictFinals.Add(text.Trim());
                _dictTcs?.TrySetResult(text);
            };
            _dictAsr.ReceiveLoopEnded += () => _dictTcs?.TrySetResult("");
            await _dictAsr.ConnectAsync(CancellationToken.None);
            _audio.AudioChunkAvailable += OnDictAudioChunk;
        }
        catch (Exception ex)
        {
            Logger.Error($"Dictation couldn't start: {ex.Message}");
            await EndDictationAsync();
        }
    }

    private void OnDictAudioChunk(byte[] pcm16) { if (_dictating) _ = _dictAsr?.SendAudioAsync(pcm16); }

    public async Task OnDictationReleasedAsync()
    {
        if (!_dictating) return;
        // The tone signal must be read while the target app still has focus.
        string tone = Core.DictationLogic.ToneFor(Axon.Actions.FocusedApp.ProcessName());
        try
        {
            _audio.AudioChunkAvailable -= OnDictAudioChunk;
            _audio.Stop();
            if (_dictAsr is { } asr)
            {
                try { await asr.FinalizeAsync(); } catch { }
                if (_dictTcs is { } tcs)
                    await Task.WhenAny(tcs.Task, Task.Delay(2500)); // settle: the force-endpoint final
            }
            string raw;
            lock (_dictFinals) raw = string.Join(" ", _dictFinals).Trim();
            if (raw.Length == 0)
            {
                Logger.Log("[Dictate] nothing heard");
                return;
            }

            string polished = raw;
            if (Core.DictationLogic.ShouldClean(raw) && DictationCleaner is { } clean)
            {
                try { polished = (await clean(raw, tone)).Trim(); }
                catch (Exception ex) { Logger.Log($"[Dictate] cleanup failed — injecting raw: {ex.Message}"); }
                if (polished.Length == 0) polished = raw;
            }

            // Inject via paste (fast + full Unicode), preserving the user's clipboard around it.
            string previous = Axon.Actions.ClipboardText.Read();
            Axon.Actions.ClipboardText.Write(polished);
            new Axon.Actions.InputInjector().PressKey("Ctrl+V");
            await Task.Delay(250);
            try { if (previous.Length > 0) Axon.Actions.ClipboardText.Write(previous); } catch { }
            Logger.Log($"[Dictate] injected {polished.Length} chars (tone={tone})");
        }
        catch (Exception ex)
        {
            Logger.Error($"Dictation failed: {ex.Message}");
        }
        finally
        {
            await EndDictationAsync();
        }
    }

    private async Task EndDictationAsync()
    {
        try { _audio.AudioChunkAvailable -= OnDictAudioChunk; } catch { }
        try { _audio.Stop(); } catch { }
        if (_dictAsr is IAsyncDisposable iad) { try { await iad.DisposeAsync(); } catch { } }
        else if (_dictAsr is IDisposable d) { try { d.Dispose(); } catch { } }
        _dictAsr = null;
        _dictTcs = null;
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
    private AppState State
    {
        get => _state;
        set
        {
            _state = value;
            Logger.Log($"[State] → {value}");
            StateChanged?.Invoke(value);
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
            AudioLevelChanged?.Invoke(level);
        };

        // Transition to Speaking only when audio literally starts, not before the HTTP fetch.
        _tts.PlaybackStarting += () => State = AppState.Speaking;
        _streamingTts.PlaybackStarting += () => State = AppState.Speaking;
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

        var cts = new CancellationTokenSource();
        _reminderSpeechCts = cts;
        try
        {
            // PlaybackStarting flips State→Speaking; we restore Idle below once playback ends.
            await _tts.SpeakAsync(spoken, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* user barged in */ }
        catch (Exception ex) { Logger.Error($"[Reminders] announce TTS failed: {ex.Message}"); }
        finally
        {
            if (ReferenceEquals(_reminderSpeechCts, cts))
                _reminderSpeechCts = null;
            cts.Dispose();
            if (_state == AppState.Speaking)
                State = AppState.Idle;
        }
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

        var cts = new CancellationTokenSource();
        _reminderSpeechCts = cts; // shared announce-speech CTS (reminders + builds): hotkey barge-in cancels it
        try
        {
            // PlaybackStarting flips State→Speaking; we restore Idle below once playback ends.
            await _tts.SpeakAsync(spoken, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* user barged in */ }
        catch (Exception ex) { Logger.Error($"[Build] announce TTS failed: {ex.Message}"); }
        finally
        {
            if (ReferenceEquals(_reminderSpeechCts, cts))
                _reminderSpeechCts = null;
            cts.Dispose();
            if (_state == AppState.Speaking)
                State = AppState.Idle;
        }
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
    public async Task SubmitCanvasAskAsync(string ask)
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
            bool heardAnything;
            lock (_turns) heardAnything = _turns.Count > 0;
            heardAnything |= System.Threading.Volatile.Read(ref _lastInterimTicks) != 0;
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

        _audio.Stop();
        _audio.AudioChunkAvailable -= OnAudioChunk;
        Logger.Log("[Wake] silent window closed");
        State = AppState.Idle;

        if (_assemblyAI != null)
        {
            await _assemblyAI.DisposeAsync();
            _assemblyAI = null;
        }
    }

    // ── Push-to-talk lifecycle ──────────────────────────────────────────────

    public async Task OnPushToTalkPressed()
    {
        // Allow pressing the hotkey while a reply is being DELIVERED — interrupt and listen again. That is
        // state Speaking (audio playing) OR Processing with the reply already surfaced (_replyDelivering):
        // when the TTS provider is down/out of credits, PlaybackStarting never fires, so the state sits in
        // Processing while the island visibly shows the reply — and the press used to hit the "ignoring"
        // branch below, leaving the user stuck staring at a silent pill they couldn't dismiss.
        if (State == AppState.Speaking || (State == AppState.Processing && _replyDelivering))
        {
            Logger.Log("[Hotkey] Interrupting reply delivery — stopping playback");
            System.Threading.Interlocked.Exchange(ref _interruptedFlag, 1); // the next turn knows it cut a reply off
            _tts.StopPlayback();
            LocalTts?.StopPlayback();     // the offline backup voice stops with the rest
            _streamingTts.Stop();         // stop the streaming WS player too (barge-in during a streamed reply)
            _reminderSpeechCts?.Cancel(); // also barge-in over a spoken reminder, if one is playing
            _sessionCts?.Cancel();
            _state = AppState.Idle; // set directly to avoid double-firing state events
            await Task.Delay(80);   // brief pause for audio device to release
        }

        if (State != AppState.Idle)
        {
            Logger.Log($"[Hotkey] Pressed but state={State} — ignoring");
            return;
        }

        Logger.Log("[Hotkey] Push-to-talk PRESSED");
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
            return;
        }
        Logger.Log("[Audio] WASAPI capture started");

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
            _audio.Stop();
            State = AppState.Idle;
            RaiseFeedback("couldn't connect");
        }
    }

    public async Task OnPushToTalkReleased()
    {
        Logger.Log($"[Hotkey] Push-to-talk RELEASED (state={State})");

        if (State != AppState.Listening)
        {
            Logger.Log("[Hotkey] State is not Listening — an error occurred earlier, see log");
            return;
        }

        State = AppState.Processing;

        _audio.Stop();
        _audio.AudioChunkAvailable -= OnAudioChunk;
        Logger.Log("[Audio] Capture stopped");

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
            State = AppState.Idle;
        }
    }

    private void OnAudioChunk(byte[] pcm16)
    {
        _ = _assemblyAI?.SendAudioAsync(pcm16);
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
            reply = await _orchestrator.RunAsync(transcript, screenshots: null, _sessionCts!.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return true; // user interrupted — handled by the interruption path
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
            try { await backup.SpeakAsync(reply, _sessionCts!.Token).ConfigureAwait(false); }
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
                foreach (string sentence in buffer.Append(reply))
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
                    try { await _tts.SpeakAsync(reply, _sessionCts!.Token).ConfigureAwait(false); }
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
                await local.SpeakAsync(reply, _sessionCts!.Token).ConfigureAwait(false);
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
            reply = await _orchestrator.RunAsync(transcript, screenshots: null, _sessionCts!.Token);
        }
        catch (OperationCanceledException)
        {
            // User interrupted (pressed the hotkey again) — handled by the interruption path.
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
            CaptureEpisodeSafely(transcript, reply); // episodic digest of this turn (off the hot path)

            // State transitions to Speaking inside ElevenLabsService.PlaybackStarting
            // (right before Play()), so the spinner runs through the full HTTP fetch.
            if (LocalTts is { } backup && DateTime.UtcNow < _elevenLabsBackoffUntil)
            {
                // Quota backoff: skip the doomed ElevenLabs round-trip; the free local voice answers now.
                Logger.Log("[TTS] ElevenLabs in quota backoff — speaking with the local backup voice");
                try
                {
                    await backup.SpeakAsync(reply, _sessionCts!.Token);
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
                    await _tts.SpeakAsync(reply, _sessionCts!.Token);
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
    /// Returns to Idle ONLY if this turn's session is still the active, non-cancelled one. A reply's TTS
    /// continuation can resume AFTER the user barged in and a NEW Listening session started (different
    /// <c>_sessionCts</c>); writing Idle then would wrongly drop the fresh session, so we no-op in that case.
    /// </summary>
    private void ReturnToIdleIfStillActive(CancellationTokenSource turnCts)
    {
        if (ReferenceEquals(_sessionCts, turnCts) && !turnCts.IsCancellationRequested)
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
        Earcons?.Stop();               // sound feedback dies with the speech
        _tts.StopPlayback();
        LocalTts?.StopPlayback();      // the offline backup voice stops with the rest
        _streamingTts.Stop();          // the streaming reply path (default) — the piece the tap was missing
        _reminderSpeechCts?.Cancel();  // also barge-in over a spoken reminder / build announcement
        _sessionCts?.Cancel();         // ends an in-flight streaming speak loop (it awaits this token)
        if (_state == AppState.Speaking)
            State = AppState.Idle;     // property (not field) so the island/overlay update to Idle
    }

    public async ValueTask DisposeAsync()
    {
        _sessionCts?.Cancel();
        _audio.Dispose();
        _tts.Dispose();
        LocalTts?.Dispose();
        if (_assemblyAI != null)
            await _assemblyAI.DisposeAsync();
        _sessionCts?.Dispose();
    }
}
