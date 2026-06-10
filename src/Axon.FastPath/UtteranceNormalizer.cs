using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Recognizers.Text;
using Microsoft.Recognizers.Text.Number;

namespace Axon.FastPath;

/// <summary>
/// Normalises a raw voice transcript to a canonical lower-case, no-punctuation, single-space
/// form suitable for intent matching. Written numbers are resolved to digits via
/// Microsoft.Recognizers.Text (en-US) so "fifty percent" and "50 percent" produce the same string.
/// </summary>
internal static partial class UtteranceNormalizer
{
    // Single-space collapse and punctuation strip
    [GeneratedRegex(@"[^\w\s]")]
    private static partial Regex PunctuationPattern();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpacePattern();

    /// <summary>
    /// Normalise <paramref name="raw"/>: lowercase → written-numbers → strip punctuation →
    /// collapse whitespace → trim.
    /// </summary>
    public static string Normalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        // 1. Lower-case first (recognizer is case-insensitive but let's be uniform)
        string text = raw.ToLowerInvariant().Trim();

        // 2. Resolve written numbers → digit strings ("fifty" → "50", "twenty percent" → "20 percent")
        text = ResolveWrittenNumbers(text);

        // 3. Strip punctuation characters (keep word chars + spaces)
        text = PunctuationPattern().Replace(text, " ");

        // 4. Collapse whitespace
        text = MultiSpacePattern().Replace(text, " ").Trim();

        return text;
    }

    // ── Written-number resolution ─────────────────────────────────────────────

    /// <summary>
    /// Replaces written-out numbers in <paramref name="text"/> with their digit forms using
    /// Microsoft.Recognizers.Text.Number for en-US. Replacement is done right-to-left so that
    /// character offsets stay valid as we build the new string.
    /// </summary>
    private static string ResolveWrittenNumbers(string text)
    {
        try
        {
            var results = NumberRecognizer.RecognizeNumber(text, Culture.English);
            if (results == null || results.Count == 0)
                return text;

            // Sort descending by start offset so replacements don't shift remaining indices
            results.Sort((a, b) => b.Start.CompareTo(a.Start));

            var sb = new StringBuilder(text);
            foreach (var result in results)
            {
                // Only replace if the value resolves to a clean integer or decimal
                if (result.Resolution != null &&
                    result.Resolution.TryGetValue("value", out object? valObj) &&
                    valObj is string valStr &&
                    double.TryParse(valStr, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double num))
                {
                    // Use integer form when the number is whole, decimal otherwise
                    string replacement = (num == Math.Floor(num) && !double.IsInfinity(num))
                        ? ((long)num).ToString()
                        : num.ToString(System.Globalization.CultureInfo.InvariantCulture);

                    int start = result.Start;
                    int length = result.End - result.Start + 1;
                    if (start >= 0 && start + length <= sb.Length)
                        sb.Remove(start, length).Insert(start, replacement);
                }
            }
            return sb.ToString();
        }
        catch
        {
            // Recognizer failure is non-fatal; fall back to the unchanged text
            return text;
        }
    }
}
