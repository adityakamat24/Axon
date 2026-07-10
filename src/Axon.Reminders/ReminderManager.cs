using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// Outcome of <see cref="ReminderManager.TrySetAsync"/>: <paramref name="Success"/> is true only when a
/// reminder was actually stored + audited; <paramref name="Message"/> is the same spoken-friendly text every
/// <c>SetAsync</c> overload has always returned (a plain-language reason on failure, a confirmation on
/// success) — callers that need to distinguish failure from success (rather than just speak the text) use
/// <paramref name="Success"/> instead of pattern-matching the message string.
/// </summary>
public readonly record struct ReminderSetOutcome(bool Success, string Message);

/// <summary>
/// Orchestrates the reminder lifecycle over an <see cref="IReminderStore"/> (AXON_PRD.md §14), adding the
/// plumbing the raw store doesn't carry: it RESOLVES a human "when" (a relative delay or an absolute/bare
/// clock time) into an absolute UTC fire time, validates it (must be in the future, within a year),
/// caps the reminder text, AUDITS every set/cancel in the append-only <see cref="IAuditLog"/>, and
/// formats spoken-friendly outcomes. Setting/cancelling a reminder is benign and the user explicitly
/// asked, so neither passes the confirmation gate — but both are audited.
///
/// <para><b>Trust:</b> the reminder text is user-authored and surfaced only as DATA (spoken back), never
/// executed; there is no untrusted path into this store.</para>
/// </summary>
public sealed class ReminderManager
{
    /// <summary>Hard cap on a reminder's text — a reminder is a short phrase, not a document.</summary>
    public const int MaxTextChars = 300;

    /// <summary>Farthest out a reminder may be scheduled (≈ one year) — bounds typos like "in 9999999 seconds".</summary>
    public const long MaxHorizonSeconds = 366L * 24 * 3600;

    private readonly IReminderStore _store;
    private readonly IAuditLog _audit;

