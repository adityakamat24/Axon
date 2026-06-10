using System.Text.Json;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Integration tests for <see cref="BoardHost"/>:
/// - isReadOnly predicate against a real ToolRegistry stub
/// - context queue drain across multiple boards
/// - confirmation-tier source rejected end-to-end through ShowViewTool
/// </summary>
public sealed class BoardHostTests
{
    // ── Test doubles ─────────────────────────────────────────────────────────────

    private static ITool MakeTool(string name, ToolTier tier, bool requiresConfirmation = false, bool isDangerous = false)
    {
        var scope = isDangerous
            ? new CapabilityScope(requiresConfirmation, SpendsMoney: true, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false)
            : new CapabilityScope(requiresConfirmation, SpendsMoney: false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false);
        var descriptor = new ToolDescriptor(name, "desc", JsonDocument.Parse("{}").RootElement.Clone(), tier, scope);
        return new StubTool(descriptor);
    }

    /// <summary>Creates a tool that declares NetHosts scope (e.g. for AppApi network-read tools).</summary>
    private static ITool MakeToolWithNet(string name, ToolTier tier)
    {
        var scope = new CapabilityScope(
            RequiresConfirmation: false, SpendsMoney: false,
            FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
            NetHosts: new[] { "*" }, TouchesUntrustedContent: false);
        var descriptor = new ToolDescriptor(name, "desc", JsonDocument.Parse("{}").RootElement.Clone(), tier, scope);
        return new StubTool(descriptor);
    }

