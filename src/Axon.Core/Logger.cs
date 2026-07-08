using System.IO;
using System.Linq;
using System.Reflection;

namespace Axon.Core;

/// <summary>
/// Simple file logger. Writes timestamped lines to %APPDATA%\Axon\axon.log (and rolls the previous run to
/// axon.prev.log on startup, so the last session is always reviewable). Up to <see cref="MaxRolledLogs"/>
/// rolled generations are kept (axon.prev.log = most recent, axon.prev2.log, … axon.prev5.log = oldest),
/// so a user who crashes more than once in a row doesn't lose earlier evidence — only the oldest rolled
/// generation is pruned as new ones arrive. Also calls an optional UI callback (for tray balloon tips on
/// errors).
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

    /// <summary>How many rolled generations to retain (axon.prev.log .. axon.prev5.log).</summary>
    internal const int MaxRolledLogs = 5;

    static Logger()
    {
        try
        {
            var dir = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(dir);

            // Preserve the PREVIOUS sessions so a restart (or a run of crashes) is still reviewable: roll the
            // existing log down the .prev*.log chain before truncating. Without this, every startup silently
            // wiped the last run (or, before the multi-slot chain, a second crash wiped the first crash's log).
            RollLog(LogPath);

            File.WriteAllText(LogPath, $"=== Axon log started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>
    /// The rolled-log path for a given retention slot (1 = most recently rolled). Slot 1 is named
    /// "&lt;name&gt;.prev.log" to match the log's long-standing single-slot name; slots 2-5 are
    /// "&lt;name&gt;.prev2.log" .. "&lt;name&gt;.prev5.log".
    /// </summary>
    internal static string RolledLogPath(string logPath, int slot) =>
        slot <= 1
            ? Path.ChangeExtension(logPath, ".prev.log")
            : Path.ChangeExtension(logPath, $".prev{slot}.log");

    /// <summary>
    /// Rolls <paramref name="logPath"/> (if it exists) into slot 1 of the retention chain, first shifting
    /// any existing rolled generations down one slot each (oldest falls off past <see cref="MaxRolledLogs"/>).
    /// Copies (never truncates) so the caller decides what happens to the live file afterward. Best-effort:
    /// any I/O failure is swallowed — a roll must never block startup or a mid-session write.
    /// </summary>
    internal static void RollLog(string logPath)
    {
        if (!File.Exists(logPath))
            return;

        try
        {
            // Shift oldest-to-newest so we never overwrite a slot before we've read what was in it.
            for (int slot = MaxRolledLogs; slot >= 2; slot--)
            {
                string src = RolledLogPath(logPath, slot - 1);
                if (File.Exists(src))
                    File.Copy(src, RolledLogPath(logPath, slot), overwrite: true);
            }
            File.Copy(logPath, RolledLogPath(logPath, 1), overwrite: true);
        }
        catch { /* best effort — never block startup or a mid-session write on the roll */ }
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
                // Cheap mid-session rotation: every 256th write, roll an oversized log down the same
                // .prev*.log chain the startup path uses, so a marathon session can't fill the disk.
                if (++_writesSinceSizeCheck >= 256)
                {
                    _writesSinceSizeCheck = 0;
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        RollLog(LogPath);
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
