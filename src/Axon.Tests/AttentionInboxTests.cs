using Axon;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="AttentionInbox"/> (workstream W9 — the SILENT default surface for a proactive nudge) over
/// a temp-file <see cref="AxonDatabase"/>, fully OFFLINE: add/read/mark-read/mark-all-read, the per-field char
/// caps, and the max-items cap (oldest pruned). Mirrors <c>ClipboardHistoryStoreTests</c>' temp-db harness.
/// </summary>
public sealed class AttentionInboxTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-attention-inbox-test-" + Guid.NewGuid().ToString("N"));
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
    public void Add_ThenGetRecent_RoundTrips()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);

            string? id = inbox.Add("Briefing", "Your morning briefing", "3 reminders, sunny, 72F", "board:briefing");
            Assert.NotNull(id);

            var recent = inbox.GetRecent();
            Assert.Single(recent);
            Assert.Equal(id, recent[0].Id);
            Assert.Equal("Briefing", recent[0].Category);
            Assert.Equal("Your morning briefing", recent[0].Title);
            Assert.Equal("3 reminders, sunny, 72F", recent[0].Body);
            Assert.Equal("board:briefing", recent[0].SourceRef);
            Assert.False(recent[0].Read);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void GetRecent_NewestFirst()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);

            inbox.Add("Briefing", "First", "", "");
            inbox.Add("Briefing", "Second", "", ""); // rowid DESC as the tiebreak means no sleep is needed for ordering

            var recent = inbox.GetRecent();
            Assert.Equal(2, recent.Count);
            Assert.Equal("Second", recent[0].Title);
            Assert.Equal("First", recent[1].Title);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void GetRecent_EmptyInbox_ReturnsEmpty()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);

            Assert.Empty(inbox.GetRecent());
        }
        finally { CleanUp(dir); }
    }

    // ── Read tracking ────────────────────────────────────────────────────────────

    [Fact]
    public void MarkRead_FlipsReadAndDropsFromUnreadCount()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);
            string id = inbox.Add("Briefing", "Item", "", "")!;

            Assert.Equal(1, inbox.GetUnreadCount());

            inbox.MarkRead(id);

            Assert.Equal(0, inbox.GetUnreadCount());
            Assert.True(inbox.GetRecent().Single().Read);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void MarkRead_UnknownId_NoOp()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);
            inbox.Add("Briefing", "Item", "", "");

            inbox.MarkRead("does-not-exist");

            Assert.Equal(1, inbox.GetUnreadCount()); // unaffected
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void MarkAllRead_ClearsEveryUnreadItem()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);
            inbox.Add("Briefing", "One", "", "");
            inbox.Add("MeetingRecap", "Two", "", "");
            inbox.Add("Watcher", "Three", "", "");
            Assert.Equal(3, inbox.GetUnreadCount());

            inbox.MarkAllRead();

            Assert.Equal(0, inbox.GetUnreadCount());
            Assert.All(inbox.GetRecent(), item => Assert.True(item.Read));
        }
        finally { CleanUp(dir); }
    }

    // ── Bounds: count cap + per-field size caps ─────────────────────────────────

    [Fact]
    public void Add_TruncatesOversizedTitleAndBody()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);

            string hugeTitle = new string('T', AttentionInbox.MaxTitleChars + 500);
            string hugeBody = new string('B', AttentionInbox.MaxBodyChars + 5000);
            inbox.Add("Briefing", hugeTitle, hugeBody, "");

            var item = inbox.GetRecent().Single();
            Assert.Equal(AttentionInbox.MaxTitleChars, item.Title.Length);
            Assert.Equal(AttentionInbox.MaxBodyChars, item.Body.Length);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Add_BeyondMaxItems_PrunesOldestFirst()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);

            for (int i = 0; i < AttentionInbox.MaxItems + 10; i++)
                inbox.Add("Briefing", $"Item {i}", "", "");

            var recent = inbox.GetRecent(limit: AttentionInbox.MaxItems + 50);
            Assert.Equal(AttentionInbox.MaxItems, recent.Count);
            // The newest survive; the oldest (Item 0..9) are gone.
            Assert.Contains(recent, r => r.Title == $"Item {AttentionInbox.MaxItems + 9}");
            Assert.DoesNotContain(recent, r => r.Title == "Item 0");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void GetRecent_RespectsLimit()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var inbox = new AttentionInbox(db);
            for (int i = 0; i < 5; i++) inbox.Add("Briefing", $"Item {i}", "", "");

            Assert.Equal(3, inbox.GetRecent(limit: 3).Count);
        }
        finally { CleanUp(dir); }
    }
}
