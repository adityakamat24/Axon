using System.Linq;
using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers workstream C2d: <see cref="ShowFilesTool"/> (a board over the existing search_files tooling) and
/// <see cref="ShowPortfolioTool"/>/<see cref="PortfolioBoard"/> (a multi-symbol market board driving
/// BoardRuntime's refresh.all multi-source tick — the BoardRuntime-side test for that fix lives in
/// BoardRuntimeTests.cs / BoardSpecTests.cs).
/// </summary>
public sealed class ShowFilesAndPortfolioTests : IDisposable
{
    private readonly string _tempRoot;

    public ShowFilesAndPortfolioTests()
    {
        // Seeded UNDER the user profile so ShowFilesTool's real UserProfile-rooted FsRead scope contains it
        // (mirrors PerceptionToolTests' convention).
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _tempRoot = Path.Combine(profile, ".axon-showfiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, "resume-2026.pdf"), "fake pdf");
        var subDir = Path.Combine(_tempRoot, "old drafts");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "resume-draft.txt"), "draft");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    private static JsonElement Input(object obj) => JsonSerializer.SerializeToElement(obj);

    // ── show_files ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ShowFiles_FindsSeededEntries_AndRendersValidBoard()
    {
        ViewPayload? rendered = null;
        var reads = new PerceptionReads();
        var tool = new ShowFilesTool(reads, new[] { _tempRoot }, p => rendered = p);

        ToolResult r = await tool.ExecuteAsync("t1", Input(new { query = "resume" }));

        Assert.False(r.IsError);
        Assert.NotNull(rendered);
        Assert.NotNull(rendered!.SpecJson);
        var validation = BoardSpec.Validate(rendered.SpecJson!);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors));
        Assert.Contains("resume-2026.pdf", rendered.SpecJson);
        Assert.Contains("resume-draft.txt", rendered.SpecJson);
    }

    [Fact]
    public async Task ShowFiles_NoMatches_ReturnsError_NotEmptyBoard()
    {
        var reads = new PerceptionReads();
        bool rendered = false;
        var tool = new ShowFilesTool(reads, new[] { _tempRoot }, _ => rendered = true);

        ToolResult r = await tool.ExecuteAsync("t1", Input(new { query = "zzz-no-such-file-zzz" }));

        Assert.True(r.IsError);
        Assert.False(rendered);
    }

    [Fact]
    public async Task ShowFiles_MissingQuery_ReturnsError()
    {
        var reads = new PerceptionReads();
        var tool = new ShowFilesTool(reads, new[] { _tempRoot }, _ => { });

        ToolResult r = await tool.ExecuteAsync("t1", Input(new { }));

        Assert.True(r.IsError);
        Assert.Contains("query", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    // ── Row-tap wiring: click-safe choice (route:"message", never a bare launch_app bypass) ───────────

    [Fact]
    public void Build_RowAction_IsClickSafeMessageRoute_NotADirectLaunch()
    {
        // launch_app is SystemCall-tier and confirm-gated for any path argument (see ActionTools.cs
        // LaunchAppTool.NeedsConfirmation) — it can never be BoardHost.IsToolClickSafe. Each row's action
        // MUST be route:"message" (the same click-safe route NewsBoard uses for a headline), never a
        // route:"tool" naming launch_app — that would either be silently refused at click time or (if ever
        // "fixed" to bypass the check) would defeat the confirmation gate. This test pins the safe choice.
        var listing = new FileListing(
            new[] { new FileEntry("resume.pdf", @"C:\Users\me\Documents\resume.pdf", 1024, DateTime.UtcNow.AddHours(-3), false) },
            Truncated: false, Cap: 200, TotalMatched: 1);

        string specJson = ShowFilesTool.Build(listing, "resume");
        using var doc = JsonDocument.Parse(specJson);
        var item = doc.RootElement.GetProperty("data").GetProperty("files").GetProperty("items")[0];
        var action = item.GetProperty("action");

        Assert.Equal("message", action.GetProperty("route").GetString());
        Assert.DoesNotContain("launch_app", specJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"route\":\"tool\"", specJson, StringComparison.Ordinal);

        string folder = item.GetProperty("sub").GetString()!;
        Assert.Equal(@"C:\Users\me\Documents", folder);
        Assert.Contains("resume.pdf", action.GetProperty("text").GetString());
        Assert.Contains(folder, action.GetProperty("text").GetString());
    }

    [Fact]
    public void Build_ValidatesAsBoardSpec_WithOverflowCap()
    {
        var entries = new List<FileEntry>();
        for (int i = 0; i < 30; i++)
            entries.Add(new FileEntry($"file{i}.txt", $@"C:\Docs\file{i}.txt", 10, DateTime.UtcNow.AddMinutes(-i), false));
        var listing = new FileListing(entries, Truncated: false, Cap: 200, TotalMatched: 30);

        string specJson = ShowFilesTool.Build(listing, "file");
        var validation = BoardSpec.Validate(specJson);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors));
        Assert.Contains("\"max\"", specJson); // overflow cap wired (requirement 3)
        Assert.Contains("overflowAction", specJson);
    }

    [Theory]
    [InlineData(0, "just now")]
    [InlineData(5, "5m ago")]
    public void RelativeAge_FormatsRecentSpans(int minutesAgo, string expected)
    {
        Assert.Equal(expected, ShowFilesTool.RelativeAge(DateTime.UtcNow.AddMinutes(-minutesAgo)));
    }

    [Fact]
    public void RelativeAge_FormatsDaysAndMonths()
    {
        Assert.Equal("2d ago", ShowFilesTool.RelativeAge(DateTime.UtcNow.AddDays(-2)));
        Assert.Contains("mo ago", ShowFilesTool.RelativeAge(DateTime.UtcNow.AddDays(-60)));
    }

    // ── show_portfolio / PortfolioBoard ─────────────────────────────────────────────

    [Fact]
    public void PortfolioBoard_Build_DefaultSymbols_ValidatesAsBoardSpec()
    {
        string specJson = PortfolioBoard.Build(PortfolioBoard.DefaultSymbols);
        var validation = BoardSpec.Validate(specJson);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors));

        using var doc = JsonDocument.Parse(specJson);
        var sources = doc.RootElement.GetProperty("sources");
        Assert.True(sources.TryGetProperty("sym0", out _));
        Assert.True(sources.TryGetProperty("sym1", out _));
        Assert.True(sources.TryGetProperty("sym2", out _));
        Assert.False(sources.TryGetProperty("sym3", out _));

        // refresh.all — the multi-source tick fix — with NO "source" field (so it passes BoardSpec's
        // existing, unmodified refresh validation).
        var refresh = doc.RootElement.GetProperty("refresh");
        Assert.True(refresh.GetProperty("all").GetBoolean());
        Assert.False(refresh.TryGetProperty("source", out _));
    }

    [Fact]
    public void PortfolioBoard_Build_CapsAtEightSymbols_MatchingBoardSpecMaxSources()
    {
        var many = Enumerable.Range(0, 12).Select(i => "SYM" + i).ToArray();
        string specJson = PortfolioBoard.Build(many);
        var validation = BoardSpec.Validate(specJson);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors));

        using var doc = JsonDocument.Parse(specJson);
        int count = 0;
        foreach (var _ in doc.RootElement.GetProperty("sources").EnumerateObject()) count++;
        Assert.Equal(PortfolioBoard.MaxSymbols, count);
    }

    [Theory]
    [InlineData("BTC", "crypto")]
    [InlineData("ETH", "crypto")]
    [InlineData("btc", "crypto")] // case-insensitive
    [InlineData("SPY", "stock")]
    [InlineData("AAPL", "stock")]
    [InlineData("^GSPC", "index")]
    public void InferKind_ClassifiesSymbols(string symbol, string expectedKind)
    {
        Assert.Equal(expectedKind, PortfolioBoard.InferKind(symbol));
    }

    [Fact]
    public async Task ShowPortfolio_NoArgs_UsesSettingsDefault()
    {
        ViewPayload? rendered = null;
        var settings = new AppSettings { PortfolioSymbols = "DOGE,TSLA" };
        var tool = new ShowPortfolioTool(settings, p => rendered = p);

        ToolResult r = await tool.ExecuteAsync("t1", Input(new { }));

        Assert.False(r.IsError);
        Assert.NotNull(rendered?.SpecJson);
        using var doc = JsonDocument.Parse(rendered!.SpecJson!);
        var sources = doc.RootElement.GetProperty("sources");
        Assert.Equal("DOGE", sources.GetProperty("sym0").GetProperty("args").GetProperty("symbol").GetString());
        Assert.Equal("TSLA", sources.GetProperty("sym1").GetProperty("args").GetProperty("symbol").GetString());
    }

    [Fact]
    public async Task ShowPortfolio_SymbolsArg_OverridesSettings_WithoutPersisting()
    {
        ViewPayload? rendered = null;
        var settings = new AppSettings { PortfolioSymbols = "BTC,ETH,SPY" };
        var tool = new ShowPortfolioTool(settings, p => rendered = p);

        ToolResult r = await tool.ExecuteAsync("t1", Input(new { symbols = "aapl, msft" }));

        Assert.False(r.IsError);
        using var doc = JsonDocument.Parse(rendered!.SpecJson!);
        var sources = doc.RootElement.GetProperty("sources");
        Assert.Equal("AAPL", sources.GetProperty("sym0").GetProperty("args").GetProperty("symbol").GetString());
        Assert.Equal("MSFT", sources.GetProperty("sym1").GetProperty("args").GetProperty("symbol").GetString());
        // Per-call override never persists — the saved default is untouched.
        Assert.Equal("BTC,ETH,SPY", settings.PortfolioSymbols);
    }

    [Fact]
    public void ParseSymbols_TrimsUppercasesAndCaps()
    {
        var parsed = ShowPortfolioTool.ParseSymbols(" btc , eth ,,spy ");
        Assert.Equal(new[] { "BTC", "ETH", "SPY" }, parsed);

        var empty = ShowPortfolioTool.ParseSymbols("   ");
        Assert.Empty(empty);

        var capped = ShowPortfolioTool.ParseSymbols(string.Join(",", Enumerable.Range(0, 20).Select(i => "S" + i)));
        Assert.Equal(PortfolioBoard.MaxSymbols, capped.Count);
    }
}
