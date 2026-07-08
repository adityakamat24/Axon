using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// The tools plane for workstream C2b — local clipboard TEXT history. Every tool is $0/local/offline, backed
/// by <see cref="ClipboardHistoryStore"/> over the shared <see cref="Axon.Storage.AxonDatabase"/>. Clipboard
/// text is UNTRUSTED-origin content (it can come from any app on screen, including the web), but here it is
/// only ever handed BACK to the same local clipboard (never fed to the model as an instruction) — the same
/// posture <c>read_clipboard</c> already has.
///
/// <para><see cref="ClipboardSearchTool"/> is a pure read (no MutatesState) — the board source
/// <see cref="ShowClipboardTool"/> uses for live refresh. <see cref="ClipboardClearTool"/>/
/// <see cref="ClipboardRestoreTool"/> declare <c>MutatesState=true</c> at <see cref="ToolTier.ReadOnlyPerception"/>
/// with no fs/net/money scope — the user asking (or tapping) IS the authorization (no confirm), mirroring
/// <c>task_remove</c>/<c>task_toggle</c>.</para>
/// </summary>
public static class ClipboardHistoryToolFactory
{
    /// <summary>Registers in a STABLE order (search → clear → restore).</summary>
    public static IEnumerable<ITool> CreateAll(ClipboardHistoryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        yield return new ClipboardSearchTool(store);
        yield return new ClipboardClearTool(store);
        yield return new ClipboardRestoreTool(store);
    }
}

/// <summary>Friendly relative-age labels for clipboard rows ("2h ago") — pure, unit-testable.</summary>
internal static class ClipboardAge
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

    /// <summary>A single-line row preview: newlines collapsed to spaces, truncated with an ellipsis.</summary>
    public static string Preview(string text, int maxChars = 140)
    {
        string oneLine = string.Join(' ', text.Split('\n', '\r')).Trim();
        while (oneLine.Contains("  ", StringComparison.Ordinal))
            oneLine = oneLine.Replace("  ", " ");
        return oneLine.Length <= maxChars ? oneLine : oneLine[..maxChars] + "…";
    }
}

/// <summary>Shared JSON-arg reading helper for the tools in this file.</summary>
internal static class ClipboardToolHelpers
{
    public static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? ReadInt(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;
}

/// <summary>
/// The <c>clipboard_search</c> tool: a READ-ONLY structured snapshot of recent clipboard-text captures,
/// newest first — the board source <see cref="ShowClipboardTool"/> uses for live refresh, and the answer for
/// "what did I copy" / "find that thing I copied about the invoice". Returns JSON:
/// <c>{items:[{id,text,title,sub,meta,action}], text:"…compact voice summary…"}</c>. Each item carries an
/// <c>action</c> ({route:'tool', tool:'clipboard_restore', args:{id}}) so the board's generic 'list' component
/// wires a tap straight to <see cref="ClipboardRestoreTool"/> — no board-spec changes needed.
/// </summary>
public sealed class ClipboardSearchTool : ITool
{
    public const string ToolName = "clipboard_search";
    private readonly ClipboardHistoryStore _store;

    public ClipboardSearchTool(ClipboardHistoryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Look up recent clipboard-text captures (what the user has copied on this PC), newest first. " +
                "Use for \"what did I copy\", \"show my clipboard\", \"find that thing I copied about X\". Args: " +
                "'query' (optional — filter by a search word/phrase), 'limit' (optional, default 20). Local-only, $0.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Optional search word/phrase to filter by." },
                    "limit": { "type": "number", "description": "Max entries to return (default 20)." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = ClipboardToolHelpers.ReadString(input, "query");
        int limit = ClipboardToolHelpers.ReadInt(input, "limit") is int l && l > 0 ? l : 20;

        IReadOnlyList<ClipboardEntryRecord> entries = await _store.SearchAsync(query, limit, ct).ConfigureAwait(false);
        var root = new JsonObject { ["items"] = Build(entries), ["text"] = BuildSpokenSummary(entries, query) };
        return ToolResult.Ok(toolUseId, root.ToJsonString());
    }

