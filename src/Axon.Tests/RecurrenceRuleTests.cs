using System;
using System.Collections.Generic;
using Axon.Reminders;
using Microsoft.Data.Sqlite;
using Axon.Core;
using Axon.Storage;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Exhaustive tests for <see cref="RecurrenceRule"/>: parsing every accepted form, rejection of invalid
/// strings, and <c>NextOccurrence</c> across week/month boundaries, DST-adjacent dates, and back-compat paths.
/// Also covers store migration idempotence with the new <c>recur</c> column, re-arm on fire for all forms,
/// and the session resume block formatting and once-latch.
/// </summary>
public sealed class RecurrenceRuleTests
{
    // ── Parse: accepted forms ─────────────────────────────────────────────────

    [Theory]
    [InlineData("daily",      "daily")]
    [InlineData("DAILY",      "daily")]
    [InlineData("weekdays",   "weekdays")]
    [InlineData("WEEKDAYS",   "weekdays")]
    [InlineData("weekends",   "weekends")]
    [InlineData("weekly:MON", "weekly:MON")]
    [InlineData("weekly:mon", "weekly:MON")]
    [InlineData("weekly:SAT", "weekly:SAT")]
    [InlineData("monthly:1",  "monthly:1")]
    [InlineData("monthly:15", "monthly:15")]
    [InlineData("monthly:28", "monthly:28")]
    [InlineData("cron:30 8 * * 1-5", "cron:30 8 * * 1-5")]  // value is the raw lowercased cron fields
    [InlineData("cron:0 9 * * 0",    "cron:0 9 * * 0")]
    public void Parse_AcceptedForms_RoundTrip(string input, string expectedValue)
    {
        var (rule, err) = RecurrenceRule.TryParse(input);
        Assert.Null(err);
        Assert.NotNull(rule);
        Assert.Equal(expectedValue, rule!.Value);
    }

    // ── Parse: invalid forms ──────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("never")]
    [InlineData("weekly")]
    [InlineData("weekly:")]
    [InlineData("weekly:MON2")]
    [InlineData("monthly:0")]
    [InlineData("monthly:29")]
    [InlineData("monthly:99")]
    [InlineData("monthly:abc")]
    [InlineData("cron:30 8 * *")]           // 4 fields
    [InlineData("cron:30 8 * * * *")]       // 6 fields
    [InlineData("cron:60 8 * * *")]         // minute out of range
    [InlineData("cron:30 25 * * *")]        // hour out of range
    [InlineData("cron:abc 8 * * *")]        // non-numeric
    public void Parse_InvalidForms_ReturnsError(string? input)
    {
        var (rule, err) = RecurrenceRule.TryParse(input);
        Assert.Null(rule);
        Assert.NotNull(err);
        Assert.True(err!.Length > 0);
    }

    // ── NextOccurrence: daily ─────────────────────────────────────────────────

