using System;
using System.Collections.Generic;
using System.Linq;
using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Exhaustive coverage for the PURE, $0/offline recap template (<see cref="MeetingRecapBuilder"/>) and the
/// interleaving helper (<see cref="MeetingInterleave"/>) — workstream F2. Locks: action-item detection
/// (imperative verb + cue phrases, 20+ theory cases), topic-gap openers, participant hints, "Me/Them"
/// interleaving by capture time, and the rendered recap text sections.
/// </summary>
public sealed class MeetingRecapBuilderTests
{
    private static MeetingTranscriptLine Me(string text, double atSec = 0) =>
        new(MeetingSpeaker.Me, text, TimeSpan.FromSeconds(atSec));

    private static MeetingTranscriptLine Them(string text, double atSec = 0) =>
        new(MeetingSpeaker.Them, text, TimeSpan.FromSeconds(atSec));

    // ── Action-item detection (the heuristic core) ────────────────────────────────────────────────

    [Theory]
    // Imperative-verb openers
    [InlineData("Send the deck to Maria.")]
    [InlineData("Schedule a follow-up with the client.")]
    [InlineData("Email the notes to everyone.")]
    [InlineData("Review the PR before Friday.")]
    [InlineData("Assign the ticket to Sam.")]
    [InlineData("Fix the login bug.")]
    [InlineData("Create a shared doc.")]
    [InlineData("Ping me when it's done.")]
    [InlineData("Book the conference room.")]
    [InlineData("Update the roadmap.")]
    // Cue phrases
    [InlineData("I'll follow up tomorrow.")]
    [InlineData("We'll schedule the review.")]
    [InlineData("Let's finalize the budget.")]
    [InlineData("We need to update the roadmap.")]
    [InlineData("I need to call the vendor.")]
    [InlineData("Don't forget to book the room.")]
    [InlineData("Action item: ship the release.")]
    [InlineData("Make sure the tests pass.")]
    [InlineData("We should revisit pricing.")]
    [InlineData("Let us sync on Monday.")]
    public void LooksLikeActionItem_True(string sentence)
        => Assert.True(MeetingRecapBuilder.LooksLikeActionItem(sentence));

