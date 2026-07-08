using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Exhaustive theory coverage for <see cref="DictationPostProcessor"/> — the PURE, $0/offline cleanup that turns a
/// raw ASR word-stream into insert-ready prose BEFORE it lands at the cursor. Locks: sentence casing, terminal
/// punctuation, spoken-punctuation commands, filler collapse, "scratch that" over the segment ring buffer,
/// idempotence, the verbatim (code/terminal) preserve-exactly profile, and culture-invariance.
/// </summary>
public sealed class DictationPostProcessorTests
{
    // ── Sentence casing + terminal punctuation ────────────────────────────────────────────────────────────
    [Theory]
    [InlineData("hello world", "Hello world.")]
    [InlineData("the deploy is green", "The deploy is green.")]
    [InlineData("already Capitalized here", "Already Capitalized here.")]
    [InlineData("already ends here.", "Already ends here.")]        // no double terminal
    [InlineData("a question already?", "A question already?")]      // ? is a terminator — untouched
    [InlineData("shout it!", "Shout it!")]                          // ! terminator — untouched
    public void Casing_And_Terminal(string raw, string expected)
        => Assert.Equal(expected, DictationPostProcessor.Process(raw));

    // A LONE word / field-fill is left bare (no annoying trailing period in a search box).
    [Theory]
    [InlineData("yes", "Yes")]
    [InlineData("restaurants", "Restaurants")]
    [InlineData("ok.", "Ok.")]
    public void SingleWord_IsNotTerminated(string raw, string expected)
        => Assert.Equal(expected, DictationPostProcessor.Process(raw));

    // ── Standalone "I" and its contractions ───────────────────────────────────────────────────────────────
    [Theory]
    [InlineData("i think i am right", "I think I am right.")]
    [InlineData("well i'm not sure", "Well I'm not sure.")]
    [InlineData("i'll do it and i've done it", "I'll do it and I've done it.")]
    [InlineData("my iphone is an item", "My iphone is an item.")]   // never touch words that merely start with i
    public void StandaloneI_IsCapitalized(string raw, string expected)
        => Assert.Equal(expected, DictationPostProcessor.Process(raw));

    // ── Spoken punctuation commands ───────────────────────────────────────────────────────────────────────
    [Theory]
    [InlineData("hello comma world", "Hello, world.")]
    [InlineData("wait period done", "Wait. Done.")]                 // period ends a sentence → next word re-capitalized
    [InlineData("really question mark yes", "Really? Yes.")]
    [InlineData("stop exclamation mark now", "Stop! Now.")]
    [InlineData("go exclamation point now", "Go! Now.")]
    [InlineData("done full stop next", "Done. Next.")]
    [InlineData("list colon one", "List: one.")]
    [InlineData("wait semicolon then go", "Wait; then go.")]
    public void SpokenPunctuation_BecomesSymbols(string raw, string expected)
        => Assert.Equal(expected, DictationPostProcessor.Process(raw));

    [Fact]
    public void SpokenNewParagraph_InsertsBlankLine()
        // Conservative: only the FINAL sentence gets an invented terminal period; the break itself does not add one.
        => Assert.Equal("First line\n\nSecond line.",
            DictationPostProcessor.Process("first line new paragraph second line"));

    [Fact]
    public void SpokenNewLine_InsertsSingleBreak()
        => Assert.Equal("First.\nSecond.",
            DictationPostProcessor.Process("first period new line second"));

    // ── Filler collapse ───────────────────────────────────────────────────────────────────────────────────
    [Theory]
    [InlineData("um so the uh plan is ready", "So the plan is ready.")]
    [InlineData("erm hello there", "Hello there.")]
    [InlineData("well um uh yes", "Well yes.")]
    [InlineData("the album is umm great", "The album is great.")]   // "album" not stripped; standalone "umm" is
    public void Fillers_AreDropped(string raw, string expected)
        => Assert.Equal(expected, DictationPostProcessor.Process(raw));

    // ── scratch that — the segment ring buffer ────────────────────────────────────────────────────────────
    [Fact]
    public void ScratchThat_DropsCurrentInProgressWords_WithinOneSegment()
        // "hello world" dropped; only the lone word "goodbye" remains → not terminated (single-word rule).
        => Assert.Equal("Goodbye", DictationPostProcessor.Process("hello world scratch that goodbye"));

    [Fact]
    public void ScratchThat_AtSegmentBoundary_DropsPreviousSegment()
    {
        var segments = new List<string> { "meeting at three", "scratch that meeting at four" };
        Assert.Equal("Meeting at four.", DictationPostProcessor.Process(segments));
    }

