using System;
using System.Threading;
using System.Threading.Tasks;
using Axon;
using Axon.Core;
using Axon.Perception;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="MeetingNotesController"/>'s STT-engine seam (workstream W3): <see cref="IMeetingSttEngine"/>
/// degraded-outcome selection (a fake engine drives StartAsync's decision logic without touching a real model),
/// the fallback to an OWNED <see cref="LocalSttMeetingEngine"/> when no shared engine is supplied, and
/// <see cref="LocalSttMeetingEngine"/>'s own thin adapter behavior. Distinct file from
/// <see cref="MeetingNotesToolsTests"/>/<see cref="MeetingNotesSessionTests"/> per file-ownership rules.
/// Fully offline — no network, no real model downloads.
/// </summary>
[Collection(LocalSttSerialCollection.Name)] // shared static LocalSttService.ModelRootOverride — serialize
public sealed class MeetingSttEngineTests
{
    private sealed class FakeCapture : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public bool ThrowOnStart;
        public void Start() { if (ThrowOnStart) throw new InvalidOperationException("no device"); _ = AudioChunkAvailable; _ = PowerLevelChanged; _ = CaptureLost; }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakeEngine : IMeetingSttEngine
    {
        public bool IsInstalled { get; set; } = true;
        public bool PrewarmCalled { get; private set; }
        public bool DecodeCalled { get; private set; }

        public Task<string> DecodeAsync(byte[] pcm16, int count, CancellationToken ct)
        {
            DecodeCalled = true;
            return Task.FromResult("");
        }

        public Task PrewarmAsync(CancellationToken ct)
        {
            PrewarmCalled = true;
            return Task.CompletedTask;
        }
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-meeting-engine-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    private static MeetingNotesController NewController(
        MeetingStore store, Func<IMeetingSttEngine?> sharedStt, Func<IAudioCapture>? micFactory = null)
        => new(
            micFactory: micFactory ?? (() => new FakeCapture()),
            systemFactory: () => new FakeCapture(),
            sharedStt: sharedStt,
            store: store,
            retentionDays: () => 30,
            maxDuration: TimeSpan.FromHours(3),
            showRecap: _ => { });

    // ── Degraded-outcome selection ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StartAsync_SharedEngineInstalled_ReturnsStarted_AndPrewarmsTheSameEngine()
    {
        string db = NewTempDbPath(out string dir);
        try
        {
            using var axonDb = new AxonDatabase(db);
            var store = new MeetingStore(axonDb);
            var engine = new FakeEngine { IsInstalled = true };
            var controller = NewController(store, () => engine);

            MeetingStartOutcome outcome = await controller.StartAsync();

            Assert.Equal(MeetingStartOutcome.Started, outcome);
            Assert.True(controller.IsRunning);
            // Prewarm is fire-and-forget (`_ = engine.PrewarmAsync(ct)`); give it a beat to run.
            await Task.Delay(50);
            Assert.True(engine.PrewarmCalled);

            await controller.StopAsync();
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task StartAsync_SharedEngineNotInstalled_ReturnsModelMissing_NoSessionStarted()
    {
        string db = NewTempDbPath(out string dir);
        try
        {
            using var axonDb = new AxonDatabase(db);
            var store = new MeetingStore(axonDb);
            var engine = new FakeEngine { IsInstalled = false };
            var controller = NewController(store, () => engine);

            MeetingStartOutcome outcome = await controller.StartAsync();

            Assert.Equal(MeetingStartOutcome.ModelMissing, outcome);
            Assert.False(controller.IsRunning);
            Assert.Null(controller.Snapshot());
            Assert.False(engine.PrewarmCalled);
            Assert.False(engine.DecodeCalled);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task StartAsync_AlreadyRunning_ReturnsAlreadyRunning_WithoutReResolvingEngine()
    {
        string db = NewTempDbPath(out string dir);
        try
        {
            using var axonDb = new AxonDatabase(db);
            var store = new MeetingStore(axonDb);
            int resolveCount = 0;
            var controller = NewController(store, () => { resolveCount++; return new FakeEngine(); });

            Assert.Equal(MeetingStartOutcome.Started, await controller.StartAsync());
            int afterFirst = resolveCount;

            Assert.Equal(MeetingStartOutcome.AlreadyRunning, await controller.StartAsync());

            // The already-running short-circuit happens BEFORE engine resolution.
            Assert.Equal(afterFirst, resolveCount);

            await controller.StopAsync();
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task StartAsync_CaptureFailed_ReturnsCaptureFailed_EngineNeverPrewarmed()
    {
        string db = NewTempDbPath(out string dir);
        try
        {
            using var axonDb = new AxonDatabase(db);
            var store = new MeetingStore(axonDb);
            var engine = new FakeEngine { IsInstalled = true };
            var controller = NewController(store, () => engine, micFactory: () => new FakeCapture { ThrowOnStart = true });

            MeetingStartOutcome outcome = await controller.StartAsync();

            Assert.Equal(MeetingStartOutcome.CaptureFailed, outcome);
            Assert.False(controller.IsRunning);
            await Task.Delay(50);
            Assert.False(engine.PrewarmCalled); // never reached — the session failed to start first
        }
        finally { CleanUp(dir); }
    }

    // ── Fallback: no shared engine ⇒ owns a Parakeet-backed LocalSttMeetingEngine ────────────────────
    // This is the "degrade honestly instead of the hard Parakeet-only ModelMissing" path: a
    // Windows-built-in-voice or AssemblyAI user (sharedStt returns null) still gets a real attempt at
    // fully-local meeting transcription, not an immediate hard failure.

    [Fact]
    public async Task StartAsync_NoSharedEngine_FallsBackToOwnedEngine_ModelAbsent_ReturnsModelMissing()
    {
        string db = NewTempDbPath(out string dir);
        string modelRoot = Path.Combine(Path.GetTempPath(), "axon-meeting-owned-stt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modelRoot);
        LocalSttService.ModelRootOverride = modelRoot; // deterministic "model absent"
        try
        {
            using var axonDb = new AxonDatabase(db);
            var store = new MeetingStore(axonDb);
            var controller = NewController(store, sharedStt: () => null);

            MeetingStartOutcome outcome = await controller.StartAsync();

            // No shared engine (e.g. the active voice provider is Windows built-in / AssemblyAI) — the
            // controller still tries an OWNED Parakeet engine, whose model is absent under the override.
            Assert.Equal(MeetingStartOutcome.ModelMissing, outcome);
            Assert.False(controller.IsRunning);
        }
        finally
        {
            LocalSttService.ModelRootOverride = null;
            CleanUp(dir);
        }
    }

    // ── LocalSttMeetingEngine adapter ────────────────────────────────────────────────────────────────

    [Fact]
    public void LocalSttMeetingEngine_IsInstalled_ReflectsTheGlobalModelDirectory()
    {
        string modelRoot = Path.Combine(Path.GetTempPath(), "axon-meeting-adapter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modelRoot);
        LocalSttService.ModelRootOverride = modelRoot;
        try
        {
            var engine = new LocalSttMeetingEngine(new LocalSttService());
            Assert.False(engine.IsInstalled); // nothing under the fresh override dir
            Assert.Equal(LocalSttService.IsModelInstalled, engine.IsInstalled);
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }

    [Fact]
    public void LocalSttMeetingEngine_NullConstructorArg_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new LocalSttMeetingEngine(null!));
    }

    [Fact]
    public async Task LocalSttMeetingEngine_PrewarmAsync_NoOpsWhenModelAbsent_NeverThrows()
    {
        string modelRoot = Path.Combine(Path.GetTempPath(), "axon-meeting-prewarm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modelRoot);
        LocalSttService.ModelRootOverride = modelRoot;
        try
        {
            var engine = new LocalSttMeetingEngine(new LocalSttService());
            await engine.PrewarmAsync(CancellationToken.None); // must not throw / must not attempt a download
            Assert.False(engine.IsInstalled);
        }
        finally { LocalSttService.ModelRootOverride = null; }
    }
}
