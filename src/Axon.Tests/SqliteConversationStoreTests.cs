using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Phase-B conversation persistence: <see cref="SqliteConversationStore"/> round-trips turns through
/// SQLite, enforces cap + tool-pairing invariants at hydration, handles corrupt rows, respects the 6-hour
/// stale-session threshold, and preserves channel isolation on reload. Tests are written as "session 1
/// writes / session 2 restores" scenarios using two separate <see cref="SqliteConversationStore"/>
/// instances against the SAME database file.
/// </summary>
public sealed class SqliteConversationStoreTests : IDisposable
{
    // ── Temp-DB helpers ─────────────────────────────────────────────────────────────────────────
    private readonly string _dir;
    private readonly string _dbPath;

    public SqliteConversationStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "axon-conv-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "axon.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private AxonDatabase NewDb() => new AxonDatabase(_dbPath);

    // Convenience factories matching ConversationStoreTests style.
    private static Turn UserText(string s) => Turn.User(new TurnText(s));
    private static Turn AssistantText(string s) => Turn.Assistant(new TurnText(s));
    private static Turn AssistantToolUse(string id, string name) =>
        Turn.Assistant(new TurnToolUse(id, name, default));
    private static Turn UserToolResult(string toolUseId, string content) =>
        Turn.User(new TurnToolResult(toolUseId, content, false));

