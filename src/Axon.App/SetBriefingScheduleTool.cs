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
                "\"7:30am\", \"08:00\"), or \"off\" to disable. Also sets QUIET HOURS (when Axon stays silent " +
                "and holds nudges) — pass 'quiet_start' and/or 'quiet_end' as whole hours 0-23 (e.g. quiet_start " +
                "22, quiet_end 7 for 10pm-7am); these can be set with or without a time. A briefing time that " +
                "falls inside quiet hours is reported honestly (it will slip to when quiet hours end, or won't " +
                "fire at all). 'time' is optional when you only change quiet hours. $0.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "time": { "type": "string", "description": "Local time like '8', '7:30am', '08:00' to enable; 'off' to disable. Optional if only changing quiet hours." },
                    "quiet_start": { "type": "integer", "description": "Quiet-hours START hour, 0-23 (optional). Nudges/briefings are held from this hour." },
                    "quiet_end": { "type": "integer", "description": "Quiet-hours END hour, 0-23 (optional)." }
                  }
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
        // Optional quiet-hours update — validated first (and applied before the conflict check so the honesty
        // note reflects the NEW window). Can be set alone or alongside 'time'.
        if (!TryApplyQuietHours(input, out bool quietChanged, out string quietError))
            return Task.FromResult(ToolResult.Error(toolUseId, quietError));

        string raw = (ReadString(input, "time") ?? "").Trim();
        string lower = raw.ToLowerInvariant();
        int qs = _settings.ProactiveQuietStartHour, qe = _settings.ProactiveQuietEndHour;
        string quietSuffix = quietChanged ? $" Quiet hours are now {qs:00}:00-{qe:00}:00." : "";

        if (lower is "off" or "none" or "disable" or "stop" or "cancel")
        {
            _settings.EnableProactive = false;
            _settings.ProactiveBriefingTime = "";
            Save();
            return Task.FromResult(ToolResult.Ok(toolUseId, "Turned off the automatic daily briefing." + quietSuffix));
        }

        if (raw.Length == 0)
        {
            // No time given — a quiet-hours-only change is valid; otherwise there's nothing to do.
            if (quietChanged) { Save(); return Task.FromResult(ToolResult.Ok(toolUseId, ("Done." + quietSuffix).Trim())); }
            return Task.FromResult(ToolResult.Error(toolUseId,
                "Give a time like '8', '7:30am', '08:00', or 'off' — or set quiet_start/quiet_end."));
        }

        if (!TryParseClock(raw, out TimeOnly at))
            return Task.FromResult(ToolResult.Error(toolUseId,
                $"Couldn't read a time from '{raw}'. Give a clock time like '8', '7:30am', or '08:00'."));

        _settings.ProactiveBriefingTime = at.ToString("HH:mm", CultureInfo.InvariantCulture);
        _settings.EnableProactive = true;
        Save();
        string when = at.ToString("h:mm tt", CultureInfo.InvariantCulture);
        string conflict = DescribeQuietConflict(at, qs, qe);
        return Task.FromResult(ToolResult.Ok(toolUseId,
            $"Done — I'll bring up your briefing every day at {when}.{quietSuffix}{conflict}"));
    }

    /// <summary>
    /// Reads + validates optional quiet_start/quiet_end hours and applies them to <see cref="_settings"/>.
    /// Returns false ONLY on an out-of-range value (with <paramref name="error"/> set); true otherwise, with
    /// <paramref name="changed"/> indicating whether either hour was actually provided.
    /// </summary>
    private bool TryApplyQuietHours(JsonElement input, out bool changed, out string error)
    {
        changed = false;
        error = "";
        int? qs = ReadInt(input, "quiet_start");
        int? qe = ReadInt(input, "quiet_end");
        if (qs is null && qe is null) return true;

        int start = qs ?? _settings.ProactiveQuietStartHour;
        int end = qe ?? _settings.ProactiveQuietEndHour;
        if (start < 0 || start > 23 || end < 0 || end > 23)
        {
            error = "Quiet hours must be whole hours from 0 to 23 (e.g. quiet_start 22, quiet_end 7).";
            return false;
        }
        _settings.ProactiveQuietStartHour = start;
        _settings.ProactiveQuietEndHour = end;
        changed = true;
        return true;
    }

    /// <summary>
    /// Honest cross-check: predicts what the <see cref="ProactiveService"/> engine will ACTUALLY do with a
    /// briefing time relative to quiet hours, and returns a warning suffix when it won't behave as asked.
    /// A time outside quiet hours fires as requested (returns ""). Inside quiet hours the engine holds it until
    /// quiet ends, then fires ONLY if that end is later on the clock AND within the 2-hour late-window; otherwise
    /// it never fires. Mirrors <c>MaybeMorningBriefingAsync</c>'s guards. Internal for tests.
    /// </summary>
    internal static string DescribeQuietConflict(TimeOnly at, int quietStart, int quietEnd)
    {
        if (!Axon.Core.ProactivePolicy.InQuietHours(at.Hour, quietStart, quietEnd))
            return ""; // fires at the requested time — no conflict

        var quietEndTime = new TimeOnly(quietEnd, 0);
        bool endsLaterSameDay = quietEndTime > at;                       // engine's "nowTime < at" guard
        double gapHours = (quietEndTime.ToTimeSpan() - at.ToTimeSpan()).TotalHours;
        string window = $"{quietStart:00}:00-{quietEnd:00}:00";
        string atStr = at.ToString("h:mm tt", CultureInfo.InvariantCulture);
        string endStr = quietEndTime.ToString("h:mm tt", CultureInfo.InvariantCulture);

        if (endsLaterSameDay && gapHours <= 2)
            return $" Note: {atStr} is inside your quiet hours ({window}), so it'll actually appear at {endStr} when quiet hours end.";
        return $" Heads up: {atStr} is inside your quiet hours ({window}), so it won't fire — pick a time at or after {endStr}, or change your quiet hours.";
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

    /// <summary>Reads an integer arg, tolerating both a JSON number and a numeric string (the model sends either).</summary>
    private static int? ReadInt(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int m)) return m;
        return null;
    }
}
