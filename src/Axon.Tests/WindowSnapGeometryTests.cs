using Axon.Actions;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the PURE brains of <c>snap_window</c> (C2c): <see cref="WindowSnapGeometry"/> rect math (all ten
/// positions, odd work areas, every separator style) and <see cref="WindowSnapTool.ResolveByApp"/> ('app'
/// resolution by title then process name). The full Win32 path (GetMonitorInfoW/SetWindowPos against a REAL
/// window) is not exercised here — see the class remarks for why — this is the pure-math + pure-resolution
/// coverage plus the tool-level paths that need no live window at all (missing args, no foreground window,
/// no matching app).
/// </summary>
public sealed class WindowSnapGeometryTests
{
    private static readonly WindowRect Work = new(0, 0, 1920, 1040); // taskbar excluded

    [Theory]
    [InlineData("left", 0, 0, 960, 1040)]
    [InlineData("right", 960, 0, 960, 1040)]
    [InlineData("top", 0, 0, 1920, 520)]
    [InlineData("bottom", 0, 520, 1920, 520)]
    [InlineData("topleft", 0, 0, 960, 520)]
    [InlineData("topright", 960, 0, 960, 520)]
    [InlineData("bottomleft", 0, 520, 960, 520)]
    [InlineData("bottomright", 960, 520, 960, 520)]
    [InlineData("maximize", 0, 0, 1920, 1040)]
    public void Compute_EveryPosition_TilesTheWorkArea(string position, int x, int y, int w, int h)
    {
        Assert.Equal(new WindowRect(x, y, w, h), WindowSnapGeometry.Compute(position, Work));
    }

    [Fact]
    public void Compute_Center_IsInsetFromAllFourEdges()
    {
        WindowRect? r = WindowSnapGeometry.Compute("center", Work);
        Assert.NotNull(r);
        Assert.True(r!.Value.X > Work.X);
        Assert.True(r.Value.Y > Work.Y);
        Assert.True(r.Value.X + r.Value.Width < Work.X + Work.Width);
        Assert.True(r.Value.Y + r.Value.Height < Work.Y + Work.Height);
    }

    [Fact]
    public void Compute_OddWorkArea_HalvesLoseNoPixelColumn()
    {
        var odd = new WindowRect(0, 0, 1921, 1041);
        var l = WindowSnapGeometry.Compute("left", odd)!.Value;
        var r = WindowSnapGeometry.Compute("right", odd)!.Value;
        Assert.Equal(odd.Width, l.Width + r.Width);

        var t = WindowSnapGeometry.Compute("top", odd)!.Value;
        var b = WindowSnapGeometry.Compute("bottom", odd)!.Value;
        Assert.Equal(odd.Height, t.Height + b.Height);
    }

    [Fact]
    public void Compute_SecondMonitor_AnchorsAtItsOwnOrigin()
    {
        // A monitor to the right of the primary starts at a non-zero X origin.
        var second = new WindowRect(1920, 0, 2560, 1400);
        Assert.Equal(new WindowRect(1920, 0, 1280, 1400), WindowSnapGeometry.Compute("left", second));
        Assert.Equal(new WindowRect(1920 + 1280, 0, 1280, 1400), WindowSnapGeometry.Compute("right", second));
    }

    [Theory]
    [InlineData("topleft")]
    [InlineData("top left")]
    [InlineData("top-left")]
    [InlineData("top_left")]
    [InlineData("TopLeft")]
    [InlineData("TOP LEFT")]
    public void Compute_AcceptsEverySeparatorStyle_ForTheSameCorner(string spelling)
    {
        Assert.Equal(WindowSnapGeometry.Compute("topleft", Work), WindowSnapGeometry.Compute(spelling, Work));
    }

    [Theory]
    [InlineData("maximized")]
    [InlineData("full")]
    public void Compute_MaximizeAliases_MatchMaximize(string alias)
    {
        Assert.Equal(WindowSnapGeometry.Compute("maximize", Work), WindowSnapGeometry.Compute(alias, Work));
    }

    [Fact]
    public void Compute_UnknownOrNullPosition_ReturnsNull()
    {
        Assert.Null(WindowSnapGeometry.Compute("diagonal", Work));
        Assert.Null(WindowSnapGeometry.Compute(null, Work));
        Assert.Null(WindowSnapGeometry.Compute("", Work));
        Assert.Null(WindowSnapGeometry.Compute("minimize", Work)); // not a rect — see IsMinimize
    }

    [Theory]
    [InlineData("minimize", true)]
    [InlineData("minimized", true)]
    [InlineData("MINIMIZE", true)]
    [InlineData("left", false)]
    [InlineData("maximize", false)]
    [InlineData(null, false)]
    public void IsMinimize_OnlyTrueForMinimizeSpellings(string? position, bool expected)
    {
        Assert.Equal(expected, WindowSnapGeometry.IsMinimize(position));
    }

    // ── ResolveByApp: pure 'app' resolution (title first, then process name) ──────

    [Fact]
    public void ResolveByApp_MatchesByTitleSubstring_CaseInsensitive()
    {
        var windows = new[]
        {
            new WindowEntry(100, "Untitled - Notepad", 1),
            new WindowEntry(200, "main.cs - Visual Studio Code", 2),
        };
        IntPtr hwnd = WindowSnapTool.ResolveByApp(windows, "CODE", _ => null);
        Assert.Equal(new IntPtr(200), hwnd);
    }

    [Fact]
    public void ResolveByApp_FallsBackToProcessName_WhenTitleDoesNotMatch()
    {
        var windows = new[]
        {
            new WindowEntry(100, "Inbox", 1),
            new WindowEntry(200, "Untitled document", 2),
        };
        IntPtr hwnd = WindowSnapTool.ResolveByApp(windows, "chrome",
            pid => pid == 2 ? "chrome" : "explorer");
        Assert.Equal(new IntPtr(200), hwnd);
    }

    [Fact]
    public void ResolveByApp_NoMatch_ReturnsZero()
    {
        var windows = new[] { new WindowEntry(100, "Inbox", 1) };
        IntPtr hwnd = WindowSnapTool.ResolveByApp(windows, "spotify", _ => null);
        Assert.Equal(IntPtr.Zero, hwnd);
    }

    [Fact]
    public void ResolveByApp_EmptyWindowList_ReturnsZero()
    {
        IntPtr hwnd = WindowSnapTool.ResolveByApp(Array.Empty<WindowEntry>(), "anything", _ => null);
        Assert.Equal(IntPtr.Zero, hwnd);
    }

    // ── Tool-level: paths that need no real Win32 window at all ────────────────────

    [Fact]
    public async Task ExecuteAsync_MissingPosition_ReturnsGracefulError()
    {
        var tool = new WindowSnapTool(() => Array.Empty<WindowEntry>(), () => IntPtr.Zero);
        var input = System.Text.Json.JsonDocument.Parse("""{"app":"chrome"}""").RootElement;
        var result = await tool.ExecuteAsync("tu1", input);
        Assert.True(result.IsError);
        Assert.Contains("position", result.Content);
    }

    [Fact]
    public async Task ExecuteAsync_NoForegroundWindow_ReturnsGracefulError()
    {
        var tool = new WindowSnapTool(() => Array.Empty<WindowEntry>(), () => IntPtr.Zero);
        var input = System.Text.Json.JsonDocument.Parse("""{"position":"left"}""").RootElement;
        var result = await tool.ExecuteAsync("tu1", input);
        Assert.True(result.IsError);
        Assert.Contains("foreground", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_AppNotFound_ReturnsGracefulError()
    {
        var tool = new WindowSnapTool(() => Array.Empty<WindowEntry>(), () => IntPtr.Zero);
        var input = System.Text.Json.JsonDocument.Parse("""{"app":"nonexistent","position":"left"}""").RootElement;
        var result = await tool.ExecuteAsync("tu1", input);
        Assert.True(result.IsError);
        Assert.Contains("nonexistent", result.Content);
    }

    [Fact]
    public async Task ExecuteAsync_MinimizeOnAnInvalidHandle_FailsGracefully_NotCrash()
    {
        // IsWindow(garbage-handle) is a safe, well-defined Win32 call (returns false, never crashes),
        // so Win32Action.MinimizeWindow throws ArgumentException, which the tool catches — proving the
        // "elevated / already closed" graceful-failure path without needing a real live window.
        var tool = new WindowSnapTool(() => Array.Empty<WindowEntry>(), () => new IntPtr(0xDEAD_BEEF));
        var input = System.Text.Json.JsonDocument.Parse("""{"position":"minimize"}""").RootElement;
        var result = await tool.ExecuteAsync("tu1", input);
        Assert.True(result.IsError);
    }

    [Fact]
    public void Descriptor_IsAppApiTier_NoConfirm_ButMutatesState_SoItIsNotBoardSourceEligible()
    {
        var tool = new WindowSnapTool(() => Array.Empty<WindowEntry>());
        Assert.Equal(Axon.Core.ToolTier.AppApi, tool.Descriptor.Tier);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        Assert.False(tool.Descriptor.Scope.IsDangerous);
        // MutatesState=true is the ONLY thing barring an AppApi+no-confirm+non-dangerous tool from
        // BoardHost.IsToolReadOnly (see that predicate's doc comment) — assert it directly.
        Assert.True(tool.Descriptor.Scope.MutatesState);
    }
}
