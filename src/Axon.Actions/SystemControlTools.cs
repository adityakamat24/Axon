using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Axon.Core;

namespace Axon.Actions;

/// <summary>
/// Pack 1 — the BASIC system controls a voice assistant is reflexively asked for dozens of times a day:
/// master volume/mute, universal media keys, screenshots, quick notes, lock/sleep, recycle bin, window snap.
/// All local Win32/CoreAudio, $0, instant. Tier-3 SystemCall; only the genuinely consequential ones confirm
/// (sleep, empty recycle bin) — volume/media/snap/lock are trivially reversible and flow without friction.
/// </summary>
internal static class SystemControlNative
{
    [DllImport("user32.dll")] public static extern bool LockWorkStation();
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO info);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("powrprof.dll", SetLastError = true)] public static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHQueryRecycleBinW(string? rootPath, ref SHQUERYRBINFO info);

    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const int SW_RESTORE = 9;
    public const uint SHERB_NOCONFIRMATION = 0x1, SHERB_NOPROGRESSUI = 0x2, SHERB_NOSOUND = 0x4;
    public const byte VK_MEDIA_NEXT = 0xB0, VK_MEDIA_PREV = 0xB1, VK_MEDIA_STOP = 0xB2, VK_MEDIA_PLAY_PAUSE = 0xB3;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    public static void TapMediaKey(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder text, int count);
    [DllImport("user32.dll")] internal static extern int GetWindowTextLengthW(IntPtr hWnd);
}

/// <summary>The FOCUSED app — Dictate Anywhere's per-app tone signal (public; natives stay internal).</summary>
public static class FocusedApp
{
    /// <summary>The focused window's process name (lowercase, no extension), or null.</summary>
    public static string? ProcessName()
    {
        try
        {
            IntPtr hwnd = SystemControlNative.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            _ = SystemControlNative.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName.ToLowerInvariant();
        }
        catch { return null; }
    }

    /// <summary>The focused window's (process name lowercased, window title) in ONE foreground-window read —
    /// the cheap per-turn screen-awareness signal (Phase 3). Either field is null on failure.</summary>
    public static (string? Process, string? Title) Snapshot()
    {
        try
        {
            IntPtr hwnd = SystemControlNative.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return (null, null);
            _ = SystemControlNative.GetWindowThreadProcessId(hwnd, out uint pid);
            string? proc = null;
            if (pid != 0)
                try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); proc = p.ProcessName.ToLowerInvariant(); }
                catch { /* process gone */ }
            string? title = null;
            int len = SystemControlNative.GetWindowTextLengthW(hwnd);
            if (len > 0)
            {
                var sb = new System.Text.StringBuilder(len + 1);
                if (SystemControlNative.GetWindowTextW(hwnd, sb, sb.Capacity) > 0)
                {
                    string t = sb.ToString().Trim();
                    if (t.Length > 0) title = t;
                }
            }
            return (proc, title);
        }
        catch { return (null, null); }
    }
}

