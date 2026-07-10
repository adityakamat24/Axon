using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon.Reasoning;

/// <summary>One compact conversation line for the Command Center transcript/search (display-only, workstream W1).</summary>
/// <param name="Role">"user" | "assistant".</param>
/// <param name="Text">The human-readable text (TurnText joined; tool calls summarised as "[used name]").</param>
/// <param name="CreatedUtc">When the turn was persisted.</param>
public sealed record ScrollbackEntry(string Role, string Text, DateTime CreatedUtc);

/// <summary>
/// SQLite-backed <see cref="IConversationStore"/> that wraps the in-memory
/// <see cref="ConversationStore"/> with write-through persistence and bounded rehydration.
///
/// <para><b>Write-through.</b> Every <see cref="AppendPrivileged"/> / <see cref="AppendUntrusted"/>
/// call persists the turn to the <c>conversation</c> table in the shared <see cref="AxonDatabase"/>
/// alongside the in-memory append. The live working set (what the orchestrator reads per turn) is the
/// same rolling-window behavior as <see cref="ConversationStore"/>: 24-turn / 48k-char cap, same trim
/// rules. Persistence stores the full stream; the cap only governs what the model sees per turn.</para>
///
/// <para><b>Startup semantics.</b></para>
/// <list type="bullet">
///   <item>Hydrates at construction. <see cref="WasRestored"/> is true when ≥ 1 turn was loaded.</item>
///   <item>Context older than <see cref="StaleSessionThresholdHours"/> hours is treated as stale and
///         skipped: the store starts fresh and <see cref="WasRestored"/> stays false so the Phase-A
///         episodic-memory resume block may still fire.</item>
///   <item>The same caps (maxTurns / maxChars) that govern the in-memory rolling window are applied
///         at hydration time, so the restored window is always a valid, cap-respecting request prefix.</item>
///   <item>Tool-pairing invariant: the hydrated window never starts with an orphaned <c>tool_result</c>
///         and never presents a <c>tool_use</c> whose matching result fell outside the loaded window.
///         The same safe-cut-boundary rule used by <see cref="ConversationStore"/> is applied before
///         any turns are fed into the inner store.</item>
/// </list>
///
/// <para><b>Channel isolation.</b> Each row is replayed into the SAME channel it was written to —
/// privileged turns via <see cref="AppendPrivileged"/>, untrusted via <see cref="AppendUntrusted"/>.
/// Untrusted content from a prior session NEVER re-enters the privileged channel.</para>
///
/// <para><b>Failure posture.</b> Any persistence error (corrupt row, schema issue) is logged ONCE and
/// the store falls back to in-memory-only behavior. The voice loop must never break because of history.</para>
///
/// <para><b>Unbounded-growth guard.</b> On construction, rows beyond <see cref="MaxStoredTurns"/> or
/// older than <see cref="MaxStoredDays"/> days are deleted so the table never grows without bound.</para>
///
/// <para><b>Reset.</b> <see cref="Reset"/> clears both in-memory channels and deletes all persisted
/// rows. Currently exposed but not yet wired to a user-facing affordance — see Phase-B report.</para>
/// </summary>
public sealed class SqliteConversationStore : IConversationStore
{
    // ── Stale-session threshold ────────────────────────────────────────────────────────────────
    /// <summary>
    /// Sessions whose most recent turn is older than this many hours are NOT hydrated. 6h caused
    /// "amnesia between sessions" for a daily assistant — an overnight gap started fresh every time.
    /// 72h (3 days) keeps recent context across normal day-to-day use; the size guards below still
    /// bound how MUCH hydrates, so a stale-but-recent tail can't bloat the prompt. Older than this
    /// starts fresh and lets the episodic-memory resume block carry the "where we left off" thread.
    /// </summary>
    public const int StaleSessionThresholdHours = 72;

