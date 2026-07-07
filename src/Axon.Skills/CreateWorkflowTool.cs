using System.Text.Json;
using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// The <c>create_workflow</c> META-TOOL — the CREATE path for WORKFLOW skills (saved routines that orchestrate
/// Axon's existing tools). When the user asks to "make a skill / save a routine" for a repeatable multi-step
/// task that chains tools the model ALREADY has (calendar + news + a board, a research flow, an end-of-day
/// wrap-up), the model calls this with a short <c>name</c>, a <c>description</c> (when to run it — this becomes
/// the trigger), and the <c>instruction</c> (the numbered steps). It relays to
/// <see cref="SkillManager.CreateWorkflowAsync"/>, which dedupes, guards the name, pins + human-approves the
/// routine, and registers it as a callable <see cref="WorkflowSkillTool"/>.
///
/// <para>Unlike <see cref="CreateSkillTool"/>, a workflow runs NO code and writes NO files, so this tool's scope
/// is read-only (not dangerous, no readiness gate). <see cref="CapabilityScope.RequiresConfirmation"/> is false:
/// the manager raises the richer approval (the full routine steps), so gating here would double-prompt.</para>
/// </summary>
public sealed class CreateWorkflowTool : ITool
{
    /// <summary>The exact tool name the model calls and the audit/gate records reference.</summary>
    public const string ToolName = "create_workflow";

    private readonly SkillManager _manager;

    public CreateWorkflowTool(SkillManager manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Save a reusable ROUTINE the user can trigger later by saying its name — a multi-step task that " +
                "chains tools you ALREADY have (e.g. \"standup prep\" = show my calendar today + top news + a " +
                "briefing board; \"wind down\" = tomorrow's events + set my morning briefing). Use this when the " +
                "user says \"make a skill / save this as a routine / do this every time I ask\" AND the task is a " +
                "sequence of your normal tool calls (NOT low-level code — for a file/format transform or an API " +
                "you have no tool for, use create_skill instead). Args: 'name' (short, e.g. 'standup prep'), " +
                "'description' (when to run it — this is how you'll recognize the trigger later), 'instruction' " +
                "(the numbered steps, referencing your tools; use {placeholders} for any parameters). The user " +
                "approves the routine once; afterwards saying its name runs it, each step still confirmed as usual. $0.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Short routine name, e.g. 'standup prep'." },
                    "description": { "type": "string", "description": "When to run it / what it does — becomes the trigger the model matches later." },
                    "instruction": { "type": "string", "description": "The numbered steps to perform, referencing your existing tools. Use {placeholders} for parameters." }
                  },
                  "required": ["name", "description", "instruction"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            // Read-only: it saves a directive, runs no code, writes no files. The manager owns the rich approval.
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? name = ReadString(input, "name");
        string? description = ReadString(input, "description");
        string? instruction = ReadString(input, "instruction");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(instruction))
            return ToolResult.Error(toolUseId, "create_workflow needs 'name', 'description', and 'instruction'.");

        try
        {
            SkillOutcome outcome = await _manager.CreateWorkflowAsync(name!, description!, instruction!, ioSignature: null, ct).ConfigureAwait(false);
            // Only a PERSISTED routine is a success; a rejected/failed outcome (invalid/reserved name, dedupe,
            // decline, save collision) maps to an ERROR result so the log shows ✗ and the model relays the reason.
            return outcome.Persisted
                ? ToolResult.Ok(toolUseId, outcome.Message)
                : ToolResult.Error(toolUseId, outcome.Message);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"create_workflow failed: {ex.Message}");
        }
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
