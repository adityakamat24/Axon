using System.Collections.Generic;
using System.Linq;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="LiveDictationInjector"/> — the pure engine behind live, word-by-word dictation. Verifies
/// the minimal backspace/type diff as cumulative hypotheses arrive and are revised, the settle-and-commit on a
/// final, and scratch-that behavior. No keyboard or recognizer needed — the engine only returns Edit lists.
/// </summary>
public sealed class LiveDictationInjectorTests
{
    private static string Render(IEnumerable<LiveDictationInjector.Edit> edits, string start = "")
    {
        // Apply the edits to a mock "field" to assert the resulting visible text.
        var text = new System.Text.StringBuilder(start);
        foreach (var e in edits)
        {
            switch (e)
            {
                case LiveDictationInjector.Backspace b:
                    text.Length = System.Math.Max(0, text.Length - b.Count);
                    break;
                case LiveDictationInjector.Type t:
                    text.Append(t.Text);
                    break;
            }
        }
        return text.ToString();
    }

    [Fact]
    public void Hypotheses_TypeIncrementally_WithoutRewriting()
    {
        var inj = new LiveDictationInjector();
        string field = "";

        field = Render(inj.OnHypothesis("hello"), field);           // first partial
        Assert.Equal("Hello", field);                                // first letter capitalized
        var e2 = inj.OnHypothesis("hello world");
        field = Render(e2, field);
        Assert.Equal("Hello world", field);
        // Growing the phrase only appends — no backspacing.
        Assert.DoesNotContain(e2, x => x is LiveDictationInjector.Backspace);
        Assert.Single(e2.Where(x => x is LiveDictationInjector.Type));
        Assert.Equal(" world", ((LiveDictationInjector.Type)e2.Single(x => x is LiveDictationInjector.Type)).Text);
    }

    [Fact]
    public void RevisedWord_BackspacesOnlyTheChangedSuffix()
    {
        var inj = new LiveDictationInjector();
        string field = Render(inj.OnHypothesis("hello world"));
        Assert.Equal("Hello world", field);

        var edits = inj.OnHypothesis("hello word");   // recognizer revised "world" -> "word"
        field = Render(edits, field);
        Assert.Equal("Hello word", field);
        // Common prefix "Hello wor" kept; only "ld" removed and "d" typed.
        var bs = edits.OfType<LiveDictationInjector.Backspace>().Single();
        Assert.Equal(2, bs.Count);
        Assert.Equal("d", edits.OfType<LiveDictationInjector.Type>().Single().Text);
    }

    [Fact]
    public void Final_ReconcilesToFormattedText_AndCommitsWithTrailingSpace()
    {
        var inj = new LiveDictationInjector();
        string field = Render(inj.OnHypothesis("hello world"));
        field = Render(inj.OnFinal("Hello world."), field);          // final adds the period
        Assert.Equal("Hello world. ", field);                        // committed + separating space

        // Next utterance types after the committed text.
        field = Render(inj.OnHypothesis("how are you"), field);
        Assert.Equal("Hello world. How are you", field);
    }

    [Fact]
    public void ScratchThat_MidUtterance_RemovesInProgressText()
    {
        var inj = new LiveDictationInjector();
        string field = Render(inj.OnHypothesis("delete this"));
        Assert.Equal("Delete this", field);
        field = Render(inj.ScratchThat(), field);
        Assert.Equal("", field);
    }

    [Fact]
    public void ScratchThat_AfterCommit_RemovesLastCommittedUtterance()
    {
        var inj = new LiveDictationInjector();
        string field = Render(inj.OnHypothesis("keep this"));
        field = Render(inj.OnFinal("Keep this."), field);            // "Keep this. "
        field = Render(inj.OnHypothesis("and this"), field);
        field = Render(inj.OnFinal("And this."), field);             // "Keep this. And this. "
        Assert.Equal("Keep this. And this. ", field);

        field = Render(inj.ScratchThat(), field);                    // removes "And this. "
        Assert.Equal("Keep this. ", field);
        field = Render(inj.ScratchThat(), field);                    // removes "Keep this. "
        Assert.Equal("", field);
    }

    [Fact]
    public void EmptyFinal_ErasesTheInterim_CommitsNothing()
    {
        var inj = new LiveDictationInjector();
        string field = Render(inj.OnHypothesis("oops"));
        Assert.Equal("Oops", field);
        field = Render(inj.OnFinal("   "), field);                   // empty/whitespace final
        Assert.Equal("", field);
    }

    [Theory]
    [InlineData("hello   world", "Hello world")]  // whitespace runs collapse
    [InlineData("  padded  ", "Padded")]          // trimmed
    [InlineData("ABC", "ABC")]                     // already-caps left alone
    [InlineData("", "")]
    public void NormalizeInterim_CleansConsistently(string raw, string expected)
        => Assert.Equal(expected, LiveDictationInjector.NormalizeInterim(raw));
}
