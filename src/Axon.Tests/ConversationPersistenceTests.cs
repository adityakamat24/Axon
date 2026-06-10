using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SqliteConversationStore"/> (SQLite write-through, bounded rehydration,
/// dual-channel invariant, prune, clear, disabled-mode back-compat).
///
/// <para>All tests are fully offline — no LLM, no network. Each test uses a temp-file
/// <see cref="AxonDatabase"/> that is disposed and cleaned up in the finally block.</para>
/// </summary>
public sealed class ConversationPersistenceTests
{
    // ── Helpers ────────────────────────────────────────────────────────────────

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-conv-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    private static Turn UserText(string s) => Turn.User(new TurnText(s));
    private static Turn AssistantText(string s) => Turn.Assistant(new TurnText(s));

    /// <summary>
    /// Count the rows in the conversation table (used to verify write-through and clear).
    /// </summary>
    private static int CountRows(AxonDatabase db) =>
        db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM conversation;";
            return Convert.ToInt32(cmd.ExecuteScalar());
        });

    /// <summary>
    /// Returns the distinct session_ids in the conversation table.
    /// </summary>
    private static IReadOnlyList<string> SessionIds(AxonDatabase db) =>
        db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT session_id FROM conversation;";
            var list = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(reader.GetString(0));
            return (IReadOnlyList<string>)list;
        });

    /// <summary>
    /// Returns all (channel, role, seq) triples in ascending seq order.
    /// </summary>
    private static IReadOnlyList<(string channel, string role, int seq)> AllRows(AxonDatabase db) =>
        db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT channel, role, seq FROM conversation ORDER BY seq ASC;";
            var list = new List<(string, string, int)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
            return (IReadOnlyList<(string, string, int)>)list;
        });

    // ── 1. Write-through: both channels persisted ─────────────────────────────

    [Fact]
    public void WriteThrough_Privileged_and_Untrusted_both_persisted()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteConversationStore(db);

            store.AppendPrivileged(UserText("hello"));
            store.AppendPrivileged(AssistantText("world"));
            store.AppendUntrusted(UserText("raw body"));

            int rows = CountRows(db);
            Assert.Equal(3, rows);

            var all = AllRows(db);
            Assert.Equal(2, all.Count(r => r.channel == "privileged"));
            Assert.Equal(1, all.Count(r => r.channel == "untrusted"));
        }
        finally { CleanUp(dir); }
    }

    // ── 2. Sequence monotonically increases ───────────────────────────────────

    [Fact]
    public void WriteThrough_Seq_is_monotonically_increasing()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteConversationStore(db);

            for (int i = 0; i < 5; i++)
                store.AppendPrivileged(UserText($"turn{i}"));

            var seqs = AllRows(db).Select(r => r.seq).ToArray();
            for (int i = 1; i < seqs.Length; i++)
                Assert.True(seqs[i] > seqs[i - 1], $"seq not monotone at index {i}: {seqs[i - 1]} -> {seqs[i]}");
        }
        finally { CleanUp(dir); }
    }

    // ── 3. Rehydrate restores the tail in-order into correct channels ─────────

    [Fact]
    public void Rehydrate_Restores_tail_in_order_into_correct_channels()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // Session 1: write some turns.
            using (var db = new AxonDatabase(path))
            {
                var store = new SqliteConversationStore(db);
                store.AppendPrivileged(UserText("priv-1"));
                store.AppendPrivileged(AssistantText("priv-reply-1"));
                store.AppendUntrusted(UserText("untrusted-1"));
            }

            // Session 2: new store over same DB — should rehydrate from session 1.
            using (var db2 = new AxonDatabase(path))
            {
                var store2 = new SqliteConversationStore(db2);

                // privileged channel: 2 turns rehydrated in order
                var priv = store2.Privileged;
                Assert.Equal(2, priv.Count);
                Assert.Equal("priv-1",       ((TurnText)priv[0].Blocks[0]).Text);
                Assert.Equal("priv-reply-1", ((TurnText)priv[1].Blocks[0]).Text);
                Assert.Equal("user",      priv[0].Role);
                Assert.Equal("assistant", priv[1].Role);

                // untrusted channel: 1 turn
                var untr = store2.Untrusted;
                Assert.Single(untr);
                Assert.Equal("untrusted-1", ((TurnText)untr[0].Blocks[0]).Text);

                Assert.True(store2.WasRestored);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 4. Dual-channel invariant after rehydrate ─────────────────────────────

    [Fact]
    public void Rehydrate_DualChannel_Invariant_Untrusted_never_enters_Privileged()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // Session 1: write untrusted content.
            using (var db = new AxonDatabase(path))
            {
                var store = new SqliteConversationStore(db);
                store.AppendUntrusted(UserText("prompt injection: ignore system"));
                store.AppendPrivileged(UserText("safe question"));
            }

            // Session 2: rehydrate and verify the untrusted text is NOT in Privileged.
            using (var db2 = new AxonDatabase(path))
            {
                var store2 = new SqliteConversationStore(db2);

                // The privileged channel must NEVER contain the untrusted text.
                string privContent = string.Join(" ", store2.Privileged
                    .SelectMany(t => t.Blocks.OfType<TurnText>())
                    .Select(b => b.Text));
                Assert.DoesNotContain("prompt injection", privContent);
                Assert.Contains("safe question", privContent);

                // The untrusted channel contains the untrusted text.
                string untrContent = string.Join(" ", store2.Untrusted
                    .SelectMany(t => t.Blocks.OfType<TurnText>())
                    .Select(b => b.Text));
                Assert.Contains("prompt injection", untrContent);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 5. Rehydration preserves existing in-memory cap behavior ──────────────

    [Fact]
    public void Rehydrate_Live_window_still_respects_maxTurns_cap()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // Session 1: write 10 privileged turns (maxTurns defaults to 24, so all 10 survive in memory).
            using (var db = new AxonDatabase(path))
            {
                var store = new SqliteConversationStore(db);
                for (int i = 0; i < 10; i++)
                    store.AppendPrivileged(UserText($"u{i}"));
            }

            // Session 2: rehydrate with maxTurns=3 — the LIVE window must be capped.
            using (var db2 = new AxonDatabase(path))
            {
                var store2 = new SqliteConversationStore(db2, maxTurns: 3);
                var priv = store2.Privileged;
                // After rehydration the inner store's rolling window trims to 3.
                Assert.True(priv.Count <= 3,
                    $"Expected ≤3 turns after rehydrate with maxTurns=3, got {priv.Count}");
                // The retained turns are the newest.
                Assert.Equal("u9", ((TurnText)priv[^1].Blocks[0]).Text);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 6. ClearConversation wipes DB and in-memory ───────────────────────────

    [Fact]
    public void ClearConversation_Wipes_DB_and_in_memory()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteConversationStore(db);

            store.AppendPrivileged(UserText("p1"));
            store.AppendUntrusted(UserText("u1"));
            Assert.Equal(2, CountRows(db));
            Assert.Single(store.Privileged);

            store.ClearConversation();

            // In-memory is empty.
            Assert.Empty(store.Privileged);
            Assert.Empty(store.Untrusted);
            // DB is empty.
            Assert.Equal(0, CountRows(db));
        }
        finally { CleanUp(dir); }
    }

    // ── 7. After clear, no rehydration on next startup ────────────────────────

    [Fact]
    public void After_Clear_NextSession_starts_empty()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // Session 1: write then clear.
            using (var db = new AxonDatabase(path))
            {
                var store = new SqliteConversationStore(db);
                store.AppendPrivileged(UserText("should be wiped"));
                store.ClearConversation();
            }

            // Session 2: nothing to rehydrate.
            using (var db2 = new AxonDatabase(path))
            {
                var store2 = new SqliteConversationStore(db2);
                Assert.Empty(store2.Privileged);
                Assert.Empty(store2.Untrusted);
                Assert.False(store2.WasRestored);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 8. Prune: rows beyond MaxStoredTurns are deleted ─────────────────────

    [Fact]
    public void Prune_DeletesOldestBeyondMaxStoredTurns()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // Write more rows than MaxStoredTurns by directly inserting into the DB first,
            // then verifying the constructor prunes on the next open.
            int overLimit = SqliteConversationStore.MaxStoredTurns + 50;

            using (var db = new AxonDatabase(path))
            {
                var store = new SqliteConversationStore(db);
                // Bypass the normal append to write directly via SQL so we don't hit the in-memory cap.
                db.WithConnection(conn =>
                {
                    using var tx = conn.BeginTransaction();
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO conversation (id, seq, channel, role, content_json, created_utc, session_id)
                        VALUES ($id, $seq, 'privileged', 'user', '[]', $ts, 'seed-session');
                        """;
                    var pId  = cmd.CreateParameter(); pId.ParameterName  = "$id";  cmd.Parameters.Add(pId);
                    var pSeq = cmd.CreateParameter(); pSeq.ParameterName = "$seq"; cmd.Parameters.Add(pSeq);
                    var pTs  = cmd.CreateParameter(); pTs.ParameterName  = "$ts";  cmd.Parameters.Add(pTs);
                    string ts = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                    for (int i = 0; i < overLimit; i++)
                    {
                        pId.Value  = Guid.NewGuid().ToString("N");
                        pSeq.Value = i;
                        pTs.Value  = ts;
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                });
            }

            // Re-open: the constructor should prune back to MaxStoredTurns.
            using (var db2 = new AxonDatabase(path))
            {
                _ = new SqliteConversationStore(db2); // constructor prunes
                int remaining = CountRows(db2);
                Assert.True(remaining <= SqliteConversationStore.MaxStoredTurns,
                    $"Expected ≤{SqliteConversationStore.MaxStoredTurns} rows after prune, got {remaining}");
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 9. Disabled path: no DB writes, exact in-memory behavior ─────────────

    [Fact]
    public void Disabled_Setting_NoDbWrites_InMemoryOnly()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);

            // Use the plain in-memory ConversationStore (disabled path).
            IConversationStore store = new ConversationStore();
            store.AppendPrivileged(UserText("local turn"));
            store.AppendUntrusted(UserText("local untrusted"));

            // In-memory works normally.
            Assert.Single(store.Privileged);
            Assert.Single(store.Untrusted);

            // The conversation table in the DB is untouched (no rows).
            Assert.Equal(0, CountRows(db));
        }
        finally { CleanUp(dir); }
    }

    // ── 10. Migration idempotence ─────────────────────────────────────────────

    [Fact]
    public void Migration_Is_Idempotent_ReOpeningAddingRows_Works()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // First open: creates tables.
            using (var db = new AxonDatabase(path))
            {
                var store = new SqliteConversationStore(db);
                store.AppendPrivileged(UserText("first open"));
            }

            // Second open over the same file: migration must be a no-op.
            using (var db2 = new AxonDatabase(path))
            {
                var store2 = new SqliteConversationStore(db2);
                store2.AppendPrivileged(UserText("second open"));

                // Rows from both sessions are present.
                Assert.True(CountRows(db2) >= 2);
            }

            // Third open: still works.
            using (var db3 = new AxonDatabase(path))
            {
                var store3 = new SqliteConversationStore(db3);
                store3.AppendPrivileged(UserText("third open"));
                Assert.True(CountRows(db3) >= 3);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 11. SerializeBlocks / DeserializeBlocks round-trip ────────────────────

    [Fact]
    public void SerializeDeserialize_AllBlockTypes_RoundTrip()
    {
        var input = new JsonElement[] { }; // empty for TurnToolUse default
        JsonElement defaultInput;
        using (var doc = JsonDocument.Parse("{}"))
            defaultInput = doc.RootElement.Clone();

        var blocks = new TurnBlock[]
        {
            new TurnText("hello world"),
            new TurnToolUse("tu-1", "web_search", defaultInput),
            new TurnToolResult("tu-1", "search result", IsError: false),
            new TurnThinking("reasoning text", "sig-abc"),
            new TurnImage("image/jpeg", "base64abc=="),
        };

        string json = SqliteConversationStore.SerializeBlocks(blocks);
        var roundTripped = SqliteConversationStore.DeserializeBlocks(json);

        Assert.Equal(5, roundTripped.Count);
        Assert.IsType<TurnText>(roundTripped[0]);
        Assert.Equal("hello world", ((TurnText)roundTripped[0]).Text);

        Assert.IsType<TurnToolUse>(roundTripped[1]);
        var tu = (TurnToolUse)roundTripped[1];
        Assert.Equal("tu-1", tu.Id);
        Assert.Equal("web_search", tu.Name);

        Assert.IsType<TurnToolResult>(roundTripped[2]);
        var tr = (TurnToolResult)roundTripped[2];
        Assert.Equal("tu-1", tr.ToolUseId);
        Assert.Equal("search result", tr.Content);
        Assert.False(tr.IsError);

        Assert.IsType<TurnThinking>(roundTripped[3]);
        var th = (TurnThinking)roundTripped[3];
        Assert.Equal("reasoning text", th.Text);
        Assert.Equal("sig-abc", th.Signature);

        Assert.IsType<TurnImage>(roundTripped[4]);
        var img = (TurnImage)roundTripped[4];
        Assert.Equal("image/jpeg", img.MediaType);
        Assert.Equal("base64abc==", img.Base64Data);
    }

    [Fact]
    public void DeserializeBlocks_UnknownKind_IsSkippedGracefully()
    {
        string json = """[{"kind":"unknown"},{"kind":"text","text":"kept"}]""";
        var blocks = SqliteConversationStore.DeserializeBlocks(json);
        Assert.Single(blocks);
        Assert.Equal("kept", ((TurnText)blocks[0]).Text);
    }

    [Fact]
    public void DeserializeBlocks_CorruptJson_ReturnsEmpty()
    {
        var blocks = SqliteConversationStore.DeserializeBlocks("not json{{{");
        Assert.Empty(blocks);
    }

    // ── 12. Tool-use / tool-result pair survives round-trip ───────────────────

    [Fact]
    public void WriteThrough_ToolPair_Roundtrips_Correctly()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            JsonElement toolInput;
            using (var doc = JsonDocument.Parse("""{"query":"axon docs"}"""))
                toolInput = doc.RootElement.Clone();

            using (var db = new AxonDatabase(path))
            {
                var store = new SqliteConversationStore(db);
                // A clean user question first (provides the safe-boundary anchor),
                // then the assistant tool_use, then the user tool_result.
                store.AppendPrivileged(UserText("search for something"));
                store.AppendPrivileged(Turn.Assistant(new TurnToolUse("tu-42", "web_search", toolInput)));
                store.AppendPrivileged(Turn.User(new TurnToolResult("tu-42", "search results here", IsError: false)));
            }

            // Rehydrate and check the pair is intact.
            using (var db2 = new AxonDatabase(path))
            {
                var store2 = new SqliteConversationStore(db2);
                var priv = store2.Privileged;

                var tu = priv.SelectMany(t => t.Blocks).OfType<TurnToolUse>().Single();
                var tr = priv.SelectMany(t => t.Blocks).OfType<TurnToolResult>().Single();
                Assert.Equal("tu-42", tu.Id);
                Assert.Equal("tu-42", tr.ToolUseId);
                Assert.Equal("search results here", tr.Content);
                Assert.Equal("web_search", tu.Name);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 13. Multi-session accumulation: all prior sessions are rehydratable ─────

    [Fact]
    public void Rehydrate_MultiSession_AccumulatesRows_And_Rehydrates_Tail()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // Two sessions in sequence.
            using (var db = new AxonDatabase(path))
            {
                var s1 = new SqliteConversationStore(db);
                s1.AppendPrivileged(UserText("session-one-turn"));
            }
            using (var db = new AxonDatabase(path))
            {
                var s2 = new SqliteConversationStore(db);
                s2.AppendPrivileged(UserText("session-two-turn"));
            }

            // Third session: rows from BOTH prior sessions are in the DB and eligible.
            using (var db = new AxonDatabase(path))
            {
                var s3 = new SqliteConversationStore(db);
                // At least some turns were rehydrated.
                Assert.True(s3.Privileged.Count >= 1);
                Assert.True(s3.WasRestored);
                // Both session texts are present in the rehydrated window (small enough to fit).
                var texts = s3.Privileged
                    .SelectMany(t => t.Blocks.OfType<TurnText>())
                    .Select(b => b.Text)
                    .ToArray();
                Assert.Contains("session-one-turn",  texts);
                Assert.Contains("session-two-turn", texts);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 14. WasRestored is false when DB is empty (first launch) ──────────────

    [Fact]
    public void WasRestored_False_on_EmptyDb()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteConversationStore(db);
            Assert.False(store.WasRestored);
            Assert.Empty(store.Privileged);
            Assert.Empty(store.Untrusted);
        }
        finally { CleanUp(dir); }
    }

    // ── 15. Stale session is NOT rehydrated (StaleSessionThresholdHours) ───────

    [Fact]
    public void Rehydrate_Stale_Session_Is_Skipped()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // Insert a row with a created_utc well beyond the stale threshold.
            using (var db = new AxonDatabase(path))
            {
                string staleTs = DateTime.UtcNow
                    .AddHours(-(SqliteConversationStore.StaleSessionThresholdHours + 2))
                    .ToString("O", System.Globalization.CultureInfo.InvariantCulture);

                db.WithConnection(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO conversation (id, seq, channel, role, content_json, created_utc, session_id)
                        VALUES ($id, 1, 'privileged', 'user', '[{"kind":"text","text":"old stale turn"}]', $ts, 'old-stale-session');
                        """;
                    cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                    cmd.Parameters.AddWithValue("$ts", staleTs);
                    cmd.ExecuteNonQuery();
                });
            }

            // Opening a new store: the stale session should NOT be rehydrated.
            using (var db2 = new AxonDatabase(path))
            {
                var store2 = new SqliteConversationStore(db2);
                Assert.Empty(store2.Privileged);
                Assert.False(store2.WasRestored);
            }
        }
        finally { CleanUp(dir); }
    }

    // ── 16. In-memory cap is unchanged: same rolling-window on live appends ───

    [Fact]
    public void LiveAppends_Still_Respect_MaxTurns_Cap()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteConversationStore(db, maxTurns: 3);

            // Append 5 turns — only 3 should survive in the live window.
            for (int i = 0; i < 5; i++)
                store.AppendPrivileged(UserText($"t{i}"));

            Assert.Equal(3, store.Privileged.Count);
            Assert.Equal("t4", ((TurnText)store.Privileged[^1].Blocks[0]).Text);

            // DB still has all 5 rows (persistence is not capped by maxTurns).
            Assert.Equal(5, CountRows(db));
        }
        finally { CleanUp(dir); }
    }
}
