using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon.Reminders;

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
    /// The text stays user-authored either way.
    /// </summary>
    public async Task<string> SetAsync(string text, int? inSeconds, string? at, bool daily, bool runAsTask, string? recur, CancellationToken ct = default)
    {
        string norm = Normalize(text);
        if (norm.Length == 0)
            return "There was nothing to remind you about.";

        // Validate recurrence before touching the store.
        string? effectiveRecur = null;
        string? recurDesc = null;
        if (!string.IsNullOrWhiteSpace(recur))
        {
            var (rule, parseErr) = RecurrenceRule.TryParse(recur);
            if (rule == null)
                return $"I can't set that reminder: {parseErr}";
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
            return error ?? "I couldn't work out when to remind you.";

        var record = new ReminderRecord(NewId(), norm, dueUtc.Value, nowUtc, Fired: false,
            RecurDaily: isRecurring && string.Equals(effectiveRecur, "daily", StringComparison.OrdinalIgnoreCase),
            RunAsTask: runAsTask,
            Recur: effectiveRecur ?? "");
        await _store.AddAsync(record, ct).ConfigureAwait(false);
        await AuditAsync("reminder.set",
            JsonSerializer.Serialize(new { text = norm, due = dueUtc.Value.ToString("O", CultureInfo.InvariantCulture), recur = effectiveRecur ?? "", runAsTask }),
            "stored", ct).ConfigureAwait(false);

        string when = DescribeWhen(dueUtc.Value, nowUtc);
        return (isRecurring, runAsTask) switch
        {
            (true, true)   => $"Okay — {recurDesc}, starting {when}, I'll take care of it: {norm}.",
            (true, false)  => $"Okay — I'll remind you to {norm} {recurDesc}, starting {when}.",
            (false, true)  => $"Okay — {when} I'll take care of it: {norm}.",
            (false, false) => $"Okay — I'll remind you to {norm} {when}.",
        };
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
