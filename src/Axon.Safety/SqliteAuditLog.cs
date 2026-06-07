using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Safety;

/// <summary>
/// Tamper-evident, hash-chained append-only audit log (AXON_PRD.md §12 layer 6),
/// backed by the <c>audit</c> table created by <see cref="AxonDatabase"/>.
///
/// <para><b>Chain construction.</b> Each row commits to the row before it via
/// <c>prev_hash</c>, which is the previous row's <c>hmac</c> (the genesis row, written into an
/// empty table, uses a <c>prev_hash</c> of 64 ASCII '0' characters). For a given row we compute:</para>
/// <list type="number">
///   <item><c>record_hash = SHA256( canonical || prev_hash )</c> as lowercase hex, where
///         <c>canonical</c> is the deterministic field encoding documented below and both operands
///         are UTF-8 byte sequences.</item>
///   <item><c>hmac = HMACSHA256( appKey, record_hash )</c> as lowercase hex, where the HMAC message
///         is the UTF-8 bytes of the <c>record_hash</c> hex string.</item>
/// </list>
///
/// <para><b>Canonical serialization.</b> The five content fields are joined, in this fixed order, by a
/// single U+001F (ASCII Unit Separator) delimiter:</para>
/// <code>ts_utc ␟ action ␟ scope ␟ args_sha256 ␟ result</code>
/// <para>U+001F is chosen because it is a control character that cannot legitimately appear in any of
/// the textual fields, so the encoding is unambiguous (no field can forge a delimiter). <c>ts_utc</c>
/// is the round-trip ("O") representation of a UTC <see cref="DateTime"/>, so it survives the
/// SQLite TEXT round-trip byte-for-byte. <b>The autoincrement <c>seq</c> is deliberately NOT part of
/// the hash</b>: it is assigned by the database at INSERT time and is not known when the hash is
/// computed. Ordering and linkage are instead carried entirely by the <c>prev_hash → hmac</c> chain,
/// and <see cref="AppendAsync"/> and <see cref="VerifyChainAsync"/> agree on this exact definition.</para>
///
/// <para><b>Serializability.</b> The read-tail-then-insert step runs inside a single
/// <see cref="AxonDatabase.WithConnection{T}(Func{SqliteConnection,T})"/> callback, which the database
/// serializes behind its connection lock. No two appends can interleave, so the chain tail a writer
/// reads is exactly the row it links to.</para>
/// </summary>
public sealed class SqliteAuditLog : IAuditLog
{
    /// <summary>Genesis link value: the <c>prev_hash</c> of the very first row in an empty table.</summary>
    public const string GenesisPrevHash = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>Field delimiter for the canonical encoding (ASCII Unit Separator, U+001F).</summary>
    private const char FieldSeparator = '';

    private readonly AxonDatabase _database;
    private readonly IAppKeyProvider _appKeyProvider;

