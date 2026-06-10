using System.Globalization;
using System.Text;
using System.Text.Json;
using Axon.Core;
using Axon.FastPath;
using Axon.Memory;
using Axon.Storage;

namespace Axon;

/// <summary>
/// SQLite persistence for EPISODIC memory (the <c>sessions</c> table) — one compact <see cref="SessionDigest"/>
/// per turn, the substrate for "what did we do Tuesday?" and "that site you showed me earlier." Mirrors
/// <see cref="SqliteBoardStore"/>: serialized access, ISO-8601 dates, fire-and-forget writes off the voice path.
/// Lexical recall reuses <see cref="EpisodeDigest.Tokenize"/> (term-overlap scoring). Pruned to the most-recent
/// <see cref="MaxRows"/> so it can't grow without bound. Local-only; gated by EnableEpisodicMemory.
///
/// <para>When an <see cref="IUtteranceEmbedder"/> is supplied, <see cref="Search"/> blends cosine similarity
/// with the lexical score (same 60/40 weights as <see cref="SqliteMemoryStore"/>). Degrades gracefully to
/// lexical-only when no embedder is available.</para>
/// </summary>
public sealed class SqliteSessionStore
{
    public const int MaxRows = 2000;
    private readonly AxonDatabase _database;
    private readonly IUtteranceEmbedder? _embedder;

    /// <summary>Constructs a session store without a semantic embedder (lexical-only recall).</summary>
    public SqliteSessionStore(AxonDatabase database) : this(database, null) { }

