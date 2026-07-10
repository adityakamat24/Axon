using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// The tools plane for workstream C2a — tasks, grocery/habit/custom lists, and quick notes: the local store
/// that makes Axon useful for running a life. Every tool is $0/local/offline, backed by <see
/// cref="TaskListStore"/> over the shared <see cref="AxonDatabase"/>. All text is user-authored (typed or
/// spoken by the user), so it is trusted DATA — same posture as reminders, no untrusted-content handling.
///
/// <para>Mutators (<see cref="TaskAddTool"/>/<see cref="TaskCheckTool"/>/<see cref="TaskUncheckTool"/>/
/// <see cref="TaskRemoveTool"/>/<see cref="NoteAddTool"/>) declare <c>MutatesState=true</c> (they persist to
/// SQLite) at <see cref="ToolTier.ReadOnlyPerception"/> with no fs/net/money scope — the user asking IS the
/// authorization (no confirm), but the flag bars them from being named as an unattended, timer-driven board
/// source (mirrors <see cref="SetProfileTool"/>). <see cref="TasksOverviewTool"/>/<see cref="NotesRecentTool"/>
/// are pure reads (no MutatesState) — <see cref="TasksOverviewTool"/> is the board source <see
/// cref="ShowTasksTool"/> uses for live refresh.</para>
/// </summary>
public static class TaskListToolFactory
{
    /// <summary>Registers in a STABLE order (add → check → uncheck → toggle → remove → overview → note_add → notes_recent).</summary>
    public static IEnumerable<ITool> CreateAll(TaskListStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        yield return new TaskAddTool(store);
        yield return new TaskCheckTool(store);
        yield return new TaskUncheckTool(store);
        yield return new TaskToggleTool(store);
        yield return new TaskRemoveTool(store);
        yield return new TasksOverviewTool(store);
        yield return new NoteAddTool(store);
        yield return new NotesRecentTool(store);
    }
}

/// <summary>Shared JSON-arg reading + list-label helpers for the tools in this file.</summary>
internal static class TaskListToolHelpers
{
    public static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A voice-friendly label for a list name ("tasks" reads as "to-do" when spoken back).</summary>
    public static string SpokenListLabel(string listName) =>
        string.Equals(listName, TaskListStore.DefaultListName, StringComparison.OrdinalIgnoreCase)
            ? "to-do"
            : listName;
}

/// <summary>
/// The <c>task_add</c> tool: adds one item to a task/grocery/habit/custom list, creating the list on first
/// use (resolved case-insensitively). The user asking IS the authorization — no confirm; persists, so
/// <c>MutatesState=true</c>.
/// </summary>
public sealed class TaskAddTool : ITool
{
    public const string ToolName = "task_add";
    private readonly TaskListStore _store;

    public TaskAddTool(TaskListStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Add an item to a to-do/grocery/habit/custom list. Use for \"add milk to my grocery list\", " +
                "\"add call mom to my tasks\", \"put eggs on the shopping list\", \"add stretching to my habit list\". " +
                "Args: 'text' (the item, required), 'list' (optional — which list; defaults to the main to-do " +
                "list 'tasks'; naming a new list creates it). Tell the user which list it landed on.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "text": { "type": "string", "description": "The item to add (e.g. \"milk\", \"call mom\")." },
                    "list": { "type": "string", "description": "Which list (e.g. \"grocery\", \"tasks\", \"habits\"). Defaults to \"tasks\"." }
                  },
                  "required": ["text"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? text = TaskListToolHelpers.ReadString(input, "text");
        if (string.IsNullOrWhiteSpace(text))
            return ToolResult.Error(toolUseId, "task_add requires 'text' — what to add.");
        string? list = TaskListToolHelpers.ReadString(input, "list");

        try
        {
            var (added, itemId) = await _store.AddItemAsync(text, list, ct).ConfigureAwait(false);
            string label = TaskListToolHelpers.SpokenListLabel(added.Name);
            return ToolResult.Ok(toolUseId, $"Added \"{text.Trim()}\" to your {label} list.");
        }
        catch (ArgumentException ex)
        {
            return ToolResult.Error(toolUseId, $"task_add failed: {ex.Message}");
        }
    }
}

