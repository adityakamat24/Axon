using System.Text.Json;
using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// The <c>set_reminder</c> tool: schedules a spoken reminder/timer (AXON_PRD.md §14). The user asking is the
/// authorization, so it needs no confirmation — but <see cref="ReminderManager.SetAsync"/> audits the write.
/// It touches no filesystem/network/money (empty scope ⇒ not dangerous ⇒ no readiness gate). Returns clean,
/// user-authored text (not untrusted).
/// </summary>
public sealed class SetReminderTool : ITool
{
    public const string ToolName = "set_reminder";

    private readonly ReminderManager _manager;

    public SetReminderTool(ReminderManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Set a reminder or timer that Axon will speak aloud when it's due — e.g. \"remind me to stretch in " +
                "20 minutes\", \"set a timer for 5 minutes\", \"remind me to call mom at 6pm\". Give the WHEN in " +
                "ONE of two ways: for a relative delay use 'in_seconds' (in 20 minutes ⇒ 1200, 2 hours ⇒ 7200, a " +
                "5-minute timer ⇒ 300); for a specific clock time use 'at' as a bare time-of-day like \"3:00 PM\" " +
                "or \"15:00\" (resolved to the next time it occurs — today, or tomorrow if already past), a " +
                "weekday name like \"Friday\" or \"Friday 9:00 AM\" (resolved to the NEXT occurrence of that " +
                "weekday — a bare weekday with no time defaults to 9:00 AM; prefer this over computing a date " +
                "yourself when the user names a day of the week), or a full local date-time like " +
                "\"2026-06-03T15:00\". Prefer 'in_seconds' whenever the user says \"in …\". " +
                "Keep 'text' to the short action to remind them of (\"call mom\", \"the pasta is ready\"). " +
                "RECURRENCE: use 'recur' for repeating reminders — accepted values: \"daily\" (every day), " +
                "\"weekly:MON\" (every Monday — use SUN/MON/TUE/WED/THU/FRI/SAT), \"weekdays\" (Mon-Fri), " +
                "\"weekends\" (Sat-Sun), \"monthly:15\" (monthly on the 15th, 1-28), or a 5-field cron string " +
                "like \"cron:30 8 * * 1-5\" (8:30 AM every weekday). Examples: \"every weekday at 8:30\" → " +
                "recur=\"weekdays\", at=\"8:30\"; \"monthly on the 15th\" → recur=\"monthly:15\". " +
                "The legacy 'daily' boolean is also accepted and maps to recur=\"daily\". " +
                "SCHEDULED TASKS: set run_as_task=true to make Axon EXECUTE the text as an instruction when " +
                "it fires (a full normal turn — searching, showing boards, any tool) instead of just speaking it; " +
                "then write 'text' as the instruction itself (e.g. \"give my morning briefing: top headlines, " +
                "weather, my reminders today — shown on the canvas\").",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "text": {
                      "type": "string",
                      "description": "The short thing to remind the user about, phrased as the action (e.g. \"stretch\", \"call mom\")."
                    },
                    "in_seconds": {
                      "type": "integer",
                      "description": "Relative delay from now, in seconds. Use for \"in N minutes/hours\" and timers (20 min ⇒ 1200)."
                    },
                    "at": {
                      "type": "string",
                      "description": "Absolute local time INSTEAD of in_seconds: a bare time like \"3:00 PM\"/\"15:00\" (next occurrence), a weekday name like \"Friday\" or \"Friday 9:00 AM\" (next occurrence of that weekday, defaults to 9:00 AM with no time given), or a full local date-time \"2026-06-03T15:00\"."
                    },
                    "recur": {
                      "type": "string",
                      "description": "Recurrence rule. Accepted values: \"daily\", \"weekly:MON\" (SUN/MON/TUE/WED/THU/FRI/SAT), \"weekdays\", \"weekends\", \"monthly:15\" (day 1-28), \"cron:30 8 * * 1-5\". Examples: every weekday at 8:30 → recur=\"weekdays\", at=\"8:30\"; monthly on the 15th → recur=\"monthly:15\"."
                    },
                    "daily": {
                      "type": "boolean",
                      "description": "LEGACY shorthand for recur=\"daily\". Use 'recur' instead for new reminders."
                    },
                    "run_as_task": {
                      "type": "boolean",
                      "description": "true = when it fires, Axon EXECUTES 'text' as an instruction (a full turn with tools) instead of speaking it verbatim — for briefings and scheduled jobs. Default false (spoken reminder)."
                    }
                  },
                  "required": ["text"]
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
        string? text = ReadString(input, "text");
        if (string.IsNullOrWhiteSpace(text))
            return ToolResult.Error(toolUseId, "set_reminder requires 'text' — what to remind you about.");

        int? inSeconds = ReadInt(input, "in_seconds");
        string? at = ReadString(input, "at");
        bool daily = ReadBool(input, "daily");
        bool runAsTask = ReadBool(input, "run_as_task");
        string? recur = ReadString(input, "recur");

        // daily=true is back-compat; if recur is also provided, recur wins.
        if (string.IsNullOrWhiteSpace(recur) && daily) recur = "daily";

        try
        {
            ReminderSetOutcome outcome = await _manager.TrySetAsync(text, inSeconds, at, daily: false, runAsTask, recur, ct).ConfigureAwait(false);
            // A parse/validation failure (bad time, unparseable recurrence, empty text) stores nothing and must
            // surface as an honest tool error — not a silently-successful Ok wrapping the failure text, which
            // previously made a failed set_reminder call show as a checkmark in the log while nothing was
            // scheduled (the model then had no signal to retry with a corrected time).
            return outcome.Success
                ? ToolResult.Ok(toolUseId, outcome.Message)
                : ToolResult.Error(toolUseId, outcome.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"set_reminder failed: {ex.Message}");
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
        (v.ValueKind == JsonValueKind.True ||
         (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out bool b) && b));

    /// <summary>Reads an integer property, tolerating a JSON number written as a float (e.g. 1200.0) or a numeric string.</summary>
    private static int? ReadInt(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out JsonElement v))
            return null;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt32(out int i)) return i;
            if (v.TryGetDouble(out double d)) return (int)d;
        }
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int s))
            return s;
        return null;
    }
}