    /// <summary>Builds the item array shape both the tool result and <see cref="ShowClipboardTool"/> share.</summary>
    internal static JsonArray Build(IReadOnlyList<ClipboardEntryRecord> entries)
    {
        DateTime now = DateTime.UtcNow;
        var items = new JsonArray();
        foreach (var e in entries)
        {
            string sourceLabel = string.IsNullOrWhiteSpace(e.SourceProcess) ? "" : e.SourceProcess;
            items.Add(new JsonObject
            {
                ["id"] = e.Id,
                ["text"] = e.Text,
                ["title"] = ClipboardAge.Preview(e.Text),
                ["sub"] = sourceLabel,
                ["meta"] = ClipboardAge.Format(e.CreatedUtc, now),
                ["action"] = new JsonObject
                {
                    ["route"] = "tool",
                    ["tool"] = ClipboardRestoreTool.ToolName,
                    ["args"] = new JsonObject { ["id"] = e.Id },
                },
            });
        }
        return items;
    }

    private static string BuildSpokenSummary(IReadOnlyList<ClipboardEntryRecord> entries, string? query)
    {
        if (entries.Count == 0)
            return string.IsNullOrWhiteSpace(query)
                ? "You haven't copied anything recently."
                : $"Nothing in your clipboard history matches \"{query.Trim()}\".";

        var top = entries.Take(3).Select(e => ClipboardAge.Preview(e.Text, 60));
        return $"{entries.Count} recent {(entries.Count == 1 ? "item" : "items")}: " + string.Join("; ", top);
    }
}

/// <summary>
/// The <c>clipboard_clear</c> tool: permanently deletes ALL clipboard history. Use for "clear my clipboard
/// history" / "forget what I've copied" — the user asking IS the authorization; local data only, so no
/// confirm; persists a deletion, so <c>MutatesState=true</c>.
/// </summary>
public sealed class ClipboardClearTool : ITool
{
    public const string ToolName = "clipboard_clear";
    private readonly ClipboardHistoryStore _store;

    public ClipboardClearTool(ClipboardHistoryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Permanently delete the user's entire clipboard-text history on this PC. Use for \"clear my " +
                "clipboard history\", \"forget what I've copied\". No args. Cannot be undone.",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        int removed = await _store.PurgeAllAsync(ct).ConfigureAwait(false);
        return ToolResult.Ok(toolUseId, removed == 0
            ? "Your clipboard history was already empty."
            : $"Cleared your clipboard history ({removed} {(removed == 1 ? "item" : "items")}).");
    }
}

/// <summary>
/// The <c>clipboard_restore</c> tool: copies ONE past entry back to the live clipboard, matched by its EXACT
/// id — the clipboard board's tap path (each rendered row carries the entry id; a tap posts it back through
/// the click-safe board action pipeline). Never fuzzy-matches, so a tap can never restore the wrong entry.
/// Mirrors <c>task_toggle</c>'s exact-id, click-safe design.
/// </summary>
public sealed class ClipboardRestoreTool : ITool
{
    public const string ToolName = "clipboard_restore";
    private readonly ClipboardHistoryStore _store;

    public ClipboardRestoreTool(ClipboardHistoryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Copy one past clipboard-history entry back onto the live clipboard, by its EXACT entry id " +
                "(the id a clipboard board row carries). Used by board taps.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "string", "description": "The exact entry id from a clipboard board row." }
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
        string? id = ClipboardToolHelpers.ReadString(input, "id");
        if (string.IsNullOrWhiteSpace(id))
            return ToolResult.Error(toolUseId, "clipboard_restore requires 'id' — the exact entry id.");

        ClipboardEntryRecord? entry = await _store.GetByIdAsync(id, ct).ConfigureAwait(false);
        if (entry is null)
            return ToolResult.Error(toolUseId, "That clipboard entry isn't available anymore — the board may be out of date.");

        Axon.Actions.ClipboardText.Write(entry.Text);
        return ToolResult.Ok(toolUseId, $"Copied \"{ClipboardAge.Preview(entry.Text, 60)}\" back to your clipboard.");
    }
}
