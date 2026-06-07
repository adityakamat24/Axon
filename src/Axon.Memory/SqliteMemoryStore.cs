using System.Globalization;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Memory;

/// <summary>
/// SQLite-backed persistent memory store (AXON_PRD.md §14), implementing <see cref="IMemoryStore"/> over the
/// <c>memories</c> table created by <see cref="AxonDatabase"/>. Mirrors <c>SqliteSkillRegistry</c> exactly:
/// all access goes through <see cref="AxonDatabase.WithConnection{T}"/> (serialized), retrieval is lexical via
/// a precomputed <c>search_terms</c> column + term-overlap scoring (no embeddings, like the skill store v1),
/// and ISO-8601 round-trip dates.
///
/// <para>The <see cref="MemoryOrigin"/> column is the trust partition: <see cref="GetPinnedAsync"/> /
/// <see cref="SearchAsync"/> filter by origin so the prompt-block + default-recall readers see ONLY
/// user-origin memory and derived (untrusted-sourced) rows are physically excluded from the trusted surface.
/// An unrecognized stored origin string is read back as <see cref="MemoryOrigin.Derived"/> (fail-closed —
/// treat anything not exactly <c>user</c> as quarantined).</para>
/// </summary>
public sealed class SqliteMemoryStore : IMemoryStore
{
    private const string UserOrigin = "user";
    private const string DerivedOrigin = "derived";

    private readonly AxonDatabase _database;

