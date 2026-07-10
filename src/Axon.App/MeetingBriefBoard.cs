using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Reasoning;
using Axon.Storage;

namespace Axon;

/// <summary>
/// Workstream W7 — the PRE-MEETING BRIEF: everything the user needs before ONE specific upcoming meeting,
/// as opposed to <see cref="BriefingBoard"/> (the generic daily weather/news/tasks board). Resolving "which
/// meeting" and gathering its related email/notes/past-meeting context is inherently sequential (the email
/// query depends on the resolved event's attendees), so — unlike the live, timer-refreshed daily board — this
/// board is a STATIC one-shot snapshot built entirely inside <see cref="MeetingBriefTool.ExecuteAsync"/>, the
/// same "no sources/refresh, just data+body" shape as <see cref="MeetingBoard.BuildRecapSpec"/>.
///
/// <para>Every value the JSON body reads is a build-time literal placed under <c>data.m.*</c> and referenced
/// via the standard <c>"$.m.field"</c> grammar (kept for renderer consistency even though nothing here is
/// live) — never inlined directly into component objects.</para>
/// </summary>
internal static class MeetingBriefBoard
{
    /// <summary>
    /// Assembles the BoardSpec v2 JSON. Every collection is optional/pre-capped by the caller; the board
    /// degrades a section to an honest one-line prompt when its data is empty/unavailable rather than
    /// rendering an empty shimmer.
    /// </summary>
    public static string Build(
        string title,
        bool calendarConnected,
        ResolvedMeetingEvent? ev,
        bool emailToolConnected,
        IReadOnlyList<EmailRow> emails,
        IReadOnlyList<MeetingRecord> pastMeetings,
        IReadOnlyList<(string Text, string ListName)> openTasks,
        IReadOnlyList<NoteRecord> notes,
        IReadOnlyList<RecallEventRecord> recallHits,
        string? recallQuery,
        IReadOnlyList<string> checklist)
    {
        var (when, where, who) = MeetingBriefResolver.FormatHeader(ev);

        var tasksItems = new JsonArray();
        foreach (var t in openTasks)
            tasksItems.Add(new JsonObject { ["title"] = t.Text, ["sub"] = t.ListName });

        var notesItems = new JsonArray();
        foreach (var n in notes)
            notesItems.Add(new JsonObject { ["title"] = n.Text });

        var emailItems = new JsonArray();
        foreach (var e in emails)
            emailItems.Add(new JsonObject
            {
                ["title"] = e.Subject,
                ["sub"] = e.From ?? "",
                ["meta"] = e.Date ?? "",
                ["text"] = e.Snippet ?? "",
            });

        JsonArray pastItems = MeetingRecallView.Items(pastMeetings);
        JsonArray recallItems = RecallView.Items(recallHits, recallQuery, DateTime.UtcNow);

        var checklistItems = new JsonArray();
        foreach (var c in checklist)
            checklistItems.Add(new JsonObject { ["title"] = c });

        string agenda = !string.IsNullOrWhiteSpace(ev?.Description) ? Trunc(ev!.Description!.Trim(), 600) : "No agenda in the invite.";

        var data = new JsonObject
        {
            ["m"] = new JsonObject
            {
                ["when"] = when,
                ["where"] = where,
                ["who"] = who,
                ["agenda"] = agenda,
                ["tasks"] = tasksItems,
                ["notes"] = notesItems,
                ["emails"] = emailItems,
                ["past"] = pastItems,
                ["recall"] = recallItems,
                ["checklist"] = checklistItems,
            },
        };

        var body = new JsonArray();

        // ── MEETING header: When/Where/Who when we resolved one, else an honest connect/no-match prompt ──
        body.Add(!calendarConnected
            ? TextSection("MEETING", "Connect Google Calendar in Settings → Connect apps (MCP) to see this " +
                                      "meeting's time, location, and attendees here.")
            : ev is null
                ? TextSection("MEETING", "Couldn't find a matching event on your calendar — showing what I " +
                                          "have from your local notes and tasks below.")
                : new JsonObject
                {
                    ["t"] = "section", ["title"] = "MEETING", ["span"] = 12,
                    ["body"] = new JsonArray
                    {
                        new JsonObject { ["t"] = "stat", ["label"] = "When",  ["value"] = "$.m.when",  ["span"] = 4, ["rows"] = 1 },
                        new JsonObject { ["t"] = "stat", ["label"] = "Where", ["value"] = "$.m.where", ["span"] = 4, ["rows"] = 1 },
                        new JsonObject { ["t"] = "kv",   ["label"] = "Who",   ["value"] = "$.m.who",   ["span"] = 4 },
                    },
                });

        // ── AGENDA: only meaningful once an event is resolved ──
        if (ev is not null)
            body.Add(new JsonObject
            {
                ["t"] = "section", ["title"] = "AGENDA", ["span"] = 12,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "text", ["span"] = 12, ["content"] = "$.m.agenda" } },
            });

        // ── PREP CHECKLIST: always non-empty (MeetingBriefResolver.BuildPrepChecklist guarantees >=1 item) ──
        body.Add(checklistItems.Count > 0
            ? new JsonObject
            {
                ["t"] = "section", ["title"] = "PREP CHECKLIST", ["span"] = 12,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.m.checklist", ["max"] = 8, ["span"] = 12 } },
            }
            : TextSection("PREP CHECKLIST", "Nothing flagged."));

        // ── WHAT YOU PROMISED: open tasks + recent notes side by side ──
        body.Add(openTasks.Count == 0 && notes.Count == 0
            ? TextSection("WHAT YOU PROMISED", "Nothing on your plate for this one yet.")
            : new JsonObject
            {
                ["t"] = "section", ["title"] = "WHAT YOU PROMISED", ["span"] = 12,
                ["body"] = new JsonArray
                {
                    new JsonObject { ["t"] = "list", ["items"] = "$.m.tasks", ["max"] = 8, ["span"] = 6 },
                    new JsonObject { ["t"] = "list", ["items"] = "$.m.notes", ["max"] = 5, ["span"] = 6 },
                },
            });

        // ── RELATED EMAILS ──
        body.Add(!emailToolConnected
            ? TextSection("RELATED EMAILS", "Connect Gmail (Google Workspace) in Settings → Connect apps " +
                                             "(MCP) to see related email threads here.")
            : emails.Count == 0
                ? TextSection("RELATED EMAILS", "No related emails found.")
                : new JsonObject
                {
                    ["t"] = "section", ["title"] = "RELATED EMAILS", ["span"] = 12,
                    ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.m.emails", ["max"] = 5, ["span"] = 12 } },
                });

        // ── PAST MEETINGS ──
        body.Add(pastMeetings.Count == 0
            ? TextSection("PAST MEETINGS", "No past meetings recorded on this topic yet — start one with " +
                                            "\"take meeting notes\".")
            : new JsonObject
            {
                ["t"] = "section", ["title"] = "PAST MEETINGS", ["span"] = 12,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.m.past", ["max"] = 5, ["span"] = 12 } },
            });

        // ── RECENTLY SEEN (recall) — mirrors BriefingBoard's own section; empty gracefully when Recall is off ──
        body.Add(new JsonObject
        {
            ["t"] = "section", ["title"] = "RECENTLY SEEN", ["span"] = 12,
            ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.m.recall", ["max"] = 3, ["span"] = 12 } },
        });

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = $"Brief — {title}",
            ["mode"] = "board",
            ["data"] = data,
            ["body"] = body,
        };
        return spec.ToJsonString();
    }

    private static JsonObject TextSection(string title, string content) => new()
    {
        ["t"] = "section", ["title"] = title, ["span"] = 12,
        ["body"] = new JsonArray { new JsonObject { ["t"] = "text", ["span"] = 12, ["content"] = content } },
    };

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "…";
}

