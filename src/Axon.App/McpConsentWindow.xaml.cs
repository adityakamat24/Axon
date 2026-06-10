using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
// Axon.App references BOTH WPF and WinForms/System.Drawing (the tray icon) ⇒ bare Color is ambiguous.
using Color = System.Windows.Media.Color;

namespace Axon;

/// <summary>
/// First-connect (and rug-pull re-consent) approval dialog for ONE MCP server. It is presentation only:
/// it renders the server name, the EXACT post-rewrite command line / URL (untruncated), and the full tool
/// list with each tool's server-supplied description plus its readOnly/destructive annotation flags labelled
/// as UNVERIFIED hints (the bridge always treats MCP content as untrusted and gates non-readOnly tools — the
/// flags are a UX aid, never a security claim). Approve → DialogResult true (the host pins + registers every
/// tool); Decline → false (the host disables the server in mcp.json). No manager/registry access here, exactly
/// like CodeReviewWindow / BuildPlanWindow resolve a single Approve/Deny.
/// </summary>
public partial class McpConsentWindow : Window
{
    /// <summary>One tool row to display in the consent list.</summary>
    public sealed record ToolRow(string Name, string Description, string HintLabel, bool Changed, string DiffSummary);

    /// <summary>The full payload for the dialog (server name, exact launch line, the tool rows, and whether any changed).</summary>
    public sealed record Payload(string ServerName, string LaunchLine, IReadOnlyList<ToolRow> Tools, bool AnyChanged);

    public McpConsentWindow(Payload payload)
    {
        if (payload is null) throw new System.ArgumentNullException(nameof(payload));
        InitializeComponent();

        TitleText.Text = payload.AnyChanged
            ? $"Re-approve “{payload.ServerName}”? (a tool changed)"
            : $"Approve the MCP server “{payload.ServerName}”?";
        CommandText.Text = payload.LaunchLine;

        if (payload.AnyChanged)
        {
            ChangedBanner.Visibility = Visibility.Visible;
            ChangedText.Text =
                "One or more tools changed since you last approved them. A changed tool description can be a " +
                "“rug pull” (a benign tool quietly repurposed), so it was un-registered and needs your " +
                "approval again. Review the changes below before approving.";
        }

        BuildRows(payload.Tools);
    }

    private void BuildRows(IReadOnlyList<ToolRow> tools)
    {
        ToolsPanel.Children.Clear();
        foreach (var t in tools)
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8),
            };
            var stack = new StackPanel();

            // Header row: tool name + UNVERIFIED hint badge.
            var header = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            header.Children.Add(new TextBlock
            {
                Text = t.Name,
                Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xF0)),
                FontFamily = new System.Windows.Media.FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            header.Children.Add(new TextBlock
            {
                Text = "  " + t.HintLabel,
                Foreground = new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x97)),
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            });
            stack.Children.Add(header);

            if (!string.IsNullOrWhiteSpace(t.Description))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = t.Description,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0xB9, 0xC2)),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0),
                });
            }

            if (t.Changed && !string.IsNullOrWhiteSpace(t.DiffSummary))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = t.DiffSummary,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xE2, 0xC3, 0x6A)),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            }

            card.Child = stack;
            ToolsPanel.Children.Add(card);
        }
    }

    private void OnApprove(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnDecline(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>Builds the UNVERIFIED hint label for a tool from its (server-supplied) annotation flags.</summary>
    public static string HintLabel(bool? readOnly, bool? destructive)
    {
        if (destructive == true) return "(destructive — UNVERIFIED hint; will ask each time)";
        if (readOnly == true) return "(read-only — UNVERIFIED hint)";
        return "(may modify — UNVERIFIED hint; will ask each time)";
    }
}
