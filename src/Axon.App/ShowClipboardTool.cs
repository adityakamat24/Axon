using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// The <c>show_clipboard</c> tool — a pure UI bridge (like <see cref="ShowTasksTool"/>) that renders recent
/// clipboard-text captures as a live-refreshing, searchable BoardSpec v2 board. Read-only (no MutatesState)
/// so it stays a valid board source itself; it is the CONSUMER of <see cref="ClipboardSearchTool"/> as its
/// live-refresh source.
///
/// <para><b>Rendering:</b> rows use the generic <c>t:"list"</c> component; each item carries its own
/// <c>action</c> field (set by <see cref="ClipboardSearchTool.Build"/>: {route:'tool', tool:'clipboard_restore',
/// args:{id}}), so a tap posts straight through the click-safe board-action path (see
/// <c>BoardHost.IsToolClickSafe</c>) and copies that entry back onto the live clipboard — no board-spec
/// component changes needed, this reuses the SAME per-item action wiring news/search-result lists already use.
/// </para>
/// </summary>
public sealed class ShowClipboardTool : ITool
{
    public const string ToolName = "show_clipboard";
    private readonly ClipboardHistoryStore _store;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowClipboardTool(ClipboardHistoryStore store, Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(render);
        _store = store;
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a live, searchable board of the user's recent clipboard-text captures. Use for \"show my " +
                "clipboard\", \"what did I copy\", \"pull up my clipboard history\". Args: 'query' (optional — " +
                "filter to entries matching this text). Tapping a row copies that text back to the clipboard. " +
                "$0, local, live-refreshing. After it appears, speak a brief one-line summary.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Show only entries matching this search text. Omit for the most recent entries." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = ReadString(input, "query");
        IReadOnlyList<ClipboardEntryRecord> entries = await _store.SearchAsync(query, limit: 30, ct).ConfigureAwait(false);

        string title = string.IsNullOrWhiteSpace(query) ? "Clipboard History" : $"Clipboard: \"{query.Trim()}\"";
        string specJson = Build(entries, query, title);

        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, title, pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Builds the BoardSpec v2 JSON: one 'list' section, rows sourced from clipboard_search.</summary>
    internal static string Build(IReadOnlyList<ClipboardEntryRecord> entries, string? query, string title)
    {
        var sourceArgs = new JsonObject();
        if (!string.IsNullOrWhiteSpace(query)) sourceArgs["query"] = query;
        sourceArgs["limit"] = 30;

        var itemsData = ClipboardSearchTool.Build(entries);

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = title,
            ["mode"] = "board",
            ["sources"] = new JsonObject
            {
                ["c"] = new JsonObject { ["tool"] = ClipboardSearchTool.ToolName, ["args"] = sourceArgs },
            },
            ["refresh"] = new JsonObject { ["source"] = "c", ["intervalSec"] = 30 },
            // Seeded with the REAL data already fetched (not a placeholder) so first paint is correct even
            // before the runtime's own inline hydration round-trip completes — mirrors ShowTasksTool.
            ["data"] = new JsonObject { ["c"] = new JsonObject { ["items"] = itemsData } },
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["t"] = "section",
                    ["title"] = "Recent",
                    ["span"] = 12,
                    ["body"] = new JsonArray
                    {
                        new JsonObject { ["t"] = "list", ["items"] = "$.c.items", ["max"] = 30, ["span"] = 12 },
                    },
                },
            },
        };
        return spec.ToJsonString();
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
