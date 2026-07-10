using System.Globalization;
using System.Text.Json.Nodes;
using Axon.Storage;

namespace Axon;

/// <summary>
/// Turns a stored <see cref="MeetingRecord"/> into a compact board/voice item: title, "when · duration",
/// and up to a few recap bullet lines pulled out of the templated recap text. Used by
/// <see cref="MeetingRecallTool"/> so its board/voice surfaces read identically.
/// </summary>
internal static class MeetingRecallView
{
    public static JsonObject Item(MeetingRecord m)
    {
        string when = m.StartedUtc.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture);
        string duration = MeetingRecapBuilder.FormatDuration(TimeSpan.FromSeconds(m.DurationSec));
        IReadOnlyList<string> bullets = ExtractBullets(m.Recap, max: 3);
        return new JsonObject
        {
            ["title"] = m.Title,
            ["sub"] = $"{when} · {duration}",
            ["meta"] = bullets.Count > 0 ? bullets[0] : "",
            ["text"] = bullets.Count > 0 ? string.Join(" · ", bullets) : "No recap captured.",
        };
    }

    public static JsonArray Items(IReadOnlyList<MeetingRecord> records)
    {
        var arr = new JsonArray();
        foreach (var m in records) arr.Add(Item(m));
        return arr;
    }

    /// <summary>Pulls up to <paramref name="max"/> bullet lines ("  • …") out of a rendered recap block. Pure.</summary>
    public static IReadOnlyList<string> ExtractBullets(string? recap, int max)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(recap)) return result;
        foreach (string line in recap.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("•", StringComparison.Ordinal) || t.StartsWith("- ", StringComparison.Ordinal))
            {
                string bullet = t.TrimStart('•', '-', ' ').Trim();
                if (bullet.Length > 0 && bullet != "—") result.Add(bullet);
                if (result.Count >= max) break;
            }
        }
        return result;
    }
}
