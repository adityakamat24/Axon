using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers workstream W7's meeting_recall + meetings_purge tools (fully OFFLINE, temp-file <see
/// cref="AxonDatabase"/>): honest tiers/scopes (recall is a pure read, purge declares MutatesState — mirroring
/// <c>clipboard_clear</c>/<c>recall_purge</c>, no confirm), the items/text JSON shape recall returns, the
/// purge flow against a fake-free real store (the most sensitive store finally has a reachable delete path),
/// and <see cref="MeetingNotesToolFactory.CreateAll"/>'s backward-compatible registration (store: null yields
/// exactly the pre-W7 three tools; a store yields five, in a stable order).
/// </summary>
public sealed class MeetingRecallPurgeTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-meetingrecall-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    // ── meeting_recall ───────────────────────────────────────────────────────────

    [Fact]
    public void MeetingRecall_Descriptor_IsReadOnly_NoMutatesState_NoConfirm()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new MeetingRecallTool(new MeetingStore(db));
            Assert.False(tool.Descriptor.Scope.MutatesState);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task MeetingRecall_NoMeetings_FriendlyMessage_NotError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new MeetingRecallTool(new MeetingStore(db));
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            using var doc = JsonDocument.Parse(result.Content);
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task MeetingRecall_ReturnsItemsWithTitleAndSubAndText()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var now = DateTime.UtcNow;
            await store.AddAsync("Budget sync", now.AddMinutes(-40), now.AddMinutes(-10), 1800,
                "Me: let's talk budget", "Meeting recap\nTopics:\n  • Q3 budget\n  • Headcount\n", retentionDays: 30);

            var tool = new MeetingRecallTool(store);
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);

            using var doc = JsonDocument.Parse(result.Content);
            var items = doc.RootElement.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            var item = items[0];
            Assert.Equal("Budget sync", item.GetProperty("title").GetString());
            Assert.Contains("Q3 budget", item.GetProperty("text").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("text").GetString()));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task MeetingRecall_QueryFilters_ToMatchingMeetingsOnly()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var now = DateTime.UtcNow;
            await store.AddAsync("Budget sync", now.AddMinutes(-20), now.AddMinutes(-10), 600, "t", "r", 30);
            await store.AddAsync("Hiring review", now.AddMinutes(-5), now, 300, "t", "r", 30);

            var tool = new MeetingRecallTool(store);
            var result = await tool.ExecuteAsync("u1", Json("""{"query":"budget"}"""));
            using var doc = JsonDocument.Parse(result.Content);
            var items = doc.RootElement.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal("Budget sync", items[0].GetProperty("title").GetString());
        }
        finally { CleanUp(dir); }
    }

    // ── meetings_purge ───────────────────────────────────────────────────────────

    [Fact]
    public void MeetingsPurge_Descriptor_MutatesState_NoConfirm()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new MeetingsPurgeTool(new MeetingStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation); // the ask IS the authorization
            Assert.False(tool.Descriptor.Scope.IsDangerous);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task MeetingsPurge_EmptyStore_FriendlyMessage_NotError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new MeetingsPurgeTool(new MeetingStore(db));
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task MeetingsPurge_DeletesEveryStoredMeeting()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var now = DateTime.UtcNow;
            await store.AddAsync("One", now.AddMinutes(-20), now.AddMinutes(-10), 600, "t", "r", 30);
            await store.AddAsync("Two", now.AddMinutes(-5), now, 300, "t", "r", 30);

            var purge = new MeetingsPurgeTool(store);
            var result = await purge.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            Assert.Contains("2", result.Content);

            var remaining = await store.SearchAsync(null, 10);
            Assert.Empty(remaining);
        }
        finally { CleanUp(dir); }
    }

    // ── factory registration ─────────────────────────────────────────────────────

    private sealed class FakeCapture : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public void Start() { _ = AudioChunkAvailable; _ = PowerLevelChanged; _ = CaptureLost; }
        public void Stop() { }
        public void Dispose() { }
    }

    private static MeetingNotesController NewController(MeetingStore store) => new(
        micFactory: () => new FakeCapture(),
        systemFactory: () => new FakeCapture(),
        sharedStt: () => null,
        store: store,
        retentionDays: () => 30,
        maxDuration: TimeSpan.FromHours(3),
        showRecap: _ => { });

    [Fact]
    public void CreateAll_NoStore_YieldsExactlyThePreW7ThreeTools()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var controller = NewController(store);
            var tools = MeetingNotesToolFactory.CreateAll(controller, _ => { }, boardHost: null).ToList();
            Assert.Equal(3, tools.Count);
            Assert.Equal(new[] { "meeting_start", "meeting_stop", "meeting_live" }, tools.Select(t => t.Descriptor.Name));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void CreateAll_WithStore_YieldsFiveToolsInStableOrder()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var controller = NewController(store);
            var tools = MeetingNotesToolFactory.CreateAll(controller, _ => { }, boardHost: null, store).ToList();
            Assert.Equal(
                new[] { "meeting_start", "meeting_stop", "meeting_live", "meeting_recall", "meetings_purge" },
                tools.Select(t => t.Descriptor.Name));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void MeetingLive_Descriptor_TouchesUntrustedContent_ButStillBoardAdmissible()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var controller = NewController(store);
            var live = new MeetingLiveTool(controller);
            Assert.True(live.Descriptor.Scope.TouchesUntrustedContent);
            // Board-admissibility (BoardHost.IsToolReadOnly) only checks Tier/RequiresConfirmation/IsDangerous/
            // MutatesState — none of which TouchesUntrustedContent affects.
            Assert.Equal(ToolTier.ReadOnlyPerception, live.Descriptor.Tier);
            Assert.False(live.Descriptor.Scope.RequiresConfirmation);
            Assert.False(live.Descriptor.Scope.IsDangerous);
            Assert.False(live.Descriptor.Scope.MutatesState);
        }
        finally { CleanUp(dir); }
    }
}
