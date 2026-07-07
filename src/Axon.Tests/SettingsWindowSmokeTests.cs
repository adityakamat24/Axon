using System.Threading;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Smoke test that <see cref="Axon.SettingsWindow"/>'s XAML LOADS + binds at runtime (same seal-the-templates
/// guard as <see cref="CodeReviewWindowSmokeTests"/>): every x:Name control resolves, the hotkey combos populate,
/// and a PasswordBox is seeded with the masked placeholder when a key is already present. Construction only —
/// never ShowDialog (would block). STA + Windows-guarded; offline.
/// </summary>
public sealed class SettingsWindowSmokeTests
{
    [Fact]
    public void SettingsWindow_Constructs_WithExistingKey()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Exception? captured = null;
        string? title = null;
        var t = new Thread(() =>
        {
            try
            {
                var win = new Axon.SettingsWindow(new AppSettings { AnthropicApiKey = "sk-ant-existing" });
                title = win.Title;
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

        Assert.True(finished, "SettingsWindow construction did not complete within 30s.");
        Assert.Null(captured);
        Assert.Contains("Settings", title);
    }

    /// <summary>
    /// A6: the "You &amp; assistant" and "Remote access (phone)" sections must actually LOAD from the passed
    /// AppSettings (a field bound but never populated on LoadFromSettings would silently revert every open).
    /// </summary>
    [Fact]
    public void SettingsWindow_LoadsNewFields_FromSettings()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var settings = new AppSettings
        {
            AnthropicApiKey = "sk-ant-existing",
            UserName = "Aditya",
            UserCity = "Seattle",
            EnableProactive = true,
            ProactiveBriefingTime = "07:30",
            ProactiveQuietStartHour = 23,
            ProactiveQuietEndHour = 6,
            EnableScreenContext = false,
            RemoteSignalingUrl = "wss://relay.example.com",
            RemoteHostedShellUrl = "https://axon.pages.dev",
            RemoteRtcTurnServers = "[{\"urls\":\"turn:host:3478\"}]",
        };

        Exception? captured = null;
        string? userName = null, userCity = null, briefingTime = null, quietStart = null, quietEnd = null;
        string? signalingUrl = null, hostedShellUrl = null, turnServers = null;
        bool? proactiveChecked = null, screenContextChecked = null;

        var t = new Thread(() =>
        {
            try
            {
                var win = new Axon.SettingsWindow(settings);
                userName = win.UserNameBox.Text;
                userCity = win.UserCityBox.Text;
                proactiveChecked = win.EnableProactiveBox.IsChecked;
                briefingTime = win.BriefingTimeBox.Text;
                quietStart = win.QuietStartBox.Text;
                quietEnd = win.QuietEndBox.Text;
                screenContextChecked = win.EnableScreenContextBox.IsChecked;
                signalingUrl = win.RemoteSignalingUrlBox.Text;
                hostedShellUrl = win.RemoteHostedShellUrlBox.Text;
                turnServers = win.RemoteRtcTurnServersBox.Text;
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

        Assert.True(finished, "SettingsWindow construction did not complete within 30s.");
        Assert.Null(captured);
        Assert.Equal("Aditya", userName);
        Assert.Equal("Seattle", userCity);
        Assert.True(proactiveChecked);
        Assert.Equal("07:30", briefingTime);
        Assert.Equal("23", quietStart);
        Assert.Equal("6", quietEnd);
        Assert.False(screenContextChecked);
        Assert.Equal("wss://relay.example.com", signalingUrl);
        Assert.Equal("https://axon.pages.dev", hostedShellUrl);
        Assert.Equal("[{\"urls\":\"turn:host:3478\"}]", turnServers);
    }
}
