using System.Globalization;
using System.Text.RegularExpressions;

namespace Axon.Core;

/// <summary>
/// One episodic memory: a COMPACT digest of a single turn (what the user asked, which tools ran, a trimmed
/// reply, and any board shown) — the substrate for "what did we do Tuesday?" and "that site you showed me
/// earlier." Deliberately NOT the raw transcript (privacy + size); local-only.
/// </summary>
public sealed record SessionDigest(
    string Id,
    DateTime TsUtc,
    string UserText,
    string ToolsCsv,
    string ReplySummary,
    string BoardTitle,
    string BoardSummary,
    string SearchTerms);

/// <summary>
/// PURE helpers for episodic memory: <see cref="Compose"/> distills a finished turn into a
/// <see cref="SessionDigest"/>, and <see cref="WhenWindow"/> turns a spoken time phrase ("tuesday", "this
/// week", "earlier") into a UTC date range for recall. No I/O — fully unit-testable.
/// </summary>
public static class EpisodeDigest
{
    private const int MaxUser = 400;
    private const int MaxReply = 200;

    /// <summary>
    /// Builds the digest. <paramref name="boardTitle"/>/<paramref name="boardSummary"/> capture a board shown
    /// this turn (board_summary holds its item titles+URLs so a later recall can re-find "that site").
    /// </summary>
    public static SessionDigest Compose(
        string id, DateTime tsUtc, string? transcript, IReadOnlyList<string> tools, string? reply,
        string? boardTitle, string? boardSummary)
    {
        string user = Trim(transcript, MaxUser);
        string toolsCsv = string.Join(",", tools.Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
        string title = (boardTitle ?? "").Trim();
        string summary = (boardSummary ?? "").Trim();
        // Search over what the user SAID + the board title + tool names — the things a recall query will match.
        string terms = string.Join(" ", Tokenize($"{user} {title} {toolsCsv.Replace(',', ' ')}"));
        return new SessionDigest(id, tsUtc, user, toolsCsv, Trim(reply, MaxReply), title, summary, terms);
    }

    /// <summary>Lowercased alphanumeric tokens ≥2 chars, de-duplicated — the lexical-recall vocabulary.</summary>
    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]{2,}"))
            set.Add(m.Value);
        return set.ToList();
    }

    /// <summary>
    /// Maps a spoken time phrase to a [since, until) UTC window, or null for "any time". "today", "yesterday",
    /// a weekday name ("tuesday" = the most recent past Tuesday), "this week", "last week", "earlier"/"recently"
    /// (~last 24h). Uses <paramref name="nowUtc"/> so it's deterministic in tests. LOCAL day boundaries.
    /// </summary>
    public static (DateTime SinceUtc, DateTime UntilUtc)? WhenWindow(string? phrase, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return null;
        string p = phrase.Trim().ToLowerInvariant();
        DateTime nowLocal = nowUtc.ToLocalTime();
        DateTime today = nowLocal.Date;

        (DateTime, DateTime) Day(DateTime localDay) =>
            (localDay.ToUniversalTime(), localDay.AddDays(1).ToUniversalTime());

        if (p.Contains("today")) return Day(today);
        if (p.Contains("yesterday")) return Day(today.AddDays(-1));
        if (p.Contains("this week")) return (today.AddDays(-(int)today.DayOfWeek).ToUniversalTime(), nowUtc);
        if (p.Contains("last week"))
        {
            DateTime startThis = today.AddDays(-(int)today.DayOfWeek);
            return (startThis.AddDays(-7).ToUniversalTime(), startThis.ToUniversalTime());
        }
        if (p.Contains("earlier") || p.Contains("recently") || p.Contains("just now") || p.Contains("last time"))
            return (nowUtc.AddHours(-24), nowUtc);

        foreach (DayOfWeek dow in Enum.GetValues<DayOfWeek>())
        {
            if (p.Contains(dow.ToString().ToLowerInvariant()))
            {
                int back = ((int)today.DayOfWeek - (int)dow + 7) % 7;
                if (back == 0) back = 7; // "tuesday" said on a Tuesday means LAST Tuesday
                return Day(today.AddDays(-back));
            }
        }
        return null; // unrecognized phrase → search all time
    }

    private static string Trim(string? s, int max)
    {
        s = (s ?? "").Trim();
        return s.Length <= max ? s : s[..max].TrimEnd() + "…";
    }
}