/// <summary>One related email row, loosely parsed from a search_gmail_messages-shaped tool result.</summary>
internal sealed record EmailRow(string Subject, string? From, string? Snippet, string? Date);

/// <summary>
/// One calendar row parsed from a get_events-shaped tool result (after <see cref="BoardRuntime.NormalizeSourceResult"/>
/// flattens start/end {dateTime|date} objects and aliases summary/title/subject). <see cref="EventKey"/> is a
/// stable dedupe key: the row's own "id" when present, else a title+start composite — good enough to tell two
/// DIFFERENT events apart across repeated polls without ever needing to persist anything.
/// </summary>
internal sealed record CalendarEventRow(
    string EventKey, string Title, DateTime? StartUtc, string? StartRaw, string? EndRaw,
    string? Location, string? Description, IReadOnlyList<string> AttendeeEmails, IReadOnlyList<string> AttendeeNames)
{
    public ResolvedMeetingEvent ToResolved() =>
        new(EventKey, Title, StartUtc, StartRaw, EndRaw, Location, Description, AttendeeEmails, AttendeeNames);
}

/// <summary>The ONE calendar event a meeting_brief call resolved to (see <see cref="MeetingBriefResolver.ResolveEvent"/>).</summary>
internal sealed record ResolvedMeetingEvent(
    string EventKey, string Title, DateTime? StartUtc, string? StartRaw, string? EndRaw,
    string? Location, string? Description, IReadOnlyList<string> AttendeeEmails, IReadOnlyList<string> AttendeeNames);

