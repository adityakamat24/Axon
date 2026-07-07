using System.Text.Json;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Skills;

/// <summary>
/// SQLite-backed persistent skill store (AXON_PRD.md §10), implementing <see cref="ISkillRegistry"/>
/// over the <c>skills</c> table created by <see cref="AxonDatabase"/>.
///
/// <para><b>v1 retrieval is lexical.</b> Anthropic ships no embeddings API, so semantic recall is a
/// noted future upgrade; for now each row carries a precomputed <c>search_terms</c> column (lowercased,
/// tokenized <c>name</c> + <c>description</c>) and <see cref="SearchAsync"/> ranks candidates by
/// term-overlap with the query, weighting name matches higher. The schema still carries
/// <c>embedding_model</c> / <c>embedding_dim</c> so a later switch to ONNX embeddings is detectable;
/// this implementation persists the sentinel pair <see cref="LexicalModelId"/> / dim <c>0</c>.</para>
///
/// <para><b>Identity vs. name.</b> A skill is keyed by its opaque <see cref="SkillRecord.Id"/>; the
/// human-facing <see cref="SkillRecord.Name"/> is <c>UNIQUE</c> and is the handle the model calls. An
/// upsert with an existing id updates that row in place (no duplicate); an upsert whose <c>name</c> is
/// already taken by a <em>different</em> id is rejected with a clear <see cref="InvalidOperationException"/>
/// rather than violating the UNIQUE constraint with an opaque SQLite error.</para>
///
/// <para>All database access goes through <see cref="AxonDatabase.WithConnection{T}"/>, mirroring
/// <c>SqliteAuditLog</c>'s serialization + access style.</para>
/// </summary>
public sealed class SqliteSkillRegistry : ISkillRegistry
{
    /// <summary>Sentinel embedding-model id persisted while retrieval is lexical (no real embeddings).</summary>
    public const string LexicalModelId = "lexical-v1";

    /// <summary>Embedding dimension while retrieval is lexical (no vectors stored).</summary>
    public const int LexicalDim = 0;

    private readonly AxonDatabase _database;

    public SqliteSkillRegistry(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public Task UpsertAsync(SkillRecord skill, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ct.ThrowIfCancellationRequested();

        string scopeJson = JsonSerializer.Serialize(skill.Scope);
        string searchTerms = string.Join(' ', Tokenize(skill.Name + " " + skill.Description));
        string lastVerified = skill.LastVerified.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        _database.WithConnection(conn =>
        {
            // Reject a name that already belongs to a DIFFERENT id before we touch the row, so the caller
            // gets an actionable message instead of a raw UNIQUE-constraint failure. The read + write run
            // inside one serialized callback, so no other writer can claim the name in between.
            using (var nameCheck = conn.CreateCommand())
            {
                nameCheck.CommandText = "SELECT id FROM skills WHERE name = $name LIMIT 1;";
                nameCheck.Parameters.AddWithValue("$name", skill.Name);
                if (nameCheck.ExecuteScalar() is string existingId &&
                    !string.Equals(existingId, skill.Id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"A different skill (id '{existingId}') already uses the name '{skill.Name}'.");
                }
            }

            using var upsert = conn.CreateCommand();
            upsert.CommandText = """
                INSERT INTO skills
                    (id, name, description, io_signature, scope_json, code_body, version,
                     content_hash, last_verified, embedding_model, embedding_dim, search_terms, kind)
                VALUES
                    ($id, $name, $description, $io, $scope, $code, $version,
                     $hash, $verified, $model, $dim, $terms, $kind)
                ON CONFLICT(id) DO UPDATE SET
                    name            = excluded.name,
                    description     = excluded.description,
                    io_signature    = excluded.io_signature,
                    scope_json      = excluded.scope_json,
                    code_body       = excluded.code_body,
                    version         = excluded.version,
                    content_hash    = excluded.content_hash,
                    last_verified   = excluded.last_verified,
                    embedding_model = excluded.embedding_model,
                    embedding_dim   = excluded.embedding_dim,
                    search_terms    = excluded.search_terms,
                    kind            = excluded.kind;
                """;
            upsert.Parameters.AddWithValue("$id", skill.Id);
            upsert.Parameters.AddWithValue("$name", skill.Name);
            upsert.Parameters.AddWithValue("$description", skill.Description);
            upsert.Parameters.AddWithValue("$io", skill.IoSignature);
            upsert.Parameters.AddWithValue("$scope", scopeJson);
            upsert.Parameters.AddWithValue("$code", skill.CodeBody);
            upsert.Parameters.AddWithValue("$version", skill.Version);
            upsert.Parameters.AddWithValue("$hash", skill.ContentHash);
            upsert.Parameters.AddWithValue("$verified", lastVerified);
            upsert.Parameters.AddWithValue("$model", skill.EmbeddingModelId);
            upsert.Parameters.AddWithValue("$dim", skill.EmbeddingDim);
            upsert.Parameters.AddWithValue("$terms", searchTerms);
            upsert.Parameters.AddWithValue("$kind", skill.Kind);
            upsert.ExecuteNonQuery();
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<SkillRecord?> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ct.ThrowIfCancellationRequested();

        SkillRecord? record = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + " WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRecord(reader) : null;
        });

        return Task.FromResult(record);
    }

    /// <summary>
    /// The persisted skill with this exact (ordinal, case-sensitive) name, or null if none. Used by the EDIT
    /// path to resolve the target skill deterministically (not via fuzzy search). Not on
    /// <see cref="ISkillRegistry"/> — only the lifecycle owner needs an exact-name lookup.
    /// </summary>
    public Task<SkillRecord?> GetByNameAsync(string name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ct.ThrowIfCancellationRequested();

        SkillRecord? record = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + " WHERE name = $name LIMIT 1;";
            cmd.Parameters.AddWithValue("$name", name);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRecord(reader) : null;
        });

