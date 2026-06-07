using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Axon.Perception;

/// <summary>
/// Win32 P/Invoke surface used solely by read-only perception (AXON_PRD.md §7.2): top-level window
/// enumeration and the global memory-load query. Kept separate from <c>Axon.Core.Win32</c> so the
/// perception reads carry only the imports they need and nothing that mutates window/system state.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Win32Perception
{
    // ── Window enumeration ──────────────────────────────────────────────────────

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>
    /// Enumerates top-level windows. When <paramref name="visibleOnly"/> only visible windows with a
    /// non-empty title are included. The native callback never throws across the interop boundary: any
    /// per-window failure is swallowed and enumeration continues.
    /// </summary>
    public static IReadOnlyList<WindowEntry> EnumerateWindows(bool visibleOnly)
    {
        var windows = new List<WindowEntry>(64);

        bool Callback(IntPtr hWnd, IntPtr lParam)
        {
            try
            {
                if (visibleOnly && !IsWindowVisible(hWnd))
                    return true; // keep enumerating

                int len = GetWindowTextLengthW(hWnd);
                string title = string.Empty;
                if (len > 0)
                {
                    var sb = new StringBuilder(len + 1);
                    int copied = GetWindowTextW(hWnd, sb, sb.Capacity);
                    if (copied > 0)
                        title = sb.ToString();
                }

                if (visibleOnly && title.Length == 0)
                    return true; // skip chromeless/invisible-by-title windows when asked for visible only

                _ = GetWindowThreadProcessId(hWnd, out uint pid);
                windows.Add(new WindowEntry(hWnd.ToInt64(), title, unchecked((int)pid)));
            }
            catch (Exception)
            {
                // Never let a managed exception unwind into native EnumWindows.
            }
            return true;
        }

        EnumWindows(Callback, IntPtr.Zero);
        return windows;
    }

    // ── Global memory status ────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;

        public static MEMORYSTATUSEX Create() =>
            new() { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
