using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Locks the PURE <see cref="MarkdownToSpeech"/> stripper: emphasis/headers/code/links/strike unwrap to their
/// text, bullet + numbered lists collapse to one "a, b, and c" clause, paragraphs gain terminal punctuation, and
/// the <see cref="MarkdownToSpeech.ForSpeaking"/> length safeguard trims a long reply to two sentences only when a
/// board is on screen.
/// </summary>
public sealed class MarkdownToSpeechTests
{
    [Theory]
    [InlineData("**bold**", "bold.")]
    [InlineData("__bold__", "bold.")]
    [InlineData("*italic*", "italic.")]
    [InlineData("_under_", "under.")]
    [InlineData("~~gone~~ now", "gone now.")]
    [InlineData("# Heading", "Heading.")]
    [InlineData("## Sub heading", "Sub heading.")]
    [InlineData("`code`", "code.")]
    [InlineData("Use `npm install` now", "Use npm install now.")]
    [InlineData("Here is a [link](http://x.com)", "Here is a link.")]
    [InlineData("![alt text](http://img.png)", "alt text.")]
    [InlineData("> quoted text", "quoted text.")]
    [InlineData("**Done.** Deployed 3 files.", "Done. Deployed 3 files.")]
    [InlineData("**bold** and *italic*", "bold and italic.")]
    [InlineData("plain sentence", "plain sentence.")]
    [InlineData("Already done.", "Already done.")]
    [InlineData("What now?", "What now?")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ToSpeech_StripsMarkdown(string? input, string expected)
        => Assert.Equal(expected, MarkdownToSpeech.ToSpeech(input));

    [Fact]
    public void ToSpeech_BulletList_CommaAndJoined()
        => Assert.Equal("eggs, milk, and bread.", MarkdownToSpeech.ToSpeech("- eggs\n- milk\n- bread"));

    [Fact]
    public void ToSpeech_TwoItemList_AndJoined()
        => Assert.Equal("first and second.", MarkdownToSpeech.ToSpeech("1. first\n2. second"));

    [Fact]
    public void ToSpeech_HeaderThenList()
        => Assert.Equal("Shopping. a and b.", MarkdownToSpeech.ToSpeech("# Shopping\n- a\n- b"));

    [Fact]
    public void ToSpeech_Paragraphs_EachTerminated()
        => Assert.Equal("Para one. Para two.", MarkdownToSpeech.ToSpeech("Para one\n\nPara two"));

    [Fact]
    public void ToSpeech_FencedCode_KeepsInnerAsProse()
        => Assert.Equal("dotnet build.", MarkdownToSpeech.ToSpeech("```\ndotnet build\n```"));

    [Theory]
    [InlineData("One. Two. Three. Four.", 2, "One. Two.")]
    [InlineData("Only one sentence here.", 2, "Only one sentence here.")]
    [InlineData("First! Second? Third.", 2, "First! Second?")]
    public void FirstSentences_TakesLeadingSentences(string text, int n, string expected)
        => Assert.Equal(expected, MarkdownToSpeech.FirstSentences(text, n));

    [Fact]
    public void ForSpeaking_WithBoard_TrimsLongReplyToTwoSentences()
    {
        string reply = "First sentence about the result. Second sentence with more detail. " +
                       "Third sentence that keeps going. Fourth sentence to pad this well past four hundred " +
                       "characters so the safeguard is exercised deterministically and not by accident, adding " +
                       "still more words here until we are comfortably beyond the four hundred character limit " +
                       "that gates the two-sentence clip when a board is up on the canvas for the user to read.";
        Assert.True(reply.Length > 400);

        string spokenWithBoard = MarkdownToSpeech.ForSpeaking(reply, boardOnScreen: true);
        Assert.Equal("First sentence about the result. Second sentence with more detail.", spokenWithBoard);

        // With nothing on the canvas, the whole (stripped) reply is spoken.
        string spokenNoBoard = MarkdownToSpeech.ForSpeaking(reply, boardOnScreen: false);
        Assert.True(spokenNoBoard.Length > 400);
    }

    [Fact]
    public void ForSpeaking_ShortReply_NotTrimmedEvenWithBoard()
    {
        string reply = "**All set.** Three files deployed.";
        Assert.Equal("All set. Three files deployed.", MarkdownToSpeech.ForSpeaking(reply, boardOnScreen: true));
    }
}
