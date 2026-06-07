using System.Globalization;

namespace Axon.Core;

/// <summary>
/// Decides what to STORE for a masked secret field (API key) edited in the settings UI. A PasswordBox is
/// seeded with a sentinel placeholder when a key is already saved; if the user leaves the placeholder, the
/// existing key must be kept (NOT overwritten with the bullets), otherwise the typed value is stored. Pure +
/// WPF-free so the clobber-avoidance invariant is unit-tested without a Window.
/// </summary>
public static class SecretEdit
{
    /// <summary>
    /// The value to persist for a secret field. If <paramref name="boxText"/> still equals
    /// <paramref name="placeholder"/> (Ordinal — the user didn't retype), keep <paramref name="existing"/>;
    /// an empty box intentionally CLEARS the key; otherwise store the trimmed typed value.
    /// </summary>
    public static string Resolve(string? boxText, string placeholder, string existing)
    {
        if (string.Equals(boxText, placeholder, StringComparison.Ordinal))
            return existing; // untouched → keep the saved key (never store the placeholder)
        // A PARTIAL edit of the bullet placeholder (e.g. a stray backspace leaving 7 bullets) is still
        // "untouched" — never persist a run of bullet characters as the actual API key.
        if (!string.IsNullOrEmpty(boxText) && boxText.All(c => c == '•'))
            return existing;
        return boxText?.Trim() ?? "";
    }
}

/// <summary>Pure parsing for the settings UI's multi-value text fields.</summary>
public static class SettingsParse
{
    /// <summary>
    /// Splits a multi-line textbox into filesystem write roots: split on CR/LF, trim each line, drop blanks.
    /// Returns an empty array when the input is null/whitespace (⇒ the host default applies).
    /// </summary>
    public static string[] SplitWriteRoots(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<string>();
        return text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToArray();
    }
}

/// <summary>Deterministic backup naming for a corrupt settings.json (recovery flow).</summary>
public static class CorruptBackup
{
    /// <summary>
    /// The backup path for a corrupt settings file: same directory, name
    /// <c>settings.corrupt-yyyyMMdd-HHmmssfff.json</c> (UTC stamp, so it never collides on repeated failures).
    /// </summary>
    public static string BackupPathFor(string settingsPath, DateTime utcNow)
    {
        string dir = Path.GetDirectoryName(settingsPath) ?? "";
        string name = $"settings.corrupt-{utcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)}.json";
        return Path.Combine(dir, name);
    }
}

/// <summary>
/// Spoken/printed description of the push-to-talk hotkey chord. Mirrors <c>App.GetHotkeyDescription</c>
/// EXACTLY (modifier bits Shift=0x4, Ctrl=0x2, Alt=0x1, Win=0x8; order Shift, Ctrl, Alt, Win; then "Space"
/// for VK 0x20 else "Key(0xNN)") so the settings window, tray, and log all agree. Pure.
/// </summary>
public static class SettingsHotkey
{
    public static string Describe(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>();
        if ((modifiers & 0x0004) != 0) parts.Add("Shift");
        if ((modifiers & 0x0002) != 0) parts.Add("Ctrl");
        if ((modifiers & 0x0001) != 0) parts.Add("Alt");
        if ((modifiers & 0x0008) != 0) parts.Add("Win");
        parts.Add(virtualKey == 0x20 ? "Space" : $"Key(0x{virtualKey:X})");
        return string.Join("+", parts);
    }
}
