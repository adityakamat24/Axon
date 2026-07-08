using System.Runtime.Versioning;
using System.Text.Json;
using Axon.Core;
using Axon.Perception;

namespace Axon.Actions;

/// <summary>
/// A pixel rectangle (virtual-desktop coordinates) — the monitor WORK area handed in, or the computed
/// snap target handed out. Kept distinct from <see cref="Axon.Core.SnapRect"/> (Pack 1's rect type) so
/// this file has no compile-time coupling to that unowned type; the two are structurally identical.
/// </summary>
public readonly record struct WindowRect(int X, int Y, int Width, int Height);

/// <summary>
/// PURE window-snap geometry (C2c): "left/right/top/bottom halves, the four corner quarters spelled
/// WITHOUT a separator (topleft/topright/bottomleft/bottomright — this tool's schema), maximize, center"
/// as plain rect math over a monitor's WORK area (taskbar excluded). No Win32, no I/O — fully
/// unit-testable. <c>minimize</c> is NOT a rect (it collapses the window instead) so it is handled by the
/// caller before this is ever consulted.
/// </summary>
public static class WindowSnapGeometry
{
    /// <summary>The rect-producing positions this class understands (excludes "minimize").</summary>
    public static readonly string[] Positions =
    {
        "left", "right", "top", "bottom", "topleft", "topright", "bottomleft", "bottomright",
        "maximize", "center",
    };

    /// <summary>Computes the target rect for a snap position inside a work area. Null = unknown position.</summary>
    public static WindowRect? Compute(string? position, WindowRect workArea)
    {
        int x = workArea.X, y = workArea.Y, w = workArea.Width, h = workArea.Height;
        int halfW = w / 2, halfH = h / 2;
        return Normalize(position) switch
        {
            "left" => new WindowRect(x, y, halfW, h),
            "right" => new WindowRect(x + halfW, y, w - halfW, h),
            "top" => new WindowRect(x, y, w, halfH),
            "bottom" => new WindowRect(x, y + halfH, w, h - halfH),
            "topleft" => new WindowRect(x, y, halfW, halfH),
            "topright" => new WindowRect(x + halfW, y, w - halfW, halfH),
            "bottomleft" => new WindowRect(x, y + halfH, halfW, h - halfH),
            "bottomright" => new WindowRect(x + halfW, y + halfH, w - halfW, h - halfH),
            "maximize" or "maximized" or "full" => new WindowRect(x, y, w, h),
            "center" or "centre" => new WindowRect(x + w / 6, y + h / 12, w * 2 / 3, h * 5 / 6),
            _ => null,
        };
    }

    /// <summary>True for "minimize"/"minimized" — the one position that is not a rect at all.</summary>
    public static bool IsMinimize(string? position)
    {
        string? n = Normalize(position);
        return n is "minimize" or "minimized";
    }

    /// <summary>
    /// Collapses ANY separator style (spaces, hyphens, underscores) so "top left" / "top-left" / "top_left"
    /// / "topleft" all normalize to the same no-separator key this tool's schema advertises.
    /// </summary>
    private static string? Normalize(string? position)
    {
        if (string.IsNullOrWhiteSpace(position)) return null;
        return position.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
    }
}

