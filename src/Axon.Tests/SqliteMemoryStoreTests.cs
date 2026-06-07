using Axon.Core;
using Axon.Memory;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SqliteMemoryStore"/> (AXON_PRD.md §14) over a temp-file <see cref="AxonDatabase"/>:
/// upsert→get round-trips every field (dates byte-stable); a same-id upsert UPDATES in place; lexical
/// <see cref="SqliteMemoryStore.SearchAsync"/> ranks + honors <c>k</c> and the <see cref="MemoryOrigin"/>
/// partition (the trust seam — derived rows never surface in a user-origin query); pinned/get-all filters;
/// delete returns the removed count; and a second <see cref="AxonDatabase"/> over the same file keeps the rows
/// (migration idempotency) while the audit table stays intact. Fully offline — no LLM, no network.
/// </summary>
public sealed class SqliteMemoryStoreTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-mem-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    private static MemoryRecord Mem(
        string id, string content, MemoryOrigin origin = MemoryOrigin.User, bool pinned = false, string sourceRef = "")
    {
        var t = new DateTime(2026, 6, 1, 12, 30, 45, DateTimeKind.Utc);
        return new MemoryRecord(
            Id: id, Content: content, Origin: origin, SourceRef: sourceRef, Pinned: pinned,
            CreatedUtc: t, UpdatedUtc: t, LastRecalledUtc: t, RecallCount: 0);
    }

    [Fact]
    public async Task Upsert_Get_RoundTripsEveryField()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            var rec = Mem("m1", "I like lo-fi music for focus", MemoryOrigin.User, pinned: true);

            await store.UpsertAsync(rec);
            var got = await store.GetAsync("m1");

            Assert.NotNull(got);
            Assert.Equal(rec, got); // record value-equality covers content/origin/pinned/dates/counts
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Upsert_SameId_UpdatesInPlace_NoDuplicate()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            await store.UpsertAsync(Mem("m1", "first"));
            await store.UpsertAsync(Mem("m1", "second", pinned: true));

            var all = await store.GetAllAsync(null);
            Assert.Single(all);
            Assert.Equal("second", all[0].Content);
            Assert.True(all[0].Pinned);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Search_RanksByTermOverlap_AndHonorsK()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            await store.UpsertAsync(Mem("m1", "favorite music is lo-fi for focus"));
            await store.UpsertAsync(Mem("m2", "my dentist appointment is tuesday"));

            var hits = await store.SearchAsync("music focus", k: 5, originFilter: MemoryOrigin.User);
            Assert.NotEmpty(hits);
            Assert.Equal("m1", hits[0].Id); // the music row outranks the unrelated one

            var capped = await store.SearchAsync("music focus", k: 1, originFilter: MemoryOrigin.User);
            Assert.Single(capped);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Search_OriginFilter_PartitionsRetrieval()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            await store.UpsertAsync(Mem("u", "the user likes jazz", MemoryOrigin.User));
            await store.UpsertAsync(Mem("d", "a webpage mentioned jazz", MemoryOrigin.Derived, sourceRef: "https://x"));

            var userOnly = await store.SearchAsync("jazz", 5, MemoryOrigin.User);
            var derivedOnly = await store.SearchAsync("jazz", 5, MemoryOrigin.Derived);
            var both = await store.SearchAsync("jazz", 5, null);

            Assert.Equal(new[] { "u" }, userOnly.Select(m => m.Id).ToArray());
            Assert.Equal(new[] { "d" }, derivedOnly.Select(m => m.Id).ToArray());
            Assert.Equal(2, both.Count);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task GetPinned_ReturnsOnlyPinnedOfOrigin()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            await store.UpsertAsync(Mem("p", "pinned user fact", MemoryOrigin.User, pinned: true));
            await store.UpsertAsync(Mem("u", "unpinned user fact", MemoryOrigin.User, pinned: false));
            await store.UpsertAsync(Mem("d", "pinned derived (illegal in practice)", MemoryOrigin.Derived, pinned: true, sourceRef: "x"));

            var pinned = await store.GetPinnedAsync(MemoryOrigin.User, max: 8);
            Assert.Equal(new[] { "p" }, pinned.Select(m => m.Id).ToArray());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Delete_RemovesRows_ReturnsCount()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            await store.UpsertAsync(Mem("a", "one"));
            await store.UpsertAsync(Mem("b", "two"));
            await store.UpsertAsync(Mem("c", "three"));

            int removed = await store.DeleteAsync(new[] { "a", "c", "missing" });
            Assert.Equal(2, removed);

            var all = await store.GetAllAsync(null);
            Assert.Equal(new[] { "b" }, all.Select(m => m.Id).ToArray());
            Assert.Equal(0, await store.DeleteAsync(Array.Empty<string>()));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Migration_Idempotent_PersistsAcrossReopen_AuditIntact()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using (var db1 = new AxonDatabase(path))
            {
                var store = new SqliteMemoryStore(db1);
                await store.UpsertAsync(Mem("m1", "persist me", MemoryOrigin.User, pinned: true));
                // Audit table still works on the same DB (memories migration didn't disturb it).
                var audit = new SqliteAuditLog(db1, new FixedKey());
                await audit.AppendAsync("test.action", "user", "deadbeef", "ok");
                Assert.True(await audit.VerifyChainAsync());
            }

            // Re-open the SAME file: CREATE TABLE IF NOT EXISTS is a no-op; the memory persists.
            using var db2 = new AxonDatabase(path);
            var store2 = new SqliteMemoryStore(db2);
            var got = await store2.GetAsync("m1");
            Assert.NotNull(got);
            Assert.Equal("persist me", got!.Content);
            Assert.True(got.Pinned);
        }
        finally { CleanUp(dir); }
    }

    /// <summary>Deterministic 32-byte HMAC key so the real SqliteAuditLog is DPAPI-independent in tests.</summary>
    private sealed class FixedKey : IAppKeyProvider
    {
        public byte[] GetAuditHmacKey()
        {
            var k = new byte[32];
            for (int i = 0; i < k.Length; i++) k[i] = (byte)(0x42 + i);
            return k;
        }
    }
}
