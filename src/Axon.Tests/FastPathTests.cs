using System.Text.Json;
using Xunit;
using Axon.FastPath;

namespace Axon.Tests;

// ─────────────────────────────────────────────────────────────────────────────
// Helpers
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Fixed clock for deterministic time/date test assertions.</summary>
internal sealed class FixedClock : IClock
{
    private readonly DateTime _fixed;
    public FixedClock(DateTime dt) => _fixed = dt;
    public DateTime Now => _fixed;
}

/// <summary>
/// Fake embedder for Tier-1 tests: maps strings to fixed unit vectors so no model files
/// are required. The vector is a hash-seeded direction in N-space.
/// </summary>
internal sealed class FakeEmbedder : IUtteranceEmbedder
{
    private readonly int _dims;
    public FakeEmbedder(int dims = 8) => _dims = dims;

    public float[] Embed(string text)
    {
        // Deterministic ACROSS PROCESSES: string.GetHashCode() is seed-randomized per .NET
        // process, which made these hash-derived embeddings (and one assertion) flip between
        // test runs. FNV-1a over the chars is stable everywhere.
        var v = new float[_dims];
        int h = StableHash(text ?? string.Empty);
        for (int i = 0; i < _dims; i++)
        {
            h = HashStep(h, i);
            v[i] = (h & 0xFFFF) / 32768f - 1f; // in (-1, 1)
        }
        float norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 1e-8f)
            for (int i = 0; i < _dims; i++) v[i] /= norm;
        return v;
    }

    private static int StableHash(string s)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return (int)h;
        }
    }

    private static int HashStep(int h, int salt) =>
        (int)(h * 1664525L + 1013904223L + (long)salt * 2246822519L);
}

// ─────────────────────────────────────────────────────────────────────────────
// 1. Utterance normalizer
// ─────────────────────────────────────────────────────────────────────────────

public sealed class UtteranceNormalizerTests
{
    [Theory]
    [InlineData("PLAY BOHEMIAN RHAPSODY", "play bohemian rhapsody")]
    [InlineData("  Play  some  Music  ", "play some music")]
    [InlineData("What's the time?", "what s the time")]       // apostrophe → space, ? stripped
    [InlineData("Set volume to 50%", "set volume to 50")]     // % stripped
    [InlineData("Remind me to call mom, please!", "remind me to call mom please")]
    [InlineData("volume to fifty percent", "volume to 50 percent")]   // written number
    [InlineData("set a timer for 5 minutes", "set a timer for 5 minutes")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void Normalise_ProducesExpectedForm(string raw, string expected)
    {
        string result = UtteranceNormalizerAccessor.Normalize(raw);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Normalise_CollapsesPunctuation()
    {
        string result = UtteranceNormalizerAccessor.Normalize("hello, world! how's it going?");
        Assert.DoesNotContain(",",  result);
        Assert.DoesNotContain("!",  result);
        Assert.DoesNotContain("?",  result);
        Assert.DoesNotContain("'",  result);
    }
}

/// <summary>Test accessor for the internal normalizer.</summary>
internal static class UtteranceNormalizerAccessor
{
    public static string Normalize(string raw) => UtteranceNormalizer.Normalize(raw);
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. Tier-0 intent matching — Spotify
// ─────────────────────────────────────────────────────────────────────────────

public sealed class SpotifyIntentTests
{
    private static readonly FastPathContext SpotifyCtx = new() { SpotifyConfigured = true };
    private static readonly FastPathContext NoSpotifyCtx = new() { SpotifyConfigured = false };
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    // spotify_play
    [Theory]
    [InlineData("play Bohemian Rhapsody")]
    [InlineData("play some Jazz music")]
    [InlineData("play Taylor Swift on spotify")]
    [InlineData("put on some Drake")]
    [InlineData("start playing Radiohead")]
    public void SpotifyPlay_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, SpotifyCtx);
        Assert.NotNull(r);
        Assert.Equal("spotify_play", r!.ToolName);
        Assert.Equal(0, r.Tier);
        Assert.Equal(1.0f, r.Confidence);
        // Args must have a non-empty query
        Assert.True(r.ArgsJson.TryGetProperty("query", out var q));
        Assert.False(string.IsNullOrWhiteSpace(q.GetString()));
    }

    [Fact]
    public void SpotifyPlay_FallsThrough_WhenSpotifyNotConfigured()
    {
        var r = _router.TryRoute("play Bohemian Rhapsody", NoSpotifyCtx);
        Assert.Null(r);
    }

    // spotify_pause
    [Theory]
    [InlineData("pause")]
    [InlineData("stop the music")]
    [InlineData("pause spotify")]
    [InlineData("stop the song")]
    [InlineData("stop playback")]
    public void SpotifyPause_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, SpotifyCtx);
        Assert.NotNull(r);
        Assert.Equal("spotify_pause", r!.ToolName);
    }

    // spotify_resume
    [Theory]
    [InlineData("resume")]
    [InlineData("unpause")]
    [InlineData("keep playing")]
    [InlineData("continue the music")]
    [InlineData("continue playback")]
    public void SpotifyResume_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, SpotifyCtx);
        Assert.NotNull(r);
        Assert.Equal("spotify_resume", r!.ToolName);
    }

    // spotify_next
    [Theory]
    [InlineData("next")]
    [InlineData("skip this")]
    [InlineData("next song")]
    [InlineData("skip")]
    [InlineData("next track")]
    public void SpotifyNext_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, SpotifyCtx);
        Assert.NotNull(r);
        Assert.Equal("spotify_next", r!.ToolName);
    }

    // spotify_previous
    [Theory]
    [InlineData("previous")]
    [InlineData("go back")]
    [InlineData("previous song")]
    [InlineData("back")]
    [InlineData("previous track")]
    public void SpotifyPrevious_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, SpotifyCtx);
        Assert.NotNull(r);
        Assert.Equal("spotify_previous", r!.ToolName);
    }

    // spotify_set_volume
    [Theory]
    [InlineData("spotify volume to 50",   50)]
    [InlineData("set spotify volume to 30", 30)]
    [InlineData("spotify vol 80 percent",  80)]
    [InlineData("set spotify vol 0",       0)]
    [InlineData("spotify volume 100",     100)]
    public void SpotifySetVolume_Matches(string utterance, int expectedPct)
    {
        var r = _router.TryRoute(utterance, SpotifyCtx);
        Assert.NotNull(r);
        Assert.Equal("spotify_set_volume", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("percent", out var pct));
        Assert.Equal(expectedPct, pct.GetInt32());
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 3. Tier-0 — System volume
// ─────────────────────────────────────────────────────────────────────────────

public sealed class SystemVolumeIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("set volume to 50",      50, "level")]
    [InlineData("volume to 30 percent",  30, "level")]
    [InlineData("set the volume 40",     40, "level")]
    [InlineData("volume to 0",            0, "level")]
    [InlineData("set system volume to 75", 75, "level")]
    public void SystemVolumeSet_Matches(string utterance, int expected, string argKey)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("set_system_volume", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty(argKey, out var v));
        Assert.Equal(expected, v.GetInt32());
    }

    [Theory]
    [InlineData("volume up",         10)]
    [InlineData("turn it up",        10)]
    [InlineData("louder",            10)]
    [InlineData("increase the volume by 20", 20)]
    [InlineData("increase volume",   10)]
    public void VolumeUp_Matches(string utterance, int expectedDelta)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("set_system_volume", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("delta", out var v));
        Assert.Equal(expectedDelta, v.GetInt32());
    }

    [Theory]
    [InlineData("volume down",       -10)]
    [InlineData("turn it down",      -10)]
    [InlineData("quieter",           -10)]
    [InlineData("lower the volume",  -10)]
    public void VolumeDown_Matches(string utterance, int expectedDelta)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("set_system_volume", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("delta", out var v));
        Assert.Equal(expectedDelta, v.GetInt32());
    }

    [Theory]
    [InlineData("mute")]
    [InlineData("silence")]
    [InlineData("mute the volume")]
    public void Mute_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("set_system_volume", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("mute", out var v));
        Assert.True(v.GetBoolean());
    }

    [Theory]
    [InlineData("unmute")]
    [InlineData("unmute the volume")]
    public void Unmute_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("set_system_volume", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("mute", out var v));
        Assert.False(v.GetBoolean());
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 4. Media keys
// ─────────────────────────────────────────────────────────────────────────────

