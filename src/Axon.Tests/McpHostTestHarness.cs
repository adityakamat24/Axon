using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Axon.Core;
using Axon.Mcp;
using Axon.Reasoning;
using Axon.Safety;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Axon.Tests;

/// <summary>
/// Shared offline scaffolding for the McpHost / Phase 3.4 tests: builds an <see cref="McpManager"/> over a
/// MUTABLE fake adapter (no process/network), a real <see cref="ToolRegistry"/>, an inline UI-marshal (no WPF
/// dispatcher), and a recording <see cref="IAuditLog"/>.
/// </summary>
internal static class McpHostTestHarness
{
    public const string OneServerConfig = """
    { "mcpServers": { "myserver": { "command": "npx", "args": ["-y", "test-server"] } } }
    """;

    /// <summary>A permissive readiness so AppApi MCP tools (not dangerous) register without a gate.</summary>
    public sealed class PermissiveReadiness : ISafetyReadiness
    {
        public bool DangerousToolsEnabled => true;
        public string? BlockReason => null;
    }

    /// <summary>An IAuditLog that just records every appended (action, result).</summary>
    public sealed class RecordingAudit : IAuditLog
    {
        public List<(string action, string result)> Records { get; } = new();
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        {
            Records.Add((action, result));
            return Task.FromResult((long)Records.Count);
        }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult((long)Records.Count);
    }

    /// <summary>Runs the marshalled action inline (synchronously) — no WPF dispatcher needed in tests.</summary>
    public static Task InlineMarshal(Action a) { a(); return Task.CompletedTask; }

    /// <summary>
    /// Polls <paramref name="condition"/> until it's true or <paramref name="timeout"/> elapses (throws on
    /// timeout). Use this instead of a fixed <c>Task.Delay</c>/sleep when a test must observe the effect of
    /// PRODUCTION'S OWN fire-and-forget background work (e.g. <c>McpHost.OnToolListChanged</c>'s
    /// <c>Task.Run(DiffServerAsync)</c>) that the test has no handle to await directly.
    ///
    /// <para>Load-bearing for the list_changed tests: <c>MutableFakeAdapter.SetTools</c> firing the
    /// notification ALREADY triggers exactly the same background diff production's real notification would —
    /// a test must NOT ALSO drive its own separate <c>DiffServerAsync</c> call for the same event (that
    /// redundant second call used to race the fire-and-forget one over the non-thread-safe ToolRegistry,
    /// causing an intermittent "Collection was modified during enumeration"). Waiting for the single real
    /// diff's observable effect, instead of adding a second racing one, is what removes the race.</para>
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                if (condition()) return;
            }
            catch (InvalidOperationException)
            {
                // The condition reads the SAME live, non-thread-safe ToolRegistry.Descriptors list the
                // background diff mutates — an occasional "Collection was modified during enumeration" mid-poll
                // is an expected, benign timing artifact of the test harness (production never reads the
                // registry off the dispatcher thread this way). Treat it as "not settled yet" and retry.
            }
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("WaitUntilAsync: condition was not met within the timeout.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    public static ToolRegistry Registry() => new(new CapabilityEnforcer(), new PermissiveReadiness());

    public static (McpManager manager, MutableFakeAdapter adapter) BuildManagerWithAdapter(
        IEnumerable<(string name, string desc, bool readOnly, bool destructive)> tools,
        IMcpTrustStore? store = null)
    {
        store ??= new InMemoryMcpTrustStore();
        var adapter = new MutableFakeAdapter();
        adapter.SetTools(tools);

        var manager = new McpManager(store, entry =>
            new McpServerConnection(entry, _ => Task.FromResult<IMcpClientAdapter>(adapter)));
        // Redirect any edit-persistence (decline disables, add) to a throwaway temp file so tests never write
        // the real %APPDATA%\Axon\mcp.json.
        string persist = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mcp_test_{Guid.NewGuid():N}.json");
        manager.LoadConfigFromJson(OneServerConfig, persist);
        return (manager, adapter);
    }

    public static (McpManager manager, MutableFakeAdapter adapter) BuildManager(
        IEnumerable<(string name, string desc, bool readOnly, bool destructive)> tools,
        IMcpTrustStore? store = null) => BuildManagerWithAdapter(tools, store);

    /// <summary>
    /// Builds an <see cref="McpManager"/> over SEVERAL independently-controllable servers (declared in
    /// mcp.json in the given order) — each backed by its own <see cref="MutableFakeAdapter"/> so a test can
    /// drive one server's tool list / list_changed notification without affecting any other. Optionally gates
    /// a server's connect completion on a caller-supplied task so tests can force a specific connect-completion
    /// ORDER independent of declaration order (for the registration-order-determinism test).
    /// </summary>
    public static (McpManager manager, Dictionary<string, MutableFakeAdapter> adapters) BuildMultiServerManager(
        IReadOnlyList<string> serverNamesInOrder,
        IReadOnlyDictionary<string, Task>? connectGates = null,
        IMcpTrustStore? store = null)
    {
        store ??= new InMemoryMcpTrustStore();
        var adapters = new Dictionary<string, MutableFakeAdapter>(StringComparer.Ordinal);
        foreach (var name in serverNamesInOrder)
            adapters[name] = new MutableFakeAdapter();

        var manager = new McpManager(store, entry => new McpServerConnection(entry, async _ =>
        {
            if (connectGates is not null && connectGates.TryGetValue(entry.Name, out var gate))
                await gate.ConfigureAwait(false);
            return (IMcpClientAdapter)adapters[entry.Name];
        }));

        string serversJson = string.Join(",", serverNamesInOrder.Select(n =>
            $"\"{n}\": {{ \"command\": \"npx\", \"args\": [\"-y\", \"test-server\"] }}"));
        string persist = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mcp_test_{Guid.NewGuid():N}.json");
        manager.LoadConfigFromJson($$"""{ "mcpServers": { {{serversJson}} } }""", persist);
        return (manager, adapters);
    }
}

