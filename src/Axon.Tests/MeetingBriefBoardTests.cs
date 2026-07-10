using Axon;
using Axon.Storage;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers workstream W7's meeting_brief pure logic (fully OFFLINE, no I/O): "which meeting" resolution
/// (next-upcoming vs best-title-match vs not-found), keyword extraction, the derived email search query,
/// header formatting, the always-non-empty prep checklist, lenient raw-JSON parsing of calendar/email tool
/// results, and recap-bullet extraction. Also asserts every board shape <see cref="MeetingBriefBoard.Build"/>
/// can produce (calendar connected/not, event resolved/not, every section empty/populated) is a VALID
/// BoardSpec v2 per <see cref="BoardSpec.Validate"/> — the same discipline <c>DailyOpsBoardTests</c> applies
/// to <see cref="BriefingBoard"/>.
/// </summary>
public sealed class MeetingBriefBoardTests
{
    private static readonly DateTime NowUtc = new(2026, 7, 9, 12, 0, 0, DateTimeKind.Utc);

    private static CalendarEventRow Row(
        string title, DateTime? startUtc, string? startRaw = null,
        IReadOnlyList<string>? emails = null, IReadOnlyList<string>? names = null) =>
        new(EventKey: title + "|" + startRaw, Title: title, StartUtc: startUtc,
            StartRaw: startRaw ?? startUtc?.ToString("O"), EndRaw: null, Location: null, Description: null,
            AttendeeEmails: emails ?? Array.Empty<string>(), AttendeeNames: names ?? Array.Empty<string>());

