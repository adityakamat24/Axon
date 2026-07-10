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
/// The "Axon canvas": a frameless, dark window that renders model-generated HTML artifacts (news boards, charts,
/// tables, comparisons) in an embedded WebView2 — the surface behind the <c>show_view</c> tool. It is deliberately
/// NOT the Dynamic Island (WebView2 cannot render inside a layered/transparent window) and NOT a §12-gated surface
/// (it only DISPLAYS HTML the model already produced — no money/FS/privileged actions). One instance is reused for
/// the app's life: the ✕, Esc, or a voice <c>close_view</c> HIDES it; the next <c>show_view</c> re-navigates and
/// re-shows it. WebView2 init is async and lazy (first render). Mirrors how the island is constructed defensively
/// in App so a WebView2/runtime failure degrades to "no canvas" rather than taking the app down.
/// </summary>
public partial class CanvasWindow : Window
{
    private bool _shuttingDown;
    private bool _initFailed;

    // Click-to-ask navigation-lifecycle flag (§12): true only while OUR board (NavigateToString) is the live
    // document. Cleared the moment navigation starts toward an external http(s) page, so a hostile article the
    // user clicked into can never post messages that become turns; restored on non-web navigations (returning
    // to the board via Back, or the next render).
    private bool _boardIsShown;

    // BUG 2 FIX: true when the currently loaded page is a SPEC board (has SpecJson). Cleared on external navigation.
    // Used to select between the respec path (post a {type:"spec"} message, no navigate) and the legacy morph path.
    private bool _specBoardIsLive;

    // The board id of the currently displayed spec board (null for legacy HTML boards).
    private string? _currentBoardId;

    // Host→shell message buffer: {type:"data"}/{type:"spec"}/{type:"error"} frames posted before the JS
    // shell has booted (CoreWebView2 not yet created, or the renderer has not yet sent {type:"ready"}) are
    // queued here and flushed in order on the ready frame — otherwise PostWebMessageAsString drops them
    // (the proven "boards render blank while the log says ok" failure). See ShellMessageBuffer.
    private readonly ShellMessageBuffer _shellBuffer = new();

    /// <summary>Fired when the user taps a [data-ask] chip on OUR board — the text is the self-contained ask.</summary>
    public event Action<string>? AskRequested;

    /// <summary>
    /// Fired when a web message with envelope {type:"mcpapp"} arrives from the canvas.
    /// The raw JSON string is forwarded to <see cref="McpAppsBridge.HandleWebMessage"/> for dispatch.
    /// Raised before the board/ask routing so the bridge can consume the message first.
    /// </summary>
    public event Action<string>? McpAppMessage;

    /// <summary>
    /// Fired when the board's JS shell posts a structured action message.
    /// The arg is (boardId, action) — boardId is the currently displayed board id.
    /// </summary>
    public event Action<string, BoardAction>? ActionRequested;

    /// <summary>
    /// Fired when the board's JS shell posts a {type:"ready"} protocol frame, signalling
    /// that the renderer has booted and is ready to receive {type:"data"} messages.
    /// The arg is the board id of the currently displayed board.
    /// Only fired when the origin gate (<see cref="BoardActionRouter.ShouldAccept"/>) passes.
    /// </summary>
    public event Action<string>? BoardReady;

    /// <summary>
    /// Supplies the saved/pinned boards for the title-strip Boards menu (assigned by App from the board store).
    /// Null/empty ⇒ the button stays hidden.
    /// </summary>
    public Func<IReadOnlyList<BoardRecord>>? BoardSource { get; set; }

    /// <summary>
    /// Fired when the user selects a board from the Boards menu.  The subscriber (App) should call
    /// <c>RecallBoard</c> which handles spec re-render and runtime registration — the canvas does NOT
    /// render directly from the stored <see cref="BoardRecord.Html"/> field.
    /// </summary>
    public event Action<BoardRecord>? BoardRecallRequested;

    private readonly AppSettings? _settings;