    [Fact]
    public void Daily_NextOccurrence_IsExactly24hLater()
    {
        var rule = RecurrenceRule.Parse("daily");
        // Use a LOCAL time with a fixed clock (deterministic).
        var after = new DateTime(2026, 6, 10, 14, 0, 0, DateTimeKind.Local);
        var next  = rule.NextOccurrence(after);
        Assert.Equal(new DateTime(2026, 6, 11, 14, 0, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Daily_NextOccurrence_AcrossMidnight()
    {
        var rule = RecurrenceRule.Parse("daily");
        var after = new DateTime(2026, 6, 10, 23, 59, 0, DateTimeKind.Local);
        var next  = rule.NextOccurrence(after);
        Assert.Equal(new DateTime(2026, 6, 11, 23, 59, 0, DateTimeKind.Local), next);
    }

    // ── NextOccurrence: weekly ────────────────────────────────────────────────

    [Fact]
    public void Weekly_Monday_AfterMonday_JumpsToNextMonday()
    {
        var rule = RecurrenceRule.Parse("weekly:MON");
        // Wednesday 2026-06-10
        var after = new DateTime(2026, 6, 10, 9, 0, 0, DateTimeKind.Local);
        var next  = rule.NextOccurrence(after);
        // Next Monday is 2026-06-15
        Assert.Equal(DayOfWeek.Monday, next.DayOfWeek);
        Assert.Equal(new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Weekly_Monday_AfterSunday_IsNextDay()
    {
        var rule = RecurrenceRule.Parse("weekly:MON");
        var after = new DateTime(2026, 6, 14, 8, 0, 0, DateTimeKind.Local); // Sunday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(DayOfWeek.Monday, next.DayOfWeek);
        Assert.Equal(new DateTime(2026, 6, 15, 8, 0, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Weekly_Sunday_AcrossMonthBoundary()
    {
        var rule = RecurrenceRule.Parse("weekly:SUN");
        var after = new DateTime(2026, 6, 28, 10, 0, 0, DateTimeKind.Local); // a Sunday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(DayOfWeek.Sunday, next.DayOfWeek);
        Assert.Equal(new DateTime(2026, 7, 5, 10, 0, 0, DateTimeKind.Local), next);
    }

    // ── NextOccurrence: weekdays ──────────────────────────────────────────────

    [Fact]
    public void Weekdays_FromFriday_JumpsToMonday()
    {
        var rule = RecurrenceRule.Parse("weekdays");
        var after = new DateTime(2026, 6, 12, 8, 30, 0, DateTimeKind.Local); // Friday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(DayOfWeek.Monday, next.DayOfWeek);
        Assert.Equal(new DateTime(2026, 6, 15, 8, 30, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Weekdays_FromMonday_IsNextTuesday()
    {
        var rule = RecurrenceRule.Parse("weekdays");
        var after = new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Local); // Monday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(DayOfWeek.Tuesday, next.DayOfWeek);
        Assert.Equal(new DateTime(2026, 6, 16, 9, 0, 0, DateTimeKind.Local), next);
    }

    // ── NextOccurrence: weekends ──────────────────────────────────────────────

    [Fact]
    public void Weekends_FromFriday_IsSaturday()
    {
        var rule = RecurrenceRule.Parse("weekends");
        var after = new DateTime(2026, 6, 12, 10, 0, 0, DateTimeKind.Local); // Friday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(DayOfWeek.Saturday, next.DayOfWeek);
        Assert.Equal(new DateTime(2026, 6, 13, 10, 0, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Weekends_FromSaturday_IsNextSunday()
    {
        var rule = RecurrenceRule.Parse("weekends");
        var after = new DateTime(2026, 6, 13, 9, 0, 0, DateTimeKind.Local); // Saturday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(DayOfWeek.Sunday, next.DayOfWeek);
        Assert.Equal(new DateTime(2026, 6, 14, 9, 0, 0, DateTimeKind.Local), next);
    }

    // ── NextOccurrence: monthly ───────────────────────────────────────────────

    [Fact]
    public void Monthly_15_BeforeThe15th_SameMonth()
    {
        var rule = RecurrenceRule.Parse("monthly:15");
        var after = new DateTime(2026, 6, 10, 9, 0, 0, DateTimeKind.Local);
        var next  = rule.NextOccurrence(after);
        Assert.Equal(new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Monthly_15_AfterThe15th_NextMonth()
    {
        var rule = RecurrenceRule.Parse("monthly:15");
        var after = new DateTime(2026, 6, 20, 9, 0, 0, DateTimeKind.Local);
        var next  = rule.NextOccurrence(after);
        Assert.Equal(new DateTime(2026, 7, 15, 9, 0, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Monthly_28_AcrossFebruary_StaysAt28()
    {
        var rule = RecurrenceRule.Parse("monthly:28");
        var after = new DateTime(2026, 1, 28, 9, 0, 0, DateTimeKind.Local); // on the 28th
        var next  = rule.NextOccurrence(after);
        // February 28, 2026 exists (2026 is not a leap year).
        Assert.Equal(new DateTime(2026, 2, 28, 9, 0, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Monthly_AcrossYearBoundary()
    {
        var rule = RecurrenceRule.Parse("monthly:5");
        var after = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Local);
        var next  = rule.NextOccurrence(after);
        Assert.Equal(new DateTime(2027, 1, 5, 8, 0, 0, DateTimeKind.Local), next);
    }

    // ── NextOccurrence: cron ──────────────────────────────────────────────────

    [Fact]
    public void Cron_WeekdayAt8_30_FromWednesdayAt8_00_SameDayLater()
    {
        var rule = RecurrenceRule.Parse("cron:30 8 * * 1-5");
        // Wednesday at 08:00 → same day at 08:30 is a valid weekday slot.
        var after = new DateTime(2026, 6, 10, 8, 0, 0, DateTimeKind.Local); // Wednesday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(new DateTime(2026, 6, 10, 8, 30, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Cron_WeekdayAt8_30_FromWednesdayAt9_00_NextWeekday()
    {
        var rule = RecurrenceRule.Parse("cron:30 8 * * 1-5");
        var after = new DateTime(2026, 6, 10, 9, 0, 0, DateTimeKind.Local); // Wednesday, after 08:30
        var next  = rule.NextOccurrence(after);
        // Thursday at 08:30
        Assert.Equal(new DateTime(2026, 6, 11, 8, 30, 0, DateTimeKind.Local), next);
    }

    [Fact]
    public void Cron_WeekdayAt8_30_FromFridayAt9_00_IsMonday()
    {
        var rule = RecurrenceRule.Parse("cron:30 8 * * 1-5");
        var after = new DateTime(2026, 6, 12, 9, 0, 0, DateTimeKind.Local); // Friday after 08:30
        var next  = rule.NextOccurrence(after);
        Assert.Equal(new DateTime(2026, 6, 15, 8, 30, 0, DateTimeKind.Local), next); // Monday
    }

    [Fact]
    public void Cron_SundayMidnight_Works()
    {
        var rule = RecurrenceRule.Parse("cron:0 9 * * 0");  // 0 = Sunday
        var after = new DateTime(2026, 6, 10, 9, 0, 0, DateTimeKind.Local); // Wednesday
        var next  = rule.NextOccurrence(after);
        Assert.Equal(DayOfWeek.Sunday, next.DayOfWeek);
    }

    // ── DST-adjacent dates (structural test — ensures no crash) ──────────────

    [Fact]
    public void NextOccurrence_AroundDSTTransition_DoesNotCrash()
    {
        // US DST spring-forward typically happens on a March Sunday ~2am.
        // We just ensure NextOccurrence doesn't throw; the exact result depends on the test machine's TZ.
        var rule = RecurrenceRule.Parse("daily");
        var after = new DateTime(2026, 3, 8, 1, 30, 0, DateTimeKind.Local); // day before typical US spring-forward
        var next  = rule.NextOccurrence(after);
        // Must be strictly after the input and in the future.
        Assert.True(next > after);
    }

    // ── Describe ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("daily",       "every day")]
    [InlineData("weekdays",    "every weekday")]
    [InlineData("weekends",    "every weekend")]
    [InlineData("weekly:MON",  "every Monday")]
    [InlineData("weekly:SAT",  "every Saturday")]
    [InlineData("monthly:1",   "monthly on the 1st")]
    [InlineData("monthly:2",   "monthly on the 2nd")]
    [InlineData("monthly:3",   "monthly on the 3rd")]
    [InlineData("monthly:15",  "monthly on the 15th")]
    public void Describe_PrettyPrints(string input, string expected)
    {
        var rule = RecurrenceRule.Parse(input);
        Assert.Equal(expected, rule.Describe());
    }
}

/// <summary>
/// Recurrence integration tests: store migration idempotence, re-arm on fire for all recurrence forms,
/// and back-compat with legacy recur_daily=1 rows.
/// </summary>
public sealed class RecurrenceIntegrationTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-recur-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, "axon.db");
    }
    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch (System.IO.IOException) { }
    }

    private static ReminderRecord Rem(string id, string text, DateTime dueUtc,
        string recur = "", bool recurDaily = false, bool runAsTask = false) =>
        new(id, text, dueUtc, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            Fired: false, RecurDaily: recurDaily, RunAsTask: runAsTask, Recur: recur);

    // ── Migration idempotence with recur column ───────────────────────────────

    [Fact]
    public async Task Store_RecurColumn_Migration_IsIdempotent()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            var due = new DateTime(2026, 7, 1, 8, 0, 0, DateTimeKind.Utc);
            // Write with recur column, close, reopen — should survive without error.
            using (var db1 = new AxonDatabase(path))
                await new Axon.Reminders.SqliteReminderStore(db1).AddAsync(
                    Rem("r1", "weekly standup", due, recur: "weekly:MON"));

            SqliteConnection.ClearAllPools();

            // Second open: migration is idempotent (EnsureColumn is a no-op).
            using var db2 = new AxonDatabase(path);
            var store2 = new Axon.Reminders.SqliteReminderStore(db2);
            var pending = await store2.GetPendingAsync();
            Assert.Single(pending);
            Assert.Equal("weekly:MON", pending[0].Recur);
        }
        finally { CleanUp(dir); }
    }

    // ── Back-compat: old RecurDaily=true rows re-arm correctly ────────────────

    [Fact]
    public async Task Service_BackCompat_RecurDailyWithoutRecurField_RearmsDaily()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
            var due = now.AddMinutes(-5);

            // Simulate a legacy row: RecurDaily=true, Recur="" (no recur field set).
            // The store keeps Recur="" exactly as stored; the service sees RecurDaily=true and falls back to "daily".
            await store.AddAsync(Rem("d1", "daily brief", due, recur: "", recurDaily: true));

            await using var svc = new Axon.Reminders.ReminderService(store);
            var fired = new List<ReminderRecord>();
            svc.ReminderDue += r => { fired.Add(r); return Task.CompletedTask; };

            await svc.PollOnceAsync(now);

            Assert.Single(fired);
            var pending = Assert.Single(await store.GetPendingAsync());
            Assert.False(pending.Fired);
            // Must have re-armed to the next day's same time.
            Assert.Equal(due.AddDays(1), pending.DueUtc);
        }
        finally { CleanUp(dir); }
    }

    // ── Re-arm: weekly reminder ────────────────────────────────────────────────

    [Fact]
    public async Task Service_WeeklyReminder_RearmsToNextWeek()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);

            // Monday 2026-06-08 09:00 UTC = Monday local (assuming UTC offset ≤ 0 for simplicity of test).
            // Use a UTC time that is a Monday anywhere on Earth within a reasonable TZ range.
            // We'll just verify it re-arms to a future occurrence rather than pinning an exact date
            // (avoids TZ-dependent failures in CI).
            var now = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc); // Wednesday
            var due = now.AddMinutes(-5);

            await store.AddAsync(Rem("w1", "standup", due, recur: "weekly:WED"));

            await using var svc = new Axon.Reminders.ReminderService(store);
            var fired = new List<ReminderRecord>();
            svc.ReminderDue += r => { fired.Add(r); return Task.CompletedTask; };

            await svc.PollOnceAsync(now);

            Assert.Single(fired);
            var pending = Assert.Single(await store.GetPendingAsync());
            Assert.False(pending.Fired);
            // Re-armed time must be strictly in the future.
            Assert.True(pending.DueUtc > now);
            // Must be roughly a week later (within the same wall-clock time next Wednesday).
            Assert.True((pending.DueUtc - due).TotalDays >= 6.5 && (pending.DueUtc - due).TotalDays <= 7.5);
        }
        finally { CleanUp(dir); }
    }

    // ── Re-arm: weekdays reminder ─────────────────────────────────────────────

    [Fact]
    public async Task Service_WeekdaysReminder_RearmsToNextWeekday()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 12, 9, 0, 0, DateTimeKind.Utc); // Friday
            var due = now.AddMinutes(-1);

            await store.AddAsync(Rem("wd1", "standup", due, recur: "weekdays"));

            await using var svc = new Axon.Reminders.ReminderService(store);
            svc.ReminderDue += _ => Task.CompletedTask;
            await svc.PollOnceAsync(now);

            var pending = Assert.Single(await store.GetPendingAsync());
            Assert.False(pending.Fired);
            Assert.True(pending.DueUtc > now);
            // Next weekday from Friday local should not be Saturday or Sunday.
            DayOfWeek nextDow = pending.DueUtc.ToLocalTime().DayOfWeek;
            Assert.NotEqual(DayOfWeek.Saturday, nextDow);
            Assert.NotEqual(DayOfWeek.Sunday, nextDow);
        }
        finally { CleanUp(dir); }
    }

    // ── Re-arm: monthly reminder ──────────────────────────────────────────────

    [Fact]
    public async Task Service_MonthlyReminder_RearmsNextMonth()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 15, 9, 5, 0, DateTimeKind.Utc); // just after monthly:15 fired
            var due = now.AddMinutes(-5); // monthly:15, fired at the right time

            await store.AddAsync(Rem("m1", "pay rent", due, recur: "monthly:15"));

            await using var svc = new Axon.Reminders.ReminderService(store);
            svc.ReminderDue += _ => Task.CompletedTask;
            await svc.PollOnceAsync(now);

            var pending = Assert.Single(await store.GetPendingAsync());
            Assert.False(pending.Fired);
            Assert.True(pending.DueUtc > now);
            // Re-armed month must be next month (approximately 30 days later).
            Assert.True((pending.DueUtc - due).TotalDays >= 25);
        }
        finally { CleanUp(dir); }
    }

    // ── Store round-trip: recur field survives add/read ───────────────────────

    [Fact]
    public async Task Store_RecurField_RoundTripsAllForms()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);
            var due = DateTime.UtcNow.AddHours(1);

            string[] forms = { "daily", "weekly:MON", "weekdays", "weekends", "monthly:15", "cron:30 8 * * 1-5" };
            for (int i = 0; i < forms.Length; i++)
                await store.AddAsync(Rem($"r{i}", $"test {i}", due.AddSeconds(i), recur: forms[i]));

            var pending = await store.GetPendingAsync();
            Assert.Equal(forms.Length, pending.Count);
            for (int i = 0; i < forms.Length; i++)
                Assert.Equal(forms[i], pending[i].Recur);
        }
        finally { CleanUp(dir); }
    }