    // ── IsNextRequest / ExtractKeywords ─────────────────────────────────────────

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("next", true)]
    [InlineData("Next", true)]
    [InlineData("my upcoming meeting", true)]
    [InlineData("the Acme sync", false)]
    [InlineData("my 3pm", false)]
    public void IsNextRequest_ClassifiesCorrectly(string? which, bool expected) =>
        Assert.Equal(expected, MeetingBriefResolver.IsNextRequest(which));

    [Fact]
    public void ExtractKeywords_DropsStopWordsAndShortWords_DedupesCaseInsensitively()
    {
        var terms = MeetingBriefResolver.ExtractKeywords("the Acme Acme sync about budget for Q3");
        Assert.Contains("Acme", terms);
        Assert.Contains("budget", terms);
        Assert.DoesNotContain("the", terms, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("sync", terms, StringComparer.OrdinalIgnoreCase); // stop word
        Assert.Equal(1, terms.Count(t => t.Equals("Acme", StringComparison.OrdinalIgnoreCase))); // deduped
    }

    // ── ResolveEvent ─────────────────────────────────────────────────────────────

    [Fact]
    public void ResolveEvent_NoEvents_ReturnsNull() =>
        Assert.Null(MeetingBriefResolver.ResolveEvent(Array.Empty<CalendarEventRow>(), null, NowUtc));

    [Fact]
    public void ResolveEvent_NextMode_PicksEarliestUpcoming()
    {
        var rows = new[]
        {
            Row("Later", NowUtc.AddHours(3)),
            Row("Soonest", NowUtc.AddMinutes(10)),
            Row("Past", NowUtc.AddHours(-2)),
        };
        var ev = MeetingBriefResolver.ResolveEvent(rows, which: "next", NowUtc);
        Assert.NotNull(ev);
        Assert.Equal("Soonest", ev!.Title);
    }

    [Fact]
    public void ResolveEvent_NextMode_IgnoresEventsThatAlreadyEndedAFewMinutesAgo_ButAllowsJustStarted()
    {
        // A meeting that started 2 minutes ago is still "the current/next" one (small grace window);
        // one that started 30 minutes ago is not.
        var rows = new[] { Row("JustStarted", NowUtc.AddMinutes(-2)), Row("LongOver", NowUtc.AddMinutes(-30)) };
        var ev = MeetingBriefResolver.ResolveEvent(rows, which: null, NowUtc);
        Assert.Equal("JustStarted", ev!.Title);
    }

    [Fact]
    public void ResolveEvent_NameHint_PicksBestTitleMatch()
    {
        var rows = new[]
        {
            Row("Acme quarterly sync", NowUtc.AddHours(1)),
            Row("Unrelated standup", NowUtc.AddHours(2)),
        };
        var ev = MeetingBriefResolver.ResolveEvent(rows, which: "the Acme call", NowUtc);
        Assert.NotNull(ev);
        Assert.Equal("Acme quarterly sync", ev!.Title);
    }

    [Fact]
    public void ResolveEvent_NameHint_NoKeywordMatchesAnything_ReturnsNull_HonestNotFound()
    {
        var rows = new[] { Row("Unrelated standup", NowUtc.AddHours(1)) };
        var ev = MeetingBriefResolver.ResolveEvent(rows, which: "the Zephyr contract review", NowUtc);
        Assert.Null(ev);
    }

    [Fact]
    public void ResolveEvent_NameHint_NoExtractableKeywords_FallsBackToEarliest()
    {
        // "hi there" has no words that survive ExtractKeywords (both are stop/short words), so this degrades
        // to "just show me the earliest upcoming thing" rather than finding nothing.
        var rows = new[] { Row("Standup", NowUtc.AddHours(1)), Row("Retro", NowUtc.AddHours(2)) };
        var ev = MeetingBriefResolver.ResolveEvent(rows, which: "hi", NowUtc);
        Assert.NotNull(ev);
    }

    // ── BuildEmailQuery ──────────────────────────────────────────────────────────

    [Fact]
    public void BuildEmailQuery_CombinesAttendeeDomainsNamesAndTitleKeywords()
    {
        var ev = new ResolvedMeetingEvent(
            "k", "Acme quarterly sync", NowUtc, NowUtc.ToString("O"), null, null, null,
            AttendeeEmails: new[] { "jane@acme.com" }, AttendeeNames: new[] { "Jane Doe" });
        string q = MeetingBriefResolver.BuildEmailQuery(ev);
        Assert.Contains("from:acme.com", q);
        Assert.Contains("Jane Doe", q);
        Assert.Contains("Acme", q);
    }

    [Fact]
    public void BuildEmailQuery_NoAttendeesOrKeywords_ReturnsEmpty()
    {
        var ev = new ResolvedMeetingEvent("k", "the", NowUtc, null, null, null, null,
            AttendeeEmails: Array.Empty<string>(), AttendeeNames: Array.Empty<string>());
        Assert.Equal("", MeetingBriefResolver.BuildEmailQuery(ev));
    }

    // ── FormatHeader / SpokenTimeSuffix ──────────────────────────────────────────

    [Fact]
    public void FormatHeader_NullEvent_AllDashes()
    {
        var (when, where, who) = MeetingBriefResolver.FormatHeader(null);
        Assert.Equal("—", when);
        Assert.Equal("—", where);
        Assert.Equal("—", who);
    }

    [Fact]
    public void FormatHeader_WithEvent_FormatsAllThreeFields()
    {
        var ev = new ResolvedMeetingEvent(
            "k", "Standup", NowUtc, "2026-07-09T15:00:00Z", "2026-07-09T15:30:00Z", "Room 4", null,
            AttendeeEmails: new[] { "bob@co.com" }, AttendeeNames: new[] { "Bob" });
        var (when, where, who) = MeetingBriefResolver.FormatHeader(ev);
        Assert.NotEqual("—", when);
        Assert.Equal("Room 4", where);
        Assert.Contains("Bob", who);
        Assert.Contains("bob@co.com", who);
    }

    [Fact]
    public void SpokenTimeSuffix_UnparseableOrNull_ReturnsEmpty()
    {
        Assert.Equal("", MeetingBriefResolver.SpokenTimeSuffix(null));
        Assert.Equal("", MeetingBriefResolver.SpokenTimeSuffix("not a date"));
    }

    [Fact]
    public void SpokenTimeSuffix_ValidDate_ReturnsAtPrefixedTime()
    {
        string s = MeetingBriefResolver.SpokenTimeSuffix("2026-07-09T15:00:00Z");
        Assert.StartsWith(" at ", s);
    }

    // ── BuildPrepChecklist ───────────────────────────────────────────────────────

    [Fact]
    public void BuildPrepChecklist_NeverEmpty()
    {
        var list = MeetingBriefResolver.BuildPrepChecklist(
            calendarConnected: true, ev: null, emailToolConnected: false, emailCount: 0,
            pastMeetingCount: 0, openTaskCount: 0);
        Assert.NotEmpty(list);
    }

    [Fact]
    public void BuildPrepChecklist_NoCalendar_FlagsAttentionItem()
    {
        var list = MeetingBriefResolver.BuildPrepChecklist(
            calendarConnected: false, ev: null, emailToolConnected: false, emailCount: 0,
            pastMeetingCount: 0, openTaskCount: 0);
        Assert.Contains(list, i => i.NeedsAttention);
    }

    [Fact]
    public void BuildPrepChecklist_EverythingCovered_NoAttentionItems()
    {
        var ev = new ResolvedMeetingEvent("k", "Standup", NowUtc, null, null, null, "Full agenda here",
            AttendeeEmails: Array.Empty<string>(), AttendeeNames: Array.Empty<string>());
        var list = MeetingBriefResolver.BuildPrepChecklist(
            calendarConnected: true, ev: ev, emailToolConnected: false, emailCount: 0,
            pastMeetingCount: 0, openTaskCount: 0);
        Assert.DoesNotContain(list, i => i.NeedsAttention);
    }

    // ── ParseCalendarEvents / ParseEmails (lenient raw-JSON parsing) ─────────────

    [Fact]
    public void ParseCalendarEvents_FlattensDateTimeObjectsAndReadsAttendees()
    {
        string raw = """
            {
              "events": [
                {
                  "id": "abc123",
                  "summary": "Acme sync",
                  "start": { "dateTime": "2026-07-09T15:00:00Z" },
                  "end": { "dateTime": "2026-07-09T15:30:00Z" },
                  "location": "Room 9",
                  "description": "Discuss Q3",
                  "attendees": [ { "email": "jane@acme.com", "displayName": "Jane" }, "bob@co.com" ]
                }
              ]
            }
            """;
        var rows = MeetingBriefResolver.ParseCalendarEvents(raw);
        Assert.Single(rows);
        var r = rows[0];
        Assert.Equal("Acme sync", r.Title);
        Assert.Equal("2026-07-09T15:00:00Z", r.StartRaw);
        Assert.Equal("Room 9", r.Location);
        Assert.Contains("jane@acme.com", r.AttendeeEmails);
        Assert.Contains("bob@co.com", r.AttendeeEmails);
        Assert.Contains("Jane", r.AttendeeNames);
        Assert.Equal("abc123", r.EventKey);
    }

    [Fact]
    public void ParseCalendarEvents_MalformedJson_ReturnsEmpty_NeverThrows() =>
        Assert.Empty(MeetingBriefResolver.ParseCalendarEvents("not json at all {{{"));

    [Fact]
    public void ParseEmails_MessagesContainer_ReadsSubjectFromAndSnippet()
    {
        string raw = """{"messages":[{"subject":"Re: Acme sync","from":"jane@acme.com","snippet":"see you there"}]}""";
        var rows = MeetingBriefResolver.ParseEmails(raw);
        Assert.Single(rows);
        Assert.Equal("Re: Acme sync", rows[0].Subject);
        Assert.Equal("jane@acme.com", rows[0].From);
        Assert.Equal("see you there", rows[0].Snippet);
    }

    [Fact]
    public void ParseEmails_MalformedJson_ReturnsEmpty_NeverThrows() =>
        Assert.Empty(MeetingBriefResolver.ParseEmails("{{{not json"));

    // ── MeetingRecallView.ExtractBullets ─────────────────────────────────────────

    [Fact]
    public void ExtractBullets_PullsBulletLinesUpToMax()
    {
        string recap = "Meeting recap\nTopics:\n  • First topic\n  • Second topic\n  • Third topic\n\nAction items:\n  • Do the thing\n";
        var bullets = MeetingRecallView.ExtractBullets(recap, max: 2);
        Assert.Equal(2, bullets.Count);
        Assert.Equal("First topic", bullets[0]);
    }

    [Fact]
    public void ExtractBullets_EmptyRecap_ReturnsEmpty() =>
        Assert.Empty(MeetingRecallView.ExtractBullets(null, max: 3));

    // ── MeetingBriefBoard.Build — always a valid BoardSpec ───────────────────────

    [Theory]
    [InlineData(false, false)] // no calendar, no event
    [InlineData(true, false)]  // calendar connected, no match found
    [InlineData(true, true)]   // calendar connected, event resolved
    public void Build_AlwaysProducesAValidBoardSpec(bool calendarConnected, bool withEvent)
    {
        ResolvedMeetingEvent? ev = withEvent
            ? new ResolvedMeetingEvent("k", "Standup", NowUtc, "2026-07-09T15:00:00Z", null, "Room 4", "Agenda text",
                AttendeeEmails: new[] { "bob@co.com" }, AttendeeNames: new[] { "Bob" })
            : null;

        string spec = MeetingBriefBoard.Build(
            title: withEvent ? "Standup" : "Meeting brief",
            calendarConnected: calendarConnected,
            ev: ev,
            emailToolConnected: true,
            emails: new[] { new EmailRow("Re: Standup", "bob@co.com", "see you there", "2026-07-09") },
            pastMeetings: Array.Empty<MeetingRecord>(),
            openTasks: new List<(string, string)> { ("Send deck", "tasks") },
            notes: Array.Empty<NoteRecord>(),
            recallHits: Array.Empty<RecallEventRecord>(),
            recallQuery: "Standup",
            checklist: new[] { "Everything looks covered." });

        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok, string.Join("; ", result.Errors));
    }

    [Fact]
    public void Build_EverySectionEmpty_StillValid()
    {
        string spec = MeetingBriefBoard.Build(
            title: "Meeting brief", calendarConnected: false, ev: null, emailToolConnected: false,
            emails: Array.Empty<EmailRow>(), pastMeetings: Array.Empty<MeetingRecord>(),
            openTasks: Array.Empty<(string, string)>(), notes: Array.Empty<NoteRecord>(),
            recallHits: Array.Empty<RecallEventRecord>(), recallQuery: null,
            checklist: new[] { "Connect Google Calendar in Settings to pull in agenda and attendees automatically." });

        var result = BoardSpec.Validate(spec);
        Assert.True(result.Ok, string.Join("; ", result.Errors));
    }
}