    // ── Unbounded-growth guards ────────────────────────────────────────────────────────────────
    /// <summary>
    /// Maximum total rows retained in the <c>conversation</c> table. Rows beyond this count (oldest
    /// first) are deleted on construction so the table cannot grow without bound across restarts.
    /// At ~1 KB/row this is ~5 MB of history — ample for hundreds of sessions.
    /// </summary>
    public const int MaxStoredTurns = 5000;

    /// <summary>
    /// Rows older than this many days are deleted on startup regardless of the row count, preventing
    /// accumulation of history from months ago.
    /// </summary>
    public const int MaxStoredDays = 30;

    // ── Per-channel rehydration cap (mirrors the MaxDbRowsPerChannel design spec) ─────────────
    /// <summary>
    /// Maximum rows loaded PER CHANNEL during rehydration. Even if the DB holds more history,
    /// only this many rows per channel are considered as candidates for the rolling window.
    /// </summary>
    private const int MaxRehydrateRowsPerChannel = 200;

    // ── State ──────────────────────────────────────────────────────────────────────────────────
    private readonly AxonDatabase? _db;   // null → pure in-memory fallback
    private ConversationStore _inner;     // mutable so Reset() can swap it
    private readonly string _sessionId;  // GUID for THIS app start
    private readonly object _gate = new(); // serializes seq counter + DB writes
    private int _seq;                    // monotonic per-session sequence counter
    private readonly int _maxTurns;      // stored separately so ClearConversation() can reconstruct _inner
    private readonly int _maxChars;      // stored separately so ClearConversation() can reconstruct _inner

    private static readonly JsonSerializerOptions _jsonOpts = new() { WriteIndented = false };

    // ── WasRestored ────────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// True when ≥ 1 turn was successfully hydrated from a previous session on construction.
    /// App.xaml.cs reads this to skip the Phase-A episodic-memory resume block — when the live
    /// thread is already restored, the episodic summary is redundant (and potentially confusing).
    /// False when the DB was empty, the previous session was stale, or persistence failed entirely.
    /// </summary>
    public bool WasRestored { get; private set; }

    // ── Construction ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a write-through SQLite-backed conversation store and hydrates the rolling window
    /// from the previous session (if any, and if not stale). See class documentation for the full
    /// startup semantics.
    /// </summary>
    /// <param name="database">The shared <see cref="AxonDatabase"/>. Must not be null.</param>
    /// <param name="maxTurns">In-memory rolling-window turn cap.</param>
    /// <param name="maxChars">In-memory character-budget cap.</param>
    public SqliteConversationStore(
        AxonDatabase database,
        int maxTurns = ConversationStore.DefaultMaxTurns,
        int maxChars = ConversationStore.DefaultMaxChars)
    {
        ArgumentNullException.ThrowIfNull(database);
        _db = database;
        _maxTurns = maxTurns;
        _maxChars = maxChars;
        _inner = new ConversationStore(maxTurns, maxChars);
        _sessionId = Guid.NewGuid().ToString("N");

        // Prune stale/excess rows once at startup.
        TryPrune();
        // Hydrate from the previous session.
        WasRestored = TryRehydrate();
    }

    // ── IConversationStore ─────────────────────────────────────────────────────────────────────

    /// <summary>Immutable point-in-time snapshot of the privileged channel.</summary>
    public IReadOnlyList<Turn> Privileged => _inner.Privileged;

    /// <summary>Immutable point-in-time snapshot of the untrusted channel.</summary>
    public IReadOnlyList<Turn> Untrusted => _inner.Untrusted;

    public void AppendPrivileged(Turn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        TryPersist("privileged", turn);
        _inner.AppendPrivileged(turn);
    }

    public void AppendUntrusted(Turn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        TryPersist("untrusted", turn);
        _inner.AppendUntrusted(turn);
    }

    // ── ClearConversation / Reset ──────────────────────────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Clears both in-memory channels and deletes all persisted rows. After this call the store
    /// behaves identically to a freshly constructed empty instance. Persistence failures are
    /// logged but never rethrown. Wires to the user-facing privacy/forget surface.
    /// </remarks>
    public void ClearConversation()
    {
        _inner = new ConversationStore(_maxTurns, _maxChars);
        WasRestored = false;
        TryDeleteAllRows();
    }

