using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SentenceBuffer"/> — the streaming-TTS helper that turns model text deltas into whole
/// sentences. Asserts it emits a sentence at <c>. ! ?</c>-followed-by-whitespace (or newline), does NOT split
/// decimals ("3.14") or short abbreviations ("Mr."), reassembles across deltas, and flushes the remainder.
/// </summary>
public sealed class SentenceBufferTests
{
    [Fact]
    public void EmitsCompleteSentence_OnTrailingSpace()
    {
        var b = new SentenceBuffer();
        var ready = b.Append("Hello there, friend. ");
        Assert.Equal(new[] { "Hello there, friend." }, ready);
    }

    [Fact]
    public void Reassembles_AcrossDeltas()
    {
        var b = new SentenceBuffer();
        Assert.Empty(b.Append("Hello "));
        Assert.Empty(b.Append("world"));
        var ready = b.Append(". Next one is also long. ");
        Assert.Equal(new[] { "Hello world.", "Next one is also long." }, ready);
    }

    [Fact]
    public void DoesNotSplitDecimals()
    {
        var b = new SentenceBuffer();
        var ready = b.Append("The price is 3.14 dollars today. ");
        Assert.Equal(new[] { "The price is 3.14 dollars today." }, ready);
    }

    [Fact]
    public void DoesNotSplitShortAbbreviation()
    {
        var b = new SentenceBuffer();
        var ready = b.Append("Mr. Smith is right here. ");
        Assert.Equal(new[] { "Mr. Smith is right here." }, ready);
    }

    [Fact]
    public void NewlineEndsASentence()
    {
        var b = new SentenceBuffer();
        var ready = b.Append("First line is long enough\nsecond");
        Assert.Equal(new[] { "First line is long enough" }, ready);
        Assert.Equal("second", b.Flush());
    }

    [Fact]
    public void Flush_ReturnsRemainder_WithoutTrailingPunct()
    {
        var b = new SentenceBuffer();
        Assert.Empty(b.Append("No trailing punctuation here"));
        Assert.Equal("No trailing punctuation here", b.Flush());
        Assert.Null(b.Flush()); // empty after
    }

    [Fact]
    public void EmptyOrWhitespaceDelta_NoEmit()
    {
        var b = new SentenceBuffer();
        Assert.Empty(b.Append(""));
        Assert.Empty(b.Append(null));
        Assert.Null(b.Flush());
    }
}
