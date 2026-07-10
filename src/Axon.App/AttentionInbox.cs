using System.Globalization;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon;

/// <summary>One silent proactive item waiting in the attention inbox.</summary>
public sealed record AttentionInboxItem(
    string Id, string Category, string Title, string Body, string SourceRef, DateTime CreatedUtc, bool Read);

/// <summary>
/// AttentionInbox (workstream W9): the DEFAULT surface for a proactive nudge that used to barge onto the
/// foreground with voice (the daily briefing, the meeting-recap auto-show). Instead of interrupting, the
/// caller adds a small item HERE and the user opens it on their own schedule (an island status-peek badge
/// today; a future W1 Command Center list reads the same store). Backed by its own <c>attention_inbox</c>
/// table, added ADDITIVELY to <see cref="AxonDatabase"/>'s migration (a name distinct from any other
/// workstream's table). Mirrors <see cref="Axon.Storage.ClipboardHistoryStore"/>'s posture: every access goes
/// through the serialized <see cref="AxonDatabase.WithConnection{T}"/>, and every write is bounded BOTH by a
/// count cap (<see cref="MaxItems"/>) and a per-field size cap (<see cref="MaxTitleChars"/> /
/// <see cref="MaxBodyChars"/>) so the store can never grow unbounded. Never throws out of a public member — a
/// storage failure is logged and degrades to a no-op / empty read, so a broken inbox can never crash a
/// proactive tick or the island peek that reads it.
/// </summary>
public sealed class AttentionInbox
{
    /// <summary>Hard cap on total items — oldest rows are pruned past this on every add.</summary>
    public const int MaxItems = 100;

    /// <summary>Hard cap on a single item's title.</summary>
    public const int MaxTitleChars = 200;

    /// <summary>Hard cap on a single item's body — a summary, not a full board/transcript.</summary>
    public const int MaxBodyChars = 2_000;

    private readonly AxonDatabase _database;

    public AttentionInbox(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>
    /// Adds one silent item. Truncates <paramref name="title"/>/<paramref name="body"/> to their caps, then
    /// prunes to <see cref="MaxItems"/> (oldest first). Returns the new item's id, or null on a storage
    /// failure (logged; never throws).
    /// </summary>
    /// <param name="category">Short tag mirroring <c>ProactiveService</c>'s categories ("Briefing", "MeetingRecap", "Watcher", …).</param>
    /// <param name="title">Short headline shown in the peek list.</param>
    /// <param name="body">A brief summary — NOT the full board/transcript (this is an inbox entry, not storage for it).</param>
    /// <param name="sourceRef">Optional reference the caller can use to re-open the full content (e.g. a board/meeting id). Empty when n/a.</param>
    public string? Add(string category, string title, string body, string sourceRef = "")
    {
        try
        {
            string id = Guid.NewGuid().ToString("N");
            string t = Truncate(title, MaxTitleChars);
            string b = Truncate(body, MaxBodyChars);
            string cat = (category ?? "").Trim();
            string src = (sourceRef ?? "").Trim();
            string createdUtc = DateString(DateTime.UtcNow);

            _database.WithConnection(conn =>
            {
                using var tx = conn.BeginTransaction();
                using (var insert = conn.CreateCommand())
                {
                    insert.Transaction = tx;
                    insert.CommandText = """
                        INSERT INTO attention_inbox (id, category, title, body, source_ref, created_utc, is_read)
                        VALUES ($id, $cat, $title, $body, $src, $created, 0);
                        """;
                    insert.Parameters.AddWithValue("$id", id);
                    insert.Parameters.AddWithValue("$cat", cat);
                    insert.Parameters.AddWithValue("$title", t);
                    insert.Parameters.AddWithValue("$body", b);
                    insert.Parameters.AddWithValue("$src", src);
                    insert.Parameters.AddWithValue("$created", createdUtc);
                    insert.ExecuteNonQuery();
                }
                PruneOldestBeyondCap(conn, tx);
                tx.Commit();
            });
            return id;
        }
        catch (Exception ex)
        {
            Logger.Log($"[AttentionInbox] add failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Most recent items, newest first — the clean public read API for the island peek / Command Center.</summary>
    public IReadOnlyList<AttentionInboxItem> GetRecent(int limit = 20)
    {
        if (limit <= 0) limit = 20;
        try
        {
            return _database.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT id, category, title, body, source_ref, created_utc, is_read FROM attention_inbox " +
                    "ORDER BY created_utc DESC, rowid DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$limit", limit);
                using var reader = cmd.ExecuteReader();
                var result = new List<AttentionInboxItem>();
                while (reader.Read())
                    result.Add(ReadItem(reader));
                return (IReadOnlyList<AttentionInboxItem>)result;
            });
        }
        catch (Exception ex)
        {
            Logger.Log($"[AttentionInbox] read failed: {ex.Message}");
            return Array.Empty<AttentionInboxItem>();
        }
    }

    /// <summary>Count of items never marked read — the island peek's badge count.</summary>
    public int GetUnreadCount()
    {
        try
        {
            return _database.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM attention_inbox WHERE is_read = 0;";
                return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            });
        }
        catch (Exception ex)
        {
            Logger.Log($"[AttentionInbox] unread-count failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>Marks one item read (opened). No-op if the id doesn't exist.</summary>
    public void MarkRead(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        try
        {
            _database.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE attention_inbox SET is_read = 1 WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            });
        }
        catch (Exception ex) { Logger.Log($"[AttentionInbox] mark-read failed: {ex.Message}"); }
    }

    /// <summary>Marks every item read (the peek's "clear" action).</summary>
    public void MarkAllRead()
    {
        try
        {
            _database.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE attention_inbox SET is_read = 1 WHERE is_read = 0;";
                cmd.ExecuteNonQuery();
            });
        }
        catch (Exception ex) { Logger.Log($"[AttentionInbox] mark-all-read failed: {ex.Message}"); }
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static void PruneOldestBeyondCap(SqliteConnection conn, SqliteTransaction tx)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = "SELECT COUNT(*) FROM attention_inbox;";
        long count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count <= MaxItems) return;

        int excess = (int)(count - MaxItems);
        using var pruneCmd = conn.CreateCommand();
        pruneCmd.Transaction = tx;
        pruneCmd.CommandText = """
            DELETE FROM attention_inbox WHERE id IN (
                SELECT id FROM attention_inbox ORDER BY created_utc ASC, rowid ASC LIMIT $excess
            );
            """;
        pruneCmd.Parameters.AddWithValue("$excess", excess);
        pruneCmd.ExecuteNonQuery();
    }

    private static AttentionInboxItem ReadItem(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Category: reader.GetString(1),
        Title: reader.GetString(2),
        Body: reader.GetString(3),
        SourceRef: reader.GetString(4),
        CreatedUtc: ParseDate(reader.GetString(5)),
        Read: reader.GetInt32(6) != 0);

    private static string Truncate(string? s, int max)
    {
        string trimmed = (s ?? "").Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
