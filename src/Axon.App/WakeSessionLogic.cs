namespace Axon;

/// <summary>
/// PURE decision logic for ending a WAKE-initiated listening session (no hotkey release exists, so the session
/// must decide for itself when the user is done talking). Thresholds chosen against AssemblyAI v3 endpointing:
/// it emits end_of_turn at ~0.7-1s pauses, so the quiet window must sit ABOVE that or a slow speaker pausing
/// between sentences gets cut off mid-utterance (the Plan-agent finding that moved this from 900ms to 1400ms).
/// </summary>
internal static class WakeSessionLogic
{
    /// <summary>Quiet time after the last FINAL turn before the utterance counts as finished.</summary>
    internal const int NaturalEndQuietMs = 1400;

    /// <summary>How long a wake session waits for the user to say anything at all (false-wake budget).</summary>
    internal const int NoSpeechTimeoutMs = 8000;

    /// <summary>
    /// The hands-free FOLLOW-UP window's no-speech budget — the mic re-opens for this long after a reply so a
    /// "…and tomorrow?" chains without re-waking. Shorter than a wake session's: the user just heard the answer
    /// and either has a follow-up on the tongue or doesn't.
    /// </summary>
    internal const int FollowUpNoSpeechMs = 4000;

    /// <summary>Absolute ceiling on a wake session's listening phase (streaming AssemblyAI path with endpointing).</summary>
    internal const int HardCapMs = 30000;

    // ── LOCAL STT energy endpointing (Bug 1) ─────────────────────────────────────────────────────────────
    // The local Parakeet path is buffer-decode-on-release: no streaming partials, no server end-of-turn — so a
    // wake/follow-up session has NOTHING to tell it the user stopped talking and used to run the full HardCap
    // (30s) for a 3s utterance (live bug 17:41:42→17:42:14). We endpoint on MIC ENERGY instead: the capture
    // layer already computes a per-chunk RMS (the "[Audio] Chunk #N … RMS=" log). Speech is RMS above a noise
    // floor; the utterance ends after a stretch of sustained silence FOLLOWING speech, or never-spoke times out.

    /// <summary>RMS above this counts as speech (the live logs show silence ~0.000-0.001, speech 0.05-0.17).</summary>
    internal const float SpeechRmsFloor = 0.015f;

    /// <summary>Sustained silence AFTER speech that ends the utterance (above AssemblyAI's ~0.7-1s endpoint).</summary>
    internal const int LocalEndQuietMs = 1200;

    /// <summary>Lower hard cap for the LOCAL path: with energy endpointing 15s is ample and halves the worst case.</summary>
    internal const int LocalHardCapMs = 15000;

    /// <summary>
    /// PURE: should a LOCAL-STT wake/follow-up session stop listening now? Mirrors <see cref="ShouldEndUtterance"/>
    /// but driven by mic ENERGY (there are no ASR turn events on the local path):
    ///  (a) speech was detected, then it has been quiet for <see cref="LocalEndQuietMs"/> → done;
    ///  (b) no speech at all within <paramref name="noSpeechTimeoutMs"/> → false-wake / empty follow-up, close;
    ///  (c) the <see cref="LocalHardCapMs"/> ceiling always wins (a runaway never listens forever).
    /// </summary>
    /// <param name="speechDetected">At least one sustained run of above-floor RMS has occurred this session.</param>
    /// <param name="msSinceSpeech">Milliseconds since the last above-floor chunk (ignored when none yet).</param>
    /// <param name="msSinceStart">Milliseconds since the session began listening.</param>
    /// <param name="noSpeechTimeoutMs">No-speech grace (8s wake / 4s follow-up).</param>
    internal static bool ShouldEndLocalUtterance(
        bool speechDetected, long msSinceSpeech, long msSinceStart,
        int noSpeechTimeoutMs = NoSpeechTimeoutMs)
    {
        if (msSinceStart >= LocalHardCapMs)
            return true; // (c) ceiling
        if (speechDetected && msSinceSpeech >= LocalEndQuietMs)
            return true; // (a) quiet after speech
        if (!speechDetected && msSinceStart >= noSpeechTimeoutMs)
            return true; // (b) never spoke
        return false;
    }

    /// <summary>
    /// How many hands-free FOLLOW-UP windows may auto-chain after a single wake/hotkey before Axon stops
    /// re-opening the mic and waits for a fresh wake word. A genuine follow-up exchange is short; an unbounded
    /// chain is the "it keeps answering the room until I go silent" loop. Resets on every fresh wake/hotkey, so
    /// the owner can always continue by simply saying the wake word again.
    /// </summary>
    internal const int MaxFollowUpStreak = 4;

    /// <summary>
    /// PURE: decides whether the post-reply FOLLOW-UP window must NOT open, returning the reason (logged) or
    /// null to open it. Three independent directedness guards — all owner-reported "it answers the room" loops:
    ///  • media is already playing (speakers feed the mic; ASR transcribes the lyrics as a command);
    ///  • THIS turn just started/resumed playback (the "open Spotify and play X" race: the song begins a
    ///    moment AFTER the reply, before SMTC reports it — the old media check alone missed it);
    ///  • another app is capturing the mic (the user is on a call/meeting — they'll keep talking, but to the
    ///    OTHER PEOPLE; Axon must not treat that as its own conversation).
    /// The wake word still works during all three — an EXPLICIT "hey axon" always gets through.
    /// </summary>
    internal static string? FollowUpSkipReason(
        IEnumerable<string> turnTools, bool mediaPlaying, bool micInUseElsewhere)
    {
        if (mediaPlaying)
            return "media is playing (say the wake word to talk over it)";
        if (micInUseElsewhere)
            return "another app is using the microphone (likely a call/meeting)";
        foreach (string t in turnTools)
            if (t is "spotify_play" or "spotify_resume" or "spotify_next" or "spotify_previous")
                return $"this turn started playback ({t}) — the song would be heard as a command";
        return null;
    }

    /// <summary>
    /// True when the wake session should stop listening and process what it heard.
    /// </summary>
    /// <param name="anyFinal">At least one finalized turn has landed.</param>
    /// <param name="interimPending">An interim arrived AFTER the last final — the user is mid-sentence.</param>
    /// <param name="msSinceFinal">Milliseconds since the last finalized turn (ignored when none).</param>
    /// <param name="msSinceStart">Milliseconds since the session began listening.</param>
    /// <param name="everHeardSpeech">Any interim/final has ever arrived this session.</param>
    internal static bool ShouldEndUtterance(
        bool anyFinal, bool interimPending, long msSinceFinal, long msSinceStart, bool everHeardSpeech,
        int noSpeechTimeoutMs = NoSpeechTimeoutMs)
    {
        // Hard cap always wins — a wake session never listens for more than 30s.
        if (msSinceStart >= HardCapMs)
            return true;

        // Natural end: something was said, nothing new is being said, and it's been quiet past the
        // inter-sentence endpointing window.
        if (anyFinal && !interimPending && msSinceFinal >= NaturalEndQuietMs)
            return true;

        // False wake / silent follow-up window: it opened but the user never spoke — close quietly after
        // the grace window (8s for a wake fire, 4s for a post-reply follow-up window).
        if (!anyFinal && !everHeardSpeech && msSinceStart >= noSpeechTimeoutMs)
            return true;

        return false;
    }
}
