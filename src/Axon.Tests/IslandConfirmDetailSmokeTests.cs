using System.Reflection;
using System.Threading;
using System.Windows;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// STA smoke coverage for the W5 "informed confirmations" island UI (the confirm chip's new view-details
/// expander). Mirrors <see cref="IslandWindowSmokeTests"/>'s pattern exactly (construct on a dedicated STA
/// thread — WPF windows demand one — and capture any exception instead of letting it escape the thread
/// silently): a normal build compiles the XAML to BAML but does NOT seal <c>ControlTemplate</c>s until
/// <c>InitializeComponent</c> runs at construction, so a bad element reference in the new
/// <c>ViewDetailsToggle</c>/<c>ArgsPreviewBorder</c> markup would only surface here, not at build time.
///
/// <para>Beyond the seal check, this drives the actual behavior through the private handlers via
/// reflection (there is no public entry point — the router marshals onto the Dispatcher, which never pumps
/// in a headless test): the rich <c>Detail</c> string and the raw <c>ArgsPreview</c> land on the right
/// TextBlocks, the expander starts collapsed and toggles on click, a request with nothing worth showing
/// ("{}") hides the toggle entirely, and clearing the request (null) resets every new field so a stale
/// expansion can never bleed into the next chip.</para>
/// </summary>
public sealed class IslandConfirmDetailSmokeTests
{
    private static ConfirmationRequest Req(string title, string detail, string argsPreview) =>
        new(title, detail, "write_file", argsPreview);

    [Fact]
    public void ConfirmChip_ShowsRichDetail_AndArgsPreview_TogglesAndResets()
    {
        if (!OperatingSystem.IsWindows())
            return; // WPF + WinRT — Windows only.

        Exception? captured = null;
        var t = new Thread(() =>
        {
            try
            {
                var media = new Axon.Perception.SystemMediaService();
                var island = new Axon.IslandWindow(media);

                MethodInfo onChanged = typeof(Axon.IslandWindow)
                    .GetMethod("OnConfirmationChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
                MethodInfo onToggle = typeof(Axon.IslandWindow)
                    .GetMethod("OnViewDetailsToggleClick", BindingFlags.NonPublic | BindingFlags.Instance)!;

                var req = Req(
                    "Allow write_file?",
                    "This OVERWRITES the existing file — a backup will be kept.",
                    "{\"path\":\"C:\\\\notes.txt\",\"overwrite\":true}");
                Invoke(onChanged, island, req);

                Assert.Equal("Allow write_file?", island.ConfirmTitle.Text);
                Assert.Equal("This OVERWRITES the existing file — a backup will be kept.", island.ConfirmDetail.Text);
                Assert.Equal(req.ArgsPreview, island.ArgsPreviewText.Text);
                Assert.Equal(Visibility.Visible, island.ViewDetailsToggle.Visibility);
                Assert.Equal(Visibility.Collapsed, island.ArgsPreviewBorder.Visibility); // starts collapsed
                Assert.Equal("View details", island.ViewDetailsToggle.Content);

                // Toggle open, then closed.
                Invoke(onToggle, island, island, new RoutedEventArgs());
                Assert.Equal(Visibility.Visible, island.ArgsPreviewBorder.Visibility);
                Assert.Equal("Hide details", island.ViewDetailsToggle.Content);

                Invoke(onToggle, island, island, new RoutedEventArgs());
                Assert.Equal(Visibility.Collapsed, island.ArgsPreviewBorder.Visibility);
                Assert.Equal("View details", island.ViewDetailsToggle.Content);

                // A request with nothing worth showing hides the toggle entirely.
                Invoke(onChanged, island, Req("Allow noop?", "Does nothing notable.", "{}"));
                Assert.Equal(Visibility.Collapsed, island.ViewDetailsToggle.Visibility);

                // Clearing (null) resets everything so a stale expansion never bleeds into the next chip.
                Invoke(onChanged, island, (ConfirmationRequest?)null);
                Assert.Equal(string.Empty, island.ConfirmTitle.Text);
                Assert.Equal(string.Empty, island.ConfirmDetail.Text);
                Assert.Equal(string.Empty, island.ArgsPreviewText.Text);
                Assert.Equal(Visibility.Collapsed, island.ViewDetailsToggle.Visibility);
                Assert.Equal(Visibility.Collapsed, island.ArgsPreviewBorder.Visibility);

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

        Assert.True(finished, "IslandWindow confirm-detail smoke test did not complete within 30s.");
        Assert.Null(captured); // any XAML/template-seal error, or a handler exception, surfaces here
    }

    /// <summary>Invokes a private instance method, unwrapping <see cref="TargetInvocationException"/> so a
    /// failure inside the handler reports its real (inner) exception instead of the reflection wrapper.</summary>
    private static void Invoke(MethodInfo method, object target, params object?[] args)
    {
        try
        {
            method.Invoke(target, args);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            throw tie.InnerException;
        }
    }
}
