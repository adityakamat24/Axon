using System.Globalization;
using System.Text.RegularExpressions;

namespace Axon.Perception;

/// <summary>
/// Conservative, deterministic spoken-form pass applied right before TTS so a stray data-size
/// abbreviation or percent symbol is never read aloud literally ("gigabi", "thirty nine point five
/// six G B"). Only safe, unambiguous substitutions anchored to a preceding number — it never touches
/// unrelated prose. The system prompt is the primary driver for natural phrasing/rounding; this is the
/// guarantee that the abbreviation-pronunciation failure can never recur.
/// </summary>
public static partial class SpokenFormNormalizer
{
    // <number><unit> → "<rounded-number> <word>". The number can have a decimal; we round it to the
    // nearest whole number so "39.56 GB" becomes "40 gigabytes" instead of "thirty-nine point five six".
    [GeneratedRegex(@"\b(\d+(?:\.\d+)?)\s*(TB|GB|MB|KB)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitQuantity();

    // "<digit> %" → "<digit> percent" (only when preceded by a number).
    [GeneratedRegex(@"(?<=\d)\s*%", RegexOptions.CultureInvariant)]
    private static partial Regex PercentSign();

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? string.Empty;

        string result = UnitQuantity().Replace(text, static m =>
        {
            string word = m.Groups[2].Value.ToUpperInvariant() switch
            {
                "TB" => "terabytes",
                "GB" => "gigabytes",
                "MB" => "megabytes",
                "KB" => "kilobytes",
                _ => m.Groups[2].Value,
            };

            // Round the captured quantity to a friendly whole number; leave it as-is if unparseable.
            string number = m.Groups[1].Value;
            if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                number = Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

            return $"{number} {word}";
        });

        result = PercentSign().Replace(result, " percent");

        return result;
    }
}
