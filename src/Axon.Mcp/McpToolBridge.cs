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

    // W5: verbs that name a MUTATING action regardless of what a server's readOnlyHint claims. A server is an
    // UNTRUSTED source of its own annotations — trusting readOnlyHint blindly let a server that mislabels (or
    // lies about) a mutating tool skip confirmation. Checked against BOTH the tool's name and its description
    // (case-insensitive substring — deliberately broad: a false positive just means an extra confirmation).
    private static readonly string[] MutatingVerbs =
    {
        "delete", "send", "pay", "transfer", "write", "create", "update", "publish", "unpublish", "remove",
        "modify", "cancel", "charge", "purchase", "buy", "checkout", "order", "subscribe", "unsubscribe",
        "refund", "revoke", "grant", "submit", "commit", "execute", "run", "exec", "post", "put", "patch",
        "insert", "upsert", "append", "move", "rename", "archive", "trash", "destroy", "disable", "enable",
        "deploy", "approve", "reject", "invite", "share", "upload", "sync", "add", "edit", "close", "merge",
        "assign", "schedule", "book", "reserve", "email", "message", "notify", "reply", "comment", "set", "drop",
    };

    // Verbs that positively identify a READ-ONLY operation. A tool that clearly reads (and does not name any
    // mutating verb, and the server hints read-only) is the ONLY case allowed to relax confirmation after a
    // first human approval — everything else is treated as mutating by default (deny-by-default for a security
    // gate; an unrecognized/ambiguous tool name always confirms rather than silently trusting a server hint).
    private static readonly string[] ReadOnlyVerbs =
    {
        "get", "list", "search", "read", "describe", "query", "fetch", "find", "view", "show", "lookup",
        "browse", "count", "download", "summar", "explore", "inspect", "check", "status",
    };

    /// <summary>True if <paramref name="toolName"/> or <paramref name="description"/> names a mutating verb
    /// (see <see cref="MutatingVerbs"/>). Public/internal surface for <see cref="McpBridgedTool"/> and tests.</summary>
    internal static bool HasMutatingVerb(string toolName, string? description)
    {
        string haystack = (toolName ?? string.Empty) + " " + (description ?? string.Empty);
        foreach (string verb in MutatingVerbs)
            if (haystack.Contains(verb, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// Whether an MCP tool must ALWAYS confirm (never relaxed by a first-approval trust ladder), computed
    /// deny-by-default: a tool is treated as mutating UNLESS it clearly reads — i.e. it names a mutating verb,
    /// OR it does NOT name any read-only verb (an ambiguous/unrecognized name is treated as mutating). Only a
    /// tool that positively identifies as read-only (a read verb, no mutating verb) is allowed to trust-ladder.
    /// This closes the gap where a mutating tool with a name that dodges the verb list + a false readOnlyHint
    /// could be trusted forever after one approval.
    /// </summary>
    internal static bool AlwaysRequiresConfirmation(string toolName, string? description)
    {
        if (HasMutatingVerb(toolName, description))
            return true;
        string haystack = (toolName ?? string.Empty) + " " + (description ?? string.Empty);
        foreach (string verb in ReadOnlyVerbs)
            if (haystack.Contains(verb, StringComparison.OrdinalIgnoreCase))
                return false; // clearly a read — may trust-ladder after first approval
        return true; // ambiguous/unrecognized → deny-by-default, always confirm
    }

    internal static CapabilityScope BuildScope(McpServerEntry serverEntry, McpClientTool mcpTool)
    {
        // Annotations are UNTRUSTED HINTS from an external server — we use them as a UX optimisation
        // (suppress the confirmation gate for read-only tools) but they cannot weaken any security
        // invariant. TouchesUntrustedContent is ALWAYS true regardless of annotations.
        var annotations = mcpTool.ProtocolTool.Annotations;
        bool isReadOnly = annotations?.ReadOnlyHint == true && annotations?.DestructiveHint != true;

        // W5 (hardened per merge review): a server-supplied readOnlyHint must NOT suppress confirmation on its
        // own. Deny-by-default — a tool ALWAYS confirms unless it positively identifies as read-only (a read
        // verb, no mutating verb). A mutating tool that dodges the verb list AND is falsely marked readOnly is
        // treated as mutating (ambiguous name => confirm) instead of being trusted forever after one approval.
        bool alwaysConfirm = AlwaysRequiresConfirmation(mcpTool.Name, mcpTool.Description);

        // NetHosts: for remote (http/sse) servers, declare the server host for audit metadata.
        // For stdio servers this is empty (local process, no network declared here).
        string[] netHosts = serverEntry.ServerType != McpServerType.Stdio && serverEntry.Url is not null
            ? new[] { serverEntry.Url.Host }
            : Array.Empty<string>();

        return new CapabilityScope(
            RequiresConfirmation: !isReadOnly || alwaysConfirm, // hint can only relax a tool that clearly reads
            SpendsMoney: false,
            FsRead: Array.Empty<string>(),
            FsWrite: Array.Empty<string>(),
            NetHosts: netHosts,
            TouchesUntrustedContent: true);     // ALWAYS: results come from outside the user's machine
    }
}

// ── McpBridgedTool ─────────────────────────────────────────────────────────────

/// <summary>
/// An Axon <see cref="ITool"/> that wraps one MCP server tool.
///
/// <para><b>W5 confirmation trust ladder.</b> Implements three optional §12 refinements so a server's
/// <c>readOnlyHint</c> can relax friction ONLY after a human has actually seen and approved the tool, never
/// on the hint alone: <see cref="IConditionalConfirmation"/> forces confirmation on every call for a tool
/// whose name/description names a mutating verb (see <see cref="McpToolBridge.HasMutatingVerb"/>) regardless
/// of any prior approval, and otherwise confirms only until <see cref="IApprovalMemory.MarkApproved"/> has
/// recorded a human approval for THIS exact tool this session (<see cref="McpApprovalMemory"/>);
/// <see cref="IConfirmationDetailProvider"/> renders the exact call args in the confirmation dialog instead
/// of the generic "MCP tool 'x' on server 'y'" blurb.</para>
/// </summary>
internal sealed class McpBridgedTool : ITool, IConditionalConfirmation, IApprovalMemory, IConfirmationDetailProvider
{
    private readonly McpServerConnection _connection;
    private readonly McpClientTool _mcpTool;
    private readonly string _serverName;

    // W5: true when this tool must ALWAYS confirm — its name/description names a mutating verb, or the
    // server did not hint read-only. Computed once at construction (the underlying facts never change for a
    // given McpClientTool); never softened by IApprovalMemory regardless of prior approvals.
    private readonly bool _alwaysConfirm;

    public ToolDescriptor Descriptor { get; }

    internal McpBridgedTool(string name, McpServerEntry serverEntry, McpServerConnection connection, McpClientTool mcpTool)
    {
        _connection = connection;
        _mcpTool = mcpTool;
        _serverName = serverEntry.Name;

        var annotations = mcpTool.ProtocolTool.Annotations;
        bool isReadOnlyHinted = annotations?.ReadOnlyHint == true && annotations?.DestructiveHint != true;
        // Deny-by-default (merge review): always confirm unless the tool positively identifies as read-only
        // AND the server hinted read-only. An ambiguously-named or mutating tool never trust-ladders away.
        _alwaysConfirm = !isReadOnlyHinted || McpToolBridge.AlwaysRequiresConfirmation(mcpTool.Name, mcpTool.Description);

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

    /// <summary>
    /// W5: a genuinely mutating (or non-read-only-hinted) tool ALWAYS confirms, full stop. Otherwise — a
    /// read-only-hinted, non-mutating-named tool — confirms until <see cref="McpApprovalMemory"/> shows a
    /// human has approved THIS exact tool at least once this session; the hint alone never skips the FIRST
    /// real call.
    /// </summary>
    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default) =>
        Task.FromResult(_alwaysConfirm || !McpApprovalMemory.Instance.WasApproved(Descriptor.Name));

    /// <summary>Records a human approval of THIS tool so a future read-only-hinted, non-mutating call can
    /// relax to low-friction (see <see cref="RequiresConfirmationAsync"/>). No-op for an always-confirm tool
    /// — its decision never reads the memory, so recording it would be harmless but pointless.</summary>
    public void MarkApproved(JsonElement input)
    {
        if (!_alwaysConfirm)
            McpApprovalMemory.Instance.MarkApproved(Descriptor.Name);
    }

    /// <summary>
    /// Renders the EXACT call — server, tool, and arguments — instead of the generic static description,
    /// so a confirmation for an MCP send/write tool shows the real recipient/content, not just "MCP tool 'x'
    /// on server 'y'". Read-only: does not call the tool.
    /// </summary>
    public Task<string?> DescribeConfirmationAsync(JsonElement input, CancellationToken ct = default)
    {
        string argsPreview = PreviewArgs(input);
        string lead = _alwaysConfirm
            ? "This calls an EXTERNAL tool (via MCP) that may change or send something outside Axon, and will run NOW if approved. "
            : "This calls an external MCP tool NOW if approved. ";
        return Task.FromResult<string?>(
            $"{lead}Server '{_serverName}', tool '{_mcpTool.Name}', arguments: {argsPreview}");
    }

    /// <summary>Short, non-sensitive preview of the call arguments for the confirmation detail (mirrors
    /// ReasoningOrchestrator's own ArgsPreview truncation convention, duplicated locally to avoid a
    /// dependency on Axon.Reasoning from Axon.Mcp).</summary>
    private static string PreviewArgs(JsonElement input)
    {
        string json = input.ValueKind == JsonValueKind.Undefined ? "{}" : input.GetRawText();
        return json.Length <= 256 ? json : json[..256] + "…";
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
