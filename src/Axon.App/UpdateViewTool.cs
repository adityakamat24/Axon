using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// The <c>update_view</c> tool — cheap iteration path for LIVE boards. Supports two modes:
/// <list type="bullet">
///   <item><b>ops</b>: RFC 6902 patch array applied to the current board spec.</item>
///   <item><b>bind + data</b>: directly replaces a data key in the runtime's data document.</item>
/// </list>
/// Both paths post a shell message that causes the JS renderer to update in place. Errors
/// are returned as the tool result — the model reads them and self-corrects.
/// </summary>
public sealed class UpdateViewTool : ITool
{
    public const string ToolName = "update_view";
    private readonly Func<string> _getBoardId;

    /// <summary>
    /// Creates an <see cref="UpdateViewTool"/>.
    /// </summary>
    /// <param name="getBoardId">
    /// Returns the id (normalized name) of the currently displayed board so the tool
    /// can locate its <see cref="BoardRuntime"/> in <see cref="BoardRuntimeRegistry"/>.
    /// </param>
    public UpdateViewTool(Func<string> getBoardId)
    {
        ArgumentNullException.ThrowIfNull(getBoardId);
        _getBoardId = getBoardId;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Cheaply update the CURRENT live board without re-rendering it from scratch. " +
                "Two modes: " +
                "(1) ops=[RFC6902 patch array] — patch the current board's spec (e.g. add/replace/remove components or sources); " +
                "(2) bind=\"key\" + data={...} — replace a data key in the board's live data document directly. " +
                "The board must already be shown (via show_view with a spec). " +
                "Errors are returned as the tool result — self-correct and retry.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "ops": {
                      "type": "array",
                      "description": "RFC 6902 patch operations ([{op,path,value},...]) applied to the current board spec. Supported ops: add, replace, remove."
                    },
                    "bind": {
                      "type": "string",
                      "description": "Data key to replace directly (e.g. \"prices\"). Requires 'data'."
                    },
                    "data": {
                      "type": "object",
                      "description": "New value for the 'bind' key in the live data document."
                    }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return Task.FromResult(ToolResult.Error(toolUseId, "update_view requires a JSON object input."));

        string boardId = _getBoardId();
        var runtime = BoardRuntimeRegistry.Get(boardId);
        if (runtime is null)
            return Task.FromResult(ToolResult.Error(toolUseId,
                $"No live board runtime found for '{boardId}'. " +
                "Use show_view with a spec first, then update_view."));

        // ── ops path ──────────────────────────────────────────────────────────────
        if (input.TryGetProperty("ops", out var opsEl) &&
            opsEl.ValueKind == JsonValueKind.Array)
        {
            var (newSpec, errors) = runtime.ApplyPatch(opsEl);
            if (errors.Count > 0)
                return Task.FromResult(ToolResult.Error(toolUseId,
                    $"Spec patch failed — fix these errors and retry: {string.Join("; ", errors)}"));

            return Task.FromResult(ToolResult.Ok(toolUseId,
                "Spec patched and pushed to the board."));
        }

        // ── bind/data path ────────────────────────────────────────────────────────
        if (input.TryGetProperty("bind", out var bindEl) &&
            bindEl.ValueKind == JsonValueKind.String)
        {
            string bind = bindEl.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(bind))
                return Task.FromResult(ToolResult.Error(toolUseId,
                    "update_view: 'bind' must be a non-empty string."));

            if (!input.TryGetProperty("data", out var dataEl))
                return Task.FromResult(ToolResult.Error(toolUseId,
                    "update_view: 'data' is required when 'bind' is specified."));

            // Post {type:"data", bind, data} directly to the shell.
            string msg = System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "data",
                bind,
                data = dataEl
            });
            // The runtime exposes the postToShell action as internal; we call a helper.
            runtime.PostDataToShell(bind, dataEl);
            return Task.FromResult(ToolResult.Ok(toolUseId,
                $"Data key '{bind}' updated and pushed to the board."));
        }

        return Task.FromResult(ToolResult.Error(toolUseId,
            "update_view requires either 'ops' (RFC6902 array) or 'bind'+'data'."));
    }
}
