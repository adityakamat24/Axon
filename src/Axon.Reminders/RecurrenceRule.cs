using System.Globalization;

namespace Axon.Reminders;

/// <summary>
/// PURE, immutable recurrence rule for reminders. Accepted grammar (case-insensitive):
/// <list type="bullet">
///   <item><c>daily</c> — every day (back-compat alias for old recur_daily=1 rows).</item>
///   <item><c>weekly:MON</c> — every week on the given 3-letter day abbreviation (SUN|MON|TUE|WED|THU|FRI|SAT).</item>
///   <item><c>weekdays</c> — Monday through Friday.</item>
///   <item><c>weekends</c> — Saturday and Sunday.</item>
///   <item><c>monthly:15</c> — monthly on day-of-month 1-28 (capped at 28 to dodge Feb edge-cases).</item>
///   <item><c>cron:M H dom mon dow</c> — 5-field standard cron (minute, hour, day-of-month, month, day-of-week 0-7 with 0 and 7 = Sunday). Only literal values and <c>*</c> are supported (no ranges, no step, no lists).</item>
/// </list>
/// <para>NextOccurrence uses LOCAL time semantics: due_utc is converted to local before computing
/// the next slot, then converted back. This matches how humans set reminders.</para>
/// </summary>
public sealed class RecurrenceRule
{
    private enum Kind { Daily, Weekly, Weekdays, Weekends, Monthly, Cron }

    private readonly Kind _kind;
    private readonly DayOfWeek _weekDay;   // Weekly
    private readonly int _monthDay;        // Monthly (1-28)
    private readonly CronFields? _cron;    // Cron

    // raw string preserved for serialization / display
    private readonly string _raw;

    private RecurrenceRule(Kind kind, DayOfWeek weekDay, int monthDay, CronFields? cron, string raw)
    {
        _kind = kind;
        _weekDay = weekDay;
        _monthDay = monthDay;
        _cron = cron;
        _raw = raw;
    }

    /// <summary>The canonical stored form (lowercased).</summary>
    public string Value => _raw;