    /// <summary>
    /// Constructs a session store with an optional semantic embedder.
    /// When <paramref name="embedder"/> is non-null, <see cref="Search"/> blends cosine similarity with
    /// the lexical score and embeddings are persisted on write / lazily back-filled on read.
    /// </summary>
    public SqliteSessionStore(AxonDatabase database, IUtteranceEmbedder? embedder)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _embedder = embedder;
    }

    /// <summary>Persists a turn digest (prunes oldest beyond <see cref="MaxRows"/>). Never throws to the caller's hot path.</summary>
    public void Add(SessionDigest d)
    {
        if (string.IsNullOrWhiteSpace(d.UserText) && string.IsNullOrWhiteSpace(d.ToolsCsv))
            return; // nothing worth remembering

        // Compute the embedding of the user text (the primary search signal) outside the DB callback.
        byte[]? embeddingBlob = null;
        if (_embedder is not null && !string.IsNullOrWhiteSpace(d.UserText))
        {
            try
            {
                float[] emb = _embedder.Embed(d.UserText);
                if (emb.Length > 0)
                    embeddingBlob = SqliteMemoryStore.FloatsToBlob(emb);
            }
            catch { /* embedding failure must never break the write path */ }
        }

        _database.WithConnection(conn =>
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO sessions (id, ts_utc, user_text, tools_csv, reply_summary, board_title, board_summary, search_terms, embedding_blob)
                    VALUES ($id, $ts, $user, $tools, $reply, $bt, $bs, $terms, $emb)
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
                cmd.Parameters.AddWithValue("$emb", embeddingBlob is not null ? (object)embeddingBlob : DBNull.Value);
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
    /// Episodic search: rows whose terms overlap the query, optionally inside a [since, until) window,
    /// best-match then newest first. An empty query inside a window = "everything that happened then".
    /// When an embedder is available, blends cosine similarity (60%) with lexical score (40%).
    /// </summary>
    public IReadOnlyList<SessionDigest> Search(string? query, DateTime? sinceUtc, DateTime? untilUtc, int k)
    {
        var queryTerms = EpisodeDigest.Tokenize(query);

        // Compute the query embedding ONCE outside the DB callback.
        float[]? queryEmbedding = null;
        if (_embedder is not null && !string.IsNullOrWhiteSpace(query))
        {
            try
            {
                float[] emb = _embedder.Embed(query);
                if (emb.Length > 0)
                    queryEmbedding = emb;
            }
            catch { /* embedding failure degrades to lexical only */ }
        }

        return _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, ts_utc, user_text, tools_csv, reply_summary, board_title, board_summary, search_terms, embedding_blob " +
                "FROM sessions WHERE 1=1" +
                (sinceUtc is not null ? " AND ts_utc >= $since" : "") +
                (untilUtc is not null ? " AND ts_utc < $until" : "") +
                " ORDER BY ts_utc DESC;";
            if (sinceUtc is not null)
                cmd.Parameters.AddWithValue("$since", sinceUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            if (untilUtc is not null)
                cmd.Parameters.AddWithValue("$until", untilUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

            var all = new List<(SessionDigest Digest, byte[]? Blob)>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var digest = Read(reader);
                    byte[]? blob = reader.IsDBNull(8) ? null : (byte[])reader.GetValue(8);

                    // Lazy back-fill: compute and persist the embedding for legacy rows.
                    if (blob is null && _embedder is not null && !string.IsNullOrWhiteSpace(digest.UserText))
                    {
                        try
                        {
                            float[] emb = _embedder.Embed(digest.UserText);
                            if (emb.Length > 0)
                            {
                                blob = SqliteMemoryStore.FloatsToBlob(emb);
                                using var upd = conn.CreateCommand();
                                upd.CommandText = "UPDATE sessions SET embedding_blob = $emb WHERE id = $id;";
                                upd.Parameters.AddWithValue("$emb", blob);
                                upd.Parameters.AddWithValue("$id", digest.Id);
                                upd.ExecuteNonQuery();
                            }
                        }
                        catch { blob = null; }
                    }

                    all.Add((digest, blob));
                }

            // ── Score by term overlap + optional cosine blending ────────────────────────────────
            if (queryTerms.Count == 0 && queryEmbedding is null)
            {
                // List mode — keep recency order.
                return (IReadOnlyList<SessionDigest>)all.Take(k).Select(x => x.Digest).ToList();
            }

            var scored = new List<(double Score, int Order, SessionDigest Digest)>();
            int order = 0;
            foreach (var (digest, blob) in all)
            {
                // Lexical component (normalised to [0,1])
                double lexical = 0;
                if (queryTerms.Count > 0)
                {
                    int hits = Score(digest.SearchTerms, queryTerms);
                    lexical = (double)hits / queryTerms.Count;
                }

                // Semantic component
                double semantic = 0;
                if (queryEmbedding is not null && blob is not null)
                {
                    float[] stored = SqliteMemoryStore.BlobToFloats(blob);
                    if (stored.Length == queryEmbedding.Length)
                        semantic = SqliteMemoryStore.CosineSimilarity(queryEmbedding, stored);
                }

                double score;
                if (queryEmbedding is not null && blob is not null)
                    score = SqliteMemoryStore.SemanticWeight * semantic + SqliteMemoryStore.LexicalWeight * lexical;
                else
                    score = lexical;

                if (score > 0)
                    scored.Add((score, order++, digest));
            }

            return (IReadOnlyList<SessionDigest>)scored
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Order)
                .Take(k)
                .Select(s => s.Digest)
                .ToList();
        });
    }

    // ── Session resume block ─────────────────────────────────────────────────

    // Once-latch: once consumed by TryConsumeResumeBlock(), the field is cleared so subsequent calls return null.
    private string? _resumeBlock;
    private bool _resumeBuilt;
    private readonly object _resumeGate = new();

    /// <summary>
    /// Builds a compact resume block summarising the LAST session (the most recent calendar day with any
    /// activity), capped at <paramref name="maxChars"/>. Returns null if the store is empty or there is
    /// nothing from a prior session on a different calendar day from <paramref name="nowUtc"/>.
    /// PURE: only reads the store; does not mark anything. Call once at startup; the result is latched
    /// inside the store and returned exactly once by <see cref="TryConsumeResumeBlock"/>.
    /// </summary>
    public string? BuildResumeBlock(DateTime nowUtc, int maxChars = 700)
    {
        lock (_resumeGate)
        {
            if (_resumeBuilt) return _resumeBlock;
            _resumeBuilt = true;
            _resumeBlock = ComputeResumeBlock(nowUtc, maxChars);
            return _resumeBlock;
        }
    }

    /// <summary>
    /// Returns the pre-built resume block ONCE and then clears it (one-shot consumption latch).
    /// Returns null if <see cref="BuildResumeBlock"/> hasn't been called yet, the store was empty,
    /// or it has already been consumed.
    /// </summary>
    public string? TryConsumeResumeBlock()
    {
        lock (_resumeGate)
        {
            string? block = _resumeBlock;
            _resumeBlock = null; // clear — subsequent calls return null
            return block;
        }
    }

    /// <summary>
    /// Core computation: finds the most recent calendar day (relative to <paramref name="nowUtc"/>) that
    /// had activity, reads the turns from that day (up to 20), deduplicates near-identical digests, and
    /// formats a tight block. If the most recent day with activity is TODAY (same local calendar day as now),
    /// returns null — the block is only shown on restart after a gap.
    /// </summary>
    private string? ComputeResumeBlock(DateTime nowUtc, int maxChars)
    {
        // Pull the newest N digests — enough to cover at least the last session day.
        IReadOnlyList<SessionDigest> recent = Search(null, null, null, k: 40);
        if (recent.Count == 0) return null;

        DateTime todayLocal = nowUtc.ToLocalTime().Date;
        SessionDigest newest = recent[0];
        DateTime newestDayLocal = newest.TsUtc.ToLocalTime().Date;

        // If the most recent activity is TODAY, no "previous session" to show.
        if (newestDayLocal == todayLocal) return null;

        // Collect all digests from that last-active day.
        var dayDigests = recent
            .Where(d => d.TsUtc.ToLocalTime().Date == newestDayLocal)
            .OrderBy(d => d.TsUtc) // oldest→newest within the day
            .ToList();
        if (dayDigests.Count == 0) return null;

        // Deduplicate: drop any digest whose UserText is near-identical (prefix match, first 60 chars) to the preceding.
        var deduped = new List<SessionDigest>();
        string? prevKey = null;
        foreach (var d in dayDigests)
        {
            string key = d.UserText.Length > 60 ? d.UserText[..60] : d.UserText;
            if (!string.Equals(key, prevKey, StringComparison.OrdinalIgnoreCase))
                deduped.Add(d);
            prevKey = key;
        }

        // Header: "Previous session (yesterday 14:02-14:55):" or "Previous session (on Monday 14:02-14:55):"
        DateTime startLocal = deduped[0].TsUtc.ToLocalTime();
        DateTime endLocal   = deduped[^1].TsUtc.ToLocalTime();
        int dayDiff = (int)(todayLocal - newestDayLocal).TotalDays;
        string dayLabel = dayDiff switch
        {
            1 => "yesterday",
            2 => "on " + newestDayLocal.ToString("dddd", CultureInfo.InvariantCulture),
            3 => "on " + newestDayLocal.ToString("dddd", CultureInfo.InvariantCulture),
            4 => "on " + newestDayLocal.ToString("dddd", CultureInfo.InvariantCulture),
            5 => "on " + newestDayLocal.ToString("dddd", CultureInfo.InvariantCulture),
            6 => "on " + newestDayLocal.ToString("dddd", CultureInfo.InvariantCulture),
            _ => "on " + newestDayLocal.ToString("MMM d", CultureInfo.InvariantCulture),
        };

        string timeRange = startLocal.ToString("HH:mm", CultureInfo.InvariantCulture) +
                           (endLocal.Date == startLocal.Date && endLocal != startLocal
                               ? "-" + endLocal.ToString("HH:mm", CultureInfo.InvariantCulture)
                               : "");
        var sb = new StringBuilder();
        sb.Append($"Previous session ({dayLabel} {timeRange}):");

        // Up to 5 bullets, oldest→newest, each on its own line.
        int shown = 0;
        foreach (var d in deduped.Take(5))
        {
            string bullet = FormatBullet(d);
            sb.Append("\n- ").Append(bullet);
            shown++;
        }

        // If nothing meaningful was captured, bail.
        if (shown == 0) return null;

        string result = sb.ToString();

        // Hard cap: truncate to maxChars, preserving the header line intact if possible.
        if (result.Length > maxChars)
            result = result[..maxChars].TrimEnd() + "…";

        return result;
    }

    private static string FormatBullet(SessionDigest d)
    {
        string text = d.UserText.Length > 80 ? d.UserText[..80].TrimEnd() + "…" : d.UserText;
        if (!string.IsNullOrEmpty(d.BoardTitle))
            return $"{text} (board: {d.BoardTitle})";
        if (!string.IsNullOrEmpty(d.ToolsCsv))
            return $"{text} [{d.ToolsCsv.Replace(",", ", ")}]";
        return text;
    }

    // ── Scoring + read helpers ────────────────────────────────────────────────

    private static int Score(string searchTerms, IReadOnlyList<string> queryTerms)
    {
        var have = new HashSet<string>(searchTerms.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        return queryTerms.Count(have.Contains);
    }

    // Reads the 8 text/int columns (0-7); column 8 is the embedding blob, read by the caller.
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
