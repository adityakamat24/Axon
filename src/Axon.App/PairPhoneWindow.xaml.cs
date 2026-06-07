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
        // Pair over HTTPS so voice + notifications work once the cert is trusted (HTTP is the text-only fallback).
        bool https = _server.HttpsCert is not null;
        _url = https ? $"https://{ip}:{_settings.RemoteHttpsPort}/" : $"{httpBase}/";
        string code = _server.BeginPairing();

        UrlText.Text = _url;
        CodeText.Text = code;
        // The cert is downloaded over plain HTTP (the phone can't trust HTTPS yet).
        CertQr.Source = RenderQr($"{httpBase}/pair/ca.mobileconfig");
        QrImage.Source = RenderQr($"{_url}?code={code}");
        StatusText.Text = "Waiting for your phone…";

        _server.DevicePaired += OnDevicePaired;

        // Keep the displayed QR/code ALWAYS valid while the window is open: re-arm well before the TTL so a
        // slow "open window → find phone → open camera → scan" never hits an expired code (the reported bug).
        _refresh = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _refresh.Tick += (_, _) => RearmCode();
        _refresh.Start();

        Closed += (_, _) =>
        {
            _server.DevicePaired -= OnDevicePaired;
            _refresh.Stop();
            // NOTE: we do NOT disarm here — the code keeps its 5-minute TTL so "close the window, then scan"
            // still works. A single-use 6-char code with a short TTL is safe to outlive the window briefly.
        };
        RefreshDevices();
    }

    private readonly System.Windows.Threading.DispatcherTimer _refresh;
    private string _url = "";

    private void RearmCode()
    {
        string code = _server.BeginPairing();
        CodeText.Text = code;
        QrImage.Source = RenderQr($"{_url}?code={code}");
    }

    private void OnDevicePaired(PairedDevice device) => Dispatcher.InvokeAsync(() =>
    {
        StatusText.Text = $"✓ {device.Name} paired";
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
