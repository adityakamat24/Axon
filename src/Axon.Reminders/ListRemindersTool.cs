using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// The <c>list_reminders</c> tool: reports the upcoming (not-yet-fired) reminders with their local fire
/// times. Read-only (tier-0 perception) — no gate. The text is user-authored, so it is clean (not untrusted).
/// </summary>
public sealed class ListRemindersTool : ITool
{
    public const string ToolName = "list_reminders";

    private readonly ReminderManager _manager;

    public ListRemindersTool(ReminderManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "List the user's upcoming reminders and timers (what they are and when they'll fire). Use this " +
                "when the user asks \"what reminders do I have?\", \"any timers running?\", or before cancelling one.",
            InputSchema: JsonDocument.Parse("""
                { "type": "object", "properties": {} }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor { get; }

    /// <inheritdoc />
    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            IReadOnlyList<ReminderRecord> pending = await _manager.ListPendingAsync(ct).ConfigureAwait(false);
            if (pending.Count == 0)
                return ToolResult.Ok(toolUseId, "No upcoming reminders.");

            var now = DateTime.UtcNow;
            var sb = new StringBuilder();
            sb.Append(pending.Count).Append(pending.Count == 1 ? " upcoming reminder:" : " upcoming reminders:");
            foreach (ReminderRecord r in pending)
            {
                sb.Append("\n• ").Append(r.Text).Append(" — ").Append(ReminderManager.DescribeWhen(r.DueUtc, now));
                // Show recurrence description for recurring reminders.
                string effectiveRecur = !string.IsNullOrEmpty(r.Recur) ? r.Recur : r.RecurDaily ? "daily" : "";
                if (!string.IsNullOrEmpty(effectiveRecur))
                {
                    var (rule, _) = RecurrenceRule.TryParse(effectiveRecur);
                    if (rule != null) sb.Append($" ({rule.Describe()})");
                }
            }
            return ToolResult.Ok(toolUseId, sb.ToString());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"list_reminders failed: {ex.Message}");
        }
    }
}
