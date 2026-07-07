using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Axon.Core;
using Microsoft.Web.WebView2.Core;

namespace Axon;

/// <summary>
/// Pinned floating mini-widget. Always-on-top, frameless, glass-dark (#0E0E13), default 340×260.
/// Hosts its own WebView2 rendering <see cref="CanvasTemplateSpec.BuildSpec"/> in "widget" mode.
///
/// <para>Per-widget bounds are persisted via <see cref="AppSettings.WidgetBoundsJson"/>.
/// Closing (✕) UNPINS the widget (removes the auto-restore mark); hiding only hides it.</para>
///
/// <para>Action messages from the widget's JS shell route through the shared
/// <see cref="BoardActionRouter"/> — the same gate logic as <see cref="CanvasWindow"/>.</para>
/// </summary>
public partial class WidgetWindow : Window
{
    private bool _shuttingDown;
    private bool _initFailed;
    private bool _boardIsShown;
    private bool _visible = true;

    // Host→shell frame buffer: queues {type:"data"}/{type:"spec"}/{type:"error"} posted before the widget's
    // JS shell has signalled readiness and flushes them in order on the ready frame (same drop-guard as
    // CanvasWindow). See ShellMessageBuffer.
    private readonly ShellMessageBuffer _shellBuffer = new();

    /// <summary>The stable pin name that identifies this widget (also its board id).</summary>
    public string PinName { get; }

    /// <summary>Fired when the user's board action should be handled by the app layer.</summary>
    public event Action<string, BoardAction>? ActionRequested; // (boardId, action)

    /// <summary>
    /// Fired when the widget's JS shell posts a {type:"ready"} protocol frame, signalling
    /// that the renderer has booted and is ready to receive {type:"data"} messages.
    /// The arg is the pin name (also the board id) of this widget.
    /// Only fired when the origin gate (<see cref="BoardActionRouter.ShouldAccept"/>) passes.
    /// </summary>
    public event Action<string>? BoardReady;

