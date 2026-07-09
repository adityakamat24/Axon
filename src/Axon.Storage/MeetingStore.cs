using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Axon.Storage;

/// <summary>One persisted meeting-notes session (workstream F2).</summary>
/// <param name="Id">GUID row id.</param>
/// <param name="Title">Short human title ("Meeting notes — Jul 8, 2:14 PM").</param>
/// <param name="StartedUtc">When capture began.</param>
/// <param name="EndedUtc">When capture stopped.</param>
/// <param name="DurationSec">Wall-clock length in seconds.</param>
/// <param name="Transcript">Interleaved "Me:/Them:" lines joined by newlines (local, on-device).</param>
/// <param name="Recap">The locally-templated structured recap text.</param>
/// <param name="CreatedUtc">When the row was written.</param>
public sealed record MeetingRecord(
    string Id, string Title, DateTime StartedUtc, DateTime EndedUtc,
    int DurationSec, string Transcript, string Recap, DateTime CreatedUtc);

/// <summary>
/// SQLite-backed store for fully-local meeting-notes sessions over the <c>meetings</c> table created by
/// <see cref="AxonDatabase"/> (workstream F2). Mirrors <see cref="ClipboardHistoryStore"/>'s posture exactly:
/// every access goes through the serialized <see cref="AxonDatabase.WithConnection{T}"/>, dates round-trip as
/// ISO-8601 UTC strings, and every write prunes rows older than the caller-supplied retention window AND caps
/// the table at <see cref="MaxEntries"/> (oldest first) so it can never grow without bound.
///
/// <para><b>Why its own table (not <c>quick_notes</c>).</b> A meeting record is structured (title, span,
/// duration, transcript, recap) and RETENTION-bounded (~30 days); <c>quick_notes</c> is an unbounded
/// (id, text, created_utc) bucket for short user-typed notes with no pruning — a poor fit for long,
/// auto-expiring transcripts. The transcript text never leaves this local database.</para>
/// </summary>
public sealed class MeetingStore
{
    /// <summary>Hard cap on total stored meetings — oldest rows are pruned past this.</summary>
    public const int MaxEntries = 200;

    /// <summary>Default retention window (days) when the caller passes a non-positive value.</summary>
    public const int DefaultRetentionDays = 30;

    /// <summary>Hard cap on a stored transcript (~1 MB) — a very long meeting still fits with headroom.</summary>
    public const int MaxTranscriptChars = 1_000_000;

    /// <summary>Hard cap on a stored recap (~64 KB).</summary>
    public const int MaxRecapChars = 64_000;

    private readonly AxonDatabase _database;

