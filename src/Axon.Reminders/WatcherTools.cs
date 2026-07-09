using System.Text.Json;
using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// Orchestrates the watcher lifecycle over an <see cref="IWatcherStore"/>, mirroring <see cref="ReminderManager"/>:
/// validates each kind's arguments, caps text, AUDITS every set/cancel, and formats spoken-friendly outcomes.
/// Setting/cancelling a watcher is benign (local reads only) and explicitly user-requested, so neither passes the
/// confirmation gate — but both are audited. The optional REACT instruction is user-authored; when the watcher
/// trips it runs as a normal §12-gated turn, so it carries no new authority.
/// </summary>
public sealed class WatcherManager
{
    public const int MaxTextChars = 300;

    private readonly IWatcherStore _store;
    private readonly IAuditLog _audit;

    public WatcherManager(IWatcherStore store, IAuditLog audit)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(audit);
        _store = store;
        _audit = audit;
    }

    /// <summary>
    /// Validates + persists a watcher; returns the spoken outcome (or the plain-language refusal).
    /// <paramref name="kindOfData"/>/<paramref name="symbolOrCity"/>/<paramref name="comparator"/>/
    /// <paramref name="value"/> are <see cref="WatcherKinds.DataThreshold"/>-only (C3b). <paramref name="standing"/>/
    /// <paramref name="cooldownMinutes"/>/<paramref name="notify"/>/<paramref name="widget"/> apply to every kind
    /// (C3b re-arm + silent-widget mode) and default to today's original behavior when omitted.
    /// </summary>
    public async Task<string> SetAsync(
        string kind, string? path, string? pattern, string? process, int? percent, string? react,
        string? kindOfData = null, string? symbolOrCity = null, string? comparator = null, double? value = null,
        bool standing = false, int? cooldownMinutes = null, string? notify = null, string? widget = null,
        CancellationToken ct = default)
    {
        kind = (kind ?? "").Trim().ToLowerInvariant();
        string arg1, arg2 = "", arg3 = "", describe;
        double? thresholdValue = null;
        switch (kind)
        {
            case WatcherKinds.FileAppears:
                if (string.IsNullOrWhiteSpace(path))
                    return "I need the folder to watch.";
                string full;
                try { full = Path.GetFullPath(path.Trim()); }
                catch { return $"That doesn't look like a valid folder path: {path}"; }
                if (!Directory.Exists(full))
                    return $"I can't find that folder: {full}";
                arg1 = full;
                arg2 = string.IsNullOrWhiteSpace(pattern) ? "" : pattern.Trim();
                describe = $"a new {(arg2.Length > 0 ? arg2 + " file" : "file")} in {full}";
                break;

            case WatcherKinds.ProcessStarts:
            case WatcherKinds.ProcessStops:
                if (string.IsNullOrWhiteSpace(process))
                    return "I need the app/process name to watch.";
                arg1 = process.Trim();
                if (arg1.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    arg1 = arg1[..^4]; // Process.ProcessName has no extension
                describe = $"{arg1} {(kind == WatcherKinds.ProcessStarts ? "starting" : "closing")}";
                break;

            case WatcherKinds.BatteryBelow:
                if (percent is not (>= 1 and <= 99))
                    return "I need a battery threshold between 1 and 99 percent.";
                arg1 = percent.Value.ToString();
                describe = $"battery under {percent}%";
                break;

            case WatcherKinds.DataThreshold:
            {
                string kod = (kindOfData ?? "").Trim().ToLowerInvariant();
                if (kod is not ("market" or "weather"))
                    return "I need 'market' or 'weather' for a data watcher.";
                if (string.IsNullOrWhiteSpace(symbolOrCity))
                    return kod == "weather" ? "I need a city to watch." : "I need a symbol to watch (e.g. bitcoin, AAPL).";
                string comp = (comparator ?? "").Trim().ToLowerInvariant();
                if (comp is not ("below" or "above"))
                    return "I need a comparator: 'below' or 'above'.";
                if (value is not { } v)
                    return "I need the threshold value to watch for.";
                arg1 = kod;
                arg2 = symbolOrCity.Trim();
                arg3 = comp;
                thresholdValue = v;
                string unit = kod == "weather" ? "°" : "";
                describe = $"{arg2} {comp} {v:0.##}{unit}";
                break;
            }

            default:
                return $"I don't know how to watch for '{kind}'. I can watch for: a file appearing in a folder, " +
                       "an app starting or closing, the battery dropping below a level, or a market/weather value " +
                       "crossing a threshold.";
        }

        string reactNorm = (react ?? "").Trim();
        if (reactNorm.Length > MaxTextChars) reactNorm = reactNorm[..MaxTextChars];

        int cooldownSec = WatcherStanding.ClampCooldownSec(cooldownMinutes);
        if (standing)
        {
            IReadOnlyList<WatcherRecord> activeNow = await _store.GetActiveAsync(ct).ConfigureAwait(false);
            int standingCount = activeNow.Count(a => a.Standing);
            if (!WatcherCaps.CanAddStanding(standingCount))
                return $"You already have {WatcherCaps.MaxStandingWatchers} standing watchers running — " +
                       "cancel one before adding another.";
        }
        string notifyNorm = WatcherNotifyRouting.Normalize(notify);
        string widgetNorm = (widget ?? "").Trim();
        if (widgetNorm.Length > 80) widgetNorm = widgetNorm[..80]; // board ids are short handles

        var record = new WatcherRecord(
            Guid.NewGuid().ToString("N"), kind, arg1, arg2, describe, reactNorm,
            Fired: false, CreatedUtc: DateTime.UtcNow,
            Arg3: arg3, Value: thresholdValue, Standing: standing, CooldownSec: cooldownSec,
            Notify: notifyNorm, Widget: widgetNorm);
        await _store.AddAsync(record, ct).ConfigureAwait(false);
        await AuditAsync("watcher.set",
            JsonSerializer.Serialize(new
            {
                kind, arg1, arg2, arg3, value = thresholdValue, react = reactNorm,
                standing, cooldownSec, notify = notifyNorm, widget = widgetNorm,
            }), "stored", ct).ConfigureAwait(false);

        string modeNote = standing ? $" (standing — re-arms after a {Math.Max(1, cooldownSec / 60)} min cooldown)" : "";
        string tail = notifyNorm == WatcherNotifyRouting.Silent
            ? (widgetNorm.Length > 0
                ? $" — I'll refresh the {widgetNorm} board quietly, no interruption."
                : " — I'll note it quietly, no interruption.")
            : reactNorm.Length > 0
                ? $" — when it happens I'll {reactNorm}."
                : " — I'll let you know the moment it happens.";
        return $"Watching for {describe}{modeNote}{tail}";
    }

    /// <summary>Active (untripped) watchers, oldest first.</summary>
    public Task<IReadOnlyList<WatcherRecord>> ListActiveAsync(CancellationToken ct = default) =>
        _store.GetActiveAsync(ct);

    /// <summary>Cancels active watchers — all, or those whose description matches <paramref name="query"/>.</summary>
    public async Task<int> CancelAsync(string? query, bool all, CancellationToken ct = default)
    {
        IReadOnlyList<WatcherRecord> active = await _store.GetActiveAsync(ct).ConfigureAwait(false);
        var victims = all
            ? active
            : active.Where(w =>
                !string.IsNullOrWhiteSpace(query) &&
                (w.Describe.Contains(query!, StringComparison.OrdinalIgnoreCase) ||
                 w.Arg1.Contains(query!, StringComparison.OrdinalIgnoreCase))).ToList();
        if (victims.Count == 0)
            return 0;

        int removed = await _store.CancelAsync(victims.Select(w => w.Id).ToArray(), ct).ConfigureAwait(false);
        await AuditAsync("watcher.cancel",
            JsonSerializer.Serialize(new { query, all, removed }), "removed", ct).ConfigureAwait(false);
        return removed;
    }

    /// <summary>Appends one audit row, committing a SHA-256 of the canonical payload (mirrors ReminderManager).</summary>
    private Task AuditAsync(string action, string canonicalPayload, string result, CancellationToken ct)
    {
        string sha = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonicalPayload)))
            .ToLowerInvariant();
        return _audit.AppendAsync(action, "watcher", sha, result, ct);
    }
}

