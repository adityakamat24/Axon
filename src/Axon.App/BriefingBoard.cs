using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Reasoning;
using Axon.Storage;

namespace Axon;

/// <summary>
/// Server-side builder for the DAILY OPS board — the product's flagship daily surface (the owner's north-star
/// "personal mission control" realized with LIVE data). A dense, hairline-framed monochrome-slate terminal in
/// the default <c>ops</c> theme: a profile header (name + at-a-glance stats), TODAY (clock + calendar peek +
/// a compact reminders line), TASKS + GROCERY (tap-to-check checklists), WEATHER, HEADLINES, a "recently seen"
/// recall row, and a pinned UPDATED status ticker. Emitted as a BoardSpec v2 (live refresh, design system) like
/// <see cref="NewsBoard"/>. Rendered by the <c>show_briefing</c> tool (kept its name + FastPath phrases). Every
/// tile is LIVE data from an existing $0 read-only board source; nothing decorative.
///
/// <para>All sources are board-admissible reads (<see cref="BoardHost.IsToolReadOnly"/>): <c>data_lookup</c>
/// (weather), <c>tasks_overview</c> (all lists — one source, index-bound per panel), <c>list_reminders</c>
/// (upcoming reminders — a top-3 daily-assistant intent kept on the flagship surface), <c>news_lookup</c>,
/// <c>recall_search</c>, and the optional connected calendar events tool. <c>refresh.all</c> re-runs every
/// source on the interval so the whole board stays live; the tasks/grocery checkbox taps ride the click-safe
/// <c>task_toggle</c> path (they are NOT sources — a mutator can never be a timer-driven source).</para>
/// </summary>
internal static class BriefingBoard
{
    /// <summary>The daily surface-budget the profile "Nudges" ring is drawn against (mirrors ProactiveService).</summary>
    private const int ProactiveBudget = 6;

