using Axon.Core;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SqliteAuditLog"/> (AXON_PRD.md §12 layer 6): appends are hash-chained
/// (row N's prev_hash == row N-1's hmac), <see cref="SqliteAuditLog.VerifyChainAsync"/> returns
/// true over an untouched chain and <see cref="SqliteAuditLog.CountAsync"/> matches the number of
/// appends, and a direct raw-SQL edit to any persisted field breaks verification (tamper-evidence).
/// Uses a temp-file <see cref="AxonDatabase"/> and a fixed-key fake <see cref="IAppKeyProvider"/>.
/// </summary>
public sealed class AuditLogTests
{
    /// <summary>Deterministic 32-byte HMAC key so the test is reproducible and independent of DPAPI.</summary>
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte key = 0x42)
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++)
                _key[i] = (byte)(key + i);
        }

        // Hand back a defensive copy, mirroring the real provider's contract (callers zero it).
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-audit-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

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
            // Best-effort temp cleanup; a lingering WAL handle is not a test failure.
        }
    }

    [Fact]
    public async Task AppendAsync_ReturnsMonotonicSeq_StartingAtOne()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());

            long s1 = await log.AppendAsync("tool.run", "fs.read", "sha-a", "ok");
            long s2 = await log.AppendAsync("tool.run", "fs.write", "sha-b", "ok");
            long s3 = await log.AppendAsync("net.fetch", "https", "sha-c", "200");

            Assert.Equal(1L, s1);
            Assert.Equal(2L, s2);
            Assert.Equal(3L, s3);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task Append_Then_VerifyChain_IsTrue_AndCountMatches()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());

            const int n = 5;
            for (int i = 0; i < n; i++)
                await log.AppendAsync($"action.{i}", $"scope.{i}", $"args-sha-{i}", $"result-{i}");

            Assert.True(await log.VerifyChainAsync(), "An untouched, freshly-appended chain must verify.");
            Assert.Equal((long)n, await log.CountAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task EmptyLog_VerifiesTrue_AndCountIsZero()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());

            Assert.Equal(0L, await log.CountAsync());
            Assert.True(await log.VerifyChainAsync(), "An empty chain is vacuously valid.");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task Appends_AreChained_RowN_PrevHash_EqualsRowNMinus1_Hmac()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());

            for (int i = 0; i < 4; i++)
                await log.AppendAsync($"action.{i}", $"scope.{i}", $"args-{i}", $"res-{i}");

            var rows = ReadChain(db);
            Assert.Equal(4, rows.Count);

            // Genesis: the first row links to the all-zero genesis prev_hash.
            Assert.Equal(SqliteAuditLog.GenesisPrevHash, rows[0].PrevHash);

            // Linkage: every subsequent row's prev_hash is the prior row's hmac.
            for (int i = 1; i < rows.Count; i++)
                Assert.Equal(rows[i - 1].Hmac, rows[i].PrevHash);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task TamperingWithResult_BreaksVerification()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());

            await log.AppendAsync("a0", "s0", "args0", "result-0");
            await log.AppendAsync("a1", "s1", "args1", "result-1");
            await log.AppendAsync("a2", "s2", "args2", "result-2");

            Assert.True(await log.VerifyChainAsync(), "Sanity: chain valid before tampering.");

            // Directly mutate a middle row's 'result' via raw SQL, bypassing the audit API entirely.
            // The stored hmac no longer matches the recomputed hash over the edited field.
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE audit SET result = $r WHERE seq = 2;";
                cmd.Parameters.AddWithValue("$r", "TAMPERED");
                Assert.Equal(1, cmd.ExecuteNonQuery());
            });

            Assert.False(await log.VerifyChainAsync(), "A raw edit to 'result' must be detected as tampering.");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task TamperingWithHmac_BreaksVerification()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());

            await log.AppendAsync("a0", "s0", "args0", "r0");
            await log.AppendAsync("a1", "s1", "args1", "r1");

            // Flip the stored mac of the last row. It can no longer equal the recomputed HMAC, and it
            // would also break the prev_hash linkage of any following row.
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "UPDATE audit SET hmac = '" + new string('f', 64) + "' WHERE seq = 2;";
                Assert.Equal(1, cmd.ExecuteNonQuery());
            });

            Assert.False(await log.VerifyChainAsync(), "A forged hmac must be detected.");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task DeletingARow_BreaksChainLinkage()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());

            await log.AppendAsync("a0", "s0", "args0", "r0");
            await log.AppendAsync("a1", "s1", "args1", "r1");
            await log.AppendAsync("a2", "s2", "args2", "r2");

            // Remove a middle row: row 3's prev_hash now references the deleted row 2's hmac, which
            // no longer equals the (new) preceding row 1's hmac.
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM audit WHERE seq = 2;";
                Assert.Equal(1, cmd.ExecuteNonQuery());
            });

            Assert.False(await log.VerifyChainAsync(), "A deleted row must break chain linkage.");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task WrongKey_FailsVerification()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);

            var appendLog = new SqliteAuditLog(db, new FixedKeyProvider(0x42));
            await appendLog.AppendAsync("a0", "s0", "args0", "r0");
            await appendLog.AppendAsync("a1", "s1", "args1", "r1");
            Assert.True(await appendLog.VerifyChainAsync());

            // A verifier holding a different HMAC key cannot reproduce the stored macs.
            var wrongKeyLog = new SqliteAuditLog(db, new FixedKeyProvider(0x99));
            Assert.False(await wrongKeyLog.VerifyChainAsync(), "Verification under a different key must fail.");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    private sealed record AuditRow(long Seq, string PrevHash, string Hmac);

    private static List<AuditRow> ReadChain(AxonDatabase db) =>
        db.WithConnection(conn =>
        {
            var rows = new List<AuditRow>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT seq, prev_hash, hmac FROM audit ORDER BY seq ASC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add(new AuditRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            return rows;
        });
}
