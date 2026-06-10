using Microsoft.Recognizers.Text;
using Microsoft.Recognizers.Text.DateTime;

namespace Axon.FastPath;

/// <summary>Result of extracting a time slot from a reminder/timer utterance.</summary>
internal sealed class TimeSlotResult
{
    /// <summary>True when a usable time was extracted.</summary>
    public bool Found { get; init; }

    /// <summary>
    /// For relative ("in N minutes") inputs: seconds from now. Null for absolute inputs.
    /// </summary>
    public int? InSeconds { get; init; }

    /// <summary>
    /// For absolute ("at 3 PM") inputs: the ISO-8601 local date-time string (e.g. "2026-06-09T15:00").
    /// Null for relative inputs.
    /// </summary>
    public string? AtExpression { get; init; }

    public static TimeSlotResult NotFound { get; } = new() { Found = false };
}

/// <summary>
/// Extracts time slots from reminder/timer utterances using Microsoft.Recognizers.Text.DateTime
/// for both absolute ("at 3 PM", "at 6:30 tomorrow") and relative ("in 5 minutes", "in 2 hours")
/// expressions.
/// </summary>
internal static class DateTimeSlotExtractor
{
    /// <summary>
    /// Attempts to extract a time slot from <paramref name="normalized"/> (already lower-cased,
    /// numbers resolved). Uses <paramref name="clock"/> as the reference time so tests can fix it.
    /// </summary>
    public static TimeSlotResult TryExtract(string normalized, IClock clock)
    {
        if (string.IsNullOrWhiteSpace(normalized))
            return TimeSlotResult.NotFound;

        try
        {
            var refTime = clock.Now;
            var results = DateTimeRecognizer.RecognizeDateTime(
                normalized,
                Culture.English,
                DateTimeOptions.None,
                refTime);

            if (results == null || results.Count == 0)
                return TimeSlotResult.NotFound;

            foreach (var result in results)
            {
                if (result.Resolution == null) continue;

                // The .Resolution["values"] is a List<Dictionary<string,string>>
                if (!result.Resolution.TryGetValue("values", out object? valuesObj))
                    continue;

                var values = valuesObj as IList<Dictionary<string, string>>;
                if (values == null || values.Count == 0) continue;

                var entry = values[0];

                // Relative duration — "in N minutes/hours/seconds"
                if (entry.TryGetValue("type", out string? type) && type == "duration")
                {
                    if (entry.TryGetValue("value", out string? durationStr) &&
                        double.TryParse(durationStr, System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture, out double durationSec))
                    {
                        int secs = (int)Math.Round(durationSec);
                        if (secs > 0)
                            return new TimeSlotResult { Found = true, InSeconds = secs };
                    }
                    continue;
                }

                // Absolute date-time — "at 3 PM", "tomorrow at 9"
                if (entry.TryGetValue("value", out string? dtValue) &&
                    DateTime.TryParse(dtValue, null,
                        System.Globalization.DateTimeStyles.None, out DateTime absTime))
                {
                    // If the resolved time is in the past, roll to tomorrow
                    if (absTime <= refTime)
                        absTime = absTime.AddDays(1);

                    string iso = absTime.ToString("yyyy-MM-ddTHH:mm",
                        System.Globalization.CultureInfo.InvariantCulture);
                    return new TimeSlotResult { Found = true, AtExpression = iso };
                }

                // Time-range — take the start
                if (entry.TryGetValue("start", out string? startStr) &&
                    DateTime.TryParse(startStr, null,
                        System.Globalization.DateTimeStyles.None, out DateTime startTime))
                {
                    if (startTime <= refTime)
                        startTime = startTime.AddDays(1);

                    string iso = startTime.ToString("yyyy-MM-ddTHH:mm",
                        System.Globalization.CultureInfo.InvariantCulture);
                    return new TimeSlotResult { Found = true, AtExpression = iso };
                }
            }
        }
        catch
        {
            // Recognizer failure is non-fatal
        }

        return TimeSlotResult.NotFound;
    }
}
