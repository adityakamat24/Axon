using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers WORKSTREAM W6's <see cref="IslandLogic.FriendlyAction(string, int?)"/> additions: a friendly
/// mapping for MCP-bridged tools (Axon.Mcp's <c>mcp_&lt;server&gt;_&lt;tool&gt;</c> naming — see
/// <c>McpToolBridge.SanitizeName</c>) so an MCP tool never narrates its literal wire name, and an OPTIONAL
/// round-number suffix so a long multi-round tool chain shows progress instead of looking stuck on one line.
/// Both are purely additive: every pre-existing single-arg call/behavior (<see cref="IslandLogicTests"/>)
/// stays byte-identical.
/// </summary>
public sealed class IslandLogicMcpFriendlyActionTests
{
    // ── Curated MCP method-name tails, regardless of the mcp_<server>_ prefix ──────

    [Theory]
    [InlineData("search_gmail_messages", "searching your email…")]
    [InlineData("mcp_google_workspace_search_gmail_messages", "searching your email…")]
    [InlineData("get_gmail_message_content", "reading an email…")]
    [InlineData("mcp_google_workspace_get_gmail_message_content", "reading an email…")]
    [InlineData("get_events", "checking your calendar…")]
    [InlineData("mcp_google_workspace_get_events", "checking your calendar…")]
    public void FriendlyAction_CuratedMcpTails_MapToFriendlyLabels(string toolName, string expected)
    {
        Assert.Equal(expected, IslandLogic.FriendlyAction(toolName));
    }

    // ── Generic mcp_<server>_<tool> fallback: humanized, "mcp" never spoken ─────────

    [Fact]
    public void FriendlyAction_UnknownMcpTool_HumanizesTheTail_NeverSaysMcp()
    {
        string result = IslandLogic.FriendlyAction("mcp_notion_list_databases");
        Assert.DoesNotContain("mcp", result, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("…", result, StringComparison.Ordinal);
        Assert.Contains("list databases", result, StringComparison.Ordinal);
    }

    [Fact]
    public void FriendlyAction_McpPrefixWithNoTail_FallsBackToGenericAppLabel()
    {
        // "mcp_notion" alone (no further tool segment) — degenerate but must not throw or emit "mcp" verbatim.
        string result = IslandLogic.FriendlyAction("mcp_notion");
        Assert.DoesNotContain("mcp", result, StringComparison.OrdinalIgnoreCase);
    }

    // ── Non-MCP unknown tools: unchanged self-narrating fallback ────────────────────

    [Fact]
    public void FriendlyAction_NonMcpUnknownTool_StillSelfNarrates_Unchanged()
    {
        Assert.Equal("check build…", IslandLogic.FriendlyAction("check_build"));
        Assert.Equal("frobnicate widgets…", IslandLogic.FriendlyAction("frobnicate_widgets"));
    }

    [Fact]
    public void FriendlyAction_CuratedNonMcpTools_StillExactMatch_Unchanged()
    {
        Assert.Equal("writing a file…", IslandLogic.FriendlyAction("write_file"));
        Assert.Equal("searching the web…", IslandLogic.FriendlyAction("web_search"));
    }

    // ── Round context: optional, additive, appended to whatever label was chosen ───

    [Fact]
    public void FriendlyAction_WithRound_AppendsStepSuffix()
    {
        string result = IslandLogic.FriendlyAction("mcp_google_workspace_get_gmail_message_content", round: 5);
        Assert.StartsWith("reading an email…", result, StringComparison.Ordinal);
        Assert.Contains("(step 5)", result, StringComparison.Ordinal);
    }

    [Fact]
    public void FriendlyAction_WithoutRound_MatchesTheSingleArgOverload_ByteIdentical()
    {
        Assert.Equal(IslandLogic.FriendlyAction("get_events"), IslandLogic.FriendlyAction("get_events", round: null));
    }

    [Fact]
    public void FriendlyAction_RoundContext_WorksForNonMcpToolsToo()
    {
        Assert.Equal("checking the clock… (step 1)", IslandLogic.FriendlyAction("get_datetime", round: 1));
    }

    [Fact]
    public void FriendlyAction_BlankToolName_WithRound_StillWorking()
    {
        Assert.Equal("Working… (step 2)", IslandLogic.FriendlyAction("", round: 2));
    }
}
