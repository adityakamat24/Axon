using System.Globalization;
using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// The <c>set_briefing_schedule</c> tool (Phase 2): turns the automatic DAILY morning briefing on/off. Enabling
/// sets a local time; the <see cref="ProactiveService"/> then surfaces <c>show_briefing</c> once per day at that
/// time (weather + reminders + calendar + news), tastefully (quiet hours, dedup, rate-limit). Writes
/// <see cref="AppSettings"/> and persists. The user asking IS the authorization — no confirm.
/// </summary>
public sealed class SetBriefingScheduleTool : ITool
{
    public const string ToolName = "set_briefing_schedule";
    private readonly AppSettings _settings;

    public SetBriefingScheduleTool(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Turn the automatic DAILY morning briefing ON or OFF — it appears on its own at a set time each " +
                "day (weather + reminders + today's calendar + top news), no need to ask. Use for \"brief me " +
                "every morning at 8\", \"give me a daily update at 7:30am\", \"set my morning briefing to 9\", " +
                "\"stop the morning briefing\". Args: 'time' = a local clock time to enable at (e.g. \"8\", " +
                "\"7:30am\", \"08:00\"), or \"off\" to disable. $0.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "time": { "type": "string", "description": "Local time like '8', '7:30am', '08:00' to enable; 'off' to disable." }
                  },
                  "required": ["time"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            // MutatesState: persists AppSettings (EnableProactive + the briefing time). Read-only-tiered so a
            // direct user ask needs no confirm, but this flag bars it from being an unattended board source
            // (BoardHost.IsToolReadOnly) — a timer-driven spec must not silently flip the proactive schedule.
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string raw = (ReadString(input, "time") ?? "").Trim();
        string lower = raw.ToLowerInvariant();

        if (lower is "" or "off" or "none" or "disable" or "stop" or "cancel")
        {
            _settings.EnableProactive = false;
            _settings.ProactiveBriefingTime = "";
            Save();
            return Task.FromResult(ToolResult.Ok(toolUseId, "Turned off the automatic daily briefing."));
        }

        if (!TryParseClock(raw, out TimeOnly at))
            return Task.FromResult(ToolResult.Error(toolUseId,
                $"Couldn't read a time from '{raw}'. Give a clock time like '8', '7:30am', or '08:00'."));

        _settings.ProactiveBriefingTime = at.ToString("HH:mm", CultureInfo.InvariantCulture);
        _settings.EnableProactive = true;
        Save();
        return Task.FromResult(ToolResult.Ok(toolUseId,
            $"Done — I'll bring up your briefing every day at {at.ToString("h:mm tt", CultureInfo.InvariantCulture)}."));
    }

    /// <summary>Parses "8", "8am", "7:30", "7:30 pm", "9:15pm", "08:00", "18:45" → a local <see cref="TimeOnly"/>.
    /// Robust manual parse (the framework's custom formats are finicky on bare hours / no-space am-pm). Internal for tests.</summary>
    internal static bool TryParseClock(string s, out TimeOnly time)
    {
        time = default;
        s = (s ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return false;

        bool pm = s.EndsWith("pm", StringComparison.Ordinal);
        bool am = s.EndsWith("am", StringComparison.Ordinal);
        if (pm || am) s = s[..^2].Trim();

        int hour, minute = 0, colon = s.IndexOf(':');
        if (colon >= 0)
        {
            if (!int.TryParse(s[..colon], out hour) || !int.TryParse(s[(colon + 1)..], out minute)) return false;
        }
        else if (!int.TryParse(s, out hour)) return false;

        if (pm && hour < 12) hour += 12;   // 7pm → 19
        if (am && hour == 12) hour = 0;    // 12am → 00
        if (hour < 0 || hour > 23 || minute < 0 || minute > 59) return false;

        time = new TimeOnly(hour, minute);
        return true;
    }

    private void Save()
    {
        try { _settings.Save(); }
        catch (Exception ex) { Logger.Log($"[Proactive] schedule save failed: {ex.Message}"); }
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
