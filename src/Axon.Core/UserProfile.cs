namespace Axon.Core;

/// <summary>
/// Pure helper for the Phase 1 "know you" profile: turns the user's stored name + home city into the one-line
/// per-turn context string that <c>App.ComposeTurnContext</c> injects (after the cache breakpoint, so a value
/// set mid-session is used on the very next turn). Kept pure + here (not in the WPF App) so it is unit-testable.
/// </summary>
public static class UserProfile
{
    /// <summary>
    /// Builds the "[About the user: …]" context line from the stored <paramref name="name"/> and
    /// <paramref name="city"/>. Returns null when BOTH are empty/whitespace (the line only appears once
    /// something is actually known, so it never adds noise).
    /// </summary>
    public static string? BuildContextLine(string? name, string? city)
    {
        var pp = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(name))
            pp.Add($"call them {name.Trim()}");
        if (!string.IsNullOrWhiteSpace(city))
            pp.Add($"they live in {city.Trim()} — use that city for weather/local queries without asking");
        return pp.Count > 0 ? "[About the user: " + string.Join("; ", pp) + ".]" : null;
    }
}
