namespace Axon.Core;

/// <summary>How the user SOUNDED this turn — a coarse, conservative on-device prosody read.</summary>
public enum EmotionHint
{
    /// <summary>No clear signal — the default. The feature stays invisible.</summary>
    None,
    /// <summary>Fast, clipped speech — they're in a hurry. Be brief and quick.</summary>
    Rushed,
    /// <summary>Loud, high-energy speech — emphatic or agitated. Be direct and steady; don't ramble.</summary>
    Intense,
    /// <summary>Quiet, slow speech — tired or subdued. Be warm and unhurried.</summary>
    Low,
}

/// <summary>The TTS adjustment that matches an <see cref="EmotionHint"/> (deltas applied to the base voice_settings).</summary>
public readonly record struct VoiceNudge(double SpeedDelta, double StyleDelta, double StabilityDelta);

/// <summary>
/// PURE local prosody classifier — Empathic Voice's brain. Inputs are signals Axon ALREADY has on-device
/// (mic RMS peaks/means from the capture pipeline; words-per-minute from the ASR's word timestamps), so the
/// feature costs $0 and sends NOTHING new off the machine. Deliberately conservative: thresholds are wide and
/// the default is <see cref="EmotionHint.None"/> (invisible) — a wrong "you sound upset" is worse than no read.
/// </summary>
public static class ProsodyMeter
{
    // Speech RATE is gain-independent (~110-160 wpm conversational; >190 genuinely hurried; <95 subdued).
    // ENERGY is NOT — mic gain varies wildly across devices (a hot array reads ordinary speech at mean ~0.45)
    // — so energy buckets are RELATIVE to a per-user baseline the companion learns over a few turns. No
    // baseline yet ⇒ rate-only classification (never guess loudness against an absolute scale).
    internal const double RushedWpm = 190;
    internal const double SlowWpm = 95;
    internal const double IntenseVsBaseline = 1.5;  // this turn's mean ≥ 1.5× their normal = emphatic
    internal const double LowVsBaseline = 0.5;      // ≤ 0.5× their normal (and slow) = subdued
    internal const float MinSpeechMean = 0.02f;     // below this there was no real speech to judge

    /// <summary>
    /// Classifies a finished utterance against the user's OWN learned baseline. <paramref name="wordsPerMin"/>
    /// ≤ 0 = no timing (very short utterances) — rate hints skip. <paramref name="baselineMean"/> ≤ 0 = the
    /// baseline isn't learned yet — energy hints skip (rate-only until the meter has calibrated).
    /// </summary>
    public static EmotionHint Classify(float peakRms, float meanRms, double wordsPerMin, double baselineMean = 0)
    {
        bool hasEnergy = meanRms > MinSpeechMean && baselineMean > MinSpeechMean;

        // Energy first: speaking clearly above THEIR OWN normal reads as intensity regardless of rate.
        if (hasEnergy && meanRms >= baselineMean * IntenseVsBaseline)
            return EmotionHint.Intense;

        if (wordsPerMin >= RushedWpm)
            return EmotionHint.Rushed;

        if (wordsPerMin > 0 && wordsPerMin <= SlowWpm && hasEnergy && meanRms <= baselineMean * LowVsBaseline)
            return EmotionHint.Low;

        return EmotionHint.None;
    }

    /// <summary>Folds a finished turn's mean energy into the personal baseline (EMA; 0 start). Call AFTER
    /// classifying so the turn is judged against the PRIOR norm, not itself.</summary>
    public static double UpdateBaseline(double baselineMean, float turnMeanRms) =>
        turnMeanRms <= MinSpeechMean ? baselineMean :
        baselineMean <= 0 ? turnMeanRms : baselineMean * 0.8 + turnMeanRms * 0.2;

    /// <summary>One context line telling the model how to MATCH the user's state. Null for None.</summary>
    public static string? Guidance(EmotionHint hint) => hint switch
    {
        EmotionHint.Rushed =>
            "[The user sounds rushed right now — give the shortest useful answer, skip pleasantries, act fast.]",
        EmotionHint.Intense =>
            "[The user sounds emphatic or worked up — be direct, calm and concrete; no rambling, no hedging.]",
        EmotionHint.Low =>
            "[The user sounds quiet or tired — be warm and easy; keep it short and gentle, don't pile on options.]",
        _ => null,
    };

    /// <summary>The matching TTS delivery nudge (small, clamped deltas — never a different personality).</summary>
    public static VoiceNudge Nudge(EmotionHint hint) => hint switch
    {
        EmotionHint.Rushed => new VoiceNudge(SpeedDelta: +0.12, StyleDelta: -0.10, StabilityDelta: +0.05),
        EmotionHint.Intense => new VoiceNudge(SpeedDelta: +0.04, StyleDelta: -0.05, StabilityDelta: +0.10),
        EmotionHint.Low => new VoiceNudge(SpeedDelta: -0.07, StyleDelta: +0.15, StabilityDelta: -0.05),
        _ => default,
    };

    /// <summary>Words-per-minute from the ASR's word timing (0 when unusable: &lt;3 words or &lt;800ms of speech).</summary>
    public static double WordsPerMinute(int wordCount, int spokenMs) =>
        wordCount >= 3 && spokenMs >= 800 ? wordCount * 60_000.0 / spokenMs : 0;
}
