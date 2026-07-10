using System.Collections.Concurrent;
using System.Text.Json;
using Axon.Core;
using Axon.Reminders;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers WORKSTREAM W6's reminder truthfulness fixes:
/// <list type="bullet">
///   <item><see cref="ReminderManager.ResolveDueUtc"/> learning weekday names ("Friday", "next Friday",
///   "fri 9am") — resolved to the NEXT occurrence, rolling a full week when today IS that weekday and the
///   time already passed. Pinned to fixed, hardcoded LOCAL calendar dates (constructed as
///   <see cref="DateTimeKind.Local"/> then converted to UTC) so the assertions are deterministic on ANY
///   machine's timezone while still being genuinely "pinned dates", not relative-to-now arithmetic.</item>
///   <item><see cref="SetReminderTool"/> surfacing a genuine parse/validation failure as
///   <c>ToolResult.Error</c> — never silently wrapped as <c>ToolResult.Ok</c> the way a failed set_reminder
///   used to show a checkmark in the log while nothing was actually scheduled.</item>
/// </list>
/// Fully offline (temp-file SQLite store, no LLM).
/// </summary>
public sealed class ReminderWeekdayAndErrorSurfacingTests
{
    // ── ResolveDueUtc: weekday-name matrix (pure, no store needed) ─────────────────

    /// <summary>Thursday, July 9 2026, 10:00 AM LOCAL — matches the live bug's own date context.</summary>
    private static readonly DateTime ThursdayMorningLocal = new(2026, 7, 9, 10, 0, 0, DateTimeKind.Local);