internal static class SysJson
{
    public static string? Str(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? Int(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

    public static bool? Bool(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;
}

/// <summary>"set_system_volume" — the MACHINE's master volume/mute (any app's audio, not just Spotify).</summary>
public sealed class SetSystemVolumeTool : ITool
{
    public const string ToolName = "set_system_volume";

    public SetSystemVolumeTool()
    {
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Set OR READ the SYSTEM master volume/mute — affects everything playing (YouTube, games, calls), " +
                "not just Spotify. 'level' 0-100 absolute, OR 'delta' signed adjust (e.g. -10 for 'a bit " +
                "quieter'), OR 'mute' true/false — or call with NO arguments to just read the current level. " +
                "Use for \"turn it down/up\", \"volume to 30\", \"mute\", \"how loud is it\".",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "level":{"type":"integer","description":"Absolute volume 0-100."},
                  "delta":{"type":"integer","description":"Signed adjustment, e.g. -10 or +20."},
                  "mute":{"type":"boolean","description":"true to mute, false to unmute."}
                }}
                """).RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            Scope: new CapabilityScope(false, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            if (SysJson.Bool(input, "mute") is { } mute)
            {
                bool now = Axon.Perception.AudioDeviceControl.SetMute(mute);
                return Task.FromResult(ToolResult.Ok(toolUseId, now ? "Muted." : "Unmuted."));
            }
            if (SysJson.Int(input, "level") is { } level)
                return Task.FromResult(ToolResult.Ok(toolUseId,
                    $"System volume set to {Axon.Perception.AudioDeviceControl.SetLevel(level)}%."));
            if (SysJson.Int(input, "delta") is { } delta)
                return Task.FromResult(ToolResult.Ok(toolUseId,
                    $"System volume now {Axon.Perception.AudioDeviceControl.Adjust(delta)}%."));
            var (cur, muted) = Axon.Perception.AudioDeviceControl.Get();
            return Task.FromResult(ToolResult.Ok(toolUseId, $"System volume is {cur}%{(muted ? " (muted)" : "")}."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"Couldn't change the system volume: {ex.Message}"));
        }
    }
}

/// <summary>"media_key" — the universal transport remote (works on YouTube/VLC/podcasts/any player).</summary>
public sealed class MediaKeyTool : ITool
{
    public const string ToolName = "media_key";

    public MediaKeyTool()
    {
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Press a SYSTEM media key — controls WHATEVER is playing anywhere (YouTube tab, VLC, podcasts, " +
                "any player). Use for \"pause\", \"play\", \"next/skip\", \"previous\" when the audio isn't " +
                "(or might not be) Spotify. Prefer the Spotify tools when Spotify is confirmed playing.",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "action":{"type":"string","enum":["playpause","next","previous","stop"]}
                },"required":["action"]}
                """).RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            Scope: new CapabilityScope(false, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        byte vk = SysJson.Str(input, "action")?.ToLowerInvariant() switch
        {
            "playpause" or "play" or "pause" => SystemControlNative.VK_MEDIA_PLAY_PAUSE,
            "next" or "skip" => SystemControlNative.VK_MEDIA_NEXT,
            "previous" or "prev" or "back" => SystemControlNative.VK_MEDIA_PREV,
            "stop" => SystemControlNative.VK_MEDIA_STOP,
            _ => 0,
        };
        if (vk == 0)
            return Task.FromResult(ToolResult.Error(toolUseId, "media_key needs action: playpause|next|previous|stop."));
        SystemControlNative.TapMediaKey(vk);
        return Task.FromResult(ToolResult.Ok(toolUseId, "Media key sent."));
    }
}

/// <summary>"take_screenshot" — save the screen (or the active window) to a file or the clipboard.</summary>
public sealed class TakeScreenshotTool : ITool
{
    public const string ToolName = "take_screenshot";
    private readonly Func<IReadOnlyList<ScreenshotResult>> _captureAll;
    private readonly IReadOnlyList<string> _writeRoots;