    public ReminderManager(IReminderStore store, IAuditLog audit)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(audit);
        _store = store;
        _audit = audit;
    }

    /// <summary>
    /// Schedules a reminder. Exactly one of <paramref name="inSeconds"/> (relative delay, the common case
    /// — "in 20 minutes" ⇒ 1200) or <paramref name="at"/> (an absolute LOCAL clock time — ISO-8601
    /// "2026-06-03T15:00", or a bare time-of-day "3:00 PM"/"15:00" resolved to its next occurrence) should
    /// be supplied; <paramref name="inSeconds"/> wins if both are. Returns a spoken-friendly outcome that
    /// echoes the resolved local fire time, or a plain-language reason it couldn't.
    /// </summary>
    public async Task<string> SetAsync(string text, int? inSeconds, string? at, CancellationToken ct = default)
        => await SetAsync(text, inSeconds, at, daily: false, runAsTask: false, recur: null, ct).ConfigureAwait(false);

    /// <summary>
    /// Overload with daily + run-as-task (back-compat signature — maps daily=true to recur="daily").
    /// </summary>
    public async Task<string> SetAsync(string text, int? inSeconds, string? at, bool daily, bool runAsTask, CancellationToken ct = default)
        => await SetAsync(text, inSeconds, at, daily, runAsTask, recur: daily ? "daily" : null, ct).ConfigureAwait(false);

    /// <summary>
    /// Full overload: <paramref name="daily"/> re-arms the reminder +24h each fire (standing schedules /
    /// briefings); <paramref name="recur"/> is the richer recurrence string (daily, weekly:MON, weekdays,
    /// weekends, monthly:15, cron:…) that supersedes <paramref name="daily"/>; <paramref name="runAsTask"/>
    /// makes firing EXECUTE the text as an instruction instead of speaking it verbatim.
    /// The text stays user-authored either way. Thin wrapper over <see cref="TrySetAsync"/> that drops the
    /// success flag — kept for back-compat callers that only ever cared about the spoken outcome text.
    /// </summary>
    public async Task<string> SetAsync(string text, int? inSeconds, string? at, bool daily, bool runAsTask, string? recur, CancellationToken ct = default)
        => (await TrySetAsync(text, inSeconds, at, daily, runAsTask, recur, ct).ConfigureAwait(false)).Message;

    /// <summary>
    /// Same contract as <see cref="SetAsync(string,int?,string?,bool,bool,string?,CancellationToken)"/> but
    /// returns whether the reminder was ACTUALLY scheduled alongside the spoken-friendly outcome text (byte-
    /// identical to what every <c>SetAsync</c> overload has always returned), so a caller can tell a genuine
    /// parse/validation failure (nothing stored, nothing audited) apart from success — <see cref="SetReminderTool"/>
    /// uses <see cref="ReminderSetOutcome.Success"/> to return an honest ToolResult.Error instead of always
    /// wrapping the failure text as Ok.
    /// </summary>
    public async Task<ReminderSetOutcome> TrySetAsync(string text, int? inSeconds, string? at, bool daily, bool runAsTask, string? recur, CancellationToken ct = default)
    {
        string norm = Normalize(text);
        if (norm.Length == 0)
            return new ReminderSetOutcome(false, "There was nothing to remind you about.");

        // Validate recurrence before touching the store.
        string? effectiveRecur = null;
        string? recurDesc = null;
        if (!string.IsNullOrWhiteSpace(recur))
        {
            var (rule, parseErr) = RecurrenceRule.TryParse(recur);
            if (rule == null)
                return new ReminderSetOutcome(false, $"I can't set that reminder: {parseErr}");
            effectiveRecur = rule.Value;
            recurDesc = rule.Describe();
        }
        else if (daily)
        {
            effectiveRecur = "daily";
            recurDesc = "every day";
        }

        bool isRecurring = effectiveRecur != null;

        var nowUtc = DateTime.UtcNow;
        (DateTime? dueUtc, string? error) = ResolveDueUtc(inSeconds, at, nowUtc);
        if (dueUtc is null)
            return new ReminderSetOutcome(false, error ?? "I couldn't work out when to remind you.");

        var record = new ReminderRecord(NewId(), norm, dueUtc.Value, nowUtc, Fired: false,
            RecurDaily: isRecurring && string.Equals(effectiveRecur, "daily", StringComparison.OrdinalIgnoreCase),
            RunAsTask: runAsTask,
            Recur: effectiveRecur ?? "");
        await _store.AddAsync(record, ct).ConfigureAwait(false);
        await AuditAsync("reminder.set",
            JsonSerializer.Serialize(new { text = norm, due = dueUtc.Value.ToString("O", CultureInfo.InvariantCulture), recur = effectiveRecur ?? "", runAsTask }),
            "stored", ct).ConfigureAwait(false);

        string when = DescribeWhen(dueUtc.Value, nowUtc);
        string message = (isRecurring, runAsTask) switch
        {
            (true, true)   => $"Okay — {recurDesc}, starting {when}, I'll take care of it: {norm}.",
            (true, false)  => $"Okay — I'll remind you to {norm} {recurDesc}, starting {when}.",
            (false, true)  => $"Okay — {when} I'll take care of it: {norm}.",
            (false, false) => $"Okay — I'll remind you to {norm} {when}.",
        };
        return new ReminderSetOutcome(true, message);
    }

    /// <summary>The upcoming (not-yet-fired) reminders, soonest first — what <c>list_reminders</c> shows.</summary>
    public Task<IReadOnlyList<ReminderRecord>> ListPendingAsync(CancellationToken ct = default) =>
        _store.GetPendingAsync(ct);

    /// <summary>
    /// Cancels pending reminders: ALL of them when <paramref name="all"/> is true, otherwise those whose
    /// text contains <paramref name="query"/> (case-insensitive). Returns the number cancelled (0 if none
    /// matched). The cancel is audited. No confirmation — the user asked, and a reminder is low-stakes.
    /// </summary>
    public async Task<int> CancelAsync(string? query, bool all, CancellationToken ct = default)
    {
        IReadOnlyList<ReminderRecord> pending = await _store.GetPendingAsync(ct).ConfigureAwait(false);
        if (pending.Count == 0)
            return 0;

        IEnumerable<ReminderRecord> matches = all
            ? pending
            : string.IsNullOrWhiteSpace(query)
                ? Array.Empty<ReminderRecord>()
                : pending.Where(r => r.Text.Contains(query!, StringComparison.OrdinalIgnoreCase));

        var ids = matches.Select(r => r.Id).ToList();
        if (ids.Count == 0)
            return 0;

        int removed = await _store.CancelAsync(ids, ct).ConfigureAwait(false);
        await AuditAsync("reminder.cancel",
            JsonSerializer.Serialize(new { query = query ?? "", all }),
            $"cancelled:{removed}", ct).ConfigureAwait(false);
        return removed;
    }

    // ── Time resolution ────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves a relative delay or an absolute/bare-time "when" into an absolute UTC fire time, or returns
    /// a human-readable error. Pure + deterministic given <paramref name="nowUtc"/> (so it is unit-tested
    /// directly). <paramref name="inSeconds"/> takes precedence over <paramref name="at"/>.
    /// </summary>
    public static (DateTime? DueUtc, string? Error) ResolveDueUtc(int? inSeconds, string? at, DateTime nowUtc)
    {
        if (inSeconds is int s && s > 0)
        {
            if (s > MaxHorizonSeconds)
                return (null, "That's too far out — I can set reminders up to about a year ahead.");
            return (nowUtc.ToUniversalTime().AddSeconds(s), null);
        }

        if (!string.IsNullOrWhiteSpace(at))
        {
            string trimmed = at.Trim();
            DateTime localNow = nowUtc.ToLocalTime();

            // Weekday name ("Friday", "next Friday", "fri 9am", "Friday 9:00 AM") → the NEXT occurrence of that
            // weekday. Checked FIRST: DateTime.TryParse below has no reliable behavior for a bare weekday name
            // (it carries no date component), so without this a string like "Friday 9:00 AM" fell all the way
            // through to the generic "I couldn't understand" error — the model then tried to compute an ISO
            // date itself and got the day wrong (no weekday context in the system prompt either).
            if (TryResolveWeekday(trimmed, localNow, out DateTime weekdayDueUtc))
                return (weekdayDueUtc, null);

            // Bare time-of-day ("3:00 PM", "15:00") → the next occurrence from local now (today, else tomorrow).
            if (!LooksLikeDate(trimmed) &&
                TimeOnly.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly tod))
            {
                DateTime candidate = localNow.Date.Add(tod.ToTimeSpan());
                if (candidate <= localNow)
                    candidate = candidate.AddDays(1);
                return (candidate.ToUniversalTime(), null);
            }

            // Full local datetime ("2026-06-03T15:00", "June 3 3pm").
            if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt))
            {
                DateTime dueUtc = dt.ToUniversalTime();
                if (dueUtc <= nowUtc)
                    return (null, "That time has already passed — give me a future time.");
                if (dueUtc > nowUtc.AddSeconds(MaxHorizonSeconds))
                    return (null, "That's too far out — I can set reminders up to about a year ahead.");
                return (dueUtc, null);
            }

            return (null, $"I couldn't understand the time \"{at}\". Try \"in 20 minutes\" or \"at 3:00 PM\".");
        }

        return (null, "I need to know WHEN — say something like \"in 20 minutes\" or \"at 3pm\".");
    }

    /// <summary>True when the string carries an explicit date (so it must not be read as a bare time-of-day).</summary>
    private static bool LooksLikeDate(string s) =>
        s.Contains('-') || s.Contains('/') || s.Contains('T');

    /// <summary>Recognized weekday names (full + common abbreviations), lower-case, mapped to <see cref="DayOfWeek"/>.</summary>
    private static readonly (string[] Names, DayOfWeek Day)[] WeekdayNames =
    {
        (new[] { "sunday", "sun" }, DayOfWeek.Sunday),
        (new[] { "monday", "mon" }, DayOfWeek.Monday),
        (new[] { "tuesday", "tue", "tues" }, DayOfWeek.Tuesday),
        (new[] { "wednesday", "wed" }, DayOfWeek.Wednesday),
        (new[] { "thursday", "thu", "thur", "thurs" }, DayOfWeek.Thursday),
        (new[] { "friday", "fri" }, DayOfWeek.Friday),
        (new[] { "saturday", "sat" }, DayOfWeek.Saturday),
    };

    /// <summary>Time-of-day used for a bare weekday name with no explicit time ("Friday" alone) — a reminder
    /// with no other hint defaults to the start of the business day.</summary>
    private static readonly TimeOnly DefaultWeekdayTime = new(9, 0);

    /// <summary>
    /// Tries to resolve <paramref name="trimmed"/> as a weekday-name "when" — "Friday", "next Friday",
    /// "fri 9am", "Friday 9:00 AM" (the leading "next " is accepted but not semantically special — every form
    /// resolves the same way: the NEXT occurrence of that weekday). Returns false, leaving
    /// <paramref name="dueUtc"/> untouched, when <paramref name="trimmed"/> does not begin with a recognized
    /// weekday name OR a trailing time portion is present but fails to parse — callers fall through to the
    /// other "at" forms (which will also fail on a genuinely malformed string, surfacing the generic error).
    /// </summary>
    private static bool TryResolveWeekday(string trimmed, DateTime localNow, out DateTime dueUtc)
    {
        dueUtc = default;

        string rest = trimmed;
        const string nextPrefix = "next ";
        if (rest.StartsWith(nextPrefix, StringComparison.OrdinalIgnoreCase))
            rest = rest[nextPrefix.Length..].TrimStart();

        int wordEnd = rest.IndexOf(' ');
        string firstWord = (wordEnd >= 0 ? rest[..wordEnd] : rest).TrimEnd(',', '.').ToLowerInvariant();

        DayOfWeek? target = null;
        foreach ((string[] names, DayOfWeek day) in WeekdayNames)
        {
            if (Array.IndexOf(names, firstWord) >= 0)
            {
                target = day;
                break;
            }
        }
        if (target is null)
            return false;

        string timePart = wordEnd >= 0 ? rest[(wordEnd + 1)..].Trim() : "";
        TimeOnly time = DefaultWeekdayTime;
        if (timePart.Length > 0 &&
            !TimeOnly.TryParse(InsertSpaceBeforeAmPm(timePart), CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
            return false; // recognized the weekday but couldn't parse the trailing time — let the caller fall through

        // Next occurrence: today (if it IS that weekday and the time hasn't passed yet), else the closest
        // matching day up to 6 days out; if today matches but the time already passed, roll a full week.
        int daysUntil = ((int)target.Value - (int)localNow.DayOfWeek + 7) % 7;
        DateTime candidate = localNow.Date.AddDays(daysUntil).Add(time.ToTimeSpan());
        if (candidate <= localNow)
            candidate = candidate.AddDays(7);

        dueUtc = candidate.ToUniversalTime();
        return true;
    }

    /// <summary>
    /// Inserts a space before a trailing AM/PM designator that has none directly after a digit ("9am" →
    /// "9 am", "9:30pm" → "9:30 pm"), so <see cref="TimeOnly.TryParse(string,IFormatProvider,DateTimeStyles,out TimeOnly)"/>
    /// reliably accepts the compact spoken style ("fri 9am") the tool description explicitly documents, rather
    /// than depending on exact culture-parser leniency. A no-op for strings already spaced or with no AM/PM.
    /// </summary>
    private static string InsertSpaceBeforeAmPm(string s)
    {
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            if (c is 'a' or 'A' or 'p' or 'P' && char.IsDigit(s[i - 1]))
                return s[..i] + " " + s[i..];
        }
        return s;
    }

    /// <summary>Spoken-friendly local description of a fire time relative to now: "at 3:00 PM", "tomorrow at …", "on Tue, Jun 3 at …".</summary>
    public static string DescribeWhen(DateTime dueUtc, DateTime nowUtc)
    {
        DateTime due = dueUtc.ToLocalTime();
        DateTime now = nowUtc.ToLocalTime();
        string time = due.ToString("h:mm tt", CultureInfo.InvariantCulture);
        int dayDiff = (due.Date - now.Date).Days;
        return dayDiff switch
        {
            <= 0 => $"at {time}",
            1 => $"tomorrow at {time}",
            _ => $"on {due.ToString("ddd, MMM d", CultureInfo.InvariantCulture)} at {time}",
        };
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string Normalize(string? text)
    {
        string trimmed = (text ?? "").Trim();
        return trimmed.Length <= MaxTextChars ? trimmed : trimmed[..MaxTextChars];
    }

    /// <summary>Appends one audit row, committing a SHA-256 of the canonical payload (text+due, or the cancel query).</summary>
    private Task AuditAsync(string action, string canonicalPayload, string result, CancellationToken ct)
    {
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPayload))).ToLowerInvariant();
        return _audit.AppendAsync(action, "reminder", sha, result, ct);
    }
}
