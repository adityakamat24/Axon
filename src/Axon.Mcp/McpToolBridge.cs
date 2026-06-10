using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Axon.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Axon.Mcp;

/// <summary>
/// Maps each <see cref="McpClientTool"/> from one MCP server to an Axon <see cref="ITool"/>.
///
/// <para><b>Naming.</b>  Tools are named <c>mcp_&lt;server&gt;_&lt;tool&gt;</c>, sanitized to
/// <c>^[a-zA-Z][a-zA-Z0-9_]{0,63}$</c>.  Collisions (two tools sanitise to the same name) are
/// resolved with a numeric suffix: <c>mcp_…_foo</c>, <c>mcp_…_foo2</c>, …</para>
///
/// <para><b>Security scope.</b>
/// <list type="bullet">
///   <item><c>TouchesUntrustedContent = true</c> ALWAYS — results come from outside the user's
///         machine; this is non-negotiable regardless of server annotations.</item>
///   <item><c>RequiresConfirmation</c> defaults to <c>true</c>.  It is set to <c>false</c> ONLY
///         when the MCP tool annotations say <c>readOnlyHint=true</c> AND <c>destructiveHint!=true</c>.
///         These are UNTRUSTED hints from an external server — we honour them as a UX optimisation
///         but never as a security guarantee.  Read-only-hinted tools still get
///         <c>TouchesUntrustedContent=true</c>.</item>
///   <item><c>NetHosts</c>: the server host URI for HTTP/SSE servers; empty for stdio.</item>
/// </list>
/// </para>
///
/// <para><b>Result mapping.</b>
/// <list type="bullet">
///   <item>TextContentBlock → text joined with newlines.</item>
///   <item>StructuredContent (JsonElement) → pretty-printed JSON.</item>
///   <item>ImageContentBlock / AudioContentBlock → placeholder string (not forwarded to model).</item>
///   <item><c>IsError=true</c> → <see cref="ToolResult.Error"/>.</item>
///   <item>Result content capped at <see cref="MaxResultChars"/> with a truncation marker that
///         exactly matches <see cref="Axon.Reasoning.ReasoningOrchestrator"/>'s convention.</item>
/// </list>
/// </para>
/// </summary>
public static class McpToolBridge
{
    // Must match ReasoningOrchestrator.MaxTrustedToolResultChars exactly (32_000).
    // We READ that constant from the orchestrator file before writing this — confirmed 32_000.
    // We declare our own constant here rather than reference the Reasoning assembly (would
    // create a circular dependency) — single value, easy to grep and verify matches.
    internal const int MaxResultChars = 32_000;

    // Max length of the tool name identifier (a-zA-Z[a-zA-Z0-9_]{0,63}).
    private const int MaxNameLen = 64;

    // Empty-object schema used when the MCP tool provides a null/missing input schema.
    internal static readonly JsonElement EmptyObjectSchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

    /// <summary>
    /// Creates Axon <see cref="ITool"/> wrappers for all tools from one MCP server.
    /// </summary>
    /// <param name="serverEntry">The validated config entry for this server.</param>
    /// <param name="connection">The live connection used to call tools.</param>
    /// <param name="tools">The list of tools from <c>ListToolsAsync</c>.</param>
    /// <returns>Axon ITool wrappers, one per MCP tool, with collision-safe names.</returns>
    public static IReadOnlyList<ITool> CreateBridge(
        McpServerEntry serverEntry,
        McpServerConnection connection,
        IList<McpClientTool> tools,
        McpAppRegistry? appRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(serverEntry);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tools);