/// <summary>
/// Shared base for <see cref="TaskCheckTool"/>/<see cref="TaskUncheckTool"/>: fuzzy-exact matches 'text' on
/// the named list and sets its checked state. Never guesses on ambiguity — it names the candidates instead.
/// </summary>
public abstract class TaskSetCheckedToolBase : ITool
{
    private readonly TaskListStore _store;
    private readonly bool _checkedValue;
    private readonly string _verbPast;

    protected TaskSetCheckedToolBase(TaskListStore store, bool checkedValue, string toolName, string verbPast, string description)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _checkedValue = checkedValue;
        _verbPast = verbPast;

        Descriptor = new ToolDescriptor(
            Name: toolName,
            Description: description,
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "text": { "type": "string", "description": "The item's text, or a close match (e.g. \"buy stamps\")." },
                    "list": { "type": "string", "description": "Which list to look in. Defaults to \"tasks\"." }
                  },
                  "required": ["text"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? text = TaskListToolHelpers.ReadString(input, "text");
        if (string.IsNullOrWhiteSpace(text))
            return ToolResult.Error(toolUseId, $"{Descriptor.Name} requires 'text' — which item.");
        string? list = TaskListToolHelpers.ReadString(input, "list");

        TaskMatchResult result = await _store.SetCheckedAsync(text, list, _checkedValue, ct).ConfigureAwait(false);
        string label = TaskListToolHelpers.SpokenListLabel(result.ListName);

        return result.Outcome switch
        {
            TaskMatchOutcome.ListNotFound =>
                ToolResult.Error(toolUseId, $"You don't have a '{result.ListName}' list."),
            TaskMatchOutcome.NotFound =>
                ToolResult.Error(toolUseId, $"I couldn't find \"{text.Trim()}\" on your {label} list."),
            TaskMatchOutcome.Ambiguous =>
                ToolResult.Error(toolUseId,
                    $"That matches more than one item on your {label} list: " +
                    string.Join(", ", result.Candidates ?? Array.Empty<string>()) + ". Which one did you mean?"),
            _ => ToolResult.Ok(toolUseId, $"{_verbPast} \"{result.ItemText}\" on your {label} list."),
        };
    }
}

/// <summary>The <c>task_check</c> tool: marks an item done by fuzzy-matched text.</summary>
public sealed class TaskCheckTool : TaskSetCheckedToolBase
{
    public const string ToolName = "task_check";
    public TaskCheckTool(TaskListStore store) : base(store, checkedValue: true, ToolName, "Checked off",
        "Check off / mark done an item on a list, matched by its text (fuzzy — close wording is fine). Use for " +
        "\"check off buy stamps\", \"mark call mom as done\", \"I got the milk\" (grocery). Args: 'text' " +
        "(required), 'list' (optional, defaults to \"tasks\"). If more than one item matches, names them and asks " +
        "which one instead of guessing.")
    { }
}

/// <summary>
/// The <c>task_toggle</c> tool: flips ONE item's checked state by its EXACT id — the checklist board's
/// tap path (each rendered row carries the item id; a tap posts it back through the click-safe board
/// action pipeline). Voice requests use <see cref="TaskCheckTool"/>/<see cref="TaskUncheckTool"/> (fuzzy
/// text) instead; this tool never fuzzy-matches, so a tap can never flip the wrong row.
/// </summary>
public sealed class TaskToggleTool : ITool
{
    public const string ToolName = "task_toggle";
    private readonly TaskListStore _store;