    public CanvasWindow(AppSettings? settings = null)
    {
        _settings = settings;
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        // Drag the frameless window by its title strip; double-click toggles maximize (standard chrome feel).
        TitleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (e.ClickCount == 2) { ToggleMaximize(); e.Handled = true; return; }
            try { DragMove(); } catch { }
        };
        // Esc hides the canvas (does not quit Axon).
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { HideCanvas(); e.Handled = true; } };

        RestoreRememberedBounds();

        // Pause refresh when hidden/minimized; resume when shown.
        IsVisibleChanged += (_, _) => PauseCurrentBoardRefresh(IsVisible && WindowState != WindowState.Minimized);
        StateChanged += (_, _) => PauseCurrentBoardRefresh(IsVisible && WindowState != WindowState.Minimized);
    }

    private void PauseCurrentBoardRefresh(bool visible)
    {
        if (_currentBoardId is not null)
            BoardRuntimeRegistry.Get(_currentBoardId)?.PauseRefresh(visible);
    }

    /// <summary>Restores the last remembered size/position (clamped to the current virtual screen).</summary>
    private void RestoreRememberedBounds()
    {
        if (CanvasBoundsLogic.Parse(_settings?.CanvasBounds) is not { } b)
            return;
        var (l, t, w, h) = CanvasBoundsLogic.Clamp(b.L, b.T, b.W, b.H,
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = l; Top = t; Width = w; Height = h;
        if (b.Max) WindowState = WindowState.Maximized;
    }

    /// <summary>Persists the current bounds so the next show opens exactly where the user left it.</summary>
    private void RememberBounds()
    {
        if (_settings is null) return;
        try
        {
            bool max = WindowState == WindowState.Maximized;
            // RestoreBounds carries the normal-state rect while maximized.
            double l = max ? RestoreBounds.Left : Left, t = max ? RestoreBounds.Top : Top;
            double w = max ? RestoreBounds.Width : Width, h = max ? RestoreBounds.Height : Height;
            string bounds = CanvasBoundsLogic.Format(l, t, w, h, max);
            if (bounds != _settings.CanvasBounds)
            {
                _settings.CanvasBounds = bounds;
                _settings.Save();
            }
        }
        catch { /* remembering is best-effort */ }
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    // ── Win11 rounded corners (no AllowsTransparency — WebView2 forbids a layered window) ──
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int pref = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { /* pre-Win11 — square corners, no harm */ }
    }

    /// <summary>
    /// Renders a payload (non-null ⇒ show the HTML; null ⇒ hide the canvas). Self-marshals to the UI thread.
    /// </summary>
    /// <param name="silent">
    /// Workstream W9: when true, the window is realized WITHOUT stealing focus or forcing itself to the front
    /// — no <c>Activate()</c>, no <c>Topmost</c> bring-to-front dance (used for a proactive render the user did
    /// not ask for). Defaults to false — today's foreground behavior — for every existing (user-invoked)
    /// caller. If the window is already visible, <paramref name="silent"/> just skips the re-activate/re-front
    /// (its current z-order/focus is left alone); if it is hidden, it is shown non-activated
    /// (<see cref="Window.ShowActivated"/> = false) so WebView2 still gets a realized hosting HWND (required —
    /// see the comment below) without pulling focus away from whatever the user is doing.
    /// </param>
    public async Task RenderAsync(ViewPayload? payload, bool silent = false)
    {
        if (!Dispatcher.CheckAccess()) { await Dispatcher.InvokeAsync(() => RenderAsync(payload, silent)); return; }

        if (payload is null)
        {
            HideCanvas();
            return;
        }
        if (_initFailed)
        {
            Logger.Error("[Canvas] render skipped — WebView2 previously failed to initialize");
            return;
        }

        string title = string.IsNullOrWhiteSpace(payload.Title) ? "Axon" : payload.Title.Trim();
        Title = title;             // taskbar entry
        TitleText.Text = "Axon";   // the native strip stays a brand wordmark — the content title renders in the shell header
        UpdateBoardsButton();      // the just-rendered board is auto-saved as "last" → the menu has content now

        // Track the board id for action routing.
        _currentBoardId = string.IsNullOrWhiteSpace(payload.Pin) ? SqliteBoardStore.LastBoard : payload.Pin;
        Logger.Log($"[Canvas] rendering '{title}' ({payload.Html?.Length ?? 0} chars)");

        // BUG 3 FIX — apply smart placement before showing. PlacementForShow returns null when the window
        // is already visible (keep current position); otherwise returns the rect to apply so voice-summoned
        // boards open centered (or at the sane last-dragged position) rather than wherever they were last left.
        bool alreadyVisible = IsVisible && WindowState != WindowState.Minimized;
        var remembered = CanvasBoundsLogic.Parse(_settings?.CanvasBounds);
        var placement = CanvasBoundsLogic.PlacementForShow(
            remembered,
            SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Top,
            SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height,
            canvasAlreadyVisible: alreadyVisible);
        if (placement is { } p && WindowState != WindowState.Maximized)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = p.L; Top = p.T; Width = p.W; Height = p.H;
        }

        // SHOW THE WINDOW FIRST — the WebView2 control needs a realized hosting HWND, and
        // EnsureCoreWebView2Async can STALL forever on a window that was never shown (the original bug:
        // show_view succeeded but no window appeared, because init below was awaited while hidden). Showing
        // first realizes the control, makes the (dark) window appear immediately, then it fills with content.
        if (!silent)
        {
            ShowActivated = true; // restore the default in case a PRIOR silent render left this false
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true; Topmost = false; // bring to front once without staying pinned
        }
        else if (!IsVisible)
        {
            // Silent/non-activating render (W9 proactive path): realize the WebView2 hosting HWND WITHOUT
            // stealing focus or bringing the window to front. If it's already visible, leave it exactly as-is
            // (no activate, no topmost flash) — a later user-invoked RenderAsync(silent:false) restores the
            // normal foreground behavior.
            ShowActivated = false;
            Show();
        }

        // Lazily initialize the WebView2 on first use, with a WRITABLE user-data folder (the default sits next to
        // the exe and can fail under protected paths). Both the SDK and the Edge runtime are present.
        bool firstInit = Web.CoreWebView2 is null;
        if (Web.CoreWebView2 is null)
        {
            try
            {
                string udf = Path.Combine(Path.GetTempPath(), "Axon.WebView2");
                Directory.CreateDirectory(udf);
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(userDataFolder: udf);
                await Web.EnsureCoreWebView2Async(env);
                // In-canvas browsing: clicking an article link navigates the WebView2 to the real page (full
                // graphics), so surface a Back button to return to the board. HistoryChanged toggles it.
                if (Web.CoreWebView2 is { } core)
                {
                    AssetServer.MapVirtualHost(core);
                    core.HistoryChanged += (_, _) => UpdateBackButton();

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
                                Logger.Log($"[Canvas:js] EXCEPTION {raw[..Math.Min(300, raw.Length)]}");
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
                                Logger.Log($"[Canvas:js] {t2.ToUpperInvariant()} {raw[..Math.Min(300, raw.Length)]}");
                            }
                            catch { }
                        };
                    }
                    catch { /* telemetry hookup failed — rendering unaffected */ }

                    // Click-to-ask bridge lifecycle (§12): the bridge is OPEN only while our board is the live
                    // document. Navigating to any external http(s) page (link click / voice-open) closes it —
                    // both the flag AND the engine-level switch — so a hostile page cannot inject turns; any
                    // non-web navigation (about:blank board restore via Back, the next NavigateToString) reopens it.
                    core.NavigationStarting += (_, e) =>
                    {
                        bool external = Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? u) &&
                                        (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
                        _boardIsShown = !external;
                        // BUG 2 FIX: external navigation leaves the spec board world; clear the live flag.
                        if (external) _specBoardIsLive = false;
                        try { core.Settings.IsWebMessageEnabled = !external; } catch { }
                    };
                    core.WebMessageReceived += (_, e) =>
                    {
                        string? src = null;
                        string? msg = null;
                        try { src = e.Source; msg = e.TryGetWebMessageAsString(); } catch { return; }

                        if (string.IsNullOrWhiteSpace(msg)) return;

                        // MCP Apps bridge pre-check: route {type:"mcpapp"} envelopes first.
                        // The bridge validates origin (about:blank / data:) internally via _boardIsShown
                        // and its own payload cap — no additional gate needed here.  When consumed,
                        // return early so the board/ask routing never sees the MCP message.
                        if (msg.Contains("\"mcpapp\"", StringComparison.Ordinal) && _boardIsShown)
                        {
                            McpAppMessage?.Invoke(msg);
                            return;
                        }

                        // Protocol-frame gate: JSON objects with "type" but no "route" are shell
                        // lifecycle frames and must NEVER reach the user-input path (§12 invariant).
                        // Chip taps are plain text and fall straight through to Kind.Ask.
                        var frameKind = BoardProtocol.Classify(msg, out string? frameType);
                        if (frameKind == BoardProtocol.Kind.Protocol)
                        {
                            if (string.Equals(frameType, "ready", StringComparison.Ordinal))
                            {
                                // Apply the same origin gate as structured actions.
                                if (BoardActionRouter.ShouldAccept(_boardIsShown, src))
                                {
                                    Logger.Log("[Canvas] board ready → hydrating sources");
                                    // Flush any data/spec/error frames that were posted before the shell was
                                    // listening — in order — so a source that completed during boot is not lost.
                                    FlushShellBuffer();
                                    string boardId = _currentBoardId ?? SqliteBoardStore.LastBoard;
                                    BoardReady?.Invoke(boardId);
                                }
                                else
                                {
                                    Logger.Log($"[Canvas] ready frame REJECTED (board={_boardIsShown}, src='{src}')");
                                }
                            }
                            else
                            {
                                Logger.Log($"[Canvas] protocol frame '{frameType}' dropped");
                            }
                            return;
                        }

                        // Try structured action message first.
                        var action = BoardActionRouter.Parse(msg);
                        if (action is not null)
                        {
                            if (!BoardActionRouter.ShouldAccept(_boardIsShown, src))
                            {
                                Logger.Log($"[Canvas] action REJECTED (board={_boardIsShown}, src='{src}')");
                                return;
                            }
                            Logger.Log($"[Canvas] action route={action.Route} board={_currentBoardId}");
                            string boardId = _currentBoardId ?? SqliteBoardStore.LastBoard;
                            ActionRequested?.Invoke(boardId, action);
                            return;
                        }

                        // Fall through: plain-text ask (chip taps).
                        if (!CanvasGate.ShouldAccept(_boardIsShown, src, msg))
                        {
                            Logger.Log($"[Canvas] web message REJECTED (board={_boardIsShown}, src='{src}')");
                            return;
                        }
                        Logger.Log($"[Canvas] ask chip tapped → \"{msg}\"");
                        AskRequested?.Invoke(msg!);
                    };
                }
                Logger.Log("[Canvas] WebView2 initialized");
            }
            catch (Exception ex)
            {
                _initFailed = true;
                // Actionable for fresh machines: the missing piece is the WebView2 runtime (preinstalled on
                // most Win11; a free Microsoft download otherwise). Voice + actions keep working regardless.
                Logger.Error("Visual boards need the Microsoft WebView2 runtime — get it free at " +
                             $"developer.microsoft.com/microsoft-edge/webview2. Voice still works. ({ex.Message})");
                return;
            }
        }

        try
        {
            string body = payload.Html ?? string.Empty;
            bool hasCanvas = body.Contains("<canvas", StringComparison.OrdinalIgnoreCase);

            // BUG 2 FIX — RESPEC PATH: when the new payload is a spec board AND the live page is already
            // our spec board, send a {type:"spec"} message instead of morphing or navigating.
            // The renderer's respec() handles full re-render with view transitions and chart re-init.
            // Morphing a spec board's ~100KB HTML document via axUpdate injects a <script type="application/json">
            // spec block into the live page, which gets re-executed as JavaScript → SyntaxError.
            if (!firstInit && _boardIsShown && _specBoardIsLive &&
                payload.SpecJson is { } specJson &&
                Web.CoreWebView2 is { } liveSpec)
            {
                // Ensure _currentBoardId is current for the new board (same bookkeeping as navigate path).
                // (_currentBoardId was already updated above at the top of RenderAsync.)
                _lastBodyHadCanvas = hasCanvas;
                try { liveSpec.Settings.IsWebMessageEnabled = true; } catch { }
                // Post spec as a JSON-encoded string; respec() now accepts both string and object.
                string specMsg = System.Text.Json.JsonSerializer.Serialize(
                    new { type = "spec", spec = specJson });
                liveSpec.PostWebMessageAsString(specMsg);
                Logger.Log("[Canvas] respec — board swapped in place");
                return;
            }

            // LEGACY MORPH path (View Transitions): when OUR non-spec board is already live, swap the shell's
            // inner content in place. Guard: if the live page is a spec board but the new payload is a legacy
            // fragment, do NOT morph between worlds — fall through to navigate.
            if (!firstInit && _boardIsShown && !_specBoardIsLive && payload.SpecJson is null &&
                Web.CoreWebView2 is { } live && (!hasCanvas || _lastBodyHadCanvas))
            {
                string inner = CanvasTemplate.BuildShellInnerSandboxed(title, body);
                await live.ExecuteScriptAsync(
                    $"axUpdate({System.Text.Json.JsonSerializer.Serialize(inner)})");
                _lastBodyHadCanvas = hasCanvas;
                Logger.Log("[Canvas] morphed — board updated in place");
                return;
            }

            // Full navigate. SPEC boards are COMPLETE documents (BuildSpec: head carries the ECharts
            // script + design CSS) and must navigate AS-IS — wrapping them in CanvasTemplate.Build
            // ran them through ExtractBody, which DISCARDED the head: the renderer still booted (its
            // scripts live in the body) but window.echarts never existed in-app, so every chart
            // hydrated as an empty panel with zero errors. Brave smoke loads the raw docs and never
            // saw it. Legacy FRAGMENTS keep the wrap (that is what Build is for).
            _boardIsShown = true;
            // Track whether the newly navigated page is a spec board.
            _specBoardIsLive = payload.SpecJson is not null;
            _lastBodyHadCanvas = hasCanvas;
            try { if (Web.CoreWebView2 is { } c2) c2.Settings.IsWebMessageEnabled = true; } catch { }
            // A fresh document means a fresh shell that must re-signal readiness: re-arm the buffer so
            // frames posted during the new board's boot are queued (not fired at the old/booting document).
            _shellBuffer.RearmForNavigation();
            Web.NavigateToString(NavigationDocumentFor(body, title, payload.SpecJson is not null));
            InitSkeleton.Visibility = Visibility.Collapsed; // the engine is live — the ghost cards retire for good
            Logger.Log("[Canvas] navigated — artifact displayed");
        }
        catch (Exception ex)
        {
            Logger.Error($"[Canvas] navigate failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The document a navigate actually loads. PURE — regression-pinned by tests: spec boards are
    /// complete BuildSpec documents and pass through UNTOUCHED (wrapping them in
    /// <see cref="CanvasTemplate.Build"/> ran ExtractBody, which discarded the head and with it the
    /// ECharts script tag — every in-app chart hydrated empty while the Brave gate stayed green).
    /// Legacy fragments get the classic design-system wrap.
    /// </summary>
    internal static string NavigationDocumentFor(string body, string title, bool isSpecDocument) =>
        isSpecDocument ? body : CanvasTemplate.Build(title, body);

    // Whether the CURRENT page's body carried a <canvas> (⇒ Chart.js is loaded in its head) — gates the morph
    // path: a chart board can only morph onto a page that already has the library.
    private bool _lastBodyHadCanvas;

    private void OnClose(object sender, RoutedEventArgs e) => HideCanvas();

    /// <summary>Back: returns from an opened article to the board (in-canvas browsing history).</summary>
    private void OnBack(object sender, RoutedEventArgs e) => GoBackInHistory();

    /// <summary>
    /// Boards menu: lists the saved boards (newest first); clicking one fires
    /// <see cref="BoardRecallRequested"/> so App's <c>RecallBoard</c> path handles spec re-render
    /// and runtime registration.  The canvas never renders directly from stored Html here.
    /// </summary>
    private void OnBoards(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<BoardRecord> boards;
        try { boards = BoardSource?.Invoke() ?? Array.Empty<BoardRecord>(); }
        catch { boards = Array.Empty<BoardRecord>(); }
        if (boards.Count == 0) return;

        var menu = new System.Windows.Controls.ContextMenu();
        foreach (BoardRecord b in boards)
        {
            string label = b.Name == "last" ? $"Most recent — {b.Title}" : $"{b.Name} — {b.Title}";
            var item = new System.Windows.Controls.MenuItem { Header = label };
            BoardRecord captured = b;
            item.Click += (_, _) => BoardRecallRequested?.Invoke(captured);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = BoardsButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>Shows the Boards button whenever at least one board is saved (cheap local read).</summary>
    private void UpdateBoardsButton()
    {
        bool any = false;
        try { any = (BoardSource?.Invoke()?.Count ?? 0) > 0; } catch { }
        BoardsButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Voice control (the control_view tool): open a URL in the view / back / scroll ─────────────────────

    /// <summary>
    /// Posts a JSON string to the board's JS shell (e.g. {type:"data",...} from a BoardRuntime refresh).
    /// No-op when the WebView2 is not initialized or the board is not showing.
    /// </summary>
    public void PostMessage(string json)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => PostMessage(json)); return; }
        // Queue-don't-drop: when the shell has not yet signalled readiness, buffer the frame instead of
        // firing it at a null/booting CoreWebView2 where it would vanish. Flushed in order on the ready frame.
        string? toSend = _shellBuffer.Offer(json);
        if (toSend is null) return;
        try { Web.CoreWebView2?.PostWebMessageAsString(toSend); }
        catch (Exception ex) { Logger.Log($"[Canvas] post message failed: {ex.Message}"); }
    }

    /// <summary>Posts the frames buffered before the shell was ready, in FIFO order. Called on the ready frame.</summary>
    private void FlushShellBuffer()
    {
        var pending = _shellBuffer.MarkReadyAndDrain();
        if (pending.Count == 0) return;
        foreach (string m in pending)
        {
            try { Web.CoreWebView2?.PostWebMessageAsString(m); }
            catch (Exception ex) { Logger.Log($"[Canvas] buffered post failed: {ex.Message}"); }
        }
        Logger.Log($"[Canvas] flushed {pending.Count} buffered shell message(s) on ready");
    }

    /// <summary>Navigates the view to an http(s) URL (voice: "open the third one"). Re-validates the scheme.</summary>
    public void NavigateTo(string url)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => NavigateTo(url)); return; }
        if (Web.CoreWebView2 is not { } core)
        {
            Logger.Log("[Canvas] control_view open ignored — no view is initialized");
            return;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            Logger.Log($"[Canvas] control_view open rejected — not an http(s) URL: {url}");
            return;
        }
        if (!IsVisible) Show();
        Activate();
        try { core.Navigate(uri.ToString()); Logger.Log($"[Canvas] voice-open → {uri}"); }
        catch (Exception ex) { Logger.Error($"[Canvas] navigate failed: {ex.Message}"); }
    }

    /// <summary>Returns from an opened page to the board (voice: "go back"). No-op when there's no history.</summary>
    public void GoBackInHistory()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(GoBackInHistory); return; }
        if (Web.CoreWebView2 is { CanGoBack: true } core)
            core.GoBack();
    }

    /// <summary>Scrolls the view by <paramref name="dy"/> device pixels (voice: "scroll down"/"up").</summary>
    public void ScrollBy(double dy)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => ScrollBy(dy)); return; }
        if (Web.CoreWebView2 is { } core)
            _ = core.ExecuteScriptAsync(
                $"window.scrollBy({{top: {dy.ToString(System.Globalization.CultureInfo.InvariantCulture)}, behavior: 'smooth'}});");
    }

    /// <summary>
    /// Exports the currently displayed view to a timestamped PDF in the user's Downloads folder (voice:
    /// "save this board as a PDF"). Always a NEW file — never overwrites; failures log and degrade silently.
    /// </summary>
    public void SavePdf()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(SavePdf); return; }
        if (Web.CoreWebView2 is not { } core)
        {
            Logger.Log("[Canvas] save_pdf ignored — no view is initialized");
            return;
        }

        string safe = string.Concat((Title ?? "board").Split(Path.GetInvalidFileNameChars())).Trim();
        if (safe.Length == 0) safe = "board";
        if (safe.Length > 60) safe = safe[..60];
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads",
            $"axon-{safe}-{DateTime.Now:yyyyMMdd-HHmmss}.pdf");

        _ = core.PrintToPdfAsync(path, null).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result)
                Logger.Log($"[Canvas] saved PDF: {path}");
            else
                Logger.Error($"[Canvas] save_pdf failed: {t.Exception?.GetBaseException().Message ?? "printer returned false"}");
        }, TaskScheduler.Default);
    }

    private void UpdateBackButton() =>
        BackButton.Visibility = (Web.CoreWebView2?.CanGoBack ?? false) ? Visibility.Visible : Visibility.Collapsed;

    private void HideCanvas()
    {
        RememberBounds();
        Hide();
    }

    /// <summary>Closes the window for real (app shutdown). Normal ✕/Esc only HIDE so the instance can be reused.</summary>
    public void ShutdownClose()
    {
        RememberBounds();
        _shuttingDown = true;
        try { Close(); } catch { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The user clicking ✕ (or the OS close) should HIDE, not destroy — keep the single instance alive to reuse.
        if (!_shuttingDown)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        try { Web?.Dispose(); } catch { }
        base.OnClosing(e);
    }
}
