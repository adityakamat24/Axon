using System.IO;
using System.Linq;
using System.Reflection;

namespace Axon.Core;

/// <summary>
/// Simple file logger. Writes timestamped lines to %APPDATA%\Axon\axon.log (and rolls the previous run to
/// axon.prev.log on startup, so the last session is always reviewable). Also calls an optional UI callback
/// (for tray balloon tips on errors).
///
/// <para>When running under a test host (xunit / <c>dotnet test</c>), logging is redirected to a TEMP file so
/// the test suite — which triggers the logger via shared code like <c>SkillManager</c> — never truncates or
/// pollutes the user's real production session log.</para>
/// </summary>
public static class Logger
{
    private static readonly string LogPath = ResolveLogPath();

    private static readonly object _lock = new();

    public static Action<string>? OnError;   // hooked by App to show balloon tip
    public static Action<string>? OnInfo;    // hooked by App to show balloon tip

    static Logger()
    {
        try
        {
            var dir = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(dir);

            // Preserve the PREVIOUS session so a restart (or a crash) is still reviewable: roll the existing
            // log to <name>.prev.log before truncating. Without this, every startup silently wiped the last run.
            try
            {
                if (File.Exists(LogPath))
                    File.Copy(LogPath, Path.ChangeExtension(LogPath, ".prev.log"), overwrite: true);
            }
            catch { /* best effort — never block startup on the roll */ }

            File.WriteAllText(LogPath, $"=== Axon log started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>
    /// %APPDATA%\Axon\axon.log for the real app; a TEMP file when running under a test host so <c>dotnet test</c>
    /// (which exercises logger-using code) never truncates or pollutes the user's production session log.
    /// </summary>
    private static string ResolveLogPath()
    {
        if (IsUnderTest())
            return Path.Combine(Path.GetTempPath(), "axon-test.log");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Axon", "axon.log");
    }

    private static bool IsUnderTest()
    {
        try
        {
            string? entry = Assembly.GetEntryAssembly()?.GetName().Name;
            if (entry is null || entry.Contains("testhost", StringComparison.OrdinalIgnoreCase))
                return true;
            return AppDomain.CurrentDomain.GetAssemblies()
                .Any(a => (a.GetName().Name ?? string.Empty).StartsWith("xunit", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private const long MaxLogBytes = 5 * 1024 * 1024; // size cap — one long session must not grow unbounded
    private static int _writesSinceSizeCheck;

    public static void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        lock (_lock)
        {
            try
            {
                // Cheap mid-session rotation: every 256th write, roll an oversized log to .prev.log (same
                // roll the startup path does) so a marathon session can't fill the disk.
                if (++_writesSinceSizeCheck >= 256)
                {
                    _writesSinceSizeCheck = 0;
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        File.Copy(LogPath, Path.ChangeExtension(LogPath, ".prev.log"), overwrite: true);
                        File.WriteAllText(LogPath, $"=== Axon log rolled (size cap) {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}");
                    }
                }
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch { }
        }
    }

    public static void Info(string message)
    {
        Log($"[INFO] {message}");
        OnInfo?.Invoke(message);
    }

    public static void Error(string message)
    {
        Log($"[ERROR] {message}");
        OnError?.Invoke(message);
    }

    public static string LogFilePath => LogPath;
}
