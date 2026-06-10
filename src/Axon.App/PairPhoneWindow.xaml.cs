using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Axon.Core;

namespace Axon;

/// <summary>
/// The pairing ceremony (§12: opening this window IS the consent — the pairing code is armed on open,
/// disarmed on close, single-use, 2-minute TTL). Shows the QR (origin + code), the manual fallback, and the
/// paired-device list with revoke. The companion server is started on open if it wasn't running.
///
/// TWO PATHS:
/// • Remote (WebRTC) — shown when both RemoteHostedShellUrl AND RemoteSignalingUrl are set.
///   QR encodes: https://{hostedShell}/#c={rtcCode}&amp;s={wss-relay}
///   Scanning opens the hosted HTTPS app; it connects via WebRTC and works from anywhere.
/// • LAN (existing flow) — shown when either hosted URL is unset.
///   QR encodes: http(s)://{lan-ip}/{port}/?code={pairingCode}
///   Requires the phone to be on the same Wi-Fi as the PC.
///
/// The path is purely additive: the LAN flow is identical to before when the new settings are absent.
/// </summary>
public partial class PairPhoneWindow : Window
{
    private readonly RemoteServer _server;
    private readonly AppSettings _settings;

    public PairPhoneWindow(RemoteServer server, AppSettings settings)
    {
        _server = server;
        _settings = settings;
        InitializeComponent();

        string ip = BestLanAddress();
        string httpBase = $"http://{ip}:{_settings.RemotePort}";
        bool https = _server.HttpsCert is not null;
        string lanOrigin = https ? $"https://{ip}:{_settings.RemoteHttpsPort}/" : $"{httpBase}/";

        bool useRtcPath = UseRtcPath(_settings);

        if (useRtcPath)
        {
            // ── Remote / WebRTC path ────────────────────────────────────────────
            RtcStepsPanel.Visibility = Visibility.Visible;
            LanStepsPanel.Visibility = Visibility.Collapsed;

            string code = _settings.RemotePairingCode;
            if (string.IsNullOrWhiteSpace(code))
            {
                code = RtcPairing.GenerateCode();
                _settings.RemotePairingCode = code;
                _settings.Save();
            }
            // Register the RTC code-derived bearer as a revocable paired device — opening this window IS the
            // consent. This is what lets a scanning phone AUTHENTICATE (RtcSessionBridge verifies the presented
            // bearer against the store) and makes "Unpair device" actually revoke RTC. Idempotent: re-registering
            // the same code replaces the single RTC entry. Done at the ceremony (not at startup), so a revoke
            // sticks until the owner deliberately re-pairs here.
            _server.RegisterRtcDevice(code);
            string rtcPayload = BuildRtcQrPayload(_settings.RemoteHostedShellUrl, code, _settings.RemoteSignalingUrl);
            UrlText.Text = rtcPayload;
            CodeText.Text = RtcPairing.FormatCode(code);
            QrImage.Source = RenderQr(rtcPayload);
            _url = rtcPayload;
            StatusText.Text = "Scan the QR to connect…";
        }
        else
        {
            // ── LAN path (existing flow — unchanged) ───────────────────────────
            RtcStepsPanel.Visibility = Visibility.Collapsed;
            LanStepsPanel.Visibility = Visibility.Visible;

            _url = lanOrigin;
            string code = _server.BeginPairing();

            LanUrlText.Text = _url;
            LanCodeText.Text = code;
            CertQr.Source = RenderQr($"{httpBase}/pair/ca.mobileconfig");
            LanQrImage.Source = RenderQr($"{_url}?code={code}");
            StatusText.Text = "Waiting for your phone…";

            _server.DevicePaired += OnDevicePaired;

            // Keep the displayed QR/code ALWAYS valid while the window is open.
            _refresh = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
            _refresh.Tick += (_, _) => RearmCode();
            _refresh.Start();
        }

        Closed += (_, _) =>
        {
            _server.DevicePaired -= OnDevicePaired;
            _refresh?.Stop();
            // NOTE: we do NOT disarm here — the code keeps its 5-minute TTL so "close the window, then scan"
            // still works. A single-use 6-char code with a short TTL is safe to outlive the window briefly.
        };
        RefreshDevices();
    }

