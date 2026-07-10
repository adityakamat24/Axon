using System.Text;

namespace Axon.Core;

/// <summary>
/// PURE, deterministic, culture-invariant cleanup of a LOCAL dictation transcript BEFORE it is inserted at the
/// cursor — the $0/offline excellence layer that runs on EVERY dictation regardless of whether the (optional,
/// paid) LLM polish pass runs. It is the counterpart to <see cref="DictationLogic"/>: that decides tone / whether
/// to spend on an LLM pass; this turns a raw ASR word-stream into insert-ready prose.
///
/// <para>What it does, conservatively and in this order:</para>
/// <list type="number">
///   <item><description><b>scratch that</b> — a spoken "scratch that" drops the current in-progress segment; at a
///   segment boundary (the first words of a fresh ASR final) it drops the PREVIOUS committed segment. This is the
///   segment ring buffer — the natural unit is one ASR final result.</description></item>
///   <item><description><b>spoken punctuation</b> — word-boundary commands become symbols: "comma"→",",
///   "period"/"full stop"→".", "question mark"→"?", "exclamation mark/point"→"!", "colon"→":",
///   "semicolon"→";", "new line"→a line break, "new paragraph"→a blank line.</description></item>
///   <item><description><b>fillers</b> — standalone dysfluencies (um, uh, erm…) are dropped.</description></item>
///   <item><description><b>sentence casing</b> — the first letter of each sentence is capitalized and the
///   standalone pronoun "i" (and its contractions) becomes "I".</description></item>
///   <item><description><b>terminal punctuation</b> — a sentence that ends on a word gets a period.</description></item>
/// </list>
///
/// <para>Everything is opt-out via <see cref="Options"/> (verbatim/code contexts keep casing and identifiers
/// EXACTLY). The transform is idempotent: <c>Process(Process(x)) == Process(x)</c>. Nothing here is locale
/// dependent — casing uses the invariant culture and all matching is ordinal.</para>
/// </summary>
public static class DictationPostProcessor
{
    /// <summary>Which cleanups to apply. Scratch-that is structural and ALWAYS applied (it is not gated here).</summary>
    public sealed record Options(
        bool SpokenPunctuation = true,
        bool RemoveFillers = true,
        bool AutoCapitalize = true,
        bool AutoTerminate = true);

    /// <summary>Full cleanup — the neutral/casual/professional default.</summary>
    public static readonly Options Default = new();

    /// <summary>Preserve-exactly profile for code/terminal (verbatim) targets: only scratch-that survives, so
    /// identifiers, casing, and literal wording are untouched.</summary>
    public static readonly Options Verbatim = new(
        SpokenPunctuation: false, RemoveFillers: false, AutoCapitalize: false, AutoTerminate: false);

    /// <summary>Convenience: process a single raw transcript blob (treated as one dictation segment).</summary>
    public static string Process(string? raw, Options? options = null)
        => Process(raw is null ? Array.Empty<string>() : new[] { raw }, options);

    /// <summary>
    /// Process an ordered list of ASR final segments (the natural scratch-that ring buffer) into insert-ready text.
    /// </summary>
    public static string Process(IReadOnlyList<string>? segments, Options? options = null)
    {
        options ??= Default;
        var committed = ResolveScratchThat(segments);
        var words = new List<string>();
        foreach (var seg in committed) words.AddRange(seg);
        return Format(words, options);
    }

    // ── Phase 1: scratch-that over the segment ring buffer ────────────────────────────────────────────────

    private static List<List<string>> ResolveScratchThat(IReadOnlyList<string>? segments)
    {
        var committed = new List<List<string>>();
        if (segments is null) return committed;

        foreach (var seg in segments)
        {
            if (seg is null) continue;
            var toks = Tokenize(seg);
            var current = new List<string>();
            for (int i = 0; i < toks.Count; i++)
            {
                if (IsScratchThat(toks, i))
                {
                    i++; // consume the "that"
                    if (current.Count > 0)
                        current.Clear();               // drop what was said so far in THIS segment
                    else if (committed.Count > 0)
                        committed.RemoveAt(committed.Count - 1); // at a boundary → drop the previous segment
                    continue;
                }
                current.Add(toks[i]);
            }
            if (current.Count > 0) committed.Add(current);
        }
        return committed;
    }

