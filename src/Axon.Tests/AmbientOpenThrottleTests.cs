using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="App.ShouldShowAmbientOpen"/> — the PURE once-per-hour throttle behind workstream C3a's
/// "ambient on open" status peek (a manual hotkey press with nothing said yet). No UI, no wall clock: every
/// case is driven by explicit UTC instants.
/// </summary>
public sealed class AmbientOpenThrottleTests
{
    private static readonly DateTime Epoch = new(2026, 7, 7, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NeverShownBefore_Shows()
        => Assert.True(App.ShouldShowAmbientOpen(DateTime.MinValue, Epoch));

    [Fact]
    public void ShownExactlyOneHourAgo_Shows()
        => Assert.True(App.ShouldShowAmbientOpen(Epoch.AddHours(-1), Epoch));

    [Fact]
    public void ShownFiftyNineMinutesAgo_DoesNotShow()
        => Assert.False(App.ShouldShowAmbientOpen(Epoch.AddMinutes(-59), Epoch));

    [Fact]
    public void ShownJustNow_DoesNotShow()
        => Assert.False(App.ShouldShowAmbientOpen(Epoch, Epoch));

    [Fact]
    public void ShownTwoHoursAgo_Shows()
        => Assert.True(App.ShouldShowAmbientOpen(Epoch.AddHours(-2), Epoch));
}
