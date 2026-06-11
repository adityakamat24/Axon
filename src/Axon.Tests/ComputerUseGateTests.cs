using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Regression tests for the computer-use security gate (security-review-2026-06-10.md conditions):
/// kill-switch semantics (cond. 9), phone remote-deny (cond. 8). The actuator-level guards
/// (UIPI refusal, re-fetch, verify, show-target prep) are covered in UiaActuationTests.
/// </summary>
public sealed class ComputerUseGateTests
{
    // ── cond. 9: kill switch ────────────────────────────────────────────────────

    [Fact]
    public void KillSwitch_FreshInstance_IsNotTripped()
    {
        var k = new ComputerUseKillSwitch();
        Assert.False(k.IsTripped);
        Assert.False(k.Token.IsCancellationRequested);
    }

    [Fact]
    public void KillSwitch_Trip_CancelsTheToken()
    {
        var k = new ComputerUseKillSwitch();
        CancellationToken before = k.Token;
        k.Trip();
        Assert.True(k.IsTripped);
        Assert.True(before.IsCancellationRequested); // the previously-handed-out token is cancelled
        Assert.True(k.Token.IsCancellationRequested);
    }

    [Fact]
    public void KillSwitch_LinkedToken_AbortsOnTrip()
    {
        var k = new ComputerUseKillSwitch();
        using var work = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(work.Token, k.Token);
        Assert.False(linked.Token.IsCancellationRequested);
        k.Trip();
        Assert.True(linked.Token.IsCancellationRequested); // an in-flight action linked to it would abort
    }

    [Fact]
    public void KillSwitch_Rearm_RestoresAFreshUntrippedToken()
    {
        var k = new ComputerUseKillSwitch();
        k.Trip();
        Assert.True(k.IsTripped);
        k.Rearm();
        Assert.False(k.IsTripped);
        Assert.False(k.Token.IsCancellationRequested); // a new turn starts clean
    }

    [Fact]
    public void KillSwitch_Rearm_WhenNotTripped_IsNoOp()
    {
        var k = new ComputerUseKillSwitch();
        CancellationToken t = k.Token;
        k.Rearm(); // must not churn the token when nothing was tripped
        Assert.Equal(t, k.Token);
        Assert.False(k.IsTripped);
    }

    [Fact]
    public void KillSwitch_Trip_IsIdempotent()
    {
        var k = new ComputerUseKillSwitch();
        k.Trip();
        k.Trip(); // second trip must not throw or change state
        Assert.True(k.IsTripped);
    }

    // ── cond. 8: phone path cannot reach the UIA actuation tools ─────────────────

    [Theory]
    [InlineData("ui_click")]
    [InlineData("ui_set_text")]
    [InlineData("ui_toggle")]
    [InlineData("ui_select")]
    [InlineData("ui_invoke_menu")]
    [InlineData("run_powershell")]
    [InlineData("delegate_build")]
    public void PcOnlyTools_IncludeTheComputerUseAndCodeSurfaces(string toolName)
    {
        // Reflect the private PcOnlyTools allowlist on RemoteSessionService — these tools must NEVER have
        // their confirmation routed to a phone (an unattended-desktop high-consequence action).
        var field = typeof(Axon.RemoteSessionService).GetField("PcOnlyTools",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(field);
        var list = (string[])field!.GetValue(null)!;
        Assert.Contains(toolName, list, StringComparer.OrdinalIgnoreCase);
    }
}
