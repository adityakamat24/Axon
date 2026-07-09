using System.Text.Json;
using System.Text.Json.Nodes;
using Axon;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers workstream C3d — the Daily Ops board (the flagship <c>show_briefing</c> surface). Asserts the new
/// mission-control layout renders from existing $0 read-only sources: a profile header (with the graceful
/// no-name fallback), tap-to-check TASKS/GROCERY checklists bound to the REAL <c>tasks_overview</c> output
/// shape (lists[i].items with id/label/checked, toggleTool task_toggle), a live-refresh (refresh.all) block,
/// the calendar-connected vs not-connected TODAY panel, a headlines list, and the pinned footer ticker.
/// Every produced spec must pass <see cref="BoardSpec.Validate"/>.
/// </summary>
public sealed class DailyOpsBoardTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-dailyops-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    private sealed class EmptyRegistry : IToolRegistry
    {
        public IReadOnlyList<ToolDescriptor> Descriptors => Array.Empty<ToolDescriptor>();
        public bool TryGet(string name, out ITool tool) { tool = null!; return false; }
        public void Register(ITool tool) { }
        public void Replace(ITool tool) { }
        public void Remove(string name) { }
    }

    private static async Task<JsonObject> RunToolAsync(TaskListStore? store, string? userName,
        Func<int?>? proactiveUsed = null, string inputJson = "{}")
    {
        ViewPayload? shown = null;
        var tool = new ShowBriefingTool(new EmptyRegistry(), p => shown = p, boardHost: null,
            cityProvider: () => "London", taskStore: store, nameProvider: () => userName,
            proactiveUsedProvider: proactiveUsed);
        var res = await tool.ExecuteAsync("u1", Json(inputJson));
        Assert.False(res.IsError);
        Assert.NotNull(shown);
        Assert.NotNull(shown!.SpecJson);
        // Every board this tool emits must validate.
        var v = BoardSpec.Validate(shown.SpecJson!);
        Assert.True(v.Ok, string.Join("; ", v.Errors));
        return JsonNode.Parse(shown.SpecJson!)!.AsObject();
    }

    // Recursively find the first component object with t == type.
    private static JsonObject? FindComponent(JsonNode? node, string type)
    {
        if (node is JsonObject o)
        {
            if (o.TryGetPropertyValue("t", out var t) && t is JsonValue tv &&
                tv.TryGetValue(out string? ts) && ts == type)
                return o;
            foreach (var kv in o)
            {
                var found = FindComponent(kv.Value, type);
                if (found is not null) return found;
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var el in arr)
            {
                var found = FindComponent(el, type);
                if (found is not null) return found;
            }
        }
        return null;
    }

    // Find the section object whose "title" equals the given uppercase chip.
    private static JsonObject? FindSection(JsonObject spec, string title)
    {
        JsonObject? Walk(JsonNode? node)
        {
            if (node is JsonObject o)
            {
                if (o.TryGetPropertyValue("t", out var t) && t is JsonValue tv && tv.TryGetValue(out string? ts) &&
                    ts == "section" && o.TryGetPropertyValue("title", out var ti) && ti is JsonValue tiv &&
                    tiv.TryGetValue(out string? tis) && tis == title)
                    return o;
                foreach (var kv in o) { var f = Walk(kv.Value); if (f is not null) return f; }
            }
            else if (node is JsonArray arr)
            {
                foreach (var el in arr) { var f = Walk(el); if (f is not null) return f; }
            }
            return null;
        }
        return Walk(spec);
    }

    // ── profile header / name fallback ──────────────────────────────────────────

    [Fact]
    public async Task NoName_ProfileShowsSetYourNamePrompt()
    {
        JsonObject spec = await RunToolAsync(store: null, userName: null);
        JsonObject? profile = FindComponent(spec, "card");
        Assert.NotNull(profile);
        Assert.Equal("profile", (string?)profile!["kind"]);
        Assert.Equal("Set your name in Settings", (string?)profile["name"]);
    }

    [Fact]
    public async Task WithName_ProfileShowsTheName_NotThePrompt()
    {
        JsonObject spec = await RunToolAsync(store: null, userName: "Ada");
        JsonObject? profile = FindComponent(spec, "card");
        Assert.NotNull(profile);
        Assert.Equal("Ada", (string?)profile!["name"]);
        Assert.DoesNotContain("Set your name in Settings", spec.ToJsonString());
    }

    [Fact]
    public async Task ProactiveUsed_RendersA0to100RingStatInTheProfile()
    {
        // 3 of 6 surfaces used → a 50% ring.
        JsonObject spec = await RunToolAsync(store: null, userName: "Ada", proactiveUsed: () => 3);
        JsonObject? profile = FindComponent(spec, "card");
        Assert.NotNull(profile);
        var stats = profile!["stats"]!.AsArray();
        JsonObject? ring = stats.Select(n => n!.AsObject())
            .FirstOrDefault(s => s.TryGetPropertyValue("ring", out var r) && r is JsonValue rv && rv.GetValue<bool>());
        Assert.NotNull(ring);
        Assert.Equal(50, (int)ring!["value"]!);
    }

    // ── TASKS panel bound to the REAL tasks_overview output shape ────────────────

    [Fact]
    public async Task TasksPanel_BindsCheckList_ToLiveTasksOverviewShape_WithToggleTool()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            // Real store writes → the exact shape tasks_overview serialises for the board.
            await store.AddItemAsync("call mom", null, default);        // default "tasks" list
            await store.AddItemAsync("milk", "grocery", default);       // creates the grocery list

            // Resolve the live indices the board should have bound to (created_utc order).
            var lists = await store.GetOverviewAsync(null, default);
            int tasksIdx = -1, groceryIdx = -1;
            for (int i = 0; i < lists.Count; i++)
            {
                if (string.Equals(lists[i].Name, TaskListStore.DefaultListName, StringComparison.OrdinalIgnoreCase)) tasksIdx = i;
                else if (lists[i].Name.StartsWith("grocer", StringComparison.OrdinalIgnoreCase)) groceryIdx = i;
            }
            Assert.True(tasksIdx >= 0);
            Assert.True(groceryIdx >= 0);

            JsonObject spec = await RunToolAsync(store, userName: "Ada");

            // TASKS section → a checklist bound to $.t.lists[tasksIdx].items with toggleTool task_toggle.
            JsonObject? tasksSection = FindSection(spec, "TASKS");
            Assert.NotNull(tasksSection);
            JsonObject? checklist = FindComponent(tasksSection, "checklist");
            Assert.NotNull(checklist);
            Assert.Equal($"$.t.lists[{tasksIdx}].items", (string?)checklist!["items"]);
            Assert.Equal(TaskToggleTool.ToolName, (string?)checklist["toggleTool"]);

            // GROCERY section → its own checklist bound to the grocery index.
            JsonObject? grocerySection = FindSection(spec, "GROCERY");
            Assert.NotNull(grocerySection);
            JsonObject? gChecklist = FindComponent(grocerySection, "checklist");
            Assert.NotNull(gChecklist);
            Assert.Equal($"$.t.lists[{groceryIdx}].items", (string?)gChecklist!["items"]);

            // Seeded data doc carries the REAL items with the shape the checklist reads (id/label/checked).
            var seededLists = spec["data"]!["t"]!["lists"]!.AsArray();
            var seededTasks = seededLists[tasksIdx]!["items"]!.AsArray();
            var callMom = seededTasks.Select(n => n!.AsObject())
                .First(o => (string?)o["label"] == "call mom");
            Assert.False((bool)callMom["checked"]!);
            Assert.False(string.IsNullOrEmpty((string?)callMom["id"]));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task NoStore_GroceryPanelShowsAddPrompt_NoShimmerBinding()
    {
        // With no store we cannot resolve a grocery index, so the panel must NOT bind a fixed index to a
        // possibly-missing list (that would shimmer forever) — it shows a calm prompt instead.
        JsonObject spec = await RunToolAsync(store: null, userName: "Ada");
        JsonObject? grocerySection = FindSection(spec, "GROCERY");
        Assert.NotNull(grocerySection);
        Assert.Null(FindComponent(grocerySection, "checklist"));
        JsonObject? text = FindComponent(grocerySection, "text");
        Assert.NotNull(text);
        Assert.Contains("grocery list", (string?)text!["content"]);
    }

    // ── reminders (restored to the flagship surface — a top-3 daily-assistant intent) ───────────

    [Fact]
    public void RemindersSource_IsDeclared_And_TodayPanelBindsItsText()
    {
        var root = JsonNode.Parse(BriefingBoard.Build("London", null, "Wednesday, 8 July"))!.AsObject();
        var sources = root["sources"]!.AsObject();
        Assert.True(sources.ContainsKey("rem"));
        Assert.Equal("list_reminders", (string?)sources["rem"]!["tool"]);

        JsonObject? today = FindSection(root, "TODAY");
        Assert.NotNull(today);
        JsonObject? remindersText = today!["body"]!.AsArray()
            .Select(n => n!.AsObject())
            .FirstOrDefault(o => (string?)o["content"] == "$.rem.text");
        Assert.NotNull(remindersText);
        Assert.True(BoardSpec.Validate(BriefingBoard.Build("London", null, "Wednesday, 8 July")).Ok);
    }

    // ── calendar-connected vs not ───────────────────────────────────────────────

    [Fact]
    public void CalendarConnected_DeclaresCalSource_And_RendersEventsTable()
    {
        string spec = BriefingBoard.Build("London", "mcp_google_workspace_list_calendar_events", "Wednesday, 8 July",
            calTimeMinIso: "2026-07-08T00:00:00Z", calTimeMaxIso: "2026-07-08T23:59:59Z", userName: "Ada");
        var root = JsonNode.Parse(spec)!.AsObject();
        Assert.True(root["sources"]!.AsObject().ContainsKey("cal"));
        JsonObject? today = FindSection(root, "TODAY");
        Assert.NotNull(today);
        JsonObject? table = FindComponent(today, "table");
        Assert.NotNull(table);
        Assert.Equal("$.cal.events", (string?)table!["rows"]);
        Assert.True(BoardSpec.Validate(spec).Ok);
    }

    [Fact]
    public void CalendarNotConnected_NoCalSource_And_ShowsConnectPrompt()
    {
        string spec = BriefingBoard.Build("London", null, "Wednesday, 8 July", userName: "Ada");
        var root = JsonNode.Parse(spec)!.AsObject();
        Assert.False(root["sources"]!.AsObject().ContainsKey("cal"));
        JsonObject? today = FindSection(root, "TODAY");
        Assert.NotNull(today);
        Assert.Null(FindComponent(today, "table"));
        JsonObject? text = FindComponent(today, "text");
        Assert.NotNull(text);
        Assert.Contains("Connect Google Calendar", (string?)text!["content"]);
        Assert.True(BoardSpec.Validate(spec).Ok);
    }

    // ── live refresh + footer ───────────────────────────────────────────────────

    [Fact]
    public void RefreshAll_IsDeclared_WithASaneInterval()
    {
        var root = JsonNode.Parse(BriefingBoard.Build("London", null, "Wednesday, 8 July"))!.AsObject();
        var refresh = root["refresh"]!.AsObject();
        Assert.True((bool)refresh["all"]!);
        Assert.True((int)refresh["intervalSec"]! >= 120);
    }

    [Fact]
    public void Footer_TickerIsPresent()
    {
        var root = JsonNode.Parse(BriefingBoard.Build("London", null, "Wednesday, 8 July"))!.AsObject();
        var footer = root["footer"]!.AsObject();
        Assert.True((bool)footer["ticker"]!);
    }

    [Fact]
    public void HeadlinesPanel_IsAList_CappedAt3()
    {
        var root = JsonNode.Parse(BriefingBoard.Build("London", null, "Wednesday, 8 July"))!.AsObject();
        JsonObject? headlines = FindSection(root, "HEADLINES");
        Assert.NotNull(headlines);
        JsonObject? list = FindComponent(headlines, "list");
        Assert.NotNull(list);
        Assert.Equal("$.news.items", (string?)list!["items"]);
        Assert.Equal(3, (int)list["max"]!);
    }

    [Fact]
    public void AllDeclaredSources_AreBoundInBody()
    {
        // Guards the validator's "declares sources but nothing binds" gate for the no-store path.
        var root = JsonNode.Parse(BriefingBoard.Build("Paris", null, "Wednesday, 8 July"))!.AsObject();
        string body = root["body"]!.ToJsonString();
        foreach (var key in root["sources"]!.AsObject().Select(kv => kv.Key))
            Assert.Contains("$." + key + ".", body);
        // City still threads into the weather source (keeps BriefingCityFallback semantics).
        Assert.Contains("\"symbol\":\"Paris\"", root.ToJsonString());
    }
}