        var result = new List<ITool>(tools.Count);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var mcpTool in tools)
        {
            string name = AllocateName(serverEntry.Name, mcpTool.Name, usedNames);
            result.Add(new McpBridgedTool(name, serverEntry, connection, mcpTool));

            // SEP-1865 MCP Apps: if the tool declares _meta.ui.resourceUri, register it so
            // McpAppsBridge can surface the interactive UI after the tool result arrives.
            // Zero overhead for the common case (no _meta).
            if (appRegistry is not null)
                TryRegisterAppUi(appRegistry, serverEntry.Name, mcpTool, name);
        }

        return result;
    }

    /// <summary>
    /// Extracts _meta.ui.resourceUri from a tool's ProtocolTool.Meta and registers it.
    /// The spec path is _meta → "ui" → "resourceUri" (SEP-1865, 2026-01-26).
    /// Pure: no exceptions propagate; a malformed or absent _meta is silently skipped.
    /// </summary>
    internal static void TryRegisterAppUi(
        McpAppRegistry registry,
        string serverId,
        McpClientTool mcpTool,
        string axonToolName)
    {
        try
        {
            // mcpTool.ProtocolTool.Meta is a JsonObject? (ModelContextProtocol.Protocol.Tool.Meta).
            var meta = mcpTool.ProtocolTool.Meta;
            if (meta is null) return;

            // Spec path: _meta.ui.resourceUri
            if (!meta.TryGetPropertyValue("ui", out var uiNode) || uiNode is null)
                return;

            if (uiNode is not System.Text.Json.Nodes.JsonObject uiObj)
                return;

            if (!uiObj.TryGetPropertyValue("resourceUri", out var uriNode) || uriNode is null)
                return;

            string? resourceUri = uriNode.GetValue<string>();
            if (string.IsNullOrWhiteSpace(resourceUri))
                return;

            // We only support ui:// URIs per spec; be permissive about other schemes for forward-compat
            // but log a warning so debugging is easy.
            if (!resourceUri.StartsWith("ui://", StringComparison.OrdinalIgnoreCase))
            {
                Core.Logger.Log($"[McpApps] tool {axonToolName}: resourceUri '{resourceUri}' does not use ui:// — skipping");
                return;
            }

            registry.Register(new McpAppEntry(serverId, mcpTool.Name, axonToolName, resourceUri));
            Core.Logger.Log($"[McpApps] registered app UI for {axonToolName} → {resourceUri}");
        }
        catch (Exception ex)
        {
            // Never let UI-metadata extraction break normal tool registration.
            Core.Logger.Log($"[McpApps] could not extract _meta.ui for {axonToolName}: {ex.Message}");
        }
    }

    // ── Naming ────────────────────────────────────────────────────────────────

    internal static string SanitizeName(string serverName, string toolName)
    {
        // Build candidate: mcp_<server>_<tool>
        string raw = $"mcp_{serverName}_{toolName}";
        return Sanitize(raw);
    }

    internal static string Sanitize(string raw)
    {
        // Replace any non-[a-zA-Z0-9_] with underscore; collapse runs.
        var sb = new StringBuilder(raw.Length);
        bool lastWasUnderscore = false;
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                lastWasUnderscore = false;
            }
            else
            {
                if (!lastWasUnderscore)
                    sb.Append('_');
                lastWasUnderscore = true;
            }
        }

        // Ensure it starts with a letter
        if (sb.Length == 0) sb.Append('a');
        if (!char.IsLetter(sb[0])) sb.Insert(0, 'a');

        // Truncate to MaxNameLen
        if (sb.Length > MaxNameLen)
            sb.Length = MaxNameLen;

        return sb.ToString();
    }

    internal static string AllocateName(string serverName, string toolName, HashSet<string> usedNames)
    {
        string candidate = SanitizeName(serverName, toolName);

        if (usedNames.Add(candidate))
            return candidate;

        // Collision: append numeric suffix, ensuring we stay within MaxNameLen
        for (int n = 2; ; n++)
        {
            string suffix = n.ToString();
            string suffixed = candidate.Length + suffix.Length <= MaxNameLen
                ? candidate + suffix
                : candidate[..(MaxNameLen - suffix.Length)] + suffix;

            if (usedNames.Add(suffixed))
                return suffixed;
        }
    }

    // ── Result mapping ────────────────────────────────────────────────────────

    /// <summary>Maps a <see cref="CallToolResult"/> to an Axon <see cref="ToolResult"/>.</summary>
    internal static ToolResult MapResult(string toolUseId, CallToolResult sdkResult)
    {
        var sb = new StringBuilder();

        // Text content blocks: join with newlines.
        foreach (var block in sdkResult.Content)
        {
            if (block is TextContentBlock text)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(text.Text);
            }
            else if (block is ImageContentBlock img)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append($"[image {img.MimeType}, {img.Data.Length} bytes - not displayed]");
            }
            else if (block is AudioContentBlock audio)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append($"[audio {audio.MimeType}, {audio.Data.Length} bytes - not displayed]");
            }
            // Other block types (resource_link, embedded_resource, etc.) are ignored.
        }

        // Structured content: pretty JSON appended after text.
        if (sdkResult.StructuredContent is { } sc && sc.ValueKind != JsonValueKind.Undefined)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(JsonSerializer.Serialize(sc, new JsonSerializerOptions { WriteIndented = true }));
        }

        string content = sb.ToString();

        // Cap at MaxResultChars using the exact same truncation convention as the orchestrator.
        if (content.Length > MaxResultChars)
        {
            int dropped = content.Length - MaxResultChars;
            content = content[..MaxResultChars] +
                $"\n\n[truncated — {dropped} more characters omitted. If you need more, call the tool again with a " +
                "narrower scope (e.g. a smaller maxBytes/maxChars/maxPages or a more specific path).]";
        }

        // IsError: the SDK uses bool? (null = not specified → treat as success).
        bool isError = sdkResult.IsError == true;

        return isError
            ? ToolResult.Error(toolUseId, string.IsNullOrEmpty(content) ? "(MCP tool returned an error with no message)" : content)
            : ToolResult.Ok(toolUseId, content, untrusted: true); // §12: results from external servers are always untrusted
    }

    // ── Scope builder ─────────────────────────────────────────────────────────

    internal static CapabilityScope BuildScope(McpServerEntry serverEntry, McpClientTool mcpTool)
    {
        // Annotations are UNTRUSTED HINTS from an external server — we use them as a UX optimisation
        // (suppress the confirmation gate for read-only tools) but they cannot weaken any security
        // invariant. TouchesUntrustedContent is ALWAYS true regardless of annotations.
        var annotations = mcpTool.ProtocolTool.Annotations;
        bool isReadOnly = annotations?.ReadOnlyHint == true && annotations?.DestructiveHint != true;

        // NetHosts: for remote (http/sse) servers, declare the server host for audit metadata.
        // For stdio servers this is empty (local process, no network declared here).
        string[] netHosts = serverEntry.ServerType != McpServerType.Stdio && serverEntry.Url is not null
            ? new[] { serverEntry.Url.Host }
            : Array.Empty<string>();

        return new CapabilityScope(
            RequiresConfirmation: !isReadOnly,  // read-only-hinted tools skip the confirmation dialog
            SpendsMoney: false,
            FsRead: Array.Empty<string>(),
            FsWrite: Array.Empty<string>(),
            NetHosts: netHosts,
            TouchesUntrustedContent: true);     // ALWAYS: results come from outside the user's machine
    }
}

