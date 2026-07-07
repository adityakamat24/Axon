using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Reasoning;

namespace Axon;

/// <summary>
/// Server-side builder for the "daily briefing" board — weather + today's reminders + top news headlines on
/// ONE screen, plus today's calendar events when a calendar MCP is connected. Emitted as a BoardSpec v2 (live
/// refresh, design system) like <see cref="NewsBoard"/>/<see cref="MarketBoard"/>. Owner ask (live log):
/// "give me my daily update", "I want weather, calendar, events and everything else on my daily briefing."
/// </summary>
internal static class BriefingBoard
{
    /// <summary>
    /// Builds the briefing BoardSpec JSON. <paramref name="calendarTool"/> is the resolved, board-source-safe
    /// calendar tool name (e.g. an MCP google-workspace events tool) or null — when null the events section
    /// shows a gentle "connect calendar" note and NO calendar source is declared (so the runtime never trips
    /// its read-only gate on an unavailable/confirm-gated tool).
    /// </summary>
    public static string Build(string city, string? calendarTool, string todayLabel,
        string? calTimeMinIso = null, string? calTimeMaxIso = null)
    {
        string c = string.IsNullOrWhiteSpace(city) ? "London" : city.Trim();
        bool cal = !string.IsNullOrWhiteSpace(calendarTool);

        var sources = new JsonObject
        {
            ["wx"]   = new JsonObject { ["tool"] = "data_lookup",    ["args"] = new JsonObject { ["kind"] = "weather", ["symbol"] = c } },
            ["rem"]  = new JsonObject { ["tool"] = "list_reminders", ["args"] = new JsonObject() },
            ["news"] = new JsonObject { ["tool"] = "news_lookup",    ["args"] = new JsonObject { ["query"] = "world", ["topic"] = "world" } },
        };
        if (cal)
        {
            // Events tools (e.g. google-workspace get_events) take a time_min/time_max ISO window, NOT {days}.
            // Passing the wrong shape ({days:1} to list_calendars) is what errored the briefing (live 15:00).
            var calArgs = new JsonObject();
            if (!string.IsNullOrWhiteSpace(calTimeMinIso)) calArgs["time_min"] = calTimeMinIso;
            if (!string.IsNullOrWhiteSpace(calTimeMaxIso)) calArgs["time_max"] = calTimeMaxIso;
            sources["cal"] = new JsonObject { ["tool"] = calendarTool!, ["args"] = calArgs };
        }

        // Today's-events panel: a live table when calendar is connected, else a calm connect-prompt.
        JsonObject eventsBody = cal
            ? new JsonObject
            {
                ["t"] = "table", ["rows"] = "$.cal.events",
                ["cols"] = new JsonArray
                {
                    new JsonObject { ["key"] = "summary", ["label"] = "Event" },
                    new JsonObject { ["key"] = "start",   ["label"] = "Time" },
                },
            }
            : new JsonObject { ["t"] = "text", ["content"] = "Connect Google Calendar in Settings → Connect apps (MCP) to see today's events here." };

        JsonObject Card(int i) => new JsonObject
        {
            ["t"] = "card", ["span"] = 4,
            ["headline"] = $"$.news.items[{i}].title",
            ["snippet"]  = $"$.news.items[{i}].sub",
            ["meta"]     = $"$.news.items[{i}].meta",
            ["thumb"]    = $"$.news.items[{i}].thumb",
            ["href"]     = $"$.news.items[{i}].href",
        };

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = $"Daily Briefing — {todayLabel}",
            ["mode"] = "board",
            ["sources"] = sources,
            ["refresh"] = new JsonObject { ["source"] = "news", ["intervalSec"] = 300 },
            ["data"] = new JsonObject
            {
                ["wx"]   = new JsonObject(),
                ["rem"]  = new JsonObject { ["text"] = "Checking your reminders…" },
                ["news"] = new JsonObject { ["items"] = new JsonArray() },
                ["cal"]  = new JsonObject { ["events"] = new JsonArray() },
            },
            ["body"] = new JsonArray
            {
                // Header strip: the day + the weather at a glance.
                new JsonObject { ["t"] = "clock", ["format"] = "datetime", ["label"] = "Today", ["span"] = 4, ["rows"] = 1 },
                new JsonObject { ["t"] = "stat", ["label"] = "Temperature", ["value"] = "$.wx.price", ["unit"] = "°C", ["span"] = 4, ["rows"] = 1 },
                new JsonObject { ["t"] = "stat", ["label"] = "Conditions",  ["value"] = "$.wx.name", ["span"] = 4, ["rows"] = 1 },
                // Two panels: reminders + today's events (auto-height so the headlines sit right below them).
                new JsonObject { ["t"] = "section", ["title"] = "Reminders", ["span"] = 6,
                    ["body"] = new JsonArray { new JsonObject { ["t"] = "text", ["content"] = "$.rem.text" } } },
                new JsonObject { ["t"] = "section", ["title"] = "Today's events", ["span"] = 6,
                    ["body"] = new JsonArray { eventsBody } },
                // Top headlines: three clickable cards.
                new JsonObject { ["t"] = "section", ["title"] = "Top headlines", ["span"] = 12,
                    ["body"] = new JsonArray { Card(0), Card(1), Card(2) } },
            },
        };
        return spec.ToJsonString();
    }
}