    [Theory]
    [InlineData("The weather is nice today.")]
    [InlineData("That sounds good to me.")]
    [InlineData("I think the design looks great.")]
    [InlineData("It was a productive discussion.")]
    [InlineData("Thanks everyone for joining.")]
    [InlineData("The revenue grew last quarter.")]
    [InlineData("He sent it yesterday.")]
    [InlineData("We reviewed the numbers.")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Yeah.")]
    public void LooksLikeActionItem_False(string sentence)
        => Assert.False(MeetingRecapBuilder.LooksLikeActionItem(sentence));

    [Fact]
    public void ActionItems_Labels_By_Speaker_And_Cleans()
    {
        var lines = new List<MeetingTranscriptLine>
        {
            Me("So, I'll send the deck. Also let's book the room."),
            Them("The numbers look fine."),
            Them("We need to review the contract."),
        };
        var actions = MeetingRecapBuilder.ActionItems(lines);

        // Two action sentences from the "Me" line, one from a "Them" line; the neutral line yields none.
        Assert.Equal(3, actions.Count);
        Assert.All(actions.Take(2), a => Assert.StartsWith("Me: ", a));
        Assert.StartsWith("Them: ", actions[2]);
        Assert.Contains(actions, a => a.Contains("I'll send the deck", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(actions, a => a.Contains("review the contract", StringComparison.OrdinalIgnoreCase));
    }

    // ── Topic openers (gap segmentation) ──────────────────────────────────────────────────────────

    [Fact]
    public void TopicOpeners_Splits_On_Gaps()
    {
        var lines = new List<MeetingTranscriptLine>
        {
            Me("Let's start with the budget.", atSec: 0),
            Them("Sounds good.", atSec: 10),          // same topic (10s gap < 45s)
            Me("Now onto hiring.", atSec: 120),        // new topic (110s gap > 45s)
            Them("Two open roles.", atSec: 130),
        };
        var openers = MeetingRecapBuilder.TopicOpeners(lines, MeetingRecapBuilder.TopicGap);

        Assert.Equal(2, openers.Count);
        Assert.Contains("budget", openers[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hiring", openers[1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TopicOpeners_Empty_Transcript_Is_Empty()
        => Assert.Empty(MeetingRecapBuilder.TopicOpeners(Array.Empty<MeetingTranscriptLine>(), MeetingRecapBuilder.TopicGap));

    // ── Participants hint ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Participants_Reports_Both_Sides()
    {
        var lines = new List<MeetingTranscriptLine> { Me("hi", 0), Them("hello", 1) };
        var p = MeetingRecapBuilder.Participants(lines);
        Assert.Equal(2, p.Count);
        Assert.Contains(p, s => s.Contains("microphone", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(p, s => s.Contains("system audio", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Participants_Mic_Only()
    {
        var p = MeetingRecapBuilder.Participants(new List<MeetingTranscriptLine> { Me("hi", 0) });
        Assert.Single(p);
        Assert.Contains("microphone", p[0], StringComparison.OrdinalIgnoreCase);
    }

    // ── Interleaving ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Interleave_Orders_By_Capture_Time()
    {
        var unordered = new List<MeetingTranscriptLine>
        {
            Them("third", atSec: 30),
            Me("first", atSec: 0),
            Them("second", atSec: 15),
        };
        var ordered = MeetingInterleave.Order(unordered);
        Assert.Equal(new[] { "first", "second", "third" }, ordered.Select(l => l.Text).ToArray());
    }

    [Fact]
    public void Interleave_Is_Stable_On_Ties()
    {
        var a = Me("a", atSec: 5);
        var b = Them("b", atSec: 5);
        var ordered = MeetingInterleave.Order(new[] { a, b });
        Assert.Same(a, ordered[0]);   // insertion order preserved on equal timestamps
        Assert.Same(b, ordered[1]);
    }

    // ── Rendered recap ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Build_Produces_Sectioned_Recap_And_Transcript()
    {
        var lines = new List<MeetingTranscriptLine>
        {
            Me("Let's kick off the sprint.", atSec: 0),
            Them("Sounds good.", atSec: 5),
            Me("I'll send the invites.", atSec: 8),
        };
        var recap = MeetingRecapBuilder.Build(lines, TimeSpan.FromMinutes(12));

        Assert.Equal(3, recap.LineCount);
        Assert.Equal(2, recap.Participants.Count);
        Assert.NotEmpty(recap.Topics);
        Assert.Contains(recap.ActionItems, a => a.Contains("send the invites", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Me: Let's kick off the sprint.", recap.TranscriptText);
        Assert.Contains("Them: Sounds good.", recap.TranscriptText);
        Assert.Contains("Action items:", recap.RecapText);
        Assert.Contains("Duration: 12m", recap.RecapText);
    }

    [Fact]
    public void Build_Empty_Is_Safe()
    {
        var recap = MeetingRecapBuilder.Build(Array.Empty<MeetingTranscriptLine>(), TimeSpan.Zero);
        Assert.Equal(0, recap.LineCount);
        Assert.Empty(recap.ActionItems);
        Assert.Empty(recap.Topics);
        Assert.Equal("", recap.TranscriptText);
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(45, "0:45")]
    [InlineData(90, "1m 30s")]
    [InlineData(3720, "1h 02m")]
    public void FormatDuration_Cases(int seconds, string expected)
        => Assert.Equal(expected, MeetingRecapBuilder.FormatDuration(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(65, "1:05")]
    [InlineData(3661, "1:01:01")]
    public void FormatClock_Cases(int seconds, string expected)
        => Assert.Equal(expected, MeetingRecapBuilder.FormatClock(TimeSpan.FromSeconds(seconds)));
}
