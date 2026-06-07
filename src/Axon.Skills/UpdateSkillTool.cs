using System.Text.Json;
using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// The <c>update_skill</c> META-TOOL — the EDIT counterpart of <see cref="CreateSkillTool"/>. When the user
/// wants to CHANGE a skill that already exists ("make that skill also …", "fix the skill so it …"), the model
/// calls this with the skill's exact <c>name</c> and a plain-language <c>change</c>, and it relays straight to
/// <see cref="SkillManager.EditSkillAsync"/>, which owns the resolve → re-synthesize → re-approve (new code +
/// old→new permissions) → sandbox-test → re-pin → upsert-in-place → swap-live-tool lifecycle (fail-closed:
/// a failed edit leaves the existing skill untouched).
///
/// <para>Descriptor decisions mirror <see cref="CreateSkillTool"/> exactly: a neutral input shape (no reserved
/// path-field names, so the §12 enforcer doesn't (mis)confine it), an honest <see cref="CapabilityScope.FsWrite"/>
/// = the skills workspace root (⇒ <see cref="CapabilityScope.IsDangerous"/> ⇒ readiness-gated), and
/// <see cref="CapabilityScope.RequiresConfirmation"/> = false because the RICH replacement approval is raised by
/// the manager (the bare tool-call confirm would double-prompt). Lives in <c>Axon.Skills</c> (Core + Storage
/// only) so it stays fully offline-testable.</para>
/// </summary>
public sealed class UpdateSkillTool : ITool
{
    /// <summary>The exact tool name the model calls and the gate/audit records reference.</summary>
    public const string ToolName = "update_skill";

    private readonly SkillManager _manager;

    /// <param name="manager">The lifecycle owner this tool relays to.</param>
    /// <param name="skillsWorkspaceRoot">
    /// The skills workspace root the tool honestly declares as its <see cref="CapabilityScope.FsWrite"/> scope
    /// (editing re-writes the skill + review files there), which makes the tool readiness-gated like create_skill.
    /// </param>
    public UpdateSkillTool(SkillManager manager, string skillsWorkspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Use this to CHANGE an existing skill you previously created — e.g. \"make the jpg converter keep " +
                "the original too\", \"fix that skill so it handles spaces in paths\". Provide the skill's exact " +
                "name and a clear description of the change. It re-writes the skill, shows the user the new code " +
                "and permissions to approve (as a replacement), tests it in the sandbox, and — only on approval + " +
                "a passing test — swaps in the new version (the old one stays if anything fails). Do NOT call " +
                "create_skill to modify something that already exists; use this. (Skills are HEADLESS — they " +
                "can't open windows, apps, or terminals; don't try to make one do that, whether creating or editing.)",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": {
                      "type": "string",
                      "description": "The exact name of the existing skill to edit (e.g. open_claude_code)."
                    },
                    "change": {
                      "type": "string",
                      "description": "A clear, self-contained description of the change to make to the skill."
                    }
                  },
                  "required": ["name", "change"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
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
        string? change = ReadString(input, "change");
        if (string.IsNullOrWhiteSpace(name))
            return ToolResult.Error(toolUseId, "update_skill requires the 'name' of the skill to edit.");
        if (string.IsNullOrWhiteSpace(change))
            return ToolResult.Error(toolUseId, "update_skill requires a non-empty 'change' description.");

        try
        {
            string outcome = await _manager.EditSkillAsync(name, change, ct).ConfigureAwait(false);
            return ToolResult.Ok(toolUseId, outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"update_skill failed: {ex.Message}");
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
