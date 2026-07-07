using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Actions;
using Axon.Core;

namespace Axon;

/// <summary>
/// Server-side builder for the "live news" board — a playing 24/7 news video channel above an
/// auto-refreshing headline feed. Emitted as a BoardSpec v2 (so it gets the design system, layout
/// composition, and zero-LLM live refresh) rather than improvised by the model each turn, so the
/// layout is reliable. Mirrors the <see cref="CapabilitiesBoard"/>/<see cref="GlassBoards"/> pattern,
/// except it emits a spec (live) instead of a static HTML fragment.
/// </summary>
internal static class NewsBoard
{
    /// <summary>
    /// Builds the live-news BoardSpec JSON: a video panel whose stream URL is baked in LITERALLY
    /// (decoupled from the news fetch, so it always plays) beside a headline list bound to the
    /// <c>news_lookup</c> source, which refreshes the items every 180 s. <paramref name="keepLive"/>
    /// routes it to an always-on <see cref="WidgetWindow"/>.
    /// </summary>
    public static string Build(string topic, NewsStream? stream,
        IReadOnlyList<string>? streamSources = null, bool keepLive = false)
    {
        string t = string.IsNullOrWhiteSpace(topic) ? "world" : topic.Trim();
        string title = $"{Capitalize(t)} News — Live";

        // The video sources are LITERAL (not a $.news.stream binding): the streams are known at build
        // time, so the live video is fully DECOUPLED from the news_lookup source. That way a slow/failed
        // headline fetch can never blank the video (the bug that showed "No video source"). We emit a
        // sources[] FALLBACK CHAIN (verified, all-https, CORS:* streams) so a geo-blocked/dead primary
        // falls through to the next automatically instead of showing "unavailable".
        // Human-sensible layout: a prominent (not screen-filling) video on the LEFT (8 of 12 cols),
        // and a real, scrollable headlines column on the RIGHT (4 cols) — both visible at once.
        var video = new JsonObject { ["t"] = "video", ["span"] = 8, ["rows"] = 4 };
        var srcs = (streamSources is { Count: > 0 } list)
            ? list
            : (!string.IsNullOrEmpty(stream?.Hls) ? new[] { stream!.Hls } : Array.Empty<string>());
        if (srcs.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var s in srcs) arr.Add(s);
            video["sources"] = arr;
        }
        if (!string.IsNullOrEmpty(stream?.Poster)) video["poster"] = stream!.Poster;

        // RIGHT of the video: a scannable headline feed (clickable → opens the article).
        var headlines = new JsonObject
        {
            ["t"] = "section",
            ["title"] = "Headlines",
            ["span"] = 4,
            ["rows"] = 4,
            ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.news.items" } },
        };

        // BELOW (using the formerly-empty lower band): the most important stories shown with MORE detail —
        // headline + snippet + source/time, each a clickable card that opens the article. Bound to the first
        // few $.news.items so it stays live with the feed. (Owner ask: "so much space — show the most
        // important news with more details.")
        JsonObject FeaturedCard(int i, bool top) => new JsonObject
        {
            ["t"] = "card",
            ["span"] = 4,
            ["badge"] = top ? "TOP STORY" : null,
            ["headline"] = $"$.news.items[{i}].title",
            ["snippet"] = $"$.news.items[{i}].sub",
            ["meta"] = $"$.news.items[{i}].meta",
            ["thumb"] = $"$.news.items[{i}].thumb",
            ["href"] = $"$.news.items[{i}].href",
        };
        var featured = new JsonObject
        {
            ["t"] = "section",
            ["title"] = "Top stories",
            ["span"] = 12,
            ["body"] = new JsonArray { FeaturedCard(0, true), FeaturedCard(1, false), FeaturedCard(2, false) },
        };

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = title,
            ["mode"] = keepLive ? "widget" : "board",
            ["sources"] = new JsonObject
            {
                ["news"] = new JsonObject
                {
                    ["tool"] = "news_lookup",
                    ["args"] = new JsonObject { ["query"] = t, ["topic"] = t },
                },
            },
            ["refresh"] = new JsonObject { ["source"] = "news", ["intervalSec"] = 180 },
            // Seed an empty items list so the headlines section renders cleanly before the first fetch.
            ["data"] = new JsonObject { ["news"] = new JsonObject { ["items"] = new JsonArray() } },
            ["body"] = new JsonArray { video, headlines, featured },
        };
        return spec.ToJsonString();
    }

    private static string Capitalize(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

/// <summary>
/// The <c>show_news</c> tool — one-call live news board (video channel + headline feed). Picks a live
/// stream from <see cref="MediaCatalog"/>, builds the spec via <see cref="NewsBoard"/>, and renders it
/// through the shared <see cref="ShowViewTool.RenderSpecAsync"/> path (so it gets live refresh + recall).
/// A pure UI bridge (no §12), like <see cref="ShowViewTool"/>.
/// </summary>
public sealed class ShowNewsTool : ITool
{
    public const string ToolName = "show_news";
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public ShowNewsTool(Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a LIVE news board: a playing 24/7 news video channel ABOVE an auto-refreshing headline " +
                "feed with thumbnails. Use whenever the user asks for 'the news', 'show me the news', 'what's " +
                "happening', or a news topic. Args: 'topic' (e.g. 'world' (default), 'business', or a subject " +
                "like 'technology' / 'Ukraine'); 'keep_live'=true pins it as an always-on widget that stays up " +
                "and keeps refreshing. $0, keyless. Prefer this over show_view for news — it wires the live " +
                "video + feed for you. Call show_news DIRECTLY — do NOT call news_lookup first; show_news " +
                "fetches its own news internally (a separate news_lookup pre-fetch just adds a slow, redundant " +
                "round-trip). After it appears, speak a brief one-line acknowledgment.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "topic":     { "type": "string", "description": "News topic/category: world (default), business, or a subject like 'technology', 'Ukraine'." },
                    "keep_live": { "type": "boolean", "description": "Pin as an always-on widget that stays up and keeps refreshing." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string topic = ReadString(input, "topic") ?? "world";
        if (string.IsNullOrWhiteSpace(topic)) topic = "world";
        bool keepLive = ReadBool(input, "keep_live");

        NewsStream? stream = MediaCatalog.PickByTopic(topic);
        IReadOnlyList<string> streamSources = MediaCatalog.SourcesByTopic(topic);
        string specJson = NewsBoard.Build(topic, stream, streamSources, keepLive);
        string title = $"{char.ToUpperInvariant(topic[0]) + topic[1..]} News — Live";
        string? pin = keepLive ? "news" : null;

        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, title, pin, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool ReadBool(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.True;
}
