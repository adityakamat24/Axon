using System.Text.Json;
using Axon.Actions;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the C2c snippets feature: <see cref="SnippetStore"/> round-trip (case-insensitive
/// save/overwrite/list), <see cref="SnippetSaveTool"/>/<see cref="SnippetListTool"/> (read-only-tiered,
/// MutatesState on save), and <see cref="SnippetInsertTool"/>'s §12 confirmation-precedent decision:
/// it declares <c>RequiresConfirmation: true</c> at Tier.Vision — the EXACT posture <c>type_text</c>
/// (<c>VisionActionTools.cs</c>) uses — so a voice-triggered "insert my &lt;name&gt;" is NEVER Tier-0
/// fast-pathed (see <c>IntentCatalog.cs</c>'s notes) and always confirms, deliberately.
/// </summary>
public sealed class SnippetToolsTests
{
    private sealed class RecordingInjector : IInputInjector
    {
        public List<string> Typed { get; } = new();
        public void MoveTo(int physX, int physY) { }
        public void Click(int physX, int physY) { }
        public void TypeText(string text) => Typed.Add(text);
        public void PressKey(string keys) { }
        public void Scroll(string direction, int amount) { }
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-snippet-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a lingering WAL handle is not a test failure.
        }
    }

    private static JsonElement Json(object payload) =>
        JsonDocument.Parse(JsonSerializer.Serialize(payload)).RootElement.Clone();

    // ── SnippetStore round-trip ──────────────────────────────────────────────────

    [Fact]
    public void Store_SaveThenTryGet_RoundTrips()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);

            store.Save("email sig", "Best,\nAditya");

            Assert.True(store.TryGet("email sig", out string text));
            Assert.Equal("Best,\nAditya", text);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Store_NameLookup_IsCaseInsensitive()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);

            store.Save("Email Sig", "hello");

            Assert.True(store.TryGet("email sig", out string text));
            Assert.Equal("hello", text);
            Assert.True(store.TryGet("EMAIL SIG", out string text2));
            Assert.Equal("hello", text2);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Store_ReSaveSameName_OverwritesRatherThanDuplicating()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);

            store.Save("standup", "v1");
            store.Save("STANDUP", "v2"); // different case, same logical name

            Assert.True(store.TryGet("standup", out string text));
            Assert.Equal("v2", text);
            Assert.Single(store.List());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Store_TryGet_UnknownName_ReturnsFalse()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);
            Assert.False(store.TryGet("nope", out _));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Store_List_ReturnsAllSavedNames()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);
            store.Save("a", "1");
            store.Save("b", "2");

            var names = store.List().Select(s => s.Name).ToArray();
            Assert.Contains("a", names);
            Assert.Contains("b", names);
            Assert.Equal(2, names.Length);
        }
        finally { CleanUp(dir); }
    }

    // ── SnippetSaveTool / SnippetListTool ────────────────────────────────────────

    [Fact]
    public async Task SaveTool_Execute_PersistsAndReturnsOk()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);
            var tool = new SnippetSaveTool(store);

            var result = await tool.ExecuteAsync("tu1", Json(new { name = "sig", text = "hi" }));
            Assert.False(result.IsError);
            Assert.True(store.TryGet("sig", out string text));
            Assert.Equal("hi", text);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SaveTool_MissingFields_ReturnsError()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new SnippetSaveTool(new SnippetStore(db));
            var result = await tool.ExecuteAsync("tu1", Json(new { name = "sig" }));
            Assert.True(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void SaveTool_Descriptor_IsReadOnlyTieredButMutatesState_NoConfirm()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new SnippetSaveTool(new SnippetStore(db));
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
            Assert.True(tool.Descriptor.Scope.MutatesState);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ListTool_Execute_ReturnsSavedNames()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);
            store.Save("one", "x");
            var tool = new SnippetListTool(store);

            var result = await tool.ExecuteAsync("tu1", Json(new { }));
            Assert.False(result.IsError);
            Assert.Contains("one", result.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void ListTool_Descriptor_IsPlainReadOnly_NoMutatesState()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new SnippetListTool(new SnippetStore(db));
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.MutatesState);
        }
        finally { CleanUp(dir); }
    }

    // ── SnippetInsertTool: the §12 confirmation-precedent decision ──────────────

    [Fact]
    public async Task InsertTool_Execute_TypesTheResolvedSnippetText()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);
            store.Save("sig", "Best,\nAditya");
            var injector = new RecordingInjector();
            var tool = new SnippetInsertTool(store, injector);

            var result = await tool.ExecuteAsync("tu1", Json(new { name = "sig" }));

            Assert.False(result.IsError);
            Assert.Single(injector.Typed);
            Assert.Equal("Best,\nAditya", injector.Typed[0]);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task InsertTool_UnknownName_ReturnsError_TypesNothing()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SnippetStore(db);
            var injector = new RecordingInjector();
            var tool = new SnippetInsertTool(store, injector);

            var result = await tool.ExecuteAsync("tu1", Json(new { name = "nope" }));

            Assert.True(result.IsError);
            Assert.Empty(injector.Typed);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void InsertTool_Descriptor_AlwaysConfirms_SamePostureAsTypeText()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new SnippetInsertTool(new SnippetStore(db), new RecordingInjector());

            // The precedent decision, asserted directly: irreversible keyboard input always statically
            // confirms — mirroring type_text's Tier/Scope exactly — so snippet_insert cannot be a second,
            // unguarded typing surface.
            Assert.Equal(ToolTier.Vision, tool.Descriptor.Tier);
            Assert.True(tool.Descriptor.Scope.RequiresConfirmation);
            Assert.False(tool.Descriptor.Scope.SpendsMoney);
            Assert.Empty(tool.Descriptor.Scope.FsWrite);
        }
        finally { CleanUp(dir); }
    }
}
