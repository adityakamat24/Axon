using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// The PURE directedness gate that stops a hands-free window (wake fire / post-reply follow-up) from acting on
/// ambient chatter the open mic caught — the runaway loop the owner hit, where a follow-up answered "Yes." then
/// "Hmm." said to someone else. Contract: an utterance is ambient ONLY when every token is filler; any real
/// content passes; a bare yes/no is let through when Axon's last reply was a question.
/// </summary>
public sealed class TurnDirectednessFilterTests
{
    // ── ambient chatter: dropped ───────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]                 // punctuation only
    [InlineData("Yes.")]                // the exact backchannel the live log caught
    [InlineData("Hmm.")]                // ditto
    [InlineData("yeah")]
    [InlineData("ok")]
    [InlineData("okay cool")]
    [InlineData("oh nice")]
    [InlineData("um")]
    [InlineData("uh huh")]
    [InlineData("mhm")]
    [InlineData("haha")]
    [InlineData("hahaha")]
    [InlineData("hehehe")]
    [InlineData("lol")]
    [InlineData("right, sure")]
    [InlineData("yeah yeah ok")]
    [InlineData("hey")]
    [InlineData("thanks man")]
    [InlineData("oh totally")]
    public void PureFiller_IsAmbient(string transcript)
    {
        Assert.True(TurnDirectednessFilter.IsAmbientChatter(transcript));
    }

    // ── real commands / questions: always pass ─────────────────────────────────

    [Theory]
    [InlineData("set a timer for ten minutes")]
    [InlineData("what's the weather")]
    [InlineData("stop")]                       // a one-word COMMAND — not filler
    [InlineData("cancel that")]
    [InlineData("repeat")]
    [InlineData("turn off the lights")]
    [InlineData("what")]                       // question word — conservatively NOT gated
    [InlineData("why")]
    [InlineData("how do I do this")]
    [InlineData("yeah set a timer")]           // mixed: has content ⇒ passes
    [InlineData("ok open spotify")]
    [InlineData("play the next song")]
    [InlineData("remind me at five")]
    public void RealContent_IsDirected(string transcript)
    {
        Assert.False(TurnDirectednessFilter.IsAmbientChatter(transcript));
    }

    // ── bare yes/no: depends on whether Axon just asked a question ──────────────

    [Theory]
    [InlineData("yes")]
    [InlineData("no")]
    [InlineData("sure")]
    [InlineData("yeah do it")]   // ≤3 tokens, all filler-ish? "do"/"it" aren't filler → has content anyway
    public void Affirmation_AfterAQuestion_PassesThrough(string transcript)
    {
        // When Axon's last reply ended in '?', a short yes/no IS the answer it invited.
        Assert.False(TurnDirectednessFilter.IsAmbientChatter(transcript, replyInvitedShortAnswer: true));
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("no")]
    [InlineData("sure")]
    public void Affirmation_WithoutAQuestion_IsAmbient(string transcript)
    {
        // No question pending ⇒ a lone "yes"/"no" is almost certainly backchannel to the room.
        Assert.True(TurnDirectednessFilter.IsAmbientChatter(transcript, replyInvitedShortAnswer: false));
    }

    [Fact]
    public void LongAllFiller_AfterQuestion_StillAmbient()
    {
        // The "short answer" exemption is for 1-3 words; a long filler run after a question is still chatter.
        Assert.True(TurnDirectednessFilter.IsAmbientChatter("yeah yeah ok sure cool nice", replyInvitedShortAnswer: true));
    }

    [Fact]
    public void Command_AfterQuestion_StillDirected()
    {
        // A question pending doesn't change that real content is always processed.
        Assert.False(TurnDirectednessFilter.IsAmbientChatter("actually set a reminder instead", replyInvitedShortAnswer: true));
    }

    [Fact]
    public void CaseAndPunctuation_DoNotMatter()
    {
        Assert.True(TurnDirectednessFilter.IsAmbientChatter("YEAH!!!"));
        Assert.True(TurnDirectednessFilter.IsAmbientChatter("  Ok... "));
        Assert.False(TurnDirectednessFilter.IsAmbientChatter("Open Notepad!"));
    }
}

/// <summary>
/// Layer 2 — <see cref="TurnDirectednessFilter.QuickDirectedness"/>: the fast lexical pass over follow-up-
/// window utterances that already passed the all-filler gate. Assistant-shaped speech (questions, commands,
/// continuations, answers to Axon's question, addressing it by name) passes for FREE; full sentences with
/// none of those shapes — the owner resuming a conversation with a PERSON in the room — go to the cheap
/// LLM classifier (NeedsCheck).
/// </summary>
public sealed class QuickDirectednessTests
{
    private static TurnDirectednessFilter.HandsFreeDirectedness Judge(string s, bool invited = false)
        => TurnDirectednessFilter.QuickDirectedness(s, invited);

    [Theory]
    [InlineData("and tomorrow?")]                       // canonical short follow-up question
    [InlineData("what about in celsius")]               // question head
    [InlineData("open the downloads folder")]           // command head
    [InlineData("can you make it shorter")]             // modal question head
    [InlineData("also play some jazz")]                 // continuation starter
    [InlineData("ok so what's the weather tomorrow")]   // leading fillers skipped → question head
    [InlineData("axon that was wrong")]                 // addressed by name — always for Axon
    [InlineData("stop")]                                // bare command
    public void AssistantShapedSpeech_PassesWithoutTheClassifier(string utterance)
        => Assert.Equal(TurnDirectednessFilter.HandsFreeDirectedness.ForAxon, Judge(utterance));

    [Theory]
    [InlineData("so I told her we would meet at five")]          // resumed human conversation
    [InlineData("he never replied to my message yesterday")]     // third-person narrative
    [InlineData("anyway as I was saying the deadline moved")]    // back to the room
    [InlineData("that's exactly what I meant when we talked")]   // mid-conversation remark
    public void RoomConversation_GoesToTheClassifier(string utterance)
        => Assert.Equal(TurnDirectednessFilter.HandsFreeDirectedness.NeedsCheck, Judge(utterance));

    [Fact]
    public void AnsweringAxonsOwnQuestion_PassesEvenAsAFullSentence()
        => Assert.Equal(TurnDirectednessFilter.HandsFreeDirectedness.ForAxon,
            Judge("I think the second option sounds better to me", invited: true));

    [Fact]
    public void LongWindingQuestions_StillGoToTheClassifier()
        // Starts with a question word but rambles past the short-shape cap — could be for anyone.
        => Assert.Equal(TurnDirectednessFilter.HandsFreeDirectedness.NeedsCheck,
            Judge("what do you think she actually meant when she said that whole thing yesterday at lunch"));
}