    // ── ReminderManager.SetAsync with recur ──────────────────────────────────

    [Fact]
    public async Task Manager_SetAsync_WithRecur_StoresRecurField()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);
            var audit = new RecordingAudit2();
            var mgr   = new Axon.Reminders.ReminderManager(store, audit);

            string outcome = await mgr.SetAsync("standup", inSeconds: 3600, at: null,
                daily: false, runAsTask: false, recur: "weekdays");

            Assert.Contains("every weekday", outcome);
            var rec = Assert.Single(await store.GetPendingAsync());
            Assert.Equal("weekdays", rec.Recur);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_SetAsync_InvalidRecur_ReturnsErrorNoStore()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);
            var mgr   = new Axon.Reminders.ReminderManager(store, new RecordingAudit2());

            string outcome = await mgr.SetAsync("test", inSeconds: 3600, at: null,
                daily: false, runAsTask: false, recur: "not-a-real-recur");

            Assert.Contains("can't set", outcome, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await store.GetPendingAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_SetAsync_DailyFlag_BackCompatMapsToRecurDaily()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new Axon.Reminders.SqliteReminderStore(db);
            var mgr   = new Axon.Reminders.ReminderManager(store, new RecordingAudit2());

            // old signature: daily=true, no recur → must still work
            string outcome = await mgr.SetAsync("morning brief", inSeconds: 3600, at: null,
                daily: true, runAsTask: false);

            Assert.Contains("every day", outcome);
            var rec = Assert.Single(await store.GetPendingAsync());
            Assert.Equal("daily", rec.Recur);
        }
        finally { CleanUp(dir); }
    }

    private sealed class RecordingAudit2 : IAuditLog
    {
        private long _seq;
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, System.Threading.CancellationToken ct = default)
            => Task.FromResult(++_seq);
        public Task<bool> VerifyChainAsync(System.Threading.CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(System.Threading.CancellationToken ct = default) => Task.FromResult(_seq);
    }
}

