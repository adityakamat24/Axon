using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the workstream C2a tool plane (task_add/check/uncheck/remove, tasks_overview, note_add,
/// notes_recent, show_tasks): honest tiers/scopes (mutators declare MutatesState, reads don't — mirroring
/// <see cref="BoardSourceGateTests"/>), the happy/error execute paths (missing text, not-found, ambiguous,
/// list-not-found), and show_tasks' rendered BoardSpec shape (valid, no <c>t:"checklist"</c> reference — that
/// component is a parallel workstream's upgrade). Each test opens its own temp-file <see cref="AxonDatabase"/>.
/// </summary>
public sealed class TaskListToolsTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-tasktools-test-" + Guid.NewGuid().ToString("N"));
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

    // ── task_add ──────────────────────────────────────────────────────────────

    [Fact]
    public void TaskAdd_Descriptor_IsMutatesState_ReadOnlyTier_NotDangerous()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskAddTool(new TaskListStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskAdd_NoListGiven_LandsOnDefaultList_AndSaysSo()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskAddTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "call mom" }"""));
            Assert.False(result.IsError);
            Assert.Contains("to-do", result.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskAdd_NamedList_SaysWhichList()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskAddTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "milk", "list": "grocery" }"""));
            Assert.False(result.IsError);
            Assert.Contains("grocery", result.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskAdd_MissingText_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskAddTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.True(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    // ── task_check / task_uncheck ─────────────────────────────────────────────

    [Fact]
    public void TaskCheck_Descriptor_IsMutatesState()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskCheckTool(new TaskListStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(TaskCheckTool.ToolName, tool.Descriptor.Name);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskCheck_MatchedItem_ChecksItOff()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy stamps", null);
            var tool = new TaskCheckTool(store);

            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "buy stamps" }"""));
            Assert.False(result.IsError);
            Assert.Contains("buy stamps", result.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskCheck_NotFound_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskCheckTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "does not exist" }"""));
            Assert.True(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskCheck_Ambiguous_NamesCandidates()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy milk", "grocery");
            await store.AddItemAsync("buy milk chocolate", "grocery");
            var tool = new TaskCheckTool(store);

            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "milk", "list": "grocery" }"""));
            Assert.True(result.IsError);
            Assert.Contains("buy milk", result.Content);
            Assert.Contains("buy milk chocolate", result.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskCheck_ListNotFound_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskCheckTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "x", "list": "no-such-list" }"""));
            Assert.True(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskCheck_MissingText_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskCheckTool(new TaskListStore(db));
            Assert.True((await tool.ExecuteAsync("u1", Json("{}"))).IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskUncheck_RevertsAPreviouslyCheckedItem()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy stamps", null);
            await store.SetCheckedAsync("buy stamps", null, true);
            var tool = new TaskUncheckTool(store);

            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "buy stamps" }"""));
            Assert.False(result.IsError);

            var overview = await store.GetOverviewAsync("tasks");
            Assert.False(overview[0].Items.Single().Checked);
        }
        finally { CleanUp(dir); }
    }

    // ── task_remove ───────────────────────────────────────────────────────────

    [Fact]
    public void TaskRemove_Descriptor_IsMutatesState()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskRemoveTool(new TaskListStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskRemove_MatchedItem_DeletesIt()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("buy stamps", null);
            var tool = new TaskRemoveTool(store);

            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "buy stamps" }"""));
            Assert.False(result.IsError);
            Assert.Empty((await store.GetOverviewAsync("tasks"))[0].Items);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskRemove_NotFound_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TaskRemoveTool(new TaskListStore(db));
            Assert.True((await tool.ExecuteAsync("u1", Json("""{ "text": "nope" }"""))).IsError);
        }
        finally { CleanUp(dir); }
    }

    // ── tasks_overview ────────────────────────────────────────────────────────

    [Fact]
    public void TasksOverview_Descriptor_IsReadOnly_NoMutatesState_AdmissibleBoardSource()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TasksOverviewTool(new TaskListStore(db));
            Assert.False(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TasksOverview_ReturnsStructuredJson_WithListsAndText()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("call mom", "tasks");
            var tool = new TasksOverviewTool(store);

            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);

            using var doc = JsonDocument.Parse(result.Content);
            Assert.True(doc.RootElement.TryGetProperty("lists", out var lists));
            Assert.True(doc.RootElement.TryGetProperty("text", out var text));
            Assert.Equal(JsonValueKind.Array, lists.ValueKind);
            Assert.Equal(JsonValueKind.String, text.ValueKind);
            Assert.True(lists.GetArrayLength() >= 2); // seeded tasks + grocery
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TasksOverview_FilteredList_ReturnsOnlyThatOne()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TasksOverviewTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("""{ "list": "grocery" }"""));

            using var doc = JsonDocument.Parse(result.Content);
            var lists = doc.RootElement.GetProperty("lists");
            Assert.Equal(1, lists.GetArrayLength());
            Assert.Equal("grocery", lists[0].GetProperty("name").GetString());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TasksOverview_UnknownListFilter_ReturnsEmptyLists_NotError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new TasksOverviewTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("""{ "list": "no-such-list" }"""));

            Assert.False(result.IsError); // never errors — safe, always-successful board source
            using var doc = JsonDocument.Parse(result.Content);
            Assert.Equal(0, doc.RootElement.GetProperty("lists").GetArrayLength());
        }
        finally { CleanUp(dir); }
    }

    // ── note_add / notes_recent ──────────────────────────────────────────────

    [Fact]
    public void NoteAdd_Descriptor_IsMutatesState()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new NoteAddTool(new TaskListStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task NoteAdd_SavesNote()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            var tool = new NoteAddTool(store);

            var result = await tool.ExecuteAsync("u1", Json("""{ "text": "wifi password is on the fridge" }"""));
            Assert.False(result.IsError);

            var notes = await store.SearchNotesAsync(null);
            Assert.Single(notes);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task NoteAdd_MissingText_ReturnsError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new NoteAddTool(new TaskListStore(db));
            Assert.True((await tool.ExecuteAsync("u1", Json("{}"))).IsError);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void NotesRecent_Descriptor_IsReadOnly_NoMutatesState()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new NotesRecentTool(new TaskListStore(db));
            Assert.False(tool.Descriptor.Scope.MutatesState);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task NotesRecent_ReturnsRecentNotes()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddNoteAsync("note one");
            var tool = new NotesRecentTool(store);

            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            Assert.Contains("note one", result.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task NotesRecent_NoNotes_ReturnsFriendlyMessage_NotError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new NotesRecentTool(new TaskListStore(db));
            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
        }
        finally { CleanUp(dir); }
    }

    // ── show_tasks ────────────────────────────────────────────────────────────

    [Fact]
    public void ShowTasks_Descriptor_IsReadOnly_NoMutatesState()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var tool = new ShowTasksTool(new TaskListStore(db), _ => { });
            Assert.False(tool.Descriptor.Scope.MutatesState);
            Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ShowTasks_RendersValidSpec_OneSectionPerList_WithTappableChecklist()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            await store.AddItemAsync("call mom", "tasks");
            await store.AddItemAsync("milk", "grocery");

            ViewPayload? shown = null;
            var tool = new ShowTasksTool(store, p => shown = p);

            var result = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.False(result.IsError);
            Assert.NotNull(shown);
            Assert.NotNull(shown!.SpecJson);

            var validation = BoardSpec.Validate(shown.SpecJson!);
            Assert.True(validation.Ok, string.Join("; ", validation.Errors));

            // Item rows are the real checklist component, tap-wired to task_toggle (exact-id flip through
            // the click-safe board action path) — the end-to-end the DAILY-OPS design is built on.
            Assert.Contains("\"t\":\"checklist\"", shown.SpecJson);
            Assert.Contains("\"toggleTool\":\"task_toggle\"", shown.SpecJson);
            Assert.Contains("\"tool\":\"tasks_overview\"", shown.SpecJson);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ShowTasks_FilteredList_ShowsOnlyThatOne()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            ViewPayload? shown = null;
            var tool = new ShowTasksTool(store, p => shown = p);

            var result = await tool.ExecuteAsync("u1", Json("""{ "list": "grocery" }"""));
            Assert.False(result.IsError);
            Assert.Contains("Grocery", shown!.Title);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ShowTasks_UnknownListFilter_ReturnsError_AndDoesNotRender()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            bool called = false;
            var tool = new ShowTasksTool(store, _ => called = true);

            var result = await tool.ExecuteAsync("u1", Json("""{ "list": "no-such-list" }"""));
            Assert.True(result.IsError);
            Assert.False(called);
        }
        finally { CleanUp(dir); }
    }
}
