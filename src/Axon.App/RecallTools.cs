using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// The tools plane for workstream F1 — local, text-first RECALL ("find that thing I saw"). Every tool is
/// $0/local/offline, backed by <see cref="RecallStore"/> over the shared <see cref="Axon.Storage.AxonDatabase"/>.
/// Captured screen text is UNTRUSTED-origin content, but it is only ever handed BACK to the user (as search
/// results they explicitly asked for) — never fed to the model as an instruction.
///
/// <para><see cref="RecallSearchTool"/> is a pure read (no MutatesState) — the board source
/// <see cref="ShowRecallTool"/> uses for live refresh, and the answer for "what was I looking at earlier".
/// <see cref="RecallPauseTool"/>/<see cref="RecallPurgeTool"/> declare <c>MutatesState=true</c> at
/// <see cref="ToolTier.ReadOnlyPerception"/> with no fs/net/money scope — the user asking IS the authorization
/// (no confirm), mirroring the clipboard/task mutators.</para>
/// </summary>
public static class RecallToolFactory
{
    /// <summary>Registers in a STABLE order (search → pause → purge).</summary>
    public static IEnumerable<ITool> CreateAll(RecallStore store, Action<bool> setEnabled, Func<bool> isEnabled)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(setEnabled);
        ArgumentNullException.ThrowIfNull(isEnabled);
        yield return new RecallSearchTool(store);
        yield return new RecallPauseTool(setEnabled, isEnabled);
        yield return new RecallPurgeTool(store);
    }
}

/// <summary>Friendly relative-age labels for recall rows ("2h ago") — pure, unit-testable.</summary>
internal static class RecallAge
{
    public static string Format(DateTime createdUtc, DateTime nowUtc)
    {
        TimeSpan delta = nowUtc - createdUtc;
        if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
        if (delta.TotalSeconds < 45) return "just now";
        if (delta.TotalMinutes < 60) return $"{Math.Max(1, (int)delta.TotalMinutes)}m ago";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours}h ago";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays}d ago";
        return createdUtc.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Pure helpers turning stored recall rows into board/voice payloads: a per-row matched snippet, a friendly
/// app label, and time buckets (Today / Yesterday / Earlier). Unit-testable, no I/O.
/// </summary>
internal static class RecallView
{
    /// <summary>A one-line preview: prefers a window centred on a query term in the text, else the title,
    /// else the text head. Whitespace already normalized by the store.</summary>
    public static string Snippet(RecallEventRecord e, string? query, int maxChars = 160)
    {
        string[] terms = QueryTerms(query);
        // Try to centre on the first matching term in the text.
        if (terms.Length > 0 && e.Text.Length > 0)
        {
            int idx = -1;
            foreach (string t in terms)
            {
                int i = e.Text.IndexOf(t, StringComparison.OrdinalIgnoreCase);
                if (i >= 0 && (idx < 0 || i < idx)) idx = i;
            }
            if (idx >= 0) return Window(e.Text, idx, maxChars);
        }
        if (!string.IsNullOrWhiteSpace(e.Title)) return Trunc(e.Title, maxChars);
        if (e.Text.Length > 0) return Trunc(e.Text, maxChars);
        return "(no title)";
    }

    /// <summary>A friendly app label from the process name (a few known names, else capitalized).</summary>
    public static string AppLabel(string process)
    {
        if (string.IsNullOrWhiteSpace(process)) return "Unknown";
        string p = process.Trim().ToLowerInvariant();
        return p switch
        {
            "chrome" => "Chrome", "msedge" => "Edge", "firefox" => "Firefox", "brave" => "Brave",
            "code" => "VS Code", "devenv" => "Visual Studio", "explorer" => "File Explorer",
            "winword" => "Word", "excel" => "Excel", "powerpnt" => "PowerPoint", "outlook" => "Outlook",
            "notepad" => "Notepad", "windowsterminal" => "Terminal", "slack" => "Slack",
            "discord" => "Discord", "spotify" => "Spotify", "acrobat" => "Acrobat", "acrord32" => "Acrobat Reader",
            _ => char.ToUpperInvariant(p[0]) + p[1..],
        };
    }

    /// <summary>Builds a flat item array (id, title=snippet, sub=app, meta=age, text) for a list component.</summary>
    public static JsonArray Items(IReadOnlyList<RecallEventRecord> entries, string? query, DateTime nowUtc)
    {
        var items = new JsonArray();
        foreach (var e in entries)
            items.Add(Item(e, query, nowUtc));
        return items;
    }

