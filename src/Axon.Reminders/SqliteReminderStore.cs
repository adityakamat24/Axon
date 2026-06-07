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

        _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO reminders (id, text, due_utc, created_utc, fired, recur_daily, run_as_task)
                VALUES ($id, $text, $due, $created, $fired, $daily, $task)
                ON CONFLICT(id) DO UPDATE SET
                    text        = excluded.text,
                    due_utc     = excluded.due_utc,
                    created_utc = excluded.created_utc,
                    fired       = excluded.fired,
                    recur_daily = excluded.recur_daily,
                    run_as_task = excluded.run_as_task;
                """;
            cmd.Parameters.AddWithValue("$id", reminder.Id);
            cmd.Parameters.AddWithValue("$text", reminder.Text);
            cmd.Parameters.AddWithValue("$due", DateString(reminder.DueUtc));
            cmd.Parameters.AddWithValue("$created", DateString(reminder.CreatedUtc));
            cmd.Parameters.AddWithValue("$fired", reminder.Fired ? 1 : 0);
            cmd.Parameters.AddWithValue("$daily", reminder.RecurDaily ? 1 : 0);
            cmd.Parameters.AddWithValue("$task", reminder.RunAsTask ? 1 : 0);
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

    // ── Internals ────────────────────────────────────────────────────────────

    // INSERT, SelectColumns, and ReadAll MUST evolve together — a column persisted but not selected/read would
    // silently round-trip to its default (e.g. a daily reminder that never re-arms).
    private const string SelectColumns =
        "SELECT id, text, due_utc, created_utc, fired, recur_daily, run_as_task FROM reminders";

    private static IReadOnlyList<ReminderRecord> ReadAll(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var list = new List<ReminderRecord>();
        while (reader.Read())
            list.Add(new ReminderRecord(
                Id: reader.GetString(0),
                Text: reader.GetString(1),
                DueUtc: ParseDate(reader.GetString(2)),
                CreatedUtc: ParseDate(reader.GetString(3)),
                Fired: reader.GetInt32(4) != 0,
                RecurDaily: reader.GetInt32(5) != 0,
                RunAsTask: reader.GetInt32(6) != 0));
        return list;
    }

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
