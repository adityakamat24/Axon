using Microsoft.Win32;

namespace Axon;

/// <summary>
/// "Start Axon when I sign in" — a thin, testable wrapper around the classic
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> autostart mechanism. The registry IS the source of
/// truth (there is no matching <see cref="Axon.Core.AppSettings"/> field): if the user removes the entry by hand
/// (e.g. via Task Manager's Startup tab or a third-party cleaner), <see cref="SettingsWindow"/> must show the
/// checkbox as unchecked on next open rather than trusting a stale in-memory flag.
///
/// <para>Every method takes the registry subkey as a parameter (defaulting to the real Run key) so tests can
/// point at a disposable scratch subkey instead of mutating the real user's startup list, and every method fails
/// closed (returns false / not-enabled) rather than throwing — a locked-down HKCU (group policy, restricted
/// account) must degrade to "can't tell / couldn't change" instead of crashing the settings save.</para>
/// </summary>
public static class StartupRegistration
{
    /// <summary>The Run value name Axon registers itself under.</summary>
    public const string DefaultValueName = "Axon";

    /// <summary>The real per-user autostart key (relative to HKCU).</summary>
    public const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>
    /// Formats an exe path as a Run-key command: double-quoted so a path containing spaces (the common case
    /// under "Program Files") still parses as a single argument. Idempotent — passing an already-quoted path
    /// does not double-quote it.
    /// </summary>
    public static string FormatCommand(string exePath)
    {
        string trimmed = (exePath ?? "").Trim().Trim('"');
        return "\"" + trimmed + "\"";
    }

    /// <summary>
    /// True if a non-empty Run value named <paramref name="valueName"/> exists under <paramref name="subKey"/>
    /// in HKCU. Never throws: a missing key/value, or a registry access failure, both read as "not enabled".
    /// </summary>
    public static bool IsEnabled(string valueName = DefaultValueName, string subKey = RunSubKey)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) is string s && !string.IsNullOrEmpty(s);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Enables (creates/overwrites) or disables (deletes) the Run value. Returns false — WITHOUT throwing — on
    /// any registry access failure, so the caller can surface a friendly warning instead of losing the rest of
    /// an in-progress settings save.
    /// </summary>
    public static bool SetEnabled(bool enable, string exePath, string valueName = DefaultValueName, string subKey = RunSubKey)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(subKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(subKey, writable: true);
            if (key is null)
                return false;

            if (enable)
                key.SetValue(valueName, FormatCommand(exePath));
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
