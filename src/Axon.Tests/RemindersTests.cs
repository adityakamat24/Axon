using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Axon.Core;
using Axon.Reminders;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the reminders/timers feature (AXON_PRD.md §14) end-to-end, fully OFFLINE (no LLM, no network):
/// <list type="bullet">
///   <item><see cref="SqliteReminderStore"/> over a temp-file <see cref="AxonDatabase"/> — add→read round-trips
///   every field (UTC-stable), the due/pending queries honor the fired flag + due ordering, mark-fired and
///   cancel behave, and the migration is idempotent across reopen;</item>
///   <item><see cref="ReminderManager.ResolveDueUtc"/> — the pure "when" resolver: relative seconds, bare
///   time-of-day (next occurrence), full datetime, and every rejection (past / too-far / unparseable / none);</item>
///   <item><see cref="ReminderManager"/> — set/list/cancel audit correctly and refuse a past time without storing;</item>
///   <item><see cref="ReminderService"/> — a single poll sweep fires due reminders oldest-first, marks them so
///   they never re-fire, and survives a throwing handler;</item>
///   <item>the three tools — honest tiers/scopes (none dangerous), and the execute paths.</item>
/// </list>
/// </summary>
public sealed class RemindersTests
{
    // ── fakes ──────────────────────────────────────────────────────────────────
    private sealed class RecordingAudit : IAuditLog
    {
        private long _seq;
        public ConcurrentQueue<(string Action, string Scope, string Result)> Records { get; } = new();
        public IReadOnlyList<string> Actions => Records.Select(r => r.Action).ToArray();
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        {
            Records.Enqueue((action, scope, result));
            return Task.FromResult(++_seq);
        }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(_seq);
    }