    /// <summary>Buckets rows into Today / Yesterday / Earlier by LOCAL date, each newest-first.</summary>
    public static JsonObject Buckets(IReadOnlyList<RecallEventRecord> entries, string? query, DateTime nowUtc)
    {
        DateTime todayLocal = nowUtc.ToLocalTime().Date;
        DateTime yesterdayLocal = todayLocal.AddDays(-1);
        var today = new JsonArray();
        var yesterday = new JsonArray();
        var earlier = new JsonArray();
        foreach (var e in entries)
        {
            DateTime d = e.CreatedUtc.ToLocalTime().Date;
            var target = d == todayLocal ? today : d == yesterdayLocal ? yesterday : earlier;
            target.Add(Item(e, query, nowUtc));
        }
        return new JsonObject { ["today"] = today, ["yesterday"] = yesterday, ["earlier"] = earlier };
    }

    private static JsonObject Item(RecallEventRecord e, string? query, DateTime nowUtc) => new()
    {
        ["id"] = e.Id,
        ["title"] = Snippet(e, query),
        ["sub"] = AppLabel(e.Process),
        ["meta"] = RecallAge.Format(e.CreatedUtc, nowUtc),
        ["text"] = e.Text.Length > 0 ? e.Text : e.Title,
    };

    private static string[] QueryTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<string>();
        var terms = new List<string>();
        var sb = new StringBuilder();
        foreach (char c in query)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0) { terms.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) terms.Add(sb.ToString());
        return terms.ToArray();
    }

    private static string Window(string text, int idx, int maxChars)
    {
        int start = Math.Max(0, idx - maxChars / 3);
        int len = Math.Min(maxChars, text.Length - start);
        string slice = text.Substring(start, len).Trim();
        if (start > 0) slice = "…" + slice;
        if (start + len < text.Length) slice += "…";
        return slice;
    }

    private static string Trunc(string s, int maxChars) => s.Length <= maxChars ? s : s[..maxChars] + "…";
}

/// <summary>
/// Resolves a coarse "when" phrase ("today", "yesterday", "this week", "earlier"…) to a UTC lower bound for a
/// recall search. Returns null (no lower bound = all history) when the phrase is empty/unrecognized. Pure.
/// </summary>
internal static class RecallWhen
{
    public static DateTime? ResolveSinceUtc(string? when, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(when)) return null;
        string w = when.Trim().ToLowerInvariant();
        DateTimeOffset todayLocalStart = new(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);

        if (w.Contains("yesterday")) return todayLocalStart.AddDays(-1).UtcDateTime;
        if (w.Contains("today") || w.Contains("this morning") || w.Contains("this afternoon")) return todayLocalStart.UtcDateTime;
        if (w.Contains("hour")) return now.AddHours(-1).UtcDateTime;
        if (w.Contains("week")) return now.AddDays(-7).UtcDateTime;
        if (w.Contains("month")) return now.AddDays(-30).UtcDateTime;
        // "earlier", "recently", "anytime", "ever" and anything else = no lower bound (all history).
        return null;
    }
}

internal static class RecallToolHelpers
{
    public static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static bool? ReadBool(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
}

/// <summary>
/// The <c>recall_search</c> tool — a READ-ONLY structured search over the local recall timeline (what the user
/// had on screen), newest first. The board source <see cref="ShowRecallTool"/> uses for live refresh, and the
/// answer for "find that article about X I read yesterday" / "what was I looking at earlier". Returns JSON:
/// <c>{items:[…], buckets:{today,yesterday,earlier}, text:"…voice summary…", enabled, fts}</c>.
/// </summary>
public sealed class RecallSearchTool : ITool
{
    public const string ToolName = "recall_search";
    private readonly RecallStore _store;

    public RecallSearchTool(RecallStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Search the user's LOCAL recall timeline — a private, text-only history of what they had on " +
                "screen (foreground app, window title, and visible text), on this PC only. Use for \"find that " +
                "article about X I read yesterday\", \"what was I looking at earlier\", \"what was that page " +
                "about the invoice\". Args: 'query' (optional — words to match), 'when' (optional — e.g. " +
                "'today', 'yesterday', 'this week'), 'limit' (optional, default 30). Off by default; returns " +
                "nothing until the user turns Recall on. $0, local, never leaves the device.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Words/phrase to match in title + visible text." },
                    "when":  { "type": "string", "description": "Coarse time filter: today | yesterday | this week | this month." },
                    "limit": { "type": "number", "description": "Max rows to return (default 30)." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = RecallToolHelpers.ReadString(input, "query");
        string? when = RecallToolHelpers.ReadString(input, "when");
        int limit = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("limit", out var l) &&
                    l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out int li) && li > 0 ? li : 30;