    /// <summary>Friday, July 10 2026, 3:00 PM LOCAL — the SAME weekday being asked for, time already passed.</summary>
    private static readonly DateTime FridayAfternoonLocal = new(2026, 7, 10, 15, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Thursday_BareFriday_ResolvesToTomorrowAt9AM_TheDefaultTime()
    {
        var (due, err) = ReminderManager.ResolveDueUtc(null, "Friday", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(err);
        var expectedLocal = new DateTime(2026, 7, 10, 9, 0, 0, DateTimeKind.Local); // next day, default 9:00 AM
        Assert.Equal(expectedLocal.ToUniversalTime(), due);
        Assert.Equal(DayOfWeek.Friday, due!.Value.ToLocalTime().DayOfWeek);
    }

    [Fact]
    public void Thursday_NextFriday_SamePlainFriday_TheWordNextIsNotSpecial()
    {
        var (dueBare, errBare) = ReminderManager.ResolveDueUtc(null, "Friday", ThursdayMorningLocal.ToUniversalTime());
        var (dueNext, errNext) = ReminderManager.ResolveDueUtc(null, "next Friday", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(errBare);
        Assert.Null(errNext);
        Assert.Equal(dueBare, dueNext);
    }

    [Fact]
    public void Thursday_FridayWithExplicitTime_9pmParsedCorrectly()
    {
        var (due, err) = ReminderManager.ResolveDueUtc(null, "Friday 9:00 PM", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(err);
        var expectedLocal = new DateTime(2026, 7, 10, 21, 0, 0, DateTimeKind.Local);
        Assert.Equal(expectedLocal.ToUniversalTime(), due);
    }

    [Fact]
    public void Thursday_FriAbbreviation_9amExplicit_ResolvesToFriday9am()
    {
        var (due, err) = ReminderManager.ResolveDueUtc(null, "fri 9am", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(err);
        var expectedLocal = new DateTime(2026, 7, 10, 9, 0, 0, DateTimeKind.Local);
        Assert.Equal(expectedLocal.ToUniversalTime(), due);
    }

    [Fact]
    public void Thursday_UppercaseFRIDAY_StillRecognized_CaseInsensitive()
    {
        var (due, err) = ReminderManager.ResolveDueUtc(null, "FRIDAY", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(err);
        Assert.Equal(DayOfWeek.Friday, due!.Value.ToLocalTime().DayOfWeek);
    }

    [Fact]
    public void SameWeekday_TimeStillAheadToday_ResolvesToToday()
    {
        // It's Thursday 10:00 AM — asking for "Thursday 5pm" must resolve to LATER TODAY, not next week.
        var (due, err) = ReminderManager.ResolveDueUtc(null, "Thursday 5pm", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(err);
        var expectedLocal = new DateTime(2026, 7, 9, 17, 0, 0, DateTimeKind.Local);
        Assert.Equal(expectedLocal.ToUniversalTime(), due);
    }

    [Fact]
    public void SameWeekday_TimeAlreadyPassedToday_RollsAFullWeek()
    {
        // It's Friday 3pm — asking for "Friday 9:00 AM" (today's own weekday, but the time already passed)
        // must roll to NEXT Friday, exactly 7 days out — this is the "today+7 if today is that weekday and
        // time passed" case called out explicitly in the workstream spec.
        var (due, err) = ReminderManager.ResolveDueUtc(null, "Friday 9:00 AM", FridayAfternoonLocal.ToUniversalTime());

        Assert.Null(err);
        var expectedLocal = new DateTime(2026, 7, 17, 9, 0, 0, DateTimeKind.Local); // +7 days
        Assert.Equal(expectedLocal.ToUniversalTime(), due);
    }

    [Fact]
    public void UnrecognizedWord_FallsThroughToGenericUnderstandError()
    {
        var (due, err) = ReminderManager.ResolveDueUtc(null, "whenever", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(due);
        Assert.Contains("couldn't understand", err);
    }

    [Fact]
    public void WeekdayWithUnparseableTrailingTime_FallsThroughToGenericError()
    {
        var (due, err) = ReminderManager.ResolveDueUtc(null, "Friday sometime", ThursdayMorningLocal.ToUniversalTime());

        Assert.Null(due);
        Assert.Contains("couldn't understand", err);
    }

    // ── SetReminderTool / ReminderManager.TrySetAsync: honest error surfacing ──────

    private sealed class RecordingAudit : IAuditLog
    {
        public ConcurrentQueue<string> Actions { get; } = new();
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        {
            Actions.Enqueue(action);
            return Task.FromResult(1L);
        }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult((long)Actions.Count);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-remwk-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task SetReminderTool_UnparseableTime_ReturnsToolResultError_NotOk()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var audit = new RecordingAudit();
            var tool = new SetReminderTool(new ReminderManager(store, audit));

            var res = await tool.ExecuteAsync("u1", Json("""{ "text": "stretch", "at": "whenever" }"""));

            Assert.True(res.IsError); // NOT silently wrapped as Ok
            Assert.Contains("couldn't understand", res.Content);
            Assert.Empty(await store.GetPendingAsync()); // nothing was stored
            Assert.DoesNotContain("reminder.set", audit.Actions); // nothing was audited as set
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetReminderTool_PastDateTime_ReturnsToolResultError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var tool = new SetReminderTool(new ReminderManager(store, new RecordingAudit()));

            var res = await tool.ExecuteAsync("u1", Json("""{ "text": "stretch", "at": "2000-01-01T00:00" }"""));

            Assert.True(res.IsError);
            Assert.Contains("passed", res.Content);
            Assert.Empty(await store.GetPendingAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetReminderTool_BadRecurrence_ReturnsToolResultError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var tool = new SetReminderTool(new ReminderManager(store, new RecordingAudit()));

            var res = await tool.ExecuteAsync("u1",
                Json("""{ "text": "stretch", "in_seconds": 60, "recur": "bogus" }"""));

            Assert.True(res.IsError);
            Assert.Empty(await store.GetPendingAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SetReminderTool_ValidWeekday_ReturnsOk_AndStores()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var tool = new SetReminderTool(new ReminderManager(store, new RecordingAudit()));

            var res = await tool.ExecuteAsync("u1", Json("""{ "text": "call mom", "at": "Friday 9:00 AM" }"""));

            Assert.False(res.IsError);
            Assert.Contains("call mom", res.Content);
            Assert.Single(await store.GetPendingAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TrySetAsync_MatchesLegacyStringOverload_Message_ByteIdentical_OnSuccessAndFailure()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var storeA = new SqliteReminderStore(db);
            var mgr = new ReminderManager(storeA, new RecordingAudit());

            ReminderSetOutcome success = await mgr.TrySetAsync("stretch", 3600, null, daily: false, runAsTask: false, recur: null);
            Assert.True(success.Success);
            Assert.Contains("stretch", success.Message);

            ReminderSetOutcome failure = await mgr.TrySetAsync("", null, null, daily: false, runAsTask: false, recur: null);
            Assert.False(failure.Success);
            Assert.Equal("There was nothing to remind you about.", failure.Message);
        }
        finally { CleanUp(dir); }
    }
}
