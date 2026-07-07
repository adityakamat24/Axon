namespace Axon.Core;

/// <summary>
/// Pure builder for the Phase 3 "ground" screen-awareness line — the cheap per-turn "[On screen: …]" hint that
/// tells the model which app + window the user is looking at, so "summarize this / reply to that / what's this
/// error / click that" work with far less friction (the model knows to call <c>read_screen_text</c>). Pure +
/// here (not in the WPF App) so it is unit-testable. Privacy: a denylist (password managers) and Axon's own
/// window are never reported; the full CONTENT is never included here — the model reads it on demand.
/// </summary>
public static class ScreenContext
{
    // Apps whose mere window TITLE could leak a secret — never surface these.
    private static readonly HashSet<string> Denylist = new(StringComparer.OrdinalIgnoreCase)
    {
        "keepass", "keepassxc", "1password", "1password7", "bitwarden", "lastpass", "dashlane",
        "keeper", "protonpass", "enpass", "nordpass", "roboform",
    };

    // A few friendly names; anything else is just capitalized.
    private static readonly Dictionary<string, string> Friendly = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Chrome", ["msedge"] = "Edge", ["firefox"] = "Firefox", ["brave"] = "Brave",
        ["code"] = "VS Code", ["devenv"] = "Visual Studio", ["explorer"] = "File Explorer",
        ["winword"] = "Word", ["excel"] = "Excel", ["powerpnt"] = "PowerPoint", ["outlook"] = "Outlook",
        ["notepad"] = "Notepad", ["windowsterminal"] = "Terminal", ["slack"] = "Slack",
        ["discord"] = "Discord", ["spotify"] = "Spotify", ["acrobat"] = "Acrobat", ["acrord32"] = "Acrobat Reader",
    };

    /// <summary>
    /// Builds the "[On screen: …]" line from the focused app's <paramref name="process"/> + window
    /// <paramref name="title"/>. Returns null when there's nothing safe/useful to say — no window, a denylisted
    /// app (password manager), or Axon's own UI.
    /// </summary>
    public static string? BuildLine(string? process, string? title)
    {
        if (string.IsNullOrWhiteSpace(process)) return null;
        string p = process.Trim();
        if (p.Equals("axon", StringComparison.OrdinalIgnoreCase)) return null; // don't report our own window
        if (Denylist.Contains(p)) return null;                                 // privacy: password managers

        string app = Friendly.TryGetValue(p, out var f) ? f : Capitalize(p);
        string t = (title ?? "").Trim();
        if (t.Length > 120) t = t[..119] + "…";
        return t.Length > 0
            ? $"[On screen: the user is looking at {app} — \"{t}\". If they say \"this/that/here/it\" or ask about " +
              "what's on screen, call read_screen_text (or look_at_screen) to read it before answering.]"
            : $"[On screen: the user is looking at {app}.]";
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