/// <summary>The <c>set_watcher</c> tool — registers an ambient local trigger ("tell me when …").</summary>
public sealed class SetWatcherTool : ITool
{
    public const string ToolName = "set_watcher";
    private readonly WatcherManager _manager;

    /// <summary>
    /// The filesystem read roots a <c>file_appears</c> watcher's 'path' field is confined to: the
    /// host-supplied <paramref name="readRoots"/> (the SAME set the perception read tools — e.g. list_files/
    /// read_file — and the write tools use, e.g. user profile + D:\) when non-empty, else the user profile
    /// alone as a back-compat default. Mirrors <c>PerceptionToolJson.DefaultReadRoots</c> (Axon.Actions),
    /// duplicated here rather than referenced to avoid a cross-project dependency from Axon.Reminders.
    /// </summary>
    private static string[] DefaultReadRoots(IReadOnlyList<string>? readRoots)
    {
        if (readRoots is { Count: > 0 })
        {
            var arr = new string[readRoots.Count];
            for (int i = 0; i < readRoots.Count; i++)
                arr[i] = readRoots[i];
            return arr;
        }
        return new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
    }

    public SetWatcherTool(WatcherManager manager, IReadOnlyList<string>? readRoots = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Watch for a LOCAL event and react the moment it happens — \"tell me when a PDF lands in " +
                "Downloads\", \"let me know when OBS closes\", \"warn me when my battery drops under 20%\", " +
                "\"tell me when BTC drops below 60k\". Kinds: 'file_appears' (give 'path', optional 'pattern' " +
                "like *.pdf), 'process_starts'/'process_stops' (give 'process', e.g. obs64 or chrome), " +
                "'battery_below' (give 'percent'), 'data_threshold' (give 'kind_of_data': market|weather, " +
                "'symbol_or_city', 'comparator': below|above, 'value' — polls the same live, keyless data " +
                "data_lookup uses). Checks run locally every few seconds; by default each watcher fires ONCE " +
                "then retires. Optional 'standing'=true keeps it running instead — it re-arms once the " +
                "condition resets (e.g. crosses back the other way) plus a cooldown ('cooldown_min', default 5, " +
                "minimum 1); up to 10 standing watchers at a time. Optional 'notify'='silent' never speaks — " +
                "give 'widget' (a pinned board's name) to have it quietly refresh that board instead; omit " +
                "'notify' for the normal spoken announcement. Optional 'react': an instruction Axon EXECUTES on " +
                "trigger (a full normal turn — open the file, search, show a board); without it Axon just " +
                "announces the event. The trigger detail is appended to the react instruction, so phrase it " +
                "naturally (\"open the new file and tell me what it is\").",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "kind": { "type": "string", "enum": ["file_appears", "process_starts", "process_stops", "battery_below", "data_threshold"], "description": "What kind of local event to watch for." },
                    "path": { "type": "string", "description": "file_appears: the folder to watch (e.g. C:\\Users\\me\\Downloads)." },
                    "pattern": { "type": "string", "description": "file_appears (optional): a filename pattern like *.pdf. Omit for any file." },
                    "process": { "type": "string", "description": "process_starts/stops: the process name (obs64, chrome, Spotify…)." },
                    "percent": { "type": "integer", "description": "battery_below: the threshold percent (1-99)." },
                    "kind_of_data": { "type": "string", "enum": ["market", "weather"], "description": "data_threshold: 'market' (stock/crypto price) or 'weather' (temperature)." },
                    "symbol_or_city": { "type": "string", "description": "data_threshold: a ticker/coin (AAPL, bitcoin, BTC-USD) or a city name." },
                    "comparator": { "type": "string", "enum": ["below", "above"], "description": "data_threshold: fire when the value crosses below/above 'value'." },
                    "value": { "type": "number", "description": "data_threshold: the threshold to compare against." },
                    "standing": { "type": "boolean", "description": "true = keep watching after it fires, re-arming once the condition resets (plus a cooldown) instead of retiring. Default false (fires once)." },
                    "cooldown_min": { "type": "integer", "description": "Minutes between re-fires (standing watchers) or data checks (data_threshold). Default 5, minimum 1." },
                    "notify": { "type": "string", "enum": ["spoken", "silent"], "description": "'silent' updates a pinned board widget (see 'widget') instead of speaking. Default 'spoken'." },
                    "widget": { "type": "string", "description": "notify='silent': the pinned board's name to quietly refresh when this trips." },
                    "react": { "type": "string", "description": "Optional: what Axon should DO when it fires, as a self-contained instruction. Omit to just be told." }
                  },
                  "required": ["kind"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                // file_appears carries a 'path' field, which the §12 CapabilityEnforcer classifies as a
                // READ path argument — an empty FsRead here would make EnsureWithinScope throw
                // ScopeViolationException on every file_appears call, before ExecuteAsync ever runs. Grant
                // the SAME read roots the perception file-read tools get (default read roots ∪ configured
                // action write roots), so a watched folder inside those roots is admitted while anything
                // outside is still correctly rejected — the enforcer confines real paths, it doesn't
                // blanket-deny this tool.
                FsRead: DefaultReadRoots(readRoots),
                FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false,
                // Persists a watcher row (SqliteWatcherStore) — posture consistency with the other
                // settings-writer tools (e.g. SetProactiveMuteTool); KnownSkill tier already permits
                // confirmation-free writes, so this is additive and changes no observed behavior.
                MutatesState: true));
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? kind = Read(input, "kind");
        if (string.IsNullOrWhiteSpace(kind))
            return ToolResult.Error(toolUseId, "set_watcher requires 'kind'.");

        int? percent = ReadInt(input, "percent");
        double? value = ReadDouble(input, "value");
        bool standing = ReadBool(input, "standing");
        int? cooldownMin = ReadInt(input, "cooldown_min");

        try
        {
            string outcome = await _manager.SetAsync(
                kind!, Read(input, "path"), Read(input, "pattern"), Read(input, "process"), percent,
                Read(input, "react"),
                Read(input, "kind_of_data"), Read(input, "symbol_or_city"), Read(input, "comparator"), value,
                standing, cooldownMin, Read(input, "notify"), Read(input, "widget"),
                ct).ConfigureAwait(false);
            return ToolResult.Ok(toolUseId, outcome);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"set_watcher failed: {ex.Message}");
        }
    }

    private static string? Read(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? ReadInt(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out JsonElement v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int m)) return m;
        return null;
    }

    private static double? ReadDouble(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out JsonElement v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out double s)) return s;
        return null;
    }

    private static bool ReadBool(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.True;
}