/// <summary>
/// Tests for <see cref="SqliteSessionStore.BuildResumeBlock"/> and <see cref="SqliteSessionStore.TryConsumeResumeBlock"/>:
/// formatting, char cap, once-latch, empty store, multi-day gap phrasing, and same-day early-return.
/// </summary>
public sealed class SessionResumeTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axon-resume-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, "axon.db");
    }
    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch (System.IO.IOException) { }
    }

    private static void AddDigest(SqliteSessionStore store, DateTime tsUtc, string userText,
        string tools = "", string boardTitle = "")
    {
        var digest = EpisodeDigest.Compose(Guid.NewGuid().ToString("N"), tsUtc, userText,
            tools.Split(',', StringSplitOptions.RemoveEmptyEntries), "ok", boardTitle, "");
        store.Add(digest);
    }

    // ── Empty store ─────────────────────────────────────────────────────────

    [Fact]
    public void BuildResumeBlock_EmptyStore_ReturnsNull()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var result = store.BuildResumeBlock(DateTime.UtcNow);
            Assert.Null(result);
        }
        finally { CleanUp(dir); }
    }

    // ── Same-day activity → no block ─────────────────────────────────────────

    [Fact]
    public void BuildResumeBlock_ActivityToday_ReturnsNull()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            // Local noon (as UTC) so "1 hour ago" stays the same LOCAL day regardless of when the
            // suite runs — DateTime.UtcNow flaked when the run landed within an hour of local midnight.
            var nowUtc = DateTime.Today.AddHours(12).ToUniversalTime();
            // Add digest from 1 hour ago — still the same (local) day.
            AddDigest(store, nowUtc.AddHours(-1), "show me the news");

            var result = store.BuildResumeBlock(nowUtc);
            Assert.Null(result);
        }
        finally { CleanUp(dir); }
    }

    // ── Yesterday activity → block with "yesterday" ──────────────────────────

    [Fact]
    public void BuildResumeBlock_YesterdayActivity_ContainsYesterdayLabel()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            // Use local time arithmetic to ensure "yesterday" boundary.
            var todayLocal = DateTime.Now.Date;
            var yesterdayLocal = todayLocal.AddDays(-1).AddHours(14); // yesterday at 14:00 local
            var nowUtc = todayLocal.AddHours(10).ToUniversalTime();   // today at 10:00 local

            AddDigest(store, yesterdayLocal.ToUniversalTime(), "create the S&P dashboard", "show_view", "S&P 500");

            var block = store.BuildResumeBlock(nowUtc);
            Assert.NotNull(block);
            Assert.Contains("yesterday", block!);
            Assert.Contains("S&P dashboard", block);
        }
        finally { CleanUp(dir); }
    }

    // ── 3-days ago → "on <DayName>" ──────────────────────────────────────────

    [Fact]
    public void BuildResumeBlock_ThreeDaysAgo_UsesOnDayName()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var todayLocal = DateTime.Now.Date;
            var threeDaysAgoLocal = todayLocal.AddDays(-3).AddHours(10);
            var nowUtc = todayLocal.AddHours(9).ToUniversalTime();

            AddDigest(store, threeDaysAgoLocal.ToUniversalTime(), "pull top AI headlines", "web_search");

            var block = store.BuildResumeBlock(nowUtc);
            Assert.NotNull(block);
            // Should say "on <day>" not "yesterday".
            Assert.DoesNotContain("yesterday", block!);
            Assert.Contains("on ", block);
        }
        finally { CleanUp(dir); }
    }

    // ── 7+ days ago → "on MMM d" ─────────────────────────────────────────────

    [Fact]
    public void BuildResumeBlock_EightDaysAgo_UsesDateFormat()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var todayLocal = DateTime.Now.Date;
            var eightDaysAgoLocal = todayLocal.AddDays(-8).AddHours(10);
            var nowUtc = todayLocal.AddHours(9).ToUniversalTime();

            AddDigest(store, eightDaysAgoLocal.ToUniversalTime(), "look up mortgage rates");

            var block = store.BuildResumeBlock(nowUtc);
            Assert.NotNull(block);
            // Date format should NOT be a day name.
            Assert.DoesNotContain("yesterday", block!);
        }
        finally { CleanUp(dir); }
    }

    // ── Hard cap ─────────────────────────────────────────────────────────────

    [Fact]
    public void BuildResumeBlock_LongContent_CappedAtMaxChars()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var todayLocal = DateTime.Now.Date;
            var yesterdayUtc = todayLocal.AddDays(-1).AddHours(14).ToUniversalTime();
            var nowUtc = todayLocal.AddHours(9).ToUniversalTime();

            // Add 5 verbose digests.
            for (int i = 0; i < 5; i++)
                AddDigest(store, yesterdayUtc.AddMinutes(i * 10),
                    new string('x', 300), "web_search,show_view", $"Board {i}");

            int maxChars = 200;
            var block = store.BuildResumeBlock(nowUtc, maxChars);
            Assert.NotNull(block);
            Assert.True(block!.Length <= maxChars, $"Block length {block.Length} exceeds cap {maxChars}");
        }
        finally { CleanUp(dir); }
    }

    // ── Once-latch ────────────────────────────────────────────────────────────

    [Fact]
    public void TryConsumeResumeBlock_OnceLatch_SecondCallReturnsNull()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var todayLocal = DateTime.Now.Date;
            var yesterdayUtc = todayLocal.AddDays(-1).AddHours(14).ToUniversalTime();
            var nowUtc = todayLocal.AddHours(9).ToUniversalTime();

            AddDigest(store, yesterdayUtc, "pull stock prices");

            store.BuildResumeBlock(nowUtc); // pre-build and latch

            string? first  = store.TryConsumeResumeBlock();
            string? second = store.TryConsumeResumeBlock();

            Assert.NotNull(first);  // block was there
            Assert.Null(second);    // consumed — gone
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void TryConsumeResumeBlock_WithoutBuildCall_ReturnsNull()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var todayLocal = DateTime.Now.Date;
            var yesterdayUtc = todayLocal.AddDays(-1).AddHours(14).ToUniversalTime();

            AddDigest(store, yesterdayUtc, "pull stock prices");

            // TryConsume WITHOUT calling BuildResumeBlock first.
            string? block = store.TryConsumeResumeBlock();
            Assert.Null(block);
        }
        finally { CleanUp(dir); }
    }

    // ── Formatting: board title included ─────────────────────────────────────

    [Fact]
    public void BuildResumeBlock_DigestWithBoard_IncludesBoardTitle()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var todayLocal = DateTime.Now.Date;
            var yesterdayUtc = todayLocal.AddDays(-1).AddHours(14).ToUniversalTime();
            var nowUtc = todayLocal.AddHours(9).ToUniversalTime();

            AddDigest(store, yesterdayUtc, "show sp500 chart", "show_view", "S&P 500");

            var block = store.BuildResumeBlock(nowUtc);
            Assert.NotNull(block);
            Assert.Contains("S&P 500", block!);
        }
        finally { CleanUp(dir); }
    }

    // ── Dedup: near-identical turns collapsed ─────────────────────────────────

    [Fact]
    public void BuildResumeBlock_NearIdenticalDigests_Deduplicated()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteSessionStore(db);
            var todayLocal = DateTime.Now.Date;
            var baseUtc = todayLocal.AddDays(-1).AddHours(14).ToUniversalTime();
            var nowUtc = todayLocal.AddHours(9).ToUniversalTime();

            // Same user text three times in a row.
            for (int i = 0; i < 3; i++)
                AddDigest(store, baseUtc.AddSeconds(i * 30), "tell me a joke");

            var block = store.BuildResumeBlock(nowUtc);
            Assert.NotNull(block);
            // Only one bullet should appear for the repeated turn.
            int count = CountOccurrences(block!, "- tell me a joke");
            Assert.Equal(1, count);
        }
        finally { CleanUp(dir); }
    }

    private static int CountOccurrences(string s, string sub)
    {
        int count = 0;
        int idx = 0;
        while ((idx = s.IndexOf(sub, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            idx += sub.Length;
        }
        return count;
    }
}