    private static bool IsScratchThat(List<string> toks, int i)
        => i + 1 < toks.Count
           && string.Equals(Norm(toks[i]), "scratch", StringComparison.Ordinal)
           && string.Equals(Norm(toks[i + 1]), "that", StringComparison.Ordinal);

    /// <summary>
    /// True if a whole settled utterance is JUST the "scratch that" command (optionally with surrounding
    /// punctuation/whitespace) — used by the LIVE dictation path (<see cref="LiveDictationInjector"/>), which
    /// commits utterance-by-utterance and so must recognize a standalone scratch-that final itself rather than
    /// through the ring-buffer <see cref="Process(IReadOnlyList{string}?, Options?)"/> path.
    /// </summary>
    public static bool IsScratchCommand(string? finalUtterance)
    {
        if (string.IsNullOrWhiteSpace(finalUtterance)) return false;
        var toks = finalUtterance.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return toks.Length == 2
            && string.Equals(Norm(toks[0]), "scratch", StringComparison.Ordinal)
            && string.Equals(Norm(toks[1]), "that", StringComparison.Ordinal);
    }

    // ── Phase 2: format the word stream ───────────────────────────────────────────────────────────────────

    private static string Format(List<string> words, Options options)
    {
        var sb = new StringBuilder();
        bool atLineStart = true;   // true at the very start and immediately after a line break (no leading space)
        bool sentenceStart = true; // capitalize the next real word

        for (int i = 0; i < words.Count; i++)
        {
            string tok = words[i];

            // Literal line breaks already in the text (idempotence / user newlines) always render as breaks.
            if (tok == "\n" || tok == "\n\n")
            {
                sb.Append(tok);
                atLineStart = true;
                sentenceStart = true;
                continue;
            }

            if (options.SpokenPunctuation)
            {
                var (kind, symbol, consumed) = MatchPunctuation(words, i);
                if (kind != PunctKind.None)
                {
                    i += consumed - 1;
                    switch (kind)
                    {
                        case PunctKind.Break:
                            sb.Append(symbol); // "\n" or "\n\n"
                            atLineStart = true;
                            sentenceStart = true;
                            break;
                        default:
                            sb.Append(symbol); // attaches to the preceding word, no leading space
                            atLineStart = false;
                            sentenceStart = kind == PunctKind.SentenceEnd;
                            break;
                    }
                    continue;
                }
            }

            if (options.RemoveFillers && IsFiller(tok))
                continue;

            string w = tok;
            if (options.AutoCapitalize)
            {
                if (sentenceStart) w = CapitalizeFirstLetter(w);
                w = FixStandaloneI(w);
            }

            if (!atLineStart) sb.Append(' ');
            sb.Append(w);
            atLineStart = false;
            sentenceStart = false;
        }

        string text = sb.ToString();
        if (string.IsNullOrWhiteSpace(text)) return ""; // a whitespace-only result is "nothing heard"
        if (options.AutoTerminate) text = AddTerminalPunctuation(text);
        return text;
    }

    private enum PunctKind { None, Comma, SentenceEnd, Other, Break }

