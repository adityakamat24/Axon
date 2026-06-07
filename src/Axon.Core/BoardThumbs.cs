using System.Text.RegularExpressions;

namespace Axon.Core;

/// <summary>
/// PURE helpers for APP-SIDE board thumbnail enrichment: after a board renders, the app fetches each article's
/// <c>og:image</c> (no LLM involved) and injects real photos onto the cards — progressive enhancement, ~1-2s
/// after the board appears. This class is the string surgery only: find which cards WANT a thumbnail
/// (<see cref="ExtractCandidates"/>) and splice the fetched images in (<see cref="Inject"/>). Regex-based over
/// the model's ax-* fragment, like <see cref="BoardSummary"/>; no I/O, fully unit-testable.
/// </summary>
public static class BoardThumbs
{
    /// <summary>Cap on per-board article fetches — keeps enrichment bounded (~2s wall, a few hundred KB).</summary>
    public const int MaxCandidates = 8;

    // An ax-card <article>: group 1 = the full opening tag, group 2 = the card's inner content.
    private static readonly Regex Card = new(
        "(<article[^>]*class=\"[^\"]*ax-card[^\"]*\"[^>]*>)(.*?)</article>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HeadlineHref = new(
        "class=\"ax-headline\"[^>]*>\\s*<a[^>]+href=\"([^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// The article URLs whose cards should get a thumbnail: cards with an ax-headline link but NO image yet
    /// (the source favicon doesn't count — only a real <c>&lt;img class="ax-thumb"&gt;</c> does). Distinct,
    /// document order, capped at <see cref="MaxCandidates"/>.
    /// </summary>
    public static IReadOnlyList<string> ExtractCandidates(string? boardHtml, int max = MaxCandidates)
    {
        if (string.IsNullOrWhiteSpace(boardHtml))
            return Array.Empty<string>();

        var urls = new List<string>();
        foreach (Match card in Card.Matches(boardHtml))
        {
            string inner = card.Groups[2].Value;
            if (inner.Contains("ax-thumb", StringComparison.OrdinalIgnoreCase))
                continue; // already has a thumbnail
            Match link = HeadlineHref.Match(inner);
            if (!link.Success)
                continue;
            string url = link.Groups[1].Value.Trim();
            if (url.Length == 0 || urls.Contains(url, StringComparer.Ordinal))
                continue;
            urls.Add(url);
            if (urls.Count >= max)
                break;
        }
        return urls;
    }

    /// <summary>
    /// Splices each fetched image into its card: an <c>&lt;img class="ax-thumb"&gt;</c> inserted immediately
    /// after the card's opening tag (the design system renders it full-bleed at the top). Cards whose URL has
    /// no image in <paramref name="urlToImage"/> are untouched; an empty map returns the input unchanged.
    /// </summary>
    public static string Inject(string boardHtml, IReadOnlyDictionary<string, string> urlToImage)
    {
        if (string.IsNullOrWhiteSpace(boardHtml) || urlToImage.Count == 0)
            return boardHtml ?? string.Empty;

        return Card.Replace(boardHtml, card =>
        {
            string open = card.Groups[1].Value;
            string inner = card.Groups[2].Value;
            if (inner.Contains("ax-thumb", StringComparison.OrdinalIgnoreCase))
                return card.Value;
            Match link = HeadlineHref.Match(inner);
            if (!link.Success || !urlToImage.TryGetValue(link.Groups[1].Value.Trim(), out string? img))
                return card.Value;
            // loading=lazy + onerror-removal: a dead image URL degrades to "no thumb", never a broken-image icon.
            return open +
                   $"<img class=\"ax-thumb\" src=\"{img}\" alt=\"\" loading=\"lazy\" onerror=\"this.remove()\">" +
                   inner + "</article>";
        });
    }
}
