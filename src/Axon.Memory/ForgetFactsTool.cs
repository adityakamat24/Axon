using System.Text.Json;
using Axon.Core;

namespace Axon.Memory;

/// <summary>
/// The <c>forget_facts</c> tool: deletes stored user memories (the right-to-be-forgotten verb). Like the skill
/// meta-tools, the RICH confirmation is owned by the manager (<see cref="MemoryManager.ForgetAsync"/> raises a
/// gate request showing the count + first items), so this tool's descriptor sets
/// <see cref="CapabilityScope.RequiresConfirmation"/> = false to avoid a double prompt. It touches only the
/// app's memory DB (no filesystem/network/money) ⇒ not dangerous ⇒ no readiness gate. The deletion is audited.
/// </summary>
public sealed class ForgetFactsTool : ITool
{
    public const string ToolName = "forget_facts";

    private readonly MemoryManager _manager;

    public ForgetFactsTool(MemoryManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Delete things you've remembered about the user. Provide a query to forget matching notes (e.g. " +
                "\"music\"), or set all=true to forget EVERYTHING you've stored about them. The user is asked to " +
                "confirm before anything is deleted. Use when the user says \"forget that\", \"forget what I told " +
                "you about X\", or \"forget everything about me\".",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": {
                      "type": "string",
                      "description": "Search terms selecting which notes to forget. Ignored when all=true."
                    },
                    "all": {
                      "type": "boolean",
                      "description": "True to forget every stored note about the user (right-to-be-forgotten). Default false."
                    }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            // RequiresConfirmation stays false: the manager owns the richer "what will be deleted" confirmation,
            // so gating here too would prompt twice (same pattern as create/update/delete_skill). No FsWrite/
            // money ⇒ not dangerous ⇒ registers without the readiness gate.
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false));
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor { get; }

    /// <inheritdoc />
    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = ReadString(input, "query");
        bool all = ReadBool(input, "all");

        if (!all && string.IsNullOrWhiteSpace(query))
            return ToolResult.Error(toolUseId, "forget_facts needs a 'query' (what to forget) or all=true.");

        try
        {
            int removed = await _manager.ForgetAsync(query, all, ct).ConfigureAwait(false);
            string outcome = removed switch
            {
                0 => "Nothing was forgotten (no match, or you didn't confirm).",
                1 => "Forgot that.",
                _ => $"Forgot {removed} notes.",
            };
            return ToolResult.Ok(toolUseId, outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"forget_facts failed: {ex.Message}");
        }
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool ReadBool(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.True;
}
