using System.Globalization;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ClipboardHistoryStore"/> (workstream C2b — local clipboard-text history) over a
/// temp-file <see cref="AxonDatabase"/>, fully OFFLINE: capture/CRUD, consecutive-capture dedupe, text
/// truncation, age-based retention pruning, and the max-entries cap. Mirrors
/// <c>TaskListStoreTests</c>' temp-db harness.
/// </summary>
public sealed class ClipboardHistoryStoreTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-clipboard-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    // ── Basic capture / retrieve ────────────────────────────────────────────────

    [Fact]
    public async Task AddAsync_ThenGetById_RoundTrips()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            bool added = await store.AddAsync("hello world", "chrome", retentionDays: 7);
            Assert.True(added);

            var recent = await store.SearchAsync(null, limit: 10);
            Assert.Single(recent);
            Assert.Equal("hello world", recent[0].Text);
            Assert.Equal("chrome", recent[0].SourceProcess);

            var byId = await store.GetByIdAsync(recent[0].Id);
            Assert.NotNull(byId);
            Assert.Equal("hello world", byId!.Text);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task GetById_UnknownId_ReturnsNull()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            Assert.Null(await store.GetByIdAsync("does-not-exist"));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddAsync_EmptyOrWhitespaceText_IsNoOp()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            Assert.False(await store.AddAsync("", "chrome", 7));
            Assert.False(await store.AddAsync("   ", "chrome", 7));
            Assert.Empty(await store.SearchAsync(null, 10));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddAsync_TruncatesTextPastCap()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            string huge = new string('x', ClipboardHistoryStore.MaxTextChars + 500);
            await store.AddAsync(huge, "notepad", 7);

            var recent = await store.SearchAsync(null, 10);
            Assert.Single(recent);
            Assert.Equal(ClipboardHistoryStore.MaxTextChars, recent[0].Text.Length);
        }
        finally { CleanUp(dir); }
    }

    // ── Dedupe (consecutive) ─────────────────────────────────────────────────────

    [Fact]
    public async Task AddAsync_ConsecutiveDuplicate_IsSkipped()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            Assert.True(await store.AddAsync("same text", "chrome", 7));
            Assert.False(await store.AddAsync("same text", "chrome", 7)); // dedupe: no-op

            var recent = await store.SearchAsync(null, 10);
            Assert.Single(recent);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddAsync_NonConsecutiveDuplicate_IsCapturedAgain()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            Assert.True(await store.AddAsync("A", "chrome", 7));
            Assert.True(await store.AddAsync("B", "chrome", 7));
            // "A" again — NOT consecutive (the immediately-previous entry is "B") — must capture.
            Assert.True(await store.AddAsync("A", "chrome", 7));

            var recent = await store.SearchAsync(null, 10);
            Assert.Equal(3, recent.Count);
        }
        finally { CleanUp(dir); }
    }

    // ── Search ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SearchAsync_NewestFirst()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            await store.AddAsync("first", "chrome", 7);
            await store.AddAsync("second", "chrome", 7);
            await store.AddAsync("third", "chrome", 7);

            var recent = await store.SearchAsync(null, 10);
            Assert.Equal(new[] { "third", "second", "first" }, recent.Select(r => r.Text));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task SearchAsync_FiltersByQuery_CaseInsensitive()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            await store.AddAsync("the invoice number is 12345", "outlook", 7);
            await store.AddAsync("a completely unrelated snippet", "chrome", 7);

            var results = await store.SearchAsync("INVOICE", 10);
            Assert.Single(results);
            Assert.Contains("invoice", results[0].Text);
        }
        finally { CleanUp(dir); }
    }

    // ── Retention (age) ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AddAsync_PrunesEntriesOlderThanRetentionDays()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            await store.AddAsync("old entry", "chrome", 7);
            // Backdate it directly (the store has no settable clock) to 10 days ago — older than a 7-day window.
            db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE clipboard_history SET created_utc = $t;";
                cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.AddDays(-10).ToString("O", CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            });

            // A new (different-text) capture triggers the retention sweep.
            await store.AddAsync("fresh entry", "chrome", retentionDays: 7);

            var recent = await store.SearchAsync(null, 10);
            Assert.Single(recent);
            Assert.Equal("fresh entry", recent[0].Text);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task AddAsync_NonPositiveRetention_FallsBackToDefault()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            // retentionDays=0 must not mean "prune everything immediately" — falls back to the 7-day default.
            await store.AddAsync("entry one", "chrome", retentionDays: 0);
            await store.AddAsync("entry two", "chrome", retentionDays: 0);

            var recent = await store.SearchAsync(null, 10);
            Assert.Equal(2, recent.Count);
        }
        finally { CleanUp(dir); }
    }

    // ── Max-entries cap ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AddAsync_PrunesOldestPastMaxEntriesCap()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            int overCap = ClipboardHistoryStore.MaxEntries + 5;
            for (int i = 0; i < overCap; i++)
                await store.AddAsync($"entry-{i:D4}", "chrome", 3650); // long retention so only the cap prunes

            var recent = await store.SearchAsync(null, limit: overCap + 10);
            Assert.Equal(ClipboardHistoryStore.MaxEntries, recent.Count);
            Assert.DoesNotContain(recent, r => r.Text == "entry-0000");
            Assert.Contains(recent, r => r.Text == $"entry-{overCap - 1:D4}");
        }
        finally { CleanUp(dir); }
    }

    // ── Purge ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PurgeAllAsync_DeletesEverything_ReturnsCount()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);

            await store.AddAsync("one", "chrome", 7);
            await store.AddAsync("two", "chrome", 7);

            int removed = await store.PurgeAllAsync();
            Assert.Equal(2, removed);
            Assert.Empty(await store.SearchAsync(null, 10));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task PurgeAllAsync_OnEmptyStore_ReturnsZero()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ClipboardHistoryStore(db);
            Assert.Equal(0, await store.PurgeAllAsync());
        }
        finally { CleanUp(dir); }
    }

    // ── Migration idempotency ────────────────────────────────────────────────────

    [Fact]
    public async Task Migration_ReopeningDatabase_PreservesData()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using (var db1 = new AxonDatabase(path))
            {
                var store1 = new ClipboardHistoryStore(db1);
                await store1.AddAsync("persisted entry", "chrome", 7);
            }

            using var db2 = new AxonDatabase(path);
            var store2 = new ClipboardHistoryStore(db2);
            var recent = await store2.SearchAsync(null, 10);
            Assert.Single(recent);
            Assert.Equal("persisted entry", recent[0].Text);
        }
        finally { CleanUp(dir); }
    }
}
