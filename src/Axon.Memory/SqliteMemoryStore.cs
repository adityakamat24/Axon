using System.Globalization;
using Axon.Core;
using Axon.FastPath;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Memory;

/// <summary>
/// SQLite-backed persistent memory store (AXON_PRD.md §14), implementing <see cref="IMemoryStore"/> over the
/// <c>memories</c> table created by <see cref="AxonDatabase"/>. Mirrors <c>SqliteSkillRegistry</c> exactly:
/// all access goes through <see cref="AxonDatabase.WithConnection{T}"/> (serialized), retrieval is lexical via
/// a precomputed <c>search_terms</c> column + term-overlap scoring, and ISO-8601 round-trip dates.
///
/// <para>When an <see cref="IUtteranceEmbedder"/> is supplied, <see cref="SearchAsync"/> BLENDS cosine
/// similarity with the lexical score (60% semantic + 40% lexical — see <see cref="SemanticWeight"/> /
/// <see cref="LexicalWeight"/>). Embedding blobs are stored in the <c>embedding_blob</c> column (float32 LE,
/// 384 dims = 1536 bytes), computed on write, and lazily back-filled on read for legacy rows. The store
/// DEGRADES GRACEFULLY to lexical-only when no embedder is available — behavior is byte-identical to the
/// pre-embedder version in that case.</para>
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

    // ── Blend weights for semantic + lexical search ──────────────────────────
    /// <summary>
    /// Weight of the cosine-similarity (semantic) score in the blended recall ranking.
    /// Complement is <see cref="LexicalWeight"/>. Only used when an embedder is available.
    /// Public so SessionStore (Axon.App) can reuse the same constants.
    /// </summary>
    public const double SemanticWeight = 0.6;

    /// <summary>
    /// Weight of the lexical term-overlap score in the blended recall ranking.
    /// Complement is <see cref="SemanticWeight"/>. Used for both pure-lexical and blended modes.
    /// Public so SessionStore (Axon.App) can reuse the same constants.
    /// </summary>
    public const double LexicalWeight = 0.4;

    private readonly AxonDatabase _database;
    private readonly IUtteranceEmbedder? _embedder;

    /// <summary>
    /// Constructs a memory store without a semantic embedder (lexical-only recall).
    /// </summary>
    public SqliteMemoryStore(AxonDatabase database) : this(database, null) { }

    /// <summary>
    /// Constructs a memory store with an optional semantic embedder.
    /// When <paramref name="embedder"/> is non-null, <see cref="SearchAsync"/> blends cosine similarity
    /// with the lexical score and embeddings are persisted on write / lazily back-filled on read.
    /// When null, behavior is identical to the lexical-only constructor.
    /// </summary>
    public SqliteMemoryStore(AxonDatabase database, IUtteranceEmbedder? embedder)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _embedder = embedder;
    }

    /// <inheritdoc />
    public Task UpsertAsync(MemoryRecord memory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ct.ThrowIfCancellationRequested();

        string searchTerms = string.Join(' ', Tokenize(memory.Content));
        byte[]? embeddingBlob = _embedder is not null
            ? FloatsToBlob(_embedder.Embed(memory.Content))
            : null;

        _database.WithConnection(conn =>
        {
            using var upsert = conn.CreateCommand();
            upsert.CommandText = """
                INSERT INTO memories
                    (id, content, origin, source_ref, pinned, created_utc, updated_utc,
                     last_recalled_utc, recall_count, search_terms, embedding_blob)
                VALUES
                    ($id, $content, $origin, $source, $pinned, $created, $updated,
                     $recalled, $count, $terms, $emb)
                ON CONFLICT(id) DO UPDATE SET
                    content           = excluded.content,
                    origin            = excluded.origin,
                    source_ref        = excluded.source_ref,
                    pinned            = excluded.pinned,
                    created_utc       = excluded.created_utc,
                    updated_utc       = excluded.updated_utc,
                    last_recalled_utc = excluded.last_recalled_utc,
                    recall_count      = excluded.recall_count,
                    search_terms      = excluded.search_terms,
                    embedding_blob    = COALESCE(excluded.embedding_blob, embedding_blob);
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
            upsert.Parameters.AddWithValue("$emb", embeddingBlob is not null ? (object)embeddingBlob : DBNull.Value);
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

        // Compute the query embedding ONCE outside the connection callback (may involve ONNX inference).
        // Null when no embedder is available — degrades gracefully to lexical-only mode.
        float[]? queryEmbedding = null;
        if (_embedder is not null && !string.IsNullOrWhiteSpace(query))
        {
            float[] emb = _embedder.Embed(query);
            if (emb.Length > 0)
                queryEmbedding = emb;
        }

        IReadOnlyList<MemoryRecord> top = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumnsWithEmb + OriginWhere(originFilter) + " ORDER BY updated_utc DESC;";
            AddOriginParam(cmd, originFilter);
            using var reader = cmd.ExecuteReader();

            // No query terms AND no embedding ⇒ "list" mode: return the most-recent rows up to k.
            // Otherwise rank by blended score (semantic + lexical), recency as the deterministic tie-break.
            var scored = new List<(double Score, int Order, MemoryRecord Record)>();
            int order = 0;
            while (reader.Read())
            {
                var (record, storedBlob) = ReadRecordWithEmb(reader, conn, _embedder);
                double score;

                if (queryTerms.Count == 0 && queryEmbedding is null)
                {
                    score = 1; // list mode — keep recency order
                    scored.Add((score, order++, record));
                    continue;
                }

                // ── Lexical component ──────────────────────────────────────────
                double lexical = 0;
                if (queryTerms.Count > 0)
                {
                    var terms = new HashSet<string>(Tokenize(record.Content), StringComparer.Ordinal);
                    foreach (var t in queryTerms)
                        if (terms.Contains(t)) lexical += 1.0 / queryTerms.Count; // normalise to [0,1]
                }

                // ── Semantic component ─────────────────────────────────────────
                double semantic = 0;
                if (queryEmbedding is not null && storedBlob is not null)
                {
                    float[] stored = BlobToFloats(storedBlob);
                    if (stored.Length == queryEmbedding.Length)
                        semantic = CosineSimilarity(queryEmbedding, stored);
                }

                // ── Blend ──────────────────────────────────────────────────────
                // When the embedder is available: blend 60% semantic + 40% lexical.
                // When no embedding for this row yet (null blob): pure lexical — same as pre-embedder.
                // When no embedder at all (queryEmbedding null): pure lexical — identical legacy behavior.
                if (queryEmbedding is not null && storedBlob is not null)
                    score = SemanticWeight * semantic + LexicalWeight * lexical;
                else
                    score = lexical;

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

    // Extended projection that also fetches the embedding blob for semantic blending in SearchAsync.
    private const string SelectColumnsWithEmb =
        "SELECT id, content, origin, source_ref, pinned, created_utc, updated_utc, last_recalled_utc, recall_count, embedding_blob FROM memories";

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
    /// Materializes a <see cref="MemoryRecord"/> plus its raw embedding blob from a
    /// <see cref="SelectColumnsWithEmb"/> row. When the blob is null and an embedder is supplied,
    /// lazily computes and persists the embedding (back-fill for legacy rows).
    /// </summary>
    private static (MemoryRecord Record, byte[]? EmbeddingBlob) ReadRecordWithEmb(
        SqliteDataReader reader, SqliteConnection conn, IUtteranceEmbedder? embedder)
    {
        var record = new MemoryRecord(
            Id: reader.GetString(0),
            Content: reader.GetString(1),
            Origin: ParseOrigin(reader.GetString(2)),
            SourceRef: reader.GetString(3),
            Pinned: reader.GetInt32(4) != 0,
            CreatedUtc: ParseDate(reader.GetString(5)),
            UpdatedUtc: ParseDate(reader.GetString(6)),
            LastRecalledUtc: ParseDate(reader.GetString(7)),
            RecallCount: reader.GetInt32(8));

        byte[]? blob = reader.IsDBNull(9) ? null : (byte[])reader.GetValue(9);

        // Lazy back-fill: if the embedding is missing AND we have an embedder, compute + persist it now.
        if (blob is null && embedder is not null)
        {
            try
            {
                float[] emb = embedder.Embed(record.Content);
                if (emb.Length > 0)
                {
                    blob = FloatsToBlob(emb);
                    using var upd = conn.CreateCommand();
                    upd.CommandText = "UPDATE memories SET embedding_blob = $emb WHERE id = $id;";
                    upd.Parameters.AddWithValue("$emb", blob);
                    upd.Parameters.AddWithValue("$id", record.Id);
                    upd.ExecuteNonQuery();
                }
            }
            catch
            {
                blob = null; // back-fill failure is non-fatal — lexical only for this row
            }
        }

        return (record, blob);
    }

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

    // ── Embedding blob helpers ───────────────────────────────────────────────
    // Public so SessionStore (in Axon.App) can reuse these without duplicating the bit-conversion logic.

    /// <summary>Serialises a float32 array as little-endian bytes (the column wire format).</summary>
    public static byte[] FloatsToBlob(float[] floats)
    {
        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    /// <summary>Deserialises a blob produced by <see cref="FloatsToBlob"/> back into float32.</summary>
    public static float[] BlobToFloats(byte[] blob)
    {
        var floats = new float[blob.Length / sizeof(float)];
        Buffer.BlockCopy(blob, 0, floats, 0, blob.Length);
        return floats;
    }

    /// <summary>Dot-product cosine similarity between two unit-normalised vectors (MiniLM output is L2-normalised).</summary>
    public static float CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0f;
        float dot = 0f, na = 0f, nb = 0f;
        for (int i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        float denom = MathF.Sqrt(na) * MathF.Sqrt(nb);
        return denom < 1e-8f ? 0f : dot / denom;
    }
}
