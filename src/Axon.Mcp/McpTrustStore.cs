using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Mcp;

// ── Trust model ───────────────────────────────────────────────────────────────
//
// Rug-pull defense: before bridging an MCP tool we record the SHA-256 of
//   (name + "\0" + description + "\0" + canonical-input-schema JSON)
// and compare against the persisted approved hash.
//
// TrustState semantics:
//   New     — never seen before; the wiring layer must show a consent dialog.
//   Trusted — previously approved and hash still matches.
//   Changed — previously approved but the hash no longer matches (possible rug pull).
//
// The Changed state triggers re-consent with a human-readable diff summary that the
// McpManager surfaces as a PendingApproval item.

/// <summary>The trust status of a server+tool pair.</summary>
public enum TrustState { New, Trusted, Changed }

/// <summary>
/// Records and verifies per-tool trust pins (SHA-256 over name+description+schema).
/// Two implementations: <see cref="SqliteMcpTrustStore"/> for production and
/// <see cref="InMemoryMcpTrustStore"/> for tests.
/// </summary>
public interface IMcpTrustStore
{
    /// <summary>
    /// Checks the trust state for a specific server+tool.
    /// Returns <see cref="TrustState.New"/> if never approved, <see cref="TrustState.Trusted"/>
    /// if the hash matches the stored approval, or <see cref="TrustState.Changed"/> if the hash
    /// differs from the stored approval.
    /// </summary>
    TrustState Check(string serverName, string toolName, string hash);

    /// <summary>
    /// Approves (or re-approves after a change) a server+tool with the given hash.
    /// Subsequent <see cref="Check"/> calls with the same hash will return <see cref="TrustState.Trusted"/>.
    /// </summary>
    void Approve(string serverName, string toolName, string hash);
}

/// <summary>
/// Computes the trust hash for an MCP tool.
/// SHA-256( UTF-8( name + "\0" + description + "\0" + canonicalInputSchemaJson ) )
/// returned as lowercase hex.
/// </summary>
public static class McpTrustHash
{
    private static readonly JsonSerializerOptions CanonicalOpts = new()
    {
        WriteIndented = false,
    };

    /// <summary>Computes the trust hash for an MCP tool descriptor.</summary>
    public static string Compute(string name, string description, JsonElement inputSchema)
    {
        // Canonical schema: re-serialise to compact JSON so whitespace differences don't cause spurious
        // Changed states (the schema may arrive formatted differently from different SDK versions).
        string schemaJson;
        try
        {
            schemaJson = inputSchema.ValueKind == JsonValueKind.Undefined || inputSchema.ValueKind == JsonValueKind.Null
                ? "{}"
                : JsonSerializer.Serialize(inputSchema, CanonicalOpts);
        }
        catch
        {
            schemaJson = "{}";
        }

        string payload = $"{name}\0{description ?? string.Empty}\0{schemaJson}";
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Produces a human-readable diff summary for Changed-state re-consent UX.</summary>
    public static string DiffSummary(
        string toolName,
        string? oldDescription, JsonElement oldSchema,
        string? newDescription, JsonElement newSchema)
    {
        var sb = new StringBuilder();
        sb.Append($"Tool \"{toolName}\" has changed since last approval:");

        if (!string.Equals(oldDescription ?? string.Empty, newDescription ?? string.Empty, StringComparison.Ordinal))
        {
            sb.AppendLine();
            sb.Append($"  Description was: {Truncate(oldDescription, 120)}");
            sb.AppendLine();
            sb.Append($"  Description now: {Truncate(newDescription, 120)}");
        }

        string oldSch = JsonSchemaCompact(oldSchema);
        string newSch = JsonSchemaCompact(newSchema);
        if (!string.Equals(oldSch, newSch, StringComparison.Ordinal))
        {
            sb.AppendLine();
            sb.Append($"  Input schema changed (was {oldSch.Length} chars, now {newSch.Length} chars).");
        }

        return sb.ToString();
    }

    private static string? Truncate(string? s, int max) =>
        s is null ? "(null)" : s.Length <= max ? s : s[..max] + "…";

    private static string JsonSchemaCompact(JsonElement el)
    {
        try { return JsonSerializer.Serialize(el, CanonicalOpts); }
        catch { return "{}"; }
    }
}

// ── SQLite implementation ─────────────────────────────────────────────────────

/// <summary>
/// SQLite-backed trust store following the patterns in <see cref="AxonDatabase"/> (same
/// <c>WithConnection</c> serialisation, idempotent migration via the EnsureColumn pattern).
///
/// <para>The <c>mcp_trust</c> table is added to the shared <see cref="AxonDatabase"/> with a
/// minimal additive migration so we do not need a separate SQLite file.</para>
/// </summary>
public sealed class SqliteMcpTrustStore : IMcpTrustStore
{
    private readonly AxonDatabase _database;

    public SqliteMcpTrustStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        Migrate();
    }

    // ── IMcpTrustStore ────────────────────────────────────────────────────────

    public TrustState Check(string serverName, string toolName, string hash)
    {
        string? stored = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT hash FROM mcp_trust WHERE server_name = $s AND tool_name = $t LIMIT 1;";
            cmd.Parameters.AddWithValue("$s", serverName);
            cmd.Parameters.AddWithValue("$t", toolName);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? reader.GetString(0) : null;
        });

        if (stored is null) return TrustState.New;
        return string.Equals(stored, hash, StringComparison.Ordinal) ? TrustState.Trusted : TrustState.Changed;
    }

    public void Approve(string serverName, string toolName, string hash)
    {
        _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO mcp_trust (server_name, tool_name, hash, approved_utc)
                VALUES ($s, $t, $h, $ts)
                ON CONFLICT(server_name, tool_name) DO UPDATE SET
                    hash        = excluded.hash,
                    approved_utc = excluded.approved_utc;
                """;
            cmd.Parameters.AddWithValue("$s", serverName);
            cmd.Parameters.AddWithValue("$t", toolName);
            cmd.Parameters.AddWithValue("$h", hash);
            cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        });
    }

    // ── Migration ─────────────────────────────────────────────────────────────

    private void Migrate()
    {
        _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS mcp_trust (
                        server_name  TEXT NOT NULL,
                        tool_name    TEXT NOT NULL,
                        hash         TEXT NOT NULL,
                        approved_utc TEXT NOT NULL,
                        PRIMARY KEY (server_name, tool_name)
                    );
                    """;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        });
    }
}

// ── In-memory implementation (tests) ─────────────────────────────────────────

/// <summary>
/// Thread-safe in-memory trust store for offline tests.
/// State is local to the instance and not persisted.
/// </summary>
public sealed class InMemoryMcpTrustStore : IMcpTrustStore
{
    private readonly Dictionary<(string server, string tool), string> _store = new();
    private readonly object _lock = new();

    public TrustState Check(string serverName, string toolName, string hash)
    {
        lock (_lock)
        {
            if (!_store.TryGetValue((serverName, toolName), out var stored))
                return TrustState.New;
            return string.Equals(stored, hash, StringComparison.Ordinal) ? TrustState.Trusted : TrustState.Changed;
        }
    }

    public void Approve(string serverName, string toolName, string hash)
    {
        lock (_lock)
            _store[(serverName, toolName)] = hash;
    }
}