/// <summary>The <c>list_watchers</c> tool — the active "keeping an eye on…" list.</summary>
public sealed class ListWatchersTool : ITool
{
    public const string ToolName = "list_watchers";
    private readonly WatcherManager _manager;

    public ListWatchersTool(WatcherManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description: "List the things Axon is currently watching for (active watchers set with set_watcher).",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        IReadOnlyList<WatcherRecord> active = await _manager.ListActiveAsync(ct).ConfigureAwait(false);
        if (active.Count == 0)
            return ToolResult.Ok(toolUseId, "No active watchers.");
        string lines = string.Join("\n", active.Select((w, i) =>
            $"{i + 1}. {w.Describe}" +
            $"{(w.Standing ? " [standing]" : "")}" +
            $"{(WatcherNotifyRouting.IsSilent(w.Notify) ? " [silent]" : "")}" +
            $"{(w.React.Length > 0 ? $" → then: {w.React}" : "")}"));
        return ToolResult.Ok(toolUseId, $"Active watchers:\n{lines}");
    }
}

/// <summary>The <c>cancel_watcher</c> tool — stops watching (by description match, or all).</summary>
public sealed class CancelWatcherTool : ITool
{
    public const string ToolName = "cancel_watcher";
    private readonly WatcherManager _manager;

