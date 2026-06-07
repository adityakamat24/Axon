using Axon.Core;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SqliteAuditLog.ListAsync"/> (Batch 6 observability — the read surface that backs the
/// tray audit-log viewer): newest-first ordering, correct field + chain mapping, the limit cap, and beforeSeq
/// keyset paging. Uses a temp-file <see cref="AxonDatabase"/> + fixed HMAC key; fully offline. The method is on
/// the CONCRETE class only (not <see cref="IAuditLog"/>), so this is the genuine coverage for it.
/// </summary>
public sealed class AuditLogListTests
{
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key = new byte[32];
        public FixedKeyProvider() { for (int i = 0; i < 32; i++) _key[i] = (byte)(0x42 + i); }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-auditlist-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static async Task AppendN(SqliteAuditLog log, int n)
    {
        for (int i = 0; i < n; i++)
            await log.AppendAsync($"action.{i}", $"scope.{i}", $"args-sha-{i}", $"result-{i}");
    }

    [Fact]
    public async Task ListAsync_ReturnsNewestFirst_WithCorrectMapping()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());
            await AppendN(log, 5);

            var rows = await log.ListAsync();

            Assert.Equal(5, rows.Count);
            Assert.Equal(5, rows[0].Seq);
            Assert.Equal(1, rows[^1].Seq);
            Assert.True(rows.Zip(rows.Skip(1)).All(p => p.First.Seq > p.Second.Seq)); // strictly descending
            // Field mapping on the newest row (action.4 etc.).
            Assert.Equal("action.4", rows[0].Action);
            Assert.Equal("scope.4", rows[0].Scope);
            Assert.Equal("args-sha-4", rows[0].ArgsSha256);
            Assert.Equal("result-4", rows[0].Result);
            // Chain fields preserved: the newest row links to the prior row's hmac.
            Assert.Equal(rows[1].Hmac, rows[0].PrevHash);
            Assert.All(rows, r => Assert.Equal(DateTimeKind.Utc, r.TsUtc.Kind));
            Assert.All(rows, r => Assert.NotEqual(default, r.TsUtc));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ListAsync_HonorsLimit()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());
            await AppendN(log, 10);

            var page = await log.ListAsync(limit: 3);
            Assert.Equal(new long[] { 10, 9, 8 }, page.Select(r => r.Seq).ToArray());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ListAsync_BeforeSeq_PagesOlderRows()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());
            await AppendN(log, 10);

            var first = await log.ListAsync(limit: 4);
            Assert.Equal(new long[] { 10, 9, 8, 7 }, first.Select(r => r.Seq).ToArray());

            var next = await log.ListAsync(limit: 4, beforeSeq: first[^1].Seq); // < 7
            Assert.Equal(new long[] { 6, 5, 4, 3 }, next.Select(r => r.Seq).ToArray());

            var last = await log.ListAsync(limit: 4, beforeSeq: next[^1].Seq); // < 3
            Assert.Equal(new long[] { 2, 1 }, last.Select(r => r.Seq).ToArray()); // partial last page
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ListAsync_EmptyLog_ReturnsEmpty()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());
            Assert.Empty(await log.ListAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ListAsync_LimitZero_ReturnsEmpty()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var log = new SqliteAuditLog(db, new FixedKeyProvider());
            await AppendN(log, 3);
            Assert.Empty(await log.ListAsync(limit: 0));
        }
        finally { CleanUp(dir); }
    }
}