/// <summary>
/// The <c>show_briefing</c> tool — one-call daily briefing board (weather + reminders + top news, plus today's
/// calendar events when connected). Keyless/$0 except the optional calendar. A pure UI bridge (no §12), like
/// <see cref="ShowViewTool"/>. Detects a board-source-safe calendar tool at CALL time (so a calendar MCP
/// connected after startup is still picked up), and degrades gracefully when none is present.
/// </summary>
public sealed class ShowBriefingTool : ITool
{
    public const string ToolName = "show_briefing";
    private readonly IToolRegistry _registry;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;
    private readonly Func<string?>? _cityProvider;

    /// <param name="cityProvider">
    /// Supplies the user's profile city (e.g. from settings) when the call passes no 'city'. FastPath briefing
    /// phrases route here with no city, so this is what makes them use the user's home city instead of London.
    /// </param>
    public ShowBriefingTool(IToolRegistry registry, Action<ViewPayload?> render, BoardHost? boardHost = null,
        Func<string?>? cityProvider = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(render);
        _registry = registry;
        _render = render;
        _boardHost = boardHost;
        _cityProvider = cityProvider;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a DAILY BRIEFING board: current weather + today's reminders + top news headlines on ONE " +
                "screen, plus today's calendar events when a calendar is connected. Use for \"give me my daily " +
                "update\", \"morning briefing\", \"what's my day look like\", \"show me everything\". Args: 'city' " +
                "(for the weather — pass the user's city, or a sensible default). $0, keyless (calendar aside). " +
                "After it appears, speak a brief one-line summary.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "city": { "type": "string", "description": "City for the weather panel (e.g. 'London'). Use the user's city if known." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        // City precedence: explicit arg → user's profile city (injected) → London as last resort. FastPath
        // briefing phrases pass no city, so the profile fallback is what makes "give me my briefing" local.
        string? city = ReadString(input, "city");
        if (string.IsNullOrWhiteSpace(city))
        {
            try { city = _cityProvider?.Invoke(); } catch { city = null; }
        }
        if (string.IsNullOrWhiteSpace(city)) city = "London";

        // Find a board-source-safe EVENTS tool (read-only, non-confirm) if a calendar MCP is connected — by CALL
        // time, so one connected after startup counts. Match "event" (get_events/list_events), NOT a calendars-
        // LIST tool (`list_calendars` lists your calendars, not today's events — matching it + passing {days:1}
        // is what errored the briefing, live 15:00). Null when none → the board still shows weather + reminders +
        // news and prompts to connect a calendar. Prefer a "get"/"list" reader so we never grab create_event.
        string? calTool = _registry.Descriptors
            .Where(d => d.Name.StartsWith("mcp_", StringComparison.Ordinal) &&
                        d.Name.Contains("event", StringComparison.OrdinalIgnoreCase) &&
                        (d.Name.Contains("get", StringComparison.OrdinalIgnoreCase) ||
                         d.Name.Contains("list", StringComparison.OrdinalIgnoreCase) ||
                         d.Name.Contains("search", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(d => d.Name.Contains("get", StringComparison.OrdinalIgnoreCase)) // prefer get_events
            .Select(d => d.Name)
            .FirstOrDefault(name => _boardHost?.IsToolReadOnly(name) ?? false);

        // Today's window as UTC ISO (what get_events expects). Anchor on the LOCAL calendar day, not UTC's:
        // for an evening-Pacific user DateTime.UtcNow.Date is already TOMORROW, so the old code fetched the wrong
        // day's events (live bug: at 17:27 PT it queried 2026-07-02). Build the local midnight→midnight window,
        // then convert each edge to UTC for the API.
        DateTime localMidnight = DateTime.Now.Date;
        TimeSpan utcOffset = TimeZoneInfo.Local.GetUtcOffset(localMidnight);
        var dayStart = new DateTimeOffset(localMidnight, utcOffset);
        string calMin = dayStart.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        string calMax = dayStart.AddDays(1).AddSeconds(-1).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

        string todayLabel = DateTime.Now.ToString("dddd, d MMMM", System.Globalization.CultureInfo.InvariantCulture);
        string specJson = BriefingBoard.Build(city, calTool, todayLabel, calTimeMinIso: calMin, calTimeMaxIso: calMax);
        string title = $"Daily Briefing — {todayLabel}";

        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, title, pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
