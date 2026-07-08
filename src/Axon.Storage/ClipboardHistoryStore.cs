using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Axon.Storage;

/// <summary>One captured clipboard-text entry.</summary>
public sealed record ClipboardEntryRecord(string Id, string Text, string SourceProcess, DateTime CreatedUtc);

/// <summary>
/// SQLite-backed store for local clipboard TEXT history over the <c>clipboard_history</c> table created by
/// <see cref="AxonDatabase"/> (workstream C2b). Mirrors <see cref="TaskListStore"/>'s posture: every access
/// goes through the serialized <see cref="AxonDatabase.WithConnection{T}"/>, dates round-trip as ISO-8601
/// UTC strings, and text is capped/pruned so the table can never grow without bound.
///
/// <para><b>Privacy/bounds:</b> each entry is capped at <see cref="MaxTextChars"/> chars (~10KB); every write
/// prunes rows older than the caller-supplied retention window AND caps the table at <see cref="MaxEntries"/>
/// (oldest first). The store itself never decides WHETHER to capture (that is the caller's job — see
/// <c>ClipboardHistoryService</c>, which consults the password-manager denylist before ever calling
/// <see cref="AddAsync"/>); it only decides how long to keep what it's given.</para>
///
/// <para><b>Dedupe:</b> <see cref="AddAsync"/> skips the insert (returns false) when the text is IDENTICAL
/// (ordinal) to the most-recently-captured entry — a listener firing twice for the same copy, or the user
/// copying the same text again, never grows the table with duplicate consecutive rows. This is a property of
/// the STORE (survives an app restart), not just the in-memory listener.</para>
/// </summary>
public sealed class ClipboardHistoryStore
{
    /// <summary>Hard cap on total entries — oldest rows are pruned past this.</summary>
    public const int MaxEntries = 500;

    /// <summary>Default retention window (days) when the caller passes a non-positive value.</summary>
    public const int DefaultRetentionDays = 7;

    /// <summary>Hard cap on a single entry's text (~10KB) — a clipboard snippet, not a document.</summary>
    public const int MaxTextChars = 10_000;

    private readonly AxonDatabase _database;

    public ClipboardHistoryStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>
    /// Records one clipboard-text capture. Truncates to <see cref="MaxTextChars"/>, dedupes against the
    /// immediately-previous entry (ordinal text match — returns false, no-op), then prunes rows older than
    /// <paramref name="retentionDays"/> (or <see cref="DefaultRetentionDays"/> when non-positive) AND caps
    /// the table at <see cref="MaxEntries"/> (oldest first). Returns true when a NEW row was inserted.
    /// </summary>
    public Task<bool> AddAsync(string text, string? sourceProcess, int retentionDays, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string norm = NormalizeText(text);
        if (norm.Length == 0) return Task.FromResult(false);
        int days = retentionDays > 0 ? retentionDays : DefaultRetentionDays;
        string proc = (sourceProcess ?? "").Trim();

        bool inserted = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();

            using (var lastCmd = conn.CreateCommand())
            {
                lastCmd.Transaction = tx;
                lastCmd.CommandText = "SELECT text FROM clipboard_history ORDER BY created_utc DESC, rowid DESC LIMIT 1;";
                object? lastText = lastCmd.ExecuteScalar();
                if (lastText is string lastStr && string.Equals(lastStr, norm, StringComparison.Ordinal))
                {
                    tx.Commit(); // read-only no-op; nothing changed
                    return false;
                }
            }

            string id = Guid.NewGuid().ToString("N");
            string createdUtc = DateString(DateTime.UtcNow);
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO clipboard_history (id, text, source_process, created_utc)
                    VALUES ($id, $text, $proc, $created);
                    """;
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$text", norm);
                insert.Parameters.AddWithValue("$proc", proc);
                insert.Parameters.AddWithValue("$created", createdUtc);
                insert.ExecuteNonQuery();
            }

            PruneExpired(conn, tx, days);
            PruneOldestBeyondCap(conn, tx, MaxEntries);

            tx.Commit();
            return true;
        });

        return Task.FromResult(inserted);
    }

    /// <summary>
    /// Recent entries, newest first. With no <paramref name="query"/> returns the most recent
    /// <paramref name="limit"/> entries; otherwise a case-insensitive substring search over entry text.
    /// </summary>
    public Task<IReadOnlyList<ClipboardEntryRecord>> SearchAsync(string? query, int limit = 20, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 20;

        IReadOnlyList<ClipboardEntryRecord> results = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText =
                    "SELECT id, text, source_process, created_utc FROM clipboard_history " +
                    "ORDER BY created_utc DESC, rowid DESC LIMIT $limit;";
            }
            else
            {
                cmd.CommandText =
                    "SELECT id, text, source_process, created_utc FROM clipboard_history WHERE text LIKE $like ESCAPE '\\' " +
                    "ORDER BY created_utc DESC, rowid DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(query.Trim()) + "%");
            }
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            var result = new List<ClipboardEntryRecord>();
            while (reader.Read())
                result.Add(ReadEntry(reader));
            return (IReadOnlyList<ClipboardEntryRecord>)result;
        });

        return Task.FromResult(results);
    }

    /// <summary>Looks up one entry by its exact id (the board tap / restore path). Null when not found.</summary>
    public Task<ClipboardEntryRecord?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ClipboardEntryRecord? result = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, text, source_process, created_utc FROM clipboard_history WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadEntry(reader) : (ClipboardEntryRecord?)null;
        });
        return Task.FromResult(result);
    }

    /// <summary>Deletes every entry immediately. Returns the number of rows removed.</summary>
    public Task<int> PurgeAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int count = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM clipboard_history;";
            return cmd.ExecuteNonQuery();
        });
        return Task.FromResult(count);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    /// <summary>Deletes rows older than <paramref name="retentionDays"/>. Runs inside the caller's transaction.</summary>
    private static void PruneExpired(SqliteConnection conn, SqliteTransaction tx, int retentionDays)
    {
        string cutoff = DateString(DateTime.UtcNow.AddDays(-retentionDays));
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM clipboard_history WHERE created_utc < $cutoff;";
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Deletes the oldest rows past <paramref name="cap"/> total entries. Runs inside the caller's transaction.</summary>
    private static void PruneOldestBeyondCap(SqliteConnection conn, SqliteTransaction tx, int cap)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = "SELECT COUNT(*) FROM clipboard_history;";
        long count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count <= cap) return;

        int excess = (int)(count - cap);
        using var pruneCmd = conn.CreateCommand();
        pruneCmd.Transaction = tx;
        pruneCmd.CommandText = """
            DELETE FROM clipboard_history WHERE id IN (
                SELECT id FROM clipboard_history ORDER BY created_utc ASC, rowid ASC LIMIT $excess
            );
            """;
        pruneCmd.Parameters.AddWithValue("$excess", excess);
        pruneCmd.ExecuteNonQuery();
    }

    private static ClipboardEntryRecord ReadEntry(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Text: reader.GetString(1),
        SourceProcess: reader.GetString(2),
        CreatedUtc: ParseDate(reader.GetString(3)));

    private static string NormalizeText(string? text)
    {
        string trimmed = (text ?? "").Trim();
        return trimmed.Length <= MaxTextChars ? trimmed : trimmed[..MaxTextChars];
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
