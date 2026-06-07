using Velopack;

namespace Axon;

/// <summary>
/// Explicit entry point (csproj StartupObject) so Velopack's lifecycle hooks run FIRST — before any WPF or
/// WebView2 initialization. <c>VelopackApp.Build().Run()</c> handles the --veloapp-install/-update/-uninstall
/// callbacks (it exits the process fast on those paths; getting this order wrong causes the classic
/// "app launches twice during update" bug). On a normal launch it's a no-op and WPF starts as before.
/// Running from a plain build (not Velopack-installed) is fully supported — the hooks simply never fire.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