        return Task.FromResult(record);
    }

    /// <summary>
    /// Permanently removes the skill with this exact (ordinal, case-sensitive) name; returns true if a row was
    /// deleted. Used by the DELETE lifecycle so a wrong/obsolete skill stops loading on the next startup. Not on
    /// <see cref="ISkillRegistry"/> — only the lifecycle owner deletes.
    /// </summary>
    public Task<bool> DeleteAsync(string name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ct.ThrowIfCancellationRequested();

        bool removed = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM skills WHERE name = $name;";
            cmd.Parameters.AddWithValue("$name", name);
            return cmd.ExecuteNonQuery() > 0;
        });

        return Task.FromResult(removed);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SkillRecord>> SearchAsync(string query, int k, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        if (k <= 0)
            return Task.FromResult<IReadOnlyList<SkillRecord>>(Array.Empty<SkillRecord>());

        var queryTerms = new HashSet<string>(Tokenize(query), StringComparer.Ordinal);
        if (queryTerms.Count == 0)
            return Task.FromResult<IReadOnlyList<SkillRecord>>(Array.Empty<SkillRecord>());

        IReadOnlyList<SkillRecord> top = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + ";";
            using var reader = cmd.ExecuteReader();

            // Score every row by lexical term-overlap, then take the top k. A query term that hits the
            // name is worth more than one that only hits the description, so a skill literally called for
            // by the request outranks one that merely mentions the words in passing.
            var scored = new List<(double Score, SkillRecord Record)>();
            while (reader.Read())
            {
                var record = ReadRecord(reader);
                var nameTerms = new HashSet<string>(Tokenize(record.Name), StringComparer.Ordinal);
                var allTerms = new HashSet<string>(Tokenize(record.Name + " " + record.Description), StringComparer.Ordinal);

                double score = 0;
                foreach (var term in queryTerms)
                {
                    if (nameTerms.Contains(term))
                        score += NameTermWeight;
                    else if (allTerms.Contains(term))
                        score += DescriptionTermWeight;
                }

                if (score > 0)
                    scored.Add((score, record));
            }

            return (IReadOnlyList<SkillRecord>)scored
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Record.Name, StringComparer.Ordinal) // stable, deterministic tie-break
                .Take(k)
                .Select(s => s.Record)
                .ToList();
        });

        return Task.FromResult(top);
    }

    /// <summary>
    /// Every persisted skill, ordered by name. Used at startup to re-register approved skills as live
    /// <c>SkillTool</c>s (after verifying each trust-pin); not part of <see cref="ISkillRegistry"/>
    /// because the model never needs to enumerate the whole store.
    /// </summary>
    public Task<IReadOnlyList<SkillRecord>> GetAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<SkillRecord> all = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + " ORDER BY name ASC;";
            using var reader = cmd.ExecuteReader();

            var records = new List<SkillRecord>();
            while (reader.Read())
                records.Add(ReadRecord(reader));
            return (IReadOnlyList<SkillRecord>)records;
        });

        return Task.FromResult(all);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    /// <summary>A name-term match counts for this much when ranking; see <see cref="SearchAsync"/>.</summary>
    private const double NameTermWeight = 3.0;

    /// <summary>A description-only term match counts for this much when ranking.</summary>
    private const double DescriptionTermWeight = 1.0;

    /// <summary>The fixed column projection shared by <see cref="GetAsync"/>/<see cref="SearchAsync"/>/<see cref="GetAllAsync"/>.</summary>
    private const string SelectColumns =
        "SELECT id, name, description, io_signature, scope_json, code_body, version, " +
        "content_hash, last_verified, embedding_model, embedding_dim, kind FROM skills";

    /// <summary>Materializes a <see cref="SkillRecord"/> from a reader positioned on a <see cref="SelectColumns"/> row.</summary>
    private static SkillRecord ReadRecord(SqliteDataReader reader)
    {
        string scopeJson = reader.GetString(4);
        var scope = JsonSerializer.Deserialize<CapabilityScope>(scopeJson)
                    ?? throw new InvalidOperationException("Stored skill has a null/unparsable capability scope.");

        return new SkillRecord(
            Id: reader.GetString(0),
            Name: reader.GetString(1),
            Description: reader.GetString(2),
            IoSignature: reader.GetString(3),
            Scope: scope,
            CodeBody: reader.GetString(5),
            Version: reader.GetInt32(6),
            ContentHash: reader.GetString(7),
            LastVerified: DateTime.Parse(
                reader.GetString(8),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind),
            EmbeddingModelId: reader.GetString(9),
            EmbeddingDim: reader.GetInt32(10),
            Kind: reader.GetString(11));
    }

    /// <summary>
    /// Lowercases and splits text into alphanumeric tokens of length ≥ 2, deduplicating order-insensitively.
    /// Used both to precompute a row's <c>search_terms</c> and to tokenize a query at search time, so the
    /// two sides always agree on what a "term" is.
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
