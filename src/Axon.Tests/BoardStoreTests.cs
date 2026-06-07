using System.Text.Json;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers PINNED BOARDS offline: <see cref="SqliteBoardStore"/> round-trip/upsert/normalize/delete over a temp
/// AxonDatabase, the <c>show_board</c>/<c>list_boards</c>/<c>delete_board</c> tools, and the show_view 'pin'
/// threading (ViewPayload.Pin defaults null; the tool reads it; blank pin stays null).
/// </summary>
public sealed class BoardStoreTests
{
    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-board-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Store_SaveGetListDelete_RoundTrips_AndUpserts()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteBoardStore(db);

            store.Save("Portfolio", "My Portfolio", "<div class=\"ax-grid\">v1</div>");
            var got = store.Get("portfolio"); // case-insensitive via normalization
            Assert.NotNull(got);
            Assert.Equal("portfolio", got!.Name);
            Assert.Contains("v1", got.Html);

            store.Save("portfolio", "My Portfolio", "<div class=\"ax-grid\">v2</div>"); // upsert replaces
            Assert.Contains("v2", store.Get("PORTFOLIO")!.Html);
            Assert.Single(store.List());

            Assert.True(store.Delete("portfolio"));
            Assert.False(store.Delete("portfolio")); // already gone
            Assert.Null(store.Get("portfolio"));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Store_IgnoresBlankNamesAndHtml()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteBoardStore(db);
            store.Save("  ", "t", "<p>x</p>");
            store.Save("name", "t", "  ");
            Assert.Empty(store.List());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ShowBoardTool_RendersSaved_ErrorsWithKnownNamesWhenMissing()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteBoardStore(db);
            store.Save("news", "Top News", "<div class=\"ax-grid\">cards</div>");

            ViewPayload? rendered = null;
            var tool = new ShowBoardTool(store, p => rendered = p);

            var ok = await tool.ExecuteAsync("tu_1", Json("""{"name":"news"}"""));
            Assert.False(ok.IsError);
            Assert.Equal("Top News", rendered!.Title);
            Assert.Contains("cards", rendered.Html);

            var missing = await tool.ExecuteAsync("tu_2", Json("""{"name":"nope"}"""));
            Assert.True(missing.IsError);
            Assert.Contains("news", missing.Content); // lists what IS saved
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ListAndDeleteTools_Work()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteBoardStore(db);
            store.Save("a", "Board A", "<p>a</p>");

            var list = await new ListBoardsTool(store).ExecuteAsync("tu_1", Json("{}"));
            Assert.Contains("Board A", list.Content);

            var del = await new DeleteBoardTool(store).ExecuteAsync("tu_2", Json("""{"name":"a"}"""));
            Assert.False(del.IsError);
            Assert.Empty(store.List());
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task ShowViewTool_ThreadsPin_DefaultsNull()
    {
        ViewPayload? got = null;
        var tool = new ShowViewTool(p => got = p);

        await tool.ExecuteAsync("tu_1", Json("""{"title":"T","html":"<p>x</p>"}"""));
        Assert.Null(got!.Pin); // no pin ⇒ null (auto-"last" only)

        await tool.ExecuteAsync("tu_2", Json("""{"title":"T","html":"<p>x</p>","pin":"  portfolio "}"""));
        Assert.Equal("portfolio", got!.Pin);

        await tool.ExecuteAsync("tu_3", Json("""{"title":"T","html":"<p>x</p>","pin":"  "}"""));
        Assert.Null(got!.Pin); // blank pin stays null
    }
}