    public TakeScreenshotTool(Func<IReadOnlyList<ScreenshotResult>> captureAll, IReadOnlyList<string> writeRoots)
    {
        ArgumentNullException.ThrowIfNull(captureAll);
        _captureAll = captureAll;
        _writeRoots = writeRoots ?? Array.Empty<string>();
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Take a screenshot. 'target': screen (the active monitor, default) or active_window. 'dest': " +
                "file (default — Desktop, or 'path') or clipboard. Use for \"take a screenshot\", \"grab this " +
                "window\", \"screenshot to my clipboard\".",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "target":{"type":"string","enum":["screen","active_window"]},
                  "dest":{"type":"string","enum":["file","clipboard"]},
                  "path":{"type":"string","description":"Optional explicit .png path (inside your allowed folders)."}
                }}
                """).RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            Scope: new CapabilityScope(false, false, Array.Empty<string>(), _writeRoots, Array.Empty<string>(), false));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            IReadOnlyList<ScreenshotResult> shots = _captureAll();
            if (shots.Count == 0)
                return Task.FromResult(ToolResult.Error(toolUseId, "Screen capture produced nothing."));
            ScreenshotResult shot = shots[0]; // active (cursor) monitor first by contract

            using var ms = new MemoryStream(shot.JpegBytes);
            using var full = new System.Drawing.Bitmap(ms);
            System.Drawing.Bitmap image = full;

            if (string.Equals(SysJson.Str(input, "target"), "active_window", StringComparison.OrdinalIgnoreCase))
            {
                IntPtr hwnd = SystemControlNative.GetForegroundWindow();
                if (hwnd != IntPtr.Zero && SystemControlNative.GetWindowRect(hwnd, out var r))
                {
                    // Window rect is virtual-desktop px; the shot's Bounds anchor converts to bitmap-local.
                    var local = System.Drawing.Rectangle.Intersect(
                        new System.Drawing.Rectangle(0, 0, full.Width, full.Height),
                        new System.Drawing.Rectangle(r.Left - shot.Bounds.X, r.Top - shot.Bounds.Y,
                                                     r.Right - r.Left, r.Bottom - r.Top));
                    if (local.Width > 8 && local.Height > 8)
                        image = full.Clone(local, full.PixelFormat);
                }
            }

            try
            {
                if (string.Equals(SysJson.Str(input, "dest"), "clipboard", StringComparison.OrdinalIgnoreCase))
                {
                    var img = image; // capture for the STA closure
                    Exception? err = null;
                    var sta = new Thread(() =>
                    {
                        try { System.Windows.Forms.Clipboard.SetImage(img); }
                        catch (Exception ex) { err = ex; }
                    });
                    sta.SetApartmentState(ApartmentState.STA);
                    sta.IsBackground = true;
                    sta.Start();
                    if (!sta.Join(TimeSpan.FromSeconds(5)) || err is not null)
                        return Task.FromResult(ToolResult.Error(toolUseId, $"Clipboard write failed: {err?.Message ?? "timeout"}"));
                    return Task.FromResult(ToolResult.Ok(toolUseId, "Screenshot is on the clipboard."));
                }

                string path = SysJson.Str(input, "path") ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    $"axon-shot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
                string fullPath = Path.GetFullPath(path);
                if (_writeRoots.Count > 0 && !_writeRoots.Any(root =>
                        fullPath.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)))
                    return Task.FromResult(ToolResult.Error(toolUseId,
                        $"'{fullPath}' is outside the allowed write folders."));
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                image.Save(fullPath, System.Drawing.Imaging.ImageFormat.Png);
                return Task.FromResult(ToolResult.Ok(toolUseId, $"Screenshot saved to {fullPath}."));
            }
            finally
            {
                if (!ReferenceEquals(image, full)) image.Dispose();
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"Screenshot failed: {ex.Message}"));
        }
    }
}

/// <summary>"capture_note" — frictionless thought capture into ONE well-known, ever-growing markdown file.</summary>
public sealed class CaptureNoteTool : ITool
{
    public const string ToolName = "capture_note";

    /// <summary>The canonical notes inbox — append-only, human-owned, readable by any editor.</summary>
    public static string NotesPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Axon Notes.md");

    public CaptureNoteTool(IReadOnlyList<string> writeRoots)
    {
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Jot a quick note into the user's single notes file (Documents\\Axon Notes.md — append-only, " +
                "timestamped). Use for \"note this down\", \"jot that\", \"remember to …\" when it's a NOTE, " +
                "not a durable personal fact (facts → remember_fact) and not a timed alarm (those → set_reminder). " +
                "To READ notes back: read the file and show it as a board.",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "text":{"type":"string","description":"The note, as the user said it (lightly tidied)."},
                  "tag":{"type":"string","description":"Optional one-word tag, e.g. idea, todo, axon."}
                },"required":["text"]}
                """).RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            Scope: new CapabilityScope(false, false, Array.Empty<string>(),
                writeRoots ?? Array.Empty<string>(), Array.Empty<string>(), false));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? text = SysJson.Str(input, "text");
        if (string.IsNullOrWhiteSpace(text))
            return Task.FromResult(ToolResult.Error(toolUseId, "capture_note needs 'text'."));
        string? tag = SysJson.Str(input, "tag");
        try
        {
            string line = $"- {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} — {text.Trim()}" +
                          (string.IsNullOrWhiteSpace(tag) ? "" : $" #{tag!.Trim().TrimStart('#')}") + Environment.NewLine;
            File.AppendAllText(NotesPath, line); // append-only: nothing is ever overwritten
            return Task.FromResult(ToolResult.Ok(toolUseId, $"Noted (in {NotesPath})."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"Couldn't write the note: {ex.Message}"));
        }
    }
}

/// <summary>"power_state" — lock (no-confirm) or sleep (confirms: unsaved work) the machine.</summary>
public sealed class PowerStateTool : ITool, IConditionalConfirmation
{
    public const string ToolName = "power_state";

