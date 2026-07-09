using System.Globalization;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="RecallStore"/> (workstream F1 — local text-first recall) over a real on-disk
/// <see cref="AxonDatabase"/> in a temp dir. Includes the FTS5-availability PROBE the workstream required
/// up front: it decides whether recall search uses FTS5 <c>MATCH</c> or the LIKE fallback.
/// </summary>
public sealed class RecallStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly AxonDatabase _db;
    private readonly RecallStore _store;

    public RecallStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "axon-recall-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _db = new AxonDatabase(Path.Combine(_dir, "axon.db"));
        _store = new RecallStore(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ── FTS5 probe ──────────────────────────────────────────────────────────────

    [Fact]
    public void Probe_Fts5_IsAvailable_InThisBuild()
    {
        // Direct probe: can the shipped Microsoft.Data.Sqlite (bundled e_sqlite3) create an fts5 vtable?
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ":memory:" }.ToString());
        conn.Open();
        using var create = conn.CreateCommand();
        create.CommandText = "CREATE VIRTUAL TABLE t USING fts5(body);";
        create.ExecuteNonQuery(); // throws if fts5 is unavailable — asserting availability in this build
        using var ins = conn.CreateCommand();
        ins.CommandText = "INSERT INTO t(body) VALUES('the quick brown fox');";
        ins.ExecuteNonQuery();
        using var q = conn.CreateCommand();
        q.CommandText = "SELECT count(*) FROM t WHERE t MATCH 'quick';";
        Assert.Equal(1L, Convert.ToInt64(q.ExecuteScalar(), CultureInfo.InvariantCulture));

        // ...and the migration therefore built recall_events as an FTS5 table.
        Assert.True(_store.FullTextSearchEnabled, "recall_events should be an FTS5 table in this build");
    }

    // ── Round-trip / search ──────────────────────────────────────────────────────

    [Fact]
    public async Task Add_Then_Search_ByText_RoundTrips()
    {
        await _store.AddAsync("chrome", "Postgres FTS docs — Chrome", "sqlite full text search tokenizer details", 7);
        await _store.AddAsync("code", "invoice.md — VS Code", "the quarterly invoice for acme corporation", 7);

        var hits = await _store.SearchAsync("invoice", null, 30);
        Assert.Single(hits);
        Assert.Equal("code", hits[0].Process);
        Assert.Contains("invoice", hits[0].Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_MatchesTitle_NotJustText()
    {
        await _store.AddAsync("chrome", "Kubernetes networking guide", "", 7);
        var hits = await _store.SearchAsync("kubernetes", null, 30);
        Assert.Single(hits);
    }

    [Fact]
    public async Task Search_IsPrefix_AndCaseInsensitive()
    {
        await _store.AddAsync("chrome", "Databases 101", "an article about databases and indexing", 7);
        Assert.Single(await _store.SearchAsync("DATABASE", null, 30)); // prefix + case-fold
        Assert.Single(await _store.SearchAsync("index", null, 30));
    }

    [Fact]
    public async Task Search_NoQuery_ReturnsRecent_NewestFirst()
    {
        await _store.AddAsync("a", "first", "", 7);
        await _store.AddAsync("b", "second", "", 7);
        await _store.AddAsync("c", "third", "", 7);
        var all = await _store.SearchAsync(null, null, 30);
        Assert.Equal(3, all.Count);
        Assert.Equal("c", all[0].Process); // newest first
        Assert.Equal("a", all[2].Process);
    }

    [Fact]
    public async Task Search_PunctuationOnlyQuery_FallsBackToRecent()
    {
        await _store.AddAsync("a", "hello world", "", 7);
        var hits = await _store.SearchAsync("!!! ??? ...", null, 30); // no tokens
        Assert.Single(hits); // treated as no-query -> recent
    }

    // ── Dedupe ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Add_ConsecutiveIdentical_IsDeduped()
    {
        Assert.True(await _store.AddAsync("chrome", "Same Page", "same text", 7));
        Assert.False(await _store.AddAsync("chrome", "Same Page", "same text", 7)); // dup -> no-op
        Assert.Equal(1, await _store.CountAsync());
    }

    [Fact]
    public async Task Add_SameTitle_DifferentText_IsNotDeduped()
    {
        Assert.True(await _store.AddAsync("chrome", "Article", "", 7));           // title event
        Assert.True(await _store.AddAsync("chrome", "Article", "the body text", 7)); // text event
        Assert.Equal(2, await _store.CountAsync());
    }

    [Fact]
    public async Task Add_EmptyEverything_IsDropped()
    {
        Assert.False(await _store.AddAsync("", "", "", 7));
        Assert.Equal(0, await _store.CountAsync());
    }

    // ── Retention / cap ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Add_PrunesRowsOlderThanRetention()
    {
        // Seed an old row directly (created_utc 10 days ago), then a fresh add with 7-day retention prunes it.
        SeedRow("old", "old page", DateTime.UtcNow.AddDays(-10));
        Assert.Equal(1, await _store.CountAsync());

        await _store.AddAsync("chrome", "new page", "", 7);
        var all = await _store.SearchAsync(null, null, 100);
        Assert.DoesNotContain(all, r => r.Process == "old");
        Assert.Contains(all, r => r.Process == "chrome");
    }

    [Fact]
    public async Task When_Filter_RestrictsBySinceUtc()
    {
        SeedRow("older", "yesterday page", DateTime.UtcNow.AddDays(-2));
        await _store.AddAsync("chrome", "today page", "", 7);

        var recent = await _store.SearchAsync(null, DateTime.UtcNow.AddDays(-1), 100);
        Assert.Single(recent);
        Assert.Equal("chrome", recent[0].Process);
    }

    // ── Purge ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PurgeAll_DeletesEveryRow()
    {
        await _store.AddAsync("a", "one", "", 7);
        await _store.AddAsync("b", "two", "", 7);
        int removed = await _store.PurgeAllAsync();
        Assert.Equal(2, removed);
        Assert.Equal(0, await _store.CountAsync());
        Assert.Empty(await _store.SearchAsync(null, null, 30));
    }

    // Inserts a row with an explicit created_utc, honoring the live table shape (FTS5 vs plain fallback).
    private void SeedRow(string process, string title, DateTime createdUtc)
    {
        _db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = _store.FullTextSearchEnabled
                ? "INSERT INTO recall_events (title, text, id, process, created_utc) VALUES ($t, '', $id, $p, $c);"
                : "INSERT INTO recall_events (id, process, title, text, created_utc, search_terms) VALUES ($id, $p, $t, '', $c, $terms);";
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$p", process);
            cmd.Parameters.AddWithValue("$t", title);
            cmd.Parameters.AddWithValue("$c", createdUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            if (!_store.FullTextSearchEnabled)
                cmd.Parameters.AddWithValue("$terms", title.ToLowerInvariant());
            cmd.ExecuteNonQuery();
        });
    }
}
