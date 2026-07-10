using System.Globalization;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Reminders;

/// <summary>
/// SQLite-backed <see cref="IReminderStore"/> over the <c>reminders</c> table created by
/// <see cref="AxonDatabase"/> (AXON_PRD.md §14). Mirrors <c>SqliteMemoryStore</c>: every access goes
/// through the serialized <see cref="AxonDatabase.WithConnection{T}"/>, and dates round-trip as ISO-8601
/// UTC strings (<c>"O"</c> / <see cref="DateTimeStyles.RoundtripKind"/>), so the background scheduler and
/// a turn writing audit never touch the connection concurrently.
/// </summary>
public sealed class SqliteReminderStore : IReminderStore
{
    private readonly AxonDatabase _database;

    public SqliteReminderStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public Task AddAsync(ReminderRecord reminder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reminder);
        ct.ThrowIfCancellationRequested();

        // Normalise: if Recur is non-empty it is the canonical truth; keep recur_daily in sync for any
        // legacy reader that might still look at the old column directly.
        // recur_daily is kept in sync with any "daily" recur string for backward compat with legacy readers.
        bool recurDaily = reminder.RecurDaily || string.Equals(reminder.Recur, "daily", StringComparison.OrdinalIgnoreCase);
        // Canonicalise the recur string (e.g. "weekly:mon" → "weekly:MON"), but do NOT promote RecurDaily to "daily"
        // on write — the read path handles back-compat promotion, keeping stored data stable for value-equality tests.
        string recur = NormaliseRecur(reminder.Recur);

        _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO reminders (id, text, due_utc, created_utc, fired, recur_daily, run_as_task, recur)
                VALUES ($id, $text, $due, $created, $fired, $daily, $task, $recur)
                ON CONFLICT(id) DO UPDATE SET
                    text        = excluded.text,
                    due_utc     = excluded.due_utc,
                    created_utc = excluded.created_utc,
                    fired       = excluded.fired,
                    recur_daily = excluded.recur_daily,
                    run_as_task = excluded.run_as_task,
                    recur       = excluded.recur;
                """;
            cmd.Parameters.AddWithValue("$id", reminder.Id);
            cmd.Parameters.AddWithValue("$text", reminder.Text);
            cmd.Parameters.AddWithValue("$due", DateString(reminder.DueUtc));
            cmd.Parameters.AddWithValue("$created", DateString(reminder.CreatedUtc));
            cmd.Parameters.AddWithValue("$fired", reminder.Fired ? 1 : 0);
            cmd.Parameters.AddWithValue("$daily", recurDaily ? 1 : 0);
            cmd.Parameters.AddWithValue("$task", reminder.RunAsTask ? 1 : 0);
            cmd.Parameters.AddWithValue("$recur", recur);
            cmd.ExecuteNonQuery();
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ReminderRecord>> GetDueAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<ReminderRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + " WHERE fired = 0 AND due_utc <= $now ORDER BY due_utc ASC;";
            cmd.Parameters.AddWithValue("$now", DateString(nowUtc));
            return ReadAll(cmd);
        });

        return Task.FromResult(rows);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ReminderRecord>> GetPendingAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<ReminderRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectColumns + " WHERE fired = 0 ORDER BY due_utc ASC;";
            return ReadAll(cmd);
        });

        return Task.FromResult(rows);
    }

    /// <inheritdoc />
    public Task MarkFiredAsync(string id, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ct.ThrowIfCancellationRequested();

        _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE reminders SET fired = 1 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<int> CancelAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ct.ThrowIfCancellationRequested();
        if (ids.Count == 0)
            return Task.FromResult(0);

        // Per-id DELETE in one transaction (no IN-clause parameter ceiling; the row count is tiny).
        int removed = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            int n = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM reminders WHERE id = $id;";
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

    /// <summary>
    /// W1 Command Center cross-store search: reminders whose text matches <paramref name="query"/>
    /// (case-insensitive substring), most-recently-created first, bounded at <paramref name="limit"/>.
    /// Includes both pending and already-fired rows (a search is "find anything"). With no query returns
    /// the most-recently-created rows. Additive read — does not touch the scheduler's own queries.
    /// </summary>
    public Task<IReadOnlyList<ReminderRecord>> SearchAsync(string? query, int limit = 20, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 20;

        IReadOnlyList<ReminderRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText = SelectColumns + " ORDER BY created_utc DESC LIMIT $limit;";
            }
            else
            {
                cmd.CommandText = SelectColumns + " WHERE text LIKE $like ESCAPE '\\' ORDER BY created_utc DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(query.Trim()) + "%");
            }
            cmd.Parameters.AddWithValue("$limit", limit);
            return ReadAll(cmd);
        });

        return Task.FromResult(rows);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    // INSERT, SelectColumns, and ReadAll MUST evolve together — a column persisted but not selected/read would
    // silently round-trip to its default (e.g. a daily reminder that never re-arms).
    private const string SelectColumns =
        "SELECT id, text, due_utc, created_utc, fired, recur_daily, run_as_task, recur FROM reminders";

    private static IReadOnlyList<ReminderRecord> ReadAll(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var list = new List<ReminderRecord>();
        while (reader.Read())
        {
            bool recurDaily = reader.GetInt32(5) != 0;
            // Read the recur string exactly as stored; the service's PollOnceAsync handles back-compat promotion.
            string recur = reader.IsDBNull(7) ? "" : reader.GetString(7);
            list.Add(new ReminderRecord(
                Id: reader.GetString(0),
                Text: reader.GetString(1),
                DueUtc: ParseDate(reader.GetString(2)),
                CreatedUtc: ParseDate(reader.GetString(3)),
                Fired: reader.GetInt32(4) != 0,
                RecurDaily: recurDaily,
                RunAsTask: reader.GetInt32(6) != 0,
                Recur: recur));
        }
        return list;
    }

    /// <summary>
    /// Canonicalises the recur string via <see cref="RecurrenceRule.TryParse"/> so the stored value
    /// always uses the canonical form (e.g. "weekly:MON" not "weekly:mon"). Empty string stays empty.
    /// Invalid or unrecognised strings are stored as-is (lowercased) so they can be surfaced as an error
    /// on re-arm rather than silently dropped.
    /// </summary>
    private static string NormaliseRecur(string? recur)
    {
        string s = (recur ?? "").Trim();
        if (string.IsNullOrEmpty(s)) return "";
        var (rule, _) = RecurrenceRule.TryParse(s);
        return rule?.Value ?? s.ToLowerInvariant();
    }

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
