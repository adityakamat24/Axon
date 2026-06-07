using System.Globalization;
using Axon.Core;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SpendLimiter"/> (AXON_PRD.md §12 layer 3): commits accumulate into today's total,
/// <see cref="SpendLimiter.TryReserveAsync"/> denies an estimate that would exceed the cap and allows one
/// that stays under it (a pure pre-check that does not mutate state), and a raw-SQL edit to the persisted
/// running total is detected as tampering via the HMAC on read. Uses a temp-file <see cref="AxonDatabase"/>
/// and a fixed-key fake <see cref="IAppKeyProvider"/> so the test is independent of DPAPI.
/// </summary>
public sealed class SpendLimiterTests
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
        dir = Path.Combine(Path.GetTempPath(), "axon-spend-test-" + Guid.NewGuid().ToString("N"));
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

    private static string TodayUtc() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [Fact]
    public async Task SpentToday_IsZero_WhenNothingCommitted()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 10m);

            Assert.Equal(0m, await limiter.SpentTodayAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task Commits_Accumulate_IntoTodaysTotal()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            await limiter.CommitAsync(1.25m);   // first spend of the day → INSERT
            await limiter.CommitAsync(2.50m);   // subsequent spends → UPDATE
            await limiter.CommitAsync(0.05m);

            Assert.Equal(3.80m, await limiter.SpentTodayAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void DailyCapUsd_Property_ReflectsConstructorValue()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 7.5m);

            Assert.Equal(7.5m, limiter.DailyCapUsd);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task TryReserve_UnderCap_ReturnsTrue_AndDoesNotMutate()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 10m);

            await limiter.CommitAsync(4m); // spent = 4

            // 4 + 5 = 9 <= 10 → allowed.
            Assert.True(await limiter.TryReserveAsync(5m));

            // TryReserve is a pure pre-check: the committed total is unchanged afterwards.
            Assert.Equal(4m, await limiter.SpentTodayAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task TryReserve_AtExactlyCap_ReturnsTrue()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 10m);

            await limiter.CommitAsync(4m);

            // 4 + 6 = 10, which equals the cap → allowed (only strictly-over is denied).
            Assert.True(await limiter.TryReserveAsync(6m));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task TryReserve_OverCap_ReturnsFalse()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 10m);

            await limiter.CommitAsync(8m); // spent = 8

            // 8 + 2.01 = 10.01 > 10 → denied. Independent of any model; the host enforces it.
            Assert.False(await limiter.TryReserveAsync(2.01m));

            // A reservation under the remaining headroom is still allowed.
            Assert.True(await limiter.TryReserveAsync(2m));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task CommittedTotal_IsHmacVerifiable_AcrossNewInstances()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);

            var writer = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 50m);
            await writer.CommitAsync(12.34m);

            // A fresh limiter (same DB + same key) re-reads and HMAC-verifies the persisted total.
            var reader = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 50m);
            Assert.Equal(12.34m, await reader.SpentTodayAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task CorruptedUsd_ViaRawSql_IsDetectedAsTampered_OnRead()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            await limiter.CommitAsync(5m);
            Assert.Equal(5m, await limiter.SpentTodayAsync()); // sanity: verifies before tampering.

            // A poisoned external writer rewrites the running total directly, bypassing CommitAsync.
            // The stored hmac no longer matches HMAC(key, day || "|" || usd), so the row is tampered.
            string day = TodayUtc();
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE spend SET usd = $u WHERE day = $day;";
                cmd.Parameters.AddWithValue("$u", "0"); // try to zero out the running total
                cmd.Parameters.AddWithValue("$day", day);
                Assert.Equal(1, cmd.ExecuteNonQuery());
            });

            await Assert.ThrowsAsync<SpendLedgerTamperedException>(() => limiter.SpentTodayAsync());

            // Fail-closed: a tampered ledger denies further spend rather than trusting the forged total.
            await Assert.ThrowsAsync<SpendLedgerTamperedException>(() => limiter.TryReserveAsync(1m));
            await Assert.ThrowsAsync<SpendLedgerTamperedException>(() => limiter.CommitAsync(1m));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task CorruptedHmac_ViaRawSql_IsDetectedAsTampered_OnRead()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            await limiter.CommitAsync(5m);

            // Flip the stored mac directly; it can no longer equal the recomputed HMAC over (day, usd).
            string day = TodayUtc();
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE spend SET hmac = $h WHERE day = $day;";
                cmd.Parameters.AddWithValue("$h", new string('f', 64));
                cmd.Parameters.AddWithValue("$day", day);
                Assert.Equal(1, cmd.ExecuteNonQuery());
            });

            await Assert.ThrowsAsync<SpendLedgerTamperedException>(() => limiter.SpentTodayAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task WrongKey_DetectsForeignlySignedTotal_AsTampered()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);

            // Total signed with key 0x42...
            var writer = new SpendLimiter(db, new FixedKeyProvider(0x42), dailyCapUsd: 100m);
            await writer.CommitAsync(9m);

            // ...cannot be verified by a limiter holding a different key.
            var wrongKey = new SpendLimiter(db, new FixedKeyProvider(0x99), dailyCapUsd: 100m);
            await Assert.ThrowsAsync<SpendLedgerTamperedException>(() => wrongKey.SpentTodayAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Constructor_RejectsNegativeCap()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: -1m));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task TryReserve_And_Commit_RejectNegativeAmounts()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => limiter.TryReserveAsync(-1m));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => limiter.CommitAsync(-1m));
        }
        finally
        {
            CleanUp(dir);
        }
    }
}