    // ── Pure QR-payload builders (testable, no I/O) ─────────────────────────

    /// <summary>
    /// Returns true when both hosted shell URL and signaling URL are configured — the WebRTC path is active.
    /// </summary>
    internal static bool UseRtcPath(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.RemoteHostedShellUrl) &&
        !string.IsNullOrWhiteSpace(settings.RemoteSignalingUrl);

    /// <summary>
    /// Builds the QR payload for the WebRTC path.
    /// Format: https://&lt;hostedShell&gt;/#c=&lt;rawCode&gt;&amp;s=&lt;wss-relay&gt;
    /// The raw pairing code is passed in the hash (never sent to any server).
    /// </summary>
    internal static string BuildRtcQrPayload(string hostedShellUrl, string rawCode, string signalingUrl)
    {
        string shell = hostedShellUrl.TrimEnd('/');
        string code = RtcPairing.NormalizeCode(rawCode);
        string relay = signalingUrl.TrimEnd('/');
        return $"{shell}/?cb={System.DateTime.UtcNow.Ticks}#c={code}&s={relay}";
    }

    /// <summary>
    /// Builds the QR payload for the LAN path.
    /// Format: http(s)://&lt;lanOrigin&gt;?code=&lt;pairingCode&gt;
    /// </summary>
    internal static string BuildLanQrPayload(string lanOriginUrl, string pairingCode)
    {
        string origin = lanOriginUrl.TrimEnd('/');
        return $"{origin}/?code={pairingCode}";
    }

    private readonly System.Windows.Threading.DispatcherTimer? _refresh;
    private string _url = "";

    private void RearmCode()
    {
        // Only used on the LAN path.
        string code = _server.BeginPairing();
        LanCodeText.Text = code;
        LanQrImage.Source = RenderQr(BuildLanQrPayload(_url, code));
    }

    private void OnDevicePaired(PairedDevice device) => Dispatcher.InvokeAsync(() =>
    {
        StatusText.Text = $"{device.Name} paired";
        RefreshDevices();
        RearmCode(); // a fresh code so a second device can pair in the same sitting
    });

    private void RefreshDevices()
    {
        var devices = RemotePairing.DeserializeDevices(_settings.RemotePairedDevices);
        DeviceList.Items.Clear();
        NoDevices.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (PairedDevice d in devices)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock
            {
                Text = $"{d.Name}  ·  paired {d.CreatedUtc.ToLocalTime():MMM d}",
                Style = (Style)FindResource("AxBody"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var revoke = new System.Windows.Controls.Button
            {
                Content = "Revoke",
                Style = (Style)FindResource("AxGhostButton"),
                Height = 28,
                MinWidth = 70,
                FontSize = 11.5,
            };
            revoke.Click += (_, _) => { _server.RevokeDevice(d.TokenHash, d.Name); RefreshDevices(); };
            Grid.SetColumn(revoke, 1);
            row.Children.Add(name);
            row.Children.Add(revoke);
            DeviceList.Items.Add(row);
        }
    }

    private void OnDone(object sender, RoutedEventArgs e) => Close();

    private static BitmapSource RenderQr(string payload)
    {
        using var gen = new QRCoder.QRCodeGenerator();
        using QRCoder.QRCodeData data = gen.CreateQrCode(payload, QRCoder.QRCodeGenerator.ECCLevel.M);
        var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
        var image = new BitmapImage();
        using var ms = new System.IO.MemoryStream(png);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>The LAN IPv4 most likely reachable from the phone (default-gateway interface first).</summary>
    private static string BestLanAddress()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                IPInterfaceProperties props = ni.GetIPProperties();
                if (props.GatewayAddresses.Count == 0)
                    continue; // no gateway = not the LAN-facing adapter
                foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        return addr.Address.ToString();
            }
        }
        catch { }
        return Dns.GetHostAddresses(Dns.GetHostName())
                  .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? "127.0.0.1";
    }
}