/// <summary>
/// A fake <see cref="IMcpClientAdapter"/> whose tool list can be SWAPPED at runtime (for list_changed diffing),
/// and which can FIRE the registered list_changed notification handler so the connection invalidates its cache.
/// </summary>
internal sealed class MutableFakeAdapter : IMcpClientAdapter
{
    private IList<McpClientTool> _tools = new List<McpClientTool>();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(string method, Func<JsonRpcNotification, CancellationToken, ValueTask> handler)> _handlers = new();

    public void SetTools(IEnumerable<(string name, string desc, bool readOnly, bool destructive)> tools)
    {
        _tools = tools.Select(t => BuildTool(t.name, t.desc, t.readOnly, t.destructive)).ToList();
        // Fire list_changed so the connection drops its cache and re-lists on the next GetToolsAsync.
        foreach (var (method, handler) in _handlers)
            if (method == "notifications/tools/list_changed")
                _ = handler(new JsonRpcNotification { Method = method }, CancellationToken.None);
    }

    /// <summary>How many times <see cref="ListToolsAsync"/> was actually called — lets a test prove a server
    /// was (or, crucially, was NOT) re-enumerated by a list_changed diff scoped to a sibling server.</summary>
    public int ListCallCount { get; private set; }

    public ValueTask<IList<McpClientTool>> ListToolsAsync(CancellationToken ct = default)
    {
        ListCallCount++;
        return ValueTask.FromResult(_tools);
    }

    public ValueTask<CallToolResult> CallToolAsync(string toolName, IReadOnlyDictionary<string, object?>? arguments, CancellationToken ct = default) =>
        ValueTask.FromResult(new CallToolResult
        {
            Content = new List<ContentBlock> { new TextContentBlock { Text = $"ok:{toolName}" } },
            IsError = false,
        });

    public IAsyncDisposable RegisterNotificationHandler(string method, Func<JsonRpcNotification, CancellationToken, ValueTask> handler)
    {
        _handlers.Add((method, handler));
        return new Dummy();
    }

    public ValueTask<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct = default) =>
        ValueTask.FromResult(new ReadResourceResult
        {
            Contents = new List<ResourceContents>
            {
                new TextResourceContents { Uri = uri, MimeType = "text/html;profile=mcp-app", Text = $"<html><body>fake:{uri}</body></html>" }
            }
        });

    public Task Completion => _completion.Task;
    public ValueTask DisposeAsync() { _completion.TrySetResult(); return ValueTask.CompletedTask; }

    private static McpClientTool BuildTool(string name, string desc, bool? readOnly, bool? destructive)
    {
        var protocolTool = new Tool
        {
            Name = name,
            Description = desc,
            InputSchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone(),
        };
        if (readOnly is not null || destructive is not null)
            protocolTool.Annotations = new ToolAnnotations { ReadOnlyHint = readOnly, DestructiveHint = destructive };

        var ctor = typeof(McpClientTool)
            .GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters().Select(p =>
            p.ParameterType == typeof(Tool) ? (object?)protocolTool
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        return (McpClientTool)ctor.Invoke(args);
    }

    private sealed class Dummy : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
}
