using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Workstream W10 — CapabilitiesBoard.Build bucketing each theme by its worst live readiness + rendering a
/// zero-LLM remediation chip. The 2-arg back-compat overload (used by the pre-W10 CapabilitiesBoardComputerUseThemeTests)
/// must keep behaving exactly as before — covered here too, guarding against a regression in the new overload.
/// </summary>
public sealed class CapabilitiesBoardReadinessTests
{
    private static ToolDescriptor Tool(string name) => new(
        Name: name, Description: "test", InputSchema: System.Text.Json.JsonDocument.Parse("{}").RootElement,
        Tier: ToolTier.ReadOnlyPerception, Scope: CapabilityScope.ReadOnly());

    [Fact]
    public void TwoArgOverload_TreatsEveryToolAsReady_NoBadgesNoBanner()
    {
        var tools = new[] { Tool("spotify_play") };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>());
        Assert.DoesNotContain("Needs setup", html);
        Assert.DoesNotContain("Local features only", html);
        Assert.Contains("1 tool", html); // the plain tool-count badge, unchanged from before W10
    }

    [Fact]
    public void NeedsSetupTool_RendersWarnBadge_AndRemediationChip_InsteadOfExampleChip()
    {
        var tools = new[] { Tool("spotify_play") };
        var readiness = new Dictionary<string, CapabilityReadinessInfo>
        {
            ["spotify_play"] = new(CapabilityReadiness.NeedsSetup, "Spotify isn't connected yet.",
                CapabilityRemediation.ConnectSpotify, "Spotify"),
        };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(), readiness);

        Assert.Contains("Needs setup", html);
        Assert.Contains("Spotify isn&#39;t connected yet.", html); // HtmlEncode turns ' into &#39;
        Assert.Contains("Connect Spotify", html);
        Assert.Contains(CapabilityRemediationToken.Encode(CapabilityRemediation.ConnectSpotify, "Spotify"), html);
        // The plain "play my focus playlist" example ask is suppressed in favor of the remediation chip.
        Assert.DoesNotContain("Play my focus playlist", html);
    }

    [Fact]
    public void DisabledTool_RendersOffBadge_AndEnableInSettingsChip()
    {
        var tools = new[] { Tool("set_watcher") };
        var readiness = new Dictionary<string, CapabilityReadinessInfo>
        {
            ["set_watcher"] = new(CapabilityReadiness.Disabled, "watchers are off in Settings.",
                CapabilityRemediation.EnableInSettings, "Watchers"),
        };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(), readiness);

        Assert.Contains(">Off<", html);
        Assert.Contains("Enable in Settings", html);
    }

    [Fact]
    public void SafetyBlockedTool_RendersBadge_WithNoRemediationChip()
    {
        var tools = new[] { Tool("delegate_build") };
        var readiness = new Dictionary<string, CapabilityReadinessInfo>
        {
            ["delegate_build"] = new(CapabilityReadiness.SafetyBlocked,
                "Delegated builds is refused — the audit chain failed verification at startup (SAFE MODE)."),
        };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(), readiness);

        Assert.Contains("Safety blocked", html);
        Assert.DoesNotContain("axon-remediate:", html); // no chip token rendered — nothing to click
    }

    [Fact]
    public void AllReadyTheme_RendersExactlyLikeBefore_NoReasonLine()
    {
        var tools = new[] { Tool("spotify_play") };
        var readiness = new Dictionary<string, CapabilityReadinessInfo>
        {
            ["spotify_play"] = CapabilityReadinessInfo.Ready,
        };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(), readiness);

        Assert.Contains("1 tool", html);
        Assert.DoesNotContain("Needs setup", html);
    }

    [Fact]
    public void MixedTheme_WorstReadinessWins_SafetyBlockedBeatsNeedsSetup()
    {
        // Both spotify_play and spotify_pause land in the same "music" theme — SafetyBlocked outranks NeedsSetup.
        var tools = new[] { Tool("spotify_play"), Tool("spotify_pause") };
        var readiness = new Dictionary<string, CapabilityReadinessInfo>
        {
            ["spotify_play"] = new(CapabilityReadiness.NeedsSetup, "not connected.", CapabilityRemediation.ConnectSpotify, "Spotify"),
            ["spotify_pause"] = new(CapabilityReadiness.SafetyBlocked, "refused by the audit gate."),
        };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(), readiness);

        Assert.Contains("Safety blocked", html);
        Assert.DoesNotContain("Needs setup", html);
    }

    [Fact]
    public void NoAnthropicKey_RendersPersistentBanner_WithAddKeyChip()
    {
        var tools = new[] { Tool("show_view") };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(),
            new Dictionary<string, CapabilityReadinessInfo>(), hasAnthropicKey: false);

        Assert.Contains("Local features only", html);
        Assert.Contains(CapabilityRemediationToken.Encode(CapabilityRemediation.AddKey, "Anthropic key"), html);
    }

    [Fact]
    public void HasAnthropicKey_NoBanner()
    {
        var tools = new[] { Tool("show_view") };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(),
            new Dictionary<string, CapabilityReadinessInfo>(), hasAnthropicKey: true);

        Assert.DoesNotContain("Local features only", html);
    }

    [Fact]
    public void UnknownToolName_NotInReadinessMap_DefaultsToReady()
    {
        // Mirrors Compute()'s contract: a tool absent from the lookup (e.g. a brand-new tool the readiness
        // service hasn't classified yet) must never silently disappear or render a false warning.
        var tools = new[] { Tool("show_view") };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>(), new Dictionary<string, CapabilityReadinessInfo>());
        Assert.DoesNotContain("Needs setup", html);
        Assert.Contains("1 tool", html);
    }
}
