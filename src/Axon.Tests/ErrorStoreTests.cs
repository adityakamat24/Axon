using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ErrorStore"/> + <see cref="ErrorInbox"/> (workstream W1 — the durable Command Center error
/// inbox) over a temp-file <see cref="AxonDatabase"/>, fully OFFLINE: record round-trips (source/message/retry),
/// the retry-text is preserved for re-submit, dismiss + dismiss-all drop rows from the active list, and the
/// max-entries count bound prunes oldest. Mirrors <c>ClipboardHistoryStoreTests</c>' temp-db harness.
/// </summary>
public sealed class ErrorStoreTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-errors-test-" + System.Guid.NewGuid().ToString("N"));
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
    public async Task Record_Then_ListActive_RoundTrips_AllFields()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);

            long id = await store.RecordAsync("tool:web_search", "the search timed out", "search the news");
            Assert.True(id > 0);

            var active = await store.ListActiveAsync();
            Assert.Single(active);
            Assert.Equal("tool:web_search", active[0].Source);
            Assert.Equal("the search timed out", active[0].Message);
            Assert.Equal("search the news", active[0].RetryText);
            Assert.False(active[0].Dismissed);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Get_Returns_The_RetryText_For_Resubmit()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);
            long id = await store.RecordAsync("reasoning", "model call failed", "what's the weather");

            var rec = await store.GetAsync(id);

            Assert.NotNull(rec);
            Assert.Equal("what's the weather", rec!.RetryText);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Record_Without_RetryText_Stores_Empty_Not_Null()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);
            long id = await store.RecordAsync("companion", "microphone disconnected", null);

            var rec = await store.GetAsync(id);

            Assert.NotNull(rec);
            Assert.Equal("", rec!.RetryText);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Empty_Message_Is_Dropped()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);

            long id = await store.RecordAsync("x", "   ", "retry");

            Assert.Equal(0L, id);
            Assert.Empty(await store.ListActiveAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Dismiss_Removes_Row_From_Active_List()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);
            long keep = await store.RecordAsync("a", "keep me", null);
            long drop = await store.RecordAsync("b", "drop me", null);

            bool changed = await store.DismissAsync(drop);

            Assert.True(changed);
            var active = await store.ListActiveAsync();
            Assert.Single(active);
            Assert.Equal(keep, active[0].Id);
            // A second dismiss of the same id is a no-op.
            Assert.False(await store.DismissAsync(drop));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task DismissAll_Clears_The_Active_List()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);
            await store.RecordAsync("a", "one", null);
            await store.RecordAsync("b", "two", null);
            await store.RecordAsync("c", "three", null);

            int n = await store.DismissAllAsync();

            Assert.Equal(3, n);
            Assert.Empty(await store.ListActiveAsync());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Enforces_The_MaxEntries_Count_Bound()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);

            for (int i = 0; i < ErrorStore.MaxEntries + 5; i++)
                await store.RecordAsync("src", "error " + i, null);

            // Well past the cap: total rows can never exceed MaxEntries (oldest pruned on write).
            var active = await store.ListActiveAsync(ErrorStore.MaxEntries + 100);
            Assert.Equal(ErrorStore.MaxEntries, active.Count);
            // The newest survives; the very first (oldest) was pruned.
            Assert.Equal("error " + (ErrorStore.MaxEntries + 4), active[0].Message);
            Assert.DoesNotContain(active, r => r.Message == "error 0");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Search_Filters_By_Message_CaseInsensitive()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);
            await store.RecordAsync("tool", "Spotify auth expired", "reconnect spotify");
            await store.RecordAsync("tool", "disk write failed", null);

            var hits = await store.SearchAsync("SPOTIFY", 10);

            Assert.Single(hits);
            Assert.Equal("Spotify auth expired", hits[0].Message);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ErrorInbox_Record_Persists_FireAndForget()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new ErrorStore(db);
            var inbox = new ErrorInbox(store);

            var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            inbox.Recorded += () => recorded.TrySetResult();

            inbox.Record("tool:build", "the build failed", "rebuild the site");

            await recorded.Task.WaitAsync(System.TimeSpan.FromSeconds(5));
            var active = await store.ListActiveAsync();
            Assert.Single(active);
            Assert.Equal("rebuild the site", active[0].RetryText);
        }
        finally { CleanUp(dir); }
    }
}