    // ── Parse ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Parses a recurrence string into a rule. Returns (rule, null) on success, (null, message) on failure.
    /// The error message is suitable for returning to the model as a tool error.
    /// </summary>
    public static (RecurrenceRule? Rule, string? Error) TryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, "Recurrence value is empty.");

        string s = raw.Trim().ToLowerInvariant();

        if (s == "daily")
            return (new RecurrenceRule(Kind.Daily, default, 0, null, "daily"), null);

        if (s == "weekdays")
            return (new RecurrenceRule(Kind.Weekdays, default, 0, null, "weekdays"), null);

        if (s == "weekends")
            return (new RecurrenceRule(Kind.Weekends, default, 0, null, "weekends"), null);

        if (s.StartsWith("weekly:", StringComparison.Ordinal))
        {
            string dayStr = s[7..];
            if (!TryParseDayAbbrev(dayStr, out DayOfWeek dow))
                return (null, $"Unknown day abbreviation \"{dayStr}\" in weekly rule. Use SUN|MON|TUE|WED|THU|FRI|SAT.");
            return (new RecurrenceRule(Kind.Weekly, dow, 0, null, $"weekly:{DayAbbrev(dow)}"), null);
        }

        if (s.StartsWith("monthly:", StringComparison.Ordinal))
        {
            string numStr = s[8..];
            if (!int.TryParse(numStr, NumberStyles.None, CultureInfo.InvariantCulture, out int dom) || dom < 1 || dom > 28)
                return (null, "Monthly rule must be monthly:N where N is 1-28. (Capped at 28 to avoid month-length edge cases.)");
            return (new RecurrenceRule(Kind.Monthly, default, dom, null, $"monthly:{dom}"), null);
        }

        if (s.StartsWith("cron:", StringComparison.Ordinal))
        {
            string[] parts = s[5..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 5)
                return (null, "Cron rule must have exactly 5 fields: cron:MINUTE HOUR DOM MONTH DOW. Example: cron:30 8 * * 1-5");
            var (cron, err) = CronFields.TryParse(parts);
            if (cron == null)
                return (null, $"Invalid cron: {err}");
            // Preserve the raw cron string (already lowercased, which is fine for numbers and '*').
            return (new RecurrenceRule(Kind.Cron, default, 0, cron, $"cron:{string.Join(" ", parts)}"), null);
        }

        return (null,
            $"Unrecognised recurrence \"{raw}\". " +
            "Accepted forms: daily, weekly:MON, weekdays, weekends, monthly:15, cron:30 8 * * 1-5");
    }

    /// <summary>
    /// Convenience parse that throws an <see cref="ArgumentException"/> with the error message
    /// (for use in tool execution where a bad input should surface as a tool error rather than crash).
    /// </summary>
    public static RecurrenceRule Parse(string raw)
    {
        var (rule, err) = TryParse(raw);
        if (rule == null)
            throw new ArgumentException(err ?? "Invalid recurrence.", nameof(raw));
        return rule;
    }

    // ── NextOccurrence ───────────────────────────────────────────────────────

    /// <summary>
    /// Returns the first occurrence of this rule STRICTLY AFTER <paramref name="afterLocal"/> (LOCAL time
    /// semantics throughout — so 08:30 means 08:30 local time, regardless of DST transitions).
    /// </summary>
    public DateTime NextOccurrence(DateTime afterLocal)
    {
        // Work entirely in local time; caller converts back to UTC at the store boundary.
        DateTime t = afterLocal.Kind == DateTimeKind.Utc ? afterLocal.ToLocalTime() : afterLocal;

        return _kind switch
        {
            Kind.Daily    => NextDailyAfter(t),
            Kind.Weekly   => NextWeeklyAfter(t, _weekDay),
            Kind.Weekdays => NextWeekdayAfter(t),
            Kind.Weekends => NextWeekendAfter(t),
            Kind.Monthly  => NextMonthlyAfter(t, _monthDay),
            Kind.Cron     => NextCronAfter(t, _cron!),
            _             => throw new InvalidOperationException($"Unhandled kind {_kind}"),
        };
    }

    // ── Human-readable description (for list_reminders) ──────────────────────

    public string Describe() => _kind switch
    {
        Kind.Daily    => "every day",
        Kind.Weekly   => $"every {FullDayName(_weekDay)}",
        Kind.Weekdays => "every weekday",
        Kind.Weekends => "every weekend",
        Kind.Monthly  => $"monthly on the {OrdinalDay(_monthDay)}",
        Kind.Cron     => $"on schedule ({_raw[5..]})",
        _             => _raw,
    };

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static DateTime NextDailyAfter(DateTime after)
    {
        DateTime next = after.Date.Add(after.TimeOfDay); // same wall clock time
        next = next.AddDays(1);
        while (next <= after) next = next.AddDays(1);
        return next;
    }

    private static DateTime NextWeeklyAfter(DateTime after, DayOfWeek target)
    {
        DateTime next = after.AddDays(1);
        while (next.DayOfWeek != target) next = next.AddDays(1);
        return new DateTime(next.Year, next.Month, next.Day,
            after.Hour, after.Minute, after.Second, DateTimeKind.Local);
    }

    private static DateTime NextWeekdayAfter(DateTime after)
    {
        DateTime next = after.AddDays(1);
        while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            next = next.AddDays(1);
        return new DateTime(next.Year, next.Month, next.Day,
            after.Hour, after.Minute, after.Second, DateTimeKind.Local);
    }

    private static DateTime NextWeekendAfter(DateTime after)
    {
        DateTime next = after.AddDays(1);
        while (next.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            next = next.AddDays(1);
        return new DateTime(next.Year, next.Month, next.Day,
            after.Hour, after.Minute, after.Second, DateTimeKind.Local);
    }

    private static DateTime NextMonthlyAfter(DateTime after, int dayOfMonth)
    {
        // Try same month, then keep rolling forward month by month.
        DateTime candidate = new(after.Year, after.Month,
            Math.Min(dayOfMonth, DateTime.DaysInMonth(after.Year, after.Month)),
            after.Hour, after.Minute, after.Second, DateTimeKind.Local);

        while (candidate <= after || candidate.Day != dayOfMonth)
        {
            // advance to first day of next month and rebuild
            candidate = new DateTime(candidate.Year, candidate.Month, 1, after.Hour, after.Minute, after.Second, DateTimeKind.Local)
                .AddMonths(1);
            int cap = Math.Min(dayOfMonth, DateTime.DaysInMonth(candidate.Year, candidate.Month));
            candidate = new DateTime(candidate.Year, candidate.Month, cap, after.Hour, after.Minute, after.Second, DateTimeKind.Local);
        }
        return candidate;
    }

    private static DateTime NextCronAfter(DateTime after, CronFields cron)
    {
        // Advance 1 minute, then scan forward looking for a match (max 2 years = ~1M minutes).
        DateTime t = new DateTime(after.Year, after.Month, after.Day,
            after.Hour, after.Minute, 0, DateTimeKind.Local).AddMinutes(1);

        for (int i = 0; i < 60 * 24 * 366 * 2; i++, t = t.AddMinutes(1))
        {
            if (cron.Matches(t)) return t;
        }
        throw new InvalidOperationException("Cron expression matched no dates within 2 years — check your expression.");
    }

    // ── Cron field model ─────────────────────────────────────────────────────
    // Supports: * (wildcard), single literal values (0-59 etc.), and N-M ranges.

    private sealed class CronFields
    {
        // null set = wildcard (*). Non-null set = allowed values.
        private readonly HashSet<int>? _minutes;
        private readonly HashSet<int>? _hours;
        private readonly HashSet<int>? _doms;
        private readonly HashSet<int>? _months;
        private readonly HashSet<int>? _dows; // 0-6 (0=Sun), Sunday also matched by 7 (treated as 0)

        private CronFields(
            HashSet<int>? minutes, HashSet<int>? hours, HashSet<int>? doms,
            HashSet<int>? months, HashSet<int>? dows)
        {
            _minutes = minutes; _hours = hours; _doms = doms;
            _months  = months;  _dows  = dows;
        }

        public bool Matches(DateTime t)
        {
            int dow = (int)t.DayOfWeek; // 0=Sun
            return (_minutes == null || _minutes.Contains(t.Minute)) &&
                   (_hours   == null || _hours.Contains(t.Hour)) &&
                   (_doms    == null || _doms.Contains(t.Day)) &&
                   (_months  == null || _months.Contains(t.Month)) &&
                   (_dows    == null || _dows.Contains(dow));
        }

        public static (CronFields? Fields, string? Error) TryParse(string[] parts)
        {
            // parts: min hour dom mon dow
            if (!ParseCronField(parts[0], 0, 59, out var min, out string? e1)) return (null, e1);
            if (!ParseCronField(parts[1], 0, 23, out var hr,  out string? e2)) return (null, e2);
            if (!ParseCronField(parts[2], 1, 31, out var dom, out string? e3)) return (null, e3);
            if (!ParseCronField(parts[3], 1, 12, out var mon, out string? e4)) return (null, e4);
            // dow: 0-7 (0 and 7 are Sunday)
            if (!ParseCronField(parts[4], 0, 7,  out var dow, out string? e5)) return (null, e5);
            // Normalise 7→0 for Sunday in dow set.
            if (dow != null && dow.Contains(7)) { dow.Remove(7); dow.Add(0); }
            return (new CronFields(min, hr, dom, mon, dow), null);
        }

        /// <summary>
        /// Parses a single cron field: "*" → null (wildcard), a single integer, or a "lo-hi" range.
        /// Returns true on success; false with error message on failure.
        /// </summary>
        private static bool ParseCronField(string s, int min, int max,
            out HashSet<int>? values, out string? error)
        {
            if (s == "*") { values = null; error = null; return true; }

            // Range N-M
            int dash = s.IndexOf('-');
            if (dash > 0)
            {
                string loStr = s[..dash];
                string hiStr = s[(dash + 1)..];
                if (!int.TryParse(loStr, NumberStyles.None, CultureInfo.InvariantCulture, out int lo) ||
                    !int.TryParse(hiStr, NumberStyles.None, CultureInfo.InvariantCulture, out int hi))
                { values = null; error = $"'{s}' is not a valid range (expected N-M with integers)"; return false; }
                if (lo < min || lo > max || hi < min || hi > max || lo > hi)
                { values = null; error = $"Range '{s}' is out of bounds {min}-{max}"; return false; }
                values = new HashSet<int>(Enumerable.Range(lo, hi - lo + 1));
                error = null;
                return true;
            }

            // Single value
            if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int v))
            { values = null; error = $"'{s}' is not a number, *, or a range like N-M"; return false; }
            if (v < min || v > max)
            { values = null; error = $"'{s}' is outside valid range {min}-{max}"; return false; }
            values = new HashSet<int> { v };
            error = null;
            return true;
        }
    }

    // ── Day name utilities ───────────────────────────────────────────────────

    private static readonly string[] DayAbbrevs = { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };
    private static readonly string[] DayFullNames = { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };

    private static bool TryParseDayAbbrev(string s, out DayOfWeek dow)
    {
        int idx = Array.IndexOf(DayAbbrevs, s.ToLowerInvariant());
        if (idx >= 0) { dow = (DayOfWeek)idx; return true; }
        dow = default; return false;
    }

    private static string DayAbbrev(DayOfWeek d) => DayAbbrevs[(int)d].ToUpperInvariant();
    private static string FullDayName(DayOfWeek d) => DayFullNames[(int)d];

    private static string OrdinalDay(int n) => n switch
    {
        1 or 21 => $"{n}st",
        2 or 22 => $"{n}nd",
        3 or 23 => $"{n}rd",
        _       => $"{n}th",
    };
}
