using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W12 demo-board demotion: <see cref="AppSettings"/>'s additive <c>DemoBoard*Enabled</c>
/// toggle group (default: news/market/weather/files ON, portfolio OFF — see AppSettings.cs) and
/// <see cref="DemoBoardGate"/>/<see cref="DisabledBoardTool"/>, which keep a switched-off board's tool
/// NAME resolvable in the registry so it answers "turned off in Settings" instead of the orchestrator's
/// generic "unknown tool" gate error (Axon.FastPath.IntentCatalog calls these names directly, bypassing
/// the model entirely, so an unregistered name is a real "nothing is loading"-style failure mode).
/// </summary>
public sealed class DemoBoardGateTests
{
    // ── AppSettings default: honest set stays on, portfolio (the most demo-flavored board) is off ────

    [Fact]
    public void AppSettings_DemoBoardDefaults_KeepHonestSetOn_PortfolioOff()
    {
        var settings = new AppSettings();

        Assert.True(settings.DemoBoardNewsEnabled);
        Assert.True(settings.DemoBoardMarketEnabled);
        Assert.True(settings.DemoBoardWeatherEnabled);
        Assert.True(settings.DemoBoardFilesEnabled);
        Assert.False(settings.DemoBoardPortfolioEnabled);
    }

    // ── DemoBoardGate / DisabledBoardTool ───────────────────────────────────────────────────────────

    private static JsonElement Schema => JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private sealed class FakeBoardTool : ITool
    {
        public bool Executed { get; private set; }
        public ToolDescriptor Descriptor { get; }

        public FakeBoardTool(string name) => Descriptor = new ToolDescriptor(
            Name: name,
            Description: $"{name} — a live board.",
            InputSchema: Schema,
            Tier: ToolTier.AppApi,
            Scope: new CapabilityScope(false, false,
                System.Array.Empty<string>(), System.Array.Empty<string>(), new[] { "example.com" },
                TouchesUntrustedContent: false));

        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
        {
            Executed = true;
            return Task.FromResult(ToolResult.Ok(toolUseId, "{\"ok\":true}"));
        }
    }

    private static ToolRegistry NewRegistry() => new(new CapabilityEnforcer(), new DefaultSafetyReadiness());

    [Fact]
    public void RegisterGated_Enabled_RegistersTheRealTool()
    {
        var registry = NewRegistry();
        var real = new FakeBoardTool("show_portfolio");

        DemoBoardGate.RegisterGated(registry, enabled: true, real, "portfolio");

        Assert.True(registry.TryGet("show_portfolio", out ITool resolved));
        Assert.Same(real, resolved);
    }

    [Fact]
    public async Task RegisterGated_Disabled_ToolNameStillResolves_ButIsInert()
    {
        var registry = NewRegistry();
        var real = new FakeBoardTool("show_portfolio");

        DemoBoardGate.RegisterGated(registry, enabled: false, real, "portfolio");

        // The key property under test: TryGet still succeeds (no "unknown tool 'show_portfolio'" gate
        // error), so a FastPath intent hardcoded to this name never dead-ends in a confusing failure.
        Assert.True(registry.TryGet("show_portfolio", out ITool resolved));
        Assert.NotSame(real, resolved);
        Assert.IsType<DisabledBoardTool>(resolved);

        ToolResult result = await resolved.ExecuteAsync("t1", Schema);

        Assert.True(result.IsError);
        Assert.Contains("turned off in Settings", result.Content);
        Assert.Contains("portfolio", result.Content);
        Assert.False(real.Executed); // the real tool never ran
    }

    [Fact]
    public void DisabledBoardTool_PreservesOriginalNameTierAndSchema()
    {
        var real = new FakeBoardTool("show_market");

        var stub = new DisabledBoardTool(real.Descriptor, "market");

        Assert.Equal(real.Descriptor.Name, stub.Descriptor.Name);
        Assert.Equal(real.Descriptor.Tier, stub.Descriptor.Tier);
        Assert.Equal(real.Descriptor.InputSchema.GetRawText(), stub.Descriptor.InputSchema.GetRawText());
    }

    [Fact]
    public void DisabledBoardTool_ScopeIsFullyInert()
    {
        var real = new FakeBoardTool("show_market"); // real tool declares a NetHosts scope
        var stub = new DisabledBoardTool(real.Descriptor, "market");

        Assert.False(stub.Descriptor.Scope.RequiresConfirmation);
        Assert.False(stub.Descriptor.Scope.SpendsMoney);
        Assert.False(stub.Descriptor.Scope.TouchesUntrustedContent);
        Assert.Empty(stub.Descriptor.Scope.NetHosts);
        Assert.Empty(stub.Descriptor.Scope.FsRead);
        Assert.Empty(stub.Descriptor.Scope.FsWrite);
    }
}