    /// <summary>Matches a spoken punctuation command at <paramref name="i"/>; returns the symbol + tokens consumed.</summary>
    private static (PunctKind kind, string symbol, int consumed) MatchPunctuation(List<string> words, int i)
    {
        string w0 = Norm(words[i]);
        string w1 = i + 1 < words.Count ? Norm(words[i + 1]) : "";

        // Two-word commands first (so "new" / "full" / "question" don't half-match).
        if (w0 == "new" && w1 == "paragraph") return (PunctKind.Break, "\n\n", 2);
        if (w0 == "new" && w1 == "line") return (PunctKind.Break, "\n", 2);
        if (w0 == "full" && w1 == "stop") return (PunctKind.SentenceEnd, ".", 2);
        if (w0 == "question" && w1 == "mark") return (PunctKind.SentenceEnd, "?", 2);
        if (w0 == "exclamation" && (w1 == "mark" || w1 == "point")) return (PunctKind.SentenceEnd, "!", 2);

        return w0 switch
        {
            "newline" => (PunctKind.Break, "\n", 1),
            "period" => (PunctKind.SentenceEnd, ".", 1),
            "comma" => (PunctKind.Comma, ",", 1),
            "colon" => (PunctKind.Other, ":", 1),
            "semicolon" => (PunctKind.Other, ";", 1),
            _ => (PunctKind.None, "", 0),
        };
    }

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "um", "umm", "ummm", "uh", "uhh", "uhhh", "er", "erm", "uhm",
    };

    private static bool IsFiller(string token) => Fillers.Contains(Norm(token));

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Splits on spaces/tabs but PRESERVES line breaks as explicit "\n"/"\n\n" tokens (idempotence).</summary>
    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        int pendingNewlines = 0;

        void FlushWord()
        {
            if (word.Length > 0) { tokens.Add(word.ToString()); word.Clear(); }
        }
        void FlushNewlines()
        {
            if (pendingNewlines == 1) tokens.Add("\n");
            else if (pendingNewlines >= 2) tokens.Add("\n\n");
            pendingNewlines = 0;
        }

        foreach (char c in s)
        {
            if (c == '\n')
            {
                FlushWord();
                pendingNewlines++;
            }
            else if (c == '\r')
            {
                // fold CR into the newline run; ignore standalone
            }
            else if (c == ' ' || c == '\t')
            {
                FlushWord();
                FlushNewlines();
            }
            else
            {
                FlushNewlines();
                word.Append(c);
            }
        }
        FlushWord();
        FlushNewlines();
        return tokens;
    }

    /// <summary>Lowercased, ordinal, with leading/trailing non-letter/digit stripped — for command/filler matching.</summary>
    private static string Norm(string token)
    {
        int start = 0, end = token.Length;
        while (start < end && !char.IsLetterOrDigit(token[start])) start++;
        while (end > start && !char.IsLetterOrDigit(token[end - 1])) end--;
        return token.Substring(start, end - start).ToLowerInvariant();
    }

    private static string CapitalizeFirstLetter(string w)
    {
        for (int i = 0; i < w.Length; i++)
        {
            if (char.IsLetter(w[i]))
            {
                if (char.IsUpper(w[i])) return w; // already capitalized
                return w.Substring(0, i) + char.ToUpperInvariant(w[i]) + w.Substring(i + 1);
            }
            if (char.IsDigit(w[i])) return w; // starts with a number — nothing to capitalize
        }
        return w;
    }

    /// <summary>Standalone "i" and its contractions (i'm, i'll, i've, i'd) → "I…". Never touches words like "iphone".</summary>
    private static string FixStandaloneI(string w)
    {
        if (w.Length == 0 || w[0] != 'i') return w;
        if (w.Length == 1) return "I";
        if (w[1] == '\'' || w[1] == '’') return "I" + w.Substring(1);
        return w;
    }

    private static string AddTerminalPunctuation(string text)
    {
        int end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        if (end == 0) return text; // nothing but whitespace

        // Conservative: only terminate a MULTI-word utterance. A lone word / field-fill ("yes", a search term)
        // stays bare — a trailing period there is noise, not polish.
        bool multiWord = false;
        for (int i = 0; i < end; i++)
            if (text[i] == ' ' || text[i] == '\t' || text[i] == '\n') { multiWord = true; break; }
        if (!multiWord) return text;

        char last = text[end - 1];
        if (char.IsLetterOrDigit(last))
            return text.Substring(0, end) + "." + text.Substring(end);
        return text;
    }
}

/// <summary>
/// PURE state machine for STREAMING dictation: instead of buffering every ASR final and pasting once at release
/// (the batch path), each per-utterance final is injected at the cursor the instant it settles, while the user
/// keeps talking. This class owns the two hard parts deterministically so the app plumbing stays thin and the
/// logic is unit-tested headless:
/// <list type="number">
///   <item><description>run each incoming final through <see cref="DictationPostProcessor"/> (casing, spoken
///   punctuation, filler collapse, in-segment "scratch that") and separate consecutive segments with a single
///   space;</description></item>
///   <item><description>maintain a bounded RING of the exact character-length injected for each on-screen segment,
///   so a BOUNDARY "scratch that" (a fresh final that STARTS with "scratch that") deletes the previous injected
///   segment via a precise backspace count.</description></item>
/// </list>
///
/// <para>The ring is bounded on BOTH count (<see cref="MaxRingSegments"/>) and total characters
/// (<see cref="MaxRingChars"/>); an evicted segment can no longer be scratched (a <see cref="Notice"/> explains
/// why). A single segment longer than <see cref="MaxScratchChars"/> is not backspace-deleted (too many keystrokes
/// to be reliable) — the user is told to remove it manually. Nothing here touches the OS; the caller executes the
/// returned <see cref="StreamAction"/>s.</para>
/// </summary>
public sealed class DictationStreamer
{
    /// <summary>One thing the caller should do at the cursor as a result of a final segment.</summary>
    public abstract record StreamAction;
    /// <summary>Paste this text at the cursor (already post-processed, with any needed leading separator).</summary>
    public sealed record InjectText(string Text) : StreamAction;
    /// <summary>Emulate this many backspaces to remove the last injected segment (scratch that).</summary>
    public sealed record DeleteChars(int Count) : StreamAction;
    /// <summary>A gentle status peek (e.g. "nothing to scratch") — never an error beat.</summary>
    public sealed record Notice(string Message) : StreamAction;