/// <summary>
/// "snap_window" (C2c) — arrange the FOREGROUND window (or one named by <c>app</c>) into a half/quarter/
/// maximize/minimize/center layout. Supersedes Pack 1's title-REQUIRED <c>SnapWindowTool</c>
/// (<c>SystemControlTools.cs</c>) via <see cref="IToolRegistry.Replace"/> at the SAME registry slot — see
/// the registration comment in <c>App.xaml.cs</c> — so the richer app-optional/minimize/no-separator
/// schema below becomes the live implementation without touching that unowned file.
///
/// <para><b>Tier/scope.</b> AppApi, no confirm (a snap is trivially reversible — snap it again). It has a
/// real side effect (window geometry) but persists nothing, so <see cref="CapabilityScope.MutatesState"/>
/// is set defensively anyway: AppApi + no-confirm + not-dangerous would otherwise pass
/// <c>BoardHost.IsToolReadOnly</c> and become eligible as an unattended, timer-driven board source, which
/// is wrong for a tool with a visible side effect.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowSnapTool : ITool
{
    public const string ToolName = "snap_window";

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private readonly Func<IReadOnlyList<WindowEntry>> _enumerateWindows;
    private readonly Func<IntPtr> _getForegroundWindow;
    private readonly Func<int, string?> _processName;

    /// <param name="enumerateWindows">Lists visible top-level windows (title/pid) for 'app' matching.</param>
    /// <param name="getForegroundWindow">Returns the active window; defaults to the real Win32 call.</param>
    /// <param name="processName">Pid → process name (best-effort; null if the process has exited). Defaults
    /// to <see cref="System.Diagnostics.Process.GetProcessById(int)"/>.</param>
    public WindowSnapTool(
        Func<IReadOnlyList<WindowEntry>> enumerateWindows,
        Func<IntPtr>? getForegroundWindow = null,
        Func<int, string?>? processName = null)
    {
        _enumerateWindows = enumerateWindows ?? throw new ArgumentNullException(nameof(enumerateWindows));
        _getForegroundWindow = getForegroundWindow ?? (() => SystemControlNative.GetForegroundWindow());
        _processName = processName ?? DefaultProcessName;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Snap/arrange a window: left|right|top|bottom halves, the four corners (topleft, topright, " +
                "bottomleft, bottomright), maximize, minimize, or center. Acts on the CURRENT/foreground window " +
                "by default; pass 'app' (a title or process-name substring, e.g. 'chrome', 'code') to target a " +
                "different window instead. $0, instant, no confirmation needed.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "app": { "type": "string", "description": "Optional: title/process substring of the window to snap (e.g. 'chrome'). Omit to act on the foreground window." },
                    "position": { "type": "string", "enum": ["left","right","top","bottom","topleft","topright","bottomleft","bottomright","maximize","minimize","center"] }
                  },
                  "required": ["position"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.AppApi,
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false,
                MutatesState: true));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? app = SysJson.Str(input, "app");
        string? position = SysJson.Str(input, "position");
        if (string.IsNullOrWhiteSpace(position))
            return Task.FromResult(ToolResult.Error(toolUseId, "snap_window needs 'position'."));

        IntPtr hwnd;
        if (!string.IsNullOrWhiteSpace(app))
        {
            hwnd = ResolveByApp(app!);
            if (hwnd == IntPtr.Zero)
                return Task.FromResult(ToolResult.Error(toolUseId, $"No window matching '{app}'."));
        }
        else
        {
            hwnd = _getForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return Task.FromResult(ToolResult.Error(toolUseId, "There's no foreground window to snap right now."));
        }

        if (WindowSnapGeometry.IsMinimize(position))
        {
            try
            {
                Win32Action.MinimizeWindow(hwnd);
                return Task.FromResult(ToolResult.Ok(toolUseId, "Minimized."));
            }
            catch (Exception ex)
            {
                return Task.FromResult(ToolResult.Error(toolUseId,
                    $"Couldn't minimize that window — it may be elevated or already closed ({ex.Message})."));
            }
        }

        IntPtr mon = SystemControlNative.MonitorFromWindow(hwnd, SystemControlNative.MONITOR_DEFAULTTONEAREST);
        var mi = new SystemControlNative.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<SystemControlNative.MONITORINFO>() };
        if (!SystemControlNative.GetMonitorInfoW(mon, ref mi))
            return Task.FromResult(ToolResult.Error(toolUseId, "Couldn't read that window's monitor work area."));

        var work = new WindowRect(mi.rcWork.Left, mi.rcWork.Top,
            mi.rcWork.Right - mi.rcWork.Left, mi.rcWork.Bottom - mi.rcWork.Top);
        WindowRect? target = WindowSnapGeometry.Compute(position, work);
        if (target is not { } rect)
            return Task.FromResult(ToolResult.Error(toolUseId, $"Unknown position '{position}'."));

        // Un-maximize first so SetWindowPos's explicit size/position actually applies.
        SystemControlNative.ShowWindow(hwnd, SystemControlNative.SW_RESTORE);
        bool ok = Win32.SetWindowPos(hwnd, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height,
            SWP_NOZORDER | SWP_SHOWWINDOW);

        return Task.FromResult(ok
            ? ToolResult.Ok(toolUseId, $"Snapped to {position}.")
            : ToolResult.Error(toolUseId, "Couldn't move that window — it may be running elevated."));
    }

    /// <summary>Matches 'app' against a window's title, then (best-effort) its owning process name.</summary>
    private IntPtr ResolveByApp(string app) =>
        ResolveByApp(_enumerateWindows(), app, _processName);

    /// <summary>
    /// PURE resolution logic (internal, directly unit-tested — no Win32 involved): title match wins first,
    /// then a process-name match. Extracted out of the instance so tests can drive it with a fake window
    /// list and a fake process-name lookup, with zero real OS calls.
    /// </summary>
    internal static IntPtr ResolveByApp(IReadOnlyList<WindowEntry> windows, string app, Func<int, string?> processName)
    {
        foreach (WindowEntry w in windows)
            if (w.Title.Contains(app, StringComparison.OrdinalIgnoreCase))
                return new IntPtr(w.Hwnd);

        foreach (WindowEntry w in windows)
        {
            string? proc = processName(w.Pid);
            if (proc is not null && proc.Contains(app, StringComparison.OrdinalIgnoreCase))
                return new IntPtr(w.Hwnd);
        }

        return IntPtr.Zero;
    }

    private static string? DefaultProcessName(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return null; // process exited between enumeration and lookup — not a fatal error
        }
    }
}
