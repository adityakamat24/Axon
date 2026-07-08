using System.IO;
using System.Windows.Forms;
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
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => OfferDataCleanup())
            .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    /// <summary>
    /// Runs INSIDE Velopack's before-uninstall FAST callback: Windows-only, no WPF/App object exists yet,
    /// and the framework kills the process if the callback doesn't return within ~30s. Offers to delete
    /// %APPDATA%\Axon (settings, databases, logs, and the downloaded local voice models — roughly 800 MB)
    /// but ONLY on an explicit "Yes"; the dialog defaults focus to "No" so declining, dismissing, timing
    /// out, or the prompt being impossible (no interactive desktop — e.g. an unattended/silent uninstall,
    /// which throws trying to show a window) all KEEP the data. Deleting a user's settings, conversation
    /// history, or downloaded models without being asked is forbidden.
    /// </summary>
    private static void OfferDataCleanup()
    {
        try
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon");
            if (!Directory.Exists(appDataDir))
                return; // nothing to offer

            var choice = MessageBox.Show(
                "Delete Axon's saved data too?" + Environment.NewLine + Environment.NewLine +
                "This removes your settings, conversation history, and the downloaded voice models " +
                $"(roughly 800 MB) at:{Environment.NewLine}{appDataDir}{Environment.NewLine}{Environment.NewLine}" +
                "Choose No to keep this data (for example, if you plan to reinstall).",
                "Uninstalling Axon",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2); // default focus on "No" — keep data unless explicitly told otherwise

            if (choice == DialogResult.Yes)
                Directory.Delete(appDataDir, recursive: true);
        }
        catch
        {
            // No interactive desktop, the dialog failed, or the delete failed — best-effort cleanup only.
            // Never risk silently deleting user data on an unexpected failure path: swallow and keep it.
        }
    }
}

/// <summary>
/// PURE decision logic for the crash self-relaunch loop guard (App.xaml.cs's AppDomain.UnhandledException
/// handler): an always-on tray assistant must not just vanish on a crash, but relaunching unconditionally
/// risks a crash-relaunch-crash loop hammering the machine. At most one relaunch is allowed per
/// <see cref="MinInterval"/>, decided from the timestamp of the last relaunch (tracked by the caller in a
/// marker file — this class does no I/O, so the decision itself is unit-testable without touching disk).
/// </summary>
internal static class RelaunchGuard
{
    /// <summary>Minimum spacing required between two self-relaunches.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// True when a relaunch should be ALLOWED: either no prior relaunch is recorded
    /// (<paramref name="lastRelaunch"/> is null — e.g. no marker file yet), or the prior relaunch is older
    /// than <see cref="MinInterval"/> relative to <paramref name="now"/>.
    /// </summary>
    public static bool ShouldRelaunch(DateTimeOffset? lastRelaunch, DateTimeOffset now) =>
        lastRelaunch is null || now - lastRelaunch.Value >= MinInterval;
}