    public PowerStateTool()
    {
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Lock the workstation or put it to sleep. Use for \"lock my computer\" (instant, harmless) and " +
                "\"put it to sleep / go to sleep\" (asks first — unsaved work).",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "action":{"type":"string","enum":["lock","sleep"]}
                },"required":["action"]}
                """).RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            Scope: new CapabilityScope(false, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false));
    }

    public ToolDescriptor Descriptor { get; }

    /// <summary>Lock flows freely; sleep gates (it interrupts everything and can drop unsaved state).</summary>
    public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default) =>
        Task.FromResult(!string.Equals(SysJson.Str(input, "action"), "lock", StringComparison.OrdinalIgnoreCase));

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        switch (SysJson.Str(input, "action")?.ToLowerInvariant())
        {
            case "lock":
                return Task.FromResult(SystemControlNative.LockWorkStation()
                    ? ToolResult.Ok(toolUseId, "Locked.")
                    : ToolResult.Error(toolUseId, "Windows refused the lock request."));
            case "sleep":
                // Fire on a worker: SetSuspendState blocks until wake.
                _ = Task.Run(() => SystemControlNative.SetSuspendState(false, false, false), CancellationToken.None);
                return Task.FromResult(ToolResult.Ok(toolUseId, "Going to sleep."));
            default:
                return Task.FromResult(ToolResult.Error(toolUseId, "power_state needs action: lock|sleep."));
        }
    }
}

/// <summary>"empty_recycle_bin" — confirms, then empties; reports the space freed.</summary>
public sealed class EmptyRecycleBinTool : ITool
{
    public const string ToolName = "empty_recycle_bin";

    public EmptyRecycleBinTool()
    {
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Empty the Windows Recycle Bin (asks first — this is the PERMANENT delete step). Reports how " +
                "much space it freed. Use for \"empty the recycle bin\", \"free up that space\".",
            InputSchema: JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            Scope: new CapabilityScope(RequiresConfirmation: true, false,
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        var info = new SystemControlNative.SHQUERYRBINFO { cbSize = Marshal.SizeOf<SystemControlNative.SHQUERYRBINFO>() };
        _ = SystemControlNative.SHQueryRecycleBinW(null, ref info);
        int hr = SystemControlNative.SHEmptyRecycleBinW(IntPtr.Zero, null,
            SystemControlNative.SHERB_NOCONFIRMATION | SystemControlNative.SHERB_NOPROGRESSUI | SystemControlNative.SHERB_NOSOUND);
        if (hr != 0 && info.i64NumItems == 0)
            return Task.FromResult(ToolResult.Ok(toolUseId, "The recycle bin was already empty."));
        return Task.FromResult(hr == 0
            ? ToolResult.Ok(toolUseId, $"Recycle bin emptied — freed {info.i64Size / (1024.0 * 1024):0.#} MB ({info.i64NumItems} item(s)).")
            : ToolResult.Error(toolUseId, $"Couldn't empty the recycle bin (hr=0x{hr:X8})."));
    }
}

/// <summary>"snap_window" — Win+arrow-style window placement by voice ("put the browser on the left half").</summary>
public sealed class SnapWindowTool : ITool
{
    public const string ToolName = "snap_window";
    private readonly Func<string, IntPtr> _resolveWindow;

    /// <param name="resolveWindow">Title-substring → HWND (IntPtr.Zero = not found); reuses the focus_window matcher.</param>
    public SnapWindowTool(Func<string, IntPtr> resolveWindow)
    {
        ArgumentNullException.ThrowIfNull(resolveWindow);
        _resolveWindow = resolveWindow;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Snap/arrange a window on its monitor: left|right|top|bottom halves, the four quarters " +
                "(top_left…), maximized, or center. 'title' matches the window title (e.g. 'chrome', 'code'). " +
                "For \"set up my layout\" requests, call this once per window. Use the ACTIVE window's title " +
                "from enumerate_windows when the user says \"this window\".",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "title":{"type":"string","description":"Window title substring to match."},
                  "position":{"type":"string","enum":["left","right","top","bottom","maximized","top_left","top_right","bottom_left","bottom_right","center"]}
                },"required":["title","position"]}
                """).RootElement.Clone(),
            Tier: ToolTier.SystemCall,
            Scope: new CapabilityScope(false, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? title = SysJson.Str(input, "title");
        string? position = SysJson.Str(input, "position");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(position))
            return Task.FromResult(ToolResult.Error(toolUseId, "snap_window needs 'title' and 'position'."));

        IntPtr hwnd = _resolveWindow(title!);
        if (hwnd == IntPtr.Zero)
            return Task.FromResult(ToolResult.Error(toolUseId, $"No window matching '{title}'."));

        // The window's CURRENT monitor's work area (taskbar excluded) is the snap canvas.
        IntPtr mon = SystemControlNative.MonitorFromWindow(hwnd, SystemControlNative.MONITOR_DEFAULTTONEAREST);
        var mi = new SystemControlNative.MONITORINFO { cbSize = Marshal.SizeOf<SystemControlNative.MONITORINFO>() };
        if (!SystemControlNative.GetMonitorInfoW(mon, ref mi))
            return Task.FromResult(ToolResult.Error(toolUseId, "Couldn't read the monitor's work area."));

        var work = new SnapRect(mi.rcWork.Left, mi.rcWork.Top,
                                mi.rcWork.Right - mi.rcWork.Left, mi.rcWork.Bottom - mi.rcWork.Top);
        SnapRect? target = SnapLogic.Compute(position, work);
        if (target is not { } rect)
            return Task.FromResult(ToolResult.Error(toolUseId, $"Unknown position '{position}'."));

        SystemControlNative.ShowWindow(hwnd, SystemControlNative.SW_RESTORE); // un-maximize so SetWindowPos applies
        bool ok = Win32.SetWindowPos(hwnd, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height,
            0x0004 | 0x0040); // SWP_NOZORDER | SWP_SHOWWINDOW
        return Task.FromResult(ok
            ? ToolResult.Ok(toolUseId, $"Snapped '{title}' to {position}.")
            : ToolResult.Error(toolUseId, "SetWindowPos failed."));
    }
}