    /// <summary>Longest segment we will backspace-delete for a scratch-that (beyond this: a manual-delete notice).</summary>
    public const int MaxScratchChars = 400;
    /// <summary>Max scratch-able segments retained (count bound on the ring).</summary>
    public const int MaxRingSegments = 64;
    /// <summary>Max scratch-able characters retained across all ring segments (size bound on the ring).</summary>
    public const int MaxRingChars = 8192;

    private readonly DictationPostProcessor.Options _options;
    private readonly List<int> _ring = new();  // injected char-lengths of on-screen segments, oldest → newest
    private int _ringChars;
    private bool _evicted;                       // a segment aged out of the ring (still on screen; unscratchable)

    public DictationStreamer(DictationPostProcessor.Options? options = null)
        => _options = options ?? DictationPostProcessor.Default;

    /// <summary>Number of segments currently retained in the scratch ring (test/inspection aid).</summary>
    public int RingCount => _ring.Count;

    /// <summary>
    /// Consume one raw ASR final segment; returns the ordered actions the caller should apply at the cursor.
    /// Leading "scratch that" pairs each delete the previous injected segment; the remainder (if any) is
    /// post-processed and injected as a new segment.
    /// </summary>
    public IReadOnlyList<StreamAction> Push(string? rawFinalSegment)
    {
        var actions = new List<StreamAction>();
        if (string.IsNullOrWhiteSpace(rawFinalSegment)) return actions;

        string[] toks = rawFinalSegment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int i = 0;
        while (i + 1 < toks.Length && IsWord(toks[i], "scratch") && IsWord(toks[i + 1], "that"))
        {
            i += 2;
            if (_ring.Count > 0)
            {
                int len = _ring[^1];
                _ring.RemoveAt(_ring.Count - 1);
                _ringChars -= len;
                actions.Add(len > 0 && len <= MaxScratchChars
                    ? new DeleteChars(len)
                    : new Notice("scratched — remove the last part manually"));
            }
            else
            {
                actions.Add(new Notice(_evicted ? "too far back to scratch" : "nothing to scratch"));
            }
        }

        string remainder = i == 0 ? rawFinalSegment : string.Join(' ', toks.Skip(i));
        string processed = DictationPostProcessor.Process(remainder, _options);
        if (processed.Length > 0)
        {
            bool needSep = _ring.Count > 0 || _evicted;   // separate from prior on-screen text
            string toPaste = needSep ? " " + processed : processed;
            _ring.Add(toPaste.Length);
            _ringChars += toPaste.Length;
            Evict();
            actions.Add(new InjectText(toPaste));
        }
        return actions;
    }

    private void Evict()
    {
        while (_ring.Count > 0 && (_ring.Count > MaxRingSegments || _ringChars > MaxRingChars))
        {
            _ringChars -= _ring[0];
            _ring.RemoveAt(0);
            _evicted = true;
        }
    }

    private static bool IsWord(string tok, string word)
        => string.Equals(Strip(tok), word, StringComparison.OrdinalIgnoreCase);

    private static string Strip(string tok)
    {
        int a = 0, b = tok.Length;
        while (a < b && !char.IsLetterOrDigit(tok[a])) a++;
        while (b > a && !char.IsLetterOrDigit(tok[b - 1])) b--;
        return tok.Substring(a, b - a);
    }
}
