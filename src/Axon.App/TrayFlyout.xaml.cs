using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace Axon;

/// <summary>
/// The island-quality tray flyout — replaces the default WinForms ContextMenuStrip. A borderless rounded card
/// (the island recipe) that slides in above the tray, hosts the wake-word toggle as a real switch, and routes
/// every row to the SAME App handlers the old menu used. Dismisses on deactivate/Esc; positions clamped to the
/// work area so it sits above the taskbar on any edge/monitor.
/// </summary>
public partial class TrayFlyout : Window
{
    /// <summary>Row callbacks — assigned by App right after construction (reusing its existing handlers).</summary>
    public Action? SettingsRequested, AuditRequested, CommandCenterRequested, CapabilitiesRequested, SpotifyRequested,
                   ViewLogRequested, OpenFolderRequested, QuitRequested, CheckUpdatesRequested,
                   PairPhoneRequested, RestartRequested;
    /// <summary>Wake toggle change — receives the new state (App's SetWakeEnabled).</summary>
    public Action<bool>? WakeToggled;

    public TrayFlyout()
    {
        InitializeComponent();
        Deactivated += (_, _) => HideFlyout();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { HideFlyout(); e.Handled = true; } };
        VersionText.Text = "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "dev");
    }

    /// <summary>Updates the dynamic state (hotkey hint, safe mode, wake toggle) and shows near the given screen
    /// point (PHYSICAL pixels, e.g. WinForms Control.MousePosition — converted to DIPs here).</summary>
    public void ShowAt(System.Windows.Point physicalPoint, string hotkeyText, bool safeMode, bool wakeAvailable, bool wakeOn)
    {
        HotkeyChip.Text = hotkeyText;
        SafeModeCard.Visibility = safeMode ? Visibility.Visible : Visibility.Collapsed;
        WakeToggle.IsEnabled = wakeAvailable;
        WakeToggle.IsChecked = wakeAvailable && wakeOn;
        WakeHint.Text = wakeAvailable
            ? "Always-on · fully local · audio never leaves this PC"
            : "Wake-word model not installed";

        // Measure, then clamp into the monitor's WORK area (above the taskbar, on any edge).
        Show(); // realizes ActualWidth/Height + a PresentationSource for the DPI transform
        UpdateLayout();
        System.Windows.Point pt = physicalPoint;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } ct)
            pt = ct.TransformFromDevice.Transform(physicalPoint); // physical px → DIPs (per-monitor scale)
        var wa = SystemParameters.WorkArea;
        double x = Math.Clamp(pt.X - ActualWidth + 24, wa.Left, Math.Max(wa.Left, wa.Right - ActualWidth));
        double y = Math.Clamp(pt.Y - ActualHeight, wa.Top, Math.Max(wa.Top, wa.Bottom - ActualHeight));
        Left = x;
        Top = y;
        Activate();

        // Slide+fade in (island-style entrance).
        Card.Opacity = 0;
        SlideY.Y = 10;
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        SlideY.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void HideFlyout()
    {
        try { Hide(); } catch { }
    }

    private void Run(Action? action)
    {
        HideFlyout();
        action?.Invoke();
    }

    private void OnWakeToggled(object sender, RoutedEventArgs e) => WakeToggled?.Invoke(WakeToggle.IsChecked == true);
    private void OnCapabilities(object sender, RoutedEventArgs e) => Run(CapabilitiesRequested);
    private void OnSettings(object sender, RoutedEventArgs e) => Run(SettingsRequested);
    private void OnAudit(object sender, RoutedEventArgs e) => Run(AuditRequested);
    private void OnCommandCenter(object sender, RoutedEventArgs e) => Run(CommandCenterRequested);
    private void OnSpotify(object sender, RoutedEventArgs e) => Run(SpotifyRequested);
    private void OnViewLog(object sender, RoutedEventArgs e) => Run(ViewLogRequested);
    private void OnOpenFolder(object sender, RoutedEventArgs e) => Run(OpenFolderRequested);
    private void OnQuit(object sender, RoutedEventArgs e) => Run(QuitRequested);
    private void OnRestart(object sender, RoutedEventArgs e) => Run(RestartRequested);
    private void OnCheckUpdates(object sender, RoutedEventArgs e) => Run(CheckUpdatesRequested);
    private void OnPairPhone(object sender, RoutedEventArgs e) => Run(PairPhoneRequested);

    /// <summary>Phase-2 hook: shows the update row ("Check for updates" / "Update ready — restarts when you quit").</summary>
    public void SetUpdateRow(bool visible, string? label = null)
    {
        UpdateRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (label is not null) UpdateLabel.Text = label;
    }
}
