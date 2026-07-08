using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the workstream C2b tool plane (clipboard_search, clipboard_clear, clipboard_restore, show_clipboard):
/// honest tiers/scopes (mutators declare MutatesState, the read doesn't — mirroring
/// <c>TaskListToolsTests</c>), the happy/error execute paths, and show_clipboard's rendered BoardSpec shape
/// (valid, list rows carry a per-item tap action wired to clipboard_restore). Each test opens its own
/// temp-file <see cref="AxonDatabase"/>.
/// </summary>
public sealed class ClipboardHistoryToolsTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-cliptools-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    // ── clipboard_search ─────────────────────────────────────────────────────────

    [Fact]
    public void ClipboardSearch_Descriptor_IsReadOnly_NoMutatesState()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ClipboardSearchTool(new ClipboardHistoryStore(db));
            Assert.False(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardSearch_NoEntries_ReturnsEmptyItemsAndHonestText()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ClipboardSearchTool(new ClipboardHistoryStore(db));
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            using var doc = JsonDocument.Parse(result.Content);
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
            Assert.Contains("haven't copied", doc.RootElement.GetProperty("text").GetString());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardSearch_ReturnsNewestFirst_WithActionWiredToRestore()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            await store.AddAsync("first copy", "chrome", 7);
            await store.AddAsync("second copy", "notepad", 7);

            var tool = new ClipboardSearchTool(store);
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);

            using var doc = JsonDocument.Parse(result.Content);
            var items = doc.RootElement.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            Assert.Equal("second copy", items[0].GetProperty("title").GetString());
            Assert.Equal("notepad", items[0].GetProperty("sub").GetString());

            var action = items[0].GetProperty("action");
            Assert.Equal("tool", action.GetProperty("route").GetString());
            Assert.Equal(ClipboardRestoreTool.ToolName, action.GetProperty("tool").GetString());
            Assert.True(action.GetProperty("args").TryGetProperty("id", out _));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardSearch_FiltersByQuery()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            await store.AddAsync("the invoice number is 12345", "outlook", 7);
            await store.AddAsync("unrelated snippet", "chrome", 7);

            var tool = new ClipboardSearchTool(store);
            var result = await tool.ExecuteAsync("u1", Json("""{ "query": "invoice" }"""));
            using var doc = JsonDocument.Parse(result.Content);
            Assert.Equal(1, doc.RootElement.GetProperty("items").GetArrayLength());
        }
        finally { CleanUp(dir); }
    }

    // ── clipboard_clear ──────────────────────────────────────────────────────────

    [Fact]
    public void ClipboardClear_Descriptor_IsMutatesState_ReadOnlyTier_NotDangerous()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ClipboardClearTool(new ClipboardHistoryStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardClear_DeletesEverything()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            await store.AddAsync("one", "chrome", 7);
            await store.AddAsync("two", "chrome", 7);

            var tool = new ClipboardClearTool(store);
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            Assert.Contains("2", result.Content);
            Assert.Empty(await store.SearchAsync(null, 10));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardClear_AlreadyEmpty_SaysSoWithoutError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ClipboardClearTool(new ClipboardHistoryStore(db));
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            Assert.Contains("already empty", result.Content);
        }
        finally { CleanUp(dir); }
    }

    // ── clipboard_restore ────────────────────────────────────────────────────────

    [Fact]
    public void ClipboardRestore_Descriptor_IsMutatesState_ClickSafeShape()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ClipboardRestoreTool(new ClipboardHistoryStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardRestore_MissingId_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ClipboardRestoreTool(new ClipboardHistoryStore(db));
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.True(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardRestore_UnknownId_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ClipboardRestoreTool(new ClipboardHistoryStore(db));
            var result = await tool.ExecuteAsync("u1", Json("""{ "id": "does-not-exist" }"""));
            Assert.True(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ClipboardRestore_KnownId_SucceedsAndBestEffortRoundTripsClipboard()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            await store.AddAsync("restore me please", "chrome", 7);
            string id = (await store.SearchAsync(null, 1))[0].Id;

            var tool = new ClipboardRestoreTool(store);
            var result = await tool.ExecuteAsync("u1", Json($$"""{ "id": "{{id}}" }"""));
            Assert.False(result.IsError);
            Assert.Contains("restore me please", result.Content);

            // Best-effort verification: on a headless/locked-down CI desktop the actual Win32 clipboard
            // write can silently fail; the tool's success/message assertions above are the real contract.
            string roundTrip = Axon.Actions.ClipboardText.Read();
            if (roundTrip.Length > 0)
                Assert.Equal("restore me please", roundTrip);
        }
        finally { CleanUp(dir); }
    }

    // ── show_clipboard ───────────────────────────────────────────────────────────

    [Fact]
    public void ShowClipboard_Descriptor_IsReadOnly_NoMutatesState()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ShowClipboardTool(new ClipboardHistoryStore(db), _ => { });
            Assert.False(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ShowClipboard_RendersValidSpec_WithTappableListRows()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            await store.AddAsync("some copied text", "chrome", 7);

            ViewPayload? shown = null;
            var tool = new ShowClipboardTool(store, p => shown = p);

            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            Assert.NotNull(shown);
            Assert.NotNull(shown!.SpecJson);

            var validation = BoardSpec.Validate(shown.SpecJson!);
            Assert.True(validation.Ok, string.Join("; ", validation.Errors));

            Assert.Contains("\"t\":\"list\"", shown.SpecJson);
            Assert.Contains("\"tool\":\"clipboard_search\"", shown.SpecJson);
            // The seeded data carries the SAME per-item action wiring clipboard_search produces.
            Assert.Contains("\"tool\":\"clipboard_restore\"", shown.SpecJson);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ShowClipboard_QueryFilter_ShowsInTitle()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            ViewPayload? shown = null;
            var tool = new ShowClipboardTool(store, p => shown = p);

            var result = await tool.ExecuteAsync("u1", Json("""{ "query": "invoice" }"""));
            Assert.False(result.IsError);
            Assert.Contains("invoice", shown!.Title);
        }
        finally { CleanUp(dir); }
    }
}