public sealed class MediaKeyIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("stop the music",      "stop")]
    [InlineData("stop playback",       "stop")]
    [InlineData("stop",                "stop")]
    public void MediaStop_Matches(string utterance, string expectedAction)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("media_key", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("action", out var v));
        Assert.Equal(expectedAction, v.GetString());
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 5. Launch app
// ─────────────────────────────────────────────────────────────────────────────

public sealed class LaunchAppIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("open Notepad",      "notepad")]
    [InlineData("launch Spotify",    "spotify")]
    [InlineData("start Chrome",      "chrome")]
    [InlineData("open the calculator", "calculator")]
    [InlineData("run Discord",       "discord")]
    [InlineData("open visual studio code", "visual studio code")] // 3-word real app name still matches
    public void LaunchApp_Matches(string utterance, string expectedApp)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("launch_app", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("app", out var v));
        Assert.Contains(expectedApp, v.GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    // Bug 4: a COMPOUND command ("open Spotify and play X") must NOT fast-path launch_app — it falls through
    // to the LLM (TryRoute → null) instead of trying to launch a process literally named "spotify and play x".
    [Theory]
    [InlineData("open Spotify and play the less I know the better")] // the live bug verbatim
    [InlineData("open Brave and play the lesson of the better")]
    [InlineData("open Notion then take a note")]
    [InlineData("open Chrome to check my email")]
    [InlineData("launch terminal and run the build script for the project")] // > 3 words
    [InlineData("open the first one")]   // contextual reference (a board item) — live bug 12:40:56, was a ~1.5s doomed launch
    [InlineData("open that one")]
    [InlineData("open the last one")]
    [InlineData("open that file")]        // live bug 13:37 — "that file" was a ~1.7s doomed launch
    [InlineData("open this document")]
    public void LaunchApp_RejectsCompoundCommand_FallsThroughToLlm(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.Null(r); // no match → LLM path
    }

    [Theory]
    [InlineData("spotify", false)]
    [InlineData("visual studio code", false)]                   // 3-word real app name still OK
    [InlineData("microsoft to do", true)]                       // "to" as a word
    [InlineData("spotify and play x", true)]                    // "and"
    [InlineData("notion then take a note", true)]               // "then"
    [InlineData("one two three four five", true)]               // > 3 words
    [InlineData("one two three four", true)]                    // 4 words now rejected (voice apps are 1-3 words)
    // Contextual references — point at a board item / search result, not an app (caller strips a leading "the").
    // "one" is normalized to "1" upstream, so both the word and digit forms must be caught.
    [InlineData("first one", true)]
    [InlineData("first 1", true)]                                // normalized form (live: app="first 1")
    [InlineData("last 1", true)]
    [InlineData("second one", true)]
    [InlineData("that one", true)]
    [InlineData("that file", true)]                              // live: "open that file" → "that file" (12:37, doomed launch)
    [InlineData("this document", true)]
    [InlineData("it", true)]
    [InlineData("", false)]
    public void IsCompoundAppName_ClassifiesCorrectly(string app, bool expected)
        => Assert.Equal(expected, IntentCatalog.IsCompoundAppName(app));
}

// ─────────────────────────────────────────────────────────────────────────────
// 6. Screenshot
// ─────────────────────────────────────────────────────────────────────────────

public sealed class ScreenshotIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("take a screenshot")]
    [InlineData("take screenshot")]
    [InlineData("grab the screen")]
    [InlineData("screenshot")]
    [InlineData("screenshot this")]
    public void Screenshot_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("take_screenshot", r!.ToolName);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 7. Lock PC
// ─────────────────────────────────────────────────────────────────────────────