    private sealed class StubTool : ITool
    {
        public StubTool(ToolDescriptor d) => Descriptor = d;
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(id, "{}"));
    }

    private sealed class StubRegistry : IToolRegistry
    {
        private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
        private readonly List<ToolDescriptor> _ordered = new();

        public void Add(ITool tool)
        {
            _tools[tool.Descriptor.Name] = tool;
            _ordered.Add(tool.Descriptor);
        }

        public IReadOnlyList<ToolDescriptor> Descriptors => _ordered;
        public bool TryGet(string name, out ITool tool) => _tools.TryGetValue(name, out tool!);
        public void Register(ITool tool) => Add(tool);
        public void Replace(ITool tool) { }
        public void Remove(string name) { }
    }

    private static BoardHost MakeHost(StubRegistry registry)
        => new(registry, (_, _, _) => Task.FromResult(new Axon.Reasoning.GatedToolResult("{}", false, false)));

    // ── IsToolReadOnly tests ──────────────────────────────────────────────────────

    [Fact]
    public void IsToolReadOnly_True_ForReadOnlyPerception_NoConfirm()
    {
        var reg = new StubRegistry();
        reg.Add(MakeTool("look_at_screen", ToolTier.ReadOnlyPerception));
        var host = MakeHost(reg);
        Assert.True(host.IsToolReadOnly("look_at_screen"));
    }

    [Fact]
    public void IsToolReadOnly_False_ForHigherTier()
    {
        var reg = new StubRegistry();
        reg.Add(MakeTool("write_file", ToolTier.SystemCall));
        var host = MakeHost(reg);
        Assert.False(host.IsToolReadOnly("write_file"));
    }

    [Fact]
    public void IsToolReadOnly_False_WhenRequiresConfirmation()
    {
        var reg = new StubRegistry();
        reg.Add(MakeTool("delete_file", ToolTier.ReadOnlyPerception, requiresConfirmation: true));
        var host = MakeHost(reg);
        Assert.False(host.IsToolReadOnly("delete_file"));
    }

    [Fact]
    public void IsToolReadOnly_False_WhenToolNotRegistered()
    {
        var reg = new StubRegistry();
        var host = MakeHost(reg);
        Assert.False(host.IsToolReadOnly("nonexistent_tool"));
    }

    [Fact]
    public void IsToolReadOnly_True_ForAppApi_NoConfirmNoMoney()
    {
        // AppApi-tier tools that do side-effect-free network GETs (e.g. data_lookup, web_fetch_data)
        // must also be accepted as read-only board refresh sources.
        var reg = new StubRegistry();
        var tool = MakeToolWithNet("data_lookup", ToolTier.AppApi);
        reg.Add(tool);
        var host = MakeHost(reg);
        Assert.True(host.IsToolReadOnly("data_lookup"));
    }

    [Fact]
    public void IsToolReadOnly_False_ForAppApi_WhenRequiresConfirmation()
    {
        var reg = new StubRegistry();
        reg.Add(MakeTool("spotify_play", ToolTier.AppApi, requiresConfirmation: true));
        var host = MakeHost(reg);
        Assert.False(host.IsToolReadOnly("spotify_play"));
    }

    [Fact]
    public void IsToolReadOnly_False_ForAppApi_WhenDangerous()
    {
        var reg = new StubRegistry();
        reg.Add(MakeTool("spend_tool", ToolTier.AppApi, requiresConfirmation: false, isDangerous: true));
        var host = MakeHost(reg);
        Assert.False(host.IsToolReadOnly("spend_tool"));
    }

    // ── Context queue drain ───────────────────────────────────────────────────────

    [Fact]
    public void DrainAllContext_CombinesAcrossBoards()
    {
        var reg = new StubRegistry();
        var host = MakeHost(reg);

        host.EnqueueContext("board-a", "user selected row 3");
        host.EnqueueContext("board-b", "user hovered stat");

        string? result = host.DrainAllContext();
        Assert.NotNull(result);
        Assert.Contains("row 3", result);
        Assert.Contains("hovered stat", result);
    }

    [Fact]
    public void DrainAllContext_ReturnsNull_WhenEmpty()
    {
        var host = MakeHost(new StubRegistry());
        Assert.Null(host.DrainAllContext());
    }

    [Fact]
    public void DrainAllContext_ClearsQueues()
    {
        var reg = new StubRegistry();
        var host = MakeHost(reg);
        host.EnqueueContext("board-x", "text");
        host.DrainAllContext();
        Assert.Null(host.DrainAllContext()); // second drain is empty
    }

    // ── ShowViewTool + BoardHost: confirmation-tier source is rejected ────────────

    [Fact]
    public async Task ShowViewTool_RejectsConfirmationTierSource_EndToEnd()
    {
        // Arrange: register a tool that REQUIRES CONFIRMATION at ReadOnlyPerception tier.
        var reg = new StubRegistry();
        reg.Add(MakeTool("delete_item", ToolTier.ReadOnlyPerception, requiresConfirmation: true));
        var host = MakeHost(reg);

        ViewPayload? rendered = null;
        var tool = new ShowViewTool(p => rendered = p, host);

        // A spec that names the confirmation-tier tool as a source.
        var specInput = JsonDocument.Parse("""
        {
          "spec": {
            "v": 2,
            "title": "Test Board",
            "mode": "board",
            "body": [ { "t": "stat", "label": "Items", "value": "$.data.count" } ],
            "sources": {
              "dangerous": { "tool": "delete_item", "bind": "data" }
            }
          }
        }
        """).RootElement.Clone();

        // Act.
        var result = await tool.ExecuteAsync("tu_1", specInput);

        // Assert: must be an error (source not allowed), and the render callback must NOT have been called.
        Assert.True(result.IsError, $"Expected error but got: {result.Content}");
        Assert.Contains("security policy", result.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Null(rendered); // board was not rendered
    }

    [Fact]
    public async Task ShowViewTool_AcceptsReadOnlySource()
    {
        // Arrange: register a read-only, no-confirmation tool.
        var reg = new StubRegistry();
        reg.Add(MakeTool("list_files", ToolTier.ReadOnlyPerception, requiresConfirmation: false));
        var host = MakeHost(reg);

        ViewPayload? rendered = null;
        var tool = new ShowViewTool(p => rendered = p, host);

        var specInput = JsonDocument.Parse("""
        {
          "spec": {
            "v": 2,
            "title": "File Board",
            "mode": "board",
            "body": [ { "t": "stat", "label": "Files", "value": "$.data.count" } ],
            "sources": {
              "files": { "tool": "list_files", "bind": "data" }
            }
          }
        }
        """).RootElement.Clone();

        var result = await tool.ExecuteAsync("tu_2", specInput);

        Assert.False(result.IsError, result.Content);
        Assert.NotNull(rendered);
    }

    // ── Widget mode requires pin ──────────────────────────────────────────────────

    [Fact]
    public async Task ShowViewTool_WidgetMode_RequiresPin()
    {
        var tool = new ShowViewTool(_ => { });

        // Widget spec without pin → error.
        var specInput = JsonDocument.Parse("""
        {
          "spec": { "v": 2, "title": "W", "mode": "widget", "body": [] }
        }
        """).RootElement.Clone();

        var result = await tool.ExecuteAsync("tu_3", specInput);
        Assert.True(result.IsError);
        Assert.Contains("pin", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ShowViewTool_WidgetMode_WithPin_Succeeds()
    {
        ViewPayload? shown = null;
        var tool = new ShowViewTool(p => shown = p);

        var specInput = JsonDocument.Parse("""
        {
          "spec": { "v": 2, "title": "Weather", "mode": "widget", "body": [] },
          "pin": "weather"
        }
        """).RootElement.Clone();

        var result = await tool.ExecuteAsync("tu_4", specInput);
        Assert.False(result.IsError, result.Content);
        Assert.NotNull(shown);
        Assert.True(shown!.IsWidget);
        Assert.Equal("weather", shown.Pin);
    }
}
