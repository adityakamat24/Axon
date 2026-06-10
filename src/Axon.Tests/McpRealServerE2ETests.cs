using System.Text.Json;
using Axon.Core;
using Axon.Mcp;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// REAL end-to-end MCP proof: launches the actual <c>@modelcontextprotocol/server-everything</c>
/// via npx over stdio (through the Windows cmd /c rewrite), performs the real SDK handshake,
/// lists tools, bridges them into Axon ITools, and calls <c>echo</c> through the bridged
/// production path -- no fake adapter anywhere.
///
/// <para>Gated behind AXON_MCP_E2E=1 because it needs Node/npx and the npm registry (or a warm
/// npx cache): the default suite stays fully offline. Run explicitly:
/// <c>$env:AXON_MCP_E2E="1"; dotnet test --filter FullyQualifiedName~McpRealServerE2E</c></para>
/// </summary>
public sealed class McpRealServerE2ETests
{
    private static bool Enabled =>
        Environment.GetEnvironmentVariable("AXON_MCP_E2E") == "1";

    [Fact]
    public async Task RealServer_Everything_ConnectListBridgeAndEcho()
    {
        if (!Enabled) return; // offline suite: nothing to do

        var entry = new McpServerEntry(
            Name: "everything",
            ServerType: McpServerType.Stdio,
            Command: "npx",
            Args: new[] { "-y", "@modelcontextprotocol/server-everything" },
            Env: new Dictionary<string, string>(),
            Url: null,
            Headers: new Dictionary<string, string>(),
            Enabled: true);

        await using var connection = new McpServerConnection(entry);
        await connection.ConnectAsync();
        Assert.True(connection.IsConnected, "real stdio connect + MCP handshake failed");

        var mcpTools = await connection.GetToolsAsync();
        Assert.True(mcpTools.Count >= 5, $"expected the everything server's tool set, got {mcpTools.Count}");
        Assert.Contains(mcpTools, t => t.Name == "echo");

        // Bridge through the production path: naming, scope, result mapping, untrusted marking.
        IReadOnlyList<ITool> bridged = McpToolBridge.CreateBridge(entry, connection, mcpTools);
        ITool echo = Assert.Single(bridged, t => t.Descriptor.Name == "mcp_everything_echo");
        Assert.True(echo.Descriptor.Scope.TouchesUntrustedContent, "MCP results must always be untrusted");
        Assert.True(echo.Descriptor.DeferLoading, "MCP tools must be marked deferrable");

        using var args = JsonDocument.Parse("""{"message":"axon mcp e2e proof"}""");
        ToolResult result = await echo.ExecuteAsync("e2e_test_1", args.RootElement);

        Assert.False(result.IsError, $"echo returned an error: {result.Content}");
        Assert.Contains("axon mcp e2e proof", result.Content);
        Assert.True(result.ContentIsUntrusted, "bridged results must carry the untrusted flag");
    }
}