        DateTime? since = RecallWhen.ResolveSinceUtc(when, DateTimeOffset.Now);
        IReadOnlyList<RecallEventRecord> entries = await _store.SearchAsync(query, since, limit, ct).ConfigureAwait(false);
        DateTime now = DateTime.UtcNow;

        var root = new JsonObject
        {
            ["items"] = RecallView.Items(entries, query, now),
            ["buckets"] = RecallView.Buckets(entries, query, now),
            ["text"] = BuildSpokenSummary(entries, query, when),
            ["fts"] = _store.FullTextSearchEnabled,
        };
        return ToolResult.Ok(toolUseId, root.ToJsonString());
    }

    private static string BuildSpokenSummary(IReadOnlyList<RecallEventRecord> entries, string? query, string? when)
    {
        if (entries.Count == 0)
        {
            string q = string.IsNullOrWhiteSpace(query) ? "" : $" about \"{query.Trim()}\"";
            string w = string.IsNullOrWhiteSpace(when) ? "" : $" {when.Trim()}";
            return $"I couldn't find anything you had on screen{q}{w}. (Recall only has what was captured while it was on.)";
        }
        var top = entries.Take(3).Select(e => RecallView.AppLabel(e.Process) + (string.IsNullOrWhiteSpace(e.Title) ? "" : $" — {Short(e.Title)}"));
        return $"{entries.Count} recent {(entries.Count == 1 ? "moment" : "moments")}: " + string.Join("; ", top);
    }

    private static string Short(string s) => s.Length <= 50 ? s : s[..50] + "…";
}

/// <summary>
/// The <c>recall_pause</c> tool: pauses (or resumes) recall capture. Use for "pause recall", "stop recording my
/// screen", "turn recall back on". Flips the OFF-BY-DEFAULT master switch and starts/stops the capture service
/// immediately; local setting only, so no confirm — the user asking IS the authorization. <c>MutatesState=true</c>.
/// </summary>
public sealed class RecallPauseTool : ITool
{
    public const string ToolName = "recall_pause";
    private readonly Action<bool> _setEnabled;
    private readonly Func<bool> _isEnabled;

    public RecallPauseTool(Action<bool> setEnabled, Func<bool> isEnabled)
    {
        ArgumentNullException.ThrowIfNull(setEnabled);
        ArgumentNullException.ThrowIfNull(isEnabled);
        _setEnabled = setEnabled;
        _isEnabled = isEnabled;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Pause or resume Recall capture (the local screen-text history). Use for \"pause recall\", " +
                "\"stop recording my screen\" (pause) or \"turn recall back on\", \"resume recall\" (resume). " +
                "Args: 'enable' (optional bool — false/omitted = pause, true = resume). Takes effect immediately.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "enable": { "type": "boolean", "description": "true = resume capture; false or omitted = pause." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        bool enable = RecallToolHelpers.ReadBool(input, "enable") ?? false; // default = pause
        bool was = _isEnabled();
        _setEnabled(enable);
        string msg = enable
            ? (was ? "Recall is already on." : "Recall resumed — I'll keep a local text history of what's on screen again.")
            : (was ? "Recall paused — I've stopped recording your screen text." : "Recall is already paused.");
        return Task.FromResult(ToolResult.Ok(toolUseId, msg));
    }
}

/// <summary>
/// The <c>recall_purge</c> tool: permanently deletes the ENTIRE local recall timeline. Use for "delete my
/// recall history", "forget everything you've seen on my screen". The user asking IS the authorization; local
/// data only, so no confirm; persists a deletion, so <c>MutatesState=true</c>.
/// </summary>
public sealed class RecallPurgeTool : ITool
{
    public const string ToolName = "recall_purge";
    private readonly RecallStore _store;

    public RecallPurgeTool(RecallStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Permanently delete the user's entire Recall timeline (everything captured about what was on " +
                "screen) on this PC. Use for \"delete my recall history\", \"forget everything you've seen on my " +
                "screen\", \"wipe recall\". No args. Cannot be undone.",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        int removed = await _store.PurgeAllAsync(ct).ConfigureAwait(false);
        return ToolResult.Ok(toolUseId, removed == 0
            ? "Your recall timeline was already empty."
            : $"Deleted your entire recall timeline ({removed} {(removed == 1 ? "moment" : "moments")}).");
    }
}
