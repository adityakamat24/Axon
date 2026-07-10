using System.Globalization;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Reminders;

/// <summary>
/// SQLite-backed <see cref="IWatcherStore"/> over the <c>watchers</c> table created by
/// <see cref="AxonDatabase"/>. Mirrors <see cref="SqliteReminderStore"/>: every access goes through the
/// serialized <see cref="AxonDatabase.WithConnection{T}"/>, dates round-trip as ISO-8601 UTC strings.
/// </summary>
public sealed class SqliteWatcherStore : IWatcherStore
{
    private readonly AxonDatabase _database;

    public SqliteWatcherStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public Task AddAsync(WatcherRecord watcher, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(watcher);
        ct.ThrowIfCancellationRequested();

        _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO watchers (id, kind, arg1, arg2, describe, react, fired, created_utc,
                                       arg3, value, standing, cooldown_sec, notify, widget)
                VALUES ($id, $kind, $arg1, $arg2, $describe, $react, $fired, $created,
                        $arg3, $value, $standing, $cooldown, $notify, $widget)
                ON CONFLICT(id) DO UPDATE SET
                    kind         = excluded.kind,
                    arg1         = excluded.arg1,
                    arg2         = excluded.arg2,
                    describe     = excluded.describe,
                    react        = excluded.react,
                    fired        = excluded.fired,
                    arg3         = excluded.arg3,
                    value        = excluded.value,
                    standing     = excluded.standing,
                    cooldown_sec = excluded.cooldown_sec,
                    notify       = excluded.notify,
                    widget       = excluded.widget;
                """;
            cmd.Parameters.AddWithValue("$id", watcher.Id);
            cmd.Parameters.AddWithValue("$kind", watcher.Kind);
            cmd.Parameters.AddWithValue("$arg1", watcher.Arg1);
            cmd.Parameters.AddWithValue("$arg2", watcher.Arg2);
            cmd.Parameters.AddWithValue("$describe", watcher.Describe);
            cmd.Parameters.AddWithValue("$react", watcher.React);
            cmd.Parameters.AddWithValue("$fired", watcher.Fired ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", watcher.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$arg3", watcher.Arg3);
            cmd.Parameters.AddWithValue("$value", (object?)watcher.Value ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$standing", watcher.Standing ? 1 : 0);
            cmd.Parameters.AddWithValue("$cooldown", watcher.CooldownSec);
            cmd.Parameters.AddWithValue("$notify", watcher.Notify);
            cmd.Parameters.AddWithValue("$widget", watcher.Widget);
            cmd.ExecuteNonQuery();
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WatcherRecord>> GetActiveAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<WatcherRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, kind, arg1, arg2, describe, react, fired, created_utc, " +
                "arg3, value, standing, cooldown_sec, notify, widget " +
                "FROM watchers WHERE fired = 0 ORDER BY created_utc ASC;";
            using var reader = cmd.ExecuteReader();
            var list = new List<WatcherRecord>();
            while (reader.Read())
                list.Add(new WatcherRecord(
                    Id: reader.GetString(0),
                    Kind: reader.GetString(1),
                    Arg1: reader.GetString(2),
                    Arg2: reader.GetString(3),
                    Describe: reader.GetString(4),
                    React: reader.GetString(5),
                    Fired: reader.GetInt32(6) != 0,
                    CreatedUtc: DateTime.Parse(reader.GetString(7), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind).ToUniversalTime(),
                    Arg3: reader.GetString(8),
                    Value: reader.IsDBNull(9) ? null : reader.GetDouble(9),
                    Standing: reader.GetInt32(10) != 0,
                    CooldownSec: reader.GetInt32(11),
                    Notify: reader.GetString(12),
                    Widget: reader.GetString(13)));
            return (IReadOnlyList<WatcherRecord>)list;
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
            cmd.CommandText = "UPDATE watchers SET fired = 1 WHERE id = $id;";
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

        int removed = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            int n = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM watchers WHERE id = $id;";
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
    /// W1 Command Center cross-store search: watchers whose description / target / react instruction matches
    /// <paramref name="query"/> (case-insensitive substring), most-recently-created first, bounded. Includes
    /// both active and already-tripped rows. With no query returns the most-recently-created rows. Additive
    /// read — does not touch the scheduler's <see cref="GetActiveAsync"/> query.
    /// </summary>
    public Task<IReadOnlyList<WatcherRecord>> SearchAsync(string? query, int limit = 20, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 20;

        IReadOnlyList<WatcherRecord> rows = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText = SelectColumns + " ORDER BY created_utc DESC LIMIT $limit;";
            }
            else
            {
                cmd.CommandText = SelectColumns +
                    " WHERE describe LIKE $like ESCAPE '\\' OR arg1 LIKE $like ESCAPE '\\' " +
                    "OR react LIKE $like ESCAPE '\\' ORDER BY created_utc DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(query.Trim()) + "%");
            }
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            var list = new List<WatcherRecord>();
            while (reader.Read())
                list.Add(ReadRow(reader));
            return (IReadOnlyList<WatcherRecord>)list;
        });

        return Task.FromResult(rows);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private const string SelectColumns =
        "SELECT id, kind, arg1, arg2, describe, react, fired, created_utc, " +
        "arg3, value, standing, cooldown_sec, notify, widget FROM watchers";

    private static WatcherRecord ReadRow(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Kind: reader.GetString(1),
        Arg1: reader.GetString(2),
        Arg2: reader.GetString(3),
        Describe: reader.GetString(4),
        React: reader.GetString(5),
        Fired: reader.GetInt32(6) != 0,
        CreatedUtc: DateTime.Parse(reader.GetString(7), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind).ToUniversalTime(),
        Arg3: reader.GetString(8),
        Value: reader.IsDBNull(9) ? null : reader.GetDouble(9),
        Standing: reader.GetInt32(10) != 0,
        CooldownSec: reader.GetInt32(11),
        Notify: reader.GetString(12),
        Widget: reader.GetString(13));

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