    private readonly AppSettings? _settings;
    // First-open size for a NEW widget (no saved bounds). Media/news widgets open larger than the
    // 360×240 default so a live video is watchable; persisted bounds win on every later open.
    private readonly double? _preferredW;
    private readonly double? _preferredH;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    public WidgetWindow(string pinName, AppSettings? settings = null,
        double? preferredW = null, double? preferredH = null)
    {
        PinName = pinName ?? throw new ArgumentNullException(nameof(pinName));
        _settings = settings;
        _preferredW = preferredW;
        _preferredH = preferredH;
        InitializeComponent();
        Title = pinName;
        TitleText.Text = pinName;

        SourceInitialized += OnSourceInitialized;

        // Drag anywhere on the title bar to move.
        TitleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); } catch { }
        };

        // Show/hide the close button on hover (Axon design: chrome appears on hover).
        MouseEnter += (_, _) => CloseButton.Visibility = Visibility.Visible;
        MouseLeave += (_, _) => CloseButton.Visibility = Visibility.Collapsed;

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Hide(); e.Handled = true; } };

        IsVisibleChanged += (_, _) => NotifyVisibility(IsVisible && WindowState != WindowState.Minimized);
        StateChanged += (_, _) => NotifyVisibility(IsVisible && WindowState != WindowState.Minimized);

        RestoreBoundsForPin(pinName);
    }

    // ── Visibility notification for BoardRuntime refresh pause/resume ─────────────

    /// <summary>Pause/resume the runtime's refresh based on window visibility.</summary>
    private void NotifyVisibility(bool visible)
    {
        _visible = visible;
        BoardRuntimeRegistry.Get(PinName)?.PauseRefresh(visible);
    }

    // ── Win11 rounded corners ────────────────────────────────────────────────────

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int pref = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { /* pre-Win11 */ }
    }

    // ── Bounds persistence ───────────────────────────────────────────────────────

    private void RestoreBoundsForPin(string pin)
    {
        if (_settings is null) return;
        var boundsMap = WidgetBoundsLogic.Parse(_settings.WidgetBoundsJson);
        if (boundsMap.TryGetValue(pin.ToLowerInvariant(), out string? boundsStr) &&
            CanvasBoundsLogic.Parse(boundsStr) is { } b)
        {
            var (l, t, w, h) = CanvasBoundsLogic.Clamp(b.L, b.T, b.W, b.H,
                SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l; Top = t; Width = w; Height = h;
        }
        else
        {
            // BUG 3 FIX: first-time widget placement — deterministic bottom-right stack so widgets
            // never overlap and are always fully on-screen.  Stack index is derived from how many
            // existing widgets are already in the bounds map so each new pin gets its own slot.
            int stackIndex = boundsMap.Count; // pins already saved = widgets already placed
            var (l, t, w, h) = CanvasBoundsLogic.WidgetDefaultPlacement(
                SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Top,
                SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height,
                stackIndex, _preferredW ?? 360, _preferredH ?? 240);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l; Top = t; Width = w; Height = h;
        }
    }

    private void SaveBounds()
    {
        if (_settings is null) return;
        try
        {
            string boundsStr = CanvasBoundsLogic.Format(Left, Top, Width, Height, false);
            var map = WidgetBoundsLogic.Parse(_settings.WidgetBoundsJson);
            map[PinName.ToLowerInvariant()] = boundsStr;
            _settings.WidgetBoundsJson = WidgetBoundsLogic.Format(map);
            _settings.Save();
        }
        catch { /* best-effort */ }
    }

    // ── Rendering ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Renders the spec HTML into the widget's WebView2. Must be called on the UI thread or
    /// it will self-marshal.
    /// </summary>
    public async Task RenderAsync(string specTitle, string html)
    {
        if (!Dispatcher.CheckAccess()) { await Dispatcher.InvokeAsync(() => RenderAsync(specTitle, html)); return; }
        if (_initFailed) return;

        TitleText.Text = string.IsNullOrWhiteSpace(specTitle) ? PinName : specTitle.Trim();

        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        bool firstInit = Web.CoreWebView2 is null;
        if (Web.CoreWebView2 is null)
        {
            try
            {
                string udf = Path.Combine(Path.GetTempPath(), $"Axon.WebView2.Widget.{PinName}");
                Directory.CreateDirectory(udf);
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(userDataFolder: udf);
                await Web.EnsureCoreWebView2Async(env);
                if (Web.CoreWebView2 is { } core)
                {
                    AssetServer.MapVirtualHost(core);
                    core.NavigationStarting += (_, ev) =>
                    {
                        bool external = Uri.TryCreate(ev.Uri, UriKind.Absolute, out Uri? u) &&
                                        (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
                        _boardIsShown = !external;
                        try { core.Settings.IsWebMessageEnabled = !external; } catch { }
                    };
                    core.WebMessageReceived += OnWebMessageReceived;

                    // F5: in-app browser JS telemetry via DevTools protocol.
                    // Telemetry must never break rendering — entire hookup is try/catch.
                    try
                    {
                        await core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");
                        core.GetDevToolsProtocolEventReceiver("Runtime.exceptionThrown")
                            .DevToolsProtocolEventReceived += (_, ev) =>
                        {
                            try
                            {
                                string raw = ev.ParameterObjectAsJson ?? "";
                                Logger.Log($"[Widget:{PinName}:js] EXCEPTION {raw[..Math.Min(300, raw.Length)]}");
                            }
                            catch { }
                        };
                        core.GetDevToolsProtocolEventReceiver("Runtime.consoleAPICalled")
                            .DevToolsProtocolEventReceived += (_, ev) =>
                        {
                            try
                            {
                                using var jdoc = System.Text.Json.JsonDocument.Parse(ev.ParameterObjectAsJson ?? "{}");
                                var root2 = jdoc.RootElement;
                                if (!root2.TryGetProperty("type", out var t2El)) return;
                                string t2 = t2El.GetString() ?? "";
                                if (t2 != "error" && t2 != "warning") return;
                                string raw = ev.ParameterObjectAsJson ?? "";
                                Logger.Log($"[Widget:{PinName}:js] {t2.ToUpperInvariant()} {raw[..Math.Min(300, raw.Length)]}");
                            }
                            catch { }
                        };
                    }
                    catch { /* telemetry hookup failed — rendering unaffected */ }
                }
                Logger.Log($"[Widget:{PinName}] WebView2 initialized");
            }
            catch (Exception ex)
            {
                _initFailed = true;
                Logger.Error($"[Widget:{PinName}] WebView2 init failed: {ex.Message}");
                return;
            }
        }

        try
        {
            _boardIsShown = true;
            try { if (Web.CoreWebView2 is { } c) c.Settings.IsWebMessageEnabled = true; } catch { }
            // Fresh document → fresh shell that must re-signal readiness: re-arm the buffer.
            _shellBuffer.RearmForNavigation();
            Web.NavigateToString(html);
            Logger.Log($"[Widget:{PinName}] rendered");
        }
        catch (Exception ex)
        {
            Logger.Error($"[Widget:{PinName}] navigate failed: {ex.Message}");
        }
    }

    // ── Web message routing (same pattern as CanvasWindow) ───────────────────────

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? src = null;
        string? msg = null;
        try { src = e.Source; msg = e.TryGetWebMessageAsString(); } catch { return; }

        if (string.IsNullOrWhiteSpace(msg)) return;

        // Protocol-frame gate: JSON objects with "type" but no "route" are shell lifecycle frames
        // and must NEVER reach the user-input path (§12 invariant).
        var frameKind = BoardProtocol.Classify(msg, out string? frameType);
        if (frameKind == BoardProtocol.Kind.Protocol)
        {
            if (string.Equals(frameType, "ready", StringComparison.Ordinal))
            {
                if (BoardActionRouter.ShouldAccept(_boardIsShown, src))
                {
                    Logger.Log($"[Widget:{PinName}] board ready → hydrating sources");
                    // Flush frames buffered before the shell was listening, in order.
                    FlushShellBuffer();
                    BoardReady?.Invoke(PinName);
                }
                else
                {
                    Logger.Log($"[Widget:{PinName}] ready frame REJECTED (board={_boardIsShown}, src='{src}')");
                }
            }
            else
            {
                Logger.Log($"[Widget:{PinName}] protocol frame '{frameType}' dropped");
            }
            return;
        }

        // Try action message first.
        var action = BoardActionRouter.Parse(msg);
        if (action is not null)
        {
            if (!BoardActionRouter.ShouldAccept(_boardIsShown, src))
            {
                Logger.Log($"[Widget:{PinName}] action REJECTED (board={_boardIsShown}, src='{src}')");
                return;
            }
            Logger.Log($"[Widget:{PinName}] action route={action.Route}");
            ActionRequested?.Invoke(PinName, action);
            return;
        }

        // Fall through: plain-text ask (chip taps) — reuse CanvasGate.
        if (!CanvasGate.ShouldAccept(_boardIsShown, src, msg))
        {
            Logger.Log($"[Widget:{PinName}] ask REJECTED (board={_boardIsShown}, src='{src}')");
            return;
        }
        // Route as a "message" action so App-side handling is uniform.
        ActionRequested?.Invoke(PinName, new BoardAction("message", msg, src, null, null, default));
    }

    // ── Post a host-to-shell message ─────────────────────────────────────────────

    /// <summary>Posts a JSON string to the widget's JS shell (e.g. {type:"data",...}).</summary>
    public void PostMessage(string json)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => PostMessage(json)); return; }
        // Queue-don't-drop until the shell signals readiness (see ShellMessageBuffer).
        string? toSend = _shellBuffer.Offer(json);
        if (toSend is null) return;
        try { Web.CoreWebView2?.PostWebMessageAsString(toSend); }
        catch (Exception ex) { Logger.Log($"[Widget:{PinName}] post message failed: {ex.Message}"); }
    }

    /// <summary>Posts the frames buffered before the shell was ready, in FIFO order. Called on the ready frame.</summary>
    private void FlushShellBuffer()
    {
        var pending = _shellBuffer.MarkReadyAndDrain();
        if (pending.Count == 0) return;
        foreach (string m in pending)
        {
            try { Web.CoreWebView2?.PostWebMessageAsString(m); }
            catch (Exception ex) { Logger.Log($"[Widget:{PinName}] buffered post failed: {ex.Message}"); }
        }
        Logger.Log($"[Widget:{PinName}] flushed {pending.Count} buffered shell message(s) on ready");
    }

    // ── Lifecycle ────────────────────────────────────────────────────────────────

    private void OnClose(object sender, RoutedEventArgs e)
    {
        SaveBounds();
        // "Close" = unpin: tell the app to remove the auto-restore mark.
        Closed?.Invoke(this, PinName);
        _shuttingDown = true;
        try { Close(); } catch { }
    }

    /// <summary>
    /// Fired when the user closes (✕) the widget. Arg is the pin name so the app can unpin it.
    /// Using a custom event (not the base Closed) to carry the pin name.
    /// </summary>
    public new event Action<object, string>? Closed;

    /// <summary>Closes for real (app shutdown).</summary>
    public void ShutdownClose()
    {
        SaveBounds();
        _shuttingDown = true;
        try { Close(); } catch { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_shuttingDown)
        {
            e.Cancel = true;
            SaveBounds();
            Hide();
            return;
        }
        try { Web?.Dispose(); } catch { }
        base.OnClosing(e);
    }
}