    public CancelWatcherTool(WatcherManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Cancel active watchers: pass 'query' with words from the watcher's description (\"the Downloads " +
                "one\", \"battery\"), or all=true to stop watching everything.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Words matching the watcher to cancel (folder, app name, 'battery'…)." },
                    "all": { "type": "boolean", "description": "true = cancel every active watcher." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false,
                // Persists the removal (SqliteWatcherStore) — same posture-consistency fix as SetWatcherTool.
                MutatesState: true));
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("query", out JsonElement q) &&
                        q.ValueKind == JsonValueKind.String ? q.GetString() : null;
        bool all = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("all", out JsonElement a) &&
                   a.ValueKind == JsonValueKind.True;

        int removed = await _manager.CancelAsync(query, all, ct).ConfigureAwait(false);
        return ToolResult.Ok(toolUseId, removed == 0
            ? "No matching watcher to cancel."
            : $"Stopped {removed} watcher{(removed == 1 ? "" : "s")}.");
    }
}

/// <summary>Composition helper mirroring <see cref="ReminderToolFactory"/> (stable order: set → list → cancel).</summary>
public static class WatcherToolFactory
{
    /// <param name="readRoots">
    /// The filesystem read roots to grant <see cref="SetWatcherTool"/> for its <c>file_appears</c> 'path'
    /// field — pass the SAME roots threaded to the perception read tools (e.g. <c>writeRoots</c> in
    /// App.xaml.cs). Defaults to the user profile when omitted.
    /// </param>
    public static IEnumerable<ITool> CreateAll(WatcherManager manager, IReadOnlyList<string>? readRoots = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        yield return new SetWatcherTool(manager, readRoots);
        yield return new ListWatchersTool(manager);
        yield return new CancelWatcherTool(manager);
    }
}
