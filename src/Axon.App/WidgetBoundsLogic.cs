using System.Text.Json;

namespace Axon;

/// <summary>
/// PURE parse/format for the widget-window remembered-bounds map
/// (<see cref="AppSettings.WidgetBoundsJson"/>).
///
/// <para>Storage format: a JSON object whose keys are lower-cased pin names and values
/// are CanvasBoundsLogic-format strings ("L,T,W,H,Max" invariant). This lets each widget
/// remember its own position independently without schema-versioning pain.</para>
/// </summary>
internal static class WidgetBoundsLogic
{
    /// <summary>
    /// Parses the JSON bounds map. Returns an empty mutable dictionary on parse failure.
    /// </summary>
    public static Dictionary<string, string> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var doc = JsonDocument.Parse(json);
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(prop.Name))
                    result[prop.Name] = prop.Value.GetString() ?? "";
            }
            return result;
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Serialises the bounds map back to a compact JSON string.
    /// </summary>
    public static string Format(Dictionary<string, string> map)
    {
        if (map.Count == 0) return "{}";
        return JsonSerializer.Serialize(
            map.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value));
    }

    /// <summary>
    /// Removes bounds for a pin (called when a widget is unpinned / deleted).
    /// Returns the new JSON string (or the original when the pin was not present).
    /// </summary>
    public static string Remove(string? existingJson, string pinName)
    {
        if (string.IsNullOrWhiteSpace(pinName)) return existingJson ?? "{}";
        var map = Parse(existingJson);
        map.Remove(pinName.ToLowerInvariant());
        return Format(map);
    }
}
