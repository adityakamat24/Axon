using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// The <c>show_recall</c> tool — a pure UI bridge (like <see cref="ShowClipboardTool"/>) that renders the local
/// recall timeline as a live-refreshing, ops-theme board with time-bucketed sections (Today / Yesterday /
/// Earlier). Read-only (no MutatesState) so it stays a valid board source; it is the CONSUMER of
/// <see cref="RecallSearchTool"/> as its live-refresh source. Each row shows the matched snippet, an app chip
/// (the source app), and a friendly age; lists are capped so a long history never overflows the panel.
///
/// <para><b>Search box:</b> not wired this pass. The board's <c>input</c>+<c>button</c> components exist, but a
/// spec-declared <c>route:"tool"</c> button re-runs a fixed board SOURCE (it does not carry per-tap args), so a
/// text query is instead served by the voice path (<c>show_recall</c>/<c>recall_search</c> accept a 'query').
/// See notes_for_integrator.</para>
/// </summary>
public sealed class ShowRecallTool : ITool
{
    public const string ToolName = "show_recall";
    private const int PerBucketMax = 12;
    private readonly RecallStore _store;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowRecallTool(RecallStore store, Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(render);
        _store = store;
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a live, time-bucketed board of the user's recall timeline — what they had on screen " +
                "(app, window, and visible text), on this PC only. Use for \"what was I looking at earlier\", " +
                "\"what was I doing yesterday\", \"show my recall\". Args: 'query' (optional — filter to " +
                "moments matching this text), 'when' (optional — 'today'/'yesterday'/'this week'). Off by " +
                "default; empty until the user turns Recall on. $0, local, live-refreshing. After it appears, " +
                "speak a brief one-line summary.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Show only moments matching this text. Omit for the recent timeline." },
                    "when":  { "type": "string", "description": "Coarse time filter: today | yesterday | this week." }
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
        string? when = ReadString(input, "when");
        DateTime? since = RecallWhen.ResolveSinceUtc(when, DateTimeOffset.Now);
        IReadOnlyList<RecallEventRecord> entries = await _store.SearchAsync(query, since, limit: 60, ct).ConfigureAwait(false);

        string title = string.IsNullOrWhiteSpace(query) ? "Recall" : $"Recall: \"{query!.Trim()}\"";
        string specJson = Build(entries, query, when, title);

        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, title, pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Builds the BoardSpec v2 JSON: one section per non-empty time bucket, each a capped 'list'.</summary>
    internal static string Build(IReadOnlyList<RecallEventRecord> entries, string? query, string? when, string title)
    {
        DateTime now = DateTime.UtcNow;
        var buckets = RecallView.Buckets(entries, query, now);

        var sourceArgs = new JsonObject();
        if (!string.IsNullOrWhiteSpace(query)) sourceArgs["query"] = query;
        if (!string.IsNullOrWhiteSpace(when)) sourceArgs["when"] = when;
        sourceArgs["limit"] = 60;

        var body = new JsonArray();
        AddBucketSection(body, buckets, "today", "Today");
        AddBucketSection(body, buckets, "yesterday", "Yesterday");
        AddBucketSection(body, buckets, "earlier", "Earlier");

        // Empty state: nothing captured (recall off, or no matches) — a single honest text panel, and NO live
        // source (a declared source with nothing bound to it fails validation; there's nothing to refresh yet).
        if (body.Count == 0)
        {
            var emptySpec = new JsonObject
            {
                ["v"] = 2,
                ["title"] = title,
                ["mode"] = "board",
                ["body"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["t"] = "section",
                        ["title"] = "Recall",
                        ["span"] = 12,
                        ["body"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["t"] = "text",
                                ["span"] = 12,
                                ["value"] = string.IsNullOrWhiteSpace(query)
                                    ? "Nothing here yet. Recall keeps a searchable text history of what you had on screen — on this PC only. Turn it on in Settings to start."
                                    : $"No moments match \"{query!.Trim()}\".",
                            },
                        },
                    },
                },
            };
            return emptySpec.ToJsonString();
        }

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = title,
            ["mode"] = "board",
            ["sources"] = new JsonObject
            {
                ["r"] = new JsonObject { ["tool"] = RecallSearchTool.ToolName, ["args"] = sourceArgs },
            },
            ["refresh"] = new JsonObject { ["source"] = "r", ["intervalSec"] = 60 },
            // Seeded with the REAL data already fetched (not a placeholder) so first paint is correct even
            // before the runtime's own inline hydration round-trip completes — mirrors ShowClipboardTool.
            ["data"] = new JsonObject { ["r"] = new JsonObject { ["buckets"] = buckets } },
            ["body"] = body,
        };
        return spec.ToJsonString();
    }

    private static void AddBucketSection(JsonArray body, JsonObject buckets, string key, string heading)
    {
        if (buckets[key] is not JsonArray arr || arr.Count == 0) return;
        body.Add(new JsonObject
        {
            ["t"] = "section",
            ["title"] = heading,
            ["span"] = 12,
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["t"] = "list",
                    ["items"] = $"$.r.buckets.{key}",
                    ["max"] = PerBucketMax,
                    ["span"] = 12,
                },
            },
        });
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
