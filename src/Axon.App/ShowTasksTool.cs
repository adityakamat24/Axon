using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// The <c>show_tasks</c> tool — a pure UI bridge (like <see cref="ShowBriefingTool"/>) that renders every
/// current task/grocery/habit/custom list as a live-refreshing BoardSpec v2 board, one section per list with
/// its remaining-count and items. Read-only (no MutatesState) so it stays a valid board source itself — not
/// that it needs to be one; it is the CONSUMER of <see cref="TasksOverviewTool"/> as its live-refresh source.
///
/// <para><b>Rendering:</b> item rows use the <c>t:"checklist"</c> component with
/// <c>toggleTool:"task_toggle"</c> — a tap on a row posts <c>{route:'tool', tool:'task_toggle', args:{id}}</c>
/// through the click-safe board-action path (see <c>BoardHost.IsToolClickSafe</c>), flips the item in the
/// store through the full §12 gate, and the board's live source re-runs to reconcile the optimistic UI.
/// <see cref="TasksOverviewTool"/> emits a clean <c>label</c> per item for the checklist (the checkbox carries
/// the done state) plus the legacy <c>title</c> alias for any board still rendering with a plain list.</para>
///
/// <para>The board's section layout is built from the CURRENT set of lists at call time (their names/order
/// are queried directly from the store — a cheap local read, not a tool call) — the same "fixed cardinality
/// at build time, live values refreshed after" pattern <see cref="BriefingBoard"/> uses for its 3 headline
/// cards. A list created after the board is shown requires a fresh show_tasks to appear as its own section.</para>
/// </summary>
public sealed class ShowTasksTool : ITool
{
    public const string ToolName = "show_tasks";
    private readonly TaskListStore _store;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowTasksTool(TaskListStore store, Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(render);
        _store = store;
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a live board of the user's to-do/grocery/habit/custom lists — each list as its own section " +
                "with what's left and every item. Use for \"show my tasks\", \"show my grocery list\", \"show my " +
                "lists\". Args: 'list' (optional — show only that one list; omit for every list). $0, local, " +
                "live-refreshing. After it appears, speak a brief one-line summary.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "list": { "type": "string", "description": "Show only this one list (e.g. 'grocery'). Omit for every list." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? listFilter = ReadString(input, "list");
        IReadOnlyList<TaskListOverview> overview = await _store.GetOverviewAsync(listFilter, ct).ConfigureAwait(false);

        if (overview.Count == 0)
        {
            return ToolResult.Error(toolUseId,
                string.IsNullOrWhiteSpace(listFilter)
                    ? "There are no lists to show yet."
                    : $"You don't have a '{listFilter}' list to show.");
        }

        string title = string.IsNullOrWhiteSpace(listFilter) ? "Tasks & Lists" : $"{Capitalize(listFilter)} list";
        string specJson = Build(overview, listFilter, title);

        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, title, pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Builds the BoardSpec v2 JSON: one section per list in <paramref name="overview"/>'s order.</summary>
    internal static string Build(IReadOnlyList<TaskListOverview> overview, string? listFilter, string title)
    {
        var sourceArgs = new JsonObject();
        if (!string.IsNullOrWhiteSpace(listFilter)) sourceArgs["list"] = listFilter;

        var listsData = new JsonArray();
        var body = new JsonArray();
        int span = overview.Count <= 1 ? 12 : 6;

        for (int i = 0; i < overview.Count; i++)
        {
            var l = overview[i];

            var itemsData = new JsonArray();
            foreach (var item in l.Items)
                itemsData.Add(new JsonObject
                {
                    ["id"] = item.Id,
                    ["text"] = item.Text,
                    ["checked"] = item.Checked,
                    ["label"] = item.Text,
                    ["title"] = item.Checked ? $"✓ {item.Text}" : item.Text,
                });
            listsData.Add(new JsonObject
            {
                ["name"] = l.Name, ["kind"] = l.Kind, ["items"] = itemsData, ["remaining"] = l.Remaining,
            });

            body.Add(new JsonObject
            {
                ["t"] = "section",
                ["title"] = Capitalize(l.Name),
                ["span"] = span,
                ["body"] = new JsonArray
                {
                    new JsonObject { ["t"] = "stat", ["label"] = "Remaining", ["value"] = $"$.t.lists[{i}].remaining", ["span"] = 12, ["rows"] = 1 },
                    new JsonObject { ["t"] = "checklist", ["items"] = $"$.t.lists[{i}].items", ["toggleTool"] = TaskToggleTool.ToolName, ["span"] = 12 },
                },
            });
        }

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = title,
            ["mode"] = "board",
            ["sources"] = new JsonObject
            {
                ["t"] = new JsonObject { ["tool"] = "tasks_overview", ["args"] = sourceArgs },
            },
            ["refresh"] = new JsonObject { ["source"] = "t", ["intervalSec"] = 60 },
            // Seeded with the REAL data already fetched (not a placeholder) so first paint is correct even
            // before the runtime's own inline hydration round-trip completes — mirrors BriefingBoard.
            ["data"] = new JsonObject { ["t"] = new JsonObject { ["lists"] = listsData } },
            ["body"] = body,
        };
        return spec.ToJsonString();
    }

    private static string Capitalize(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