    public SqliteAuditLog(AxonDatabase database, IAppKeyProvider appKeyProvider)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(appKeyProvider);
        _database = database;
        _appKeyProvider = appKeyProvider;
    }

    /// <inheritdoc />
    public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(argsSha256);
        ArgumentNullException.ThrowIfNull(result);
        ct.ThrowIfCancellationRequested();

        // Bind the timestamp once and freeze its canonical text so the value we hash is byte-identical
        // to the value we persist (and therefore to what VerifyChainAsync re-reads).
        var tsUtc = DateTime.UtcNow;
        var tsUtcText = tsUtc.ToString("O", CultureInfo.InvariantCulture);

        // Take a defensive copy of the key and zero it as soon as we are done with it.
        byte[] key = _appKeyProvider.GetAuditHmacKey();
        try
        {
            // One serialized critical section: read the chain tail, compute the links, INSERT, and
            // return the assigned seq. The database lock guarantees no interleaving append.
            long seq = _database.WithConnection(conn =>
            {
                string prevHash = ReadTailHmac(conn) ?? GenesisPrevHash;
                string recordHash = ComputeRecordHash(tsUtcText, action, scope, argsSha256, result, prevHash);
                string hmac = ComputeHmac(key, recordHash);

                using var insert = conn.CreateCommand();
                insert.CommandText =
                    "INSERT INTO audit (ts_utc, action, scope, args_sha256, result, prev_hash, hmac) " +
                    "VALUES ($ts, $action, $scope, $args, $result, $prev, $hmac); " +
                    "SELECT last_insert_rowid();";
                insert.Parameters.AddWithValue("$ts", tsUtcText);
                insert.Parameters.AddWithValue("$action", action);
                insert.Parameters.AddWithValue("$scope", scope);
                insert.Parameters.AddWithValue("$args", argsSha256);
                insert.Parameters.AddWithValue("$result", result);
                insert.Parameters.AddWithValue("$prev", prevHash);
                insert.Parameters.AddWithValue("$hmac", hmac);
                return (long)insert.ExecuteScalar()!;
            });

            return Task.FromResult(seq);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <inheritdoc />
    public Task<bool> VerifyChainAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        byte[] key = _appKeyProvider.GetAuditHmacKey();
        try
        {
            bool ok = _database.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT seq, ts_utc, action, scope, args_sha256, result, prev_hash, hmac " +
                    "FROM audit ORDER BY seq ASC;";

                using var reader = cmd.ExecuteReader();
                string expectedPrev = GenesisPrevHash;

                while (reader.Read())
                {
                    string tsUtcText = reader.GetString(1);
                    string action = reader.GetString(2);
                    string scope = reader.GetString(3);
                    string argsSha256 = reader.GetString(4);
                    string result = reader.GetString(5);
                    string storedPrev = reader.GetString(6);
                    string storedHmac = reader.GetString(7);

                    // (1) Chain linkage: this row's prev_hash must equal the previous row's hmac
                    //     (genesis prev_hash for the first row). A break here means a row was
                    //     inserted, deleted, or reordered.
                    if (!FixedTimeEquals(storedPrev, expectedPrev))
                        return false;

                    // (2) Tamper-evidence: recompute the record hash + HMAC over the stored fields.
                    //     Any edit to a content field, prev_hash, or hmac fails one of these checks.
                    string recordHash = ComputeRecordHash(tsUtcText, action, scope, argsSha256, result, storedPrev);
                    string expectedHmac = ComputeHmac(key, recordHash);
                    if (!FixedTimeEquals(storedHmac, expectedHmac))
                        return false;

                    // The next row must chain off this (verified) row's hmac.
                    expectedPrev = storedHmac;
                }

                return true;
            });

            return Task.FromResult(ok);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <inheritdoc />
    public Task<long> CountAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        long count = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM audit;";
            return (long)cmd.ExecuteScalar()!;
        });

        return Task.FromResult(count);
    }

    /// <summary>
    /// Reads up to <paramref name="limit"/> audit rows NEWEST-first (descending seq), optionally only those
    /// strictly BELOW <paramref name="beforeSeq"/> (keyset paging: pass the smallest seq from the previous page
    /// to fetch the next, older page). A READ-ONLY transparency surface for the tray viewer — it does NOT verify
    /// the chain (use <see cref="VerifyChainAsync"/> for that) and never touches the HMAC key. Deliberately on
    /// the CONCRETE class, NOT on <see cref="IAuditLog"/>, so the test fakes stay unaffected. Runs inside one
    /// serialized <c>AxonDatabase.WithConnection</c> callback, so it queues safely behind any live append.
    /// </summary>
    public Task<IReadOnlyList<AuditRecord>> ListAsync(int limit = 200, long? beforeSeq = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit < 0) limit = 0;

        IReadOnlyList<AuditRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            // Same column order as VerifyChainAsync so the reader indices below match exactly.
            cmd.CommandText =
                "SELECT seq, ts_utc, action, scope, args_sha256, result, prev_hash, hmac " +
                "FROM audit " +
                (beforeSeq is null ? "" : "WHERE seq < $before ") +
                "ORDER BY seq DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", limit);
            if (beforeSeq is { } b)
                cmd.Parameters.AddWithValue("$before", b);

            var list = new List<AuditRecord>(Math.Min(limit, 256));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new AuditRecord(
                    Seq: reader.GetInt64(0),
                    // ts_utc is the round-trip ("O") UTC string AppendAsync persisted; parse it back as UTC.
                    TsUtc: DateTime.ParseExact(reader.GetString(1), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    Action: reader.GetString(2),
                    Scope: reader.GetString(3),
                    ArgsSha256: reader.GetString(4),
                    Result: reader.GetString(5),
                    PrevHash: reader.GetString(6),
                    Hmac: reader.GetString(7)));
            }
            return (IReadOnlyList<AuditRecord>)list;
        });

        return Task.FromResult(rows);
    }

    /// <summary>Returns the <c>hmac</c> of the highest-seq (tail) row, or <c>null</c> if the table is empty.</summary>
    private static string? ReadTailHmac(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT hmac FROM audit ORDER BY seq DESC LIMIT 1;";
        var value = cmd.ExecuteScalar();
        return value is string s ? s : null;
    }

    /// <summary>
    /// Deterministic canonical encoding of the content fields, hashed together with the chain link.
    /// <c>record_hash = SHA256( UTF8(canonical) || UTF8(prevHash) )</c>, returned as lowercase hex.
    /// </summary>
    private static string ComputeRecordHash(
        string tsUtcText, string action, string scope, string argsSha256, string result, string prevHash)
    {
        var canonical = string.Join(
            FieldSeparator,
            tsUtcText, action, scope, argsSha256, result);

        // Hash UTF-8(canonical) followed by UTF-8(prevHash). prevHash is a fixed-width hex string,
        // so concatenating it after the U+001F-delimited canonical block stays unambiguous.
        byte[] canonicalBytes = Encoding.UTF8.GetBytes(canonical);
        byte[] prevBytes = Encoding.UTF8.GetBytes(prevHash);

        using var sha = SHA256.Create();
        sha.TransformBlock(canonicalBytes, 0, canonicalBytes.Length, null, 0);
        sha.TransformFinalBlock(prevBytes, 0, prevBytes.Length);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    /// <summary>
    /// <c>hmac = HMACSHA256( key, UTF8(recordHashHex) )</c>, returned as lowercase hex. The HMAC seals
    /// the record hash so that without the DPAPI-protected key an attacker cannot recompute a valid mac
    /// after editing a row.
    /// </summary>
    private static string ComputeHmac(byte[] key, string recordHashHex)
    {
        byte[] message = Encoding.UTF8.GetBytes(recordHashHex);
        byte[] mac = HMACSHA256.HashData(key, message);
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>Constant-time comparison of two hex strings (avoids leaking match position via timing).</summary>
    private static bool FixedTimeEquals(string a, string b)
    {
        byte[] ab = Encoding.ASCII.GetBytes(a);
        byte[] bb = Encoding.ASCII.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ab, bb);
    }
}