    public TaskToggleTool(TaskListStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Flip one to-do/grocery item between done and not-done by its EXACT item id (the id a tasks " +
                "board row carries). Used by board taps. For voice requests use task_check/task_uncheck with " +
                "the item's text instead.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "string", "description": "The exact item id from a tasks board row." }
                  },
                  "required": ["id"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? id = TaskListToolHelpers.ReadString(input, "id");
        if (string.IsNullOrWhiteSpace(id))
            return ToolResult.Error(toolUseId, "task_toggle requires 'id' — the exact item id.");

        TaskToggleResult result = await _store.ToggleByIdAsync(id, ct).ConfigureAwait(false);
        if (result.Outcome != TaskMatchOutcome.Ok)
            return ToolResult.Error(toolUseId, "That item isn't on the list anymore — the board may be out of date.");

        string label = TaskListToolHelpers.SpokenListLabel(result.ListName);
        return ToolResult.Ok(toolUseId,
            $"{(result.NowChecked ? "Checked off" : "Unchecked")} \"{result.ItemText}\" on your {label} list.");
    }
}

/// <summary>The <c>task_uncheck</c> tool: marks an item not-done by fuzzy-matched text.</summary>
public sealed class TaskUncheckTool : TaskSetCheckedToolBase
{
    public const string ToolName = "task_uncheck";
    public TaskUncheckTool(TaskListStore store) : base(store, checkedValue: false, ToolName, "Unchecked",
        "Un-check / mark NOT done an item that was previously checked off. Use for \"uncheck buy stamps\", " +
        "\"mark call mom as not done\", \"I didn't actually finish that\". Args: 'text' (required), 'list' " +
        "(optional, defaults to \"tasks\"). If more than one item matches, names them and asks which one instead of guessing.")
    { }
}

/// <summary>
/// The <c>task_remove</c> tool: permanently deletes an item (fuzzy-matched by text) from a list — distinct
/// from checking it off. Never guesses on ambiguity.
/// </summary>
public sealed class TaskRemoveTool : ITool
{
    public const string ToolName = "task_remove";
    private readonly TaskListStore _store;

    public TaskRemoveTool(TaskListStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Delete an item from a list entirely (not just check it off). Use for \"remove milk from my " +
                "grocery list\", \"delete call mom from my tasks\", \"take stamps off the shopping list\". Args: " +
                "'text' (required, fuzzy-matched), 'list' (optional, defaults to \"tasks\"). If more than one item " +
                "matches, names them and asks which one instead of guessing.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "text": { "type": "string", "description": "The item's text, or a close match." },
                    "list": { "type": "string", "description": "Which list to look in. Defaults to \"tasks\"." }
                  },
                  "required": ["text"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? text = TaskListToolHelpers.ReadString(input, "text");
        if (string.IsNullOrWhiteSpace(text))
            return ToolResult.Error(toolUseId, "task_remove requires 'text' — which item.");
        string? list = TaskListToolHelpers.ReadString(input, "list");

        TaskMatchResult result = await _store.RemoveItemAsync(text, list, ct).ConfigureAwait(false);
        string label = TaskListToolHelpers.SpokenListLabel(result.ListName);

        return result.Outcome switch
        {
            TaskMatchOutcome.ListNotFound =>
                ToolResult.Error(toolUseId, $"You don't have a '{result.ListName}' list."),
            TaskMatchOutcome.NotFound =>
                ToolResult.Error(toolUseId, $"I couldn't find \"{text.Trim()}\" on your {label} list."),
            TaskMatchOutcome.Ambiguous =>
                ToolResult.Error(toolUseId,
                    $"That matches more than one item on your {label} list: " +
                    string.Join(", ", result.Candidates ?? Array.Empty<string>()) + ". Which one did you mean?"),
            _ => ToolResult.Ok(toolUseId, $"Removed \"{result.ItemText}\" from your {label} list."),
        };
    }
}

/// <summary>
/// The <c>tasks_overview</c> tool: a READ-ONLY structured snapshot of one or all lists — the board source
/// <see cref="ShowTasksTool"/> uses for live refresh, and the answer for "what's on my grocery list". Returns
/// JSON: <c>{lists:[{name,kind,items:[{id,text,checked}],remaining}], text:"…compact voice summary…"}</c>.
/// Never errors on an unknown 'list' filter — it returns an empty <c>lists</c> array with an explanatory
/// 'text' instead, so it stays a safe, always-successful board source.
/// </summary>
public sealed class TasksOverviewTool : ITool
{
    public const string ToolName = "tasks_overview";
    private readonly TaskListStore _store;

