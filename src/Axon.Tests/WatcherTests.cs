using Axon.Core;
using Axon.Reminders;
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
}
