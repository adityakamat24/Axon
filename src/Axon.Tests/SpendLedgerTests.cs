using System.Globalization;
using Axon.Core;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W4 real-cost-accounting additions to <see cref="SpendLimiter"/>: <see cref="SpendLimiter.RecordUsageAsync"/>
/// prices usage and appends a per-row-HMAC-sealed <c>spend_ledger</c> row while folding the cost into the
/// sealed day-total in one transaction, <see cref="SpendLimiter.QueryLedgerAsync"/> reads verified rows back
/// (with since/feature filtering), and <see cref="SpendLimiter.GetStateAsync"/> reports the day's
/// <see cref="SpendTier"/>. Uses a temp-file <see cref="AxonDatabase"/> and a fixed-key fake
/// <see cref="IAppKeyProvider"/>, mirroring <c>SpendLimiterTests</c>.
/// </summary>
public sealed class SpendLedgerTests
{
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte key = 0x77)
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++)
                _key[i] = (byte)(key + i);
        }

        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-spend-ledger-test-" + Guid.NewGuid().ToString("N"));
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
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task RecordUsageAsync_AppendsLedgerRow_AndReturnsPricedUsd()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            // 1,000,000 input + 500,000 output tokens on claude-haiku-4-5 ($1.00/$5.00 per MTok)
            // => $1.00 + $2.50 = $3.50.
            var usage = new LlmUsage(InputTokens: 1_000_000, OutputTokens: 500_000, CacheReadInputTokens: 0, CacheCreationInputTokens: 0);
            decimal usd = await limiter.RecordUsageAsync("reasoning", "claude-haiku-4-5", usage);

            Assert.Equal(3.50m, usd);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task RecordUsageAsync_FoldsIntoTheSameDayTotal_AsCommitAsync()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            await limiter.CommitAsync(1m);
            var usage = new LlmUsage(InputTokens: 1_000_000, OutputTokens: 0, CacheReadInputTokens: 0, CacheCreationInputTokens: 0);
            await limiter.RecordUsageAsync("reasoning", "claude-haiku-4-5", usage); // + $1.00

            Assert.Equal(2m, await limiter.SpentTodayAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task QueryLedgerAsync_ReturnsAppendedRow_WithVerifiedFields()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            var usage = new LlmUsage(InputTokens: 100, OutputTokens: 50, CacheReadInputTokens: 10, CacheCreationInputTokens: 5);
            await limiter.RecordUsageAsync("dictation", "claude-haiku-4-5", usage);

            var rows = await limiter.QueryLedgerAsync();

            Assert.Single(rows);
            SpendLedgerEntry row = rows[0];
            Assert.Equal("dictation", row.Feature);
            Assert.Equal("claude-haiku-4-5", row.Model);
            Assert.Equal(100, row.InTokens);
            Assert.Equal(50, row.OutTokens);
            Assert.Equal(10, row.CacheReadTokens);
            Assert.Equal(5, row.CacheWriteTokens);
            Assert.Equal(DateTimeKind.Utc, row.TsUtc.Kind);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task QueryLedgerAsync_FeatureFilter_GroupsCorrectly()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            var usage = new LlmUsage(1000, 500, 0, 0);
            await limiter.RecordUsageAsync("reasoning", "claude-haiku-4-5", usage);
            await limiter.RecordUsageAsync("dictation", "claude-haiku-4-5", usage);
            await limiter.RecordUsageAsync("reasoning", "claude-sonnet-4-6", usage);

            var reasoningRows = await limiter.QueryLedgerAsync(feature: "reasoning");
            var dictationRows = await limiter.QueryLedgerAsync(feature: "dictation");
            var allRows = await limiter.QueryLedgerAsync();

            Assert.Equal(2, reasoningRows.Count);
            Assert.Single(dictationRows);
            Assert.Equal(3, allRows.Count);
            Assert.All(reasoningRows, r => Assert.Equal("reasoning", r.Feature));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task QueryLedgerAsync_SinceFilter_ExcludesOlderRows()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            var usage = new LlmUsage(1000, 0, 0, 0);
            await limiter.RecordUsageAsync("reasoning", "claude-haiku-4-5", usage);

            // A "since" timestamp far in the future must exclude every row recorded just now.
            var future = DateTime.UtcNow.AddDays(1);
            var rows = await limiter.QueryLedgerAsync(sinceUtcInclusive: future);

            Assert.Empty(rows);

            // A "since" timestamp far in the past must include it.
            var past = DateTime.UtcNow.AddDays(-1);
            var rowsFromPast = await limiter.QueryLedgerAsync(sinceUtcInclusive: past);
            Assert.Single(rowsFromPast);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task QueryLedgerAsync_TamperedRow_ThrowsOnRead()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            var usage = new LlmUsage(1000, 0, 0, 0);
            await limiter.RecordUsageAsync("reasoning", "claude-haiku-4-5", usage);

            // A poisoned external writer rewrites the ledger row's usd directly, bypassing RecordUsageAsync.
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE spend_ledger SET usd = '999.99' WHERE id = 1;";
                Assert.Equal(1, cmd.ExecuteNonQuery());
            });

            await Assert.ThrowsAsync<SpendLedgerTamperedException>(() => limiter.QueryLedgerAsync());
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task GetStateAsync_ReportsCorrectTier()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 10m);

            SpendState fresh = await limiter.GetStateAsync();
            Assert.Equal(SpendTier.Ok, fresh.Tier);
            Assert.Equal(0m, fresh.SpentUsd);
            Assert.Equal(10m, fresh.CapUsd);

            await limiter.CommitAsync(8.5m); // 85% of cap
            SpendState warn = await limiter.GetStateAsync();
            Assert.Equal(SpendTier.Warn80, warn.Tier);

            await limiter.CommitAsync(1.5m); // now exactly at cap (10)
            SpendState capped = await limiter.GetStateAsync();
            Assert.Equal(SpendTier.Capped, capped.Tier);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task RecordUsageAsync_UsesPriceOverride_WhenConstructedWithOverridesJson()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            const string overridesJson = """{"claude-haiku-4-5":{"input":100,"output":0,"cacheRead":0,"cacheWrite":0}}""";
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 1000m, priceOverridesJson: overridesJson);

            // 1,000,000 input tokens at an overridden $100/MTok => $100.00, NOT the hardcoded $1.00.
            var usage = new LlmUsage(InputTokens: 1_000_000, OutputTokens: 0, CacheReadInputTokens: 0, CacheCreationInputTokens: 0);
            decimal usd = await limiter.RecordUsageAsync("reasoning", "claude-haiku-4-5", usage);

            Assert.Equal(100m, usd);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task RecordUsageAsync_UnknownModel_UsesConservativeFallback_NotZero()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 1000m);

            var usage = new LlmUsage(InputTokens: 1_000_000, OutputTokens: 0, CacheReadInputTokens: 0, CacheCreationInputTokens: 0);
            decimal usd = await limiter.RecordUsageAsync("reasoning", "some-model-not-in-the-table", usage);

            Assert.Equal(ModelPriceTable.UnknownModelFallback.InputPerMTok, usd);
            Assert.True(usd > 0m);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task RecordUsageAsync_RejectsInvalidArguments()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);
            var usage = new LlmUsage(1, 1, 0, 0);

            await Assert.ThrowsAsync<ArgumentException>(() => limiter.RecordUsageAsync("", "claude-haiku-4-5", usage));
            await Assert.ThrowsAsync<ArgumentException>(() => limiter.RecordUsageAsync("reasoning", "", usage));
        }
        finally
        {
            CleanUp(dir);
        }
    }
}
