using System.Text;
using System.Text.RegularExpressions;

namespace Axon.Core;

/// <summary>
/// PURE, deterministic markdown → clean-prose stripper applied RIGHT BEFORE a reply is spoken aloud (the island
/// keeps the original rich text). A voice reads punctuation and symbols literally, so a reply that renders fine on
/// screen ("**Done.** Deployed `3` files:\n- a\n- b") becomes a stumbling word-salad through TTS. This turns it
/// into what a person would SAY: emphasis/headers/code fences/links are unwrapped to their text, and a bullet or
/// numbered list collapses to a single "a, b, and c" clause.
///
/// <para>It is the spoken-form counterpart to <see cref="DictationPostProcessor"/> (which cleans the INPUT
/// word-stream); this cleans the OUTPUT reply. Everything is ordinal/culture-invariant and side-effect free, so it
/// is fully unit-tested (see MarkdownToSpeechTests) and safe to call on the hot voice path.</para>
/// </summary>
public static class MarkdownToSpeech
{
    // Inline constructs, applied in this order so an outer construct is unwrapped before an inner marker is seen.
    private static readonly Regex Image = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex InlineCode = new(@"`([^`]+)`", RegexOptions.Compiled);
    private static readonly Regex Bold = new(@"(\*\*|__)(.+?)\1", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex Strike = new(@"~~(.+?)~~", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ItalicStar = new(@"\*([^*\s](?:[^*\n]*?[^*\s])?)\*", RegexOptions.Compiled);
    private static readonly Regex ItalicUnderscore =
        new(@"(?<![A-Za-z0-9_])_([^_\s](?:[^_\n]*?[^_\s])?)_(?![A-Za-z0-9_])", RegexOptions.Compiled);

    private static readonly Regex Header = new(@"^#{1,6}\s+(?<text>.*)$", RegexOptions.Compiled);
    private static readonly Regex BlockQuote = new(@"^(>\s?)+", RegexOptions.Compiled);
    private static readonly Regex ListItem = new(@"^(?<bullet>[-*+]|\d+[.)])\s+(?<item>.*)$", RegexOptions.Compiled);
    private static readonly Regex HorizontalRule = new(@"^([-*_])\1{2,}$", RegexOptions.Compiled);
    private static readonly Regex MultiSpace = new(@"[ \t\f\v]+", RegexOptions.Compiled);

    /// <summary>
    /// Strips markdown to clean, speakable prose. Bullet/numbered lists collapse to one "a, b, and c" clause; a
    /// paragraph that ends on a word gets a terminal period so the voice doesn't run sentences together. Empty or
    /// whitespace-only input returns "".
    /// </summary>
    public static string ToSpeech(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        string text = markdown.Replace("\r\n", "\n").Replace("\r", "\n");

        var paras = new List<string>();
        var list = new List<string>();
        bool inFence = false;

        void FlushList()
        {
            if (list.Count == 0) return;
            paras.Add(JoinListItems(list));
            list.Clear();
        }

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();

            if (line.StartsWith("```") || line.StartsWith("~~~"))
            {
                inFence = !inFence;
                FlushList();
                continue;
            }
            if (inFence)
            {
                // Keep the code text as plain words (rare in a short spoken reply); drop the fence markers only.
                FlushList();
                if (line.Length > 0) paras.Add(line);
                continue;
            }

            if (line.Length == 0) { FlushList(); continue; }
            if (HorizontalRule.IsMatch(line)) { FlushList(); continue; }

            Match li = ListItem.Match(line);
            if (li.Success)
            {
                string item = InlineClean(li.Groups["item"].Value).Trim();
                if (item.Length > 0) list.Add(item);
                continue;
            }

            FlushList();

            Match h = Header.Match(line);
            string content = h.Success ? h.Groups["text"].Value : line;
            content = BlockQuote.Replace(content, "");
            content = InlineClean(content).Trim();
            if (content.Length > 0) paras.Add(content);
        }
        FlushList();

        var sb = new StringBuilder();
        foreach (string para in paras)
        {
            string p = para.Trim();
            if (p.Length == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(p);
            if (!EndsWithTerminal(p)) sb.Append('.');
        }

        string result = MultiSpace.Replace(sb.ToString(), " ").Trim();
        if (result.Length > 0) return result;

        // Degenerate input (e.g. only a fence): fall back to a plain inline-cleaned form so we never speak nothing
        // when there was visible content.
        return MultiSpace.Replace(InlineClean(text.Replace("\n", " ")), " ").Trim();
    }

    /// <summary>
    /// The spoken form of a reply, with a length safeguard: when a board/window is on screen AND the stripped reply
    /// runs past <paramref name="maxChars"/>, speak only its first <paramref name="maxSentencesWithBoard"/> sentences
    /// (the island shows the full text). With nothing on the canvas the whole stripped reply is spoken.
    /// </summary>
    public static string ForSpeaking(string? reply, bool boardOnScreen, int maxChars = 400, int maxSentencesWithBoard = 2)
    {
        string spoken = ToSpeech(reply);
        if (boardOnScreen && spoken.Length > maxChars)
        {
            string clip = FirstSentences(spoken, maxSentencesWithBoard);
            if (clip.Length > 0) return clip;
        }
        return spoken;
    }

    /// <summary>Returns the first <paramref name="count"/> sentences of <paramref name="text"/> (terminator-delimited).</summary>
    public static string FirstSentences(string? text, int count)
    {
        if (string.IsNullOrEmpty(text) || count <= 0) return "";
        int taken = 0, i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '.' || c == '!' || c == '?')
            {
                int end = i + 1;
                while (end < text.Length && (text[end] == '.' || text[end] == '!' || text[end] == '?')) end++;
                taken++;
                if (taken >= count) return text[..end].Trim();
                i = end;
            }
            else i++;
        }
        return text.Trim();
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────────────

    private static string InlineClean(string s)
    {
        s = Image.Replace(s, "$1");
        s = Link.Replace(s, "$1");
        s = InlineCode.Replace(s, "$1");
        s = Bold.Replace(s, "$2");
        s = Strike.Replace(s, "$1");
        s = ItalicStar.Replace(s, "$1");
        s = ItalicUnderscore.Replace(s, "$1");
        return s;
    }

    private static string JoinListItems(IReadOnlyList<string> items)
    {
        var cleaned = new List<string>(items.Count);
        foreach (string it in items)
        {
            string t = it.Trim().TrimEnd('.', ',', ';', ':').Trim();
            if (t.Length > 0) cleaned.Add(t);
        }
        if (cleaned.Count == 0) return "";
        string joined = cleaned.Count switch
        {
            1 => cleaned[0],
            2 => $"{cleaned[0]} and {cleaned[1]}",
            _ => string.Join(", ", cleaned.Take(cleaned.Count - 1)) + ", and " + cleaned[^1],
        };
        return joined + ".";
    }

    private static bool EndsWithTerminal(string p)
    {
        for (int i = p.Length - 1; i >= 0; i--)
        {
            char c = p[i];
            if (char.IsWhiteSpace(c)) continue;
            return c is '.' or '!' or '?' or ':' or ';';
        }
        return false;
    }
}