    /// <summary>Alias for <see cref="ClearConversation"/> — retained for internal test use.</summary>
    internal void Reset() => ClearConversation();

    // ── Rehydration ────────────────────────────────────────────────────────────────────────────

    private bool TryRehydrate()
    {
        if (_db is null) return false;
        try
        {
            return RehydrateCore();
        }
        catch (Exception ex)
        {
            Logger.Error($"[Conversation] rehydration failed — starting fresh: {ex.Message}");
            return false;
        }
    }

    private bool RehydrateCore()
    {
        // Load per channel so we can apply the per-channel safety rule independently.
        bool privLoaded  = RehydrateChannel("privileged");
        bool untrLoaded  = RehydrateChannel("untrusted");
        return privLoaded || untrLoaded;
    }

    private bool RehydrateChannel(string channel)
    {
        // Fetch the newest MaxRehydrateRowsPerChannel rows for this channel from any previous session.
        var rows = _db!.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            // ORDER BY created_utc DESC to take the NEWEST MaxRehydrateRowsPerChannel rows;
            // then reverse in-memory to get oldest-first order for the rolling-window append.
            // created_utc is set by TryPersist and is a stable wall-clock timestamp, correct for
            // multi-session ordering (seq resets to 0 per session and is not globally monotone).
            cmd.CommandText = """
                SELECT id, created_utc, role, content_json
                FROM conversation
                WHERE channel = $ch AND session_id != $sid
                ORDER BY created_utc DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$ch", channel);
            cmd.Parameters.AddWithValue("$sid", _sessionId);
            cmd.Parameters.AddWithValue("$lim", MaxRehydrateRowsPerChannel);

            var list = new List<(string Id, DateTime CreatedUtc, string Role, string Json)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string id     = reader.GetString(0);
                DateTime ts   = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture,
                                               DateTimeStyles.RoundtripKind).ToUniversalTime();
                string role   = reader.GetString(2);
                string json   = reader.GetString(3);
                list.Add((id, ts, role, json));
            }
            list.Reverse(); // now oldest-first (ascending created_utc)
            return list;
        });

        if (rows.Count == 0) return false;

        // Stale-session check: look at the newest row in this channel.
        DateTime mostRecent = rows[^1].CreatedUtc;
        double ageHours = (DateTime.UtcNow - mostRecent).TotalHours;
        if (ageHours > StaleSessionThresholdHours)
        {
            Logger.Log($"[Conversation] {channel} channel is {ageHours:F1}h old " +
                       $"(threshold {StaleSessionThresholdHours}h) — skipping hydration, starting fresh");
            return false;
        }

        // Deserialize rows, skipping corrupt ones.
        var turns = new List<Turn>(rows.Count);
        foreach (var (id, _, role, json) in rows)
        {
            IReadOnlyList<TurnBlock> blocks = TryDeserializeBlocks(id, json);
            if (blocks.Count > 0)
                turns.Add(new Turn(role, blocks));
        }
        if (turns.Count == 0) return false;

        // Tool-pairing invariant: find the first safe window start — a user turn whose first
        // block is NOT a TurnToolResult (which would be orphaned without its preceding tool_use).
        int start = FindSafeStartIndex(turns);
        if (start >= turns.Count) return false;

        int loaded = 0;
        for (int i = start; i < turns.Count; i++)
        {
            if (string.Equals(channel, "privileged", StringComparison.Ordinal))
                _inner.AppendPrivileged(turns[i]);
            else
                _inner.AppendUntrusted(turns[i]);
            loaded++;
        }

        if (loaded > 0)
            Logger.Log($"[Conversation] restored {loaded} turn(s) to {channel} channel from previous session");

        return loaded > 0;
    }

    // ── Tool-pairing safety helper (mirrors ConversationStore.IsSafeCutBoundary) ─────────────

    private static int FindSafeStartIndex(IReadOnlyList<Turn> turns)
    {
        for (int i = 0; i < turns.Count; i++)
        {
            if (IsSafeCutBoundary(turns[i]))
                return i;
        }
        return turns.Count; // no safe boundary — load nothing rather than orphan a result
    }

    private static bool IsSafeCutBoundary(Turn turn) =>
        string.Equals(turn.Role, "user", StringComparison.Ordinal) &&
        (turn.Blocks.Count == 0 || turn.Blocks[0] is not TurnToolResult);

    // ── W1 Command Center: read-only scrollback + search ────────────────────────────────────────

    /// <summary>Max rows scanned when filtering conversation text in-memory for <see cref="Search"/>.</summary>
    private const int SearchScanWindow = 800;

    /// <summary>
    /// The most recent <paramref name="limit"/> persisted turns (across ALL sessions), OLDEST-FIRST, as compact
    /// display lines for the Command Center transcript pane. Tool-only rows (nothing human to show) are skipped.
    /// Read-only and never-throwing: returns empty when persistence is off or on any read failure.
    /// </summary>
    public IReadOnlyList<ScrollbackEntry> ReadRecent(int limit = 100, int offset = 0)
    {
        var newestFirst = ReadNewestFirst(limit, offset).ToList();
        newestFirst.Reverse(); // oldest-first reads naturally as a transcript
        return newestFirst;
    }

    /// <summary>
    /// W1 Command Center cross-store search: persisted turns whose DISPLAYED text (not the raw JSON) contains
    /// <paramref name="query"/>, newest-first, bounded. Filters in-memory over the most recent
    /// <see cref="SearchScanWindow"/> turns so it matches on real conversation content, never on JSON keys.
    /// With no query returns the most recent turns. Never throws.
    /// </summary>
    public IReadOnlyList<ScrollbackEntry> Search(string? query, int limit = 20)
    {
        if (limit <= 0) limit = 20;
        if (string.IsNullOrWhiteSpace(query))
            return ReadNewestFirst(limit, 0);

        string q = query.Trim();
        var hits = new List<ScrollbackEntry>();
        foreach (ScrollbackEntry e in ReadNewestFirst(SearchScanWindow, 0))
        {
            if (e.Text.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(e);
                if (hits.Count >= limit) break;
            }
        }
        return hits;
    }

    /// <summary>Reads compact display lines NEWEST-first from the conversation table (the raw paging primitive).</summary>
    private IReadOnlyList<ScrollbackEntry> ReadNewestFirst(int limit, int offset)
    {
        if (_db is null || limit <= 0) return Array.Empty<ScrollbackEntry>();
        try
        {
            return _db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT role, content_json, created_utc FROM conversation
                    ORDER BY created_utc DESC, seq DESC
                    LIMIT $limit OFFSET $offset;
                    """;
                cmd.Parameters.AddWithValue("$limit", limit);
                cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
                var list = new List<ScrollbackEntry>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string role = reader.GetString(0);
                    string text = DisplayText(reader.GetString(1));
                    if (text.Length == 0) continue; // tool-only / empty row — nothing to show
                    DateTime ts = DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind).ToUniversalTime();
                    list.Add(new ScrollbackEntry(role, text, ts));
                }
                return (IReadOnlyList<ScrollbackEntry>)list;
            });
        }
        catch (Exception ex)
        {
            Logger.Log($"[Conversation] scrollback read failed: {ex.Message}");
            return Array.Empty<ScrollbackEntry>();
        }
    }

    /// <summary>Extracts human-readable text from a stored content_json block array (TurnText joined; tool_use summarised).</summary>
    internal static string DisplayText(string contentJson)
    {
        IReadOnlyList<TurnBlock> blocks;
        try { blocks = DeserializeBlocks(contentJson); }
        catch { return ""; }

        var parts = new List<string>();
        foreach (TurnBlock b in blocks)
        {
            switch (b)
            {
                case TurnText t when !string.IsNullOrWhiteSpace(t.Text):
                    parts.Add(t.Text.Trim());
                    break;
                case TurnToolUse u:
                    parts.Add($"[used {u.Name}]");
                    break;
            }
        }
        string s = string.Join(" ", parts).Trim();
        return s.Length <= 2000 ? s : s[..2000];
    }

    // ── Persistence helpers ────────────────────────────────────────────────────────────────────

    private void TryPersist(string channel, Turn turn)
    {
        if (_db is null) return;
        try
        {
            string id = Guid.NewGuid().ToString("N");
            string contentJson = SerializeBlocks(turn.Blocks);
            string createdUtc  = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            lock (_gate)
            {
                int seq = ++_seq;
                _db.WithConnection(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO conversation (id, seq, channel, role, content_json, created_utc, session_id)
                        VALUES ($id, $seq, $channel, $role, $content, $created, $sid)
                        ON CONFLICT(id) DO NOTHING;
                        """;
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$seq", seq);
                    cmd.Parameters.AddWithValue("$channel", channel);
                    cmd.Parameters.AddWithValue("$role", turn.Role);
                    cmd.Parameters.AddWithValue("$content", contentJson);
                    cmd.Parameters.AddWithValue("$created", createdUtc);
                    cmd.Parameters.AddWithValue("$sid", _sessionId);
                    cmd.ExecuteNonQuery();
                });
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"[Conversation] persist failed (turn still in memory): {ex.Message}");
        }
    }

    private void TryPrune()
    {
        if (_db is null) return;
        try
        {
            string cutoff = DateTime.UtcNow
                .AddDays(-MaxStoredDays)
                .ToString("O", CultureInfo.InvariantCulture);
            _db.WithConnection(conn =>
            {
                using var tx = conn.BeginTransaction();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM conversation WHERE created_utc < $cutoff;";
                    cmd.Parameters.AddWithValue("$cutoff", cutoff);
                    cmd.ExecuteNonQuery();
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        DELETE FROM conversation
                        WHERE rowid NOT IN (
                            SELECT rowid FROM conversation
                            ORDER BY seq DESC
                            LIMIT $limit
                        );
                        """;
                    cmd.Parameters.AddWithValue("$limit", MaxStoredTurns);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            });
        }
        catch (Exception ex)
        {
            Logger.Error($"[Conversation] prune failed (non-fatal): {ex.Message}");
        }
    }

    private void TryDeleteAllRows()
    {
        if (_db is null) return;
        try
        {
            _db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM conversation;";
                cmd.ExecuteNonQuery();
            });
        }
        catch (Exception ex)
        {
            Logger.Error($"[Conversation] reset-delete failed (non-fatal): {ex.Message}");
        }
    }

    // ── JSON serialization for TurnBlock[] ────────────────────────────────────────────────────

    /// <summary>
    /// Serializes a block list to a compact JSON array. Each block is a JSON object with a
    /// <c>"kind"</c> discriminator plus the block's fields. Unknown kinds survive round-trips as
    /// "unknown" (silently skipped on deserialization so old DB rows remain loadable after code changes).
    /// </summary>
    internal static string SerializeBlocks(IReadOnlyList<TurnBlock> blocks)
    {
        var arr = new JsonArray();
        foreach (TurnBlock b in blocks)
        {
            JsonObject obj = b switch
            {
                TurnText t => new JsonObject
                {
                    ["kind"] = "text",
                    ["text"] = t.Text ?? "",
                },
                TurnToolUse u => new JsonObject
                {
                    ["kind"]  = "tool_use",
                    ["id"]    = u.Id,
                    ["name"]  = u.Name,
                    ["input"] = TryParseInputNode(u.Input),
                },
                TurnToolResult r => new JsonObject
                {
                    ["kind"]        = "tool_result",
                    ["tool_use_id"] = r.ToolUseId,
                    ["content"]     = r.Content ?? "",
                    ["is_error"]    = r.IsError,
                },
                TurnThinking th => new JsonObject
                {
                    ["kind"]      = "thinking",
                    ["text"]      = th.Text ?? "",
                    ["signature"] = th.Signature ?? "",
                },
                TurnImage img => new JsonObject
                {
                    ["kind"]        = "image",
                    ["media_type"]  = img.MediaType,
                    ["base64_data"] = img.Base64Data,
                },
                _ => new JsonObject { ["kind"] = "unknown" },
            };
            arr.Add(obj);
        }
        return arr.ToJsonString(_jsonOpts);
    }

    /// <summary>
    /// Deserializes the JSON produced by <see cref="SerializeBlocks"/> back to <see cref="TurnBlock"/>
    /// instances. Unknown <c>"kind"</c> values are silently skipped; corrupt items return an empty list
    /// (caller logs the corrupt row ID separately).
    /// </summary>
    internal static IReadOnlyList<TurnBlock> DeserializeBlocks(string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch { return Array.Empty<TurnBlock>(); }

        if (node is not JsonArray arr)
            return Array.Empty<TurnBlock>();

        var list = new List<TurnBlock>(arr.Count);
        foreach (JsonNode? item in arr)
        {
            if (item is not JsonObject obj) continue;
            string kind = obj["kind"]?.GetValue<string>() ?? "";
            TurnBlock? block = kind switch
            {
                "text" => new TurnText(
                    obj["text"]?.GetValue<string>() ?? ""),

                "tool_use" => TryBuildToolUse(obj),

                "tool_result" => new TurnToolResult(
                    ToolUseId: obj["tool_use_id"]?.GetValue<string>() ?? "",
                    Content:   obj["content"]?.GetValue<string>() ?? "",
                    IsError:   obj["is_error"]?.GetValue<bool>() ?? false),

                "thinking" => new TurnThinking(
                    Text:      obj["text"]?.GetValue<string>() ?? "",
                    Signature: obj["signature"]?.GetValue<string>() is { Length: > 0 } s ? s : null),

                "image" => new TurnImage(
                    MediaType:  obj["media_type"]?.GetValue<string>() ?? "image/jpeg",
                    Base64Data: obj["base64_data"]?.GetValue<string>() ?? ""),

                _ => null, // unknown kind — skip gracefully (forward-compat)
            };
            if (block is not null) list.Add(block);
        }
        return list;
    }

    private static IReadOnlyList<TurnBlock> TryDeserializeBlocks(string rowId, string json)
    {
        try
        {
            var blocks = DeserializeBlocks(json);
            if (blocks.Count == 0 && !string.IsNullOrWhiteSpace(json) && json.Trim() != "[]")
                Logger.Error($"[Conversation] skipping corrupt row id={rowId}: deserialized to empty from non-empty JSON");
            return blocks;
        }
        catch (Exception ex)
        {
            Logger.Error($"[Conversation] skipping corrupt row id={rowId}: {ex.Message}");
            return Array.Empty<TurnBlock>();
        }
    }

    private static TurnToolUse? TryBuildToolUse(JsonObject obj)
    {
        string id   = obj["id"]?.GetValue<string>() ?? "";
        string name = obj["name"]?.GetValue<string>() ?? "";
        JsonNode? inputNode = obj["input"];
        string rawInput = inputNode?.ToJsonString(_jsonOpts) ?? "{}";
        try
        {
            JsonElement el = JsonDocument.Parse(rawInput).RootElement;
            return new TurnToolUse(id, name, el);
        }
        catch { return null; }
    }

    private static JsonNode? TryParseInputNode(JsonElement input)
    {
        try
        {
            string raw = input.GetRawText();
            return string.IsNullOrWhiteSpace(raw) ? JsonNode.Parse("{}") : JsonNode.Parse(raw);
        }
        catch { return JsonNode.Parse("{}"); }
    }
}