    public MeetingStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>
    /// Persists one completed meeting. Truncates transcript/recap to their caps, then prunes rows older than
    /// <paramref name="retentionDays"/> (or <see cref="DefaultRetentionDays"/> when non-positive) AND caps the
    /// table at <see cref="MaxEntries"/> (oldest first). Returns the new row id.
    /// </summary>
    public Task<string> AddAsync(
        string title, DateTime startedUtc, DateTime endedUtc, int durationSec,
        string transcript, string recap, int retentionDays, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int days = retentionDays > 0 ? retentionDays : DefaultRetentionDays;
        string id = Guid.NewGuid().ToString("N");
        string cleanTitle = (title ?? "").Trim();
        if (cleanTitle.Length == 0) cleanTitle = "Meeting";
        string cleanTranscript = Cap(transcript, MaxTranscriptChars);
        string cleanRecap = Cap(recap, MaxRecapChars);

        _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO meetings (id, title, started_utc, ended_utc, duration_sec, transcript, recap, created_utc)
                    VALUES ($id, $title, $started, $ended, $dur, $transcript, $recap, $created);
                    """;
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$title", cleanTitle);
                insert.Parameters.AddWithValue("$started", DateString(startedUtc));
                insert.Parameters.AddWithValue("$ended", DateString(endedUtc));
                insert.Parameters.AddWithValue("$dur", Math.Max(0, durationSec));
                insert.Parameters.AddWithValue("$transcript", cleanTranscript);
                insert.Parameters.AddWithValue("$recap", cleanRecap);
                insert.Parameters.AddWithValue("$created", DateString(DateTime.UtcNow));
                insert.ExecuteNonQuery();
            }

            PruneExpired(conn, tx, days);
            PruneOldestBeyondCap(conn, tx, MaxEntries);
            tx.Commit();
        });

        return Task.FromResult(id);
    }

    /// <summary>
    /// Recent meetings, newest first. With no <paramref name="query"/> returns the most recent
    /// <paramref name="limit"/>; otherwise a case-insensitive substring search over title + transcript + recap.
    /// </summary>
    public Task<IReadOnlyList<MeetingRecord>> SearchAsync(string? query, int limit = 20, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 20;

        IReadOnlyList<MeetingRecord> results = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText =
                    "SELECT id, title, started_utc, ended_utc, duration_sec, transcript, recap, created_utc " +
                    "FROM meetings ORDER BY created_utc DESC, rowid DESC LIMIT $limit;";
            }
            else
            {
                cmd.CommandText =
                    "SELECT id, title, started_utc, ended_utc, duration_sec, transcript, recap, created_utc " +
                    "FROM meetings WHERE title LIKE $like ESCAPE '\\' OR transcript LIKE $like ESCAPE '\\' " +
                    "OR recap LIKE $like ESCAPE '\\' ORDER BY created_utc DESC, rowid DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(query.Trim()) + "%");
            }
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            var result = new List<MeetingRecord>();
            while (reader.Read())
                result.Add(ReadRecord(reader));
            return (IReadOnlyList<MeetingRecord>)result;
        });

        return Task.FromResult(results);
    }

    /// <summary>Looks up one meeting by its exact id. Null when not found.</summary>
    public Task<MeetingRecord?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        MeetingRecord? result = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, title, started_utc, ended_utc, duration_sec, transcript, recap, created_utc " +
                "FROM meetings WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRecord(reader) : (MeetingRecord?)null;
        });
        return Task.FromResult(result);
    }

    /// <summary>Deletes every stored meeting immediately. Returns the number of rows removed.</summary>
    public Task<int> PurgeAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int count = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM meetings;";
            return cmd.ExecuteNonQuery();
        });
        return Task.FromResult(count);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static void PruneExpired(SqliteConnection conn, SqliteTransaction tx, int retentionDays)
    {
        string cutoff = DateString(DateTime.UtcNow.AddDays(-retentionDays));
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM meetings WHERE created_utc < $cutoff;";
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        cmd.ExecuteNonQuery();
    }

    private static void PruneOldestBeyondCap(SqliteConnection conn, SqliteTransaction tx, int cap)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = "SELECT COUNT(*) FROM meetings;";
        long count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count <= cap) return;

        int excess = (int)(count - cap);
        using var pruneCmd = conn.CreateCommand();
        pruneCmd.Transaction = tx;
        pruneCmd.CommandText = """
            DELETE FROM meetings WHERE id IN (
                SELECT id FROM meetings ORDER BY created_utc ASC, rowid ASC LIMIT $excess
            );
            """;
        pruneCmd.Parameters.AddWithValue("$excess", excess);
        pruneCmd.ExecuteNonQuery();
    }

    private static MeetingRecord ReadRecord(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Title: reader.GetString(1),
        StartedUtc: ParseDate(reader.GetString(2)),
        EndedUtc: ParseDate(reader.GetString(3)),
        DurationSec: reader.GetInt32(4),
        Transcript: reader.GetString(5),
        Recap: reader.GetString(6),
        CreatedUtc: ParseDate(reader.GetString(7)));

    private static string Cap(string? s, int max)
    {
        string v = s ?? "";
        return v.Length <= max ? v : v[..max];
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
