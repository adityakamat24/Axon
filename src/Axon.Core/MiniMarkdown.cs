using System.Text;

namespace Axon.Core;

/// <summary>One run of display text with its emphasis flags. Pure data — the UI maps it to styled inlines.</summary>
public readonly record struct MarkdownSpan(string Text, bool Bold, bool Italic);

/// <summary>
/// Minimal inline-markdown flattener for the spoken-reply display. The model often replies with light markdown
/// (<c>**bold**</c>, <c>*italic*</c>, <c>`code`</c>, <c>#</c> headings, <c>-</c> bullets); shown raw, the markers
/// appear as literal characters and look unpolished. This turns it into styled spans + clean prose:
/// <list type="bullet">
///   <item><c>**x**</c> → bold; <c>*x*</c> → italic; <c>`x`</c> → x (backticks stripped);</item>
///   <item>leading <c>#…</c> heading markers and <c>&gt;</c> blockquote markers are stripped (text kept);</item>
///   <item>leading <c>-</c>/<c>*</c>/<c>+</c> bullets become "• ".</item>
/// </list>
/// It deliberately does NOT treat <c>_</c> as italic (it would mangle file_names/identifiers) and is not a full
/// markdown engine — just enough to read as clean prose in the island. Pure + unit-tested.
/// </summary>
public static class MiniMarkdown
{
    public static IReadOnlyList<MarkdownSpan> Parse(string? text)
    {
        var spans = new List<MarkdownSpan>();
        if (string.IsNullOrEmpty(text))
            return spans;

        string normalized = StripBlockMarkers(text);

        bool bold = false, italic = false;
        var run = new StringBuilder();

        void Flush()
        {
            if (run.Length > 0)
            {
                spans.Add(new MarkdownSpan(run.ToString(), bold, italic));
                run.Clear();
            }
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (c == '*' && i + 1 < normalized.Length && normalized[i + 1] == '*')
            {
                Flush();
                bold = !bold;
                i++; // consume the second '*'
                continue;
            }
            if (c == '*') // single asterisk → italic toggle
            {
                Flush();
                italic = !italic;
                continue;
            }
            if (c == '`') // inline code → render the inner text plainly, drop the backticks
                continue;
            run.Append(c);
        }
        Flush();
        return spans;
    }

    /// <summary>Per-line: strip leading heading (#)/blockquote (&gt;) markers and turn -/*/+ bullets into "• ".</summary>
    private static string StripBlockMarkers(string text)
    {
        var sb = new StringBuilder(text.Length);
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int li = 0; li < lines.Length; li++)
        {
            string line = lines[li];
            string lead = line.TrimStart();
            int trimmed = line.Length - lead.Length;
            string indent = line[..trimmed];

            // ATX heading: 1-6 '#' followed by a space.
            int h = 0;
            while (h < lead.Length && lead[h] == '#') h++;
            if (h is >= 1 and <= 6 && h < lead.Length && lead[h] == ' ')
                lead = lead[(h + 1)..];
            // Blockquote "> "
            else if (lead.StartsWith("> ", StringComparison.Ordinal))
                lead = lead[2..];
            // Bullet "- " / "* " / "+ " → "• "
            else if (lead.Length >= 2 && lead[0] is '-' or '*' or '+' && lead[1] == ' ')
                lead = "• " + lead[2..];

            if (li > 0) sb.Append('\n');
            sb.Append(indent).Append(lead);
        }
        return sb.ToString();
    }
}
