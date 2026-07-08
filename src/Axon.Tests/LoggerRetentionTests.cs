using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="Logger"/>'s log-retention chain: a user who crashes more than once in a row must not
/// lose earlier evidence. Exercises <see cref="Logger.RollLog"/> directly against an explicit temp path (the
/// static <see cref="Logger.LogFilePath"/> is fixed at process start and already redirected to TEMP under the
/// test host — see <see cref="TestHostRedirect_StaysUnderTemp"/> — so retention behavior is verified through
/// the path-parameterized helper rather than by re-triggering the static constructor).
/// </summary>
public sealed class LoggerRetentionTests
{
    private static string NewTempLogPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-logger-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.log");
    }

    private static void CleanUp(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    [Fact]
    public void RollLog_FirstRoll_CreatesPrevLogWithPriorContent()
    {
        var logPath = NewTempLogPath(out var dir);
        try
        {
            File.WriteAllText(logPath, "session-1");
            Logger.RollLog(logPath);

            var prevPath = Logger.RolledLogPath(logPath, 1);
            Assert.True(File.Exists(prevPath));
            Assert.Equal("session-1", File.ReadAllText(prevPath));
            // Backward-compatible slot-1 name: still exactly "<name>.prev.log", not "<name>.prev1.log".
            Assert.EndsWith(".prev.log", prevPath, StringComparison.Ordinal);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void RollLog_KeepsLastFiveGenerations_AndPrunesOlder()
    {
        var logPath = NewTempLogPath(out var dir);
        try
        {
            // Simulate 7 startups: write a new "session" then roll, as the static ctor / size-cap path does.
            for (int i = 1; i <= 7; i++)
            {
                File.WriteAllText(logPath, $"session-{i}");
                Logger.RollLog(logPath);
            }

            // Only the last 5 generations survive: sessions 3..7, newest in slot 1.
            Assert.Equal("session-7", File.ReadAllText(Logger.RolledLogPath(logPath, 1)));
            Assert.Equal("session-6", File.ReadAllText(Logger.RolledLogPath(logPath, 2)));
            Assert.Equal("session-5", File.ReadAllText(Logger.RolledLogPath(logPath, 3)));
            Assert.Equal("session-4", File.ReadAllText(Logger.RolledLogPath(logPath, 4)));
            Assert.Equal("session-3", File.ReadAllText(Logger.RolledLogPath(logPath, 5)));

            // The oldest two generations (session-1, session-2) must have been pruned, not just left in place.
            var survivors = new[] { 1, 2, 3, 4, 5 }
                .Select(slot => File.ReadAllText(Logger.RolledLogPath(logPath, slot)))
                .ToArray();
            Assert.DoesNotContain("session-1", survivors);
            Assert.DoesNotContain("session-2", survivors);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void RollLog_NeverCreatesASixthSlot()
    {
        var logPath = NewTempLogPath(out var dir);
        try
        {
            for (int i = 1; i <= 7; i++)
            {
                File.WriteAllText(logPath, $"session-{i}");
                Logger.RollLog(logPath);
            }

            Assert.False(File.Exists(Logger.RolledLogPath(logPath, 6)));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void RollLog_OnMissingLog_IsNoOp()
    {
        var logPath = NewTempLogPath(out var dir);
        try
        {
            // No file ever written at logPath — must not throw and must not create a rolled slot.
            Logger.RollLog(logPath);
            Assert.False(File.Exists(Logger.RolledLogPath(logPath, 1)));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void TestHostRedirect_StaysUnderTemp()
    {
        // Regression guard: the test-host %TEMP% redirect (Logger.ResolveLogPath's IsUnderTest branch) must
        // keep working after the retention change — dotnet test must never touch the real production log.
        Assert.Contains("axon-test.log", Logger.LogFilePath, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(Path.GetTempPath(), Logger.LogFilePath, StringComparison.OrdinalIgnoreCase);
    }
}
