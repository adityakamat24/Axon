using System.Threading;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Smoke test that the Dynamic Island's XAML actually LOADS at runtime. A normal build compiles the XAML to
/// BAML but does NOT seal ControlTemplate triggers — a Setter <c>TargetName</c> referencing a name OUTSIDE its
/// template's namescope only throws when the template is sealed during <c>InitializeComponent</c> (at
/// construction). Nothing else instantiates the Window headless, so one such runtime <c>XamlParseException</c>
/// ("Child with Name 'PrevScale' not found in VisualTree") slipped past the build + every other test and
/// silently aborted <c>App.OnStartup</c> — leaving the app with NO hotkey and NO tray icon. This guards against
/// recurrence: any island XAML that can't be sealed now fails CI here.
/// </summary>
public sealed class IslandWindowSmokeTests
{
    [Fact]
    public void IslandWindow_Constructs_WithoutXamlError()
    {
        if (!OperatingSystem.IsWindows())
            return; // WPF + WinRT — Windows only.

        Exception? captured = null;
        var t = new Thread(() =>
        {
            try
            {
                // new SystemMediaService() only sets fields (InitAsync, not called here, does the WinRT work),
                // so it is cheap + safe off the UI thread. The IslandWindow ctor runs InitializeComponent, which
                // loads the BAML and SEALS every ControlTemplate — where a bad TargetName trigger throws.
                var media = new Axon.Perception.SystemMediaService();
                _ = new Axon.IslandWindow(media);
                media.Dispose();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA); // WPF Windows require an STA thread
        t.IsBackground = true;
        t.Start();
        bool finished = t.Join(TimeSpan.FromSeconds(30));

        Assert.True(finished, "IslandWindow construction did not complete within 30s.");
        Assert.Null(captured); // any XAML/template-seal error surfaces here
    }
}
