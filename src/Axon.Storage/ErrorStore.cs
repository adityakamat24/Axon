using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Axon.Storage;

/// <summary>One recorded failure surfaced to the user (Command Center error inbox, workstream W1).</summary>
/// <param name="Id">Auto-increment row id (stable reference for retry/dismiss).</param>
/// <param name="TsUtc">When it happened.</param>
/// <param name="Source">Short origin tag ("tool:web_search", "companion", "reasoning", …).</param>
/// <param name="Message">The human-readable failure line.</param>
/// <param name="RetryText">The original request to re-submit ('' when the failure isn't retryable).</param>
/// <param name="Dismissed">True once the user cleared this row.</param>
public sealed record ErrorRecord(long Id, DateTime TsUtc, string Source, string Message, string RetryText, bool Dismissed);

/// <summary>
/// SQLite-backed store for the Command Center ERROR INBOX over the <c>errors</c> table created by
/// <see cref="AxonDatabase"/> (workstream W1). Mirrors <see cref="ClipboardHistoryStore"/>'s posture exactly:
/// every access goes through the serialized <see cref="AxonDatabase.WithConnection{T}"/>, dates round-trip as
/// ISO-8601 UTC strings, and every write bounds the table so it can never grow without bound.
///
/// <para><b>Bounds (a count AND a size bound).</b> Each field is capped on write (<see cref="MaxSourceChars"/> /
/// <see cref="MaxMessageChars"/> / <see cref="MaxRetryChars"/> — the SIZE bound), and every insert prunes the
/// oldest rows past <see cref="MaxEntries"/> (the COUNT bound). Text never leaves this local database.</para>
///
/// <para>Island error toasts vanish in ~2.8s; this table is the durable surface so a failure can still be
/// found, retried (re-submitting <see cref="ErrorRecord.RetryText"/>), and dismissed after the toast is gone.</para>
/// </summary>
public sealed class ErrorStore
{
    /// <summary>Hard cap on total rows — oldest rows are pruned past this on every write.</summary>
    public const int MaxEntries = 500;

    /// <summary>Hard cap on a source tag.</summary>
    public const int MaxSourceChars = 120;

    /// <summary>Hard cap on a failure message (~4 KB).</summary>
    public const int MaxMessageChars = 4_000;

    /// <summary>Hard cap on the stored retry request (~8 KB).</summary>
    public const int MaxRetryChars = 8_000;

    private readonly AxonDatabase _database;

