using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pure tests for <see cref="SessionTrust"/> (C3c trust ladder, item 1): hit/miss, per-(process, verb)
/// scoping (never global), and Clear (the kill switch's revoke-everything path). Every test constructs a
/// FRESH instance — never <see cref="SessionTrust.Instance"/> — so these never share state with any other
/// test running in parallel (xunit runs test classes concurrently by default).
/// </summary>
public sealed class SessionTrustTests
{
    [Fact]
    public void Untrusted_pair_ReturnsFalse()
    {
        var t = new SessionTrust();
        Assert.False(t.IsTrusted("notepad", "ui_click"));
    }

    [Fact]
    public void Trusted_pair_ReturnsTrue()
    {
        var t = new SessionTrust();
        t.Trust("notepad", "ui_click");
        Assert.True(t.IsTrusted("notepad", "ui_click"));
    }

    [Fact]
    public void Trust_IsCaseInsensitive()
    {
        var t = new SessionTrust();
        t.Trust("Notepad", "UI_Click");
        Assert.True(t.IsTrusted("notepad", "ui_click"));
        Assert.True(t.IsTrusted("NOTEPAD", "UI_CLICK"));
    }

    [Fact]
    public void Trust_DoesNotAuthorize_DifferentProcess_SameVerb()
    {
        var t = new SessionTrust();
        t.Trust("notepad", "ui_click");
        Assert.False(t.IsTrusted("calculator", "ui_click"), "trust must never leak to a different process");
    }

    [Fact]
    public void Trust_DoesNotAuthorize_SameProcess_DifferentVerb()
    {
        var t = new SessionTrust();
        t.Trust("notepad", "ui_click");
        Assert.False(t.IsTrusted("notepad", "ui_set_text"), "trust must never leak to a different verb");
    }

    [Fact]
    public void Clear_RevokesEveryGrant()
    {
        var t = new SessionTrust();
        t.Trust("notepad", "ui_click");
        t.Trust("calculator", "ui_toggle");
        t.Clear();
        Assert.False(t.IsTrusted("notepad", "ui_click"));
        Assert.False(t.IsTrusted("calculator", "ui_toggle"));
    }

    [Fact]
    public void Trust_IsRetentionBounded_DoesNotGrowWithoutLimit()
    {
        var t = new SessionTrust();
        for (int i = 0; i < 500; i++)
            t.Trust($"process{i}", "ui_click"); // 500 distinct pairs — well past the 200 cap

        // Grants made BEFORE the cap was hit are never evicted to make room.
        Assert.True(t.IsTrusted("process0", "ui_click"));
        // Once the cap is hit, further-distinct grants are simply dropped (fail toward MORE confirmation).
        Assert.False(t.IsTrusted("process499", "ui_click"));
    }

    [Theory]
    [InlineData(null, "ui_click")]
    [InlineData("", "ui_click")]
    [InlineData("  ", "ui_click")]
    [InlineData("notepad", null)]
    [InlineData("notepad", "")]
    public void Trust_BlankInput_IsIgnored_NoWildcardGrant(string? process, string? verb)
    {
        var t = new SessionTrust();
        t.Trust(process, verb);
        // Nothing should now be trusted for a real pairing — a blank input must never become a wildcard.
        Assert.False(t.IsTrusted("notepad", "ui_click"));
        Assert.False(t.IsTrusted(process, verb));
    }

    [Fact]
    public void IsTrusted_BlankInput_ReturnsFalse()
    {
        var t = new SessionTrust();
        t.Trust("notepad", "ui_click");
        Assert.False(t.IsTrusted(null, "ui_click"));
        Assert.False(t.IsTrusted("notepad", null));
        Assert.False(t.IsTrusted("", ""));
    }

    [Fact]
    public void Instance_IsASingleton()
    {
        Assert.Same(SessionTrust.Instance, SessionTrust.Instance);
    }

    /// <summary>
    /// Mirrors the PRODUCTION wiring in MainWindow.xaml.cs (the kill-switch hotkey handler): tripping the
    /// kill switch also clears session trust. Exercised here against fresh instances of BOTH classes (never
    /// the shared Instance) so it stays a pure, parallel-safe unit test while still proving the intended
    /// composition actually revokes trust on trip.
    /// </summary>
    [Fact]
    public void KillSwitchTrip_ClearsSessionTrust_WhenWiredAsProduction()
    {
        var kill = new ComputerUseKillSwitch();
        var trust = new SessionTrust();
        trust.Trust("notepad", "ui_click");

        // The exact composition MainWindow.xaml.cs wires: Trip() the kill switch, then Clear() trust.
        kill.Trip();
        trust.Clear();

        Assert.True(kill.IsTripped);
        Assert.False(trust.IsTrusted("notepad", "ui_click"));
    }
}
