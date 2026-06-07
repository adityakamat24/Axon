using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Axon.Core;

/// <summary>
/// PURE extractor that turns the model-generated board HTML (the last <c>show_view</c> payload) into a compact,
/// numbered per-turn context string — the deixis channel that lets the user say "open the third one" / "the
/// NVIDIA one" and have the model resolve it to the item's real URL for <c>control_view</c>. It reads the board's
/// <c>ax-headline</c> anchors (the design-system contract: every card's headline is a real link), strips inner
/// tags, decodes entities, and caps the list. Returns null when the board has no linkable items (nothing useful
/// to inject). No WPF/WebView2 — string in, string out, fully unit-testable.
/// </summary>
public static class BoardSummary
{
    private const int MaxItems = 15;

    private static readonly Regex Headline = new(
        "class=\"ax-headline\"[^>]*>\\s*<a[^>]+href=\"([^\"]+)\"[^>]*>(.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);

    /// <summary>Builds the "[On the user's screen …]" context block, or null when the board has no linked items.</summary>
    public static string? Extract(string? title, string? boardHtml)
    {
        if (string.IsNullOrWhiteSpace(boardHtml))
            return null;

        var sb = new StringBuilder();
        int n = 0;
        foreach (Match m in Headline.Matches(boardHtml))
        {
            string url = m.Groups[1].Value.Trim();
            string text = WebUtility.HtmlDecode(Tags.Replace(m.Groups[2].Value, " ")).Trim();
            while (text.Contains("  ")) text = text.Replace("  ", " ");
            if (url.Length == 0 || text.Length == 0)
                continue;

            n++;
            sb.Append('\n').Append(n).Append(". ").Append(text).Append(" — ").Append(url);
            if (n >= MaxItems)
                break;
        }

        if (n == 0)
            return null;

        string heading = string.IsNullOrWhiteSpace(title) ? "a board" : $"the board '{title!.Trim()}'";
        return $"[On the user's screen right now: {heading} with these items:{sb}\nWhen the user refers to one by " +
               "position or name, resolve it to its URL from this list.]";
    }
}