    public SqliteMemoryStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public Task UpsertAsync(MemoryRecord memory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ct.ThrowIfCancellationRequested();

        string searchTerms = string.Join(' ', Tokenize(memory.Content));

        _database.WithConnection(conn =>
        {
            using var upsert = conn.CreateCommand();
            upsert.CommandText = """
                INSERT INTO memories
                    (id, content, origin, source_ref, pinned, created_utc, updated_utc,
                     last_recalled_utc, recall_count, search_terms)
                VALUES
                    ($id, $content, $origin, $source, $pinned, $created, $updated,
                     $recalled, $count, $terms)
                ON CONFLICT(id) DO UPDATE SET
                    content           = excluded.content,
                    origin            = excluded.origin,
                    source_ref        = excluded.source_ref,
                    pinned            = excluded.pinned,
                    created_utc       = excluded.created_utc,
                    updated_utc       = excluded.updated_utc,
                    last_recalled_utc = excluded.last_recalled_utc,
                    recall_count      = excluded.recall_count,
                    search_terms      = excluded.search_terms;
                """;
            upsert.Parameters.AddWithValue("$id", memory.Id);
            upsert.Parameters.AddWithValue("$content", memory.Content);
            upsert.Parameters.AddWithValue("$origin", OriginToString(memory.Origin));
            upsert.Parameters.AddWithValue("$source", memory.SourceRef);
            upsert.Parameters.AddWithValue("$pinned", memory.Pinned ? 1 : 0);
            upsert.Parameters.AddWithValue("$created", DateString(memory.CreatedUtc));
            upsert.Parameters.AddWithValue("$updated", DateString(memory.UpdatedUtc));
            upsert.Parameters.AddWithValue("$recalled", DateString(memory.LastRecalledUtc));
            upsert.Parameters.AddWithValue("$count", memory.RecallCount);
            upsert.Parameters.AddWithValue("$terms", searchTerms);
            upsert.ExecuteNonQuery();
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<MemoryRecord?> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ct.ThrowIfCancellationRequested();

        MemoryRecord? record = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + " WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRecord(reader) : null;
        });

        return Task.FromResult(record);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryRecord>> SearchAsync(string query, int k, MemoryOrigin? originFilter, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        if (k <= 0)
            return Task.FromResult<IReadOnlyList<MemoryRecord>>(Array.Empty<MemoryRecord>());

        var queryTerms = new HashSet<string>(Tokenize(query), StringComparer.Ordinal);

        IReadOnlyList<MemoryRecord> top = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + OriginWhere(originFilter) + " ORDER BY updated_utc DESC;";
            AddOriginParam(cmd, originFilter);
            using var reader = cmd.ExecuteReader();

            // No query terms ⇒ "list" mode: return the most-recent rows (already ordered) up to k.
            // Otherwise rank by lexical term-overlap with the content, recency as the deterministic tie-break.
            var scored = new List<(double Score, int Order, MemoryRecord Record)>();
            int order = 0;
            while (reader.Read())
            {
                var record = ReadRecord(reader);
                double score;
                if (queryTerms.Count == 0)
                {
                    score = 1; // list mode — keep recency order
                }
                else
                {
                    var terms = new HashSet<string>(Tokenize(record.Content), StringComparer.Ordinal);
                    score = 0;
                    foreach (var t in queryTerms)
                        if (terms.Contains(t)) score += 1;
                }
                if (score > 0)
                    scored.Add((score, order++, record));
            }

            return (IReadOnlyList<MemoryRecord>)scored
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Order) // stable: preserves the SQL recency order within a score band
                .Take(k)
                .Select(s => s.Record)
                .ToList();
        });

        return Task.FromResult(top);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryRecord>> GetPinnedAsync(MemoryOrigin origin, int max, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (max <= 0)
            return Task.FromResult<IReadOnlyList<MemoryRecord>>(Array.Empty<MemoryRecord>());

        IReadOnlyList<MemoryRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + " WHERE origin = $origin AND pinned = 1 ORDER BY updated_utc DESC LIMIT $max;";
            cmd.Parameters.AddWithValue("$origin", OriginToString(origin));
            cmd.Parameters.AddWithValue("$max", max);
            using var reader = cmd.ExecuteReader();
            var list = new List<MemoryRecord>();
            while (reader.Read())
                list.Add(ReadRecord(reader));
            return (IReadOnlyList<MemoryRecord>)list;
        });

        return Task.FromResult(rows);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryRecord>> GetAllAsync(MemoryOrigin? originFilter, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<MemoryRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + OriginWhere(originFilter) + " ORDER BY updated_utc DESC;";
            AddOriginParam(cmd, originFilter);
            using var reader = cmd.ExecuteReader();
            var list = new List<MemoryRecord>();
            while (reader.Read())
                list.Add(ReadRecord(reader));
            return (IReadOnlyList<MemoryRecord>)list;
        });

        return Task.FromResult(rows);
    }

    /// <inheritdoc />
    public Task<int> DeleteAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ct.ThrowIfCancellationRequested();
        if (ids.Count == 0)
            return Task.FromResult(0);

        // Per-id DELETE inside one transaction: limit-free (no IN-clause parameter ceiling) and the expected
        // row count is tiny (a user's memories). Reuses one command + parameter across the loop.
        int removed = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            int n = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM memories WHERE id = $id;";
                var p = cmd.CreateParameter();
                p.ParameterName = "$id";
                cmd.Parameters.Add(p);
                foreach (var id in ids)
                {
                    p.Value = (object?)id ?? DBNull.Value;
                    n += cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
            return n;
        });

        return Task.FromResult(removed);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private const string SelectColumns =
        "SELECT id, content, origin, source_ref, pinned, created_utc, updated_utc, last_recalled_utc, recall_count FROM memories";

    private static string OriginWhere(MemoryOrigin? originFilter) =>
        originFilter is null ? "" : " WHERE origin = $origin";

    private static void AddOriginParam(SqliteCommand cmd, MemoryOrigin? originFilter)
    {
        if (originFilter is { } o)
            cmd.Parameters.AddWithValue("$origin", OriginToString(o));
    }

    private static string OriginToString(MemoryOrigin origin) =>
        origin == MemoryOrigin.Derived ? DerivedOrigin : UserOrigin;

    /// <summary>Fail-closed: anything not exactly <c>user</c> is read back as <see cref="MemoryOrigin.Derived"/> (quarantined).</summary>
    private static MemoryOrigin ParseOrigin(string s) =>
        string.Equals(s, UserOrigin, StringComparison.Ordinal) ? MemoryOrigin.User : MemoryOrigin.Derived;

    private static string DateString(DateTime dt) => dt.ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>Materializes a <see cref="MemoryRecord"/> from a reader positioned on a <see cref="SelectColumns"/> row.</summary>
    private static MemoryRecord ReadRecord(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            Content: reader.GetString(1),
            Origin: ParseOrigin(reader.GetString(2)),
            SourceRef: reader.GetString(3),
            Pinned: reader.GetInt32(4) != 0,
            CreatedUtc: ParseDate(reader.GetString(5)),
            UpdatedUtc: ParseDate(reader.GetString(6)),
            LastRecalledUtc: ParseDate(reader.GetString(7)),
            RecallCount: reader.GetInt32(8));

    /// <summary>
    /// Lowercases and splits text into alphanumeric tokens of length ≥ 2, deduplicating order-insensitively —
    /// the same tokenizer the skill registry uses, so a row's stored terms and a query tokenize identically.
    /// </summary>
    private static IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text))
            yield break;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool isWordChar = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWordChar)
            {
                if (start < 0)
                    start = i;
            }
            else if (start >= 0)
            {
                string token = text.Substring(start, i - start).ToLowerInvariant();
                start = -1;
                if (token.Length >= 2 && seen.Add(token))
                    yield return token;
            }
        }
    }
}
