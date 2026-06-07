using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Axon;

/// <summary>
/// Best-effort APP NAME → ICON resolution for the island's Mote badge ("opening Spotify" shows the Spotify
/// logo beside the creature). Resolution order favours what's cheap and reliable on a real machine:
/// an explicit .exe path → the App Paths registry (how the shell itself resolves "spotify.exe") → a RUNNING
/// process of that name (covers close_app and post-launch) → a PATH scan. UWP/Store apps without an exe
/// resolve to nothing and the badge simply doesn't show — never an error. Results (including misses) are
/// cached per normalized name; icons are frozen ImageSources safe to hand to the UI thread.
/// </summary>
internal static class AppIconResolver
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves an app name/path ("spotify", "notepad.exe", "C:\…\chrome.exe") to its icon, or null when the
    /// app can't be located. Does registry/file/process IO — call from a background thread; the returned
    /// ImageSource is frozen (thread-safe to use on the UI thread). Hits are cached; MISSES are not — a
    /// just-launched Store app (no App Paths entry) is findable as a running process a moment later, so the
    /// tool-finished retry must be allowed to probe again.
    /// </summary>
    public static ImageSource? Resolve(string appNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(appNameOrPath)) return null;
        string key = Normalize(appNameOrPath);
        if (Cache.TryGetValue(key, out ImageSource? cached)) return cached;
        try
        {
            string? exe = ResolveExePath(appNameOrPath.Trim().Trim('"'), key);
            ImageSource? icon = exe is null ? null : ExtractIcon(exe);
            if (icon is not null) Cache[key] = icon;
            return icon;
        }
        catch
        {
            return null; // garnish only: any failure means "no badge", never a surfaced error
        }
    }

    /// <summary>"C:\Program Files\App\app.exe" → "app"; "Spotify" → "spotify" (the process-style name).</summary>
    private static string Normalize(string pathOrName)
    {
        string trimmed = pathOrName.Trim().Trim('"');
        string name = Path.GetFileName(trimmed);
        if (name.Length == 0) name = trimmed;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.ToLowerInvariant();
    }

    private static string? ResolveExePath(string raw, string name)
    {
        // 1. An explicit existing file wins (launch_app may be given a full path).
        if (raw.IndexOfAny(new[] { '\\', '/' }) >= 0 && File.Exists(raw))
            return raw;

        // 2. App Paths — the registry the shell uses to resolve bare exe names; covers most installed
        //    desktop apps (chrome, spotify, code, …) even when they're not on PATH.
        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using RegistryKey? k = hive.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{name}.exe");
            if (k?.GetValue(null) is string p)
            {
                string candidate = p.Trim().Trim('"');
                if (File.Exists(candidate)) return candidate;
            }
        }

        // 3. A running process with that name (covers close_app targets and just-launched apps).
        foreach (Process proc in Process.GetProcessesByName(name))
        {
            try
            {
                string? main = proc.MainModule?.FileName;
                if (main is not null && File.Exists(main)) return main;
            }
            catch { /* access denied on elevated/system processes — keep looking */ }
            finally { proc.Dispose(); }
        }

        // 4. PATH scan (notepad, mspaint, calc-style system exes).
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (pathVar is not null)
        {
            foreach (string dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), name + ".exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { /* malformed PATH entry */ }
            }
        }

        return null;
    }

    private static ImageSource? ExtractIcon(string exePath)
    {
        using System.Drawing.Icon? ico = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
        if (ico is null) return null;
        BitmapSource img = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            ico.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        img.Freeze(); // cross-thread safe — resolved on a worker, rendered by the UI thread
        return img;
    }
}
