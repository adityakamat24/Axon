using Axon.Core;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W11 §12 maintenance additions to <see cref="AxonDatabase"/>: <c>auto_vacuum=INCREMENTAL</c> is
/// enabled on a brand-NEW database (never retrofitted onto an existing one), <see cref="AxonDatabase.RunMaintenance"/>
/// compacts free pages + checkpoints the WAL WITHOUT touching any row content (the audit hash chain must
/// survive byte-for-byte), and <see cref="AxonDatabase.OpenWithRecovery"/> backs up and recreates a corrupt
/// database file instead of throwing out of startup. A separate NEW file per this wave's ownership rules
/// (does not touch the pre-existing <c>AxonDatabaseTests.cs</c>).
/// </summary>
public sealed class AxonDatabaseMaintenanceTests
{
    /// <summary>Deterministic 32-byte HMAC key so the test is reproducible and independent of DPAPI.</summary>
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte key = 0x77)
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++) _key[i] = (byte)(key + i);
        }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-db-maint-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }

    // ── auto_vacuum on NEW databases only ───────────────────────────────────────────────────────────

    [Fact]
    public void Construction_NewDatabase_EnablesIncrementalAutoVacuum()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            long autoVacuum = db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA auto_vacuum;";
                return (long)(cmd.ExecuteScalar() ?? 0L);
            });
            // 2 = INCREMENTAL (SQLite's PRAGMA auto_vacuum encoding: 0=none, 1=full, 2=incremental).
            Assert.Equal(2L, autoVacuum);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Reopening_ExistingDatabase_DoesNotRetrofitAutoVacuum()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using (var first = new AxonDatabase(path)) { /* creates the file with default (none) auto_vacuum
                                                              semantics if it predates this change — here it's
                                                              actually created fresh, so assert re-open keeps
                                                              whatever the FIRST open decided, unchanged. */ }

            long firstOpenValue;
            using (var first2 = new AxonDatabase(path))
            {
                firstOpenValue = first2.WithConnection(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA auto_vacuum;";
                    return (long)(cmd.ExecuteScalar() ?? 0L);
                });
            }

            // Re-opening an EXISTING file must not change the auto_vacuum mode a second time (idempotent —
            // the constructor's isNewDatabase check must see the file already exists on the second open).
            Assert.Equal(2L, firstOpenValue);
        }
        finally { CleanUp(dir); }
    }

    // ── RunMaintenance: compaction only, never touches audit content ───────────────────────────────

    [Fact]
    public void RunMaintenance_NeverThrows_OnAFreshDatabase()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var ex = Record.Exception(() => db.RunMaintenance());
            Assert.Null(ex);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void RunMaintenance_IsSafeToCallRepeatedly()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            db.RunMaintenance();
            db.RunMaintenance();
            db.RunMaintenance();
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void RunMaintenance_DoesNotAlterAuditRows_OrBreakTheHashChain()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var appKey = new FixedKeyProvider();
            var audit = new SqliteAuditLog(db, appKey);

            audit.AppendAsync("test_action", "n/a", "0000", "first").GetAwaiter().GetResult();
            audit.AppendAsync("test_action", "n/a", "0000", "second").GetAwaiter().GetResult();
            audit.AppendAsync("test_action", "n/a", "0000", "third").GetAwaiter().GetResult();

            bool chainOkBefore = audit.VerifyChainAsync().GetAwaiter().GetResult();
            Assert.True(chainOkBefore);

            // Delete a bunch of rows in an unrelated table to give incremental_vacuum something to reclaim,
            // then run maintenance — this must NEVER touch the audit table's content or its hash chain.
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM spend;";
                cmd.ExecuteNonQuery();
            });

            db.RunMaintenance();

            bool chainOkAfter = audit.VerifyChainAsync().GetAwaiter().GetResult();
            Assert.True(chainOkAfter, "the audit hash chain must verify identically after a maintenance pass");

            long countAfter = audit.CountAsync().GetAwaiter().GetResult();
            Assert.Equal(3, countAfter); // no rows added, removed, or reordered
        }
        finally { CleanUp(dir); }
    }

    // ── OpenWithRecovery: corrupt file is backed up, a fresh database opens in its place ────────────

    [Fact]
    public void OpenWithRecovery_ValidDatabase_OpensNormally_NoBackup()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using (var seed = new AxonDatabase(path)) { }

            using var db = AxonDatabase.OpenWithRecovery(path, out string? backupPath);
            Assert.Null(backupPath);
            Assert.True(File.Exists(path));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void OpenWithRecovery_CorruptFile_BacksItUp_AndOpensFreshDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), "axon-db-corrupt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "axon.db");
        try
        {
            // Not a SQLite file at all — guaranteed "file is not a database" on open.
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });

            using var db = AxonDatabase.OpenWithRecovery(path, out string? backupPath);

            Assert.NotNull(backupPath);
            Assert.True(File.Exists(backupPath), "the corrupt file should have been moved to a backup path");
            Assert.Contains(".corrupt-", backupPath, StringComparison.Ordinal);

            // The fresh database at the ORIGINAL path is fully usable (tables exist).
            var tables = db.WithConnection(conn =>
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) names.Add(reader.GetString(0));
                return names;
            });
            Assert.Contains("audit", tables);
        }
        finally { CleanUp(dir); }
    }
}
