using System.Text;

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
    // Apps whose mere window TITLE could leak a secret — never surface these (matched on the PROCESS name).
    private static readonly HashSet<string> Denylist = new(StringComparer.OrdinalIgnoreCase)
    {
        "keepass", "keepassxc", "1password", "1password7", "bitwarden", "lastpass", "dashlane",
        "keeper", "protonpass", "enpass", "nordpass", "roboform",
    };

    // Markers that make a window TITLE itself secret-bearing, for ANY process — a password-manager browser
    // extension or a banking/"password" tab runs under a non-denylisted browser (Chrome/Edge live in Friendly),
    // so the PROCESS denylist above never fires and the title would leak verbatim. When a title carries one of
    // these, the title is suppressed but the app name is kept: the app is not itself sensitive (it is reported
    // for every browsing session), while the specific title is what names the vault entry / bank / login.
    private static readonly string[] TitleSecretMarkers =
    {
        "bitwarden", "lastpass", "1password", "keepass", "dashlane", "nordpass", "proton pass", "vault", "password",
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
        if (IsDenylisted(p)) return null;                                      // privacy: password managers

        string app = Friendly.TryGetValue(p, out var f) ? f : Capitalize(p);
        string t = (title ?? "").Trim();
        // Privacy: a title that itself names a secret-bearing context (a password-manager vault, a banking/login
        // page) leaks verbatim even from a non-denylisted browser. Drop the title (keep the app name).
        if (t.Length > 0 && TitleLeaksSecret(t)) t = "";
        // Injection: the title is embedded inside a quoted system line, so neutralize characters that could break
        // out of the quotes or forge a new line before it is truncated for length.
        t = SanitizeTitle(t);
        if (t.Length > 120) t = t[..119] + "…";
        return t.Length > 0
            ? $"[On screen: the user is looking at {app} — \"{t}\". If they say \"this/that/here/it\" or ask about " +
              "what's on screen, call read_screen_text (or look_at_screen) to read it before answering.]"
            : $"[On screen: the user is looking at {app}.]";
    }

    /// <summary>
    /// True when <paramref name="process"/> is a password-manager (denylisted) process — the single source
    /// of truth other privacy-sensitive features (e.g. clipboard-history capture) must reuse instead of
    /// keeping their own copy, which would drift from this one.
    /// </summary>
    public static bool IsDenylisted(string? process) =>
        !string.IsNullOrWhiteSpace(process) && Denylist.Contains(process.Trim());

    /// <summary>True when the window title carries a marker that makes it secret-bearing for ANY process.</summary>
    private static bool TitleLeaksSecret(string title)
    {
        foreach (string marker in TitleSecretMarkers)
            if (title.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// Neutralizes a window title before it is embedded in the quoted "[On screen: …]" line: characters that
    /// could forge an extra directive line (controls, Unicode line/paragraph separators, bidi/format chars —
    /// <see cref="TextGuards.CanForgeLine"/>) collapse to a space, and a double-quote becomes a single quote
    /// so a crafted title cannot close the quoted span and inject trailing text. Pure, no I/O.
    /// </summary>
    private static string SanitizeTitle(string t)
    {
        if (t.Length == 0) return t;
        var sb = new StringBuilder(t.Length);
        foreach (char c in t)
        {
            if (TextGuards.CanForgeLine(c)) { sb.Append(' '); continue; }
            sb.Append(c == '"' ? '\'' : c);
        }
        return sb.ToString().Trim();
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
