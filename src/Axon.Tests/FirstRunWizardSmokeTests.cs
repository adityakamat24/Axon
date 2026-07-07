using System.Threading;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Smoke test that <see cref="Axon.FirstRunWizard"/>'s XAML loads + binds at runtime (same seal-the-templates
/// guard as <see cref="SettingsWindowSmokeTests"/>): every x:Name control resolves, including the new
/// "Personalize (optional)" Name/City fields on card 2. Construction only — never ShowDialog. STA + Windows-
/// guarded; offline.
/// </summary>
public sealed class FirstRunWizardSmokeTests
{
    [Fact]
    public void FirstRunWizard_Constructs()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Exception? captured = null;
        string? nameBoxText = null, cityBoxText = null;
        var t = new Thread(() =>
        {
            try
            {
                var win = new Axon.FirstRunWizard(new AppSettings(), "Ctrl+Shift+Space");
                nameBoxText = win.WizardNameBox.Text;
                cityBoxText = win.WizardCityBox.Text;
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

        Assert.True(finished, "FirstRunWizard construction did not complete within 30s.");
        Assert.Null(captured);
        Assert.Equal("", nameBoxText);
        Assert.Equal("", cityBoxText);
    }

    /// <summary>
    /// Name/City entered on card 2 must land in AppSettings — pinned via the pure <c>ApplyOptionalProfile</c>
    /// helper that OnNextFromKeys calls, so this test never exercises the real (disk-writing, no-path-override)
    /// <see cref="AppSettings.Save()"/> that the actual Continue click performs.
    /// </summary>
    [Fact]
    public void ApplyOptionalProfile_SetsNameAndCity()
    {
        var settings = new AppSettings();
        Axon.FirstRunWizard.ApplyOptionalProfile(settings, "Aditya", "Seattle");
        Assert.Equal("Aditya", settings.UserName);
        Assert.Equal("Seattle", settings.UserCity);
    }

    [Fact]
    public void ApplyOptionalProfile_BlankFields_LeaveExistingValuesUntouched()
    {
        var settings = new AppSettings { UserName = "Existing", UserCity = "Portland" };
        Axon.FirstRunWizard.ApplyOptionalProfile(settings, "  ", "");
        Assert.Equal("Existing", settings.UserName);
        Assert.Equal("Portland", settings.UserCity);
    }

    [Fact]
    public void ApplyOptionalProfile_TrimsWhitespace()
    {
        var settings = new AppSettings();
        Axon.FirstRunWizard.ApplyOptionalProfile(settings, "  Aditya  ", "  Seattle  ");
        Assert.Equal("Aditya", settings.UserName);
        Assert.Equal("Seattle", settings.UserCity);
    }
}
