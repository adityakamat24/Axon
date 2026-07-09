using System.Runtime.InteropServices;
using System.Windows.Interop;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// Thin seam over the Win32 clipboard-change notification so <see cref="ClipboardHistoryService"/> is
/// testable with a fake — no real clipboard/window needed in tests.
/// </summary>
public interface IClipboardListener : IDisposable
{
    /// <summary>Raised once per clipboard content change.</summary>
    event Action? ClipboardChanged;
    void Start();
    void Stop();
}

/// <summary>
/// Real Win32 clipboard-change listener. Creates a hidden MESSAGE-ONLY window (parented to HWND_MESSAGE —
/// never shown, no taskbar/z-order/visible presence) purely to receive <c>WM_CLIPBOARDUPDATE</c> via
/// <c>AddClipboardFormatListener</c>. Deliberately self-contained: it does not attach to MainWindow,
/// IslandWindow, or any other visible window, so adding clipboard history required no changes to them.
/// Must be constructed/started on the WPF UI (STA, message-pump) thread — the same thread that later runs
/// <c>Application.Run</c>'s message loop, which is what actually delivers the notification.
/// </summary>
public sealed class Win32ClipboardListener : IClipboardListener
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private static readonly IntPtr HwndMessage = new(-3);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private HwndSource? _source;
    private bool _listening;

    public event Action? ClipboardChanged;

    public void Start()
    {
        if (_source is not null) return; // already started

        var parameters = new HwndSourceParameters("AxonClipboardHistoryListener")
        {
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = HwndMessage,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        _listening = AddClipboardFormatListener(_source.Handle);
        if (!_listening)
            Logger.Log($"[ClipboardHistory] AddClipboardFormatListener failed (error {Marshal.GetLastWin32Error()}) — clipboard history disabled this session");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            handled = true;
            ClipboardChanged?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Stop()
    {
        if (_source is null) return;
        if (_listening) RemoveClipboardFormatListener(_source.Handle);
        _listening = false;
        _source.RemoveHook(WndProc);
        _source.Dispose();
        _source = null;
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Orchestrates local, bounded, private clipboard-TEXT history (workstream C2b): listens for clipboard
/// changes via <see cref="IClipboardListener"/>, decides whether to capture, and persists through <see
/// cref="ClipboardHistoryStore"/> (which owns retention/count pruning + consecutive-capture dedupe). Two
/// independent skip guards run before anything is read, PRIMARY first: (1) <see
/// cref="Axon.Actions.ClipboardText.IsSensitive"/> — the OS-level clipboard-format opt-out a password
/// manager sets on the item ITSELF, which is what catches BROWSER-EXTENSION managers (Bitwarden/1Password/
/// LastPass), whose foreground process is just chrome.exe/msedge.exe; (2) <see cref="ShouldSkipProcess"/>, a
/// PURE function reusing <see cref="ScreenContext"/>'s single-sourced NATIVE-app denylist, kept as
/// defense-in-depth for native password-manager apps that don't set the formats. Cheap by construction:
/// event-driven, no polling; the ENTIRE capture body (sensitivity probe, foreground lookup, clipboard read,
/// store write) runs on the thread pool — the WM_CLIPBOARDUPDATE handler itself only checks the enabled flag,
/// so the UI thread never blocks on a contended clipboard or SQLite.
///
/// <para>Never logs clipboard CONTENT — only lengths/counts (see <see cref="OnClipboardChanged"/>).</para>
/// </summary>
public sealed class ClipboardHistoryService : IDisposable
{
    private readonly IClipboardListener _listener;
    private readonly ClipboardHistoryStore _store;
    private readonly Func<bool> _isEnabled;
    private readonly Func<int> _retentionDays;
    private readonly Func<string> _readClipboardText;
    private readonly Func<string?> _getForegroundProcess;
    private readonly Func<bool> _isSensitiveClipboard;
    private bool _started;

    /// <summary>
    /// Fired after each background store write attempt completes (added, error-or-null) — a TEST SEAM only
    /// (internal): the real capture path is fire-and-forget by design (a WM_CLIPBOARDUPDATE handler must
    /// never block on SQLite), so tests need a way to observe when that background write has actually
    /// finished before asserting on the store.
    /// </summary>
    internal event Action<bool, Exception?>? CaptureAttempted;

    public ClipboardHistoryService(
        IClipboardListener listener,
        ClipboardHistoryStore store,
        Func<bool> isEnabled,
        Func<int> retentionDays,
        Func<string> readClipboardText,
        Func<string?> getForegroundProcess,
        Func<bool>? isSensitiveClipboard = null)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(isEnabled);
        ArgumentNullException.ThrowIfNull(retentionDays);
        ArgumentNullException.ThrowIfNull(readClipboardText);
        ArgumentNullException.ThrowIfNull(getForegroundProcess);

        _listener = listener;
        _store = store;
        _isEnabled = isEnabled;
        _retentionDays = retentionDays;
        _readClipboardText = readClipboardText;
        _getForegroundProcess = getForegroundProcess;
        // Testable seam (workstream security-review fix): defaults to the real Win32/OS-format probe so
        // production wiring needs no change, while tests can inject a fake to drive "sensitive present ⇒
        // skipped" without a real clipboard.
        _isSensitiveClipboard = isSensitiveClipboard ?? Axon.Actions.ClipboardText.IsSensitive;

        _listener.ClipboardChanged += OnClipboardChanged;
    }

    /// <summary>Starts the underlying listener. Safe to call once; a second call is a no-op.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _listener.Start();
    }

    /// <summary>Stops the underlying listener (the toggle going OFF honors it immediately).</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _listener.Stop();
    }

    /// <summary>
    /// PURE decision: true when a capture from <paramref name="process"/> must be SKIPPED. Reuses
    /// <see cref="ScreenContext"/>'s single-sourced NATIVE password-manager-app denylist instead of keeping a
    /// second copy that could drift from it. SECONDARY guard only — it cannot see a browser-extension password
    /// manager (foreground process is just chrome.exe/msedge.exe); <see cref="_isSensitiveClipboard"/> is the
    /// PRIMARY guard for those.
    /// </summary>
    internal static bool ShouldSkipProcess(string? process) => ScreenContext.IsDenylisted(process);

    // Serializes background captures so the store's consecutive-dedupe sees updates in arrival order even
    // when two clipboard changes land back-to-back.
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    private void OnClipboardChanged()
    {
        if (!_isEnabled()) return;

        // REVIEW FIX (W1+W2 panel): nothing heavier than the enabled check may run synchronously here.
        // This handler executes on the thread that owns the listener's HwndSource message loop — the WPF
        // UI thread — and both the foreground-process lookup and the clipboard read (an STA thread Join
        // with WinForms' internal CLIPBRD_E_CANT_OPEN retries) can block for SECONDS when the clipboard
        // is contended, freezing the island on every system-wide copy. The whole capture body runs on
        // the pool instead.
        _ = Task.Run(CaptureOnceAsync);
    }

    private async Task CaptureOnceAsync()
    {
        await _captureGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // PRIMARY guard, checked first and before anything else touches the clipboard: the OS-level
            // sensitive-content opt-out a clipboard owner (any password manager, native OR browser-extension)
            // sets on the item itself. Fail closed — a probe exception must skip the capture, not proceed.
            bool sensitive;
            try { sensitive = _isSensitiveClipboard(); }
            catch (Exception ex)
            {
                Logger.Log($"[ClipboardHistory] sensitivity probe failed: {ex.GetType().Name} — skipping capture");
                return;
            }
            if (sensitive) return;

            string? proc;
            try { proc = _getForegroundProcess(); }
            catch { proc = null; }

            if (ShouldSkipProcess(proc)) return;

            string raw;
            try { raw = _readClipboardText() ?? string.Empty; }
            catch (Exception ex)
            {
                Logger.Log($"[ClipboardHistory] clipboard read failed: {ex.GetType().Name}");
                return;
            }

            string text = raw.Trim();
            if (text.Length == 0) return;

            int days;
            try { days = _retentionDays(); }
            catch { days = ClipboardHistoryStore.DefaultRetentionDays; }

            try
            {
                bool added = await _store.AddAsync(text, proc, days).ConfigureAwait(false);
                if (added) // NEVER log the content itself, only its length
                    Logger.Log($"[ClipboardHistory] captured {text.Length} char(s) from {(string.IsNullOrWhiteSpace(proc) ? "unknown" : proc)}");
                CaptureAttempted?.Invoke(added, null);
            }
            catch (Exception ex)
            {
                Logger.Log($"[ClipboardHistory] store write failed: {ex.GetType().Name}");
                CaptureAttempted?.Invoke(false, ex);
            }
        }
        finally { _captureGate.Release(); }
    }

    public void Dispose()
    {
        _listener.ClipboardChanged -= OnClipboardChanged;
        _listener.Dispose();
    }
}