    // ── harness ────────────────────────────────────────────────────────────────
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-rem-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    private static ReminderRecord Rem(string id, string text, DateTime dueUtc, bool fired = false) =>
        new(id, text, dueUtc, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), fired);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // ── SqliteReminderStore ──────────────────────────────────────────────────────

    [Fact]
    public async Task Store_Add_Read_RoundTripsEveryField()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var due = new DateTime(2026, 6, 2, 9, 15, 30, DateTimeKind.Utc);
            var rec = Rem("r1", "call the dentist", due);

            await store.AddAsync(rec);
            var pending = await store.GetPendingAsync();

            Assert.Single(pending);
            Assert.Equal(rec, pending[0]); // record value-equality covers text + UTC dates + fired
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Store_GetDue_ReturnsOnlyDueUnfired_OldestFirst()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);

            await store.AddAsync(Rem("old", "overdue 10m", now.AddMinutes(-10)));
            await store.AddAsync(Rem("recent", "due just now", now.AddMinutes(-1)));
            await store.AddAsync(Rem("future", "not yet", now.AddMinutes(30)));
            await store.AddAsync(Rem("done", "already fired", now.AddMinutes(-20), fired: true));

            var due = await store.GetDueAsync(now);

            // Only the two unfired+past, oldest-due first; the future + already-fired excluded.
            Assert.Equal(new[] { "old", "recent" }, due.Select(r => r.Id).ToArray());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Store_MarkFired_RemovesFromDueAndPending()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
            await store.AddAsync(Rem("r1", "ping", now.AddMinutes(-1)));

            await store.MarkFiredAsync("r1");

            Assert.Empty(await store.GetDueAsync(now));
            Assert.Empty(await store.GetPendingAsync());
            await store.MarkFiredAsync("nonexistent"); // no-op, no throw
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Store_Cancel_DeletesRows_ReturnsCount()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
            await store.AddAsync(Rem("a", "one", now.AddMinutes(5)));
            await store.AddAsync(Rem("b", "two", now.AddMinutes(10)));
            await store.AddAsync(Rem("c", "three", now.AddMinutes(15)));

            int removed = await store.CancelAsync(new[] { "a", "c", "missing" });
            Assert.Equal(2, removed);
            Assert.Equal(new[] { "b" }, (await store.GetPendingAsync()).Select(r => r.Id).ToArray());
            Assert.Equal(0, await store.CancelAsync(Array.Empty<string>()));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Store_Migration_Idempotent_PersistsAcrossReopen()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            var due = new DateTime(2026, 7, 1, 8, 0, 0, DateTimeKind.Utc);
            using (var db1 = new AxonDatabase(path))
                await new SqliteReminderStore(db1).AddAsync(Rem("r1", "persist me", due));

            using var db2 = new AxonDatabase(path); // CREATE TABLE IF NOT EXISTS is a no-op; the row persists
            var pending = await new SqliteReminderStore(db2).GetPendingAsync();
            Assert.Single(pending);
            Assert.Equal("persist me", pending[0].Text);
            Assert.Equal(due, pending[0].DueUtc);
        }
        finally { CleanUp(dir); }
    }

    // ── ReminderManager.ResolveDueUtc (pure) ──────────────────────────────────────

    [Fact]
    public void Resolve_RelativeSeconds_AddsToNow()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var (due, err) = ReminderManager.ResolveDueUtc(3600, null, now);
        Assert.Null(err);
        Assert.Equal(now.AddHours(1), due);
    }

    [Fact]
    public void Resolve_RelativeSeconds_OverHorizon_Rejected()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var (due, err) = ReminderManager.ResolveDueUtc(int.MaxValue, null, now);
        Assert.Null(due);
        Assert.Contains("year", err);
    }

    [Fact]
    public void Resolve_BareTime_FutureToday_ResolvesToTimeOfDay()
    {
        var now = DateTime.UtcNow;
        var local = now.ToLocalTime();
        var target = local.AddHours(3);
        string at = target.ToString("HH:mm", CultureInfo.InvariantCulture);

        var (due, err) = ReminderManager.ResolveDueUtc(null, at, now);

        Assert.Null(err);
        Assert.NotNull(due);
        Assert.True(due!.Value > now, "a bare time must resolve to the future");
        // Resolves to the requested local clock time (within the next day).
        Assert.Equal(target.Hour, due.Value.ToLocalTime().Hour);
        Assert.Equal(target.Minute, due.Value.ToLocalTime().Minute);
        Assert.True(due.Value <= now.AddHours(25));
    }

    [Fact]
    public void Resolve_BareTime_AlreadyPastToday_RollsToTomorrow()
    {
        var now = DateTime.UtcNow;
        var local = now.ToLocalTime();
        var target = local.AddHours(-3); // earlier today → must roll forward
        string at = target.ToString("HH:mm", CultureInfo.InvariantCulture);

        var (due, err) = ReminderManager.ResolveDueUtc(null, at, now);

        Assert.Null(err);
        Assert.NotNull(due);
        Assert.True(due!.Value > now, "a past time-of-day must roll to its next occurrence");
        Assert.Equal(target.Hour, due.Value.ToLocalTime().Hour);
        Assert.Equal(target.Minute, due.Value.ToLocalTime().Minute);
    }

    [Fact]
    public void Resolve_FullLocalDateTime_ParsedToUtc()
    {
        var now = DateTime.UtcNow;
        var targetLocal = now.ToLocalTime().AddDays(1);
        // zero the seconds so the "HH:mm" round-trip is exact
        targetLocal = new DateTime(targetLocal.Year, targetLocal.Month, targetLocal.Day, targetLocal.Hour, targetLocal.Minute, 0, DateTimeKind.Local);
        string at = targetLocal.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);

        var (due, err) = ReminderManager.ResolveDueUtc(null, at, now);

        Assert.Null(err);
        Assert.NotNull(due);
        Assert.True(Math.Abs((due!.Value - targetLocal.ToUniversalTime()).TotalSeconds) < 1);
    }

    [Fact]
    public void Resolve_PastDateTime_Rejected()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var (due, err) = ReminderManager.ResolveDueUtc(null, "2020-01-01T09:00", now);
        Assert.Null(due);
        Assert.Contains("passed", err);
    }

    [Fact]
    public void Resolve_Unparseable_Rejected()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var (due, err) = ReminderManager.ResolveDueUtc(null, "sometime soonish", now);
        Assert.Null(due);
        Assert.Contains("couldn't understand", err);
    }

    [Fact]
    public void Resolve_NothingGiven_Rejected()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var (due, err) = ReminderManager.ResolveDueUtc(null, null, now);
        Assert.Null(due);
        Assert.Contains("WHEN", err);
    }

    // ── ReminderManager (set / list / cancel + audit) ─────────────────────────────

    [Fact]
    public async Task Manager_Set_StoresAndAudits()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var audit = new RecordingAudit();
            var mgr = new ReminderManager(store, audit);

            var before = DateTime.UtcNow;
            string outcome = await mgr.SetAsync("stretch", 3600, null);
            var after = DateTime.UtcNow;

            Assert.Contains("stretch", outcome);
            Assert.Contains("reminder.set", audit.Actions);
            var pending = await store.GetPendingAsync();
            Assert.Single(pending);
            Assert.InRange(pending[0].DueUtc, before.AddHours(1).AddSeconds(-2), after.AddHours(1).AddSeconds(2));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_Set_EmptyText_NoStoreNoAudit()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var audit = new RecordingAudit();
            var mgr = new ReminderManager(store, audit);

            string outcome = await mgr.SetAsync("   ", 60, null);
            Assert.Contains("nothing", outcome);
            Assert.Empty(await store.GetPendingAsync());
            Assert.DoesNotContain("reminder.set", audit.Actions);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_Set_PastTime_ReturnsErrorWithoutStoring()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var audit = new RecordingAudit();
            var mgr = new ReminderManager(store, audit);

            string outcome = await mgr.SetAsync("too late", null, "2000-01-01T00:00");
            Assert.Contains("passed", outcome);
            Assert.Empty(await store.GetPendingAsync());
            Assert.DoesNotContain("reminder.set", audit.Actions);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_Cancel_ByQuery_RemovesMatching_AndAudits()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var audit = new RecordingAudit();
            var mgr = new ReminderManager(store, audit);
            await mgr.SetAsync("call mom", 3600, null);
            await mgr.SetAsync("buy milk", 7200, null);

            int removed = await mgr.CancelAsync("mom", all: false);
            Assert.Equal(1, removed);
            Assert.Contains("reminder.cancel", audit.Actions);
            Assert.Equal(new[] { "buy milk" }, (await store.GetPendingAsync()).Select(r => r.Text).ToArray());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_Cancel_All_ClearsEverything()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var mgr = new ReminderManager(store, new RecordingAudit());
            await mgr.SetAsync("a", 60, null);
            await mgr.SetAsync("b", 120, null);

            int removed = await mgr.CancelAsync(null, all: true);
            Assert.Equal(2, removed);
            Assert.Empty(await store.GetPendingAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_Cancel_NoMatch_ReturnsZero_NoAudit()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var audit = new RecordingAudit();
            var mgr = new ReminderManager(store, audit);
            await mgr.SetAsync("call mom", 3600, null);

            Assert.Equal(0, await mgr.CancelAsync("dentist", all: false));
            Assert.DoesNotContain("reminder.cancel", audit.Actions);
        }
        finally { CleanUp(dir); }
    }

    // ── ReminderService (the scheduler sweep) ─────────────────────────────────────

    [Fact]
    public async Task Service_PollOnce_FiresDueOldestFirst_MarksFired_NoRefire()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
            await store.AddAsync(Rem("r2", "five ago", now.AddMinutes(-5)));
            await store.AddAsync(Rem("r1", "ten ago", now.AddMinutes(-10)));
            await store.AddAsync(Rem("future", "later", now.AddMinutes(30)));

            await using var svc = new ReminderService(store, TimeSpan.FromMilliseconds(50));
            var fired = new List<string>();
            svc.ReminderDue += r => { fired.Add(r.Text); return Task.CompletedTask; };

            await svc.PollOnceAsync(now);
            Assert.Equal(new[] { "ten ago", "five ago" }, fired); // oldest-due first

            // Second sweep: the two are now marked fired → nothing re-fires.
            fired.Clear();
            await svc.PollOnceAsync(now);
            Assert.Empty(fired);
            Assert.Equal(new[] { "later" }, (await store.GetPendingAsync()).Select(r => r.Text).ToArray());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Service_PollOnce_ThrowingHandler_StillMarksFired_AndContinues()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
            await store.AddAsync(Rem("bad", "boom", now.AddMinutes(-10)));
            await store.AddAsync(Rem("good", "ok", now.AddMinutes(-5)));

            await using var svc = new ReminderService(store);
            var seen = new List<string>();
            svc.ReminderDue += r =>
            {
                seen.Add(r.Text);
                if (r.Text == "boom") throw new InvalidOperationException("handler blew up");
                return Task.CompletedTask;
            };

            await svc.PollOnceAsync(now); // must not throw

            Assert.Equal(new[] { "boom", "ok" }, seen);          // the throw didn't stop the sweep
            Assert.Empty(await store.GetPendingAsync());         // BOTH marked fired (mark precedes announce)
        }
        finally { CleanUp(dir); }
    }

    // ── Daily / run-as-task reminders (briefings + scheduled tasks) ───────────────────

    [Fact]
    public async Task Store_RoundTrips_DailyAndRunAsTaskFlags()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var rec = new ReminderRecord("b1", "give my morning briefing",
                new DateTime(2026, 6, 4, 2, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc),
                Fired: false, RecurDaily: true, RunAsTask: true);

            await store.AddAsync(rec);
            var pending = await store.GetPendingAsync();

            // Value-equality — a column persisted but not selected would silently read back as false.
            Assert.Equal(rec, Assert.Single(pending));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Service_PollOnce_DailyReminder_RearmsPlusOneDay_InsteadOfFiring()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
            var due = now.AddMinutes(-5);
            await store.AddAsync(Rem("d1", "daily brief", due) with { RecurDaily = true, RunAsTask = true });

            await using var svc = new ReminderService(store);
            var fired = new List<ReminderRecord>();
            svc.ReminderDue += r => { fired.Add(r); return Task.CompletedTask; };

            await svc.PollOnceAsync(now);

            // It FIRED (with its flags intact for the handler's run-as-task dispatch)…
            Assert.True(Assert.Single(fired).RunAsTask);
            // …and stays PENDING, re-armed to the same time tomorrow (not marked fired).
            var pending = Assert.Single(await store.GetPendingAsync());
            Assert.False(pending.Fired);
            Assert.Equal(due.AddDays(1), pending.DueUtc);

            // The same sweep again: not due anymore — no double fire.
            fired.Clear();
            await svc.PollOnceAsync(now);
            Assert.Empty(fired);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Service_PollOnce_DailyOverdueByDays_RearmsToNextFutureOccurrence()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 5, 12, 0, 0, DateTimeKind.Utc);
            var due = new DateTime(2026, 6, 2, 7, 30, 0, DateTimeKind.Utc); // machine was off for 3 days
            await store.AddAsync(Rem("d1", "daily brief", due) with { RecurDaily = true });

            await using var svc = new ReminderService(store);
            svc.ReminderDue += _ => Task.CompletedTask;
            await svc.PollOnceAsync(now);

            // One late fire, then the NEXT future 7:30 — not a backlog of catch-up fires.
            Assert.Equal(new DateTime(2026, 6, 6, 7, 30, 0, DateTimeKind.Utc),
                Assert.Single(await store.GetPendingAsync()).DueUtc);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Service_Rearm_PushesDueBack_AndUnfires()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
            var rec = Rem("t1", "one-shot task", now.AddMinutes(-1)) with { RunAsTask = true };
            await store.AddAsync(rec);

            await using var svc = new ReminderService(store);
            await store.MarkFiredAsync("t1"); // the sweep consumed it…
            await svc.RearmAsync(rec, now.AddMinutes(5)); // …but the app was busy → defer

            var pending = Assert.Single(await store.GetPendingAsync());
            Assert.False(pending.Fired);
            Assert.Equal(now.AddMinutes(5), pending.DueUtc);
            Assert.True(pending.RunAsTask);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Database_ColumnMigration_IsIdempotent_AcrossReopen()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // First open creates the table + columns; the second open re-runs Migrate (EnsureColumn must no-op).
            using (var db1 = new AxonDatabase(path))
            {
                var store = new SqliteReminderStore(db1);
                await store.AddAsync(Rem("r1", "x", DateTime.UtcNow.AddHours(1)) with { RecurDaily = true });
            }
            SqliteConnection.ClearAllPools();
            using var db2 = new AxonDatabase(path);
            var store2 = new SqliteReminderStore(db2);

            Assert.True(Assert.Single(await store2.GetPendingAsync()).RecurDaily); // survived the reopen
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_SetAsync_PersistsDailyAndRunAsTask()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var manager = new ReminderManager(store, new RecordingAudit());

            string outcome = await manager.SetAsync("give my briefing", inSeconds: 3600, at: null,
                daily: true, runAsTask: true);

            Assert.Contains("every day", outcome);
            var rec = Assert.Single(await store.GetPendingAsync());
            Assert.True(rec.RecurDaily);
            Assert.True(rec.RunAsTask);
        }
        finally { CleanUp(dir); }
    }

    // ── tools: descriptors + execute ──────────────────────────────────────────────

    [Fact]
    public void Tools_Descriptors_HonestTiers_NoneDangerous()
    {
        var mgr = NullManager();
        var tools = ReminderToolFactory.CreateAll(mgr).ToList();

        Assert.Equal(new[] { "set_reminder", "list_reminders", "cancel_reminder" }, tools.Select(t => t.Descriptor.Name).ToArray());
        Assert.All(tools, t => Assert.False(t.Descriptor.Scope.IsDangerous)); // no money/FsWrite ⇒ no readiness gate

        ToolDescriptor Get(string n) => tools.Single(t => t.Descriptor.Name == n).Descriptor;
        Assert.Equal(ToolTier.KnownSkill, Get("set_reminder").Tier);
        Assert.Equal(ToolTier.ReadOnlyPerception, Get("list_reminders").Tier);
        Assert.Equal(ToolTier.KnownSkill, Get("cancel_reminder").Tier);
        Assert.False(Get("set_reminder").Scope.RequiresConfirmation);
    }

    [Fact]
    public async Task Tool_SetReminder_Execute_StoresAndConfirms()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var tool = new SetReminderTool(new ReminderManager(store, new RecordingAudit()));

            var res = await tool.ExecuteAsync("u1", Json("""{ "text": "take a break", "in_seconds": 1200 }"""));
            Assert.False(res.IsError);
            Assert.Contains("take a break", res.Content);
            Assert.False(res.ContentIsUntrusted);
            Assert.Single(await store.GetPendingAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Tool_SetReminder_MissingText_IsError()
    {
        var tool = new SetReminderTool(NullManager());
        var res = await tool.ExecuteAsync("u1", Json("""{ "in_seconds": 60 }"""));
        Assert.True(res.IsError);
        Assert.Contains("text", res.Content);
    }

    [Fact]
    public async Task Tool_ListReminders_Execute_EmptyAndPopulated()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteReminderStore(db);
            var mgr = new ReminderManager(store, new RecordingAudit());
            var list = new ListRemindersTool(mgr);

            var empty = await list.ExecuteAsync("u1", Json("{}"));
            Assert.False(empty.IsError);
            Assert.Contains("No upcoming reminders", empty.Content);

            await mgr.SetAsync("water the plants", 3600, null);
            var populated = await list.ExecuteAsync("u2", Json("{}"));
            Assert.Contains("water the plants", populated.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Tool_CancelReminder_NeedsQueryOrAll()
    {
        var tool = new CancelReminderTool(NullManager());
        var res = await tool.ExecuteAsync("u1", Json("{}"));
        Assert.True(res.IsError);
        Assert.Contains("query", res.Content);
    }

    private static ReminderManager NullManager()
    {
        // A manager whose store is never touched (used only for descriptor / arg-validation tests).
        string dir = Path.Combine(Path.GetTempPath(), "axon-rem-null-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        return new ReminderManager(new SqliteReminderStore(db), new RecordingAudit());
    }
}
