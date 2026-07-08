using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pins the shared relaunch-helper command builder (used by BOTH the tray "Restart Axon" action and the
/// crash self-relaunch): it must wait for the current PID before starting the new instance (the
/// single-instance mutex race), and the exe path must survive PowerShell single-quoted-literal rules —
/// a profile path containing an apostrophe (C:\Users\O'Brien\...) broke the old inline command entirely.
/// </summary>
public sealed class RelaunchHelperArgsTests
{
    [Fact]
    public void Args_WaitForPid_Precedes_StartProcess()
    {
        string args = App.BuildRelaunchHelperArgs(4242, @"C:\Users\dev\AppData\Local\Axon\current\Axon.exe");
        int wait = args.IndexOf("Wait-Process -Id 4242", System.StringComparison.Ordinal);
        int start = args.IndexOf("Start-Process", System.StringComparison.Ordinal);
        Assert.True(wait >= 0, "helper must wait on the exact dying PID");
        Assert.True(start > wait, "the new instance must start only AFTER the wait");
    }

    [Fact]
    public void Args_ApostropheInPath_IsEscapedForSingleQuotedLiteral()
    {
        string args = App.BuildRelaunchHelperArgs(1, @"C:\Users\O'Brien\AppData\Local\Axon\current\Axon.exe");
        // PowerShell single-quoted literals escape ' by doubling it — the raw single apostrophe must be gone.
        Assert.Contains(@"O''Brien", args);
        Assert.DoesNotContain(@"'C:\Users\O'Brien", args);
    }

    [Fact]
    public void Args_PlainPath_RoundTripsUnchanged()
    {
        string exe = @"C:\Program Files\Axon\Axon.exe";
        string args = App.BuildRelaunchHelperArgs(7, exe);
        Assert.Contains($"-FilePath '{exe}'", args);
    }
}
