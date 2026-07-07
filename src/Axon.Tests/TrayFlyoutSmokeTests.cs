using System.Threading;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Smoke test that <see cref="Axon.TrayFlyout"/>'s XAML loads + binds at runtime (same seal-the-templates guard
/// as <see cref="SettingsWindowSmokeTests"/> and <see cref="IslandWindowSmokeTests"/>): every x:Name control
/// resolves and the new "Restart Axon" row wires to <see cref="Axon.TrayFlyout.RestartRequested"/>. Construction
/// only — never Show/ShowAt (would require a real screen/monitor). STA + Windows-guarded; offline.
/// </summary>
public sealed class TrayFlyoutSmokeTests
{
    [Fact]
    public void TrayFlyout_Constructs()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Exception? captured = null;
        var t = new Thread(() =>
        {
            try
            {
                var flyout = new Axon.TrayFlyout();
                Assert.NotNull(flyout);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        bool finished = t.Join(TimeSpan.FromSeconds(30));

        Assert.True(finished, "TrayFlyout construction did not complete within 30s.");
        Assert.Null(captured);
    }

    /// <summary>The "Restart Axon" row's Click handler must invoke RestartRequested exactly once (not
    /// QuitRequested, not silently swallowed) — proven by raising the row's Click event directly.</summary>
    [Fact]
    public void TrayFlyout_RestartRow_InvokesRestartRequested()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Exception? captured = null;
        int restartCalls = 0, quitCalls = 0;
        var t = new Thread(() =>
        {
            try
            {
                var flyout = new Axon.TrayFlyout
                {
                    RestartRequested = () => restartCalls++,
                    QuitRequested = () => quitCalls++,
                };
                flyout.RestartRow.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        bool finished = t.Join(TimeSpan.FromSeconds(30));

        Assert.True(finished, "TrayFlyout construction/click did not complete within 30s.");
        Assert.Null(captured);
        Assert.Equal(1, restartCalls);
        Assert.Equal(0, quitCalls);
    }
}
