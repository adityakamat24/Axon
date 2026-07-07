using System.Text.Json;
using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// The <c>create_skill</c> META-TOOL (AXON_PRD.md §10.2 — the self-extending differentiator's CREATE path).
/// When Axon hits a capability no existing tool covers — proactively on a gap or on an explicit "make a
/// skill" request — the model calls this tool with a natural-language description of the capability, and it
/// relays straight to <see cref="SkillManager.CreateSkillAsync"/>, which owns the entire dedupe → synthesize
/// → human-approve (code + scope) → sandbox-test → trust-pin → persist → register lifecycle.
///
/// <para><b>Descriptor decisions (deliberate, §12-aware):</b></para>
/// <list type="bullet">
///   <item><b>Neutral input field.</b> The single input is <c>capability</c>, NOT one of the reserved
///   path-field names (<c>path/root/file/dir/source/destination/target/output/…</c>) that the
///   <see cref="ICapabilityEnforcer.EnsureWithinScope"/> would (mis)treat as a confined filesystem path —
///   so a free-text capability request passes the enforcer cleanly.</item>
///   <item><b>Honest dangerous scope ⇒ readiness-gated.</b> The tool declares
///   <see cref="CapabilityScope.FsWrite"/> = the skills workspace root (it really does write skill files +
///   review files there), which makes its scope <see cref="CapabilityScope.IsDangerous"/>. That forces it
///   through the same dangerous-tools readiness gate as any write-capable tool: <c>create_skill</c> cannot
///   register until the §12 safety substrate reports ready, exactly like a real skill.</item>
///   <item><b>No double prompt.</b> Its scope sets <see cref="CapabilityScope.RequiresConfirmation"/> =
///   false: the confirmation the user sees is the RICH one the manager raises (the full code + the exact
///   permissions + the review-file path), not a bare "run create_skill?" dialog. Gating the meta-tool
///   itself would prompt twice for one approval.</item>
/// </list>
///
/// <para>This type lives in <c>Axon.Skills</c> (Core + Storage only) and depends solely on the
/// <see cref="SkillManager"/> + Core abstractions, so it is fully offline-testable.</para>
/// </summary>
public sealed class CreateSkillTool : ITool
{
    /// <summary>The exact tool name the model calls and the audit/gate records reference.</summary>
    public const string ToolName = "create_skill";

    private readonly SkillManager _manager;

    /// <param name="manager">The lifecycle owner this tool relays to.</param>
    /// <param name="skillsWorkspaceRoot">
    /// The skills workspace root the tool honestly declares as its <see cref="CapabilityScope.FsWrite"/>
    /// scope (it writes synthesized skill + review files there), which makes the tool readiness-gated.
    /// </param>
    public CreateSkillTool(SkillManager manager, string skillsWorkspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Use this ONLY when the user needs a capability that NO existing tool or skill covers, or when " +
                "they explicitly ask you to \"make a skill\" / \"build a tool\" for a repeatable task — e.g. " +
                "\"convert all the PNGs in a folder to JPG\", \"extract the text from a PDF\". It synthesizes a " +
                "new, sandboxed skill, shows the user its exact code and permissions for approval, tests it in a " +
                "locked-down sandbox, and (only on approval + a passing test) registers it so you can call it by " +
                "name forever after. Skills are HEADLESS: they run in an isolated sandbox with no visible desktop " +
                "and can ONLY do data/file work — do NOT create a skill to open an app, open a terminal, run an " +
                "interactive command, or automate a GUI (those need launch_app and the action tools directly; a " +
                "skill that tries will silently do nothing). PREFER existing tools; if a matching skill already " +
                "exists, call THAT by name instead of creating a duplicate.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "capability": {
                      "type": "string",
                      "description": "A clear, self-contained description of the capability the skill should provide, including its expected input and output."
                    }
                  },
                  "required": ["capability"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            // FsWrite = the workspace root ⇒ IsDangerous ⇒ readiness-gated. RequiresConfirmation stays false:
            // the manager owns the richer code+scope approval, so the gate is raised there, not here.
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
        string? capability = ReadCapability(input);
        if (string.IsNullOrWhiteSpace(capability))
            return ToolResult.Error(toolUseId, "create_skill requires a non-empty 'capability' description.");

        try
        {
            SkillOutcome outcome = await _manager.CreateSkillAsync(capability, ct).ConfigureAwait(false);
            // Truthfulness: only a PERSISTED skill is a success. A rejected/failed outcome (dedupe, spend cap,
            // reserved name, decline, sandbox failure) maps to an ERROR result so the tool loop logs ✗ and the
            // model relays the real reason instead of telling the user the skill was created.
            return outcome.Persisted
                ? ToolResult.Ok(toolUseId, outcome.Message)
                : ToolResult.Error(toolUseId, outcome.Message);
        }
        catch (OperationCanceledException)
        {
            // An explicit caller cancel propagates as-is (consistent with the rest of the tool plane).
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"create_skill failed: {ex.Message}");
        }
    }

    /// <summary>Reads the required <c>capability</c> string from the tool input; null when absent/blank.</summary>
    private static string? ReadCapability(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty("capability", out JsonElement v) &&
            v.ValueKind == JsonValueKind.String)
        {
            string? s = v.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        return null;
    }
}
