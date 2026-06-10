using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Axon.Mcp;

/// <summary>
/// Thin seam around the MCP SDK's <see cref="McpClient"/> so <see cref="McpServerConnection"/> and
/// everything above it can be exercised offline with a <see cref="FakeMcpClientAdapter"/> (no
/// real process launch, no network).
///
/// <para>Only the three operations McpServerConnection actually uses are on this interface; we do
/// not mirror the full SDK surface here.</para>
/// </summary>
internal interface IMcpClientAdapter : IAsyncDisposable
{
    /// <summary>
    /// Lists the tools currently available on this server.
    /// </summary>
    ValueTask<IList<McpClientTool>> ListToolsAsync(CancellationToken ct = default);

    /// <summary>
    /// Calls a tool by name and returns the raw SDK result.
    /// </summary>
    ValueTask<CallToolResult> CallToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments,
        CancellationToken ct = default);

    /// <summary>
    /// Registers a handler for a raw JSON-RPC notification method name.
    /// Returns an IAsyncDisposable that unregisters the handler when disposed.
    /// </summary>
    IAsyncDisposable RegisterNotificationHandler(
        string method,
        Func<JsonRpcNotification, CancellationToken, ValueTask> handler);

    /// <summary>
    /// Reads a resource by URI from this server (used by McpAppsBridge to fetch ui:// HTML).
    /// </summary>
    ValueTask<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct = default);

    /// <summary>
    /// A Task that completes when the underlying transport is closed (normally or abnormally).
    /// The task always completes successfully; inspect the details to determine if it was a crash.
    /// </summary>
    Task Completion { get; }
}

/// <summary>
/// Real implementation that wraps a live <see cref="McpClient"/>.
/// </summary>
internal sealed class RealMcpClientAdapter : IMcpClientAdapter
{
    private readonly McpClient _client;

    public RealMcpClientAdapter(McpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public ValueTask<IList<McpClientTool>> ListToolsAsync(CancellationToken ct = default) =>
        _client.ListToolsAsync(cancellationToken: ct);

    public ValueTask<CallToolResult> CallToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments,
        CancellationToken ct = default) =>
        _client.CallToolAsync(toolName, arguments, cancellationToken: ct);

    public IAsyncDisposable RegisterNotificationHandler(
        string method,
        Func<JsonRpcNotification, CancellationToken, ValueTask> handler) =>
        _client.RegisterNotificationHandler(method, handler);

    public ValueTask<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct = default) =>
        _client.ReadResourceAsync(uri, cancellationToken: ct);

    public Task Completion => _client.Completion;

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