    /// <summary>
    /// Builds the Daily Ops BoardSpec JSON.
    /// </summary>
    /// <param name="city">Weather city (e.g. the user's home city); "London" when blank.</param>
    /// <param name="calendarTool">
    /// Resolved, board-source-safe calendar EVENTS tool name (read-only, non-confirm) or null. When null the
    /// TODAY panel shows a gentle "connect calendar" note and NO calendar source is declared (so the runtime
    /// never trips its read-only gate on an unavailable/confirm-gated tool).
    /// </param>
    /// <param name="todayLabel">Human day label, e.g. "Wednesday, 8 July".</param>
    /// <param name="userName">The user's name for the profile header; a "Set your name in Settings" prompt when blank.</param>
    /// <param name="lists">
    /// The full current lists overview (created-order — stable) used to SEED first paint correctly and to
    /// resolve the TASKS/GROCERY panels to their live-source indices. Null when no store is wired: the tasks
    /// panel binds the first list (the DB-seeded "tasks" list, always earliest) and grocery shows a prompt.
    /// </param>
    /// <param name="proactiveUsedPct">
    /// Proactive surfaces used today as a 0..100 percentage of the daily budget, for the profile "Nudges" ring;
    /// null to omit the ring.
    /// </param>
    public static string Build(string city, string? calendarTool, string todayLabel,
        string? calTimeMinIso = null, string? calTimeMaxIso = null,
        string? userName = null,
        IReadOnlyList<TaskListOverview>? lists = null,
        int? proactiveUsedPct = null)
    {
        string c = string.IsNullOrWhiteSpace(city) ? "London" : city.Trim();
        bool cal = !string.IsNullOrWhiteSpace(calendarTool);

        // Resolve the TASKS + GROCERY panels to their live-source list indices. The tasks_overview source
        // returns lists in created_utc order (stable across refreshes), so a build-time index stays valid for
        // the board's lifetime — the same "fixed cardinality at build, live values after" pattern ShowTasksTool
        // uses. The DB-seeds a "tasks" list first, so index 0 is a reliable tasks fallback when no overview is
        // supplied; grocery is only shown when a matching list actually exists (else a no-shimmer prompt).
        int tasksIdx = lists is null ? 0 : -1;
        int groceryIdx = -1;
        if (lists is not null)
        {
            for (int i = 0; i < lists.Count; i++)
            {
                string n = lists[i].Name;
                if (tasksIdx < 0 && string.Equals(n, TaskListStore.DefaultListName, StringComparison.OrdinalIgnoreCase))
                    tasksIdx = i;
                else if (groceryIdx < 0 && n.StartsWith("grocer", StringComparison.OrdinalIgnoreCase))
                    groceryIdx = i;
            }
        }

        // ── sources (every one a $0 read-only board-admissible tool) ──────────────
        var sources = new JsonObject
        {
            ["wx"]     = new JsonObject { ["tool"] = "data_lookup",    ["args"] = new JsonObject { ["kind"] = "weather", ["symbol"] = c } },
            ["t"]      = new JsonObject { ["tool"] = "tasks_overview", ["args"] = new JsonObject() },
            ["rem"]    = new JsonObject { ["tool"] = "list_reminders", ["args"] = new JsonObject() },
            ["news"]   = new JsonObject { ["tool"] = "news_lookup",    ["args"] = new JsonObject { ["query"] = "world", ["topic"] = "world" } },
            ["recall"] = new JsonObject { ["tool"] = "recall_search",  ["args"] = new JsonObject { ["limit"] = 3 } },
        };
        if (cal)
        {
            // Events tools (e.g. google-workspace get_events) take a time_min/time_max ISO window, NOT {days}.
            var calArgs = new JsonObject();
            if (!string.IsNullOrWhiteSpace(calTimeMinIso)) calArgs["time_min"] = calTimeMinIso;
            if (!string.IsNullOrWhiteSpace(calTimeMaxIso)) calArgs["time_max"] = calTimeMaxIso;
            sources["cal"] = new JsonObject { ["tool"] = calendarTool!, ["args"] = calArgs };
        }

        // ── seed data (real tasks/grocery for a correct first paint; the rest hydrate live) ──
        var listsData = new JsonArray();
        if (lists is not null)
        {
            foreach (var l in lists)
            {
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
            }
        }

        var data = new JsonObject
        {
            ["wx"]     = new JsonObject(),
            ["t"]      = new JsonObject { ["lists"] = listsData },
            ["rem"]    = new JsonObject { ["text"] = "Checking your reminders…" },
            ["news"]   = new JsonObject { ["items"] = new JsonArray() },
            ["recall"] = new JsonObject { ["items"] = new JsonArray() },
            ["cal"]    = new JsonObject { ["events"] = new JsonArray() },
        };

        // ── profile header: identity + at-a-glance stats (one ring where natural) ──
        string displayName = string.IsNullOrWhiteSpace(userName) ? "Set your name in Settings" : userName.Trim();
        var profileStats = new JsonArray();
        if (tasksIdx >= 0)
            profileStats.Add(new JsonObject { ["label"] = "Tasks left", ["value"] = $"$.t.lists[{tasksIdx}].remaining" });
        profileStats.Add(new JsonObject { ["label"] = "Weather °C", ["value"] = "$.wx.price" });
        if (proactiveUsedPct is int pct)
            profileStats.Add(new JsonObject { ["label"] = "Nudges", ["value"] = Math.Clamp(pct, 0, 100), ["ring"] = true });

        var profileCard = new JsonObject
        {
            ["t"] = "card", ["kind"] = "profile", ["span"] = 12,
            ["name"] = displayName,
            ["subtitle"] = todayLabel,
            ["stats"] = profileStats,
        };

        // ── TODAY: clock + calendar peek (live table when connected, else a calm connect-prompt) ──
        JsonObject calendarBody = cal
            ? new JsonObject
            {
                ["t"] = "table", ["rows"] = "$.cal.events", ["span"] = 12,
                ["cols"] = new JsonArray
                {
                    new JsonObject { ["key"] = "summary", ["label"] = "Event" },
                    new JsonObject { ["key"] = "start",   ["label"] = "Time" },
                },
            }
            : new JsonObject { ["t"] = "text", ["span"] = 12,
                ["content"] = "Connect Google Calendar in Settings → Connect apps (MCP) to see today's events here." };

        // Compact REMINDERS presence (a top-3 daily-assistant intent — kept on the flagship surface): the
        // existing read-only list_reminders tool's plain-text result, capped visually to a couple of rows.
        var remindersBody = new JsonObject { ["t"] = "text", ["span"] = 12, ["rows"] = 2, ["content"] = "$.rem.text" };

        var todaySection = new JsonObject
        {
            ["t"] = "section", ["title"] = "TODAY", ["span"] = 6,
            ["body"] = new JsonArray
            {
                new JsonObject { ["t"] = "clock", ["format"] = "datetime", ["label"] = "Now", ["span"] = 12, ["rows"] = 1 },
                calendarBody,
                remindersBody,
            },
        };

        // ── TASKS: tap-to-check checklist bound to the live tasks list (exactly ShowTasksTool's wiring) ──
        JsonObject tasksSection = tasksIdx >= 0
            ? new JsonObject
            {
                ["t"] = "section", ["title"] = "TASKS", ["span"] = 6,
                ["body"] = new JsonArray
                {
                    new JsonObject { ["t"] = "stat", ["label"] = "Remaining", ["value"] = $"$.t.lists[{tasksIdx}].remaining", ["span"] = 12, ["rows"] = 1 },
                    new JsonObject { ["t"] = "checklist", ["items"] = $"$.t.lists[{tasksIdx}].items", ["toggleTool"] = TaskToggleTool.ToolName, ["span"] = 12 },
                },
            }
            : new JsonObject
            {
                ["t"] = "section", ["title"] = "TASKS", ["span"] = 6,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "text", ["span"] = 12, ["content"] = "No to-do list yet — say \"add call mom to my tasks\"." } },
            };

        // ── GROCERY: same store/toggle path; a no-shimmer prompt when there's no grocery list yet ──
        JsonObject grocerySection = groceryIdx >= 0
            ? new JsonObject
            {
                ["t"] = "section", ["title"] = "GROCERY", ["span"] = 6,
                ["body"] = new JsonArray
                {
                    new JsonObject { ["t"] = "stat", ["label"] = "Remaining", ["value"] = $"$.t.lists[{groceryIdx}].remaining", ["span"] = 12, ["rows"] = 1 },
                    new JsonObject { ["t"] = "checklist", ["items"] = $"$.t.lists[{groceryIdx}].items", ["toggleTool"] = TaskToggleTool.ToolName, ["span"] = 12 },
                },
            }
            : new JsonObject
            {
                ["t"] = "section", ["title"] = "GROCERY", ["span"] = 6,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "text", ["span"] = 12, ["content"] = "No grocery list yet — say \"add milk to my grocery list\"." } },
            };

        // ── WEATHER: the existing data_lookup weather source as at-a-glance stats ──
        var weatherSection = new JsonObject
        {
            ["t"] = "section", ["title"] = "WEATHER", ["span"] = 6,
            ["body"] = new JsonArray
            {
                new JsonObject { ["t"] = "stat", ["label"] = "Temperature", ["value"] = "$.wx.price", ["unit"] = "°C", ["span"] = 4, ["rows"] = 1 },
                new JsonObject { ["t"] = "stat", ["label"] = "Conditions",  ["value"] = "$.wx.name", ["span"] = 8, ["rows"] = 1 },
            },
        };

        // ── HEADLINES: news list, first 3 + overflow chip ──
        var headlinesSection = new JsonObject
        {
            ["t"] = "section", ["title"] = "HEADLINES", ["span"] = 8,
            ["body"] = new JsonArray
            {
                new JsonObject { ["t"] = "list", ["items"] = "$.news.items", ["max"] = 3, ["span"] = 12 },
            },
        };

        // ── RECENTLY SEEN: recall timeline (board-admissible read; empty until Recall is turned on) ──
        var recallSection = new JsonObject
        {
            ["t"] = "section", ["title"] = "RECENTLY SEEN", ["span"] = 4,
            ["body"] = new JsonArray
            {
                new JsonObject { ["t"] = "list", ["items"] = "$.recall.items", ["max"] = 3, ["span"] = 12 },
            },
        };

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = $"Daily Ops — {todayLabel}",
            ["mode"] = "board",
            ["sources"] = sources,
            // refresh.all keeps EVERY panel live on one timer (>=120s); all sources are $0 read-only.
            ["refresh"] = new JsonObject { ["all"] = true, ["intervalSec"] = 180 },
            ["data"] = data,
            ["body"] = new JsonArray
            {
                profileCard,
                todaySection, tasksSection,
                grocerySection, weatherSection,
                headlinesSection, recallSection,
            },
            // Pinned status strip: the shell's live "UPDATED h:mm" stamp under a DAILY OPS label.
            ["footer"] = new JsonObject { ["ticker"] = true, ["label"] = "DAILY OPS" },
        };
        return spec.ToJsonString();
    }
}