    public TasksOverviewTool(TaskListStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Get the current state of the user's to-do/grocery/habit/custom lists — what's on them and " +
                "what's left. Use to answer \"what's on my grocery list\", \"what do I still need to do today\", " +
                "or to show the tasks board. Args: 'list' (optional — a single list name; omit for ALL lists).",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "list": { "type": "string", "description": "A single list name to filter to. Omit for every list." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? list = TaskListToolHelpers.ReadString(input, "list");
        IReadOnlyList<TaskListOverview> overview = await _store.GetOverviewAsync(list, ct).ConfigureAwait(false);

        var listsArr = new JsonArray();
        foreach (var l in overview)
        {
            var itemsArr = new JsonArray();
            foreach (var item in l.Items)
                itemsArr.Add(new JsonObject
                {
                    ["id"] = item.Id,
                    ["text"] = item.Text,
                    ["checked"] = item.Checked,
                    // "label" feeds the checklist component (clean text — the checkbox carries the done
                    // state); "title" (checked-mark prefix) stays for any board still using a plain 'list'.
                    ["label"] = item.Text,
                    ["title"] = item.Checked ? $"✓ {item.Text}" : item.Text,
                });
            listsArr.Add(new JsonObject
            {
                ["name"] = l.Name,
                ["kind"] = l.Kind,
                ["items"] = itemsArr,
                ["remaining"] = l.Remaining,
            });
        }

        string text = BuildSpokenSummary(overview, list);
        var root = new JsonObject { ["lists"] = listsArr, ["text"] = text };
        return ToolResult.Ok(toolUseId, root.ToJsonString());
    }

    private static string BuildSpokenSummary(IReadOnlyList<TaskListOverview> overview, string? requestedList)
    {
        if (overview.Count == 0)
            return string.IsNullOrWhiteSpace(requestedList)
                ? "You have no lists yet."
                : $"You don't have a '{requestedList}' list.";

        var parts = new List<string>(overview.Count);
        foreach (var l in overview)
        {
            string label = TaskListToolHelpers.SpokenListLabel(l.Name);
            if (l.Items.Count == 0)
            {
                parts.Add($"Your {label} list is empty.");
                continue;
            }
            var unchecked_ = l.Items.Where(i => !i.Checked).Select(i => i.Text).Take(5).ToList();
            string suffix = unchecked_.Count > 0 ? $" ({string.Join(", ", unchecked_)})" : "";
            parts.Add($"{label}: {l.Remaining} left{suffix}.");
        }
        return string.Join(" ", parts);
    }
}

/// <summary>
/// The <c>note_add</c> tool: jots down a quick freeform note — not tied to any list. The user asking IS the
/// authorization — no confirm; persists, so <c>MutatesState=true</c>.
/// </summary>
public sealed class NoteAddTool : ITool
{
    public const string ToolName = "note_add";
    private readonly TaskListStore _store;

    public NoteAddTool(TaskListStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Jot down a quick freeform note for later — not tied to any list. Use whenever the user says " +
                "something like \"take a note\", \"jot this down\", \"note this: …\", \"remember this for " +
                "later: …\", \"write that down\". Args: 'text' (required, the note itself).",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "text": { "type": "string", "description": "The note to save." }
                  },
                  "required": ["text"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? text = TaskListToolHelpers.ReadString(input, "text");
        if (string.IsNullOrWhiteSpace(text))
            return ToolResult.Error(toolUseId, "note_add requires 'text' — what to note.");

        await _store.AddNoteAsync(text, ct).ConfigureAwait(false);
        return ToolResult.Ok(toolUseId, $"Noted: \"{text.Trim()}\".");
    }
}

/// <summary>
/// The <c>notes_recent</c> tool: reads back recent quick notes, optionally filtered by a search word.
/// Read-only.
/// </summary>
public sealed class NotesRecentTool : ITool
{
    public const string ToolName = "notes_recent";
    private readonly TaskListStore _store;

