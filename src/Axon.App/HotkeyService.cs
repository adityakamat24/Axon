using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Axon.Core;

namespace Axon;

/// <summary>
/// Registers a global push-to-talk hotkey using Win32 RegisterHotKey.
/// Non-intercepting: the key event still reaches all other applications.
/// Fires PushToTalkPressed / PushToTalkReleased events.
/// </summary>
public class HotkeyService : IDisposable
{
    private const int HotkeyId = 9001;          // push-to-talk (conversation)
    private const int DictationHotkeyId = 9002; // dictate-anywhere (hold → speak → text lands at the focus)
    private const int KillSwitchHotkeyId = 9003; // computer-use abort (momentary; trips the kill switch)
    private const int CommandCenterHotkeyId = 9004; // W1: open the Command Center (momentary)

    private readonly uint _modifiers;
    private readonly uint _virtualKey;
    private readonly uint _dictModifiers;
    private readonly uint _dictVirtualKey;
    private readonly uint _killModifiers;
    private readonly uint _killVirtualKey;
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _isPressed;
    private bool _dictPressed;
    private bool _dictRegistered;
    private bool _killRegistered;
    private readonly uint _ccModifiers;
    private readonly uint _ccVirtualKey;
    private bool _ccRegistered;

    public event System.Action? PushToTalkPressed;
    public event System.Action? PushToTalkReleased;
    public event System.Action? DictationPressed;
    public event System.Action? DictationReleased;
    /// <summary>Fired on the computer-use kill-switch hotkey (key-down; momentary). Trips the abort.</summary>
    public event System.Action? KillSwitchPressed;
    /// <summary>Fired on the Command Center hotkey (momentary key-down). Opens the CC window.</summary>
    public event System.Action? CommandCenterPressed;

    public HotkeyService(uint modifiers, uint virtualKey, uint dictModifiers = 0, uint dictVirtualKey = 0,
        uint killModifiers = 0, uint killVirtualKey = 0, uint ccModifiers = 0, uint ccVirtualKey = 0)
    {
        _ccModifiers = ccModifiers == 0 ? 0 : ccModifiers | Win32.MOD_NOREPEAT;
        _ccVirtualKey = ccVirtualKey;
        _modifiers = modifiers | Win32.MOD_NOREPEAT; // suppress key-repeat while held
        _virtualKey = virtualKey;
        _dictModifiers = dictModifiers == 0 ? 0 : dictModifiers | Win32.MOD_NOREPEAT;
        _dictVirtualKey = dictVirtualKey;
        _killModifiers = killModifiers == 0 ? 0 : killModifiers | Win32.MOD_NOREPEAT;
        _killVirtualKey = killVirtualKey;
    }

    /// <summary>
    /// Must be called after the window's HWND is available (after SourceInitialized).
    /// PTT registration failure throws (it's the core interaction); the DICTATION hotkey fails soft —
    /// a conflict with another app logs + disables dictation only.
    /// </summary>
    public void Register(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.Handle;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        bool ok = Win32.RegisterHotKey(_hwnd, HotkeyId, _modifiers, _virtualKey);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"RegisterHotKey failed (error {err}). Try a different hotkey combination.");
        }

        if (_dictVirtualKey != 0)
        {
            _dictRegistered = Win32.RegisterHotKey(_hwnd, DictationHotkeyId, _dictModifiers, _dictVirtualKey);
            if (!_dictRegistered)
                Logger.Log($"[Hotkey] dictation hotkey registration failed (error {Marshal.GetLastWin32Error()}) — " +
                           "dictation disabled this session (push-to-talk unaffected)");
        }

        // Computer-use kill switch — soft (a conflict only disables the abort hotkey, not the app). Only
        // meaningful while EnableComputerUse is on; harmless to register otherwise (it trips an idle switch).
        if (_killVirtualKey != 0)
        {
            _killRegistered = Win32.RegisterHotKey(_hwnd, KillSwitchHotkeyId, _killModifiers, _killVirtualKey);
            if (!_killRegistered)
                Logger.Log($"[Hotkey] computer-use kill-switch hotkey registration failed (error {Marshal.GetLastWin32Error()}) — " +
                           "abort hotkey disabled this session (per-action confirm still gates every action)");
        }

        // W1: Command Center hotkey — soft (a conflict only disables this hotkey, not the app).
        if (_ccVirtualKey != 0)
        {
            _ccRegistered = Win32.RegisterHotKey(_hwnd, CommandCenterHotkeyId, _ccModifiers, _ccVirtualKey);
            if (!_ccRegistered)
                Logger.Log($"[Hotkey] Command Center hotkey registration failed (error {Marshal.GetLastWin32Error()}) — " +
                           "disabled this session (open it from the tray instead)");
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != Win32.WM_HOTKEY)
            return IntPtr.Zero;

        switch (wParam.ToInt32())
        {
            // WM_HOTKEY fires on key down only (MOD_NOREPEAT: once per press). Key-up is detected by a
            // lightweight GetAsyncKeyState poller that runs only while held.
            case HotkeyId when !_isPressed:
                _isPressed = true;
                PushToTalkPressed?.Invoke();
                StartKeyUpWatcher(_virtualKey, () => _isPressed, v => _isPressed = v, () => PushToTalkReleased?.Invoke());
                handled = true;
                break;
            case DictationHotkeyId when !_dictPressed:
                _dictPressed = true;
                DictationPressed?.Invoke();
                StartKeyUpWatcher(_dictVirtualKey, () => _dictPressed, v => _dictPressed = v, () => DictationReleased?.Invoke());
                handled = true;
                break;
            // Momentary: trip on key-down, no key-up watch needed (it's a panic press, not a hold).
            case KillSwitchHotkeyId:
                KillSwitchPressed?.Invoke();
                handled = true;
                break;
            case CommandCenterHotkeyId:
                CommandCenterPressed?.Invoke();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// RegisterHotKey only fires on key-down. We poll for key-up using GetAsyncKeyState.
    /// This is lightweight (runs only while the key is held).
    /// </summary>
    private static void StartKeyUpWatcher(uint virtualKey, Func<bool> isPressed, Action<bool> setPressed, System.Action fireReleased)
    {
        Task.Run(async () =>
        {
            while (isPressed())
            {
                await Task.Delay(16); // ~60fps polling
                short state = GetAsyncKeyState((int)virtualKey);
                bool keyDown = (state & 0x8000) != 0;
                if (!keyDown)
                {
                    setPressed(false);
                    WpfApp.Current.Dispatcher.Invoke(fireReleased);
                    break;
                }
            }
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Win32.UnregisterHotKey(_hwnd, HotkeyId);
            if (_dictRegistered)
                Win32.UnregisterHotKey(_hwnd, DictationHotkeyId);
            if (_killRegistered)
                Win32.UnregisterHotKey(_hwnd, KillSwitchHotkeyId);
            if (_ccRegistered)
                Win32.UnregisterHotKey(_hwnd, CommandCenterHotkeyId);
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }
}
