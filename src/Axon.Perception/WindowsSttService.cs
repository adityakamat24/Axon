using System.Runtime.Versioning;
using Axon.Core;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;

namespace Axon.Perception;

// ── WINDOWS BUILT-IN SPEECH: the FREE, no-key, no-download default STT ─────────────────────────────
//
// Unlike the other ISttProvider impls, the WinRT SpeechRecognizer OWNS its audio: its
// ContinuousRecognitionSession captures from the system default microphone through the Windows media
// pipeline — there is NO public API to push an external PCM buffer into it. So this service maps the
// ISttProvider contract onto that model HONESTLY:
//
//   ConnectAsync()   -> compile the predefined dictation grammar + StartAsync the continuous session
//   SendAudioAsync() -> NO-OP (the recognizer already hears the mic; the app's WASAPI capture still runs
//                       in parallel, shared-mode, only to animate the level meter + detect capture loss)
//   HypothesisGenerated -> InterimTranscriptReceived   (live partials, ~sub-second)
//   ResultGenerated     -> FinalTranscriptReceived      (one per settled utterance)
//   Completed / failure -> ReceiveLoopEnded             (+ ErrorOccurred with an actionable message)
//   FinalizeAsync()  -> StopAsync (flush the pending utterance into a final)
//   DisposeAsync()   -> CancelAsync + dispose the recognizer
//
// The WinRT boundary is abstracted behind IWindowsSpeechEngine so the event ordering + error mapping are
// unit-tested headless with a fake engine (see WindowsSttServiceTests); the real engine is a thin adapter.

/// <summary>
/// FREE, on-device streaming STT over the Windows built-in speech recognizer
/// (<see cref="Windows.Media.SpeechRecognition.SpeechRecognizer"/>). No API key, no model download. Requires
/// "Online speech recognition" to be enabled in Windows privacy settings for the predefined dictation grammar;
/// when it is off, <see cref="ConnectAsync"/> fails CLOSED with a <see cref="WindowsSpeechUnavailableException"/>
/// carrying a spoken/visible instruction to turn it on (never silent).
/// </summary>
public sealed class WindowsSttService : ISttProvider
{
    private readonly IWindowsSpeechEngine _engine;
    private int _started; // 0 → not started, 1 → started (guards a double ConnectAsync)

    public event Action<string>? InterimTranscriptReceived;
    public event Action<string>? FinalTranscriptReceived;
    public event Action? ReceiveLoopEnded;

    /// <summary>
    /// An ACTIONABLE, user-facing message for a hard speech failure (privacy consent off, no microphone,
    /// language unavailable) surfaced ASYNCHRONOUSLY during recognition. Not part of <see cref="ISttProvider"/>;
    /// the dictation wiring subscribes when the provider is a <see cref="WindowsSttService"/> and shows it as a
    /// gentle notice. Synchronous start failures are thrown from <see cref="ConnectAsync"/> instead.
    /// </summary>
    public event Action<string>? ErrorOccurred;

    /// <param name="language">
    /// Optional BCP-47 tag (e.g. "en-US"); null uses the system default speech language.
    /// </param>
    public WindowsSttService(string? language = null) : this(new RealWindowsSpeechEngine(language)) { }

    /// <summary>Test seam: inject a fake WinRT boundary so the event/state logic runs headless.</summary>
    internal WindowsSttService(IWindowsSpeechEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _engine.HypothesisGenerated += OnHypothesis;
        _engine.ResultGenerated += OnResult;
        _engine.SessionFailed += OnFailed;
        _engine.SessionCompleted += OnCompleted;
    }

    private void OnHypothesis(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            InterimTranscriptReceived?.Invoke(text);
    }

    // Fire even on empty (silence) — the release path treats "" as "nothing heard", matching AssemblyAI.
    private void OnResult(string text) => FinalTranscriptReceived?.Invoke(text ?? "");

    private void OnFailed(Exception ex)
    {
        (WindowsSpeechFailure _, string message) = WindowsSpeechErrors.Describe(ex);
        Logger.Log($"[STT-win] recognition failed: {message}");
        ErrorOccurred?.Invoke(message);
        ReceiveLoopEnded?.Invoke();
    }

