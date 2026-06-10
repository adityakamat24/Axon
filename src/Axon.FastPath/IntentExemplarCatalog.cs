namespace Axon.FastPath;

/// <summary>
/// Provides the per-intent paraphrase exemplars used to build the <see cref="EmbeddingIntentMatcher"/>
/// Tier-1 centroid map.  Only ZERO-SLOT intents (those whose Tier-1 result can be built without regex
/// captures) are included — intents that require slot extraction (e.g. spotify_play needs a query,
/// set_reminder needs time text) are intentionally absent so <see cref="FastIntentRouter.BuildTier1Result"/>
/// can produce valid args.
/// </summary>
public static class IntentExemplarCatalog
{
    /// <summary>
    /// Exemplar map: intent name -> list of paraphrase strings. Centroid (mean embedding) is computed
    /// once at matcher-construction time by <see cref="EmbeddingIntentMatcher"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Build() =>
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            // ── Spotify pause ────────────────────────────────────────────────────────────
            ["spotify_pause"] = new[]
            {
                "pause the music",
                "stop the song",
                "pause spotify",
                "halt playback",
                "quiet the music",
                "stop the audio",
            },

            // ── Spotify resume ───────────────────────────────────────────────────────────
            ["spotify_resume"] = new[]
            {
                "resume playback",
                "unpause the music",
                "keep playing",
                "continue the song",
                "start the music again",
                "play it again",
            },

            // ── Spotify next ─────────────────────────────────────────────────────────────
            ["spotify_next"] = new[]
            {
                "skip this track",
                "next song please",
                "go to the next one",
                "play the next track",
                "I don't want this song",
                "change the song",
            },

            // ── Spotify previous ─────────────────────────────────────────────────────────
            ["spotify_previous"] = new[]
            {
                "go back to the previous song",
                "play the last track",
                "back a song",
                "go back",
                "previous track please",
                "replay the last one",
            },

            // ── Media play/pause (generic) ────────────────────────────────────────────────
            ["media_playpause"] = new[]
            {
                "toggle playback",
                "play or pause the media",
                "hit play",
                "toggle the music",
            },

            // ── Media stop ───────────────────────────────────────────────────────────────
            ["media_stop"] = new[]
            {
                "stop everything",
                "halt the audio",
                "end playback",
                "stop playing",
            },

            // ── System mute ──────────────────────────────────────────────────────────────
            ["system_mute"] = new[]
            {
                "mute the volume",
                "silence please",
                "turn off the sound",
                "go silent",
            },

            // ── System unmute ────────────────────────────────────────────────────────────
            ["system_unmute"] = new[]
            {
                "unmute the speakers",
                "turn the sound back on",
                "restore the volume",
                "unsilence",
            },

            // ── Take screenshot ───────────────────────────────────────────────────────────
            ["take_screenshot"] = new[]
            {
                "capture the screen",
                "take a picture of the screen",
                "grab a screenshot",
                "screenshot please",
                "snap what's on screen",
            },

            // ── Lock PC ───────────────────────────────────────────────────────────────────
            ["lock_pc"] = new[]
            {
                "lock my screen",
                "lock the computer",
                "secure the workstation",
                "lock my pc please",
                "lock this machine",
            },

            // ── Query time ────────────────────────────────────────────────────────────────
            ["query_time"] = new[]
            {
                "what time is it",
                "tell me the time",
                "what's the current time",
                "do you know what time it is",
                "time check",
            },

            // ── Query date ────────────────────────────────────────────────────────────────
            ["query_date"] = new[]
            {
                "what's today's date",
                "what day is it",
                "tell me the date",
                "what is the current date",
                "what's the date today",
            },
        };
}