/// <summary>
/// The <c>show_briefing</c> tool — one-call Daily Ops board (the flagship daily surface: weather + today +
/// tasks + grocery + headlines + recall, plus today's calendar events when connected). Keyless/$0 except the
/// optional calendar. A pure UI bridge (no §12), like <see cref="ShowViewTool"/>. Detects a board-source-safe
/// calendar tool at CALL time (so a calendar MCP connected after startup is still picked up), seeds the tasks
/// panels from the local store for a correct first paint, and degrades gracefully when a piece is absent.
/// </summary>
public sealed class ShowBriefingTool : ITool
{
    public const string ToolName = "show_briefing";
    private const int ProactiveBudget = 6;
    private readonly IToolRegistry _registry;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;
    private readonly Func<string?>? _cityProvider;
    private readonly Axon.Storage.TaskListStore? _taskStore;
    private readonly Func<string?>? _nameProvider;
    private readonly Func<int?>? _proactiveUsedProvider;

    /// <param name="cityProvider">
    /// Supplies the user's profile city (e.g. from settings) when the call passes no 'city'. FastPath briefing
    /// phrases route here with no city, so this is what makes them use the user's home city instead of London.
    /// </param>
    /// <param name="taskStore">
    /// Local tasks/lists store — read at CALL time to seed the TASKS/GROCERY panels for a correct first paint
    /// and to resolve them to their live-source indices. Optional; when null the tasks panel binds the first
    /// (DB-seeded) list and grocery shows a prompt.
    /// </param>
    /// <param name="nameProvider">Supplies the user's name for the profile header. Optional.</param>
    /// <param name="proactiveUsedProvider">
    /// Supplies proactive surfaces used today (for the profile "Nudges" ring vs the daily budget). Optional.
    /// </param>
    public ShowBriefingTool(IToolRegistry registry, Action<ViewPayload?> render, BoardHost? boardHost = null,
        Func<string?>? cityProvider = null, Axon.Storage.TaskListStore? taskStore = null,
        Func<string?>? nameProvider = null, Func<int?>? proactiveUsedProvider = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(render);
        _registry = registry;
        _render = render;
        _boardHost = boardHost;
        _cityProvider = cityProvider;
        _taskStore = taskStore;
        _nameProvider = nameProvider;
        _proactiveUsedProvider = proactiveUsedProvider;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a DAILY BRIEFING board: current weather + today's calendar + tasks + grocery list + top " +
                "news headlines on ONE screen (a personal mission-control). Use for \"give me my daily update\", " +
                "\"morning briefing\", \"what's my day look like\", \"show me everything\". Args: 'city' (for the " +
                "weather — pass the user's city, or a sensible default). $0, keyless (calendar aside). After it " +
                "appears, speak a brief one-line summary. This is the generic DAILY board (weather/news/" +
                "reminders). For preparing a specific meeting, use meeting_brief instead.",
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
        // is what errored the briefing, live 15:00). Null when none → the board still shows the rest and prompts
        // to connect a calendar. Prefer a "get"/"list" reader so we never grab create_event.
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

        // Seed the tasks/grocery panels from the local store (a cheap local read — correct first paint before the
        // runtime's own hydration round-trip completes), plus the profile identity + nudge-budget readouts.
        IReadOnlyList<Axon.Storage.TaskListOverview>? lists = null;
        if (_taskStore is not null)
        {
            try { lists = await _taskStore.GetOverviewAsync(null, ct).ConfigureAwait(false); }
            catch { lists = null; }
        }

        string? userName = null;
        try { userName = _nameProvider?.Invoke(); } catch { userName = null; }

        int? proactivePct = null;
        try
        {
            int? used = _proactiveUsedProvider?.Invoke();
            if (used is int u)
                proactivePct = (int)Math.Round(Math.Clamp(u, 0, ProactiveBudget) * 100.0 / ProactiveBudget);
        }
        catch { proactivePct = null; }

        string todayLabel = DateTime.Now.ToString("dddd, d MMMM", System.Globalization.CultureInfo.InvariantCulture);
        string specJson = BriefingBoard.Build(city, calTool, todayLabel,
            calTimeMinIso: calMin, calTimeMaxIso: calMax,
            userName: userName, lists: lists, proactiveUsedPct: proactivePct);
        string title = $"Daily Ops — {todayLabel}";

        return await ShowViewTool.RenderSpecAsync(toolUseId, specJson, title, pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
