using System.Windows;
using Axon.Core;
using Axon.Safety;
using Brush = System.Windows.Media.Brush;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;

namespace Axon;

/// <summary>
/// Read-only viewer for the §12 hash-chained audit log (Batch 6 observability — transparency surface). Given
/// the LIVE <see cref="SqliteAuditLog"/> + <see cref="ISafetyReadiness"/>, it loads the newest rows off the UI
/// thread, shows the total count + chain-verify status + dangerous-tools readiness, and lists the rows in a
/// read-only grid. It only READS — never writes, never touches the HMAC key, never alters the chain.
/// </summary>
public partial class AuditLogWindow : Window
{
    private const int PageLimit = 500; // newest-N rows shown

    private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x5B, 0xD6, 0x8A));
    private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(0xE2, 0x68, 0x5B));
    private static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(0xE2, 0xC3, 0x6A));

    private readonly SqliteAuditLog _audit;       // CONCRETE — needs ListAsync (not on IAuditLog)
    private readonly ISafetyReadiness _readiness;

    public AuditLogWindow(SqliteAuditLog audit, ISafetyReadiness readiness)
    {
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
        InitializeComponent();

        // Readiness is fixed for the window's life → render it once, immediately.
        ReadinessText.Text = _readiness.DangerousToolsEnabled
            ? "Dangerous tools: enabled"
            : $"Dangerous tools: disabled — {_readiness.BlockReason}";
        ReadinessText.Foreground = _readiness.DangerousToolsEnabled ? Green : Amber;

        Loaded += (_, _) => _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            // All three reads run OFF the UI thread through AxonDatabase.WithConnection (serialized), so even a
            // concurrent live append queues safely behind the lock and the window never stalls the voice loop.
            var (rows, count, chainOk) = await Task.Run(async () =>
            {
                var recs = await _audit.ListAsync(PageLimit).ConfigureAwait(false);
                var c = await _audit.CountAsync().ConfigureAwait(false);
                var v = await _audit.VerifyChainAsync().ConfigureAwait(false);
                return (recs, c, v);
            }).ConfigureAwait(true);

            var vms = rows.Select(r => new Row(
                r.Seq,
                r.TsUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                r.Action, r.Scope, r.Result, Trunc(r.ArgsSha256))).ToList();

            Grid.ItemsSource = vms;
            CountText.Text = count > vms.Count
                ? $"{count} record(s) — showing newest {vms.Count}"
                : $"{count} record(s)";
            ChainText.Text = chainOk ? "Chain: verified" : "Chain: TAMPERED";
            ChainText.Foreground = chainOk ? Green : Red;
        }
        catch (Exception ex)
        {
            CountText.Text = "Failed to read audit log";
            ChainText.Text = ex.Message;
            ChainText.Foreground = Red;
        }
    }

    private static string Trunc(string? h) =>
        string.IsNullOrEmpty(h) ? "" : (h.Length <= 12 ? h : h[..12] + "…");

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = LoadAsync();
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private sealed record Row(long Seq, string TimeLocal, string Action, string Scope, string Result, string ArgsShort);
}