    public NotesRecentTool(TaskListStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Look up recent quick notes (from note_add), optionally filtered by a search word. Use whenever " +
                "the user asks something like \"what were my notes\", \"read back my notes\", \"what did I note " +
                "about the trip\", \"show me my notes\", \"pull up my notes\". Args: 'query' (optional). After " +
                "reading them back, mention they can say \"show my notes\" to see the full list on screen.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Optional search word/phrase to filter notes by." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = TaskListToolHelpers.ReadString(input, "query");
        IReadOnlyList<NoteRecord> notes = await _store.SearchNotesAsync(query, limit: 10, ct).ConfigureAwait(false);

        if (notes.Count == 0)
            return ToolResult.Ok(toolUseId, string.IsNullOrWhiteSpace(query)
                ? "You have no notes yet."
                : $"No notes match \"{query.Trim()}\".");

        var sb = new System.Text.StringBuilder();
        sb.Append(notes.Count).Append(notes.Count == 1 ? " note:" : " notes:");
        foreach (var n in notes)
            sb.Append("\n• ").Append(n.Text);
        sb.Append("\n(Say \"show my notes\" to see the full list on screen.)");
        return ToolResult.Ok(toolUseId, sb.ToString());
    }
}

/// <summary>
/// The <c>show_notes</c> tool (workstream W7 discoverability): a UI-bridge like <see cref="ShowClipboardTool"/>
/// that renders recent quick notes (from <see cref="NoteAddTool"/>) as a board on screen — the "show-notes
/// affordance" notes previously lacked (only a spoken read-back via <see cref="NotesRecentTool"/> existed).
/// STATIC (no live "sources"): unlike clipboard/recall/tasks, notes change rarely enough that a one-shot
/// snapshot from <see cref="TaskListStore.SearchNotesAsync"/> at call time is simpler and sufficient — saying
/// "show my notes" again re-invokes the tool for a fresh snapshot, mirroring <see cref="MeetingBriefBoard"/>'s
/// static-board rationale.
/// </summary>
public sealed class ShowNotesTool : ITool
{
    public const string ToolName = "show_notes";
    private readonly TaskListStore _store;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowNotesTool(TaskListStore store, Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(render);
        _store = store;
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show the user's recent quick notes (from note_add) as a board on screen. Use for \"show my " +
                "notes\", \"pull up my notes\", \"show me what I've noted down\". Args: 'query' (optional — " +
                "filter to notes matching this text). $0, local. After it appears, speak a brief one-line summary.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Show only notes matching this search text. Omit for the most recent notes." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = TaskListToolHelpers.ReadString(input, "query");
        IReadOnlyList<NoteRecord> notes = await _store.SearchNotesAsync(query, limit: 30, ct).ConfigureAwait(false);

        string title = string.IsNullOrWhiteSpace(query) ? "Notes" : $"Notes: \"{query.Trim()}\"";
        string specJson = Build(notes, title);

        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, title, pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Builds a STATIC BoardSpec v2 JSON: one 'list' section of notes, newest first.</summary>
    internal static string Build(IReadOnlyList<NoteRecord> notes, string title)
    {
        var items = new JsonArray();
        foreach (var n in notes)
            items.Add(new JsonObject
            {
                ["title"] = n.Text,
                ["meta"] = n.CreatedUtc.ToLocalTime().ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture),
            });

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = title,
            ["mode"] = "board",
            ["data"] = new JsonObject { ["n"] = new JsonObject { ["items"] = items } },
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["t"] = "section", ["title"] = "NOTES", ["span"] = 12,
                    ["body"] = new JsonArray
                    {
                        items.Count > 0
                            ? new JsonObject { ["t"] = "list", ["items"] = "$.n.items", ["max"] = 30, ["span"] = 12 }
                            : new JsonObject { ["t"] = "text", ["span"] = 12, ["content"] = "No notes yet — say \"take a note: …\"." },
                    },
                },
            },
        };
        return spec.ToJsonString();
    }
}
