using System.Threading;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Smoke test that the <c>run_powershell</c> code-review modal's XAML LOADS + binds at runtime (the same
/// seal-the-templates guard as <see cref="IslandWindowSmokeTests"/>). This window is the §12 surface that shows
/// the user the full script before it runs, so a XAML break would silently disable informed consent.
/// </summary>
public sealed class CodeReviewWindowSmokeTests
{
    [Fact]
    public void CodeReviewWindow_Constructs_AndShowsScript()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Exception? captured = null;
        string? shownTitle = null;
        var t = new Thread(() =>
        {
            try
            {
                var req = new ConfirmationRequest(
                    Title: "Run this PowerShell on your PC?",
                    Detail: "This script may: may delete files. Review it before approving.",
                    ToolName: "run_powershell",
                    ArgsPreview: "Get-Process | Select-Object -First 3\nRemove-Item C:\\temp\\x.txt");
                var win = new Axon.CodeReviewWindow(req);
                shownTitle = win.Title;
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        bool finished = t.Join(TimeSpan.FromSeconds(30));

        Assert.True(finished, "CodeReviewWindow construction did not complete within 30s.");
        Assert.Null(captured);
        Assert.Contains("Run this PowerShell", shownTitle);
    }
}
