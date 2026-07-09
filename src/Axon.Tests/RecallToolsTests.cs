using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.Storage;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the workstream F1 tools (recall_search / recall_pause / recall_purge), the pure view helpers
/// (RecallWhen / RecallView), and that <see cref="ShowRecallTool"/> emits a spec that passes
/// <see cref="BoardSpec.Validate"/>.
/// </summary>
public sealed class RecallToolsTests : IDisposable
{
    private readonly string _dir;
    private readonly AxonDatabase _db;
    private readonly RecallStore _store;

    public RecallToolsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "axon-recall-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _db = new AxonDatabase(Path.Combine(_dir, "axon.db"));
        _store = new RecallStore(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static readonly JsonElement Empty = JsonDocument.Parse("{}").RootElement.Clone();

    // ── Descriptors / posture ─────────────────────────────────────────────────

    [Fact]
    public void SearchTool_IsReadOnly_BoardAdmissible()
    {
        var d = new RecallSearchTool(_store).Descriptor;
        Assert.Equal(ToolTier.ReadOnlyPerception, d.Tier);
        Assert.False(d.Scope.MutatesState);
        Assert.False(d.Scope.IsDangerous);
        Assert.False(d.Scope.RequiresConfirmation);
    }

    [Fact]
    public void PauseAndPurge_MutateState_NoConfirm()
    {
        var pause = new RecallPauseTool(_ => { }, () => false).Descriptor;
        var purge = new RecallPurgeTool(_store).Descriptor;
        Assert.True(pause.Scope.MutatesState);
        Assert.True(purge.Scope.MutatesState);
        Assert.False(pause.Scope.RequiresConfirmation);
        Assert.False(purge.Scope.IsDangerous);
        Assert.False(purge.Scope.RequiresConfirmation);
    }

    [Fact]
    public void Factory_RegistersInStableOrder()
    {
        var names = RecallToolFactory.CreateAll(_store, _ => { }, () => false)
            .Select(t => t.Descriptor.Name).ToArray();
        Assert.Equal(new[] { "recall_search", "recall_pause", "recall_purge" }, names);
    }

    // ── recall_search ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Search_ReturnsItemsBucketsAndText()
    {
        await _store.AddAsync("chrome", "The invoice article", "a long read about the acme invoice", 7);
        var r = await new RecallSearchTool(_store).ExecuteAsync("u", Args("""{"query":"invoice"}"""));
        Assert.False(r.IsError);
        using var doc = JsonDocument.Parse(r.Content);
        Assert.True(doc.RootElement.GetProperty("items").GetArrayLength() >= 1);
        Assert.True(doc.RootElement.TryGetProperty("buckets", out var b));
        Assert.True(b.TryGetProperty("today", out _));
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task Search_Empty_HasFriendlyText()
    {
        var r = await new RecallSearchTool(_store).ExecuteAsync("u", Args("""{"query":"nothingmatches"}"""));
        using var doc = JsonDocument.Parse(r.Content);
        Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
        Assert.Contains("couldn't find", doc.RootElement.GetProperty("text").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    // ── recall_pause ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Pause_Default_TurnsOff()
    {
        bool enabled = true;
        var tool = new RecallPauseTool(v => enabled = v, () => enabled);
        var r = await tool.ExecuteAsync("u", Empty); // no 'enable' -> pause
        Assert.False(enabled);
        Assert.Contains("paused", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pause_EnableTrue_TurnsOn()
    {
        bool enabled = false;
        var tool = new RecallPauseTool(v => enabled = v, () => enabled);
        var r = await tool.ExecuteAsync("u", Args("""{"enable":true}"""));
        Assert.True(enabled);
        Assert.Contains("resumed", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    // ── recall_purge ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Purge_DeletesEverything()
    {
        await _store.AddAsync("a", "one", "", 7);
        await _store.AddAsync("b", "two", "", 7);
        var r = await new RecallPurgeTool(_store).ExecuteAsync("u", Empty);
        Assert.False(r.IsError);
        Assert.Equal(0, await _store.CountAsync());
    }

    // ── RecallWhen (pure) ──────────────────────────────────────────────────────

    [Fact]
    public void RecallWhen_ResolvesCommonPhrases()
    {
        var now = new DateTimeOffset(2026, 7, 8, 15, 0, 0, TimeSpan.FromHours(-4));
        Assert.Null(RecallWhen.ResolveSinceUtc(null, now));
        Assert.Null(RecallWhen.ResolveSinceUtc("anytime", now));
        Assert.NotNull(RecallWhen.ResolveSinceUtc("today", now));
        Assert.NotNull(RecallWhen.ResolveSinceUtc("this week", now));

        DateTime? yesterday = RecallWhen.ResolveSinceUtc("yesterday", now);
        DateTime? today = RecallWhen.ResolveSinceUtc("today", now);
        Assert.NotNull(yesterday);
        Assert.True(yesterday < today); // yesterday's lower bound is earlier than today's
    }

    // ── show_recall board spec validates ───────────────────────────────────────

    [Fact]
    public async Task ShowRecall_ProducesValidSpec_WithData()
    {
        await _store.AddAsync("chrome", "Reading list", "an article about databases", 7);
        var spec = ShowRecallTool.Build(await _store.SearchAsync(null, null, 60), null, null, "Recall");
        var validation = BoardSpec.Validate(spec);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors));
        Assert.Contains(RecallSearchTool.ToolName, spec); // declares recall_search as its live source
    }

    [Fact]
    public void ShowRecall_EmptyState_ValidatesToo()
    {
        var spec = ShowRecallTool.Build(Array.Empty<RecallEventRecord>(), null, null, "Recall");
        var validation = BoardSpec.Validate(spec);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors));
    }

    [Fact]
    public async Task ShowRecall_ToolRenders_ValidSpec()
    {
        await _store.AddAsync("chrome", "A page", "hello world content", 7);
        ViewPayload? shown = null;
        var tool = new ShowRecallTool(_store, p => shown = p);
        var r = await tool.ExecuteAsync("u", Empty);
        Assert.False(r.IsError);
    }
}
