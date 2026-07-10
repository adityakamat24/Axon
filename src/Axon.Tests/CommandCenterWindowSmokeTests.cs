using System.Threading;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Smoke test that <see cref="Axon.CommandCenterWindow"/>'s XAML actually LOADS + SEALS at runtime (workstream
/// W1). A normal build compiles the XAML to BAML but does NOT seal ControlTemplate triggers — a bad Setter
/// <c>TargetName</c> only throws when the template is sealed during <c>InitializeComponent</c> at construction,
/// which nothing else exercises headless. This guards the Command Center the way <see cref="IslandWindowSmokeTests"/>
/// guards the island: constructed with all-null dependencies (every dep is optional and the window degrades
/// gracefully), so any XAML/template-seal error surfaces here rather than silently aborting App.OnStartup.
/// </summary>
public sealed class CommandCenterWindowSmokeTests
{
    [Fact]
    public void CommandCenterWindow_Constructs_WithoutXamlError()
    {
        if (!OperatingSystem.IsWindows())
            return; // WPF — Windows only.

        Exception? captured = null;
        var t = new Thread(() =>
        {
            try
            {
                // All dependencies are optional; a null companion/search/store just disables the matching pane.
                // InitializeComponent loads the BAML and SEALS every ControlTemplate — where a bad TargetName throws.
                _ = new Axon.CommandCenterWindow();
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

        Assert.True(finished, "CommandCenterWindow construction did not complete within 30s.");
        Assert.Null(captured); // any XAML/template-seal error surfaces here
    }
}
