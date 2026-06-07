using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Axon.Core;

namespace Axon.Actions;

/// <summary>
/// The tier-5 ACTUATION primitive (AXON_PRD.md §8 tier 5 — vision): real mouse/keyboard input synthesized
/// via Win32 <c>SendInput</c>. This is the ONLY component in Axon that moves the cursor, clicks, types, or
/// scrolls; it does NO safety gating itself (mirroring <see cref="SystemActions"/>) — the §12 gate
/// (ground → show target → confirm) runs ONE layer up in the vision act tools + the orchestrator, and these
/// methods are reached only AFTER confirmation has been approved.
///
/// <para><b>Coordinates.</b> <see cref="MoveTo"/>/<see cref="Click"/> take PHYSICAL screen pixels on the
/// Windows virtual desktop. SendInput absolute moves are expressed as a normalized 0..65535 coordinate over
/// the VIRTUAL desktop rectangle (<c>SM_XVIRTUALSCREEN</c>/<c>SM_CXVIRTUALSCREEN</c>), which is DPI-independent
/// — so a grounded <see cref="PhysicalPoint"/> maps straight through with no DPI conversion. We set
/// <c>MOUSEEVENTF_VIRTUALDESK</c> so the normalization is over the whole virtual desktop (all monitors),
/// matching the physical-pixel space the grounding client returns.</para>
///
/// <para><b>Keyboard.</b> <see cref="TypeText"/> sends each character as a <c>KEYEVENTF_UNICODE</c> scan-code
/// pair (down+up), so it is layout-independent and handles arbitrary text. <see cref="PressKey"/> parses a
/// chord like <c>"Ctrl+S"</c> into held modifiers + a final virtual key, presses them in order, and releases
/// in reverse — the standard accelerator shape.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InputInjector : IInputInjector
{
    public void MoveTo(int physX, int physY)
    {
        INPUT[] inputs = { MouseMove(physX, physY) };
        Send(inputs);
    }

    public void Click(int physX, int physY)
    {
        // One absolute move to the point, then a left button down/up at that same normalized location, so
        // the click lands EXACTLY where it was grounded/confirmed (no relative drift between move and click).
        INPUT[] inputs =
        {
            MouseMove(physX, physY),
            MouseButton(Win32Input.MOUSEEVENTF_LEFTDOWN, physX, physY),
            MouseButton(Win32Input.MOUSEEVENTF_LEFTUP, physX, physY),
        };
        Send(inputs);
    }

    public void TypeText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        // Two INPUTs per char (keydown + keyup) as a UNICODE event; wVk is 0 and the char rides in wScan.
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            inputs.Add(KeyboardUnicode(ch, keyUp: false));
            inputs.Add(KeyboardUnicode(ch, keyUp: true));
        }
        Send(inputs.ToArray());
    }

    public void PressKey(string keys)
    {
        if (string.IsNullOrWhiteSpace(keys))
            return;

        var (modifiers, mainVk) = ParseChord(keys);
        if (mainVk == 0 && modifiers.Count == 0)
            throw new ArgumentException($"Could not parse any key from '{keys}'.", nameof(keys));

        var down = new List<INPUT>(modifiers.Count + 1);
        var up = new List<INPUT>(modifiers.Count + 1);

        // Press modifiers (in order), then the main key; release in reverse so the chord nests correctly.
        foreach (ushort mod in modifiers)
            down.Add(KeyboardVk(mod, keyUp: false));
        if (mainVk != 0)
        {
            down.Add(KeyboardVk(mainVk, keyUp: false));
            up.Add(KeyboardVk(mainVk, keyUp: true));
        }
        for (int i = modifiers.Count - 1; i >= 0; i--)
            up.Add(KeyboardVk(modifiers[i], keyUp: true));

        var inputs = new List<INPUT>(down.Count + up.Count);
        inputs.AddRange(down);
        inputs.AddRange(up);
        Send(inputs.ToArray());
    }

    public void Scroll(string direction, int amount)
    {
        if (string.IsNullOrWhiteSpace(direction))
            throw new ArgumentException("Scroll direction is required.", nameof(direction));

        // Clamp notches to a sane range so a model over-ask cannot fling the page off into oblivion.
        int notches = Math.Clamp(Math.Abs(amount == 0 ? 1 : amount), 1, 20);
        int delta = notches * Win32Input.WHEEL_DELTA;

        string dir = direction.Trim().ToLowerInvariant();
        INPUT input = dir switch
        {
            "up" => MouseWheel(Win32Input.MOUSEEVENTF_WHEEL, delta),
            "down" => MouseWheel(Win32Input.MOUSEEVENTF_WHEEL, -delta),
            "right" => MouseWheel(Win32Input.MOUSEEVENTF_HWHEEL, delta),
            "left" => MouseWheel(Win32Input.MOUSEEVENTF_HWHEEL, -delta),
            _ => throw new ArgumentException(
                $"Unknown scroll direction '{direction}'. Use up, down, left, or right.", nameof(direction)),
        };
        Send(new[] { input });
    }

    // ── INPUT builders ───────────────────────────────────────────────────────────

    private static INPUT MouseMove(int physX, int physY)
    {
        var (nx, ny) = NormalizeToVirtualDesktop(physX, physY);
        return new INPUT
        {
            type = Win32Input.INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = nx,
                    dy = ny,
                    mouseData = 0,
                    dwFlags = Win32Input.MOUSEEVENTF_MOVE | Win32Input.MOUSEEVENTF_ABSOLUTE | Win32Input.MOUSEEVENTF_VIRTUALDESK,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    private static INPUT MouseButton(uint flag, int physX, int physY)
    {
        // Re-assert the absolute position on the button event so down/up land at the confirmed point even if
        // something nudged the cursor between events.
        var (nx, ny) = NormalizeToVirtualDesktop(physX, physY);
        return new INPUT
        {
            type = Win32Input.INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = nx,
                    dy = ny,
                    mouseData = 0,
                    dwFlags = flag | Win32Input.MOUSEEVENTF_ABSOLUTE | Win32Input.MOUSEEVENTF_VIRTUALDESK,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    private static INPUT MouseWheel(uint flag, int delta) =>
        new()
        {
            type = Win32Input.INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = unchecked((uint)delta),
                    dwFlags = flag,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };

    private static INPUT KeyboardUnicode(char ch, bool keyUp) =>
        new()
        {
            type = Win32Input.INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = ch,
                    dwFlags = Win32Input.KEYEVENTF_UNICODE | (keyUp ? Win32Input.KEYEVENTF_KEYUP : 0u),
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };

    private static INPUT KeyboardVk(ushort vk, bool keyUp) =>
        new()
        {
            type = Win32Input.INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = keyUp ? Win32Input.KEYEVENTF_KEYUP : 0u,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };

    /// <summary>
    /// Maps a physical-pixel point on the virtual desktop to the 0..65535 normalized absolute coordinate
    /// SendInput expects when MOUSEEVENTF_VIRTUALDESK is set. Uses the virtual-screen origin + extent so a
    /// point on any monitor (including ones left/above the primary at negative coordinates) maps correctly.
    /// </summary>
    private static (int nx, int ny) NormalizeToVirtualDesktop(int physX, int physY)
    {
        int vx = Win32Input.GetSystemMetrics(Win32Input.SM_XVIRTUALSCREEN);
        int vy = Win32Input.GetSystemMetrics(Win32Input.SM_YVIRTUALSCREEN);
        int vw = Win32Input.GetSystemMetrics(Win32Input.SM_CXVIRTUALSCREEN);
        int vh = Win32Input.GetSystemMetrics(Win32Input.SM_CYVIRTUALSCREEN);
        if (vw <= 0) vw = 1;
        if (vh <= 0) vh = 1;

        // Per the SendInput contract, the absolute coordinate is ((point - origin) * 65535 / (extent - 1)),
        // rounded. Subtracting 1 from the extent makes the far edge map to exactly 65535.
        double nx = (double)(physX - vx) * 65535.0 / Math.Max(1, vw - 1);
        double ny = (double)(physY - vy) * 65535.0 / Math.Max(1, vh - 1);
        return ((int)Math.Round(nx), (int)Math.Round(ny));
    }

    /// <summary>
    /// Parses a chord like <c>"Ctrl+S"</c> / <c>"Alt+F4"</c> / <c>"Enter"</c> into its modifier virtual-key
    /// codes and the single non-modifier "main" key. Token matching is case-insensitive; unknown tokens are
    /// ignored (the caller's ArgumentException covers a chord that yields nothing at all).
    /// </summary>
    private static (List<ushort> modifiers, ushort mainVk) ParseChord(string keys)
    {
        var modifiers = new List<ushort>();
        ushort mainVk = 0;

        foreach (string rawToken in keys.Split(new[] { '+', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = rawToken.Trim().ToLowerInvariant();
            switch (token)
            {
                case "ctrl" or "control":
                    modifiers.Add(Win32Input.VK_CONTROL);
                    break;
                case "alt":
                    modifiers.Add(Win32Input.VK_MENU);
                    break;
                case "shift":
                    modifiers.Add(Win32Input.VK_SHIFT);
                    break;
                case "win" or "windows" or "meta" or "cmd":
                    modifiers.Add(Win32Input.VK_LWIN);
                    break;
                default:
                    // The last non-modifier token wins as the main key (chords have exactly one).
                    ushort vk = MapMainKey(token);
                    if (vk != 0)
                        mainVk = vk;
                    break;
            }
        }

        return (modifiers, mainVk);
    }

    /// <summary>Maps a non-modifier token to its virtual-key code: named keys, function keys, and single chars.</summary>
    private static ushort MapMainKey(string token) => token switch
    {
        "enter" or "return" => Win32Input.VK_RETURN,
        "tab" => Win32Input.VK_TAB,
        "esc" or "escape" => Win32Input.VK_ESCAPE,
        "space" or "spacebar" => Win32Input.VK_SPACE,
        "backspace" or "back" => Win32Input.VK_BACK,
        "delete" or "del" => Win32Input.VK_DELETE,
        "home" => Win32Input.VK_HOME,
        "end" => Win32Input.VK_END,
        "pageup" or "pgup" => Win32Input.VK_PRIOR,
        "pagedown" or "pgdn" => Win32Input.VK_NEXT,
        "up" => Win32Input.VK_UP,
        "down" => Win32Input.VK_DOWN,
        "left" => Win32Input.VK_LEFT,
        "right" => Win32Input.VK_RIGHT,
        "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
        "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
        "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
        _ when token.Length == 1 => MapSingleChar(token[0]),
        _ => 0,
    };

    /// <summary>Maps a single printable character to its virtual-key code (letters/digits map to their ASCII VK).</summary>
    private static ushort MapSingleChar(char ch)
    {
        if (ch is >= 'a' and <= 'z')
            return (ushort)char.ToUpperInvariant(ch);
        if (ch is >= 'A' and <= 'Z')
            return ch;
        if (ch is >= '0' and <= '9')
            return ch;
        return 0;
    }

    /// <summary>Sends the batch via SendInput; throws if the OS reports it injected fewer events than asked.</summary>
    private static void Send(INPUT[] inputs)
    {
        if (inputs.Length == 0)
            return;
        uint sent = Win32Input.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"SendInput injected {sent} of {inputs.Length} event(s) (Win32 error {err}).");
        }
    }
}

// ── Win32 SendInput surface ────────────────────────────────────────────────────

[StructLayout(LayoutKind.Sequential)]
internal struct MOUSEINPUT
{
    public int dx;
    public int dy;
    public uint mouseData;
    public uint dwFlags;
    public uint time;
    public IntPtr dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct KEYBDINPUT
{
    public ushort wVk;
    public ushort wScan;
    public uint dwFlags;
    public uint time;
    public IntPtr dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HARDWAREINPUT
{
    public uint uMsg;
    public ushort wParamL;
    public ushort wParamH;
}

[StructLayout(LayoutKind.Explicit)]
internal struct InputUnion
{
    [FieldOffset(0)] public MOUSEINPUT mi;
    [FieldOffset(0)] public KEYBDINPUT ki;
    [FieldOffset(0)] public HARDWAREINPUT hi;
}

[StructLayout(LayoutKind.Sequential)]
internal struct INPUT
{
    public uint type;
    public InputUnion U;
}

/// <summary>
/// P/Invoke surface for tier-5 actuation (<c>SendInput</c> + virtual-screen metrics + virtual-key codes).
/// Kept in this file alongside <see cref="InputInjector"/>, separate from <c>Win32Action</c> (window/file
/// control) and <c>Axon.Perception.Win32Perception</c> (pure reads), so the input-synthesis imports live in
/// exactly one place.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Win32Input
{
    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;

    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint MOUSEEVENTF_HWHEEL = 0x01000;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;

    public const int WHEEL_DELTA = 120;

    // Virtual-screen metrics (winuser.h SM_* indices).
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    // Virtual-key codes (winuser.h VK_*).
    public const ushort VK_BACK = 0x08;
    public const ushort VK_TAB = 0x09;
    public const ushort VK_RETURN = 0x0D;
    public const ushort VK_SHIFT = 0x10;
    public const ushort VK_CONTROL = 0x11;
    public const ushort VK_MENU = 0x12; // Alt
    public const ushort VK_ESCAPE = 0x1B;
    public const ushort VK_SPACE = 0x20;
    public const ushort VK_PRIOR = 0x21; // PageUp
    public const ushort VK_NEXT = 0x22;  // PageDown
    public const ushort VK_END = 0x23;
    public const ushort VK_HOME = 0x24;
    public const ushort VK_LEFT = 0x25;
    public const ushort VK_UP = 0x26;
    public const ushort VK_RIGHT = 0x27;
    public const ushort VK_DOWN = 0x28;
    public const ushort VK_DELETE = 0x2E;
    public const ushort VK_LWIN = 0x5B;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);
}
