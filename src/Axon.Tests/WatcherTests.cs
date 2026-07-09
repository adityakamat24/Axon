using System.Text.Json;
using Axon.Core;
using Axon.Reminders;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the watcher plane fully OFFLINE: <see cref="WatcherEval"/> (the PURE edge-trigger evaluators —
/// baseline-first, fire-on-edge, battery's already-low exception), <see cref="SqliteWatcherStore"/> round-trips,
/// <see cref="WatcherService"/> single sweeps over injected snapshot sources (fires once, marks fired, baseline
/// never fires, a broken condition doesn't kill the sweep), and <see cref="WatcherManager"/> validation + the
/// <c>set_watcher</c>/<c>cancel_watcher</c> tools' argument handling.
/// </summary>
public sealed class WatcherTests
{
    // ── harness ────────────────────────────────────────────────────────────────
    private sealed class RecordingAudit : IAuditLog
    {
        public readonly List<string> Actions = new();
        private long _seq;
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        { Actions.Add(action); return Task.FromResult(++_seq); }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(_seq);
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-watch-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static WatcherRecord Watch(string id, string kind, string arg1, string arg2 = "", string react = "") =>
        new(id, kind, arg1, arg2, $"test {kind}", react, Fired: false,
            new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));

    // ── WatcherEval (pure edge triggers) ──────────────────────────────────────────

    [Fact]
    public void FileAppears_BaselineNeverFires_NewFileFires()
    {
        // First observation = baseline, even with files already present.
        Assert.False(WatcherEval.FileAppears(null, new[] { @"C:\d\old.pdf" }, @"C:\d").Fired);

        var prev = new HashSet<string>(new[] { @"C:\d\old.pdf" }, StringComparer.OrdinalIgnoreCase);
        Assert.False(WatcherEval.FileAppears(prev, new[] { @"C:\d\old.pdf" }, @"C:\d").Fired); // unchanged
        Assert.False(WatcherEval.FileAppears(prev, Array.Empty<string>(), @"C:\d").Fired);     // deletion ≠ appear

        var (fired, detail) = WatcherEval.FileAppears(prev, new[] { @"C:\d\old.pdf", @"C:\d\new.pdf" }, @"C:\d");
        Assert.True(fired);
        Assert.Contains("new.pdf", detail);
        Assert.Contains(@"C:\d", detail);
    }

    [Fact]
    public void ProcessEdge_FiresOnTheRequestedEdgeOnly()
    {
        // Baseline first (null prev) — a watcher set while OBS is already running must not instantly fire.
        Assert.False(WatcherEval.ProcessEdge(null, true, fireOnStart: true, "obs64").Fired);

        Assert.True(WatcherEval.ProcessEdge(false, true, fireOnStart: true, "obs64").Fired);   // start edge
        Assert.False(WatcherEval.ProcessEdge(true, false, fireOnStart: true, "obs64").Fired);  // wrong edge
        Assert.True(WatcherEval.ProcessEdge(true, false, fireOnStart: false, "obs64").Fired);  // stop edge
        Assert.False(WatcherEval.ProcessEdge(true, true, fireOnStart: false, "obs64").Fired);  // no change
        Assert.Equal("obs64 closed", WatcherEval.ProcessEdge(true, false, false, "obs64").Detail);
    }

    [Fact]
    public void BatteryBelow_FiresOnCrossing_AndOnAlreadyLowFirstReading()
    {
        Assert.False(WatcherEval.BatteryBelow(50, 30, 20).Fired);  // above threshold
        Assert.True(WatcherEval.BatteryBelow(25, 19, 20).Fired);   // crossing
        Assert.False(WatcherEval.BatteryBelow(19, 18, 20).Fired);  // already below — fired last time
        Assert.True(WatcherEval.BatteryBelow(null, 15, 20).Fired); // FIRST reading already low = urgent news
        Assert.False(WatcherEval.BatteryBelow(50, null, 20).Fired);// no battery info
        Assert.Equal("battery is at 19%", WatcherEval.BatteryBelow(25, 19, 20).Detail);
    }

    // ── WatcherEval.DataThreshold (C3b — exhaustive: both directions, baseline, crossing, reset, no-data) ──

    [Fact]
    public void DataThreshold_Below_FiresOnCrossing_AndOnAlreadyTrippedFirstReading()
    {
        Assert.False(WatcherEval.DataThreshold(70000, 65000, "below", 60000, "BTC").Fired); // still above
        Assert.True(WatcherEval.DataThreshold(61000, 59000, "below", 60000, "BTC").Fired);  // crossing down
        Assert.False(WatcherEval.DataThreshold(59000, 58000, "below", 60000, "BTC").Fired); // already tripped — no re-fire without reset
        Assert.True(WatcherEval.DataThreshold(null, 55000, "below", 60000, "BTC").Fired);   // FIRST reading already below = urgent, mirrors BatteryBelow
        Assert.False(WatcherEval.DataThreshold(70000, null, "below", 60000, "BTC").Fired);  // failed/skipped poll — no data, no fire
        Assert.Equal("BTC is at 59000, below 60000", WatcherEval.DataThreshold(61000, 59000, "below", 60000, "BTC").Detail);
    }

    [Fact]
    public void DataThreshold_Above_FiresOnCrossing_AndOnAlreadyTrippedFirstReading()
    {
        Assert.False(WatcherEval.DataThreshold(20, 25, "above", 30, "London").Fired); // still below
        Assert.True(WatcherEval.DataThreshold(29, 31, "above", 30, "London").Fired);  // crossing up
        Assert.False(WatcherEval.DataThreshold(31, 32, "above", 30, "London").Fired); // already tripped — no re-fire without reset
        Assert.True(WatcherEval.DataThreshold(null, 35, "above", 30, "London").Fired);// FIRST reading already above = urgent
        Assert.Equal("London is at 31, above 30", WatcherEval.DataThreshold(29, 31, "above", 30, "London").Detail);
    }

    [Fact]
    public void DataThreshold_ResetThenRetrip_FiresAgain()
    {
        // The exact "below → above → below again" cycle the standing spec describes — pure evaluator level,
        // independent of WatcherService's cooldown/retire wiring.
        Assert.True(WatcherEval.DataThreshold(null, 59000, "below", 60000, "BTC").Fired);   // first reading, already below
        Assert.False(WatcherEval.DataThreshold(59000, 58000, "below", 60000, "BTC").Fired); // stays below — no re-fire
        Assert.False(WatcherEval.DataThreshold(58000, 62000, "below", 60000, "BTC").Fired); // reset (crosses back above) — itself not a "below" fire
        Assert.True(WatcherEval.DataThreshold(62000, 59500, "below", 60000, "BTC").Fired);  // crosses below AGAIN — re-trips
    }

    [Theory]
    [InlineData("BELOW")]
    [InlineData("Below")]
    [InlineData("bogus")] // unrecognized comparator behaves as "below" (documented fallback)
    public void DataThreshold_ComparatorIsCaseInsensitive_UnknownFallsBackToBelow(string comparator)
    {
        Assert.True(WatcherEval.DataThreshold(61000, 59000, comparator, 60000, "BTC").Fired);
    }

    // ── WatcherStanding / WatcherCaps / WatcherNotifyRouting (C3b pure policy helpers) ─────────────────────

    [Fact]
    public void ClampCooldownSec_DefaultsAndClampsToTheDocumentedRange()
    {
        Assert.Equal(WatcherStanding.DefaultCooldownSec, WatcherStanding.ClampCooldownSec(null));
        Assert.Equal(WatcherStanding.DefaultCooldownSec, WatcherStanding.ClampCooldownSec(0));
        Assert.Equal(WatcherStanding.DefaultCooldownSec, WatcherStanding.ClampCooldownSec(-5));
        Assert.Equal(WatcherStanding.MinCooldownSec, WatcherStanding.ClampCooldownSec(1)); // 1 min == the floor exactly
        Assert.Equal(120, WatcherStanding.ClampCooldownSec(2));                            // valid value passes through
        Assert.Equal(WatcherStanding.MaxCooldownSec, WatcherStanding.ClampCooldownSec(int.MaxValue)); // absurd request clamps to the ceiling, never overflows
    }

    [Fact]
    public void ShouldFireStanding_GatesOnTheCooldownWindow()
    {
        var t0 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(WatcherStanding.ShouldFireStanding(null, t0, 60));                        // never tripped before → always allowed
        Assert.False(WatcherStanding.ShouldFireStanding(t0, t0.AddSeconds(30), 60));          // 30s < 60s cooldown → still cooling
        Assert.True(WatcherStanding.ShouldFireStanding(t0, t0.AddSeconds(60), 60));            // exactly at the cooldown → allowed
        Assert.True(WatcherStanding.ShouldFireStanding(t0, t0.AddSeconds(120), 60));           // well past → allowed
        Assert.False(WatcherStanding.ShouldFireStanding(t0, t0.AddSeconds(30), 5));            // a sub-floor request is floored to MinCooldownSec
    }

    [Fact]
    public void CanAddStanding_CapsAtTheDocumentedCeiling()
    {
        Assert.True(WatcherCaps.CanAddStanding(0));
        Assert.True(WatcherCaps.CanAddStanding(WatcherCaps.MaxStandingWatchers - 1));
        Assert.False(WatcherCaps.CanAddStanding(WatcherCaps.MaxStandingWatchers));
        Assert.False(WatcherCaps.CanAddStanding(WatcherCaps.MaxStandingWatchers + 1));
    }

    [Fact]
    public void NotifyRouting_NormalizesAndRoutesTheWidgetOnlyWhenSilentAndBound()
    {
        Assert.Equal(WatcherNotifyRouting.Spoken, WatcherNotifyRouting.Normalize(null));
        Assert.Equal(WatcherNotifyRouting.Spoken, WatcherNotifyRouting.Normalize(""));
        Assert.Equal(WatcherNotifyRouting.Spoken, WatcherNotifyRouting.Normalize("bogus"));
        Assert.Equal(WatcherNotifyRouting.Silent, WatcherNotifyRouting.Normalize("SILENT"));
        Assert.Equal(WatcherNotifyRouting.Silent, WatcherNotifyRouting.Normalize("  silent  "));

        Assert.True(WatcherNotifyRouting.IsSilent("silent"));
        Assert.False(WatcherNotifyRouting.IsSilent("spoken"));

        Assert.Null(WatcherNotifyRouting.WidgetToRefresh("spoken", "portfolio"));   // spoken never routes to a widget
        Assert.Null(WatcherNotifyRouting.WidgetToRefresh("silent", null));          // silent but nothing bound
        Assert.Null(WatcherNotifyRouting.WidgetToRefresh("silent", "  "));          // silent but blank
        Assert.Equal("portfolio", WatcherNotifyRouting.WidgetToRefresh("silent", "  portfolio  "));
    }

    // ── SqliteWatcherStore ────────────────────────────────────────────────────────

    [Fact]
    public async Task Store_RoundTrips_MarksFired_Cancels()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            var w = Watch("w1", WatcherKinds.FileAppears, @"C:\Users\me\Downloads", "*.pdf", "open it");

            await store.AddAsync(w);
            Assert.Equal(w, Assert.Single(await store.GetActiveAsync())); // every field round-trips

            await store.MarkFiredAsync("w1");
            Assert.Empty(await store.GetActiveAsync());                   // fired ⇒ no longer active

            await store.AddAsync(Watch("w2", WatcherKinds.BatteryBelow, "20"));
            Assert.Equal(1, await store.CancelAsync(new[] { "w2" }));
            Assert.Empty(await store.GetActiveAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Store_RoundTrips_C3bFields_DataThresholdAndStandingAndSilentWidget()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            var w = new WatcherRecord(
                "w1", WatcherKinds.DataThreshold, "market", "bitcoin", "bitcoin below 60000", "",
                Fired: false, CreatedUtc: new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
                Arg3: "below", Value: 60000, Standing: true, CooldownSec: 120,
                Notify: "silent", Widget: "portfolio");

            await store.AddAsync(w);
            Assert.Equal(w, Assert.Single(await store.GetActiveAsync())); // every C3b field round-trips too

            // A default-shaped watcher (no C3b fields set) round-trips to exactly today's byte-identical defaults.
            var plain = Watch("w2", WatcherKinds.BatteryBelow, "20");
            await store.AddAsync(plain);
            var reread = (await store.GetActiveAsync()).Single(r => r.Id == "w2");
            Assert.Equal("", reread.Arg3);
            Assert.Null(reread.Value);
            Assert.False(reread.Standing);
            Assert.Equal(300, reread.CooldownSec);
            Assert.Equal("spoken", reread.Notify);
            Assert.Equal("", reread.Widget);
        }
        finally { CleanUp(dir); }
    }

    // ── WatcherService (deterministic sweeps over injected snapshots) ──────────────

    [Fact]
    public async Task Service_BaselineSweepNeverFires_EdgeSweepFiresOnce_AndMarksFired()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            await store.AddAsync(Watch("w1", WatcherKinds.ProcessStarts, "obs64"));

            bool present = false;
            await using var svc = new WatcherService(store,
                processNames: () => present
                    ? new HashSet<string>(new[] { "obs64" }, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                listFiles: (_, _) => Array.Empty<string>(),
                batteryPercent: () => null);

            var trips = new List<string>();
            svc.WatcherTripped += (w, detail) => { trips.Add(detail); return Task.CompletedTask; };

            await svc.PollOnceAsync();           // baseline (absent)
            Assert.Empty(trips);

            present = true;
            await svc.PollOnceAsync();           // the start edge → fires
            Assert.Equal("obs64 started", Assert.Single(trips));
            Assert.Empty(await store.GetActiveAsync()); // one-shot: marked fired

            await svc.PollOnceAsync();           // retired — nothing left to evaluate
            Assert.Single(trips);
        }
        finally { CleanUp(dir); }
    }

    /// <summary>
    /// The standing re-arm state machine (C3b): trip → reset → too-soon re-trip is suppressed → past-cooldown
    /// re-trip fires again — while a FIRE-ONCE sibling on the identical condition retires exactly as before
    /// (byte-identical default, unchanged by this workstream). Uses the injected clock seam so the cooldown
    /// boundary is exact, no real sleeps.
    /// </summary>
    [Fact]
    public async Task Service_StandingWatcher_ReArmsAfterResetPlusCooldown_FireOnceSiblingStaysDefault()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            var standing = Watch("standing", WatcherKinds.ProcessStarts, "obs64") with { Standing = true, CooldownSec = 60 };
            await store.AddAsync(standing);
            await store.AddAsync(Watch("once", WatcherKinds.ProcessStarts, "obs64")); // identical condition, default fire-once

            bool present = false;
            DateTime clock = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            await using var svc = new WatcherService(store,
                processNames: () => present
                    ? new HashSet<string>(new[] { "obs64" }, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                listFiles: (_, _) => Array.Empty<string>(),
                batteryPercent: () => null,
                nowUtc: () => clock);

            var trips = new List<string>(); // watcher ids, in fire order
            svc.WatcherTripped += (w, _) => { trips.Add(w.Id); return Task.CompletedTask; };

            await svc.PollOnceAsync();               // baseline (absent), t=0
            Assert.Empty(trips);

            present = true;
            await svc.PollOnceAsync();               // start edge, t=0 → BOTH fire
            Assert.Equal(new[] { "standing", "once" }, trips);
            var afterFirstTrip = await store.GetActiveAsync();
            Assert.Single(afterFirstTrip);
            Assert.Equal("standing", afterFirstTrip[0].Id); // fire-once retired; standing stayed active

            trips.Clear();
            present = false;
            await svc.PollOnceAsync();               // reset edge (stop) — process_starts doesn't fire on stop
            Assert.Empty(trips);

            present = true;
            clock = clock.AddSeconds(30);            // re-trigger, but still inside the 60s cooldown
            await svc.PollOnceAsync();
            Assert.Empty(trips);                     // suppressed — too soon since the last trip

            present = false;
            await svc.PollOnceAsync();               // reset again
            present = true;
            clock = clock.AddSeconds(65);            // now well past the cooldown from the FIRST trip (t=95s)
            await svc.PollOnceAsync();
            Assert.Equal("standing", Assert.Single(trips)); // re-arms and fires again — "once" is long gone
        }
        finally { CleanUp(dir); }
    }

    /// <summary>
    /// Defeats standing re-arm to prove the test above is load-bearing: with <c>Standing</c> ignored (every
    /// trip treated as fire-once), the standing watcher would ALSO retire on its first trip and never fire a
    /// second time — i.e. this is the shape of failure the real gate in WatcherService prevents.
    /// </summary>
    [Fact]
    public async Task Service_WithoutStanding_TheSameWatcherWouldOnlyEverFireOnce()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            // Standing=false (the default) on the SAME condition — this is what "standing" replaces.
            await store.AddAsync(Watch("w1", WatcherKinds.ProcessStarts, "obs64"));

            bool present = false;
            await using var svc = new WatcherService(store,
                processNames: () => present
                    ? new HashSet<string>(new[] { "obs64" }, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                listFiles: (_, _) => Array.Empty<string>(),
                batteryPercent: () => null);

            var trips = new List<string>();
            svc.WatcherTripped += (w, _) => { trips.Add(w.Id); return Task.CompletedTask; };

            await svc.PollOnceAsync();
            present = true;
            await svc.PollOnceAsync();
            present = false;
            await svc.PollOnceAsync();
            present = true;
            await svc.PollOnceAsync(); // would be a second start edge, but the watcher retired after the first

            Assert.Single(trips); // exactly one fire ever — the behavior standing:true opts OUT of
        }
        finally { CleanUp(dir); }
    }

    /// <summary>
    /// data_threshold (C3b): polls the injected lookup at most once per cooldown (never every 15s sweep),
    /// fires on the edge, and an "already tripped" first reading fires immediately (mirrors BatteryBelow).
    /// </summary>
    [Fact]
    public async Task Service_DataThresholdWatcher_PollsOnCooldown_FiresOnCrossing()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            await store.AddAsync(new WatcherRecord(
                "w1", WatcherKinds.DataThreshold, "market", "bitcoin", "bitcoin below 60000", "",
                Fired: false, CreatedUtc: DateTime.UtcNow, Arg3: "below", Value: 60000, CooldownSec: 60));

            double price = 65000;
            int pollCount = 0;
            DateTime clock = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            await using var svc = new WatcherService(store,
                listFiles: (_, _) => Array.Empty<string>(),
                processNames: () => new HashSet<string>(),
                batteryPercent: () => null,
                dataThresholdLookup: (_, _, _) => { pollCount++; return Task.FromResult<double?>(price); },
                nowUtc: () => clock);

            var trips = new List<string>();
            svc.WatcherTripped += (_, d) => { trips.Add(d); return Task.CompletedTask; };

            await svc.PollOnceAsync(); // baseline poll #1 (above threshold)
            Assert.Equal(1, pollCount);
            Assert.Empty(trips);

            clock = clock.AddSeconds(10); // well inside the 60s cooldown — NOT polled again
            price = 55000;                // even though the "real" price already crossed
            await svc.PollOnceAsync();
            Assert.Equal(1, pollCount);    // network not hit again this soon
            Assert.Empty(trips);           // and so the crossing isn't observed yet either

            clock = clock.AddSeconds(60); // now past the cooldown
            await svc.PollOnceAsync();
            Assert.Equal(2, pollCount);
            Assert.Equal("bitcoin is at 55000, below 60000", Assert.Single(trips));
            Assert.Empty(await store.GetActiveAsync()); // fire-once default: retired after the trip
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Service_DataThresholdWatcher_NoLookupWired_SkippedWithoutThrowing()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            await store.AddAsync(new WatcherRecord(
                "w1", WatcherKinds.DataThreshold, "market", "bitcoin", "bitcoin below 60000", "",
                Fired: false, CreatedUtc: DateTime.UtcNow, Arg3: "below", Value: 60000));

            await using var svc = new WatcherService(store,
                listFiles: (_, _) => Array.Empty<string>(),
                processNames: () => new HashSet<string>(),
                batteryPercent: () => null); // no dataThresholdLookup injected

            var trips = new List<string>();
            svc.WatcherTripped += (_, d) => { trips.Add(d); return Task.CompletedTask; };

            await svc.PollOnceAsync(); // must not throw
            Assert.Empty(trips);
            Assert.Single(await store.GetActiveAsync()); // still active — never evaluated, never retired
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Service_FileWatcher_FiresOnNewFile_WithRealTempFolder()
    {
        string path = NewTempDbPath(out string dir);
        string watched = Path.Combine(dir, "watched");
        Directory.CreateDirectory(watched);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            await store.AddAsync(Watch("w1", WatcherKinds.FileAppears, watched, "*.pdf", react: "open the new file"));

            await using var svc = new WatcherService(store); // REAL directory listing — still offline
            var trips = new List<(WatcherRecord W, string Detail)>();
            svc.WatcherTripped += (w, detail) => { trips.Add((w, detail)); return Task.CompletedTask; };

            await svc.PollOnceAsync();                                   // baseline of the empty folder
            File.WriteAllText(Path.Combine(watched, "ignore.txt"), "x"); // wrong pattern
            await svc.PollOnceAsync();
            Assert.Empty(trips);

            File.WriteAllText(Path.Combine(watched, "contract.pdf"), "x");
            await svc.PollOnceAsync();

            var trip = Assert.Single(trips);
            Assert.Contains("contract.pdf", trip.Detail);
            Assert.Equal("open the new file", trip.W.React); // the react instruction rides the trip
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Service_BrokenCondition_DoesNotKillTheSweepForOthers()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            await store.AddAsync(Watch("bad", WatcherKinds.FileAppears, @"Q:\does\not\exist"));
            await store.AddAsync(Watch("good", WatcherKinds.BatteryBelow, "20"));

            int battery = 50;
            await using var svc = new WatcherService(store,
                listFiles: (_, _) => throw new IOException("disk on fire"),
                processNames: () => new HashSet<string>(),
                batteryPercent: () => battery);

            var trips = new List<string>();
            svc.WatcherTripped += (_, d) => { trips.Add(d); return Task.CompletedTask; };

            await svc.PollOnceAsync();   // bad throws (skipped); battery baselines at 50
            battery = 15;
            await svc.PollOnceAsync();   // battery crossing still fires despite the broken sibling

            Assert.Equal("battery is at 15%", Assert.Single(trips));
        }
        finally { CleanUp(dir); }
    }

    // ── WatcherManager + tools ────────────────────────────────────────────────────

    [Fact]
    public void SetAndCancelWatcher_DeclareMutatesState_ForPostureConsistency()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var mgr = new WatcherManager(new SqliteWatcherStore(db), new RecordingAudit());
            var set = new SetWatcherTool(mgr);
            var cancel = new CancelWatcherTool(mgr);

            // Both persist state (SqliteWatcherStore) with no confirmation gate — MutatesState makes that
            // posture explicit (matches SetProactiveMuteTool/SetBriefingScheduleTool). KnownSkill tier already
            // permits confirmation-free writes, so this is additive: no behavioral change, just honesty.
            Assert.True(set.Descriptor.Scope.MutatesState);
            Assert.True(cancel.Descriptor.Scope.MutatesState);
            Assert.False(set.Descriptor.Scope.RequiresConfirmation);
            Assert.False(cancel.Descriptor.Scope.RequiresConfirmation);
            Assert.Equal(ToolTier.KnownSkill, set.Descriptor.Tier);
            Assert.Equal(ToolTier.KnownSkill, cancel.Descriptor.Tier);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_ValidatesPerKind_AndAudits()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            var audit = new RecordingAudit();
            var mgr = new WatcherManager(store, audit);

            // Bad inputs refuse in plain language, storing nothing.
            Assert.Contains("folder", await mgr.SetAsync(WatcherKinds.FileAppears, null, null, null, null, null));
            Assert.Contains("can't find", await mgr.SetAsync(WatcherKinds.FileAppears, @"Q:\nope", null, null, null, null));
            Assert.Contains("process", await mgr.SetAsync(WatcherKinds.ProcessStarts, null, null, "  ", null, null));
            Assert.Contains("between 1 and 99", await mgr.SetAsync(WatcherKinds.BatteryBelow, null, null, null, 150, null));
            Assert.Contains("don't know how", await mgr.SetAsync("phase_of_moon", null, null, null, null, null));
            Assert.Empty(await store.GetActiveAsync());
            Assert.Empty(audit.Actions);

            // Good ones store (with .exe stripped for processes) + audit.
            string ok = await mgr.SetAsync(WatcherKinds.ProcessStops, null, null, "obs64.exe", null, "tell me");
            Assert.Contains("obs64", ok);
            var w = Assert.Single(await store.GetActiveAsync());
            Assert.Equal("obs64", w.Arg1);
            Assert.Equal("tell me", w.React);
            Assert.Equal(new[] { "watcher.set" }, audit.Actions);

            // Cancel by query matches the description/arg, audits.
            Assert.Equal(1, await mgr.CancelAsync("obs", all: false));
            Assert.Empty(await store.GetActiveAsync());
            Assert.Equal(new[] { "watcher.set", "watcher.cancel" }, audit.Actions);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_ValidatesDataThreshold_AndStoresTheParsedFields()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            var mgr = new WatcherManager(store, new RecordingAudit());

            // Bad inputs refuse in plain language, storing nothing.
            Assert.Contains("'market' or 'weather'", await mgr.SetAsync(
                WatcherKinds.DataThreshold, null, null, null, null, null,
                kindOfData: "stonks", symbolOrCity: "bitcoin", comparator: "below", value: 60000));
            Assert.Contains("symbol", await mgr.SetAsync(
                WatcherKinds.DataThreshold, null, null, null, null, null,
                kindOfData: "market", symbolOrCity: null, comparator: "below", value: 60000));
            Assert.Contains("comparator", await mgr.SetAsync(
                WatcherKinds.DataThreshold, null, null, null, null, null,
                kindOfData: "market", symbolOrCity: "bitcoin", comparator: "sideways", value: 60000));
            Assert.Contains("threshold value", await mgr.SetAsync(
                WatcherKinds.DataThreshold, null, null, null, null, null,
                kindOfData: "market", symbolOrCity: "bitcoin", comparator: "below", value: null));
            Assert.Empty(await store.GetActiveAsync());

            // A valid one stores kind_of_data/symbol/comparator/value in Arg1/Arg2/Arg3/Value.
            string ok = await mgr.SetAsync(
                WatcherKinds.DataThreshold, null, null, null, null, null,
                kindOfData: "market", symbolOrCity: "bitcoin", comparator: "below", value: 60000);
            Assert.Contains("bitcoin", ok);
            var w = Assert.Single(await store.GetActiveAsync());
            Assert.Equal("market", w.Arg1);
            Assert.Equal("bitcoin", w.Arg2);
            Assert.Equal("below", w.Arg3);
            Assert.Equal(60000, w.Value);
            Assert.False(w.Standing); // default: fires once
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Manager_StandingWatchers_CapAtTheDocumentedCeiling()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            var mgr = new WatcherManager(store, new RecordingAudit());

            for (int i = 0; i < WatcherCaps.MaxStandingWatchers; i++)
            {
                string ok = await mgr.SetAsync(
                    WatcherKinds.BatteryBelow, null, null, null, 10 + i, null, standing: true);
                Assert.Contains("standing", ok);
            }
            Assert.Equal(WatcherCaps.MaxStandingWatchers, (await store.GetActiveAsync()).Count(a => a.Standing));

            // One more standing watcher is refused (cap), but a non-standing one still stores fine.
            string refused = await mgr.SetAsync(WatcherKinds.BatteryBelow, null, null, null, 5, null, standing: true);
            Assert.Contains("standing watchers", refused);
            Assert.Equal(WatcherCaps.MaxStandingWatchers, (await store.GetActiveAsync()).Count(a => a.Standing));

            string fireOnce = await mgr.SetAsync(WatcherKinds.BatteryBelow, null, null, null, 5, null); // standing defaults false
            Assert.Contains("battery", fireOnce);
            Assert.Equal(WatcherCaps.MaxStandingWatchers + 1, (await store.GetActiveAsync()).Count);
        }
        finally { CleanUp(dir); }
    }

    /// <summary>
    /// FINDING 1 (BLOCKER): set_watcher's file_appears carries a 'path' field, which the real §12
    /// <see cref="CapabilityEnforcer"/> classifies as a READ path argument. Before the fix, SetWatcherTool
    /// declared FsRead=[] unconditionally, so EnsureWithinScope threw ScopeViolationException for EVERY
    /// file_appears call — "tell me when a PDF lands in Downloads" always errored, before ExecuteAsync ever
    /// ran. This drives the REAL enforcer (not WatcherManager) against the tool's own Descriptor.Scope,
    /// exactly as ReasoningOrchestrator does before invoking a tool. Red-then-green: reverting
    /// SetWatcherTool's FsRead grant back to Array.Empty&lt;string&gt;() makes this fail again.
    /// </summary>
    [Fact]
    public void SetWatcher_FileAppears_PathInsideGrantedRoots_PassesRealEnforcer_OutsideStillRejected()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var mgr = new WatcherManager(new SqliteWatcherStore(db), new RecordingAudit());
            string grantedRoot = Path.Combine(Path.GetTempPath(), "axon-watcher-root-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(grantedRoot);
            try
            {
                var tool = new SetWatcherTool(mgr, new[] { grantedRoot });
                var enforcer = new CapabilityEnforcer();

                string insidePath = Path.Combine(grantedRoot, "Downloads");
                JsonElement insideInput = JsonSerializer.SerializeToElement(new
                {
                    kind = "file_appears",
                    path = insidePath,
                    pattern = "*.pdf",
                });
                // A path INSIDE the granted roots must pass EnsureWithinScope without throwing.
                enforcer.EnsureWithinScope(tool.Descriptor, insideInput);

                string outsidePath = Path.Combine(Path.GetTempPath(), "axon-watcher-OUTSIDE-" + Guid.NewGuid().ToString("N"));
                JsonElement outsideInput = JsonSerializer.SerializeToElement(new
                {
                    kind = "file_appears",
                    path = outsidePath,
                });
                // A path OUTSIDE the granted roots must still correctly be rejected.
                Assert.Throws<ScopeViolationException>(() => enforcer.EnsureWithinScope(tool.Descriptor, outsideInput));
            }
            finally { try { Directory.Delete(grantedRoot, recursive: true); } catch (IOException) { } }
        }
        finally { CleanUp(dir); }
    }

    // ── FINDING 2: WatcherTripRouter — react must share the spoken path's proactive budget gate ──────

    /// <summary>Tiny call-counting harness for <see cref="Axon.Core.WatcherTripRouter.RouteAsync"/>.</summary>
    private sealed class RouterProbe
    {
        public int ReactCalls, MarkSurfacedCalls, SilentWidgetCalls, AnnounceCalls;
        public readonly List<string> SuppressedReasons = new();
        public bool ReactReturns = true;

        public Task RunAsync(bool hasReact, Axon.Core.ProactiveDecision decision, bool isSilentNotify) =>
            Axon.Core.WatcherTripRouter.RouteAsync(
                hasReact, decision,
                runReactAsync: () => { ReactCalls++; return Task.FromResult(ReactReturns); },
                markSurfaced: () => MarkSurfacedCalls++,
                isSilentNotify,
                refreshSilentWidgetAsync: () => { SilentWidgetCalls++; return Task.CompletedTask; },
                announceAsync: () => { AnnounceCalls++; return Task.CompletedTask; },
                logSuppressed: reason => SuppressedReasons.Add(reason));
    }

    /// <summary>
    /// FINDING 2 (MAJOR): a standing watcher's react is a full paid §12 LLM turn — before the fix it ran
    /// UNCONDITIONALLY on every trip, so a standing watcher re-arming every cooldown could burn an unbudgeted
    /// paid turn up to ~1440x/day. Once the shared daily budget is exhausted (decision.Surface=false), the
    /// react must NOT run; a fresh budget (decision.Surface=true) lets the FIRST react through. Red-then-green:
    /// making RouteAsync call runReactAsync before checking decision.Surface reproduces the bug and fails this.
    /// </summary>
    [Fact]
    public async Task WatcherTripRouter_BudgetExhausted_SuppressesReact_FreshBudget_LetsFirstReactThrough()
    {
        var exhausted = new Axon.Core.ProactiveDecision(Surface: false, Reason: "daily budget reached");
        var probe1 = new RouterProbe();
        await probe1.RunAsync(hasReact: true, exhausted, isSilentNotify: false);
        Assert.Equal(0, probe1.ReactCalls);        // NEVER invoked — the whole point of the gate
        Assert.Equal(0, probe1.MarkSurfacedCalls);
        Assert.Equal(0, probe1.AnnounceCalls);
        Assert.Equal("daily budget reached", Assert.Single(probe1.SuppressedReasons));

        var fresh = new Axon.Core.ProactiveDecision(Surface: true, Reason: "ok");
        var probe2 = new RouterProbe();
        await probe2.RunAsync(hasReact: true, fresh, isSilentNotify: false);
        Assert.Equal(1, probe2.ReactCalls);        // first react passes
        Assert.Equal(1, probe2.MarkSurfacedCalls);  // budget consumed
        Assert.Equal(0, probe2.AnnounceCalls);      // react succeeded — no spoken fallback needed
        Assert.Empty(probe2.SuppressedReasons);
    }

    [Fact]
    public async Task WatcherTripRouter_ReactDeclinesBusy_FallsThroughToSpokenAnnounce_WithoutDoubleGating()
    {
        var fresh = new Axon.Core.ProactiveDecision(Surface: true, Reason: "ok");
        var probe = new RouterProbe { ReactReturns = false }; // Axon busy
        await probe.RunAsync(hasReact: true, fresh, isSilentNotify: false);
        Assert.Equal(1, probe.ReactCalls);
        Assert.Equal(1, probe.MarkSurfacedCalls);   // the spoken fallback consumes the budget instead
        Assert.Equal(1, probe.AnnounceCalls);
    }

    [Fact]
    public async Task WatcherTripRouter_NoReact_SilentNotify_RefreshesWidget_NeverBudgetGated()
    {
        // Silent widget refresh is not an LLM turn — must proceed even when the decision says NOT to surface.
        var exhausted = new Axon.Core.ProactiveDecision(Surface: false, Reason: "daily budget reached");
        var probe = new RouterProbe();
        await probe.RunAsync(hasReact: false, exhausted, isSilentNotify: true);
        Assert.Equal(0, probe.ReactCalls);
        Assert.Equal(1, probe.SilentWidgetCalls);
        Assert.Equal(0, probe.MarkSurfacedCalls);
        Assert.Equal(0, probe.AnnounceCalls);
    }

    [Fact]
    public async Task WatcherTripRouter_NoReact_SpokenPath_GatedIdenticallyToBefore()
    {
        var exhausted = new Axon.Core.ProactiveDecision(Surface: false, Reason: "rate-limited");
        var probe1 = new RouterProbe();
        await probe1.RunAsync(hasReact: false, exhausted, isSilentNotify: false);
        Assert.Equal(0, probe1.AnnounceCalls);
        Assert.Equal("rate-limited", Assert.Single(probe1.SuppressedReasons));

        var fresh = new Axon.Core.ProactiveDecision(Surface: true, Reason: "ok");
        var probe2 = new RouterProbe();
        await probe2.RunAsync(hasReact: false, fresh, isSilentNotify: false);
        Assert.Equal(1, probe2.AnnounceCalls);
        Assert.Equal(1, probe2.MarkSurfacedCalls);
    }

    [Fact]
    public async Task Manager_SilentNotify_StoresNotifyAndWidget_AndClampsCooldown()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteWatcherStore(db);
            var mgr = new WatcherManager(store, new RecordingAudit());

            string ok = await mgr.SetAsync(
                WatcherKinds.BatteryBelow, null, null, null, 20, null,
                notify: "silent", widget: "portfolio", cooldownMinutes: 0); // 0 ⇒ default clamp
            Assert.Contains("quietly", ok);
            var w = Assert.Single(await store.GetActiveAsync());
            Assert.Equal("silent", w.Notify);
            Assert.Equal("portfolio", w.Widget);
            Assert.Equal(WatcherStanding.DefaultCooldownSec, w.CooldownSec);

            // Unrecognized notify value normalizes to "spoken" (fail-open to the louder, safer default).
            string ok2 = await mgr.SetAsync(WatcherKinds.BatteryBelow, null, null, null, 30, null, notify: "bogus");
            var w2 = (await store.GetActiveAsync()).Single(r => r.Arg1 == "30");
            Assert.Equal("spoken", w2.Notify);
        }
        finally { CleanUp(dir); }
    }
}
