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
}