    private void OnCompleted() => ReceiveLoopEnded?.Invoke();

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (System.Threading.Interlocked.Exchange(ref _started, 1) == 1)
            return; // already connected — mirror the idempotent connect of the other providers
        try
        {
            await _engine.StartAsync(ct).ConfigureAwait(false);
            Logger.Log("[STT-win] continuous dictation session started (free, on-device)");
        }
        catch (WindowsSpeechUnavailableException)
        {
            System.Threading.Volatile.Write(ref _started, 0);
            throw;
        }
        catch (OperationCanceledException)
        {
            System.Threading.Volatile.Write(ref _started, 0);
            throw;
        }
        catch (Exception ex)
        {
            System.Threading.Volatile.Write(ref _started, 0);
            throw WindowsSpeechErrors.ToException(ex);
        }
    }

    /// <summary>NO-OP: the recognizer captures the microphone itself (see the header note).</summary>
    public Task SendAudioAsync(byte[] pcm16) => Task.CompletedTask;

    public async Task FinalizeAsync(CancellationToken ct = default)
    {
        try { await _engine.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { Logger.Log($"[STT-win] finalize (stop) failed: {ex.Message}"); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _engine.CancelAsync().ConfigureAwait(false); } catch { /* best effort */ }
        try { await _engine.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
    }
}

// ── WinRT boundary (mocked in tests) ───────────────────────────────────────────────────────────────

/// <summary>
/// The thin, testable seam over the WinRT speech recognizer. The real implementation adapts
/// <see cref="Windows.Media.SpeechRecognition.SpeechRecognizer"/>; a fake drives the events in tests.
/// </summary>
internal interface IWindowsSpeechEngine : IAsyncDisposable
{
    event Action<string>? HypothesisGenerated;  // interim text
    event Action<string>? ResultGenerated;      // settled per-utterance final
    event Action<Exception>? SessionFailed;     // async failure (mapped to an actionable message)
    event Action? SessionCompleted;             // continuous session ended cleanly

    /// <summary>Starts recognition. Throws <see cref="WindowsSpeechUnavailableException"/> on a hard failure.</summary>
    Task StartAsync(CancellationToken ct);
    /// <summary>Stops recognition, flushing any pending utterance into a final result.</summary>
    Task StopAsync();
    /// <summary>Cancels recognition, dropping any pending audio.</summary>
    Task CancelAsync();
}

[SupportedOSPlatform("windows10.0.10240.0")]
internal sealed class RealWindowsSpeechEngine : IWindowsSpeechEngine
{
    private readonly string? _language;
    private SpeechRecognizer? _recognizer;

    public event Action<string>? HypothesisGenerated;
    public event Action<string>? ResultGenerated;
    public event Action<Exception>? SessionFailed;
    public event Action? SessionCompleted;

    public RealWindowsSpeechEngine(string? language) => _language = language;

    public async Task StartAsync(CancellationToken ct)
    {
        SpeechRecognizer recognizer;
        try
        {
            recognizer = string.IsNullOrWhiteSpace(_language)
                ? new SpeechRecognizer()
                : new SpeechRecognizer(new Language(_language));
        }
        catch (Exception ex)
        {
            throw WindowsSpeechErrors.ToException(ex);
        }
        _recognizer = recognizer;

        recognizer.HypothesisGenerated += (_, e) => HypothesisGenerated?.Invoke(e.Hypothesis?.Text ?? "");
        recognizer.ContinuousRecognitionSession.ResultGenerated += (_, e) =>
            ResultGenerated?.Invoke(e.Result?.Text ?? "");
        recognizer.ContinuousRecognitionSession.Completed += (_, e) =>
        {
            if (e.Status == SpeechRecognitionResultStatus.Success)
                SessionCompleted?.Invoke();
            else
                SessionFailed?.Invoke(WindowsSpeechErrors.ForStatus(e.Status));
        };

        // Compile the predefined dictation grammar (no constraints added → free-form dictation).
        SpeechRecognitionCompilationResult compile;
        try { compile = await recognizer.CompileConstraintsAsync().AsTask(ct).ConfigureAwait(false); }
        catch (Exception ex) { throw WindowsSpeechErrors.ToException(ex); }
        if (compile.Status != SpeechRecognitionResultStatus.Success)
            throw WindowsSpeechErrors.ToException(WindowsSpeechErrors.ForStatus(compile.Status));

        // Start the continuous session. Online-speech-off surfaces here as HRESULT 0x80045509.
        try { await recognizer.ContinuousRecognitionSession.StartAsync().AsTask(ct).ConfigureAwait(false); }
        catch (Exception ex) { throw WindowsSpeechErrors.ToException(ex); }
    }

    public async Task StopAsync()
    {
        SpeechContinuousRecognitionSession? session = _recognizer?.ContinuousRecognitionSession;
        if (session is null) return;
        try { await session.StopAsync().AsTask().ConfigureAwait(false); }
        catch { /* not running / already stopped */ }
    }

    public async Task CancelAsync()
    {
        SpeechContinuousRecognitionSession? session = _recognizer?.ContinuousRecognitionSession;
        if (session is null) return;
        try { await session.CancelAsync().AsTask().ConfigureAwait(false); }
        catch { /* not running / already cancelled */ }
    }

    public ValueTask DisposeAsync()
    {
        try { _recognizer?.Dispose(); } catch { /* best effort */ }
        _recognizer = null;
        return ValueTask.CompletedTask;
    }
}

// ── Error classification (pure, testable) ──────────────────────────────────────────────────────────

/// <summary>Category of a hard Windows-speech failure, so the caller can react (mostly it just shows the message).</summary>
public enum WindowsSpeechFailure
{
    PrivacyConsentRequired,
    NoMicrophone,
    LanguageUnavailable,
    NetworkRequired,
    Unknown,
}

/// <summary>
/// Thrown by <see cref="WindowsSttService.ConnectAsync"/> when Windows speech cannot start. The
/// <see cref="Message"/> is an actionable, user-facing instruction (never a raw HRESULT).
/// </summary>
public sealed class WindowsSpeechUnavailableException : Exception
{
    public WindowsSpeechFailure Reason { get; }

    public WindowsSpeechUnavailableException(WindowsSpeechFailure reason, string message, Exception? inner = null)
        : base(message, inner) => Reason = reason;
}

/// <summary>PURE mapping of WinRT speech errors (HRESULTs and result statuses) to a category + actionable message.</summary>
public static class WindowsSpeechErrors
{
    /// <summary>HRESULT surfaced when "Online speech recognition" privacy consent has not been granted.</summary>
    public const int PrivacyConsentHResult = unchecked((int)0x80045509);

    /// <summary>Maps an exception (by HRESULT, then message keywords) to a category + message.</summary>
    public static (WindowsSpeechFailure reason, string message) Describe(Exception ex)
        => ex is WindowsSpeechUnavailableException w
            ? (w.Reason, w.Message)
            : Describe(ex.HResult, ex.Message);

    /// <summary>Maps a raw HRESULT (+ optional message) to a category + actionable message.</summary>
    public static (WindowsSpeechFailure reason, string message) Describe(int hResult, string? raw = null)
    {
        if (hResult == PrivacyConsentHResult)
            return (WindowsSpeechFailure.PrivacyConsentRequired,
                "Windows online speech recognition is turned off. Turn it on in Settings, Privacy and security, " +
                "Speech, then try dictation again.");

        string m = (raw ?? "").ToLowerInvariant();
        if (m.Contains("privacy") || m.Contains("consent"))
            return (WindowsSpeechFailure.PrivacyConsentRequired,
                "Windows online speech recognition is turned off. Turn it on in Settings, Privacy and security, " +
                "Speech, then try dictation again.");
        if (m.Contains("microphone") || m.Contains("no audio") || m.Contains("capture device") || m.Contains("recording device"))
            return (WindowsSpeechFailure.NoMicrophone,
                "No microphone is available for Windows speech recognition. Connect a mic and check " +
                "Settings, Privacy and security, Microphone.");
        if (m.Contains("language") || m.Contains("locale"))
            return (WindowsSpeechFailure.LanguageUnavailable,
                "The speech language is not installed. Add it in Settings, Time and language, Speech, then retry.");
        if (m.Contains("network"))
            return (WindowsSpeechFailure.NetworkRequired,
                "Windows speech recognition could not reach the network. Check your connection, then retry.");

        return (WindowsSpeechFailure.Unknown,
            "Windows speech recognition is not available right now. You can use AssemblyAI or the local voice " +
            "model instead in Settings.");
    }

    /// <summary>Maps a WinRT <see cref="SpeechRecognitionResultStatus"/> to a synthetic exception carrying the message.</summary>
    public static WindowsSpeechUnavailableException ForStatus(SpeechRecognitionResultStatus status)
    {
        (WindowsSpeechFailure reason, string message) = status switch
        {
            SpeechRecognitionResultStatus.MicrophoneUnavailable => (WindowsSpeechFailure.NoMicrophone,
                "No microphone is available for Windows speech recognition. Connect a mic and check " +
                "Settings, Privacy and security, Microphone."),
            SpeechRecognitionResultStatus.TopicLanguageNotSupported or
            SpeechRecognitionResultStatus.GrammarLanguageMismatch => (WindowsSpeechFailure.LanguageUnavailable,
                "The speech language is not installed. Add it in Settings, Time and language, Speech, then retry."),
            SpeechRecognitionResultStatus.NetworkFailure => (WindowsSpeechFailure.NetworkRequired,
                "Windows speech recognition could not reach the network. Check your connection, then retry."),
            SpeechRecognitionResultStatus.UserCanceled => (WindowsSpeechFailure.Unknown,
                "Windows speech recognition was canceled."),
            _ => (WindowsSpeechFailure.Unknown,
                "Windows speech recognition is not available right now. You can use AssemblyAI or the local voice " +
                "model instead in Settings."),
        };
        return new WindowsSpeechUnavailableException(reason, message);
    }

    /// <summary>Wraps any WinRT/interop exception as a categorized <see cref="WindowsSpeechUnavailableException"/>.</summary>
    public static WindowsSpeechUnavailableException ToException(Exception inner)
    {
        if (inner is WindowsSpeechUnavailableException already) return already;
        (WindowsSpeechFailure reason, string message) = Describe(inner);
        return new WindowsSpeechUnavailableException(reason, message, inner);
    }
}
