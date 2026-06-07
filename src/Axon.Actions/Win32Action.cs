using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Axon.Actions;

/// <summary>
/// Win32 P/Invoke surface used solely by Tier-3 system <em>actions</em> (AXON_PRD.md §8 tier 3):
/// window-state control (focus/minimize/maximize/close) and, as a fallback when the managed
/// <c>Microsoft.VisualBasic.FileIO.FileSystem</c> recycle-bin API is unavailable, the shell
/// <c>SHFileOperation</c> delete-to-recycle-bin path.
///
/// <para>Kept separate from <c>Axon.Perception.Win32Perception</c> (pure reads) so the action plane's
/// state-mutating imports never leak into the read-only perception surface.</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Win32Action
{
    // ── Window state control (user32) ───────────────────────────────────────────

    // ShowWindow nCmdShow constants (winuser.h).
    public const int SW_MAXIMIZE = 3;
    public const int SW_MINIMIZE = 6;
    public const int SW_RESTORE = 9;

    // WM_CLOSE: a graceful "please close" message (winuser.h), not a forced kill.
    public const uint WM_CLOSE = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    /// <summary>Brings the window to the foreground. Throws when the handle is not a live window.</summary>
    public static void FocusWindow(IntPtr hWnd)
    {
        EnsureWindow(hWnd);
        // SetForegroundWindow can legitimately return false (foreground-lock timeout) even when the
        // window is valid; we restore-then-foreground to give it the best chance, but do not treat a
        // false return as fatal — the handle was already validated as a real window.
        ShowWindow(hWnd, SW_RESTORE);
        SetForegroundWindow(hWnd);
    }

    /// <summary>
    /// Best-effort foreground bring-up that NEVER throws — used by <c>launch_app</c> when the requested app
    /// is already running and we want to surface its existing window instead of starting a second copy.
    /// Returns true only if the handle was a live window we asked to restore+foreground; a zero/dead handle
    /// or any P/Invoke failure returns false rather than throwing.
    /// </summary>
    public static bool TryFocusWindow(IntPtr hWnd)
    {
        try
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
                return false;
            ShowWindow(hWnd, SW_RESTORE);
            SetForegroundWindow(hWnd);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Minimizes the window. Throws when the handle is not a live window.</summary>
    public static void MinimizeWindow(IntPtr hWnd)
    {
        EnsureWindow(hWnd);
        if (!ShowWindow(hWnd, SW_MINIMIZE))
        {
            // ShowWindow returns the PREVIOUS visibility state, so a false return is not an error by
            // itself. We only validated the handle above; nothing more to assert here.
        }
    }

    /// <summary>Maximizes the window. Throws when the handle is not a live window.</summary>
    public static void MaximizeWindow(IntPtr hWnd)
    {
        EnsureWindow(hWnd);
        ShowWindow(hWnd, SW_MAXIMIZE);
    }

    /// <summary>
    /// Asks the window to close by posting WM_CLOSE (the same path the title-bar X uses); the target app
    /// gets to run its own shutdown/save-prompt logic. Throws when the handle is not a live window.
    /// </summary>
    public static void CloseWindow(IntPtr hWnd)
    {
        EnsureWindow(hWnd);
        if (!PostMessageW(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"PostMessage(WM_CLOSE) failed for hwnd 0x{hWnd.ToInt64():X} (Win32 error {err}).");
        }
    }

    private static void EnsureWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            throw new ArgumentException($"Handle 0x{hWnd.ToInt64():X} is not a valid window.", nameof(hWnd));
    }

    // ── Delete-to-recycle-bin fallback (shell32 SHFileOperation) ─────────────────
    //
    // Used ONLY if Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile is unavailable at runtime. The
    // FOF_ALLOWUNDO flag is what routes the delete to the Recycle Bin rather than a permanent erase.

    private const ushort FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_SILENT = 0x0004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    /// <summary>
    /// Sends <paramref name="path"/> to the Recycle Bin via the shell, with no confirmation/progress UI.
    /// The double-null-terminated <c>pFrom</c> is required by the API. Throws on a non-zero result or an
    /// aborted operation.
    /// </summary>
    public static void DeleteToRecycleBin(string path)
    {
        // pFrom must be double-null terminated (a list of names, terminated by an extra NUL).
        var op = new SHFILEOPSTRUCTW
        {
            hwnd = IntPtr.Zero,
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            pTo = null,
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT),
        };

        int result = SHFileOperationW(ref op);
        if (result != 0)
            throw new IOException($"SHFileOperation delete-to-recycle-bin failed for '{path}' (code 0x{result:X}).");
        if (op.fAnyOperationsAborted)
            throw new IOException($"SHFileOperation delete-to-recycle-bin was aborted for '{path}'.");
    }
}