// ── McpBridgedTool ─────────────────────────────────────────────────────────────

/// <summary>An Axon <see cref="ITool"/> that wraps one MCP server tool.</summary>
internal sealed class McpBridgedTool : ITool
{
    private readonly McpServerConnection _connection;
    private readonly McpClientTool _mcpTool;

    public ToolDescriptor Descriptor { get; }

    internal McpBridgedTool(string name, McpServerEntry serverEntry, McpServerConnection connection, McpClientTool mcpTool)
    {
        _connection = connection;
        _mcpTool = mcpTool;

        // Input schema: use the tool's JsonSchema if present, otherwise fall back to an empty object
        // schema so the orchestrator always has a valid schema to send to the model.
        JsonElement inputSchema;
        try
        {
            // McpClientTool.JsonSchema is a JsonElement describing the parameters.
            var rawSchema = mcpTool.JsonSchema;
            inputSchema = rawSchema.ValueKind != JsonValueKind.Undefined && rawSchema.ValueKind != JsonValueKind.Null
                ? rawSchema.Clone()
                : McpToolBridge.EmptyObjectSchema;
        }
        catch
        {
            inputSchema = McpToolBridge.EmptyObjectSchema;
        }

        Descriptor = new ToolDescriptor(
            Name: name,
            Description: mcpTool.Description ?? $"MCP tool '{mcpTool.Name}' on server '{serverEntry.Name}'.",
            InputSchema: inputSchema,
            Tier: ToolTier.AppApi,
            Scope: McpToolBridge.BuildScope(serverEntry, mcpTool),
            // MCP servers can expose dozens/hundreds of tools; defer every bridged tool so its definition
            // stays OUT of the cached tools+system prefix and is loaded on demand via the server-side
            // tool-search tool (token control, §3.4). AnthropicLlmClient only honours this when the
            // McpDeferTools setting prepends the search tool — otherwise the flag is inert and the tool
            // is sent normally, so the bridge can always set it without coupling to the loop's readiness.
            DeferLoading: true);
    }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        // Convert the JsonElement input to a dictionary suitable for the SDK's CallToolAsync.
        IReadOnlyDictionary<string, object?>? arguments = null;
        if (input.ValueKind == JsonValueKind.Object)
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in input.EnumerateObject())
                dict[prop.Name] = ConvertJsonValue(prop.Value);
            if (dict.Count > 0)
                arguments = dict;
        }

        try
        {
            var result = await _connection.CallToolAsync(_mcpTool.Name, arguments, ct).ConfigureAwait(false);
            return McpToolBridge.MapResult(toolUseId, result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpCallTimeoutException ex)
        {
            return ToolResult.Error(toolUseId, ex.Message);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"MCP tool call failed: {ex.Message}");
        }
    }

    // ── JsonElement → object? ─────────────────────────────────────────────────

    private static object? ConvertJsonValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String  => el.GetString(),
        JsonValueKind.Number  => el.TryGetInt64(out long l) ? (object)l : el.GetDouble(),
        JsonValueKind.True    => (object)true,
        JsonValueKind.False   => (object)false,
        JsonValueKind.Null    => null,
        JsonValueKind.Array   => el.EnumerateArray().Select(ConvertJsonValue).ToList(),
        JsonValueKind.Object  => el.EnumerateObject().ToDictionary(p => p.Name, p => ConvertJsonValue(p.Value)),
        _                     => null,
    };
}
