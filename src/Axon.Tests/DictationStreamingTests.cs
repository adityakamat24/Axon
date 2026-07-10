using System.Collections.Generic;
using System.Linq;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Locks the PURE <see cref="DictationStreamer"/> that drives STREAMING dictation: each ASR final is
/// post-processed and injected as it settles, a boundary "scratch that" deletes the previous injected segment via
/// a precise backspace count tracked in a bounded ring, over-long segments and drained/evicted rings fall back to a
/// notice, and consecutive segments are space-separated.
/// </summary>
public sealed class DictationStreamingTests
{
    private static DictationStreamer.InjectText Inject(IReadOnlyList<DictationStreamer.StreamAction> a)
        => Assert.IsType<DictationStreamer.InjectText>(Assert.Single(a));

    [Fact]
    public void FirstSegment_PostProcessed_NoLeadingSpace()
    {
        var s = new DictationStreamer();
        Assert.Equal("Hello world.", Inject(s.Push("hello world")).Text);
    }

    [Fact]
    public void SecondSegment_GetsLeadingSpaceSeparator()
    {
        // A lone word stays bare (no terminal period) per DictationPostProcessor; the 2nd gets a leading separator.
        var s = new DictationStreamer();
        Assert.Equal("Hello", Inject(s.Push("hello")).Text);
        Assert.Equal(" There", Inject(s.Push("there")).Text);
    }

    [Fact]
    public void PostProcessor_Integration_FillersAndSpokenPunctuation()
    {
        var s = new DictationStreamer();
        Assert.Equal("Hello, world.", Inject(s.Push("um hello comma world")).Text);
    }

    [Fact]
    public void Verbatim_Options_PreserveExactly()
    {
        var s = new DictationStreamer(DictationPostProcessor.Verbatim);
        Assert.Equal("Hello World", Inject(s.Push("Hello World")).Text); // no casing change, no terminal period
    }

    [Fact]
    public void BoundaryScratchThat_DeletesPreviousSegment_ByExactLength()
    {
        var s = new DictationStreamer();
        string first = Inject(s.Push("hello world")).Text; // "Hello world." (12 chars, no leading space)

        var scratch = s.Push("scratch that");
        var del = Assert.IsType<DictationStreamer.DeleteChars>(Assert.Single(scratch));
        Assert.Equal(first.Length, del.Count);
        Assert.Equal(0, s.RingCount);

        // The ring is empty and nothing was evicted → the next segment injects with no leading space.
        Assert.Equal("Bye", Inject(s.Push("bye")).Text);
    }

    [Fact]
    public void ScratchThat_WithRemainder_DeletesThenInjects()
    {
        var s = new DictationStreamer();
        string first = Inject(s.Push("hello")).Text; // "Hello" (5, lone word → no period)

        var actions = s.Push("scratch that goodbye");
        Assert.Equal(2, actions.Count);
        Assert.Equal(first.Length, Assert.IsType<DictationStreamer.DeleteChars>(actions[0]).Count);
        Assert.Equal("Goodbye", Assert.IsType<DictationStreamer.InjectText>(actions[1]).Text);
    }

    [Fact]
    public void ScratchThat_OnEmptyRing_Notices()
    {
        var s = new DictationStreamer();
        var a = s.Push("scratch that");
        var notice = Assert.IsType<DictationStreamer.Notice>(Assert.Single(a));
        Assert.Contains("nothing", notice.Message);
    }

    [Fact]
    public void OverLongSegment_ScratchFallsBackToNotice()
    {
        var s = new DictationStreamer();
        string big = string.Join(" ", Enumerable.Repeat("word", 150)); // post-processes well past 400 chars
        var inj = Inject(s.Push(big));
        Assert.True(inj.Text.Length > DictationStreamer.MaxScratchChars);

        var a = s.Push("scratch that");
        var notice = Assert.IsType<DictationStreamer.Notice>(Assert.Single(a));
        Assert.Contains("manually", notice.Message);
        Assert.Equal(0, s.RingCount); // still popped from the ring even though it wasn't backspace-deleted
    }

    [Fact]
    public void EmptyOrWhitespaceSegment_NoActions()
    {
        var s = new DictationStreamer();
        Assert.Empty(s.Push(""));
        Assert.Empty(s.Push("   "));
        Assert.Empty(s.Push(null));
    }

    [Fact]
    public void Ring_IsCountBounded_AndEvictedSegmentsAreUnscratchable()
    {
        var s = new DictationStreamer();
        int pushes = DictationStreamer.MaxRingSegments + 6;
        for (int i = 0; i < pushes; i++) s.Push($"word{i}");

        Assert.True(s.RingCount <= DictationStreamer.MaxRingSegments); // count bound enforced

        // Scratch every retained segment, then one more: the evicted oldest can no longer be reached.
        int retained = s.RingCount;
        for (int i = 0; i < retained; i++)
            Assert.IsType<DictationStreamer.DeleteChars>(Assert.Single(s.Push("scratch that")));

        var overshoot = Assert.IsType<DictationStreamer.Notice>(Assert.Single(s.Push("scratch that")));
        Assert.Contains("too far back", overshoot.Message);
    }
}
