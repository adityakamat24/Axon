using System.Globalization;
using System.Text.Json;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// SQLite persistence for EPISODIC memory (the <c>sessions</c> table) — one compact <see cref="SessionDigest"/>
/// per turn, the substrate for "what did we do Tuesday?" and "that site you showed me earlier." Mirrors
/// <see cref="SqliteBoardStore"/>: serialized access, ISO-8601 dates, fire-and-forget writes off the voice path.
/// Lexical recall reuses <see cref="EpisodeDigest.Tokenize"/> (term-overlap scoring). Pruned to the most-recent
/// <see cref="MaxRows"/> so it can't grow without bound. Local-only; gated by EnableEpisodicMemory.
/// </summary>
public sealed class SqliteSessionStore
{
    public const int MaxRows = 2000;
    private readonly AxonDatabase _database;

    public SqliteSessionStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>Persists a turn digest (prunes oldest beyond <see cref="MaxRows"/>). Never throws to the caller's hot path.</summary>
    public void Add(SessionDigest d)
    {
        if (string.IsNullOrWhiteSpace(d.UserText) && string.IsNullOrWhiteSpace(d.ToolsCsv))
            return; // nothing worth remembering
        _database.WithConnection(conn =>
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO sessions (id, ts_utc, user_text, tools_csv, reply_summary, board_title, board_summary, search_terms)
                    VALUES ($id, $ts, $user, $tools, $reply, $bt, $bs, $terms)
                    ON CONFLICT(id) DO NOTHING;
                    """;
                cmd.Parameters.AddWithValue("$id", d.Id);
                cmd.Parameters.AddWithValue("$ts", d.TsUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$user", d.UserText);
                cmd.Parameters.AddWithValue("$tools", d.ToolsCsv);
                cmd.Parameters.AddWithValue("$reply", d.ReplySummary);
                cmd.Parameters.AddWithValue("$bt", d.BoardTitle);
                cmd.Parameters.AddWithValue("$bs", d.BoardSummary);
                cmd.Parameters.AddWithValue("$terms", d.SearchTerms);
                cmd.ExecuteNonQuery();
            }
            using (var prune = conn.CreateCommand())
            {
                // Keep only the newest MaxRows by timestamp.
                prune.CommandText = """
                    DELETE FROM sessions WHERE id IN (
                        SELECT id FROM sessions ORDER BY ts_utc DESC LIMIT -1 OFFSET $keep);
                    """;
                prune.Parameters.AddWithValue("$keep", MaxRows);
                prune.ExecuteNonQuery();
            }
        });
    }

    /// <summary>
    /// Lexical episodic search: rows whose terms overlap the query, optionally inside a [since, until) window,
    /// best-match then newest first. An empty query inside a window = "everything that happened then".
    /// </summary>
    public IReadOnlyList<SessionDigest> Search(string? query, DateTime? sinceUtc, DateTime? untilUtc, int k)
    {
        var queryTerms = EpisodeDigest.Tokenize(query);
        return _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, ts_utc, user_text, tools_csv, reply_summary, board_title, board_summary, search_terms " +
                "FROM sessions WHERE 1=1" +
                (sinceUtc is not null ? " AND ts_utc >= $since" : "") +
                (untilUtc is not null ? " AND ts_utc < $until" : "") +
                " ORDER BY ts_utc DESC;";
            if (sinceUtc is not null)
                cmd.Parameters.AddWithValue("$since", sinceUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            if (untilUtc is not null)
                cmd.Parameters.AddWithValue("$until", untilUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

            var all = new List<SessionDigest>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                    all.Add(Read(reader));

            // Score by term overlap; empty query keeps recency order (the window IS the filter).
            IEnumerable<SessionDigest> ranked = queryTerms.Count == 0
                ? all
                : all.Select(s => (s, score: Score(s.SearchTerms, queryTerms)))
                     .Where(x => x.score > 0)
                     .OrderByDescending(x => x.score)        // stable: ToList preserved the ts DESC order within equal scores
                     .Select(x => x.s);
            return (IReadOnlyList<SessionDigest>)ranked.Take(k).ToList();
        });
    }

    private static int Score(string searchTerms, IReadOnlyList<string> queryTerms)
    {
        var have = new HashSet<string>(searchTerms.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        return queryTerms.Count(have.Contains);
    }

    private static SessionDigest Read(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetString(0),
        DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
        r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7));
}

/// <summary>
/// The <c>recall_episode</c> tool — episodic memory ("what did we do Tuesday?", "that board you showed me
/// earlier"). Searches the local sessions store by topic + time phrase, renders a timeline board, and returns
/// a concise spoken summary. Benign ReadOnlyPerception (no §12 gate).
/// </summary>
public sealed class RecallEpisodeTool : ITool
{
    public const string ToolName = "recall_episode";
    private readonly SqliteSessionStore _store;
    private readonly Action<ViewPayload?> _render;

    public RecallEpisodeTool(SqliteSessionStore store, Action<ViewPayload?> render)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(render);
        _store = store;
        _render = render;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Recall what you and the user did together in the PAST — \"what did we do Tuesday\", \"what were " +
                "we working on earlier\", \"that board/site you showed me yesterday\". 'query' = the topic " +
                "(optional), 'when' = a time phrase like today/yesterday/tuesday/this week/earlier (optional). " +
                "Renders a timeline of those moments and lets you offer to reopen a board with show_board.",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "query":{"type":"string","description":"What it was about (a topic/keyword). Omit to recall by time alone."},
                  "when":{"type":"string","description":"A time phrase: today, yesterday, tuesday, this week, last week, earlier. Omit for any time."}
                }}
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = ReadString(input, "query");
        string? when = ReadString(input, "when");
        var window = EpisodeDigest.WhenWindow(when, DateTime.UtcNow);

        IReadOnlyList<SessionDigest> hits = _store.Search(query, window?.SinceUtc, window?.UntilUtc, k: 25);
        if (hits.Count == 0)
            return Task.FromResult(ToolResult.Ok(toolUseId,
                "Nothing in episodic memory matched that. Tell the user you don't have a record of it."));

        _render(new ViewPayload(EpisodeBoards.Title(query, when), EpisodeBoards.Build(hits)));

        // A compact spoken summary the model can paraphrase, including whether any board is reopenable.
        var lines = hits.Take(5).Select(h =>
            $"{h.TsUtc.ToLocalTime():ddd HH:mm} — \"{h.UserText}\"{(h.BoardTitle.Length > 0 ? $" (showed: {h.BoardTitle})" : "")}");
        bool anyBoard = hits.Any(h => h.BoardTitle.Length > 0);
        return Task.FromResult(ToolResult.Ok(toolUseId,
            $"Put {hits.Count} remembered moment(s) on screen. Summarize the most relevant in one or two sentences" +
            (anyBoard ? " and offer to reopen a board with show_board." : ".") + "\n" + string.Join("\n", lines)));
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>PURE timeline-board builder for episodic recall results.</summary>
internal static class EpisodeBoards
{
    public static string Title(string? query, string? when)
    {
        string q = string.IsNullOrWhiteSpace(query) ? "" : $" · {query!.Trim()}";
        string w = string.IsNullOrWhiteSpace(when) ? "" : $" · {when!.Trim()}";
        return $"Recall{q}{w}";
    }

    public static string Build(IReadOnlyList<SessionDigest> hits)
    {
        var sb = new System.Text.StringBuilder();

        // Summary count strip
        sb.Append($"<p style=\"font-size:12px;color:var(--text-muted);margin:0 0 16px\">{hits.Count} remembered moment(s)</p>");

        // Timeline idiom: rail + dots + 11px mono dates
        sb.Append("<div class=\"ax-timeline\">");
        foreach (var h in hits)
        {
            string when = System.Net.WebUtility.HtmlEncode(h.TsUtc.ToLocalTime().ToString("ddd MMM d · HH:mm"));
            string ask  = System.Net.WebUtility.HtmlEncode(h.UserText);

            sb.Append("<div class=\"ax-tl-item\">");
            sb.Append($"<div class=\"ax-tl-date\">{when}</div>");
            sb.Append($"<p style=\"margin:2px 0 0;font-size:13px;font-weight:600;color:var(--text-primary)\">{ask}</p>");

            if (h.BoardTitle.Length > 0)
            {
                sb.Append($"<p style=\"margin:3px 0 0;font-size:12px;color:var(--text-secondary)\">showed <span style=\"color:var(--info)\">&ldquo;{System.Net.WebUtility.HtmlEncode(h.BoardTitle)}&rdquo;</span></p>");
            }
            else if (h.ToolsCsv.Length > 0)
            {
                sb.Append($"<p style=\"margin:3px 0 0;font-size:12px;color:var(--text-muted)\">{System.Net.WebUtility.HtmlEncode(h.ToolsCsv.Replace(",", ", "))}</p>");
            }

            sb.Append("</div>");
        }
        sb.Append("</div>");
        return sb.ToString();
    }
}
