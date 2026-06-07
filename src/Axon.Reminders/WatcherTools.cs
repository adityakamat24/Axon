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

    /// <summary>Validates + persists a watcher; returns the spoken outcome (or the plain-language refusal).</summary>
    public async Task<string> SetAsync(
        string kind, string? path, string? pattern, string? process, int? percent, string? react,
        CancellationToken ct = default)
    {
        kind = (kind ?? "").Trim().ToLowerInvariant();
        string arg1, arg2 = "", describe;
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

            default:
                return $"I don't know how to watch for '{kind}'. I can watch for: a file appearing in a folder, " +
                       "an app starting or closing, or the battery dropping below a level.";
        }

        string reactNorm = (react ?? "").Trim();
        if (reactNorm.Length > MaxTextChars) reactNorm = reactNorm[..MaxTextChars];

        var record = new WatcherRecord(
            Guid.NewGuid().ToString("N"), kind, arg1, arg2, describe, reactNorm,
            Fired: false, CreatedUtc: DateTime.UtcNow);
        await _store.AddAsync(record, ct).ConfigureAwait(false);
        await AuditAsync("watcher.set",
            JsonSerializer.Serialize(new { kind, arg1, arg2, react = reactNorm }), "stored", ct).ConfigureAwait(false);

        return reactNorm.Length > 0
            ? $"Watching for {describe} — when it happens I'll {reactNorm}."
            : $"Watching for {describe} — I'll let you know the moment it happens.";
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

    public SetWatcherTool(WatcherManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Watch for a LOCAL event and react the moment it happens — \"tell me when a PDF lands in " +
                "Downloads\", \"let me know when OBS closes\", \"warn me when my battery drops under 20%\". " +
                "Kinds: 'file_appears' (give 'path', optional 'pattern' like *.pdf), 'process_starts'/" +
                "'process_stops' (give 'process', e.g. obs64 or chrome), 'battery_below' (give 'percent'). " +
                "Checks run locally every few seconds; each watcher fires ONCE then retires. Optional 'react': " +
                "an instruction Axon EXECUTES on trigger (a full normal turn — open the file, search, show a " +
                "board); without it Axon just announces the event. The trigger detail is appended to the react " +
                "instruction, so phrase it naturally (\"open the new file and tell me what it is\").",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "kind": { "type": "string", "enum": ["file_appears", "process_starts", "process_stops", "battery_below"], "description": "What kind of local event to watch for." },
                    "path": { "type": "string", "description": "file_appears: the folder to watch (e.g. C:\\Users\\me\\Downloads)." },
                    "pattern": { "type": "string", "description": "file_appears (optional): a filename pattern like *.pdf. Omit for any file." },
                    "process": { "type": "string", "description": "process_starts/stops: the process name (obs64, chrome, Spotify…)." },
                    "percent": { "type": "integer", "description": "battery_below: the threshold percent (1-99)." },
                    "react": { "type": "string", "description": "Optional: what Axon should DO when it fires, as a self-contained instruction. Omit to just be told." }
                  },
                  "required": ["kind"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false));
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? kind = Read(input, "kind");
        if (string.IsNullOrWhiteSpace(kind))
            return ToolResult.Error(toolUseId, "set_watcher requires 'kind'.");

        int? percent = null;
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty("percent", out JsonElement pv))
        {
            if (pv.ValueKind == JsonValueKind.Number && pv.TryGetInt32(out int pi)) percent = pi;
            else if (pv.ValueKind == JsonValueKind.String && int.TryParse(pv.GetString(), out int ps)) percent = ps;
        }

        try
        {
            string outcome = await _manager.SetAsync(
                kind!, Read(input, "path"), Read(input, "pattern"), Read(input, "process"), percent,
                Read(input, "react"), ct).ConfigureAwait(false);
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
            $"{i + 1}. {w.Describe}{(w.React.Length > 0 ? $" → then: {w.React}" : "")}"));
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
                TouchesUntrustedContent: false));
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
    public static IEnumerable<ITool> CreateAll(WatcherManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        yield return new SetWatcherTool(manager);
        yield return new ListWatchersTool(manager);
        yield return new CancelWatcherTool(manager);
    }
}
