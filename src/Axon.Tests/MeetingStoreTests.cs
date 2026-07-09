using System;
using System.Threading.Tasks;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="MeetingStore"/> (workstream F2 — local meeting-notes persistence) over a temp-file
/// <see cref="AxonDatabase"/>, fully OFFLINE: round-trip, search, get-by-id, retention pruning, and the
/// max-entries cap. Mirrors <c>ClipboardHistoryStoreTests</c>' temp-db harness.
/// </summary>
public sealed class MeetingStoreTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-meeting-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    [Fact]
    public async Task Add_Then_Get_RoundTrips()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var started = DateTime.UtcNow.AddMinutes(-30);
            var ended = DateTime.UtcNow;

            string id = await store.AddAsync("Standup", started, ended, 1800,
                "Me: hello\nThem: hi", "Recap text", retentionDays: 30);

            var got = await store.GetByIdAsync(id);
            Assert.NotNull(got);
            Assert.Equal("Standup", got!.Title);
            Assert.Equal(1800, got.DurationSec);
            Assert.Equal("Me: hello\nThem: hi", got.Transcript);
            Assert.Equal("Recap text", got.Recap);
            // Dates round-trip at second granularity through the ISO-8601 string columns.
            Assert.Equal(started.ToString("O")[..19], got.StartedUtc.ToString("O")[..19]);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Search_By_Text_And_Recent()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            var now = DateTime.UtcNow;
            await store.AddAsync("Budget sync", now.AddMinutes(-20), now.AddMinutes(-10), 600,
                "Me: discuss the quarterly budget", "recap", 30);
            await store.AddAsync("Hiring", now.AddMinutes(-5), now, 300,
                "Me: two open roles", "recap", 30);

            var all = await store.SearchAsync(null, 10);
            Assert.Equal(2, all.Count);
            Assert.Equal("Hiring", all[0].Title); // newest first

            var hits = await store.SearchAsync("budget", 10);
            Assert.Single(hits);
            Assert.Equal("Budget sync", hits[0].Title);

            var none = await store.SearchAsync("nonexistentword", 10);
            Assert.Empty(none);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Retention_Prunes_Old_Rows_On_Write()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);

            // An "old" meeting whose created_utc is 40 days ago — insert directly so we control created_utc.
            InsertWithCreated(db, "old", DateTime.UtcNow.AddDays(-40));
            // A fresh write with a 30-day retention window prunes the 40-day-old row.
            await store.AddAsync("fresh", DateTime.UtcNow, DateTime.UtcNow, 10, "t", "r", retentionDays: 30);

            var all = await store.SearchAsync(null, 50);
            Assert.Single(all);
            Assert.Equal("fresh", all[0].Title);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Truncates_Oversized_Transcript()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            string huge = new string('x', MeetingStore.MaxTranscriptChars + 5_000);
            string id = await store.AddAsync("big", DateTime.UtcNow, DateTime.UtcNow, 60, huge, "r", 30);
            var got = await store.GetByIdAsync(id);
            Assert.NotNull(got);
            Assert.Equal(MeetingStore.MaxTranscriptChars, got!.Transcript.Length);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task PurgeAll_Empties_The_Table()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new MeetingStore(db);
            await store.AddAsync("a", DateTime.UtcNow, DateTime.UtcNow, 10, "t", "r", 30);
            await store.AddAsync("b", DateTime.UtcNow, DateTime.UtcNow, 10, "t", "r", 30);
            int removed = await store.PurgeAllAsync();
            Assert.Equal(2, removed);
            Assert.Empty(await store.SearchAsync(null, 10));
        }
        finally { CleanUp(dir); }
    }

    private static void InsertWithCreated(AxonDatabase db, string title, DateTime createdUtc)
    {
        db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO meetings (id, title, started_utc, ended_utc, duration_sec, transcript, recap, created_utc)
                VALUES ($id, $title, $s, $e, 10, 't', 'r', $created);
                """;
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$s", createdUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$e", createdUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$created", createdUtc.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }
}