    // Insert a row directly into the conversation table (used to seed edge-case scenarios).
    private void InsertRow(AxonDatabase db, string channel, string role, string contentJson,
                           string? sessionId = null, DateTime? createdUtc = null)
    {
        db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO conversation (id, seq, channel, role, content_json, created_utc, session_id)
                VALUES ($id, $seq, $ch, $role, $content, $ts, $sid);
                """;
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$seq", 1);
            cmd.Parameters.AddWithValue("$ch", channel);
            cmd.Parameters.AddWithValue("$role", role);
            cmd.Parameters.AddWithValue("$content", contentJson);
            cmd.Parameters.AddWithValue("$ts", (createdUtc ?? DateTime.UtcNow).ToString("O"));
            cmd.Parameters.AddWithValue("$sid", sessionId ?? "prev-session-" + Guid.NewGuid().ToString("N"));
            cmd.ExecuteNonQuery();
        });
    }

    // ── WasRestored semantics ───────────────────────────────────────────────────────────────────

    [Fact]
    public void WasRestored_False_On_Empty_Db()
    {
        using var db = NewDb();
        var store = new SqliteConversationStore(db);
        Assert.False(store.WasRestored);
    }

    [Fact]
    public void WasRestored_True_After_Restart_With_Turns()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("hello"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.True(s2.WasRestored);
        }
    }

    // ── Round-trip: plain text turns ───────────────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_PlainTextTurns_RestoredInOrder()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("turn one"));
            s1.AppendPrivileged(AssistantText("turn two"));
            s1.AppendPrivileged(UserText("turn three"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            var priv = s2.Privileged;
            Assert.Equal(3, priv.Count);
            Assert.Equal("turn one",   ((TurnText)priv[0].Blocks[0]).Text);
            Assert.Equal("turn two",   ((TurnText)priv[1].Blocks[0]).Text);
            Assert.Equal("turn three", ((TurnText)priv[2].Blocks[0]).Text);
        }
    }

    // ── Round-trip: tool_use / tool_result pair ─────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_ToolUsePair_BothBlocksPresent_And_Matched()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("what's the weather?"));
            s1.AppendPrivileged(AssistantToolUse("tu-1", "data_lookup"));
            s1.AppendPrivileged(UserToolResult("tu-1", "20 degrees cloudy"));
            s1.AppendPrivileged(AssistantText("It is 20 degrees and cloudy."));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            var priv = s2.Privileged;
            Assert.Equal(4, priv.Count);

            var use    = priv.SelectMany(t => t.Blocks).OfType<TurnToolUse>().Single();
            var result = priv.SelectMany(t => t.Blocks).OfType<TurnToolResult>().Single();
            Assert.Equal("tu-1", use.Id);
            Assert.Equal("data_lookup", use.Name);
            Assert.Equal("tu-1", result.ToolUseId);
            Assert.Equal("20 degrees cloudy", result.Content);
        }
    }

    // ── Round-trip: tool_use with JSON input ────────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_ToolUseWithJsonInput_InputPreserved()
    {
        var inputJson = JsonDocument.Parse("""{"symbol":"AAPL","metric":"price"}""").RootElement.Clone();

        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("AAPL price?"));
            s1.AppendPrivileged(Turn.Assistant(new TurnToolUse("tu-2", "data_lookup", inputJson)));
            s1.AppendPrivileged(UserToolResult("tu-2", "189.25"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            var use = s2.Privileged.SelectMany(t => t.Blocks).OfType<TurnToolUse>().Single();
            Assert.Equal("AAPL", use.Input.GetProperty("symbol").GetString());
            Assert.Equal("price", use.Input.GetProperty("metric").GetString());
        }
    }

    // ── Round-trip: thinking block ──────────────────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_ThinkingBlock_TextAndSignaturePreserved()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("explain quantum entanglement"));
            s1.AppendPrivileged(Turn.Assistant(
                new TurnThinking("Let me think…", "sig-abc"),
                new TurnText("Quantum entanglement is…")));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            var asst = s2.Privileged[1];
            var th = asst.Blocks.OfType<TurnThinking>().Single();
            Assert.Equal("Let me think…", th.Text);
            Assert.Equal("sig-abc", th.Signature);
        }
    }

    // ── Channel isolation ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Channels_Never_Mix_On_Reload()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("privileged-turn"));
            s1.AppendUntrusted(UserText("untrusted-turn"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.Single(s2.Privileged);
            Assert.Single(s2.Untrusted);
            Assert.Equal("privileged-turn", ((TurnText)s2.Privileged[0].Blocks[0]).Text);
            Assert.Equal("untrusted-turn",  ((TurnText)s2.Untrusted[0].Blocks[0]).Text);
        }
    }

    [Fact]
    public void Untrusted_Channel_Isolated_Independently()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendUntrusted(UserText("raw web body"));
            s1.AppendUntrusted(AssistantText("distilled summary"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.Empty(s2.Privileged);
            Assert.Equal(2, s2.Untrusted.Count);
            Assert.Equal("raw web body",      ((TurnText)s2.Untrusted[0].Blocks[0]).Text);
            Assert.Equal("distilled summary", ((TurnText)s2.Untrusted[1].Blocks[0]).Text);
        }
    }

    // ── Cap applied on hydration ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Hydrate_Respects_MaxTurns_Cap()
    {
        // Write 10 clean user turns in session 1 with a generous cap.
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db, maxTurns: 50);
            for (int i = 0; i < 10; i++)
                s1.AppendPrivileged(UserText($"u{i}"));
        }

        // Session 2 with a tight 4-turn cap — only the newest 4 should be restored.
        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db, maxTurns: 4);
            var priv = s2.Privileged;
            Assert.Equal(4, priv.Count);
            Assert.Equal("u6", ((TurnText)priv[0].Blocks[0]).Text);
            Assert.Equal("u9", ((TurnText)priv[3].Blocks[0]).Text);
        }
    }

    [Fact]
    public void Hydrate_Respects_MaxChars_Budget()
    {
        // Session 1: write a huge turn then a small follow-up.
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db, maxTurns: 50, maxChars: 200_000);
            s1.AppendPrivileged(UserText("small q1"));
            s1.AppendPrivileged(AssistantText("small a1"));
            s1.AppendPrivileged(UserText(new string('x', 5000)));
            s1.AppendPrivileged(UserText("small q2")); // new clean boundary
        }

        // Session 2 with tight char budget — the huge turn must be aged out.
        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db, maxTurns: 50, maxChars: 1000);
            var priv = s2.Privileged;
            int total = priv.Sum(t => t.Blocks.OfType<TurnText>().Sum(b => b.Text.Length));
            Assert.True(total <= 1000, $"retained size {total} should be within budget");
            Assert.DoesNotContain(priv, t => ((TurnText)t.Blocks[0]).Text.Length == 5000);
        }
    }

    // ── Tool-pairing invariant at hydration ─────────────────────────────────────────────────────

    [Fact]
    public void Hydrate_Never_Starts_With_Orphaned_ToolResult()
    {
        // Session 1: write a sequence where a naive maxTurns=2 cut would land on the tool_result turn.
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db, maxTurns: 50);
            s1.AppendPrivileged(UserText("q1"));
            s1.AppendPrivileged(AssistantText("a1"));
            s1.AppendPrivileged(UserText("q2"));                        // clean boundary
            s1.AppendPrivileged(AssistantToolUse("tu-3", "read_file")); // tool_use
            s1.AppendPrivileged(UserToolResult("tu-3", "file body"));   // would be orphaned if cut here
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db, maxTurns: 2);
            var priv = s2.Privileged;

            // Front of the window must never be a tool_result.
            Assert.True(priv.Count >= 1);
            Assert.False(priv[0].Blocks[0] is TurnToolResult,
                "hydrated window must not open with an orphaned tool_result");

            // tool_use and its matching tool_result must both be present and paired.
            var use    = priv.SelectMany(t => t.Blocks).OfType<TurnToolUse>().Single();
            var result = priv.SelectMany(t => t.Blocks).OfType<TurnToolResult>().Single();
            Assert.Equal(use.Id, result.ToolUseId);
        }
    }

    [Fact]
    public void Hydrate_Loads_Nothing_When_Only_Orphaned_ToolResult()
    {
        // Seed a DB with only a user turn whose first block is a tool_result — no valid start boundary.
        using (var db = NewDb())
        {
            string json = SqliteConversationStore.SerializeBlocks(
                new TurnBlock[] { new TurnToolResult("tu-x", "body", false) });
            InsertRow(db, "privileged", "user", json);
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.Empty(s2.Privileged);
        }
    }

    // ── Stale-after-6h skips hydration ────────────────────────────────────────────────────────

    [Fact]
    public void Stale_Session_Over_Threshold_Skips_Hydration()
    {
        using (var db = NewDb())
        {
            string json = SqliteConversationStore.SerializeBlocks(
                new TurnBlock[] { new TurnText("stale turn") });
            InsertRow(db, "privileged", "user", json,
                      createdUtc: DateTime.UtcNow.AddHours(-(SqliteConversationStore.StaleSessionThresholdHours + 1)));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.False(s2.WasRestored, "stale session should not be hydrated");
            Assert.Empty(s2.Privileged);
        }
    }

    [Fact]
    public void Fresh_Session_Under_Threshold_Is_Hydrated()
    {
        using (var db = NewDb())
        {
            string json = SqliteConversationStore.SerializeBlocks(
                new TurnBlock[] { new TurnText("fresh turn") });
            InsertRow(db, "privileged", "user", json,
                      createdUtc: DateTime.UtcNow.AddHours(-1));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.True(s2.WasRestored);
            Assert.Single(s2.Privileged);
        }
    }

    // ── Corrupt row → skipped + logged + rest loads ─────────────────────────────────────────────

    [Fact]
    public void Corrupt_Json_Row_Skipped_And_Rest_Loads()
    {
        // Seed: valid row, corrupt row, valid row — all in the same "previous session".
        string prevSessionId = "prev-" + Guid.NewGuid().ToString("N");

        using (var db = NewDb())
        {
            string goodJson1 = SqliteConversationStore.SerializeBlocks(new TurnBlock[] { new TurnText("good turn 1") });
            string goodJson3 = SqliteConversationStore.SerializeBlocks(new TurnBlock[] { new TurnText("good turn 3") });

            db.WithConnection(conn =>
            {
                for (int i = 0; i < 3; i++)
                {
                    using var cmd = conn.CreateCommand();
                    string content = i == 1 ? "NOT VALID JSON {{{" : (i == 0 ? goodJson1 : goodJson3);
                    cmd.CommandText = """
                        INSERT INTO conversation (id, seq, channel, role, content_json, created_utc, session_id)
                        VALUES ($id, $seq, 'privileged', 'user', $content, $ts, $sid);
                        """;
                    cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                    cmd.Parameters.AddWithValue("$seq", i + 1);
                    cmd.Parameters.AddWithValue("$content", content);
                    cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
                    cmd.Parameters.AddWithValue("$sid", prevSessionId);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            // Only the 2 valid rows should be loaded.
            var priv = s2.Privileged;
            Assert.Equal(2, priv.Count);
            Assert.Equal("good turn 1", ((TurnText)priv[0].Blocks[0]).Text);
            Assert.Equal("good turn 3", ((TurnText)priv[1].Blocks[0]).Text);
        }
    }

    // ── Trim beyond 200 rows per channel on startup ──────────────────────────────────────────────

    [Fact]
    public void Prune_Removes_Excess_Rows_Beyond_MaxStoredTurns()
    {
        // Insert more than MaxStoredTurns rows directly.
        string prevSessionId = "prev-" + Guid.NewGuid().ToString("N");
        int rowsToInsert = SqliteConversationStore.MaxStoredTurns + 50;

        using (var db = NewDb())
        {
            string goodJson = SqliteConversationStore.SerializeBlocks(new TurnBlock[] { new TurnText("t") });
            db.WithConnection(conn =>
            {
                for (int i = 0; i < rowsToInsert; i++)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO conversation (id, seq, channel, role, content_json, created_utc, session_id)
                        VALUES ($id, $seq, 'privileged', 'user', $content, $ts, $sid);
                        """;
                    cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                    cmd.Parameters.AddWithValue("$seq", i + 1);
                    cmd.Parameters.AddWithValue("$content", goodJson);
                    cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.AddSeconds(i).ToString("O"));
                    cmd.Parameters.AddWithValue("$sid", prevSessionId);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        using (var db = NewDb())
        {
            // Construction triggers the prune.
            _ = new SqliteConversationStore(db);

            long count = db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM conversation;";
                return (long)cmd.ExecuteScalar()!;
            });
            Assert.True(count <= SqliteConversationStore.MaxStoredTurns,
                $"expected ≤{SqliteConversationStore.MaxStoredTurns} rows, got {count}");
        }
    }

    // ── Reset clears memory + rows ────────────────────────────────────────────────────────────

    [Fact]
    public void Reset_Clears_InMemory_And_DB_Rows()
    {
        using var db = NewDb();
        var store = new SqliteConversationStore(db);
        store.AppendPrivileged(UserText("q1"));
        store.AppendPrivileged(AssistantText("a1"));
        store.AppendUntrusted(UserText("untrusted body"));

        Assert.Equal(2, store.Privileged.Count);
        Assert.Single(store.Untrusted);

        // Reset() is internal; ClearConversation() is the public equivalent.
        store.ClearConversation();

        Assert.Empty(store.Privileged);
        Assert.Empty(store.Untrusted);
        Assert.False(store.WasRestored);

        long rows = db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM conversation;";
            return (long)cmd.ExecuteScalar()!;
        });
        Assert.Equal(0L, rows);
    }

    [Fact]
    public void Reset_Then_Append_Then_Reload_Works()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("before reset"));
            s1.ClearConversation();
            s1.AppendPrivileged(UserText("after reset"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.Single(s2.Privileged);
            Assert.Equal("after reset", ((TurnText)s2.Privileged[0].Blocks[0]).Text);
        }
    }

    // ── New appends after restore continue to persist ────────────────────────────────────────────

    [Fact]
    public void Appends_After_Restore_Are_Persisted_For_Next_Session()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("session-1 turn"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            Assert.True(s2.WasRestored);
            s2.AppendPrivileged(AssistantText("session-2 reply"));
            s2.AppendPrivileged(UserText("session-2 follow-up"));
        }

        using (var db = NewDb())
        {
            var s3 = new SqliteConversationStore(db);
            Assert.Equal(3, s3.Privileged.Count);
            Assert.Equal("session-1 turn",      ((TurnText)s3.Privileged[0].Blocks[0]).Text);
            Assert.Equal("session-2 reply",     ((TurnText)s3.Privileged[1].Blocks[0]).Text);
            Assert.Equal("session-2 follow-up", ((TurnText)s3.Privileged[2].Blocks[0]).Text);
        }
    }

    // ── In-memory snapshot semantics preserved after restore ─────────────────────────────────────

    [Fact]
    public void Snapshot_Is_Immutable_After_Restore()
    {
        using (var db = NewDb())
        {
            var s1 = new SqliteConversationStore(db);
            s1.AppendPrivileged(UserText("one"));
        }

        using (var db = NewDb())
        {
            var s2 = new SqliteConversationStore(db);
            var snap = s2.Privileged;   // snapshot before further appends
            s2.AppendPrivileged(UserText("two"));
            Assert.Single(snap);        // snapshot unchanged
            Assert.Equal(2, s2.Privileged.Count);
        }
    }

    // ── SerializeBlocks / DeserializeBlocks round-trips all block types ─────────────────────────

    [Fact]
    public void SerializeDeserialize_AllBlockTypes_RoundTrip()
    {
        var inputJson = JsonDocument.Parse("""{"q":"hello"}""").RootElement.Clone();

        var blocks = new TurnBlock[]
        {
            new TurnText("hello world"),
            new TurnToolUse("id1", "web_search", inputJson),
            new TurnToolResult("id1", "search results", false),
            new TurnThinking("thinking...", "sig-x"),
            new TurnThinking("no sig thinking", null),
        };

        string json = SqliteConversationStore.SerializeBlocks(blocks);
        IReadOnlyList<TurnBlock> restored = SqliteConversationStore.DeserializeBlocks(json);

        Assert.Equal(5, restored.Count);
        Assert.IsType<TurnText>(restored[0]);
        Assert.Equal("hello world", ((TurnText)restored[0]).Text);

        var use = Assert.IsType<TurnToolUse>(restored[1]);
        Assert.Equal("id1", use.Id);
        Assert.Equal("web_search", use.Name);
        Assert.Equal("hello", use.Input.GetProperty("q").GetString());

        var result = Assert.IsType<TurnToolResult>(restored[2]);
        Assert.Equal("id1", result.ToolUseId);
        Assert.Equal("search results", result.Content);
        Assert.False(result.IsError);

        var th1 = Assert.IsType<TurnThinking>(restored[3]);
        Assert.Equal("thinking...", th1.Text);
        Assert.Equal("sig-x", th1.Signature);

        var th2 = Assert.IsType<TurnThinking>(restored[4]);
        Assert.Null(th2.Signature);
    }

    [Fact]
    public void Deserialize_UnknownKind_IsSkipped_Gracefully()
    {
        // A JSON array with one block of a future unknown kind — should not throw, just skip it.
        string json = """[{"kind":"future_block","data":"something"},{"kind":"text","text":"hello"}]""";
        IReadOnlyList<TurnBlock> blocks = SqliteConversationStore.DeserializeBlocks(json);
        Assert.Single(blocks);
        Assert.Equal("hello", ((TurnText)blocks[0]).Text);
    }

    [Fact]
    public void Deserialize_CorruptJson_ReturnsEmpty()
    {
        IReadOnlyList<TurnBlock> blocks = SqliteConversationStore.DeserializeBlocks("NOT JSON {{{");
        Assert.Empty(blocks);
    }

    // ── WasRestored is false when EnableConversationPersistence would be false (in-memory fallback) ─

    [Fact]
    public void InMemory_ConversationStore_Has_No_WasRestored_But_Same_Behavior()
    {
        // Verify the in-memory ConversationStore (fallback path) still works as before.
        // This test mirrors the original ConversationStoreTests shape.
        var store = new ConversationStore();
        store.AppendPrivileged(UserText("p1"));
        store.AppendUntrusted(UserText("u1"));
        Assert.Single(store.Privileged);
        Assert.Single(store.Untrusted);
    }
}
