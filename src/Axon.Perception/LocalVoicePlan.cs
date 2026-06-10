namespace Axon.Perception;

/// <summary>
/// PURE decision logic for which LOCAL TTS engine (Kokoro vs Piper) Axon should speak with, given the
/// user's <c>AppSettings.LocalVoice</c> choice and — for the "auto" mode — the measured Kokoro realtime
/// factor on this CPU. WPF-free and side-effect-free so the decision table is fully unit-tested.
///
/// <para>Why this exists: Kokoro int8 produces the highest-quality voice but on a slower CPU it can
/// synthesize SLOWER than realtime (live: RTF ≈ 0.7), which means first-audio waits several seconds for
/// the first sentence. Piper runs ~13–20× realtime, so the whole reply is ready in well under a second.
/// In "auto" mode Axon measures Kokoro's RTF at startup and only keeps Kokoro when it can comfortably
/// stream; otherwise it uses Piper for instant replies. "kokoro"/"piper" are explicit FORCES.</para>
/// </summary>
public enum LocalVoiceEngine { Kokoro, Piper }

public static class LocalVoicePlan
{
    /// <summary>
    /// The minimum Kokoro realtime factor (audio-seconds per wall-second) for "auto" to keep Kokoro as the
    /// streaming voice. Below this, Kokoro can't deliver first-audio fast enough on this CPU and Piper wins.
    /// 1.3 leaves comfortable headroom above 1.0 (exactly-realtime would still stutter the first sentence).
    /// </summary>
    public const double MinKokoroStreamingRtf = 1.3;

    /// <summary>PURE: is the LocalVoice setting the auto mode? (case-insensitive)</summary>
    public static bool IsAuto(string? localVoice) =>
        string.Equals(localVoice, "auto", System.StringComparison.OrdinalIgnoreCase);

    /// <summary>PURE: is the LocalVoice setting an explicit Kokoro force? (case-insensitive)</summary>
    public static bool IsExplicitKokoro(string? localVoice) =>
        string.Equals(localVoice, "kokoro", System.StringComparison.OrdinalIgnoreCase);

    /// <summary>PURE: is the LocalVoice setting an explicit Piper force? (case-insensitive)</summary>
    public static bool IsExplicitPiper(string? localVoice) =>
        string.Equals(localVoice, "piper", System.StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// PURE: the engine to use AFTER the RTF probe completes.
    /// <list type="bullet">
    ///   <item>Explicit "piper" → Piper. Explicit "kokoro" → Kokoro (no probe).</item>
    ///   <item>"auto" (or any unknown value): Kokoro only if it is installed AND its measured RTF ≥
    ///   <see cref="MinKokoroStreamingRtf"/>; otherwise Piper.</item>
    /// </list>
    /// </summary>
    /// <param name="localVoice">The AppSettings.LocalVoice value.</param>
    /// <param name="kokoroInstalled">Whether the Kokoro model is present on disk.</param>
    /// <param name="kokoroMeasuredRtf">Measured Kokoro RTF (audio-sec/wall-sec); 0 if not yet probed.</param>
    public static LocalVoiceEngine Resolve(string? localVoice, bool kokoroInstalled, double kokoroMeasuredRtf)
    {
        if (IsExplicitPiper(localVoice)) return LocalVoiceEngine.Piper;
        if (IsExplicitKokoro(localVoice)) return LocalVoiceEngine.Kokoro;

        // "auto" (and any unrecognized value, fail-safe): Kokoro only when installed AND fast enough.
        if (kokoroInstalled && kokoroMeasuredRtf >= MinKokoroStreamingRtf)
            return LocalVoiceEngine.Kokoro;
        return LocalVoiceEngine.Piper;
    }

    /// <summary>
    /// PURE: the loud one-line log the app emits when "auto" demotes Kokoro to Piper because the CPU is too
    /// slow to stream Kokoro. Centralized so the format is single-sourced + asserted in tests.
    /// </summary>
    public static string TooSlowLogLine(double kokoroMeasuredRtf) =>
        $"[TTS-local] Kokoro RTF {kokoroMeasuredRtf:0.00} too slow for streaming on this CPU — " +
        "using Piper for instant replies (override in Settings)";
}