public sealed class LockPcIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("lock the pc")]
    [InlineData("lock the computer")]
    [InlineData("lock my screen")]
    [InlineData("lock the workstation")]
    [InlineData("lock my pc")]
    public void LockPc_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("power_state", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("action", out var v));
        Assert.Equal("lock", v.GetString());
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 8. Time / date (local, no tool)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class TimeAndDateIntentTests
{
    // Fixed: 2026-06-09 14:30 (Tuesday)
    private static readonly IClock FixedNoon = new FixedClock(
        new DateTime(2026, 6, 9, 14, 30, 0));
    private readonly FastIntentRouter _router;

    public TimeAndDateIntentTests() => _router = new FastIntentRouter(FixedNoon, null);

    [Theory]
    [InlineData("what time is it")]
    [InlineData("what's the time")]
    [InlineData("what is the current time")]
    [InlineData("what time is it right now")]
    [InlineData("what's the time right now")]
    public void QueryTime_MatchesLocally(string utterance)
    {
        var r = _router.TryRoute(utterance, new FastPathContext());
        Assert.NotNull(r);
        Assert.Null(r!.ToolName);
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.Contains("2:30 PM", r.TemplateReply);
        Assert.Contains("Tuesday", r.TemplateReply);
    }

    [Theory]
    [InlineData("what's the date")]
    [InlineData("what is today")]
    [InlineData("what day is it")]
    [InlineData("what day is today")]
    [InlineData("what is the current date")]
    public void QueryDate_MatchesLocally(string utterance)
    {
        var r = _router.TryRoute(utterance, new FastPathContext());
        Assert.NotNull(r);
        Assert.Null(r!.ToolName);
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.Contains("June 9, 2026", r.TemplateReply);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 9. Set reminder / timer
// ─────────────────────────────────────────────────────────────────────────────

public sealed class ReminderIntentTests
{
    // Fixed ref time so "at 3 PM" resolves deterministically
    private static readonly IClock Clock = new FixedClock(new DateTime(2026, 6, 9, 10, 0, 0));
    private readonly FastIntentRouter _router;

    public ReminderIntentTests() => _router = new FastIntentRouter(Clock, null);

    [Theory]
    [InlineData("remind me to stretch in 20 minutes")]
    [InlineData("remind me to call mom in 5 minutes")]
    [InlineData("remind me to take medication in 1 hour")]
    [InlineData("remind me to check the oven in 30 minutes")]
    public void SetReminder_RelativeTime_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, new FastPathContext());
        Assert.NotNull(r);
        Assert.Equal("set_reminder", r!.ToolName);
        // Must have in_seconds > 0
        Assert.True(r.ArgsJson.TryGetProperty("in_seconds", out var secs));
        Assert.True(secs.GetInt32() > 0);
        // Must have text
        Assert.True(r.ArgsJson.TryGetProperty("text", out var text));
        Assert.False(string.IsNullOrWhiteSpace(text.GetString()));
    }

    [Fact]
    public void SetReminder_SpecificSeconds_AreCorrect()
    {
        // 20 minutes = 1200 seconds
        var r = _router.TryRoute("remind me to stretch in 20 minutes", new FastPathContext());
        Assert.NotNull(r);
        Assert.True(r!.ArgsJson.TryGetProperty("in_seconds", out var secs));
        Assert.Equal(1200, secs.GetInt32());
    }

    [Theory]
    [InlineData("set a timer for 5 minutes")]
    [InlineData("timer for 10 minutes")]
    [InlineData("set a timer for 1 hour")]
    public void SetTimer_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, new FastPathContext());
        Assert.NotNull(r);
        Assert.Equal("set_reminder", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("in_seconds", out var secs));
        Assert.True(secs.GetInt32() > 0);
    }

    [Fact]
    public void SetTimer_FiveMinutes_Equals300Seconds()
    {
        var r = _router.TryRoute("set a timer for 5 minutes", new FastPathContext());
        Assert.NotNull(r);
        Assert.True(r!.ArgsJson.TryGetProperty("in_seconds", out var secs));
        Assert.Equal(300, secs.GetInt32());
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 10. Precondition fall-through
// ─────────────────────────────────────────────────────────────────────────────

public sealed class PreconditionTests
{
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("next")]           // spotify_next requires Spotify
    [InlineData("spotify volume to 50")]  // spotify_set_volume requires Spotify
    [InlineData("play Coldplay")]  // spotify_play requires Spotify
    public void SpotifyIntents_ReturnNull_WhenSpotifyNotConfigured(string utterance)
    {
        var ctx = new FastPathContext { SpotifyConfigured = false };
        var r = _router.TryRoute(utterance, ctx);
        Assert.Null(r);
    }

    [Fact]
    public void Pause_WithoutSpotify_RoutesToMediaKey()
    {
        // "pause" without Spotify configured → generic media key (not Spotify-specific)
        var ctx = new FastPathContext { SpotifyConfigured = false };
        var r   = _router.TryRoute("pause", ctx);
        Assert.NotNull(r);
        Assert.Equal("media_key", r!.ToolName);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("next")]
    [InlineData("resume")]
    public void SpotifyIntents_Match_WhenSpotifyConfigured(string utterance)
    {
        var ctx = new FastPathContext { SpotifyConfigured = true };
        var r = _router.TryRoute(utterance, ctx);
        Assert.NotNull(r);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 11. Destructive-op exclusion
// ─────────────────────────────────────────────────────────────────────────────

public sealed class DestructiveOpExclusionTests
{
    private static readonly FastPathContext Ctx = new() { SpotifyConfigured = true };
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("delete the file")]
    [InlineData("close Chrome")]
    [InlineData("close the window")]
    [InlineData("empty the recycle bin")]
    [InlineData("put it to sleep")]
    [InlineData("run powershell")]
    [InlineData("write a file")]
    [InlineData("move this file")]
    public void DestructiveOps_NeverFastPathed(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        // Either null (no match), or if somehow matched, tool must be in allowlist
        if (r != null)
        {
            string[] forbidden = { "delete_file", "close_app", "close_window",
                "empty_recycle_bin", "write_file", "move_file", "copy_file",
                "rename_file" };
            Assert.DoesNotContain(r.ToolName, forbidden);
        }
    }

    [Fact]
    public void PowerStateSleep_IsNotFastPathed()
    {
        // "lock" is ok; "sleep" must never be fast-pathed
        var rLock  = _router.TryRoute("lock the pc",              Ctx);
        var rSleep = _router.TryRoute("put the computer to sleep", Ctx);

        // Lock is fine
        Assert.NotNull(rLock);
        Assert.Equal("power_state", rLock!.ToolName);
        Assert.True(rLock.ArgsJson.TryGetProperty("action", out var a));
        Assert.Equal("lock", a.GetString());

        // Sleep must never match (no regex for it in the catalog)
        Assert.Null(rSleep);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 12. FastPathAllowlist
// ─────────────────────────────────────────────────────────────────────────────

public sealed class AllowlistTests
{
    [Theory]
    [InlineData("spotify_play",        true)]
    [InlineData("spotify_pause",       true)]
    [InlineData("set_system_volume",   true)]
    [InlineData("media_key",           true)]
    [InlineData("launch_app",          true)]
    [InlineData("take_screenshot",     true)]
    [InlineData("power_state",         true)]
    [InlineData("set_reminder",        true)]
    [InlineData("task_add",            true)]
    [InlineData("task_check",          true)]
    [InlineData("note_add",            true)]
    [InlineData("show_tasks",          true)]
    [InlineData("show_files",          true)]
    [InlineData("show_portfolio",      true)]
    [InlineData(null,                  true)]   // null = local intent, always allowed
    // Safe-but-not-yet-fast-pathed: no catalog entry routes to these this pass (no ambiguity/matching
    // slot logic needed for a Tier-0 regex), so they are deliberately NOT on the allowlist.
    [InlineData("task_uncheck",        false)]
    [InlineData("task_remove",         false)]
    [InlineData("tasks_overview",      false)]
    [InlineData("notes_recent",        false)]
    [InlineData("delete_file",         false)]
    [InlineData("close_app",           false)]
    [InlineData("close_window",        false)]
    [InlineData("empty_recycle_bin",   false)]
    [InlineData("write_file",          false)]
    [InlineData("move_file",           false)]
    [InlineData("copy_file",           false)]
    [InlineData("rename_file",         false)]
    [InlineData("run_powershell",      false)]
    public void Allowlist_Classification(string? toolName, bool expected)
    {
        Assert.Equal(expected, FastPathAllowlist.IsAllowed(toolName));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 13. Embedding matcher — with fake embedder
// ─────────────────────────────────────────────────────────────────────────────

public sealed class EmbeddingMatcherTests
{
    // Exemplars for two intents: A and B, distinct enough to test matching
    private static readonly Dictionary<string, IReadOnlyList<string>> Exemplars =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["intent_A"] = new[] { "turn on the lights", "switch on lights", "lights on please" },
            ["intent_B"] = new[] { "dim the lights",    "make it darker",   "reduce brightness" },
        };

    [Fact]
    public void Match_FindsBestIntent_AboveThreshold()
    {
        var embedder = new FakeEmbedder(32);
        var matcher  = new EmbeddingIntentMatcher(embedder, Exemplars,
            confidenceThreshold: 0.0f, marginThreshold: 0.0f);

        // With threshold=0 and margin=0, should return something (either A or B)
        var result = matcher.TryMatch("turn on lights");
        Assert.NotNull(result);
        Assert.True(result!.Value.Confidence >= 0f);
    }

    [Fact]
    public void Match_ReturnsNull_WhenBelowThreshold()
    {
        var embedder = new FakeEmbedder(32);
        var matcher  = new EmbeddingIntentMatcher(embedder, Exemplars,
            confidenceThreshold: 1.1f, // impossible threshold
            marginThreshold: 0.0f);

        var result = matcher.TryMatch("turn on lights");
        Assert.Null(result);
    }

    [Fact]
    public void Match_ReturnsNull_WhenMarginTooSmall()
    {
        // Two intents whose centroids are very close (fake embedder is hash-based —
        // with similar exemplars they may be close). Force the margin check.
        var closeExemplars = new Dictionary<string, IReadOnlyList<string>>
        {
            ["A"] = new[] { "hello world" },
            ["B"] = new[] { "hello world" },   // same text → same embedding → margin = 0
        };
        var embedder = new FakeEmbedder(32);
        var matcher  = new EmbeddingIntentMatcher(embedder, closeExemplars,
            confidenceThreshold: 0.0f,
            marginThreshold: 0.5f); // large margin needed

        var result = matcher.TryMatch("hello world");
        // Zero margin → should return null
        Assert.Null(result);
    }

    [Fact]
    public void CosineSimilarity_IdenticalVectors_IsOne()
    {
        float[] v = { 0.6f, 0.8f };
        Assert.Equal(1.0f, EmbeddingIntentMatcher.CosineSimilarity(v, v), 5);
    }

    [Fact]
    public void CosineSimilarity_OrthogonalVectors_IsZero()
    {
        float[] a = { 1f, 0f };
        float[] b = { 0f, 1f };
        Assert.Equal(0f, EmbeddingIntentMatcher.CosineSimilarity(a, b), 5);
    }

    [Fact]
    public void CosineSimilarity_ZeroVector_IsZero()
    {
        float[] a = { 0f, 0f };
        float[] b = { 1f, 0f };
        Assert.Equal(0f, EmbeddingIntentMatcher.CosineSimilarity(a, b), 5);
    }

    [Fact]
    public void Matcher_ReturnsNull_ForEmptyInput()
    {
        var embedder = new FakeEmbedder(8);
        var matcher  = new EmbeddingIntentMatcher(embedder, Exemplars,
            confidenceThreshold: 0.0f, marginThreshold: 0.0f);

        Assert.Null(matcher.TryMatch(string.Empty));
        Assert.Null(matcher.TryMatch("   "));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 14. Tier-0 / Tier-1 disagreement → null
// ─────────────────────────────────────────────────────────────────────────────

public sealed class TierDisagreementTests
{
    /// <summary>
    /// A fake embedder that always returns the embedding of a fixed canned string,
    /// so Tier-1 will always match a specific intent regardless of the query.
    /// </summary>
    private sealed class PinnedEmbedder : IUtteranceEmbedder
    {
        private readonly FakeEmbedder _inner = new(32);
        private readonly string _alwaysMatch;
        public PinnedEmbedder(string alwaysMatch) => _alwaysMatch = alwaysMatch;
        public float[] Embed(string text) => _inner.Embed(_alwaysMatch);
    }

    [Fact]
    public void TierDisagreement_ReturnsNull()
    {
        // Tier 0: "take a screenshot" → take_screenshot
        // Tier 1: always returns "intent_X" (unknown) → disagree → null
        var exemplars = new Dictionary<string, IReadOnlyList<string>>
        {
            ["intent_X"] = new[] { "do something completely different" },
        };
        var pinnedEmbedder = new PinnedEmbedder("do something completely different");
        var matcher = new EmbeddingIntentMatcher(pinnedEmbedder, exemplars,
            confidenceThreshold: 0.0f, marginThreshold: 0.0f);

        var router = new FastIntentRouter(SystemClock.Instance, matcher);
        var r = router.TryRoute("take a screenshot", new FastPathContext());

        // Tier 0 says take_screenshot, Tier 1 says intent_X → disagree → null
        Assert.Null(r);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 15. Null / empty transcript edge cases
// ─────────────────────────────────────────────────────────────────────────────

public sealed class EdgeCaseTests
{
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NullOrEmpty_ReturnsNull(string? utterance)
    {
        var r = _router.TryRoute(utterance!, new FastPathContext());
        Assert.Null(r);
    }

    [Fact]
    public void UnknownIntent_ReturnsNull()
    {
        var r = _router.TryRoute(
            "please analyse my quarterly earnings report in detail", new FastPathContext());
        Assert.Null(r);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 16. Tier-0 result properties
// ─────────────────────────────────────────────────────────────────────────────

public sealed class ResultPropertyTests
{
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Fact]
    public void Tier0Result_HasCorrectProperties()
    {
        var r = _router.TryRoute("take a screenshot", new FastPathContext());
        Assert.NotNull(r);
        Assert.Equal(0, r!.Tier);
        Assert.Equal(1.0f, r.Confidence);
        Assert.Equal(ReplyStrategy.UseToolResult, r.ReplyStrategy);
        // ArgsJson is a value type; check it's a valid object kind instead
        Assert.Equal(System.Text.Json.JsonValueKind.Object, r.ArgsJson.ValueKind);
    }

    [Fact]
    public void TimeResult_HasTemplateStrategy()
    {
        var r = _router.TryRoute("what time is it", new FastPathContext());
        Assert.NotNull(r);
        Assert.Null(r!.ToolName);
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Fact]
    public void SpotifyPlay_ArgsJson_HasQueryAndKind()
    {
        var ctx = new FastPathContext { SpotifyConfigured = true };
        var r   = _router.TryRoute("play Radiohead on spotify", ctx);
        Assert.NotNull(r);
        Assert.True(r!.ArgsJson.TryGetProperty("query", out _));
        Assert.True(r.ArgsJson.TryGetProperty("kind",  out _));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 17. DateTime slot extractor (offline, no model)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class DateTimeSlotExtractorTests
{
    private static readonly IClock Ref = new FixedClock(new DateTime(2026, 6, 9, 10, 0, 0));

    [Fact]
    public void Relative_5Minutes_Equals300Seconds()
    {
        var slot = DateTimeSlotExtractorAccessor.TryExtract("5 minutes", Ref);
        Assert.True(slot.Found);
        Assert.Equal(300, slot.InSeconds);
    }

    [Fact]
    public void Relative_1Hour_Equals3600Seconds()
    {
        var slot = DateTimeSlotExtractorAccessor.TryExtract("1 hour", Ref);
        Assert.True(slot.Found);
        Assert.Equal(3600, slot.InSeconds);
    }

    [Fact]
    public void Relative_30Minutes_Equals1800Seconds()
    {
        var slot = DateTimeSlotExtractorAccessor.TryExtract("30 minutes", Ref);
        Assert.True(slot.Found);
        Assert.Equal(1800, slot.InSeconds);
    }

    [Fact]
    public void Empty_ReturnsNotFound()
    {
        var slot = DateTimeSlotExtractorAccessor.TryExtract("", Ref);
        Assert.False(slot.Found);
    }

    [Fact]
    public void NoTimeInText_ReturnsNotFound()
    {
        var slot = DateTimeSlotExtractorAccessor.TryExtract("go for a walk", Ref);
        Assert.False(slot.Found);
    }
}

/// <summary>Accessor for the internal DateTimeSlotExtractor.</summary>
internal static class DateTimeSlotExtractorAccessor
{
    public static TimeSlotResult TryExtract(string text, IClock clock) =>
        DateTimeSlotExtractor.TryExtract(text, clock);
}

// ─────────────────────────────────────────────────────────────────────────────
// 18. ONNX embedder — skipped (requires model files)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class OnnxEmbedderTests
{
    [Fact(Skip = "Requires all-MiniLM-L6-v2 model.onnx + vocab.txt — not in CI")]
    public void OnnxEmbedder_ProducesUnitVector()
    {
        // Path will be set up by the installer in Phase 1.3
        string modelPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Axon", "models", "minilm", "model.onnx");
        string vocabPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Axon", "models", "minilm", "vocab.txt");

        using var embedder = new OnnxMiniLmEmbedder(modelPath, vocabPath);
        float[] v = embedder.Embed("hello world");

        Assert.True(v.Length > 0);
        float norm = MathF.Sqrt(v.Sum(x => x * x));
        Assert.InRange(norm, 0.99f, 1.01f);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 19. Show briefing / show capabilities — the owner's real-session misses
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// These are the exact phrasings from the owner's ONLY logged real session that missed
/// Tier-1 and paid a full LLM call, including "Show me my briefing.", the product's
/// most common command. Tuned as exact Tier-0 anchors (never a broad paraphrase net)
/// so the fast path stays precision-first.
/// </summary>
public sealed class ShowBriefingIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("Show me my briefing.")]
    [InlineData("Show my briefing")]
    [InlineData("Brief me")]
    [InlineData("Morning briefing")]
    [InlineData("Daily briefing")]
    [InlineData("What's my day look like")]
    public void ShowBriefing_MatchesLoggedPhrasing(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_briefing", r!.ToolName);
        Assert.Equal(0, r.Tier);
        Assert.Equal(1.0f, r.Confidence);

        // No city argument — show_briefing falls back to the profile/default city on its own.
        Assert.False(r.ArgsJson.TryGetProperty("city", out _));

        // Template, never UseToolResult: the board tool's result is an LLM-facing directive ("Briefly
        // summarize it aloud…") that would be SPOKEN verbatim under UseToolResult (trusted + under the
        // spoken-result cap). The curated template line is what the user hears.
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    // PRECISION GUARD: nearby phrasings that mention "brief"/"briefing" but are NOT the
    // command must fall through to the LLM rather than fire show_briefing.
    [Theory]
    [InlineData("brief the team on the quarterly numbers")]
    [InlineData("my briefing was wrong yesterday")]
    [InlineData("can you brief me on the quarterly numbers")]
    [InlineData("what's my day look like tomorrow at work")]
    public void ShowBriefing_DoesNotMatch_NonCommandPhrasing(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.Null(r);
    }
}

public sealed class ShowCapabilitiesIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("What can you do")]
    [InlineData("What can you do for me")]
    [InlineData("Help")]
    [InlineData("What do you know how to do")]
    public void ShowCapabilities_Matches(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_capabilities", r!.ToolName);
        Assert.Equal(0, r.Tier);

        // Template, never UseToolResult — same reasoning as ShowBriefing_MatchesLoggedPhrasing.
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    // PRECISION GUARD: "help me with X" is a real request, not a capabilities query.
    [Theory]
    [InlineData("help me move this file")]
    [InlineData("what can you do about the printer")]
    public void ShowCapabilities_DoesNotMatch_NonCommandPhrasing(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.Null(r);
    }
}

public sealed class ShowBriefingAndCapabilitiesAllowlistTests
{
    [Fact]
    public void Allowlist_Includes_ShowBriefing_And_ShowCapabilities()
    {
        Assert.True(FastPathAllowlist.IsAllowed("show_briefing"));
        Assert.True(FastPathAllowlist.IsAllowed("show_capabilities"));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 15. Tasks / lists / quick notes (workstream C2a)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class TaskAddIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Fact]
    public void AddToGroceryList_Matches()
    {
        var r = _router.TryRoute("add milk to the grocery list", Ctx);
        Assert.NotNull(r);
        Assert.Equal("task_add", r!.ToolName);
        Assert.Equal(0, r.Tier);
        Assert.True(r.ArgsJson.TryGetProperty("text", out var text));
        Assert.Equal("milk", text.GetString());
        Assert.True(r.ArgsJson.TryGetProperty("list", out var list));
        Assert.Equal("grocery", list.GetString());
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Fact]
    public void AddToShoppingList_CanonicalizesToGrocery()
    {
        var r = _router.TryRoute("add eggs to the shopping list", Ctx);
        Assert.NotNull(r);
        Assert.Equal("task_add", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("list", out var list));
        Assert.Equal("grocery", list.GetString()); // "shopping" canonicalizes onto the seeded 'grocery' list
    }

    [Fact]
    public void AddToMyTasksList_Matches()
    {
        var r = _router.TryRoute("add call mom to my tasks list", Ctx);
        Assert.NotNull(r);
        Assert.Equal("task_add", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("text", out var text));
        Assert.Equal("call mom", text.GetString());
        Assert.True(r.ArgsJson.TryGetProperty("list", out var list));
        Assert.Equal("tasks", list.GetString());
    }

    [Fact]
    public void AddToNamedCustomList_Matches()
    {
        var r = _router.TryRoute("add stretching to my habits list", Ctx);
        Assert.NotNull(r);
        Assert.Equal("task_add", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("list", out var list));
        Assert.Equal("habits", list.GetString());
    }

    // PRECISION GUARD: no trailing "... list" ⇒ not the add-to-list command ⇒ falls through to the LLM.
    [Fact]
    public void AddInsultToInjury_DoesNotMatch()
    {
        Assert.Null(_router.TryRoute("add insult to injury", Ctx));
    }
}

public sealed class TaskCheckIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("check off buy stamps", "buy stamps")]
    [InlineData("tick buy stamps", "buy stamps")]
    [InlineData("mark off buy stamps", "buy stamps")]
    public void Matches_AllPhrasings(string utterance, string expectedText)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("task_check", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("text", out var text));
        Assert.Equal(expectedText, text.GetString());
        Assert.False(r.ArgsJson.TryGetProperty("list", out _)); // no list arg — task_check defaults to "tasks"
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }
}

public sealed class ShowTasksIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("show my tasks")]
    [InlineData("show tasks")]
    [InlineData("show my to do list")]
    [InlineData("show my todo list")]
    public void NonGrocery_Matches_WithTasksListArg(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_tasks", r!.ToolName);
        Assert.Equal(0, r.Tier);
        Assert.True(r.ArgsJson.TryGetProperty("list", out var list));
        Assert.Equal("tasks", list.GetString());
        // Template, never UseToolResult: show_tasks' tool result is an LLM-facing directive, same
        // reasoning as show_briefing/show_capabilities.
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Fact]
    public void GroceryList_Matches_WithGroceryListArg()
    {
        var r = _router.TryRoute("show my grocery list", Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_tasks", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("list", out var list));
        Assert.Equal("grocery", list.GetString());
    }

    // Normalizer strips the hyphen ("to-do" → "to do"), so the hyphenated spoken form still matches.
    [Fact]
    public void HyphenatedToDo_StillMatches()
    {
        var r = _router.TryRoute("show my to-do list", Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_tasks", r!.ToolName);
    }

    [Fact]
    public void UnrelatedShowPhrasing_DoesNotMatch()
    {
        Assert.Null(_router.TryRoute("show me the list of things to do", Ctx));
    }
}

public sealed class NoteAddIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Fact]
    public void NoteThis_Matches()
    {
        var r = _router.TryRoute("note this buy milk", Ctx);
        Assert.NotNull(r);
        Assert.Equal("note_add", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("text", out var text));
        Assert.Equal("buy milk", text.GetString());
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Fact]
    public void TakeANote_Matches()
    {
        var r = _router.TryRoute("take a note buy milk", Ctx);
        Assert.NotNull(r);
        Assert.Equal("note_add", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("text", out var text));
        Assert.Equal("buy milk", text.GetString());
    }

    // PRECISION GUARD: "note this DOWN …" reads as vague meta-chat ("note this down somewhere later") —
    // not real note content — so it must fall through to the LLM rather than save "down somewhere later"
    // as the literal note text.
    [Theory]
    [InlineData("note this down somewhere later")]
    [InlineData("take a note down for me")]
    public void NoteThisDown_DoesNotMatch(string utterance)
    {
        Assert.Null(_router.TryRoute(utterance, Ctx));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// C2c — instant arithmetic (Tier-0, ToolName=null, computed by InstantAnswers)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class InstantArithmeticFastPathTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    /// <summary>Standalone-numeric-token check (see InstantAnswersTests.AssertContainsNumber for why a bare
    /// Assert.Contains is unsafe here — "3600" would falsely satisfy an expected "36").</summary>
    private static void AssertContainsNumber(string reply, string number)
    {
        var m = System.Text.RegularExpressions.Regex.Match(reply,
            @"(?<!\d)" + System.Text.RegularExpressions.Regex.Escape(number) + @"(?!\d)");
        Assert.True(m.Success, $"Expected reply '{reply}' to contain the standalone number '{number}'.");
    }

    [Theory]
    [InlineData("what is 23 times 7 plus 12", "173")]
    [InlineData("23 plus 45", "68")]
    [InlineData("what's 100 divided by 4", "25")]
    [InlineData("calculate 6 times 7", "42")]
    [InlineData("compute 2 to the power of 10", "1024")]
    [InlineData("10 mod 3", "1")]
    [InlineData("3 point 5 plus 2", "5.5")]
    [InlineData("what is 15 percent of 240", "36")]
    [InlineData("15 percent of 240", "36")]
    public void Matches_WordFormArithmetic_AndComputesLocally(string utterance, string expectedNumber)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Null(r!.ToolName); // answered locally — no tool call at all
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        AssertContainsNumber(r.TemplateReply, expectedNumber);
    }

    // PRECISION GUARD: symbol-form arithmetic is NOT reachable through the full pipeline — normalization
    // strips + - * / % ^ . to spaces before this regex ever runs (see IntentCatalog's remarks). Confirms
    // the documented limitation rather than silently regressing to a false match on garbled digits.
    [Fact]
    public void SymbolForm_IsNotReachable_ThroughNormalization()
    {
        var r = _router.TryRoute("23 * 7 + 12", Ctx);
        Assert.Null(r);
    }

    // A DEEPER, separately-discovered limitation (documented for the integrator): UtteranceNormalizer's
    // Microsoft.Recognizers.Text number pass treats "minus"/"over"/"negative" as ARITHMETIC ITSELF ("10
    // minus 4" / "10 over 4" resolve to a single number token, e.g. "-4"/"2.5") upstream of every Tier-0
    // regex, and the subsequent punctuation strip then drops the sign/point — so "10 minus 4" arrives here
    // as "10 4" (operator AND meaning both lost) and "10 over 4" as "2 5". "plus"/"times"/"multiplied by"/
    // "divided by"/"percent...of"/"mod"/"modulo"/"to the power of"/"raised to"/"point" all survive intact
    // (proven by the theory above) — only "minus"/"over"/"negative" are casualties of the recognizer's own
    // arithmetic resolution. Not fixable from IntentCatalog.cs/InstantAnswers.cs (UtteranceNormalizer.cs is
    // outside this workstream's owned files); flagged in notes_for_integrator.
    [Fact]
    public void KnownLimitation_MinusAndOver_AreEatenByUpstreamNumberRecognition_NotByThisEntry()
    {
        Assert.Equal("how much is 10 4", UtteranceNormalizerAccessor.Normalize("how much is 10 minus 4"));
        Assert.Equal("2 5", UtteranceNormalizerAccessor.Normalize("10 over 4"));
    }

    [Theory]
    [InlineData("what is love")]
    [InlineData("what is the meaning of life")]
    [InlineData("convert this file")]
    [InlineData("what is my schedule")]
    public void DoesNotMatch_NonArithmeticPhrasing(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.Null(r);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// C2c — instant unit conversion
// ─────────────────────────────────────────────────────────────────────────────

public sealed class InstantUnitConvertFastPathTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    private static void AssertContainsNumber(string reply, string number)
    {
        var m = System.Text.RegularExpressions.Regex.Match(reply,
            @"(?<!\d)" + System.Text.RegularExpressions.Regex.Escape(number) + @"(?!\d)");
        Assert.True(m.Success, $"Expected reply '{reply}' to contain the standalone number '{number}'.");
    }

    [Theory]
    [InlineData("convert 5 km to miles", "3.11")]
    [InlineData("5km in miles", "3.11")]
    [InlineData("5 km into miles", "3.11")]
    [InlineData("convert 1 kg to lb", "2.2")]
    public void Matches_ConversionPhrasing_AndComputesLocally(string utterance, string expectedNumber)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Null(r!.ToolName);
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        AssertContainsNumber(r.TemplateReply, expectedNumber);
    }

    // PRECISION GUARD: unknown/mismatched units fall through to the LLM rather than erroring.
    [Theory]
    [InlineData("5 dogs in cats")]
    [InlineData("5 km in kilograms")]
    [InlineData("convert this file")]
    public void DoesNotMatch_UnknownOrMismatchedUnits(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.Null(r);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// C2c — instant time-in-city
// ─────────────────────────────────────────────────────────────────────────────

public sealed class InstantTimeInCityFastPathTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("time in tokyo")]
    [InlineData("what's the time in london")]
    [InlineData("what time is it in mumbai")]
    public void Matches_TimeInCityPhrasing_AndComputesLocally(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Null(r!.ToolName);
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.Matches(@"^It's \d{1,2}:\d{2} (AM|PM) in .+\.$", r.TemplateReply);
    }

    // "what time is it" (no city) stays on the pre-existing query_time intent, unaffected by this addition.
    [Fact]
    public void PlainWhatTimeIsIt_StillMatchesQueryTime_NotThisEntry()
    {
        var r = _router.TryRoute("what time is it", Ctx);
        Assert.NotNull(r);
        Assert.Null(r!.ToolName);
        Assert.DoesNotContain(" in ", r.TemplateReply);
    }

    [Theory]
    [InlineData("time in atlantis")]
    [InlineData("time in narnia")]
    public void DoesNotMatch_UnknownCity(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.Null(r);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// C2c — snap_window ("snap this left", "maximize/minimize/center this window")
// ─────────────────────────────────────────────────────────────────────────────

public sealed class SnapWindowFastPathTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("snap this to the left", "left")]
    [InlineData("snap this left", "left")]
    [InlineData("snap it to the right", "right")]
    [InlineData("maximize this window", "maximize")]
    [InlineData("minimize this window", "minimize")]
    [InlineData("center this window", "center")]
    public void Matches_SnapPhrasing_AndBuildsPositionArg(string utterance, string expectedPosition)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("snap_window", r!.ToolName);
        Assert.Equal(expectedPosition, r.ArgsJson.GetProperty("position").GetString());
        Assert.Equal(ReplyStrategy.UseToolResult, r.ReplyStrategy);
    }

    [Fact]
    public void Allowlist_Includes_SnapWindow()
    {
        Assert.True(FastPathAllowlist.IsAllowed("snap_window"));
    }

    [Theory]
    [InlineData("snap this photo to my album")]
    [InlineData("maximize my productivity")]
    public void DoesNotMatch_NonWindowPhrasing(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.Null(r);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// C2c — coverage audit (item 4): confirms the pre-existing Tier-0 entries this workstream was asked to
// verify are still present, and documents the weather finding (see notes to the integrator: data_lookup
// kind=weather IS board-source-safe by scope, but it is a raw DATA primitive with no rendering path of its
// own — unlike show_briefing/show_capabilities, fast-pathing it directly would speak/return an unrendered
// JSON blob. A real fix needs a dedicated show_weather board tool, out of C2c's scope.)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class FastPathCoverageAuditTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Fact]
    public void SetTimer_HasTier0Coverage()
    {
        var r = _router.TryRoute("set a timer for 5 minutes", Ctx);
        Assert.NotNull(r);
        Assert.Equal("set_reminder", r!.ToolName);
    }

    [Fact]
    public void RemindMeAt_HasTier0Coverage()
    {
        var r = _router.TryRoute("remind me to call mom at 5pm", Ctx);
        Assert.NotNull(r);
        Assert.Equal("set_reminder", r!.ToolName);
    }

    [Fact]
    public void Weather_HasNoTier0Coverage_ByDesign()
    {
        // data_lookup is a board-SOURCE primitive (bound into a board the LLM composes), not a
        // "show and speak" tool the way show_briefing is — fast-pathing it here would surface an
        // unrendered JSON blob. Documented gap, not silently missing.
        var r = _router.TryRoute("what's the weather", Ctx);
        Assert.Null(r);
        var r2 = _router.TryRoute("what's the weather in tokyo", Ctx);
        Assert.Null(r2);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// C2d — show_files / show_portfolio
// ─────────────────────────────────────────────────────────────────────────────

public sealed class ShowFilesIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("find my resume files", "resume")]
    [InlineData("find my tax return files", "tax return")]
    [InlineData("find my invoice file", "invoice")] // singular "file" also matches
    public void FindMyXFiles_Matches_WithQueryArg(string utterance, string expectedQuery)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_files", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("query", out var query));
        Assert.Equal(expectedQuery, query.GetString());
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Fact]
    public void ShowFilesNamedX_Matches_WithQueryArg()
    {
        var r = _router.TryRoute("show files named invoice", Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_files", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("query", out var query));
        Assert.Equal("invoice", query.GetString());
    }

    // PRECISION GUARD: the generic "find X" (no "my", no trailing "file(s)") must stay on the LLM path —
    // it could just as well mean an app, a contact, a web search.
    [Theory]
    [InlineData("find my resume")]              // no trailing "file(s)"
    [InlineData("find the resume files")]       // no "my"
    [InlineData("find resume files")]           // no "my"
    [InlineData("show me files")]               // no "named"
    public void GenericFindPhrasing_DoesNotMatch(string utterance)
    {
        Assert.Null(_router.TryRoute(utterance, Ctx));
    }
}

public sealed class ShowPortfolioIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("show my portfolio")]
    [InlineData("show me my portfolio")]
    public void ShowMyPortfolio_Matches_WithNoArgs(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_portfolio", r!.ToolName);
        int argCount = 0;
        foreach (var _ in r.ArgsJson.EnumerateObject()) argCount++;
        Assert.Equal(0, argCount); // no-arg form — uses the saved default
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Fact]
    public void NamedSymbols_FallsThroughToLlm()
    {
        // Naming specific symbols by voice stays on the LLM path (arbitrary spoken symbol lists are not
        // a Tier-0 regex's job) — only the bare "show my portfolio" is fast-pathed.
        Assert.Null(_router.TryRoute("show my portfolio for bitcoin and apple", Ctx));
    }
}
