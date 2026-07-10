using Axon.Core;
using Axon.Mcp;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Workstream W10 — capability readiness computation: per-tool live readiness across present/absent
/// credentials, settings flags, and MCP connection states. All pure (no I/O, no live registry/settings file).
/// </summary>
public sealed class CapabilityReadinessServiceTests
{
    private static AppSettings Settings() => new();

    // ── Spotify ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Spotify_NoRefreshToken_NeedsSetup_WithConnectRemediation()
    {
        var s = Settings();
        s.SpotifyRefreshToken = "";
        var info = CapabilityReadinessService.SpotifyReadiness(s);
        Assert.Equal(CapabilityReadiness.NeedsSetup, info.State);
        Assert.Equal(CapabilityRemediation.ConnectSpotify, info.Remediation);
    }

    [Fact]
    public void Spotify_WithRefreshToken_Ready()
    {
        var s = Settings();
        s.SpotifyRefreshToken = "rt-123";
        var info = CapabilityReadinessService.SpotifyReadiness(s);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    [Fact]
    public void ReadinessForTool_DispatchesAllSevenSpotifyToolNames_ToTheSpotifyGroup()
    {
        var s = Settings();
        s.SpotifyRefreshToken = "";
        string[] names =
        {
            "spotify_play", "spotify_pause", "spotify_resume", "spotify_next",
            "spotify_previous", "spotify_set_volume", "spotify_now_playing",
        };
        foreach (var n in names)
        {
            var info = CapabilityReadinessService.ReadinessForTool(n, s, safetyReady: true,
                mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
            Assert.Equal(CapabilityReadiness.NeedsSetup, info.State);
        }
    }

    // ── Meetings (STT-dependent) ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Meetings_WindowsSpeech_AlwaysReady_RegardlessOfModelOrKey()
    {
        var s = Settings();
        s.SttProvider = "windows";
        var info = CapabilityReadinessService.MeetingsReadiness(s, localSttModelInstalled: () => false);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    [Fact]
    public void Meetings_Local_ModelInstalled_Ready()
    {
        var s = Settings();
        s.SttProvider = "local";
        var info = CapabilityReadinessService.MeetingsReadiness(s, localSttModelInstalled: () => true);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    [Fact]
    public void Meetings_Local_ModelMissing_NeedsSetup_WithDownloadRemediation()
    {
        var s = Settings();
        s.SttProvider = "local";
        var info = CapabilityReadinessService.MeetingsReadiness(s, localSttModelInstalled: () => false);
        Assert.Equal(CapabilityReadiness.NeedsSetup, info.State);
        Assert.Equal(CapabilityRemediation.DownloadModel, info.Remediation);
        Assert.Equal("local-stt", info.RemediationTarget);
    }

    [Fact]
    public void Meetings_AssemblyAi_NoKey_NeedsSetup_WithAddKeyRemediation()
    {
        var s = Settings();
        s.SttProvider = "assemblyai";
        s.AssemblyAiApiKey = "";
        var info = CapabilityReadinessService.MeetingsReadiness(s, localSttModelInstalled: () => false);
        Assert.Equal(CapabilityReadiness.NeedsSetup, info.State);
        Assert.Equal(CapabilityRemediation.AddKey, info.Remediation);
    }

    [Fact]
    public void Meetings_AssemblyAi_WithKey_Ready()
    {
        var s = Settings();
        s.SttProvider = "assemblyai";
        s.AssemblyAiApiKey = "key-abc";
        var info = CapabilityReadinessService.MeetingsReadiness(s, localSttModelInstalled: () => false);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    [Theory]
    [InlineData("meeting_start")]
    [InlineData("meeting_stop")]
    [InlineData("meeting_live")]
    [InlineData("meeting_recall")]
    [InlineData("meetings_purge")]
    [InlineData("meeting_brief")]
    public void ReadinessForTool_DispatchesEveryMeetingToolName_ToTheMeetingsGroup(string toolName)
    {
        var s = Settings();
        s.SttProvider = "local";
        var info = CapabilityReadinessService.ReadinessForTool(toolName, s, safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => false);
        Assert.Equal(CapabilityReadiness.NeedsSetup, info.State);
    }

    // ── Watchers ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Watchers_Enabled_Ready()
    {
        var s = Settings();
        s.EnableWatchers = true;
        Assert.Equal(CapabilityReadiness.Ready, CapabilityReadinessService.WatchersReadiness(s).State);
    }

    [Fact]
    public void Watchers_Disabled_Disabled_WithEnableInSettingsRemediation()
    {
        var s = Settings();
        s.EnableWatchers = false;
        var info = CapabilityReadinessService.WatchersReadiness(s);
        Assert.Equal(CapabilityReadiness.Disabled, info.State);
        Assert.Equal(CapabilityRemediation.EnableInSettings, info.Remediation);
    }

    // ── Settings-flag + chainOk gated groups (delegated builds / computer-use / skills / code exec) ────

    [Theory]
    [InlineData("delegate_build")]
    [InlineData("ui_click")]
    [InlineData("create_skill")]
    [InlineData("run_powershell")]
    public void GatedTools_FlagOff_Disabled(string toolName)
    {
        var s = Settings();
        s.EnableDelegatedBuilds = false;
        s.EnableComputerUse = false;
        s.EnableSkills = false;
        s.EnableCodeExecution = false;
        var info = CapabilityReadinessService.ReadinessForTool(toolName, s, safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Equal(CapabilityReadiness.Disabled, info.State);
        Assert.Equal(CapabilityRemediation.EnableInSettings, info.Remediation);
    }

    [Theory]
    [InlineData("delegate_build")]
    [InlineData("ui_click")]
    [InlineData("create_skill")]
    [InlineData("run_powershell")]
    public void GatedTools_FlagOn_ButAuditChainFailed_SafetyBlocked(string toolName)
    {
        var s = Settings();
        s.EnableDelegatedBuilds = true;
        s.EnableComputerUse = true;
        s.EnableSkills = true;
        s.EnableCodeExecution = true;
        var info = CapabilityReadinessService.ReadinessForTool(toolName, s, safetyReady: false,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Equal(CapabilityReadiness.SafetyBlocked, info.State);
        Assert.Equal(CapabilityRemediation.None, info.Remediation);
    }

    [Theory]
    [InlineData("delegate_build")]
    [InlineData("ui_click")]
    [InlineData("create_skill")]
    [InlineData("run_powershell")]
    public void GatedTools_FlagOn_AndAuditChainOk_Ready(string toolName)
    {
        var s = Settings();
        s.EnableDelegatedBuilds = true;
        s.EnableComputerUse = true;
        s.EnableSkills = true;
        s.EnableCodeExecution = true;
        var info = CapabilityReadinessService.ReadinessForTool(toolName, s, safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    // ── Vision actuation (parked by design) ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("click_element")]
    [InlineData("scroll")]
    public void Vision_Off_Unavailable_NotDisabled(string toolName)
    {
        var s = Settings();
        s.EnableVisionActuation = false;
        var info = CapabilityReadinessService.ReadinessForTool(toolName, s, safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Equal(CapabilityReadiness.Unavailable, info.State);
    }

    [Fact]
    public void Vision_On_AndSafetyReady_Ready()
    {
        var s = Settings();
        s.EnableVisionActuation = true;
        var info = CapabilityReadinessService.ReadinessForTool("click_element", s, safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    // ── Web ──────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("web_search")]
    [InlineData("read_url")]
    public void Web_Off_Disabled(string toolName)
    {
        var s = Settings();
        s.EnableWeb = false;
        var info = CapabilityReadinessService.ReadinessForTool(toolName, s, safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Equal(CapabilityReadiness.Disabled, info.State);
    }

    // ── Core local features — always Ready, no matter what ─────────────────────────────────────────

    [Theory]
    [InlineData("remember_fact")]
    [InlineData("set_reminder")]
    [InlineData("clipboard_search")]
    [InlineData("show_view")]
    public void CoreLocalTool_AlwaysReady(string toolName)
    {
        var s = Settings();
        var info = CapabilityReadinessService.ReadinessForTool(toolName, s, safetyReady: false,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => false);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    // ── MCP bridge ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Mcp_Connected_Ready()
    {
        var servers = new (string, McpConnState)[] { ("filesystem", McpConnState.Connected) };
        var info = CapabilityReadinessService.McpToolReadiness("mcp_filesystem_read_file", servers);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    [Fact]
    public void Mcp_NeedsSignIn_NeedsSetup()
    {
        var servers = new (string, McpConnState)[] { ("notion", McpConnState.NeedsSignIn) };
        var info = CapabilityReadinessService.McpToolReadiness("mcp_notion_search", servers);
        Assert.Equal(CapabilityReadiness.NeedsSetup, info.State);
    }

    [Fact]
    public void Mcp_Crashed_Degraded()
    {
        var servers = new (string, McpConnState)[] { ("github", McpConnState.Crashed) };
        var info = CapabilityReadinessService.McpToolReadiness("mcp_github_search_repos", servers);
        Assert.Equal(CapabilityReadiness.Degraded, info.State);
    }

    [Fact]
    public void Mcp_Disabled_Disabled()
    {
        var servers = new (string, McpConnState)[] { ("github", McpConnState.Disabled) };
        var info = CapabilityReadinessService.McpToolReadiness("mcp_github_search_repos", servers);
        Assert.Equal(CapabilityReadiness.Disabled, info.State);
    }

    [Fact]
    public void Mcp_UnknownServer_Degraded_NotFalselyReady()
    {
        var info = CapabilityReadinessService.McpToolReadiness("mcp_ghost_server_do_thing", Array.Empty<(string, McpConnState)>());
        Assert.Equal(CapabilityReadiness.Degraded, info.State);
    }

    [Fact]
    public void Mcp_PicksLongestMatchingServerPrefix_WhenNamesOverlap()
    {
        // "notion" is a prefix of "notion_extra" — the tool belongs to the LONGER, more specific match.
        var servers = new (string, McpConnState)[]
        {
            ("notion", McpConnState.NeedsSignIn),
            ("notion_extra", McpConnState.Connected),
        };
        var info = CapabilityReadinessService.McpToolReadiness("mcp_notion_extra_search", servers);
        Assert.Equal(CapabilityReadiness.Ready, info.State);
    }

    // ── Compute() — the full per-tool dictionary ────────────────────────────────────────────────────

    [Fact]
    public void Compute_BuildsOneEntryPerTool_KeyedByName()
    {
        var s = Settings();
        s.SpotifyRefreshToken = "";
        var tools = new[] { Tool("spotify_play"), Tool("show_view") };
        var map = CapabilityReadinessService.Compute(tools, s, safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Equal(2, map.Count);
        Assert.Equal(CapabilityReadiness.NeedsSetup, map["spotify_play"].State);
        Assert.Equal(CapabilityReadiness.Ready, map["show_view"].State);
    }

    [Fact]
    public void Compute_EmptyToolList_ReturnsEmptyMap()
    {
        var map = CapabilityReadinessService.Compute(Array.Empty<ToolDescriptor>(), Settings(), safetyReady: true,
            mcpServerStates: Array.Empty<(string, McpConnState)>(), localSttModelInstalled: () => true);
        Assert.Empty(map);
    }

    // ── CapabilityRemediationToken — the zero-LLM chip encoding used by App.xaml.cs's click handler ───

    [Fact]
    public void RemediationToken_RoundTrips()
    {
        string token = CapabilityRemediationToken.Encode(CapabilityRemediation.ConnectSpotify, "Spotify");
        Assert.True(CapabilityRemediationToken.TryParse(token, out var kind, out var target));
        Assert.Equal(CapabilityRemediation.ConnectSpotify, kind);
        Assert.Equal("Spotify", target);
    }

    [Theory]
    [InlineData("what's the weather like")]
    [InlineData("")]
    [InlineData(null)]
    public void RemediationToken_OrdinaryAskText_DoesNotParse(string? text)
    {
        Assert.False(CapabilityRemediationToken.TryParse(text, out var kind, out _));
        Assert.Equal(CapabilityRemediation.None, kind);
    }

    private static ToolDescriptor Tool(string name) => new(
        Name: name, Description: "test", InputSchema: System.Text.Json.JsonDocument.Parse("{}").RootElement,
        Tier: ToolTier.ReadOnlyPerception, Scope: CapabilityScope.ReadOnly());
}
