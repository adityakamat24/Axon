using System;
using System.Text.Json;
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
/// Covers the workstream F2 tool plane (meeting_start, meeting_stop, meeting_live) and the board builders:
/// honest tiers/scopes (start/stop declare MutatesState, live does not — so live is a valid board source and
/// start/stop are barred), the honest error paths (already-running / model-missing / nothing-to-stop), the
/// live-source JSON shape, and BoardSpec validity of both the live and recap boards. Fully OFFLINE.
/// </summary>
[Collection(LocalSttSerialCollection.Name)] // shared static LocalSttService.ModelRootOverride — serialize
public sealed class MeetingNotesToolsTests
{
    private sealed class FakeCapture : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public void Start() { _ = AudioChunkAvailable; _ = PowerLevelChanged; _ = CaptureLost; }
        public void Stop() { }
        public void Dispose() { }
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-meetingtools-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    private static MeetingNotesController NewController(MeetingStore store) => new(
        micFactory: () => new FakeCapture(),
        systemFactory: () => new FakeCapture(),
        sharedStt: () => null,
        store: store,
        retentionDays: () => 30,
        maxDuration: TimeSpan.FromHours(3),
        showRecap: _ => { });

    private static JsonElement Empty() => JsonDocument.Parse("{}").RootElement.Clone();

    // ── Descriptors ───────────────────────────────────────────────────────────

    [Fact]
    public void Start_And_Stop_Are_MutatesState_Live_Is_Not()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var controller = NewController(new MeetingStore(db));
            var start = new MeetingStartTool(controller, _ => { }, null);
            var stop = new MeetingStopTool(controller);
            var live = new MeetingLiveTool(controller);

            Assert.True(start.Descriptor.Scope.MutatesState);
            Assert.True(stop.Descriptor.Scope.MutatesState);
            Assert.False(live.Descriptor.Scope.MutatesState);

            // None are dangerous (no money / no fs-write) — register without the §12 readiness gate.
            Assert.False(start.Descriptor.Scope.IsDangerous);
            Assert.False(stop.Descriptor.Scope.IsDangerous);
            Assert.False(live.Descriptor.Scope.IsDangerous);
            Assert.False(start.Descriptor.Scope.RequiresConfirmation);

            Assert.Equal(ToolTier.ReadOnlyPerception, start.Descriptor.Tier);
            Assert.Equal("meeting_start", MeetingStartTool.ToolName);
            Assert.Equal("meeting_stop", MeetingStopTool.ToolName);
            Assert.Equal("meeting_live", MeetingLiveTool.ToolName);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Factory_Registers_In_Stable_Order()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var controller = NewController(new MeetingStore(db));
            var names = MeetingNotesToolFactory.CreateAll(controller, _ => { }, null)
                .Select(t => t.Descriptor.Name).ToArray();
            Assert.Equal(new[] { "meeting_start", "meeting_stop", "meeting_live" }, names);
        }
        finally { CleanUp(dir); }
    }

    // ── Honest error paths ────────────────────────────────────────────────────

    [Fact]
    public async Task Start_When_Model_Missing_Is_Honest_Error()
    {
        string path = NewTempDbPath(out string dir);
        string emptyModelDir = Path.Combine(dir, "no-model");
        Directory.CreateDirectory(emptyModelDir);
        LocalSttService.ModelRootOverride = emptyModelDir;   // force IsModelInstalled = false, deterministically
        try
        {
            using var db = new AxonDatabase(path);
            var controller = NewController(new MeetingStore(db));
            var start = new MeetingStartTool(controller, _ => { }, null);

            var result = await start.ExecuteAsync("t1", Empty());
            Assert.True(result.IsError);
            Assert.Contains("speech model", result.Content, StringComparison.OrdinalIgnoreCase);
            Assert.False(controller.IsRunning);
        }
        finally { LocalSttService.ModelRootOverride = null; CleanUp(dir); }
    }

    [Fact]
    public async Task Stop_When_Nothing_Running_Is_Honest_Error()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var controller = NewController(new MeetingStore(db));
            var stop = new MeetingStopTool(controller);

            var result = await stop.ExecuteAsync("t1", Empty());
            Assert.True(result.IsError);
            Assert.Contains("no meeting", result.Content, StringComparison.OrdinalIgnoreCase);
        }
        finally { CleanUp(dir); }
    }

    // ── Live source ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Live_Returns_Stopped_Snapshot_When_Idle()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var controller = NewController(new MeetingStore(db));
            var live = new MeetingLiveTool(controller);

            var result = await live.ExecuteAsync("t1", Empty());
            Assert.False(result.IsError);
            using var doc = JsonDocument.Parse(result.Content);
            Assert.False(doc.RootElement.GetProperty("running").GetBoolean());
            Assert.Equal("Stopped", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
        }
        finally { CleanUp(dir); }
    }

    // ── Ambient-log breadcrumb (feeds the away-recap; never transcript content) ─

    [Fact]
    public void BuildAmbientEntry_IsAContentFreeWhenDurationLine()
    {
        var started = new DateTime(2026, 7, 9, 14, 30, 0, DateTimeKind.Utc).ToLocalTime();
        string entry = MeetingNotesController.BuildAmbientEntry(started, TimeSpan.FromMinutes(12));
        Assert.StartsWith("Meeting notes: ", entry);
        Assert.Contains(started.ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture), entry);
        Assert.Contains(MeetingRecapBuilder.FormatDuration(TimeSpan.FromMinutes(12)), entry);
    }

    // ── Board specs validate ──────────────────────────────────────────────────

    [Fact]
    public void Live_Board_Spec_Is_Valid()
    {
        string spec = MeetingBoard.BuildLiveSpec(null);
        var v = BoardSpec.Validate(spec);
        Assert.True(v.Ok, string.Join("; ", v.Errors));
    }

    [Fact]
    public void Recap_Board_Spec_Is_Valid()
    {
        var lines = new List<MeetingTranscriptLine>
        {
            new(MeetingSpeaker.Me, "Let's ship it.", TimeSpan.Zero),
            new(MeetingSpeaker.Them, "Sounds good.", TimeSpan.FromSeconds(4)),
        };
        var recap = MeetingRecapBuilder.Build(lines, TimeSpan.FromMinutes(8));
        string spec = MeetingBoard.BuildRecapSpec(recap, "Meeting Recap");
        var v = BoardSpec.Validate(spec);
        Assert.True(v.Ok, string.Join("; ", v.Errors));
    }
}