    public ErrorStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>
    /// Records one failure. Caps every field, inserts, then prunes the oldest rows past <see cref="MaxEntries"/>.
    /// Returns the new row id. An empty <paramref name="message"/> is dropped (returns 0).
    /// </summary>
    public Task<long> RecordAsync(string source, string message, string? retryText, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string msg = Cap((message ?? "").Trim(), MaxMessageChars);
        if (msg.Length == 0) return Task.FromResult(0L);
        string src = Cap((source ?? "").Trim(), MaxSourceChars);
        string retry = Cap((retryText ?? "").Trim(), MaxRetryChars);

        long id = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO errors (ts_utc, source, message, retry_text, dismissed)
                    VALUES ($ts, $src, $msg, $retry, 0);
                    """;
                insert.Parameters.AddWithValue("$ts", DateString(DateTime.UtcNow));
                insert.Parameters.AddWithValue("$src", src);
                insert.Parameters.AddWithValue("$msg", msg);
                insert.Parameters.AddWithValue("$retry", retry);
                insert.ExecuteNonQuery();
            }

            long rowId;
            using (var idCmd = conn.CreateCommand())
            {
                idCmd.Transaction = tx;
                idCmd.CommandText = "SELECT last_insert_rowid();";
                rowId = Convert.ToInt64(idCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            PruneOldestBeyondCap(conn, tx, MaxEntries);
            tx.Commit();
            return rowId;
        });

        return Task.FromResult(id);
    }

    /// <summary>Active (non-dismissed) errors, newest first, capped at <paramref name="limit"/>.</summary>
    public Task<IReadOnlyList<ErrorRecord>> ListActiveAsync(int limit = 100, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 100;

        IReadOnlyList<ErrorRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, ts_utc, source, message, retry_text, dismissed FROM errors " +
                "WHERE dismissed = 0 ORDER BY id DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadAll(cmd);
        });

        return Task.FromResult(rows);
    }

    /// <summary>Looks up one error by id (the Retry path needs its <see cref="ErrorRecord.RetryText"/>). Null when absent.</summary>
    public Task<ErrorRecord?> GetAsync(long id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ErrorRecord? result = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, ts_utc, source, message, retry_text, dismissed FROM errors WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRow(reader) : (ErrorRecord?)null;
        });
        return Task.FromResult(result);
    }

    /// <summary>Marks one error dismissed (it drops out of <see cref="ListActiveAsync"/>). True when a row changed.</summary>
    public Task<bool> DismissAsync(long id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool changed = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE errors SET dismissed = 1 WHERE id = $id AND dismissed = 0;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        });
        return Task.FromResult(changed);
    }

    /// <summary>Dismisses every active error at once ("clear all"). Returns the number of rows changed.</summary>
    public Task<int> DismissAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int n = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE errors SET dismissed = 1 WHERE dismissed = 0;";
            return cmd.ExecuteNonQuery();
        });
        return Task.FromResult(n);
    }

    /// <summary>
    /// Cross-store search hook (unified Command Center search): active errors whose message/source matches,
    /// newest first, bounded. With no query returns recent active errors.
    /// </summary>
    public Task<IReadOnlyList<ErrorRecord>> SearchAsync(string? query, int limit = 20, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 20;

        IReadOnlyList<ErrorRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText =
                    "SELECT id, ts_utc, source, message, retry_text, dismissed FROM errors " +
                    "WHERE dismissed = 0 ORDER BY id DESC LIMIT $limit;";
            }
            else
            {
                cmd.CommandText =
                    "SELECT id, ts_utc, source, message, retry_text, dismissed FROM errors " +
                    "WHERE dismissed = 0 AND (message LIKE $like ESCAPE '\\' OR source LIKE $like ESCAPE '\\') " +
                    "ORDER BY id DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(query.Trim()) + "%");
            }
            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadAll(cmd);
        });

        return Task.FromResult(rows);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static void PruneOldestBeyondCap(SqliteConnection conn, SqliteTransaction tx, int cap)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = "SELECT COUNT(*) FROM errors;";
        long count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count <= cap) return;

        int excess = (int)(count - cap);
        using var pruneCmd = conn.CreateCommand();
        pruneCmd.Transaction = tx;
        pruneCmd.CommandText =
            "DELETE FROM errors WHERE id IN (SELECT id FROM errors ORDER BY id ASC LIMIT $excess);";
        pruneCmd.Parameters.AddWithValue("$excess", excess);
        pruneCmd.ExecuteNonQuery();
    }

    private static IReadOnlyList<ErrorRecord> ReadAll(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var list = new List<ErrorRecord>();
        while (reader.Read())
            list.Add(ReadRow(reader));
        return list;
    }

    private static ErrorRecord ReadRow(SqliteDataReader reader) => new(
        Id: reader.GetInt64(0),
        TsUtc: ParseDate(reader.GetString(1)),
        Source: reader.GetString(2),
        Message: reader.GetString(3),
        RetryText: reader.GetString(4),
        Dismissed: reader.GetInt32(5) != 0);

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}

/// <summary>
/// Fire-and-forget facade over <see cref="ErrorStore"/> for the CAPTURE points (orchestrator pipeline errors,
/// tool failures, companion feedback). <see cref="Record"/> never blocks or throws onto the caller's path — the
/// durable write runs on a background task that swallows its own errors — so wiring it into a hot path is safe.
/// A live Command Center subscribes to <see cref="Recorded"/> to refresh its inbox (self-marshal to the UI thread).
/// </summary>
public sealed class ErrorInbox
{
    private readonly ErrorStore _store;

    /// <summary>Raised (on a background thread) after a record is durably written — a live inbox re-reads on it.</summary>
    public event Action? Recorded;

    public ErrorInbox(ErrorStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>
    /// Durably records a surfaced failure without blocking the caller. <paramref name="retryText"/> is the
    /// original request that can be re-submitted (null/empty ⇒ not retryable).
    /// </summary>
    public void Record(string source, string message, string? retryText = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _store.RecordAsync(source, message, retryText).ConfigureAwait(false);
                Recorded?.Invoke();
            }
            catch (Exception ex)
            {
                Axon.Core.Logger.Log($"[ErrorInbox] record failed: {ex.Message}");
            }
        });
    }
}
