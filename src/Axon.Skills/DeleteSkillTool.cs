using System.Text.Json;
using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// The <c>delete_skill</c> META-TOOL — the third lifecycle verb alongside <see cref="CreateSkillTool"/> and
/// <see cref="UpdateSkillTool"/>. Removes a skill the user no longer wants (or one that was created in error),
/// relaying to <see cref="SkillManager.DeleteSkillAsync"/>: it deletes the persisted row (so the skill won't
/// reload on next startup) and unregisters the live tool (so it's no longer callable this session).
///
/// <para>Unlike create/update, deletion runs NO code and spends nothing, so there is no rich manager-side
/// approval. Because it removes a saved capability, the tool DOES set
/// <see cref="CapabilityScope.RequiresConfirmation"/> = true, so the §12 gate asks the user to confirm before a
/// skill is destroyed. It declares the skills workspace as its <see cref="CapabilityScope.FsWrite"/> (⇒
/// readiness-gated, like its siblings). Lives in <c>Axon.Skills</c> (Core + Storage only) — offline-testable.</para>
/// </summary>
public sealed class DeleteSkillTool : ITool
{
    /// <summary>The exact tool name the model calls and the gate/audit records reference.</summary>
    public const string ToolName = "delete_skill";

    private readonly SkillManager _manager;

    public DeleteSkillTool(SkillManager manager, string skillsWorkspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Use this to remove a skill that is wrong, broken, or no longer needed — e.g. \"delete the " +
                "old_converter skill\", \"remove that skill, it doesn't work\". Provide the skill's exact name. " +
                "It deletes the skill and unregisters it (the user is asked to confirm first). Reversible by " +
                "creating it again.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": {
                      "type": "string",
                      "description": "The exact name of the skill to delete (e.g. png_to_jpg)."
                    }
                  },
                  "required": ["name"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            // Confirm before destroying a saved capability; FsWrite = workspace ⇒ readiness-gated like create/update.
            Scope: new CapabilityScope(
                RequiresConfirmation: true,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: new[] { skillsWorkspaceRoot },
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false));
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor { get; }

    /// <inheritdoc />
    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? name = ReadString(input, "name");
        if (string.IsNullOrWhiteSpace(name))
            return ToolResult.Error(toolUseId, "delete_skill requires the 'name' of the skill to delete.");

        try
        {
            string outcome = await _manager.DeleteSkillAsync(name, ct).ConfigureAwait(false);
            return ToolResult.Ok(toolUseId, outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"delete_skill failed: {ex.Message}");
        }
    }

    private static string? ReadString(JsonElement input, string name)
    {
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty(name, out JsonElement v) &&
            v.ValueKind == JsonValueKind.String)
        {
            string? s = v.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        return null;
    }
}
