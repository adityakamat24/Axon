using System.Text.Json;
using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// The <c>cancel_reminder</c> tool: cancels pending reminders — those whose text matches a query, or ALL of
/// them. The user asking is the authorization (and a reminder is low-stakes), so it needs no confirmation;
/// <see cref="ReminderManager.CancelAsync"/> audits the cancel. Empty scope ⇒ not dangerous ⇒ no readiness gate.
/// </summary>
public sealed class CancelReminderTool : ITool
{
    public const string ToolName = "cancel_reminder";

    private readonly ReminderManager _manager;

    public CancelReminderTool(ReminderManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Cancel upcoming reminders/timers. Pass 'query' with words from the reminder to cancel the matching " +
                "one(s) (e.g. query \"mom\" cancels \"call mom\"); or set 'all' to true to clear every pending " +
                "reminder. If unsure which one the user means, call list_reminders first.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": {
                      "type": "string",
                      "description": "Words from the reminder text to cancel (case-insensitive substring match)."
                    },
                    "all": {
                      "type": "boolean",
                      "description": "True to cancel ALL pending reminders. When true, 'query' is ignored."
                    }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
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
        bool all = ReadBool(input, "all");
        string? query = ReadString(input, "query");

        if (!all && string.IsNullOrWhiteSpace(query))
            return ToolResult.Error(toolUseId, "cancel_reminder needs 'query' (which reminder) or 'all'=true.");

        try
        {
            int removed = await _manager.CancelAsync(query, all, ct).ConfigureAwait(false);
            string outcome = removed switch
            {
                0 => all ? "There were no reminders to cancel." : $"I didn't find a reminder matching \"{query}\".",
                1 => "Cancelled it.",
                _ => $"Cancelled {removed} reminders.",
            };
            return ToolResult.Ok(toolUseId, outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"cancel_reminder failed: {ex.Message}");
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
