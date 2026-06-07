using System.Collections.Generic;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

public sealed class AxonDatabaseTests
{
    /// <summary>Creates a unique temp file path inside a fresh temp directory and deletes the whole tree afterwards.</summary>
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-db-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static HashSet<string> TableNames(AxonDatabase db) =>
        db.WithConnection(conn =>
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                names.Add(reader.GetString(0));
            return names;
        });

    [Fact]
    public void Construction_CreatesBothAppendOnlyTables()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);

            var tables = TableNames(db);
            Assert.Contains("audit", tables);
            Assert.Contains("spend", tables);
            Assert.True(File.Exists(path), "Database file should exist on disk after construction.");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Construction_EnablesWalJournalMode()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);

            var mode = db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode;";
                return (string)cmd.ExecuteScalar()!;
            });

            Assert.Equal("wal", mode.ToLowerInvariant());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Construction_AuditTableHasExpectedSchema()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);

            var columns = ColumnNames(db, "audit");
            Assert.Equal(
                new[] { "seq", "ts_utc", "action", "scope", "args_sha256", "result", "prev_hash", "hmac" },
                columns);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Construction_SpendTableHasExpectedSchema()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);

            var columns = ColumnNames(db, "spend");
            Assert.Equal(new[] { "day", "usd", "hmac" }, columns);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void SecondConstruction_IsIdempotent_AndPreservesData()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            // First open: insert a row so we can prove data survives the second migration.
            using (var db = new AxonDatabase(path))
            {
                db.WithConnection(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        "INSERT INTO audit (ts_utc, action, scope, args_sha256, result, prev_hash, hmac) " +
                        "VALUES ('2026-06-01T00:00:00Z', 'test.action', 'test.scope', 'sha', 'ok', 'GENESIS', 'mac');";
                    cmd.ExecuteNonQuery();
                });
            }

            // Second open against the same file must not throw and must leave tables + data intact.
            using var db2 = new AxonDatabase(path);

            var tables = TableNames(db2);
            Assert.Contains("audit", tables);
            Assert.Contains("spend", tables);

            var count = db2.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM audit;";
                return (long)cmd.ExecuteScalar()!;
            });
            Assert.Equal(1L, count);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void WithConnection_AfterDispose_Throws()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            var db = new AxonDatabase(path);
            db.Dispose();

            Assert.Throws<ObjectDisposedException>(() =>
                db.WithConnection(conn => conn.State));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            var db = new AxonDatabase(path);
            db.Dispose();
            db.Dispose(); // must not throw
        }
        finally
        {
            CleanUp(dir);
        }
    }

    private static string[] ColumnNames(AxonDatabase db, string table) =>
        db.WithConnection(conn =>
        {
            var names = new List<string>();
            using var cmd = conn.CreateCommand();
            // table_info is a parameterless pragma function in modern SQLite; quote the identifier.
            cmd.CommandText = $"PRAGMA table_info('{table}');";
            using var reader = cmd.ExecuteReader();
            int nameOrdinal = reader.GetOrdinal("name");
            while (reader.Read())
                names.Add(reader.GetString(nameOrdinal));
            return names.ToArray();
        });

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp dir; a lingering WAL handle on the CI box is not a test failure.
        }
    }
}