/// <summary>
/// Pure, unit-testable logic for meeting_brief: parsing raw calendar/email tool results, resolving "which
/// meeting", building the derived email search query, formatting the header, and assembling the prep
/// checklist. No I/O anywhere in this class — every method takes already-fetched strings/records.
/// </summary>
internal static class MeetingBriefResolver
{
    private static readonly string[] ContainerKeys = { "events", "items", "results" };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "about", "meeting", "call", "sync", "brief", "prep", "prepare",
        "next", "upcoming", "my", "our", "today", "tomorrow", "please", "can", "you",
    };

    /// <summary>True when <paramref name="which"/> asks for the next upcoming meeting (blank counts as "next").</summary>
    public static bool IsNextRequest(string? which) =>
        string.IsNullOrWhiteSpace(which) ||
        which.Trim().Equals("next", StringComparison.OrdinalIgnoreCase) ||
        which.Contains("next meeting", StringComparison.OrdinalIgnoreCase) ||
        which.Contains("upcoming", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Picks the target event: the earliest upcoming row for a "next" request, or the row whose title shares
    /// the most keywords with <paramref name="which"/> for a name/time hint. Returns null when the event list
    /// is empty, or (name/hint mode) when NOTHING in the window matched any keyword — an honest "not found"
    /// is better than silently substituting an unrelated meeting.
    /// </summary>
    public static ResolvedMeetingEvent? ResolveEvent(IReadOnlyList<CalendarEventRow> events, string? which, DateTime nowUtc)
    {
        if (events.Count == 0) return null;

        if (IsNextRequest(which))
            return events
                .Where(e => e.StartUtc is null || e.StartUtc >= nowUtc.AddMinutes(-5))
                .OrderBy(e => e.StartUtc ?? DateTime.MaxValue)
                .FirstOrDefault()?.ToResolved();

        IReadOnlyList<string> terms = ExtractKeywords(which!);
        if (terms.Count == 0)
            return events.OrderBy(e => e.StartUtc ?? DateTime.MaxValue).FirstOrDefault()?.ToResolved();

        CalendarEventRow? best = null;
        int bestScore = 0;
        foreach (var e in events)
        {
            int score = terms.Count(t => e.Title.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (score > bestScore) { bestScore = score; best = e; }
        }
        return best?.ToResolved();
    }

    /// <summary>Words &gt;=3 chars, minus common filler/meeting-ish stop words. Pure, order-preserving, deduped.</summary>
    public static IReadOnlyList<string> ExtractKeywords(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        return text.Split(new[] { ' ', ',', '-', '\'', '"', '.', '!', '?', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && !StopWords.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Builds a search query from the resolved event's attendee domains/names plus a few title keywords.
    /// Empty when the event carries neither attendees nor extractable title words (caller skips the email
    /// fetch in that case). Deliberately does not try to exclude the user's own domain — unknowable here.
    /// </summary>
    public static string BuildEmailQuery(ResolvedMeetingEvent ev)
    {
        var terms = new List<string>();
        terms.AddRange(ev.AttendeeEmails
            .Select(e => { int at = e.IndexOf('@'); return at > 0 && at < e.Length - 1 ? "from:" + e[(at + 1)..] : null; })
            .Where(d => d is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase));
        terms.AddRange(ev.AttendeeNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(3));
        terms.AddRange(ExtractKeywords(ev.Title).Take(4));
        return string.Join(" OR ", terms.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Friendly When/Where/Who header strings; all "—" when no event resolved.</summary>
    public static (string When, string Where, string Who) FormatHeader(ResolvedMeetingEvent? ev)
    {
        if (ev is null) return ("—", "—", "—");
        string when = FormatWhen(ev.StartRaw, ev.EndRaw);
        string where = string.IsNullOrWhiteSpace(ev.Location) ? "—" : ev.Location!;
        var who = new List<string>(ev.AttendeeNames);
        foreach (string email in ev.AttendeeEmails)
            if (!who.Any(n => n.Contains(email, StringComparison.OrdinalIgnoreCase)))
                who.Add(email);
        string whoStr = who.Count > 0 ? string.Join(", ", who) : "—";
        return (when, where, whoStr);
    }

    private static string FormatWhen(string? startRaw, string? endRaw)
    {
        if (string.IsNullOrWhiteSpace(startRaw)) return "—";
        if (!DateTimeOffset.TryParse(startRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var s))
            return startRaw!;
        DateTimeOffset local = s.ToLocalTime();
        string when = local.ToString("dddd, d MMM 'at' h:mm tt", CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(endRaw) && DateTimeOffset.TryParse(endRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var e))
            when += $" – {e.ToLocalTime():h:mm tt}";
        return when;
    }

    /// <summary>" at 3:00 PM" suffix for the spoken summary, or "" when the start time is unknown/unparseable.</summary>
    public static string SpokenTimeSuffix(string? startRaw)
    {
        if (string.IsNullOrWhiteSpace(startRaw)) return "";
        return DateTimeOffset.TryParse(startRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var s)
            ? $" at {s.ToLocalTime():h:mm tt}"
            : "";
    }

    /// <summary>
    /// A short "what to check before you go in" list, ALWAYS at least 3 items (never an empty board section).
    /// Each item also carries whether it represents something worth the user's attention (used for the tool's
    /// spoken "N things need attention" count) — pure, so this is fully unit-testable.
    /// </summary>
    public static IReadOnlyList<(string Text, bool NeedsAttention)> BuildPrepChecklist(
        bool calendarConnected, ResolvedMeetingEvent? ev,
        bool emailToolConnected, int emailCount,
        int pastMeetingCount, int openTaskCount)
    {
        var items = new List<(string, bool)>();

        if (!calendarConnected)
            items.Add(("Connect Google Calendar in Settings to pull in agenda and attendees automatically.", true));
        else if (ev is null)
            items.Add(("No matching event found on your calendar — showing what I have from local notes and tasks.", true));
        else if (string.IsNullOrWhiteSpace(ev.Description))
            items.Add(("No agenda in the invite — consider asking the organizer for one.", true));
        else
            items.Add(("Agenda is in the invite — reviewed below.", false));

        if (emailToolConnected)
            items.Add(emailCount > 0
                ? ($"{emailCount} related email thread{(emailCount == 1 ? "" : "s")} below — worth a skim before you go in.", true)
                : ("No related emails found.", false));

        items.Add(pastMeetingCount > 0
            ? ("You've met about this before — see the recap below for context.", true)
            : ("No past meetings recorded on this topic yet.", false));

        items.Add(openTaskCount > 0
            ? ($"{openTaskCount} open task{(openTaskCount == 1 ? "" : "s")} might relate — check the list below.", true)
            : ("No open tasks flagged for this.", false));

        return items;
    }

    // ── Raw tool-result parsing (calendar/email) ────────────────────────────────

    /// <summary>
    /// Parses a get_events-shaped tool result into rows. Reuses <see cref="BoardRuntime.NormalizeSourceResult"/>
    /// for the summary/title alias + start/end {dateTime|date} flattening it already does for board sources,
    /// then pulls attendees/location/description/id itself (fields NormalizeSourceResult doesn't touch). Never
    /// throws — any parse failure yields an empty list so the caller degrades gracefully.
    /// </summary>
    public static IReadOnlyList<CalendarEventRow> ParseCalendarEvents(string rawJson)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(rawJson);
            node = BoardRuntime.NormalizeSourceResult(node);
            JsonArray? arr = FindContainer(node);
            if (arr is null) return Array.Empty<CalendarEventRow>();

            var rows = new List<CalendarEventRow>();
            foreach (var item in arr)
            {
                if (item is not JsonObject row) continue;
                string title = StringOf(row, "summary") ?? StringOf(row, "title") ?? "Untitled event";
                string? startRaw = StringOf(row, "start");
                string? endRaw = StringOf(row, "end");
                DateTime? startUtc = startRaw is not null &&
                    DateTimeOffset.TryParse(startRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
                    ? dto.UtcDateTime
                    : null;
                string? location = StringOf(row, "location");
                string? description = StringOf(row, "description");
                var (emails, names) = ExtractAttendees(row);
                string? id = StringOf(row, "id");
                string key = !string.IsNullOrWhiteSpace(id) ? id! : $"{title}|{startRaw}";
                rows.Add(new CalendarEventRow(key, title, startUtc, startRaw, endRaw, location, description, emails, names));
            }
            return rows;
        }
        catch { return Array.Empty<CalendarEventRow>(); }
    }

    /// <summary>
    /// Parses a search_gmail_messages-shaped tool result into rows. Gmail-style responses commonly nest under
    /// a "messages" container that <see cref="BoardRuntime.NormalizeSourceResult"/> doesn't recognize, so this
    /// checks that key directly too (additive fallback — same spirit as NormalizeSourceResult's own "data"
    /// fallback). Never throws.
    /// </summary>
    public static IReadOnlyList<EmailRow> ParseEmails(string rawJson)
    {
        try
        {
            var node = JsonNode.Parse(rawJson);
            if (node is not JsonObject obj) return Array.Empty<EmailRow>();
            JsonArray? arr = FindContainer(obj);
            if (arr is null && obj.TryGetPropertyValue("messages", out var mv) && mv is JsonArray marr) arr = marr;
            if (arr is null) return Array.Empty<EmailRow>();

            var rows = new List<EmailRow>();
            foreach (var item in arr)
            {
                if (item is not JsonObject row) continue;
                string subject = StringOf(row, "subject") ?? StringOf(row, "title") ?? "(no subject)";
                string? from = StringOf(row, "from") ?? StringOf(row, "sender");
                string? snippet = StringOf(row, "snippet") ?? StringOf(row, "preview") ?? StringOf(row, "body");
                string? date = StringOf(row, "date") ?? StringOf(row, "start");
                rows.Add(new EmailRow(subject, from, snippet, date));
            }
            return rows;
        }
        catch { return Array.Empty<EmailRow>(); }
    }

    private static JsonArray? FindContainer(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        foreach (string k in ContainerKeys)
            if (obj.TryGetPropertyValue(k, out var v) && v is JsonArray arr) return arr;
        if (obj.TryGetPropertyValue("data", out var dv) && dv is JsonArray darr) return darr;
        return null;
    }

    private static (List<string> Emails, List<string> Names) ExtractAttendees(JsonObject row)
    {
        var emails = new List<string>();
        var names = new List<string>();
        JsonArray? arr = null;
        foreach (string k in new[] { "attendees", "guests", "participants" })
            if (row.TryGetPropertyValue(k, out var v) && v is JsonArray a) { arr = a; break; }
        if (arr is null) return (emails, names);

        foreach (var item in arr)
        {
            if (item is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                if (s.Contains('@')) emails.Add(s); else names.Add(s);
            }
            else if (item is JsonObject o)
            {
                string? email = StringOf(o, "email");
                string? name = StringOf(o, "displayName") ?? StringOf(o, "name");
                if (email is not null) emails.Add(email);
                if (name is not null) names.Add(name);
            }
        }
        return (emails, names);
    }

    private static string? StringOf(JsonObject row, string key) =>
        row.TryGetPropertyValue(key, out var v) && v is JsonValue jv &&
        jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
}

/// <summary>
/// Turns a stored <see cref="MeetingRecord"/> into a compact board/voice item: title, "when · duration",
/// and up to a few recap bullet lines pulled out of the templated recap text. Shared by
/// <see cref="MeetingRecallTool"/> and <see cref="MeetingBriefBoard"/> so both surfaces read identically.
/// </summary>
internal static class MeetingRecallView
{
    public static JsonObject Item(MeetingRecord m)
    {
        string when = m.StartedUtc.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture);
        string duration = MeetingRecapBuilder.FormatDuration(TimeSpan.FromSeconds(m.DurationSec));
        IReadOnlyList<string> bullets = ExtractBullets(m.Recap, max: 3);
        return new JsonObject
        {
            ["title"] = m.Title,
            ["sub"] = $"{when} · {duration}",
            ["meta"] = bullets.Count > 0 ? bullets[0] : "",
            ["text"] = bullets.Count > 0 ? string.Join(" · ", bullets) : "No recap captured.",
        };
    }

    public static JsonArray Items(IReadOnlyList<MeetingRecord> records)
    {
        var arr = new JsonArray();
        foreach (var m in records) arr.Add(Item(m));
        return arr;
    }

    /// <summary>Pulls up to <paramref name="max"/> bullet lines ("  • …") out of a rendered recap block. Pure.</summary>
    public static IReadOnlyList<string> ExtractBullets(string? recap, int max)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(recap)) return result;
        foreach (string line in recap.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("•", StringComparison.Ordinal) || t.StartsWith("- ", StringComparison.Ordinal))
            {
                string bullet = t.TrimStart('•', '-', ' ').Trim();
                if (bullet.Length > 0 && bullet != "—") result.Add(bullet);
                if (result.Count >= max) break;
            }
        }
        return result;
    }
}

/// <summary>
/// The <c>meeting_brief</c> tool — the fix for the lexical trap where "brief me for my meeting" landed on
/// <see cref="ShowBriefingTool"/>'s generic daily board. Resolves ONE target calendar event (next-upcoming or
/// best title match), then gathers related email threads, past meetings on the same topic, open tasks, recent
/// notes, and a recall hit list — every source optional, the board degrading gracefully with no calendar
/// connected. Calendar/email calls go through the injected <see cref="_boardSourceGate"/> (the SAME
/// <c>ExecuteBoardSourceAsync</c> §12-gated, audit-logged, RAW path <see cref="BoardHost"/> itself uses for
/// live board sources) so an external/MCP read is never made without going through the gate — local-store
/// reads (meetings/tasks/notes/recall) bypass it entirely, exactly like <see cref="ShowBriefingTool"/> already
/// does for its own task-store seed read.
/// </summary>
public sealed class MeetingBriefTool : ITool
{
    public const string ToolName = "meeting_brief";
    private readonly IToolRegistry _registry;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;
    private readonly Func<string, JsonElement, CancellationToken, Task<GatedToolResult>>? _boardSourceGate;
    private readonly MeetingStore? _meetingStore;
    private readonly TaskListStore? _taskStore;
    private readonly RecallStore? _recallStore;

    /// <param name="boardSourceGate">
    /// The §12-gated raw-result runner for EXTERNAL tool calls (calendar/email) — pass the exact same
    /// delegate <see cref="BoardHost"/> itself was constructed with (typically
    /// <c>orchestratorRef?.ExecuteBoardSourceAsync</c>). Null skips external lookups entirely (the board still
    /// renders from local stores with an honest "connect" prompt).
    /// </param>
    public MeetingBriefTool(
        IToolRegistry registry, Action<ViewPayload?> render, BoardHost? boardHost,
        Func<string, JsonElement, CancellationToken, Task<GatedToolResult>>? boardSourceGate = null,
        MeetingStore? meetingStore = null, TaskListStore? taskStore = null, RecallStore? recallStore = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(render);
        _registry = registry;
        _render = render;
        _boardHost = boardHost;
        _boardSourceGate = boardSourceGate;
        _meetingStore = meetingStore;
        _taskStore = taskStore;
        _recallStore = recallStore;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Build a PRE-MEETING BRIEF for a specific upcoming meeting: who's in it, when/where, the invite's " +
                "agenda, related email threads, past meetings on the same topic, tasks/notes you've already " +
                "promised, and a prep checklist — all on one screen. Use whenever the user asks to prepare " +
                "for / brief them on a meeting: \"brief me for my 3pm\", \"prep me for the Acme call\", \"what do " +
                "I need to know before my next meeting\", \"get me ready for standup\". This is DIFFERENT from " +
                "show_briefing (the generic daily weather/news/tasks board) — use meeting_brief for ONE " +
                "specific meeting. Args: 'which' (optional — \"next\" for the next upcoming meeting within " +
                "24h [default], or a name/time hint like \"the Acme sync\" or \"my 3pm\"). Degrades gracefully " +
                "with no calendar connected (shows what's in local notes/tasks/recall instead). $0, read-only, " +
                "no confirmation needed. After it appears, speak the one-line summary.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "which": { "type": "string", "description": "'next' (default) for the next upcoming meeting, or a name/time hint like 'the Acme sync' or 'my 3pm'." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? which = ReadString(input, "which");
        bool nextMode = MeetingBriefResolver.IsNextRequest(which);

        // ── 1. Calendar: resolve a board-source-safe events tool (same detection show_briefing uses) ──
        string? calTool = _registry.Descriptors
            .Where(d => d.Name.StartsWith("mcp_", StringComparison.Ordinal) &&
                        d.Name.Contains("event", StringComparison.OrdinalIgnoreCase) &&
                        (d.Name.Contains("get", StringComparison.OrdinalIgnoreCase) ||
                         d.Name.Contains("list", StringComparison.OrdinalIgnoreCase) ||
                         d.Name.Contains("search", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(d => d.Name.Contains("get", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Name)
            .FirstOrDefault(name => _boardHost?.IsToolReadOnly(name) ?? false);

        bool calendarConnected = calTool is not null && _boardSourceGate is not null;
        ResolvedMeetingEvent? ev = null;
        if (calendarConnected)
        {
            DateTime nowUtc = DateTime.UtcNow;
            DateTime windowStart = nowUtc.AddHours(-1);
            DateTime windowEnd = nextMode ? nowUtc.AddHours(24) : nowUtc.AddDays(14);
            var args = new JsonObject
            {
                ["time_min"] = windowStart.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["time_max"] = windowEnd.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            };
            string? raw = await RunSourceAsync(calTool!, args, ct).ConfigureAwait(false);
            if (raw is not null)
            {
                var events = MeetingBriefResolver.ParseCalendarEvents(raw);
                ev = MeetingBriefResolver.ResolveEvent(events, which, nowUtc);
            }
        }

        // ── 2. Related emails: only worth a call once we have an event to search around ──
        string? gmailTool = _registry.Descriptors
            .Where(d => d.Name.StartsWith("mcp_", StringComparison.Ordinal) &&
                        d.Name.Contains("gmail", StringComparison.OrdinalIgnoreCase) &&
                        d.Name.Contains("search", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Name)
            .FirstOrDefault(name => _boardHost?.IsToolReadOnly(name) ?? false);
        bool emailToolConnected = gmailTool is not null && _boardSourceGate is not null;
        IReadOnlyList<EmailRow> emails = Array.Empty<EmailRow>();
        if (emailToolConnected && ev is not null)
        {
            string query = MeetingBriefResolver.BuildEmailQuery(ev);
            if (!string.IsNullOrWhiteSpace(query))
            {
                var args = new JsonObject { ["query"] = query };
                string? raw = await RunSourceAsync(gmailTool!, args, ct).ConfigureAwait(false);
                if (raw is not null) emails = MeetingBriefResolver.ParseEmails(raw);
            }
        }

        string? searchTerm = ev?.Title ?? (nextMode ? null : which);

        // ── 3. Past meetings (local store, no gate needed) ──
        IReadOnlyList<MeetingRecord> pastMeetings = Array.Empty<MeetingRecord>();
        if (_meetingStore is not null)
        {
            try { pastMeetings = await _meetingStore.SearchAsync(searchTerm, 5, ct).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log($"[MeetingBrief] past-meeting search failed: {ex.Message}"); }
        }

        // ── 4. Open tasks: flatten unchecked items across every list ──
        var openTasks = new List<(string Text, string ListName)>();
        if (_taskStore is not null)
        {
            try
            {
                var lists = await _taskStore.GetOverviewAsync(null, ct).ConfigureAwait(false);
                foreach (var l in lists)
                    foreach (var item in l.Items)
                        if (!item.Checked) openTasks.Add((item.Text, l.Name));
            }
            catch (Exception ex) { Logger.Log($"[MeetingBrief] tasks overview failed: {ex.Message}"); }
        }
        if (openTasks.Count > 8) openTasks = openTasks.Take(8).ToList();

        // ── 5. Recent notes ──
        IReadOnlyList<NoteRecord> notes = Array.Empty<NoteRecord>();
        if (_taskStore is not null)
        {
            try { notes = await _taskStore.SearchNotesAsync(searchTerm, 5, ct).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log($"[MeetingBrief] notes search failed: {ex.Message}"); }
        }

        // ── 6. Recall ──
        IReadOnlyList<RecallEventRecord> recallHits = Array.Empty<RecallEventRecord>();
        if (_recallStore is not null)
        {
            try { recallHits = await _recallStore.SearchAsync(searchTerm, null, 5, ct).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log($"[MeetingBrief] recall search failed: {ex.Message}"); }
        }

        string title = ev?.Title ?? (!string.IsNullOrWhiteSpace(which) && !nextMode ? which!.Trim() : "Meeting brief");

        var checklist = MeetingBriefResolver.BuildPrepChecklist(
            calendarConnected, ev, emailToolConnected, emails.Count, pastMeetings.Count, openTasks.Count);

        string specJson = MeetingBriefBoard.Build(
            title, calendarConnected, ev, emailToolConnected, emails,
            pastMeetings, openTasks, notes, recallHits, searchTerm,
            checklist.Select(c => c.Text).ToList());

        ToolResult rendered = await ShowViewTool.RenderSpecAsync(
                toolUseId, specJson, $"Brief — {title}", pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);
        if (rendered.IsError) return rendered;

        int attention = checklist.Count(c => c.NeedsAttention);
        string timeSuffix = MeetingBriefResolver.SpokenTimeSuffix(ev?.StartRaw);
        string spoken = attention > 0
            ? $"Your brief for {title}{timeSuffix} is on screen — {attention} thing{(attention == 1 ? "" : "s")} need attention."
            : $"Your brief for {title}{timeSuffix} is on screen.";
        return ToolResult.Ok(toolUseId, spoken);
    }

    private async Task<string?> RunSourceAsync(string toolName, JsonObject args, CancellationToken ct)
    {
        if (_boardSourceGate is null) return null;
        try
        {
            JsonElement inputEl = JsonDocument.Parse(args.ToJsonString()).RootElement;
            GatedToolResult result = await _boardSourceGate(toolName, inputEl, ct).ConfigureAwait(false);
            return result.IsError ? null : result.Content;
        }
        catch (Exception ex)
        {
            Logger.Log($"[MeetingBrief] source '{toolName}' failed: {ex.Message}");
            return null;
        }
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
