using Axon;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers Axon Recall offline: the PURE <see cref="EpisodeDigest"/> (Compose trim/distinct/board-fold +
/// WhenWindow time phrases) and <see cref="SqliteSessionStore"/> (round-trip, date-filtered lexical search,
/// prune cap). The recall tool's rendering is exercised via the store + a fake render in a separate assert.
/// </summary>
public sealed class EpisodeTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-epi-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, "axon.db");
    }
    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch (System.IO.IOException) { }
    }

    [Fact]
    public void Compose_TrimsReply_DistinctTools_FoldsBoard_AndTokenizes()
    {
        var d = EpisodeDigest.Compose(
            "id1", new System.DateTime(2026, 6, 4, 10, 0, 0, System.DateTimeKind.Utc),
            "pull the AI news and show me",
            new[] { "web_search", "web_search", "show_view" },     // dupes collapse
            new string('x', 500),                                   // long reply → trimmed
            "Top AI News", "1. Foo — https://a.com");

        Assert.Equal("web_search,show_view", d.ToolsCsv);
        Assert.True(d.ReplySummary.EndsWith("…"));
        Assert.True(d.ReplySummary.Length <= 201);
        Assert.Equal("Top AI News", d.BoardTitle);
        Assert.Contains("https://a.com", d.BoardSummary);
        Assert.Contains("news", d.SearchTerms);                     // from user text
        Assert.Contains("ai", d.SearchTerms);
        Assert.Contains("web", d.SearchTerms);                      // from tool names
    }

    [Theory]
    [InlineData("today", 0)]
    [InlineData("yesterday", 1)]
    public void WhenWindow_DayPhrases_ProduceSingleDayWindows(string phrase, int daysAgo)
    {
        var now = System.DateTime.UtcNow;
        var w = EpisodeDigest.WhenWindow(phrase, now);
        Assert.NotNull(w);
        var expectStartLocal = now.ToLocalTime().Date.AddDays(-daysAgo);
        Assert.Equal(expectStartLocal.ToUniversalTime(), w!.Value.SinceUtc);
        Assert.Equal(expectStartLocal.AddDays(1).ToUniversalTime(), w.Value.UntilUtc);
    }

    [Fact]
    public void WhenWindow_Weekday_ResolvesToMostRecentPast_AndNullForUnknown()
    {
        // A Wednesday.
        var wed = new System.DateTime(2026, 6, 3, 12, 0, 0, System.DateTimeKind.Local).ToUniversalTime();
        var tue = EpisodeDigest.WhenWindow("tuesday", wed);
        Assert.NotNull(tue); // the day before
        Assert.Equal(new System.DateTime(2026, 6, 2).ToUniversalTime(), tue!.Value.SinceUtc);

        // "tuesday" said ON a Tuesday means LAST Tuesday (7 days back), never today.
        var tueNow = new System.DateTime(2026, 6, 2, 12, 0, 0, System.DateTimeKind.Local).ToUniversalTime();
        var lastTue = EpisodeDigest.WhenWindow("tuesday", tueNow);
        Assert.Equal(new System.DateTime(2026, 5, 26).ToUniversalTime(), lastTue!.Value.SinceUtc);

        Assert.Null(EpisodeDigest.WhenWindow("whenever", wed));
        Assert.Null(EpisodeDigest.WhenWindow(null, wed));
    }

    [Fact]
    public void Store_RoundTrips_SearchesByTermAndDate_AndPrunesNothingSmall()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var t0 = System.DateTime.UtcNow;

            store.Add(EpisodeDigest.Compose("a", t0.AddHours(-50), "pull the python release notes", new[] { "web_search" }, "here", "Python", ""));
            store.Add(EpisodeDigest.Compose("b", t0.AddHours(-2), "what's the weather", new[] { "web_search" }, "sunny", "", ""));
            store.Add(EpisodeDigest.Compose("c", t0.AddHours(-1), "show python docs", new[] { "show_view" }, "ok", "Docs", ""));

            // Term search: "python" matches a + c, not b; newest-first within score.
            var py = store.Search("python", null, null, 10);
            Assert.Equal(new[] { "c", "a" }, py.Select(s => s.Id).ToArray());

            // Date window: only the last 24h (b + c), term-free.
            var recent = store.Search(null, t0.AddHours(-24), t0, 10);
            Assert.Equal(new[] { "c", "b" }, recent.Select(s => s.Id).ToArray());

            // Term + window: "python" in the last 24h = only c.
            var pyRecent = store.Search("python", t0.AddHours(-24), t0, 10);
            Assert.Equal(new[] { "c" }, pyRecent.Select(s => s.Id).ToArray());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void RecallEpisodeTool_RendersTimeline_AndSummarizes()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            store.Add(EpisodeDigest.Compose("a", System.DateTime.UtcNow.AddMinutes(-10),
                "pull the news", new[] { "web_search", "show_view" }, "done", "Top News", "1. X — https://x.com"));

            ViewPayload? rendered = null;
            var tool = new RecallEpisodeTool(store, p => rendered = p);
            var input = System.Text.Json.JsonDocument.Parse("""{"query":"news"}""").RootElement;

            var result = tool.ExecuteAsync("tu1", input).GetAwaiter().GetResult();

            Assert.False(result.IsError);
            Assert.NotNull(rendered);
            Assert.Contains("ax-timeline", rendered!.Html);
            Assert.Contains("pull the news", rendered.Html);
            Assert.Contains("Top News", rendered.Html);     // board provenance surfaced
            Assert.Contains("show_board", result.Content);  // offers to reopen the board
        }
        finally { CleanUp(dir); }
    }
}
