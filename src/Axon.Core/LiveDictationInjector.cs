namespace Axon.Core;

/// <summary>
/// Pure engine for LIVE, word-by-word dictation: as the speech recognizer emits cumulative interim
/// hypotheses for the utterance being spoken ("hello", "hello world", "hello world how"), this computes the
/// MINIMAL edit — backspace the changed suffix, type the new suffix — so the focused text field mirrors the
/// recognizer as you talk and self-corrects when the recognizer revises a word. When the utterance settles,
/// <see cref="OnFinal"/> reconciles the field to the formatted final text and commits it (with a trailing
/// space); the next utterance types after it. "scratch that" removes the last committed utterance.
///
/// <para>This class holds NO OS handles and does NO typing itself — it only returns an ordered list of
/// <see cref="Edit"/>s (Backspace N / Type S) for the caller to execute via keystroke injection. That keeps
/// the tricky incremental-diff logic fully unit-testable without a real keyboard or recognizer, and means the
/// executor can run every edit through one serialized queue so keystrokes never interleave. The diff is always
/// CORRECT regardless of how stale an intermediate hypothesis is (each edit reconciles the field's current
/// text to the given target), so the caller may safely drop intermediate hypotheses under load.</para>
/// </summary>
public sealed class LiveDictationInjector
{
    /// <summary>One keystroke-level edit to apply to the focused field, in order.</summary>
    public abstract record Edit;
    /// <summary>Delete <paramref name="Count"/> characters at the caret (backspaces).</summary>
    public sealed record Backspace(int Count) : Edit;
    /// <summary>Type <paramref name="Text"/> at the caret (unicode keystrokes).</summary>
    public sealed record Type(string Text) : Edit;

    // Exactly what is currently typed in the field for the IN-PROGRESS utterance (never includes already
    // committed utterances, which stay untouched in the field). Reset to "" after each commit.
    private string _uttTyped = "";

    // Lengths (including the trailing space) of each committed utterance, newest last — so "scratch that" can
    // backspace exactly the last one. Bounded: only the tail is ever removed, and it never grows unbounded in a
    // single dictation hold (a hold is seconds/minutes of speech, not an accumulating store).
    private readonly List<int> _committedLengths = new();

    /// <summary>True once anything has been typed into the field this session (for the caller's "did we inject" flag).</summary>
    public bool HasTyped { get; private set; }

    /// <summary>
    /// A cumulative interim hypothesis for the CURRENT utterance. Returns the edits that make the field show
    /// it. Interim text is lightly normalized (first letter capitalized, runs of whitespace collapsed) so the
    /// common prefix with the eventual formatted final stays large — minimizing the correction at settle time.
    /// </summary>
    public IReadOnlyList<Edit> OnHypothesis(string? hypothesis)
    {
        string target = NormalizeInterim(hypothesis);
        return DiffTo(target);
    }

    /// <summary>
    /// The settled final text for the current utterance. Reconciles the field to <paramref name="formattedFinal"/>
    /// (the caller passes the fully post-processed text — spoken punctuation resolved, capitalized, terminated),
    /// appends a separating space, and commits. The next utterance starts fresh after it.
    /// </summary>
    public IReadOnlyList<Edit> OnFinal(string? formattedFinal)
    {
        string settled = (formattedFinal ?? string.Empty).Trim();
        if (settled.Length == 0)
        {
            // An empty final for this utterance: erase any live interim text we had typed and commit nothing.
            var undo = DiffTo(string.Empty);
            return undo;
        }

        var edits = new List<Edit>(DiffTo(settled));
        edits.Add(new Type(" "));
        _committedLengths.Add(settled.Length + 1); // + the trailing space
        _uttTyped = "";                              // next utterance types after the committed text
        HasTyped = true;
        return edits;
    }

    /// <summary>
    /// "scratch that": remove the last thing dictated. If an utterance is mid-flight (interim text typed but not
    /// yet committed) that in-progress text is removed; otherwise the last committed utterance (and its trailing
    /// space) is removed. Returns the backspaces to apply.
    /// </summary>
    public IReadOnlyList<Edit> ScratchThat()
    {
        if (_uttTyped.Length > 0)
        {
            var edits = new List<Edit> { new Backspace(_uttTyped.Length) };
            _uttTyped = "";
            return edits;
        }
        if (_committedLengths.Count > 0)
        {
            int last = _committedLengths[^1];
            _committedLengths.RemoveAt(_committedLengths.Count - 1);
            return new List<Edit> { new Backspace(last) };
        }
        return System.Array.Empty<Edit>();
    }

    // Reconciles _uttTyped -> target with the minimal (backspace changed suffix, type new suffix) edit.
    private IReadOnlyList<Edit> DiffTo(string target)
    {
        int prefix = CommonPrefixLength(_uttTyped, target);
        var edits = new List<Edit>(2);
        if (_uttTyped.Length > prefix)
            edits.Add(new Backspace(_uttTyped.Length - prefix));
        if (target.Length > prefix)
        {
            edits.Add(new Type(target[prefix..]));
            HasTyped = true;
        }
        _uttTyped = target;
        return edits;
    }

    private static int CommonPrefixLength(string a, string b)
    {
        int n = System.Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < n && a[i] == b[i]) i++;
        return i;
    }

    /// <summary>
    /// Light, deterministic normalization applied to an interim so it tracks the eventual formatted final
    /// closely: collapse internal whitespace runs to a single space, trim, and upper-case the first letter (the
    /// recognizer's finals capitalize a sentence start). Spoken punctuation words are left alone here — they
    /// resolve when the final arrives — so an interim never guesses punctuation the final might place differently.
    /// </summary>
    internal static string NormalizeInterim(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new System.Text.StringBuilder(raw.Length);
        bool prevSpace = false;
        foreach (char c in raw.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace) sb.Append(' ');
                prevSpace = true;
            }
            else { sb.Append(c); prevSpace = false; }
        }
        if (sb.Length > 0 && char.IsLower(sb[0])) sb[0] = char.ToUpperInvariant(sb[0]);
        return sb.ToString();
    }
}
