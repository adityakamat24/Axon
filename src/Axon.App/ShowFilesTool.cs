using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Perception;

namespace Axon;

/// <summary>
/// The <c>show_files</c> tool (workstream C2d) — a board over the EXISTING file-search tooling
/// (<see cref="PerceptionReads.SearchFiles"/>, the same read confined to the same allowed folders as the
/// registered <c>search_files</c> tool): a live-looking, ops-theme list of files whose name matches a
/// query — name, containing folder, and how long ago each was modified.
///
/// <para><b>Why this board is STATIC (no declared <c>sources</c>/<c>refresh</c>), unlike the sibling recipe
/// boards.</b> A filesystem search is a point-in-time snapshot, not a ticking feed like a stock price — and
/// <see cref="PerceptionReads.FileEntry"/>'s raw field names (<c>name</c>/<c>fullPath</c>/<c>modifiedUtc</c>)
/// are not board-display-ready the way <c>data_lookup</c>'s market/weather shape already is. Baking ONE
/// server-side transform (folder derived from the path, age formatted as "3h ago") into the board's seeded
/// <c>data</c> gives an honest, exactly-once-computed row shape; a live re-run of <c>search_files</c> would
/// hand back the untransformed raw fields instead, silently breaking the very "name, folder, modified age"
/// row it was asked to keep showing. Re-asking ("find my &lt;query&gt; files") is the refresh.</para>
///
/// <para><b>Row-tap wiring (never weaken a gate).</b> Opening a file OR its containing folder goes through
/// <c>launch_app</c>, which is SystemCall-tier and CONFIRM-GATED for anything but a bare app name (a folder
/// path always trips the path/args checks in <c>LaunchAppTool.NeedsConfirmation</c> — see ActionTools.cs).
/// <c>launch_app</c> can therefore never be <see cref="BoardHost.IsToolClickSafe"/> (that bar only admits
/// ReadOnlyPerception/AppApi-tier, non-confirming, non-dangerous tools), so there is no existing click-safe
/// open/reveal tool to route a silent one-tap folder-open through. Each row's action is instead
/// <c>route:"message"</c> — the SAME click-safe route <c>NewsBoard</c> uses for a clickable headline — which
/// asks Axon (in chat) to open the folder. That still lets a tap open Explorer in one more step, without ever
/// bypassing <c>launch_app</c>'s confirmation gate.</para>
/// </summary>
public sealed class ShowFilesTool : ITool
{
    public const string ToolName = "show_files";

    /// <summary>Rows shown before the list caps to a "+N MORE" overflow chip (requirement 3).</summary>
    private const int MaxDisplayRows = 15;

    private readonly PerceptionReads _reads;
    private readonly IReadOnlyList<string> _roots;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    /// <param name="reads">The shared perception-reads instance (same one <c>search_files</c>/<c>list_files</c> use).</param>
    /// <param name="readRoots">
    /// The SAME filesystem roots the registered file tools are confined to (§12 <see cref="CapabilityScope.FsRead"/>).
    /// The first root is the default search root. Falls back to the user profile when empty/null.
    /// </param>
    public ShowFilesTool(
        PerceptionReads reads, IReadOnlyList<string>? readRoots,
        Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        _reads = reads ?? throw new ArgumentNullException(nameof(reads));
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _boardHost = boardHost;
        _roots = (readRoots is { Count: > 0 })
            ? readRoots
            : new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show a board of files matching a name — e.g. \"find my resume files\", \"show files named " +
                "invoice\". Recursively searches your allowed folders (case-insensitive substring match) and " +
                "lists each match's name, folder, and how long ago it was modified. Tap a result to ask Axon to " +
                "open its folder. $0, local. A point-in-time snapshot (re-ask to refresh, it does not auto-update). " +
                "Args: 'query' (required, e.g. 'resume', 'invoice', 'Q3 report').",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Substring to match against file names (case-insensitive), e.g. 'resume', 'invoice'." }
                  },
                  "required": ["query"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly(touchesUntrustedContent: false, fsRead: _roots.ToArray()));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = ReadString(input, "query");
        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult(ToolResult.Error(toolUseId, "show_files needs 'query' (e.g. 'resume', 'invoice')."));

        string trimmedQuery = query!.Trim();
        string root = _roots[0];

        FileListing listing;
        try
        {
            listing = _reads.SearchFiles(root, trimmedQuery);
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"show_files failed: {ex.Message}"));
        }

        if (listing.Entries.Count == 0)
            return Task.FromResult(ToolResult.Error(toolUseId, $"No files matching \"{trimmedQuery}\" were found."));

        string specJson = Build(listing, trimmedQuery);
        return ShowViewTool.RenderSpecAsync(
            toolUseId, specJson, "Files — \"" + trimmedQuery + "\"", pinTrimmed: null, _render, _boardHost, ct);
    }

    /// <summary>Builds the static BoardSpec v2 JSON: one "ops list" row per matched file.</summary>
    internal static string Build(FileListing listing, string query)
    {
        var items = new JsonArray();
        foreach (FileEntry e in listing.Entries)
        {
            string folder = SafeFolder(e.FullPath);
            items.Add(new JsonObject
            {
                ["title"] = e.Name,
                ["sub"] = folder,
                ["meta"] = RelativeAge(e.ModifiedUtc),
                ["action"] = new JsonObject
                {
                    ["route"] = "message",
                    ["text"] = $"Open the folder that contains \"{e.Name}\": {folder}",
                },
            });
        }

        string sectionTitle = listing.Truncated
            ? $"Showing {listing.Entries.Count} of {listing.TotalMatched}+ matches"
            : $"{listing.Entries.Count} match" + (listing.Entries.Count == 1 ? "" : "es");

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = "Files — \"" + query + "\"",
            ["mode"] = "board",
            // No "sources"/"refresh" — see the class remarks on why this board is a static snapshot.
            ["data"] = new JsonObject { ["files"] = new JsonObject { ["items"] = items } },
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["t"] = "section",
                    ["title"] = sectionTitle,
                    ["span"] = 12,
                    ["body"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["t"] = "list",
                            ["items"] = "$.files.items",
                            ["max"] = MaxDisplayRows,
                            ["span"] = 12,
                            ["overflowAction"] = new JsonObject
                            {
                                ["route"] = "message",
                                ["text"] = $"Show me more files matching \"{query}\".",
                            },
                        },
                    },
                },
            },
        };
        return spec.ToJsonString();
    }

    private static string SafeFolder(string fullPath)
    {
        try { return Path.GetDirectoryName(fullPath) is { Length: > 0 } dir ? dir : fullPath; }
        catch { return fullPath; }
    }

    /// <summary>Formats a modified timestamp as a short relative age ("just now" / "3m ago" / "2d ago" / "5mo ago").</summary>
    internal static string RelativeAge(DateTime modifiedUtc)
    {
        DateTime m = modifiedUtc.Kind == DateTimeKind.Utc
            ? modifiedUtc
            : DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc);
        TimeSpan span = DateTime.UtcNow - m;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;

        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        if (span.TotalDays < 30) return $"{(int)span.TotalDays}d ago";
        if (span.TotalDays < 365) return $"{(int)(span.TotalDays / 30)}mo ago";
        return $"{(int)(span.TotalDays / 365)}y ago";
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
