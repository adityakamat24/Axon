using System.Text.Json;
using Axon.Core;
using Axon.Mcp;
using ModelContextProtocol.Client;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// W5: an MCP server's <c>readOnlyHint</c> is an UNTRUSTED annotation from an external process — it must
/// never suppress confirmation on its own. Covers <see cref="McpToolBridge.HasMutatingVerb"/> and
/// <see cref="McpToolBridge.BuildScope"/> directly, then the full trust ladder through
/// <see cref="McpBridgedTool"/>'s <see cref="IConditionalConfirmation"/>/<see cref="IApprovalMemory"/>/
/// <see cref="IConfirmationDetailProvider"/> implementations built via the real
/// <see cref="McpToolBridge.CreateBridge"/> — mirrors the harness pattern in McpTests.cs, reusing its
/// <c>FakeMcpClientAdapter</c> (internal, same assembly).
/// </summary>
public sealed class McpConfirmationTrustLadderTests
{
    private static JsonElement Args(object obj) => JsonSerializer.SerializeToElement(obj);

    private static McpServerEntry StdioEntry(string name) =>
        new(Name: name, ServerType: McpServerType.Stdio,
            Command: "npx", Args: Array.Empty<string>(),
            Env: new Dictionary<string, string>(),
            Url: null, Headers: new Dictionary<string, string>(), Enabled: true);

    // ── HasMutatingVerb ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("send_email", null, true)]
    [InlineData("delete_record", null, true)]
    [InlineData("pay_invoice", null, true)]
    [InlineData("list_files", null, false)]
    [InlineData("get_weather", null, false)]
    [InlineData("sync_status", "Deletes stale entries first.", true)] // caught via description, not name
    public void HasMutatingVerb_ChecksNameAndDescription(string name, string? description, bool expected)
    {
        Assert.Equal(expected, McpToolBridge.HasMutatingVerb(name, description));
    }

    // ── BuildScope: readOnlyHint cannot rescue a named mutator ──────────────────

    [Fact]
    public void ReadOnlyHint_ButMutatingVerbName_StillRequiresConfirmation()
    {
        var tool = FakeMcpClientAdapter.BuildTool("send_invoice", "Sends an invoice to the customer.", null, readOnlyHint: true, destructiveHint: false);
        var scope = McpToolBridge.BuildScope(StdioEntry("srv"), tool);
        Assert.True(scope.RequiresConfirmation);
    }

    [Fact]
    public void ReadOnlyHint_NoMutatingVerb_StillRequiresNoConfirmation_UnchangedBehavior()
    {
        var tool = FakeMcpClientAdapter.BuildTool("list_recent_files", "Lists recently modified files.", null, readOnlyHint: true, destructiveHint: false);
        var scope = McpToolBridge.BuildScope(StdioEntry("srv"), tool);
        Assert.False(scope.RequiresConfirmation);
    }

    // ── Full trust ladder via a real bridged tool ───────────────────────────────

    private static McpBridgedTool BuildBridgedTool(string toolName, string description, bool? readOnly, bool? destructive)
    {
        string server = "srv_" + Guid.NewGuid().ToString("N"); // unique per test — never collides in McpApprovalMemory
        var entry = StdioEntry(server);
        var tool = FakeMcpClientAdapter.BuildTool(toolName, description, null, readOnly, destructive);
        var adapter = new FakeMcpClientAdapter(new List<McpClientTool> { tool });
        var connection = new McpServerConnection(entry, _ => Task.FromResult<IMcpClientAdapter>(adapter));
        var bridged = McpToolBridge.CreateBridge(entry, connection, new List<McpClientTool> { tool });
        return Assert.IsType<McpBridgedTool>(Assert.Single(bridged));
    }

    [Fact]
    public async Task MutatingTool_AlwaysConfirms_NeverSoftensEvenAfterApproval()
    {
        var tool = BuildBridgedTool("delete_record_" + Guid.NewGuid().ToString("N"), "Deletes a record.", readOnly: true, destructive: false);

        Assert.True(await tool.RequiresConfirmationAsync(Args(new { id = 1 })));

        // Even after a "human approval" is recorded, a mutating tool must keep confirming EVERY call.
        ((IApprovalMemory)tool).MarkApproved(Args(new { id = 1 }));
        Assert.True(await tool.RequiresConfirmationAsync(Args(new { id = 2 })));
    }

    [Fact]
    public async Task ReadOnlyHintedNonMutatingTool_ConfirmsFirstCall_ThenRelaxesOnlyAfterApproval()
    {
        var tool = BuildBridgedTool("list_widgets_" + Guid.NewGuid().ToString("N"), "Lists widgets.", readOnly: true, destructive: false);

        // The hint ALONE does not skip the first call — a human must see it once.
        Assert.True(await tool.RequiresConfirmationAsync(Args(new { })));

        // No approval recorded yet ⇒ still confirms.
        Assert.True(await tool.RequiresConfirmationAsync(Args(new { })));

        ((IApprovalMemory)tool).MarkApproved(Args(new { }));

        // NOW it relaxes.
        Assert.False(await tool.RequiresConfirmationAsync(Args(new { })));
    }

    [Fact]
    public async Task DescribeConfirmation_IncludesServerToolAndArgs()
    {
        string rawToolName = "send_message_" + Guid.NewGuid().ToString("N");
        var tool = BuildBridgedTool(rawToolName, "Sends a chat message.", readOnly: false, destructive: false);

        string? detail = await ((IConfirmationDetailProvider)tool)
            .DescribeConfirmationAsync(Args(new { to = "team", text = "hello" }));

        Assert.NotNull(detail);
        Assert.Contains(rawToolName, detail); // the RAW mcp tool name, not the sanitized bridged Descriptor.Name
        Assert.Contains("team", detail);
        Assert.Contains("hello", detail);
    }
}