    [Fact]
    public void ScratchThat_Alone_DropsPreviousSegment_LeavingNothing()
    {
        var segments = new List<string> { "delete this", "scratch that" };
        Assert.Equal("", DictationPostProcessor.Process(segments));
    }

    [Fact]
    public void ScratchThat_Repeated_DropsMultipleSegments()
    {
        var segments = new List<string> { "one", "two", "scratch that", "scratch that three" };
        // "two" dropped by first scratch; "one" dropped by second; "three" survives.
        Assert.Equal("Three", DictationPostProcessor.Process(segments));
    }

    [Fact]
    public void ScratchThat_WithNothingToDrop_IsHarmless()
        => Assert.Equal("Hello", DictationPostProcessor.Process("scratch that hello"));

    // ── Idempotence: Process(Process(x)) == Process(x) ────────────────────────────────────────────────────
    [Theory]
    [InlineData("um so the deploy is uh blocked comma we ship tomorrow new paragraph tell the team")]
    [InlineData("i think i'm done period next thing")]
    [InlineData("hello world scratch that goodbye")]
    [InlineData("really question mark yes exclamation mark")]
    [InlineData("just one line")]
    [InlineData("yes")]
    public void Process_IsIdempotent(string raw)
    {
        string once = DictationPostProcessor.Process(raw);
        string twice = DictationPostProcessor.Process(once);
        Assert.Equal(once, twice);
    }

    // ── Verbatim (code/terminal) profile: preserve casing + identifiers EXACTLY ────────────────────────────
    [Fact]
    public void Verbatim_PreservesCasingAndIdentifiers()
    {
        // "i" stays lowercase (a loop variable), no terminal period, no spoken-punct rewriting, no filler pass.
        string raw = "for i in range period do";
        Assert.Equal("for i in range period do", DictationPostProcessor.Process(raw, DictationPostProcessor.Verbatim));
    }

    [Fact]
    public void Verbatim_StillHonorsScratchThat()
        => Assert.Equal("keepThis",
            DictationPostProcessor.Process("dropThis scratch that keepThis", DictationPostProcessor.Verbatim));

    // ── Empty / whitespace / null inputs ──────────────────────────────────────────────────────────────────
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\n")]
    public void Emptyish_Input_YieldsEmpty(string raw)
        => Assert.Equal("", DictationPostProcessor.Process(raw));

    [Fact]
    public void Null_Input_YieldsEmpty()
    {
        Assert.Equal("", DictationPostProcessor.Process((string?)null));
        Assert.Equal("", DictationPostProcessor.Process((IReadOnlyList<string>?)null));
    }

    // ── Options toggles ───────────────────────────────────────────────────────────────────────────────────
    [Fact]
    public void AutoCapitalize_Off_LeavesCase()
        => Assert.Equal("hello world.",
            DictationPostProcessor.Process("hello world", new DictationPostProcessor.Options(AutoCapitalize: false)));

    [Fact]
    public void AutoTerminate_Off_LeavesNoPeriod()
        => Assert.Equal("Hello world",
            DictationPostProcessor.Process("hello world", new DictationPostProcessor.Options(AutoTerminate: false)));

    [Fact]
    public void RemoveFillers_Off_KeepsThem()
        => Assert.Equal("Um hello.",
            DictationPostProcessor.Process("um hello", new DictationPostProcessor.Options(RemoveFillers: false)));

    [Fact]
    public void SpokenPunctuation_Off_KeepsWords()
        => Assert.Equal("Hello comma world.",
            DictationPostProcessor.Process("hello comma world", new DictationPostProcessor.Options(SpokenPunctuation: false)));

    // ── Culture-invariance: the Turkish-i trap ────────────────────────────────────────────────────────────
    [Fact]
    public void Casing_IsCultureInvariant_TurkishI()
    {
        var prior = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("tr-TR");
            // Under tr-TR, a culture-sensitive ToUpper("i") is "İ" (dotted capital). We must get plain ASCII "I".
            string result = DictationPostProcessor.Process("i think");
            Assert.Equal("I think.", result);
            Assert.DoesNotContain("İ", result); // no dotted capital I
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = prior;
        }
    }

    // ── A full, realistic sentence combining several rules ────────────────────────────────────────────────
    [Fact]
    public void Realistic_Combined_Pass()
    {
        string raw = "um hey comma i'll ship the fix today period thanks";
        Assert.Equal("Hey, I'll ship the fix today. Thanks.", DictationPostProcessor.Process(raw));
    }
}
