using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WpfRect = System.Windows.Shapes.Rectangle;
using Axon.Core;
using Axon.Perception;
using Axon.MoteLab;                  // the Mote renderer/controller (compiled into the app — see Axon.App.csproj)
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace Axon;

/// <summary>
/// The macOS-style Dynamic Island: a top-center floating pill that surfaces the agent's presence —
/// the listening waveform, live interim transcript, the re-readable spoken reply, the running action,
/// a universal now-playing card (driven by the OS media session — Spotify, a browser tab, Groove, …), and
/// the inline §12 confirmation chip (which resolves the SAME
/// <see cref="TaskCompletionSource{TResult}"/> the gate already awaits, via <see cref="ConfirmationRouter"/>).
///
/// <para><b>Notch-faithful idle.</b> At rest the pill collapses to a tiny seed and fades to nothing; every
/// mode expands FROM that seed (grow Width/Height + fade-in + a brief BackEase "pop" on big expansions) and
/// melts back to it on return to Idle. Only the inner <c>Pill</c> Border ever moves — the HWND is sized and
/// positioned ONCE (on <c>SourceInitialized</c> and on <see cref="SystemEvents.DisplaySettingsChanged"/>),
/// never per frame, so the layered surface never re-composites and the motion stays at 60fps.</para>
///
/// <para><b>Never steals focus; click-through except when interactive.</b> <c>WS_EX_NOACTIVATE</c> +
/// <c>WS_EX_LAYERED</c> are set at all times and the window never calls <see cref="UIElement.Focus"/>/
/// <c>Activate</c>; <c>WS_EX_TRANSPARENT</c> (click-through) is ON in every mode EXCEPT the two interactive
/// ones — the Confirm chip (its Deny/Approve buttons) and the EXPANDED now-playing card (its transport
/// controls + scrubbable progress) — where it is cleared so those receive the mouse. The Win32 plumbing
/// mirrors <see cref="OverlayWindow"/>; the single click-through bit is toggled through
/// <see cref="IslandLogic.ApplyClickThrough"/>.</para>
///
/// <para><b>Now-playing is hover-gated.</b> While media plays, the island shows a small COMPACT pill (album
/// art + a tiny equalizer) at rest; hovering the island (the notch band OR the pill itself) expands it to the
/// full card with controls + scrubbable progress, and the pointer leaving collapses it back to the compact
/// pill after a ~1.5s linger. The compact↔expanded toggle is driven by the cursor watch
/// (<see cref="OnHoverTick"/>), the precedence by <see cref="IslandLogic.StateToMode"/>.</para>
/// </summary>
public partial class IslandWindow : Window
{
    // ── Geometry of the host strip (fixed) and the seed/pill (animated) ──────────────────────────
    private const double StripWidthDip  = 560;
    private const double TopMarginDip   = 0;    // flush to the top edge — the island connects to the screen border (mac-style)
    private const double SeedWidth      = 44;   // collapsed seed footprint
    private const double SeedHeight     = 14;
    private const double ExpandedRadius = 22;   // corner radius when expanded (seed uses Height/2)

    // Dynamic sizing bounds (DIP): the pill MEASURES its active panel's content and clamps the width to
    // [Min, Max]; height grows with the content (wrapping reply text, the confirm buttons) but never drops
    // below MinPillHeight. This is what makes the island "adjust to the text automatically."
    private const double MinPillWidth  = 130;
    private const double MaxPillWidth  = 520;
    private const double MinPillHeight = 38;

    // The Confirm chip is capped TIGHTER than the general MaxPillWidth so it reads as a compact rounded pill
    // (mac alert), not a wide panel. Matches the chip's text MaxWidth (328) + its 16,12 padding.
    private const double ConfirmMaxWidth = 360;

    // ── Animation durations (visual spec) ────────────────────────────────────────────────────────
    // Tuned for a fluid mac-like glide: the size morph runs a touch longer than the panel cross-fade so the
    // content has settled in before the pill stops growing/shrinking (avoids a "fade then jump" feel). All
    // size morphs share a single CubicEase EaseOut (see ExpandPill) — gentler than a Quintic, which snapped.
    private static readonly Duration ExpandDur    = new(TimeSpan.FromMilliseconds(240));
    private static readonly Duration CollapseDur   = new(TimeSpan.FromMilliseconds(190));
    private static readonly Duration CrossFadeDur  = new(TimeSpan.FromMilliseconds(165));
    private static readonly Duration PopDur        = new(TimeSpan.FromMilliseconds(130));
    // A gentle springy settle on the hover expand (compact → full now-playing card). Longer + softer than the
    // appear-pop so it reads as a fluid iOS-island spring, not a snap; the collapse stays clean (no overshoot).
    private static readonly Duration SpringDur     = new(TimeSpan.FromMilliseconds(220));

    // Peak opacity of the album-colour wash behind the now-playing faces (subtle — it tints, never washes out text).
    private const double NowPlayingWashOpacity = 0.16;

    // ── Speaking watchdog: a one-shot safety net that collapses a Speaking pill that never received a
    // follow-up state event (the interruption path mutates _state directly with no StateChanged). Long enough
    // to NEVER fire during a normal spoken reply (those end via State→Idle when TTS completes); short enough to
    // eventually unstick a genuinely stuck pill. Driven by its OWN one-shot timer, not the 60fps render loop. ──
    private static readonly TimeSpan SpeakingWatchdog = TimeSpan.FromSeconds(90);

    // ── State the StateToMode fold consumes ────────────────────────────────────────────────────────
    private AppState _appState = AppState.Idle;
    private bool _hasNowPlaying;          // a now-playing card is available to show while Idle
    private bool _hovering;               // pointer is over the island (notch band OR the current pill rect)
    private IslandMode _currentMode = IslandMode.Idle;
    private bool _collapseScheduled;     // an idle melt-to-seed is queued for the next tick (skipped if a real mode takes over first)
    private bool _closing;

    // ── Turn-outcome peeks: the design sheet's DONE / ERROR beats ────────────────────────────────────
    // A finished turn (Speaking → Idle) earns a ~2s "Task complete" peek with the Mote's happy hop; a
    // surfaced failure earns a red-shudder Error peek with the message. Both are one-shot, expire on their
    // own, and lose to every real signal (confirm / active states / a pending choice).
    private static readonly TimeSpan DonePeekDuration  = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan ErrorPeekDuration = TimeSpan.FromSeconds(2.8);
    private DateTime _donePeekUntil  = DateTime.MinValue;
    private DateTime _errorPeekUntil = DateTime.MinValue;
    private DispatcherTimer? _outcomeTimer;               // one-shot: re-folds the mode when a peek expires
    private bool HasDonePeek  => DateTime.UtcNow < _donePeekUntil;
    private bool HasErrorPeek => DateTime.UtcNow < _errorPeekUntil;

    // ── Live timer/countdown card (an active reminder/timer) ────────────────────────────────────────
    private bool _hasTimer;               // a live countdown is available to show while Idle
    private bool _nowPlayingSelected;     // tap-toggle: when a timer AND now-playing are both active, true = show now-playing
    private string _timerText = "";       // the reminder text rendered on the countdown card
    private DateTime _timerDueUtc;        // when the soonest pending reminder fires (drives the countdown)
    private bool _timerRefreshing;        // re-entrancy guard for the async poll
    private readonly Func<Task<Axon.Core.ReminderRecord?>>? _timerSource; // queries the soonest pending reminder

    // ── Live "building…" card (a running delegated build) ──────────────────────────────────────────────
    private bool _hasBuild;               // a delegated build is running → show the building card while Idle
    private string _buildName = "";       // the build's name (rendered on the card)
    private DateTime _buildStartedUtc;    // when it started (drives the elapsed counter)
    private bool _buildRefreshing;        // re-entrancy guard for the async poll
    private readonly Func<Task<Axon.Execution.BuildActivity?>>? _buildSource; // queries the running build to surface

    private readonly DispatcherTimer? _activityTick; // 1s: polls the timer + build sources, ticks their counters

    // ── Options card (the present_options disambiguation primitive) ────────────────────────────────────
    private bool _hasOptions;             // a pending choice is shown → render the options card while Idle

    // ── Ambient status peek (the "welcome back" card) ───────────────────────────────────────────────────
    private bool _hasStatus;              // a transient status line is shown → render the status card while Idle
    private DispatcherTimer? _statusDismiss; // one-shot: auto-clears the status peek after a few seconds
    private static readonly TimeSpan StatusPeekDuration = TimeSpan.FromSeconds(6);

    // ── Reply teleprompter: long replies roll in sync with the voice instead of dumping + clipping ──
    private DispatcherTimer? _replyScrollTimer;
    private long _replyScrollStartTicks;   // when the roll begins (now + a lead-in to align with playback)
    private double _replyScrollDurationMs; // ≈ spoken duration, from word count

    // ── Hover-to-reveal (mac-style): a lightweight cursor watch that drives two hover-gated experiences —
    // (1) the empty-idle PEEK reveal (pointer enters the notch band while hidden-idle), and (2) the now-playing
    // COMPACT↔EXPANDED toggle (pointer over the island expands the card; leaving collapses it back to the
    // compact pill after a dwell). "Over the island" = the pointer is in the top-center notch band OR within the
    // CURRENT pill's screen rectangle (so moving down onto the controls keeps the card open). The watch runs
    // whenever a hover can change anything — hidden-idle OR media playing — and is stopped once an active
    // agent/confirm mode owns the island (no hover toggle applies there). WS_EX_NOACTIVATE is untouched (no
    // focus theft); click-through is cleared only while the expanded card / confirm chip is shown. ──
    private const double HoverBandHeight = 8;     // DIP: how far below the top edge the notch band reaches
    private const double HoverBandWidth  = 150;   // DIP: notch zone width (seed 44 + grace) — NOT the full strip, so the reveal isn't over-eager
    private static readonly TimeSpan HoverPollInterval   = TimeSpan.FromMilliseconds(80);  // cheap cursor poll (media playing)
    private static readonly TimeSpan HoverIdlePollInterval = TimeSpan.FromMilliseconds(200); // slower poll during empty idle (peek only)
    private static readonly TimeSpan HoverCollapseLinger = TimeSpan.FromMilliseconds(1500); // mac-style dwell on leave
    private readonly DispatcherTimer _hoverWatch;
    private DispatcherTimer? _hoverLinger;        // one-shot: collapses the peek / expanded card after the leave dwell
    private System.Drawing.Rectangle _islandWorkArea; // work area (physical px) of the monitor the island is placed on

    // ── Waveform (Listening) ───────────────────────────────────────────────────────────────────────
    // Centered 7-bar profile: tallest in the middle, mirrored outward.
    private static readonly double[] BarProfiles = [0.45, 0.65, 0.85, 1.0, 0.85, 0.65, 0.45];
    private WpfRect[] _waveformBars = null!;
    private float _audioLevel;
    private double _wavePhase;
    private WpfRect[] _compactEqBars = null!;             // compact-pill equalizer (mac-style music visualizer)
    private bool _musicBarsAnimating;
    private readonly DispatcherTimer _renderTimer;       // 60fps render loop — runs ONLY in Listening/NowPlaying
    private DispatcherTimer? _speakingWatchdog;          // one-shot safety net: unsticks a stuck Speaking pill

    // ── Mote mascot (leading creature; EnableMote) ──────────────────────────────────────────────────
    // The Mote leads the pill in face-worthy modes; the existing panels remain the trailing content. Rendered
    // creature-only (no waveform/dots/badges — the panels show those) via SkiaSharp on its own 60fps loop that
    // runs only while the Mote is visible. With EnableMote off, MoteHost stays Collapsed and the pill is identical
    // to the prior icon-led island.
    private const double MoteSlotWidth = 66;             // 52px creature cell + 12/2 margins (matches MoteHost in XAML)
    private const double AppBadgeSlotWidth = 26;         // the app-logo chip beside the creature, when worn
    private const double MoteMinHeight = 44;             // keep the pill tall enough to seat the creature cell
    private readonly bool _moteEnabled;
    private readonly MoteController _mote = new();
    private DispatcherTimer? _moteTimer;
    private readonly System.Diagnostics.Stopwatch _moteClock = System.Diagnostics.Stopwatch.StartNew();
    private double _moteBlinkStart = -10, _moteNextBlink = 2.0;
    // The face the Thinking slot wears: Acting while a tool runs (WritingSkill for the skill-builder tools),
    // Thinking between tools. Reset on every fresh turn.
    private MoteState _workFace = MoteState.Thinking;
    private int _badgeGen;                               // invalidates in-flight badge retries when a turn ends
    private bool _badgeResolving;                        // one resolve loop at a time

    // ── Now-playing (UNIVERSAL, via the OS System Media Transport Controls) ────────────────────────
    // The card is driven by whatever app owns the OS media session (Spotify, a YouTube/Netflix browser
    // tab, Groove, …), not by polling the Spotify Web API. The service is event-driven; we just reflect
    // each snapshot it pushes. Optional so the island still works headless / when SMTC is unavailable.
    private readonly SystemMediaService? _media;
    private NowPlayingInfo? _nowPlaying;
    private DateTime _progressAnchorUtc;                 // wall-clock anchor for gliding the progress bar
    private string? _albumArtUrl;                        // last loaded art url (skip redundant reloads)
    private byte[]? _albumArtBytes;                      // last loaded art bytes (skip redundant reloads)
    private bool _scrubbing;                             // a scrub drag is in flight (mouse captured on the progress track)
    private string? _lastElapsedLabel;                   // last m:ss written to ElapsedText — skip the per-frame re-layout when unchanged

    // ── Confirmation chip ──────────────────────────────────────────────────────────────────────────
    private readonly ConfirmationRouter _router = new();

    /// <summary>
    /// Constructs the island. <paramref name="media"/> is the OS System Media Transport Controls source that
    /// drives the now-playing card for WHATEVER app is playing (Spotify, a browser tab, Groove, …). It is
    /// optional: when null (or when SMTC is unavailable) the card simply never shows. We subscribe to its
    /// <see cref="SystemMediaService.Changed"/> event and marshal each snapshot onto the UI thread.
    /// </summary>
    public IslandWindow(
        SystemMediaService? media = null,
        Func<Task<Axon.Core.ReminderRecord?>>? timerSource = null,
        Func<Task<Axon.Execution.BuildActivity?>>? buildSource = null,
        bool enableMote = false)
    {
        _media = media;
        if (_media is not null)
            _media.Changed += OnMediaChanged;
        _timerSource = timerSource;
        _buildSource = buildSource;
        _moteEnabled = enableMote;

        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;

        _waveformBars = [WBar0, WBar1, WBar2, WBar3, WBar4, WBar5, WBar6];
        _compactEqBars = [CompactEqBar0, CompactEqBar1, CompactEqBar2, CompactEqBar3];

        // The Mote draws itself on its own 60fps loop (started only while visible — see UpdateMote).
        if (_moteEnabled)
        {
            MoteSurface.PaintSurface += OnMotePaint;
            // Background priority ON PURPOSE: the invalidate loop must never compete with the animation/render
            // pass that drives the pill's own Opacity/Width morphs (Render-priority ticks + a heavy first
            // SkiaSharp paint can starve them — the cold-launch "pill stuck at the seed" race).
            _moteTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(16) };
            _moteTimer.Tick += (_, _) => MoteSurface.InvalidateVisual();
        }

        // Clip the pill's CONTENT (PanelHost) to the pill's rounded shape (square top flush to the bezel, rounded
        // bottom) so nothing overflows the rounded corners during the morph — crisper than the rectangular
        // ClipToBounds alone. Clipping PanelHost (not the Pill) leaves the Border's own rounded background AND its
        // soft drop-shadow untouched. Tracks the live size: rebuilt each SizeChanged tick as the pill grows/shrinks.
        PanelHost.SizeChanged += (_, _) => UpdatePillClip();

        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16), // ~60 fps
        };
        _renderTimer.Tick += OnRenderTick;

        // The hover-reveal cursor watch. Low priority + a coarse ~80ms interval keep it cheap; it is started
        // only while the island is hidden-idle (UpdateHoverWatch) and stopped the instant a real mode takes over.
        _hoverWatch = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = HoverPollInterval,
        };
        _hoverWatch.Tick += OnHoverTick;

        // The router fires CurrentChanged outside its lock and possibly on a thread-pool thread; marshal it
        // onto the UI thread before touching WPF. The router auto-advances/removes on any tcs completion, so
        // the island only reflects the shown request — it keeps no per-tcs watcher of its own.
        _router.CurrentChanged = req => Dispatcher.BeginInvoke(() => OnConfirmationChanged(req));

        // Live activity poll: once a second, refresh the soonest pending reminder (the timer card) AND the running
        // delegated build (the building card) — detecting a newly-set timer / newly-started build (there is no
        // set-event) and ticking their visible counters. Ticks on the UI thread; both sources are fast in-memory /
        // local-SQLite reads so the awaits resume synchronously. Started only when at least one source is wired.
        if (_timerSource is not null || _buildSource is not null)
        {
            _activityTick = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _activityTick.Tick += (_, _) => { _ = RefreshTimerAsync(); _ = RefreshBuildAsync(); };
            _activityTick.Start();
        }
    }

    // ── Win32 layered/no-activate setup + one-time top-center placement ──────────────────────────────

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        // Layered + no-activate at ALL times; click-through ON initially (Idle is non-interactive). Unlike the
        // overlay we do NOT permanently set WS_EX_TRANSPARENT — it is toggled per mode by SetClickThrough.
        int exStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        exStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_NOACTIVATE;
        exStyle = IslandLogic.ApplyClickThrough(exStyle, clickThrough: true);
        Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, exStyle);

        Win32.SetWindowPos(
            hwnd,
            Win32.HWND_TOPMOST,
            0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

        PositionTopCenter();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        // The 60fps render loop is started on demand by UpdateRenderTimer (only in Listening/NowPlaying).
        // The hover-reveal cursor watch starts now (the island opens hidden-idle) and self-manages thereafter.
        UpdateHoverWatch();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(PositionTopCenter);

    /// <summary>
    /// Sizes the host strip and seats it top-center on the primary work area (DPI-aware). Called once at
    /// startup and again whenever the display layout changes; never per frame.
    /// </summary>
    private void PositionTopCenter()
    {
        var dpiScale = CoordinateHelper.GetDpiScale();
        Width  = StripWidthDip;

        // Place on the monitor under the cursor (not always primary) so on a multi-monitor setup the island
        // appears on the screen the user is actually using. The chosen monitor's work area is cached so the
        // hover band (OnHoverTick) is computed against the SAME monitor the island sits on.
        _islandWorkArea = ScreenUnderCursor().WorkingArea;
        var (left, top) = IslandLogic.ComputeTopCenter(_islandWorkArea, dpiScale, StripWidthDip, TopMarginDip);
        Left = left;
        Top  = top;
        Logger.Log($"[Island] placed at ({left:0},{top:0}), work area {_islandWorkArea}");
    }

    /// <summary>The monitor under the cursor right now, falling back to the primary screen if the cursor can't be read.</summary>
    private static System.Windows.Forms.Screen ScreenUnderCursor()
    {
        try
        {
            Win32.GetCursorPos(out var p);
            return System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));
        }
        catch
        {
            return System.Windows.Forms.Screen.PrimaryScreen!;
        }
    }

    // ── Click-through toggle (Win32) ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Sets or clears the click-through (<c>WS_EX_TRANSPARENT</c>) bit on the live HWND, preserving every other
    /// extended style (layered + no-activate stay set). Click-through is ON for all non-interactive modes and
    /// cleared only while the Confirm chip is shown so its buttons receive the mouse.
    /// </summary>
    private void SetClickThrough(bool clickThrough)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        int updated = IslandLogic.ApplyClickThrough(exStyle, clickThrough);
        if (updated != exStyle)
            Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, updated);
    }

    // ── 60fps render loop: waveform bars + now-playing progress glide ──────────────────────────────────

    private int _expandWatchTick;
    private void OnRenderTick(object? sender, EventArgs e)
    {
        const double dt = 0.016;

        if (_currentMode == IslandMode.Listening)
            UpdateWaveformBars(dt);

        // Self-heal watchdog for the LIVE-CAUGHT cold-launch race: ExpandPill set Visibility=Visible but its
        // Opacity/Width animations never took effect, leaving an invisible 44px seed for the whole turn. ~½s
        // into an EXPANDED render-timer mode (Listening OR now-playing — the two modes this 60fps loop runs
        // in) the pill MUST be opaque; if not, log the animation state (evidence) and re-kick the CURRENT
        // mode's expand. Harmless when healthy: it fires ONLY when the pill is already wrongly invisible
        // (Opacity < 0.05), so it can never stomp a healthy pill — it only recovers a ghost. (Listening had
        // this self-heal; now-playing now gets the same recovery instead of staying a ghost for the session.)
        if (_currentMode is IslandMode.Listening or IslandMode.NowPlaying &&
            Pill.Visibility == Visibility.Visible && Pill.Opacity < 0.05)
        {
            if (++_expandWatchTick >= 30) // ~0.5s of stuck-invisible expanded pill
            {
                Logger.Log($"[Island] EXPAND WATCHDOG: {_currentMode} pill stuck @{Pill.Opacity:0.00} " +
                           $"w={Pill.ActualWidth:0} animated={Pill.HasAnimatedProperties} — re-kicking ExpandPill");
                _expandWatchTick = 0;
                ExpandPill(_currentMode, IslandMode.Idle);
            }
        }
        else
        {
            _expandWatchTick = 0;
        }

        // Glide the scrubbable progress bar only while the EXPANDED card is shown (the compact pill has no
        // progress bar). A scrub drag pins the fill to the cursor, so skip the auto-glide during a drag.
        if (_currentMode == IslandMode.NowPlaying && !_scrubbing && _nowPlaying is { } np)
            UpdateProgressBar(np);
    }

    /// <summary>
    /// Runs the 60fps render loop ONLY in modes that consume per-frame ticks — the Listening waveform and the
    /// EXPANDED now-playing progress glide. Stopped at Idle/Thinking/Speaking/Confirm/NowPlayingCompact so the
    /// Dispatcher can go idle (those modes animate via Storyboards on the composition thread — the compact pill's
    /// equalizer included — not the render tick).
    /// </summary>
    private void UpdateRenderTimer()
    {
        bool needed = _currentMode is IslandMode.Listening or IslandMode.NowPlaying;
        if (needed && !_renderTimer.IsEnabled) _renderTimer.Start();
        else if (!needed && _renderTimer.IsEnabled) _renderTimer.Stop();
    }

    // ── Hover-to-reveal cursor watch (mac-style) ───────────────────────────────────────────────────────

    /// <summary>
    /// Runs the cheap cursor watch whenever a hover can change what the island shows: while the agent is Idle
    /// with no pending confirm — covering BOTH the empty-idle peek reveal AND the now-playing compact↔expanded
    /// toggle (the card collapses to a compact pill at rest and expands on hover, so the watch must keep running
    /// while media plays, not only while hidden-idle). The instant an active agent state or a confirm takes
    /// over (listening/thinking/speaking/confirm) the watch is stopped and any in-flight hover state cleared; it
    /// restarts the moment we settle back to Idle. This keeps the poll from ever running needlessly while still
    /// letting the now-playing card "go in" on leave.
    /// </summary>
    private void UpdateHoverWatch()
    {
        // A hover matters whenever the island is Idle and nothing is being confirmed: either it's the empty
        // notch (peek) or media is playing (compact↔expanded). An active agent state / confirm chip owns the
        // island and no hover toggle applies, so the watch sleeps there.
        bool watchable = _appState == AppState.Idle && _router.Current is null;

        if (watchable)
        {
            // Poll fast (80ms) while media plays — the now-playing card should expand promptly on hover; poll
            // slower (200ms) during empty idle where only the peek reveal matters, to cut the continuous wake.
            _hoverWatch.Interval = _hasNowPlaying ? HoverPollInterval : HoverIdlePollInterval;
            if (!_hoverWatch.IsEnabled) _hoverWatch.Start();
        }
        else
        {
            if (_hoverWatch.IsEnabled) _hoverWatch.Stop();
            // A real mode took over: drop any hover so it can't linger underneath / re-assert later.
            _hoverLinger?.Stop();
            _hovering = false;
        }
    }

    /// <summary>
    /// One cheap cursor poll: is the pointer "over the island"? That is the top-center notch band
    /// (<see cref="IslandLogic.IsInNotchBand"/>) OR, while a pill is shown, inside the CURRENT pill's screen
    /// rectangle (<see cref="IslandLogic.IsInPillRect"/>) — so sliding the pointer down from the notch onto the
    /// transport controls keeps the card expanded. On ENTER, mark hovered + apply (Idle→Peek when nothing plays,
    /// Compact→Expanded when media plays). On LEAVE start a short linger before collapsing, so a brief overshoot
    /// (or the gap between the notch and the just-grown card on the FIRST expand frame) doesn't flicker. We only
    /// read the cursor, the work area, and the pill's rendered size here.
    /// </summary>
    /// <summary>
    /// TEST SEAM: when set, replaces the REAL cursor hit-test below. The visual tests pop a real island onto
    /// the live desktop, and the owner's actual mouse wandering into the top-center notch band (exactly where
    /// the island lives) made every "the pill melted away" assertion flake. Tests pin this to () => false.
    /// Never set in production.
    /// </summary>
    internal Func<bool>? HoverProbeForTests;

    private void OnHoverTick(object? sender, EventArgs e)
    {
        bool hovered;
        if (HoverProbeForTests is { } probe)
        {
            hovered = probe();
        }
        else
        {
            Win32.GetCursorPos(out var pt);
            var dpiScale = CoordinateHelper.GetDpiScale();
            var workArea = _islandWorkArea; // the monitor the island is placed on (set by PositionTopCenter)

            bool inBand = IslandLogic.IsInNotchBand(
                pt.X, pt.Y, workArea, dpiScale, HoverBandWidth, HoverBandHeight);

            // The pill rect counts only while a pill is actually visible (collapsed seed has no interactive area).
            bool inPill = Pill.Visibility == Visibility.Visible
                && Pill.ActualWidth > 0 && Pill.ActualHeight > 0
                && IslandLogic.IsInPillRect(
                    pt.X, pt.Y, workArea, dpiScale, Pill.ActualWidth, Pill.ActualHeight, TopMarginDip);

            hovered = inBand || inPill;
        }

        if (hovered)
        {
            _hoverLinger?.Stop();              // cancel a pending collapse — the pointer is on the island
            if (!_hovering) SetHovered(true);  // ENTER: reveal peek / expand the now-playing card now
        }
        else if (_hovering)
        {
            // LEAVE: arm the collapse dwell ONCE on the falling edge. OnHoverTick polls every 80ms — far
            // shorter than the 1500ms linger — so re-calling StartHoverLinger every tick would Stop()+Start()
            // the timer perpetually and it could NEVER reach its interval, leaving the card stuck open forever.
            // Re-entering the island Stop()s the linger above, so a subsequent leave re-arms correctly.
            if (_hoverLinger is null || !_hoverLinger.IsEnabled)
                StartHoverLinger();
        }
    }

    /// <summary>Sets the hover flag and re-folds the mode (Idle→Peek, or now-playing Compact↔Expanded).</summary>
    private void SetHovered(bool hovered)
    {
        _hovering = hovered;
        ApplyMode();
    }

    /// <summary>(Re)arms the one-shot leave-linger: after the mac-style dwell, collapse the peek / expanded card.</summary>
    private void StartHoverLinger()
    {
        _hoverLinger ??= CreateHoverLinger();
        _hoverLinger.Stop();
        _hoverLinger.Start();
    }

    private DispatcherTimer CreateHoverLinger()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = HoverCollapseLinger };
        t.Tick += (_, _) =>
        {
            t.Stop(); // one-shot
            // A scrub drag in flight means the pointer is still "using" the card — don't collapse out from under it.
            if (_scrubbing) { StartHoverLinger(); return; }
            // Only collapse the hover-gated modes; if a real mode took over during the dwell, the fold shows it.
            if (_currentMode is IslandMode.Peek or IslandMode.NowPlaying)
                SetHovered(false);   // Peek→Idle, or Expanded→Compact (the card "goes in")
            else
                _hovering = false;
        };
        return t;
    }

    /// <summary>
    /// Gives the waveform bars LIVE heights the instant Listening becomes visible, without waiting for the
    /// first 60fps render tick (which can be starved while the pill morphs in from a wide reply pill — the
    /// follow-up "no bars" bug). Resets the expand watchdog and seeds the breathing wave so the bars are
    /// never caught at their flat 5px XAML default on entry. Idempotent + cheap (7 rectangle writes).
    /// </summary>
    private void PrimeWaveform()
    {
        _expandWatchTick = 0;
        // Advance to a phase with visible motion so the very first frame isn't a flat line, then paint once.
        _wavePhase = 0.9;
        UpdateWaveformBars(0.0);
    }

    private void UpdateWaveformBars(double dt)
    {
        _wavePhase += dt * 4.4; // a touch faster than before — reads as actively listening, not idling

        double normalized = Math.Max(_audioLevel - 0.008f, 0);
        double eased = Math.Pow(Math.Min(normalized * 2.85, 1.0), 0.76);

        for (int i = 0; i < _waveformBars.Length; i++)
        {
            double profile = BarProfiles[i]; // centered profile: tallest in the middle, mirrored outward
            // A FLOWING breathing wave that is clearly visible with NO audio — the per-bar phase offset makes it
            // travel across the pill so "I'm listening" is legible even during the silent follow-up window (the
            // owner's "I see the island but no waveform" bug: the old idle wave was only 0–2px, a flat line). Live
            // mic level adds reactive height on top, up to the 22px cap, so speaking still drives a punchy waveform.
            double wave     = 0.5 + 0.5 * Math.Sin(_wavePhase + i * 0.7);
            double idle     = wave * (5.0 + 7.0 * profile); // center bar swings ~0–12px, edges ~0–8px
            double reactive = eased * 13.0 * profile;
            _waveformBars[i].Height = Math.Clamp(6.0 + idle + reactive, 6.0, 22.0);
        }
    }

    private void UpdateProgressBar(NowPlayingInfo np)
    {
        if (np.DurationMs <= 0)
        {
            ProgressFill.Width = 0;
            return;
        }

        // Glide between polls: when playing, advance the snapshot's ProgressMs by the elapsed wall-clock since
        // the snapshot landed; when paused, hold. The slim track is the parent Grid's actual width.
        double effectiveMs = np.ProgressMs;
        if (np.IsPlaying)
            effectiveMs += (DateTime.UtcNow - _progressAnchorUtc).TotalMilliseconds;

        effectiveMs = Math.Clamp(effectiveMs, 0, np.DurationMs);
        double fraction = effectiveMs / np.DurationMs;
        double track = ((FrameworkElement)ProgressFill.Parent).ActualWidth;
        ProgressFill.Width = track * fraction;
        // Keep the elapsed label in step with the glide, but only re-assign (and re-lay-out) when the m:ss text
        // actually changes — it changes ~once/sec, not 60×/sec, so this avoids a per-frame text layout pass.
        string elapsed = FormatTime(effectiveMs);
        if (elapsed != _lastElapsedLabel)
        {
            ElapsedText.Text = elapsed;
            _lastElapsedLabel = elapsed;
        }
    }

    // ── Transport controls + scrubbable progress (expanded card) ─────────────────────────────────────────
    //
    // Each click awaits the matching SystemMediaService control; GSMTC then re-fires Changed with a fresh
    // snapshot, so the card refreshes itself (no optimistic local mutation needed). All are no-ops when _media
    // is null (headless / SMTC unavailable) or when the underlying session rejects the call (swallowed there).

    private async void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        if (_media is not null) await _media.PreviousAsync();
    }

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_media is not null) await _media.TogglePlayPauseAsync();
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_media is not null) await _media.NextAsync();
    }

    /// <summary>
    /// Begins a scrub: captures the mouse on the progress track (so the drag keeps reporting even past the
    /// track edges) and seeks to the clicked fraction. No-op unless the current snapshot reports
    /// <see cref="NowPlayingInfo.CanSeek"/> — a non-seekable source leaves the bar read-only.
    /// </summary>
    private void OnProgressMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_nowPlaying is not { CanSeek: true, DurationMs: > 0 }) return;

        _scrubbing = true;
        ((UIElement)sender).CaptureMouse();
        ScrubTo((FrameworkElement)sender, e.GetPosition((IInputElement)sender));
        e.Handled = true;
    }

    /// <summary>While a scrub drag is in flight, track the cursor: paint the fill + elapsed label live (the seek itself fires on release, so we don't spam GSMTC every pixel).</summary>
    private void OnProgressMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_scrubbing) return;
        PaintScrub((FrameworkElement)sender, e.GetPosition((IInputElement)sender));
    }

    /// <summary>Ends the scrub: release capture and commit the final position with a single SeekAsync.</summary>
    private async void OnProgressMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        ((UIElement)sender).ReleaseMouseCapture();
        await ScrubTo((FrameworkElement)sender, e.GetPosition((IInputElement)sender));
        e.Handled = true;
    }

    /// <summary>Computes the click fraction across the track, paints the fill/label, and seeks the session there.</summary>
    private Task ScrubTo(FrameworkElement track, System.Windows.Point pos)
    {
        double fraction = PaintScrub(track, pos);
        if (_nowPlaying is { DurationMs: > 0 } np && _media is not null)
            return _media.SeekAsync((long)(fraction * np.DurationMs));
        return Task.CompletedTask;
    }

    /// <summary>Paints the fill + elapsed label to the given track position WITHOUT seeking; returns the [0,1] fraction.</summary>
    private double PaintScrub(FrameworkElement track, System.Windows.Point pos)
    {
        // Measure against the SAME element the auto-glide uses (ProgressFill's parent track), so the scrub
        // fraction and the glide fraction can't drift even if the outer hit-strip gets padding/margin later.
        // The hit-strip and that inner track share their left edge + width, so the mouse X (relative to the
        // hit-strip `track`) maps cleanly onto it.
        double width = ((FrameworkElement)ProgressFill.Parent).ActualWidth;
        double fraction = width > 0 ? Math.Clamp(pos.X / width, 0.0, 1.0) : 0.0;
        ProgressFill.Width = width * fraction;
        if (_nowPlaying is { DurationMs: > 0 } np)
        {
            ElapsedText.Text = FormatTime(fraction * np.DurationMs);
            _lastElapsedLabel = ElapsedText.Text;
        }
        return fraction;
    }

    // ── Public API (every entry point marshals onto the UI thread) ──────────────────────────────────────

    // Newest state generation applied here. A transition arriving with an OLDER gen was superseded before
    // its deferred cross-thread render reached us and must not be applied (barge-in race guard).
    private long _lastStateGen;

    /// <summary>Reflects the raw agent <paramref name="state"/> onto the island, folding in now-playing/confirm.
    /// <paramref name="gen"/> is the monotonic transition stamp from the companion (0 = unversioned/direct call).</summary>
    public void SetState(AppState state, long gen = 0)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => SetState(state, gen)); return; }

        // Drop a SUPERSEDED transition: a barge-in cancels the prior turn, whose deferred "→ Idle" can be
        // delivered AFTER the new Listening already rendered — melting the island to a dark seed while the
        // mic is hot ("the island is dark, no blue waveform"). If a newer gen already landed, this is stale.
        if (gen != 0)
        {
            if (gen < _lastStateGen)
            {
                Logger.Log($"[Island] SetState({state}) gen={gen} superseded by {_lastStateGen} — dropped");
                return;
            }
            _lastStateGen = gen;
        }

        // Ground-truth trace: what the island RECEIVED and what was actually on screen at that instant. The
        // "no listening visual on follow-up" hunt proved reasoning about this surface from the state log alone
        // is not enough — keep the island's own view in the log.
        Logger.Log($"[Island] SetState({state}) mode={_currentMode} pill={Pill.Visibility}@{Pill.Opacity:0.00} w={Pill.ActualWidth:0}");

        // A turn that just FINISHED its spoken reply earns the design sheet's DONE beat: the Mote hops with the
        // green check beside "Task complete" for a couple of seconds before the island melts to calm. (A
        // follow-up press lands as Speaking→Listening, never →Idle, so the celebration never blocks a turn.)
        if (_appState == AppState.Speaking && state == AppState.Idle)
            StartOutcomePeek(done: true);

        _appState = state;

        // Leaving Idle for an active state retires the lingering now-playing card; RETURNING to Idle re-surfaces
        // it from the retained SMTC snapshot (so after a Listening/Thinking/Speaking turn the compact pill comes
        // straight back if media is still playing — even paused media, which fires no further SMTC events).
        _hasNowPlaying = state == AppState.Idle && _nowPlaying is not null;

        ApplyMode();
    }

    /// <summary>
    /// Surfaces a failure as the design sheet's ERROR beat: the Mote's red shudder + ! badge beside the short
    /// message, for a couple of seconds. Wired to the companion's FeedbackReceived (every surfaced failure
    /// sounds + shows); an error arriving mid-turn waits its turn (active states outrank it in the fold) and
    /// usually expires unseen — the fold only shows it from the idle slot.
    /// </summary>
    public void ShowErrorPeek(string message)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => ShowErrorPeek(message)); return; }
        if (_closing) return;

        ErrorPeekText.Text = string.IsNullOrWhiteSpace(message) ? "Something went wrong" : message.Trim();
        StartOutcomePeek(done: false);
        ApplyMode();
    }

    /// <summary>Opens the Done or Error peek window and (re)arms the shared one-shot expiry re-fold.</summary>
    private void StartOutcomePeek(bool done)
    {
        TimeSpan duration = done ? DonePeekDuration : ErrorPeekDuration;
        if (done) _donePeekUntil = DateTime.UtcNow + duration;
        else _errorPeekUntil = DateTime.UtcNow + duration;

        _outcomeTimer ??= CreateOutcomeTimer();
        _outcomeTimer.Stop();
        // Fire just past the LONGEST live window so both flags read false when the re-fold runs.
        DateTime last = _donePeekUntil > _errorPeekUntil ? _donePeekUntil : _errorPeekUntil;
        _outcomeTimer.Interval = (last - DateTime.UtcNow) + TimeSpan.FromMilliseconds(120);
        _outcomeTimer.Start();
    }

    private DispatcherTimer CreateOutcomeTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background);
        t.Tick += (_, _) =>
        {
            t.Stop(); // one-shot
            if (!_closing) ApplyMode(); // peek expired → melt to seed / fall back to the ambient cards
        };
        return t;
    }

    /// <summary>Feeds the mic level (0..1) into the Listening waveform. Cheap; called ~50/s via BeginInvoke.</summary>
    public void SetAudioLevel(float level)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetAudioLevel(level)); return; }

        _audioLevel = level;
    }

    /// <summary>Shows the live interim ASR caption beneath the waveform while Listening.</summary>
    public void SetInterimTranscript(string text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => SetInterimTranscript(text)); return; }

        bool has = !string.IsNullOrWhiteSpace(text);
        InterimText.Text = has ? text : string.Empty;
        InterimText.Visibility = has ? Visibility.Visible : Visibility.Collapsed;

        if (_currentMode == IslandMode.Listening)
            ResizePillToContent(); // the caption widens the pill; re-fit
    }

    /// <summary>Shows the final spoken reply as re-readable text (independent of TTS) and enters Speaking.</summary>
    public void ShowReply(string text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => ShowReply(text)); return; }

        // Render light markdown (**bold**, *italic*, `code`, #/bullets) as styled inlines so the reply reads as
        // clean prose instead of showing literal markers.
        ReplyText.Inlines.Clear();
        foreach (Axon.Core.MarkdownSpan span in Axon.Core.MiniMarkdown.Parse(text))
        {
            var run = new System.Windows.Documents.Run(span.Text);
            if (span.Bold) run.FontWeight = System.Windows.FontWeights.SemiBold;
            if (span.Italic) run.FontStyle = System.Windows.FontStyles.Italic;
            ReplyText.Inlines.Add(run);
        }
        _appState = AppState.Speaking;
        ApplyMode();
        StartReplyTeleprompter(text ?? "");
    }

    /// <summary>
    /// Teleprompter-rolls the height-capped reply viewer from top to bottom over roughly the spoken duration, so
    /// a long reply scrolls in sync with the voice instead of dumping a wall of text that clips at the pill's
    /// bottom. No-op when the reply fits (no overflow). The duration is estimated from word count (~2.4 wps —
    /// the TTS doesn't expose word timings); a short lead-in aligns the roll with the audio's lead silence.
    /// </summary>
    private void StartReplyTeleprompter(string text)
    {
        StopReplyTeleprompter();
        ReplyScroll.ScrollToVerticalOffset(0);

        int words = string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (words < 20) return; // short replies fit the card — nothing to roll

        _replyScrollDurationMs = Math.Max(1500, words / 2.4 * 1000.0);
        _replyScrollStartTicks = Environment.TickCount64 + 400; // align with the playback lead-in
        _replyScrollTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _replyScrollTimer.Tick += OnReplyScrollTick;
        _replyScrollTimer.Start();
    }

    private void OnReplyScrollTick(object? sender, EventArgs e)
    {
        if (_currentMode != IslandMode.Speaking) { StopReplyTeleprompter(); return; }
        double elapsed = Environment.TickCount64 - _replyScrollStartTicks;
        if (elapsed < 0) return; // still in the lead-in

        // Read the overflow LIVE (it stabilizes once the pill finishes its grow animation); harmless when 0.
        double max = ReplyScroll.ScrollableHeight;
        double p = Math.Min(elapsed / _replyScrollDurationMs, 1.0);
        double ease = p * p * (3.0 - 2.0 * p); // smoothstep
        ReplyScroll.ScrollToVerticalOffset(ease * max);
        if (p >= 1.0) StopReplyTeleprompter();
    }

    private void StopReplyTeleprompter()
    {
        if (_replyScrollTimer is null) return;
        _replyScrollTimer.Stop();
        _replyScrollTimer.Tick -= OnReplyScrollTick;
        _replyScrollTimer = null;
    }

    // ── Work ticker: one micro-checkmark PIP per completed tool step this turn (language-free progress) ──
    private const int MaxStepPips = 8;

    /// <summary>
    /// Maps a tool name to a friendly running-action narration shown in the Thinking panel (via
    /// <see cref="IslandLogic.FriendlyAction"/> — curated lines + a self-narrating fallback); resets to
    /// "Thinking" when the action ends AND pops one tiny accent ✓ pip into the row beneath, so a multi-tool turn
    /// reads as visibly accumulating work without a trail of text. The pill is re-fit after every change.
    /// When the tool targets a nameable APP (launch/close/Spotify — <see cref="IslandLogic.AppBadgeTarget"/>),
    /// that app's icon is worn as a badge on the Mote so it's obvious WHAT is being acted on.
    /// </summary>
    public void SetActionActivity(string toolName, bool started, string? argsJson = null)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => SetActionActivity(toolName, started, argsJson)); return; }

        ThinkingText.Text = started ? IslandLogic.FriendlyAction(toolName) : "Thinking";
        if (!started)
            AddStepPip();

        // The Thinking slot wears the WORK face while a tool runs — the sheet's ACTING ("taking action with
        // intent"), or WRITING SKILL ("building capability") for the skill-builder tools; Thinking between tools.
        _workFace = started ? IslandLogic.WorkFace(toolName) : MoteState.Thinking;
        if (_moteEnabled && _currentMode == IslandMode.Thinking && MoteHost.Visibility == Visibility.Visible)
            _mote.SetState(_workFace, _moteClock.Elapsed.TotalSeconds);

        // The acted-on app's logo chip (launch/close/Spotify — design sheet's "Playing lo-fi [Spotify]" rows):
        // resolve + wear it beside the Mote for the rest of the turn.
        if (_moteEnabled && IslandLogic.AppBadgeTarget(toolName, argsJson) is { } appTarget)
            ShowAppBadge(appTarget);
        if (_currentMode == IslandMode.Thinking)
            ResizePillToContent();
    }

    /// <summary>
    /// Resolves the target app's icon OFF the UI thread (registry/file/process probes) and, when found, wears
    /// it as a chip BESIDE the Mote with the island's micro pop-in (the pill re-fits to make room). A miss
    /// RETRIES a few times — a just-launched Store app (e.g. Spotify via shell:AppsFolder) only becomes a
    /// resolvable process a second or two AFTER launch_app returns. Retries die with the turn (generation
    /// token); the chip persists for the rest of the turn and is cleared by the next turn's fresh entry.
    /// </summary>
    private async void ShowAppBadge(string target)
    {
        if (_badgeResolving || AppBadge.Visibility == Visibility.Visible) return;
        _badgeResolving = true;
        int gen = _badgeGen;
        try
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0) await Task.Delay(1200);
                if (_closing || gen != _badgeGen) return; // the turn moved on — drop the stale resolve

                ImageSource? icon = await Task.Run(() => AppIconResolver.Resolve(target));
                if (_closing || gen != _badgeGen) return;
                if (icon is null) continue;               // app still spawning — try again shortly

                AppBadgeIcon.Source = icon;
                AppBadge.Visibility = Visibility.Visible;
                var pop = new DoubleAnimation(0.4, 1.0, PopDur)
                {
                    EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 },
                };
                AppBadgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                AppBadgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
                if (_currentMode is IslandMode.Thinking or IslandMode.Speaking)
                    ResizePillToContent();                // the chip widened the Mote slot — re-fit the pill
                Logger.Log($"[Island] app badge worn: {target}");
                return;
            }
        }
        finally
        {
            _badgeResolving = false;
        }
    }

    /// <summary>Retires the app badge (next turn / teardown) so a stale logo never bleeds into new work.</summary>
    private void HideAppBadge()
    {
        _badgeGen++; // kills any in-flight resolve retries
        AppBadge.Visibility = Visibility.Collapsed;
        AppBadgeIcon.Source = null;
    }

    /// <summary>
    /// Adds one completed-step pip: a small accent checkmark that pops in (BackEase scale + fade — the island's
    /// grow language at micro scale). Capped at <see cref="MaxStepPips"/>; the row itself appears with the first
    /// pip and is cleared by <see cref="StartThinking"/> on the next turn.
    /// </summary>
    private void AddStepPip()
    {
        if (StepPips.Children.Count >= MaxStepPips)
            return;

        var pip = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 0,3.2 L 2.3,5.4 L 6.4,0.6"),
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x78, 0xF0)),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 8,
            Height = 7,
            Margin = new Thickness(StepPips.Children.Count == 0 ? 0 : 7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(0.3, 0.3),
        };
        StepPips.Children.Add(pip);
        StepPips.Visibility = Visibility.Visible;

        var scale = (ScaleTransform)pip.RenderTransform;
        var pop = new DoubleAnimation(0.3, 1.0, new Duration(TimeSpan.FromMilliseconds(280)))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        pip.BeginAnimation(OpacityProperty, new DoubleAnimation(0.85, new Duration(TimeSpan.FromMilliseconds(200))));
    }

    /// <summary>Brief "I heard you" pop on the pill the moment the final transcript lands.</summary>
    public void OnTranscriptConfirmed()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(OnTranscriptConfirmed); return; }

        if (_currentMode == IslandMode.Idle) return;
        var pop = new DoubleAnimationUsingKeyFrames();
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
    }

    /// <summary>
    /// Enqueues a §12 confirmation onto the inline chip via the <see cref="ConfirmationRouter"/>. Returns
    /// <c>false</c> only when the window is closing (so the caller falls back to its modal path); otherwise it
    /// always succeeds (the router queues behind any chip already shown) and the chip is driven by
    /// <see cref="OnConfirmationChanged"/>. Click-through is cleared when this request becomes the shown one.
    /// </summary>
    public bool TryShowConfirmation(ConfirmationRequest req, TaskCompletionSource<bool> tcs)
    {
        if (_closing) return false;
        _router.Enqueue(req, tcs); // CurrentChanged drives the UI (cleared click-through + populated chip)
        return true;
    }

    // ── Mode application: fold state→mode, then morph the pill + cross-fade the panel ──────────────────────

    private void ApplyMode()
    {
        // Keep the cursor watch alive only while the island is hidden-idle (the only state a hover can reveal
        // from); this also clears any stale hover flag the moment a real mode takes over, BEFORE the fold below.
        UpdateHoverWatch();

        bool hasPendingConfirm = _router.Current is not null;
        // _hovering feeds BOTH hover signals: the empty-idle peek and the now-playing compact↔expanded split.
        IslandMode target = IslandLogic.StateToMode(
            _appState, _hasNowPlaying, hasPendingConfirm, hasHoverPeek: _hovering, isHovered: _hovering,
            hasTimer: _hasTimer, nowPlayingSelected: _nowPlayingSelected, hasBuild: _hasBuild, hasOptions: _hasOptions,
            hasStatus: _hasStatus, hasDonePeek: HasDonePeek, hasErrorPeek: HasErrorPeek);

        if (target == _currentMode)
        {
            // Same mode but its content may have changed size (reply text, interim caption, now-playing track).
            if (target != IslandMode.Idle)
                ResizePillToContent();
            return;
        }

        IslandMode previous = _currentMode;
        _currentMode = target;
        Logger.Log($"[Island] {previous} → {target} (state={_appState}, np={_hasNowPlaying}, hover={_hovering})");

        // A fresh Listening is a NEW voice turn: retire the previous turn's app badge so a stale logo never
        // rides into unrelated work. (Typed/remote turns enter Thinking directly — StartThinking covers those.)
        //
        // INVARIANT: ANY transition INTO Listening must show the live waveform variant — whether we expand
        // from the collapsed Idle seed (hotkey/wake) OR morph straight from an already-EXPANDED non-Idle mode
        // (the follow-up window enters Listening from the Done/Error peek or directly from Speaking on a
        // barge-in). The follow-up "no waveform bars" bug lived exactly on that second path. CrossFadePanels +
        // UpdateRenderTimer below already swap the panel and (re)start the 60fps loop, but the bars only get
        // their first live height on the NEXT render tick, which can be starved while the pill is mid-morph
        // from the wide reply width — so PRIME them synchronously here, guaranteeing a non-flat, animated
        // waveform the instant the Listening panel becomes visible, regardless of render-loop scheduling.
        if (target == IslandMode.Listening)
        {
            HideAppBadge();
            PrimeWaveform();
        }

        // First appearance from hidden-idle: (re)place the island on the monitor under the cursor right now, so
        // on a multi-monitor setup it shows on the screen the user is actually using (not always the primary).
        if (previous == IslandMode.Idle && target != IslandMode.Idle)
            PositionTopCenter();

        // Run the 60fps render loop only in modes that consume per-frame ticks (Listening / expanded NowPlaying).
        UpdateRenderTimer();

        // Click-through is cleared (interactive) ONLY where the pill must receive the mouse — the single source
        // of truth for that set is IslandLogic.IsInteractive: the Confirm chip's buttons, the EXPANDED
        // now-playing card's transport controls, the Speaking pill (tap-to-stop the reply), the Thinking pill
        // (tap-to-CANCEL the in-flight turn), and the Options rows. A click/tap handler only fires when the
        // window actually receives the click (click-through OFF), so every tappable mode MUST be in that set.
        // The live-activity cards (timer / compact now-playing) are ALSO tappable when a timer AND music are both
        // active, so a tap toggles between them (toggleable).
        bool toggleable = _hasTimer && _hasNowPlaying &&
            target is IslandMode.Timer or IslandMode.NowPlayingCompact;
        SetClickThrough(!IslandLogic.IsInteractive(target, toggleable));

        if (target == IslandMode.Idle)
        {
            UpdateMote(target); // hide the creature so it melts away with the pill
            ScheduleCollapse();
            return;
        }

        CrossFadePanels(target);
        // The Confirm chip morphs in GENTLY (CubicEase EaseOut, no BackEase overshoot) so it expands smoothly
        // instead of "breaking out" — the pop is reserved for the now-playing pill growing in from the seed and
        // a gentler spring for the hover expand (compact → full card). ExpandPill picks the overshoot from previous.
        ExpandPill(target, previous);

        // Mote LAST — first-ever realization of its SKElement (surface allocation + the SkiaSharp native load)
        // can stall this very dispatcher pass, and it must never race the pill's Opacity/Width animations being
        // attached above (live-caught: a cold launch's first Listening occasionally kept the pill at the
        // invisible 44px seed for the whole turn). The creature fading in a frame later is imperceptible.
        UpdateMote(target);
    }

    /// <summary>Fades exactly the target panel in and the others out (visibility toggled with opacity).</summary>
    private void CrossFadePanels(IslandMode target)
    {
        FadePanel(ListeningPanel,          target == IslandMode.Listening);
        FadePanel(ThinkingPanel,           target == IslandMode.Thinking);
        FadePanel(SpeakingPanel,           target == IslandMode.Speaking);
        FadePanel(NowPlayingCompactPanel,  target == IslandMode.NowPlayingCompact);
        FadePanel(NowPlayingPanel,         target == IslandMode.NowPlaying);
        FadePanel(TimerPanel,              target == IslandMode.Timer);
        FadePanel(BuildingPanel,           target == IslandMode.Building);
        FadePanel(OptionsPanel,            target == IslandMode.Options);
        FadePanel(StatusPanel,             target == IslandMode.Status);
        FadePanel(DonePanel,               target == IslandMode.Done);
        FadePanel(ErrorPanel,              target == IslandMode.Error);
        FadePanel(ConfirmPanel,            target == IslandMode.Confirm);
        FadePanel(PeekPanel,               target == IslandMode.Peek);

        if (target == IslandMode.Thinking)
            StartThinking();
        else
            StopThinking();

        if (target == IslandMode.Speaking)
        {
            StartSpeakerBreathing();
            StartSpeakingWatchdog();
        }
        else
        {
            StopSpeakerBreathing();
            StopSpeakingWatchdog();
            StopReplyTeleprompter();
        }

        // The equalizer bounces in BOTH now-playing faces (compact + expanded); stop it anywhere else.
        if (target is not (IslandMode.NowPlaying or IslandMode.NowPlayingCompact))
            StopMusicBars();

        // The album-colour wash shows under BOTH now-playing faces and fades out everywhere else, so it never
        // bleeds into Listening/Thinking/Speaking/Confirm; it stays lit across the compact↔expanded morph.
        double washTo = target is IslandMode.NowPlaying or IslandMode.NowPlayingCompact ? NowPlayingWashOpacity : 0.0;
        NowPlayingWash.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(washTo, CrossFadeDur));
    }

    private static void FadePanel(UIElement panel, bool show)
    {
        if (show)
        {
            panel.Visibility = Visibility.Visible;
            var fade = new DoubleAnimation(1.0, CrossFadeDur);
            panel.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        else
        {
            var fade = new DoubleAnimation(0.0, CrossFadeDur);
            fade.Completed += (_, _) =>
            {
                if (panel.Opacity == 0) panel.Visibility = Visibility.Collapsed;
            };
            panel.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }

    /// <summary>Grows the pill from <paramref name="previous"/> to <paramref name="mode"/>'s size with a fade-in, picking the right overshoot: a "pop" on the first grow from the seed, a gentler spring on the hover expand.</summary>
    private void ExpandPill(IslandMode mode, IslandMode previous)
    {
        Pill.Visibility = Visibility.Visible;
        // Square TOP corners (flush against the screen's top border) + rounded BOTTOM — the mac notch/island shape.
        Pill.CornerRadius = new CornerRadius(0, 0, ExpandedRadius, ExpandedRadius);

        var fadeIn = new DoubleAnimation(1.0, ExpandDur);
        Pill.BeginAnimation(OpacityProperty, fadeIn);

        // A single soft CubicEase EaseOut for EVERY morph (Confirm, now-playing compact↔expanded, all the
        // rest): it decelerates gently into the target size with no overshoot, which reads as smooth. The
        // scale overshoots below (BackEase) are the ONLY overshoots, reserved for grows (never collapses).
        IEasingFunction ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var (w, h) = TargetSize(mode);
        AnimatePillSize(w, h, ExpandDur, ease);

        // The first grow from the hidden seed into the compact pill gets a pronounced mac "pop"; the hover
        // expand (compact → full card) gets a gentler spring; everything else (Confirm, content resizes,
        // collapses) stays clean with no overshoot.
        bool bigPop      = previous == IslandMode.Idle && mode is IslandMode.NowPlayingCompact;
        bool springGrow  = previous == IslandMode.NowPlayingCompact && mode == IslandMode.NowPlaying;

        if (bigPop)
            PopScale(from: 0.92, dur: PopDur, amplitude: 0.25);
        else if (springGrow)
            PopScale(from: 0.975, dur: SpringDur, amplitude: 0.16); // springy but subtle — origin top-center (XAML 0.5,0)
    }

    /// <summary>A brief BackEase overshoot on the pill scale (origin top-center) — the iOS-island "pop"/spring on a grow.</summary>
    private void PopScale(double from, Duration dur, double amplitude)
    {
        var pop = new DoubleAnimation(from, 1.0, dur)
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = amplitude },
        };
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
    }

    /// <summary>Rebuilds the content clip (on PanelHost) to match the pill's current size + bottom corner radius (square top, rounded bottom).</summary>
    private void UpdatePillClip()
    {
        double w = PanelHost.ActualWidth, h = PanelHost.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            PanelHost.Clip = null;
            return;
        }
        PanelHost.Clip = BuildTopFlatBottomRoundedClip(w, h, Pill.CornerRadius.BottomRight);
    }

    /// <summary>A frozen geometry shaped like the pill: square top corners (flush to the bezel), rounded bottom corners of radius <paramref name="r"/>.</summary>
    private static Geometry BuildTopFlatBottomRoundedClip(double w, double h, double r)
    {
        r = Math.Max(0.0, Math.Min(r, Math.Min(w / 2.0, h)));
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new System.Windows.Point(0, 0), isFilled: true, isClosed: true);
            c.LineTo(new System.Windows.Point(w, 0), isStroked: true, isSmoothJoin: false);
            c.LineTo(new System.Windows.Point(w, h - r), true, false);
            c.ArcTo(new System.Windows.Point(w - r, h), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            c.LineTo(new System.Windows.Point(r, h), true, false);
            c.ArcTo(new System.Windows.Point(0, h - r), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    /// <summary>
    /// Defers the idle melt-to-seed by ONE dispatcher tick so a rapid Speaking→Idle→Listening hand-off — the
    /// hands-free FOLLOW-UP window re-opens the mic ~8 ms after a reply returns to Idle — morphs the reply pill
    /// STRAIGHT into the Listening waveform instead of briefly collapsing to the seed (whose fade/shrink swallowed
    /// the immediately-following Listening expand: the "no listening visual on follow-up" bug). If a real mode has
    /// taken over by the time the tick fires (we're no longer Idle), the collapse is skipped; a genuine return to
    /// idle still melts away one tick later (imperceptible). The flag coalesces a burst of idle writes into one.
    /// </summary>
    private void ScheduleCollapse()
    {
        if (_closing || _collapseScheduled) return; // never queue work onto a tearing-down dispatcher
        _collapseScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            _collapseScheduled = false;
            if (_currentMode == IslandMode.Idle)
            {
                Logger.Log("[Island] idle — melting to seed");
                CollapseToSeed(); // still idle ⇒ really melt away
            }
            else
            {
                Logger.Log($"[Island] idle collapse skipped — {_currentMode} took over");
            }
        }));
    }

    /// <summary>Shrinks the pill back to the seed and fades it out — the notch-faithful idle melt-away.</summary>
    private void CollapseToSeed()
    {
        CrossFadePanels(IslandMode.Idle); // fade every panel out

        Pill.CornerRadius = new CornerRadius(0, 0, SeedHeight / 2.0, SeedHeight / 2.0);
        AnimatePillSize(SeedWidth, SeedHeight, CollapseDur, new CubicEase { EasingMode = EasingMode.EaseIn });

        var fadeOut = new DoubleAnimation(0.0, CollapseDur);
        fadeOut.Completed += (_, _) =>
        {
            if (_currentMode == IslandMode.Idle) Pill.Visibility = Visibility.Collapsed;
        };
        Pill.BeginAnimation(OpacityProperty, fadeOut);
    }

    /// <summary>Re-measures the current panel's natural width and re-fits the pill without a mode change.</summary>
    private void ResizePillToContent()
    {
        var (w, h) = TargetSize(_currentMode);
        AnimatePillSize(w, h, ExpandDur, new CubicEase { EasingMode = EasingMode.EaseOut });
    }

    /// <summary>
    /// Animates the pill's Width and Height to <paramref name="w"/>/<paramref name="h"/>. When a dimension is
    /// <see cref="double.NaN"/> (auto) the property is released to layout so the content drives it.
    /// </summary>
    private void AnimatePillSize(double w, double h, Duration dur, IEasingFunction ease)
    {
        if (double.IsNaN(w))
        {
            Pill.BeginAnimation(WidthProperty, null);
            Pill.Width = double.NaN;
        }
        else
        {
            var wa = new DoubleAnimation(w, dur) { EasingFunction = ease };
            Pill.BeginAnimation(WidthProperty, wa);
        }

        if (double.IsNaN(h))
        {
            Pill.BeginAnimation(HeightProperty, null);
            Pill.Height = double.NaN;
        }
        else
        {
            var ha = new DoubleAnimation(h, dur) { EasingFunction = ease };
            Pill.BeginAnimation(HeightProperty, ha);
        }
    }

    /// <summary>
    /// The pill's target size for a mode — MEASURED from the active panel's content so the island fits its text
    /// automatically. Two-pass: measure unconstrained to get the natural width, clamp it to [Min, max] (the
    /// Confirm chip uses the tighter <see cref="ConfirmMaxWidth"/> so it reads as a compact pill, every other
    /// mode uses <see cref="MaxPillWidth"/>), then re-measure at that width so wrapping/trimmed text (reply,
    /// confirm detail) reports its true (possibly taller) height. The panels carry a uniform margin that becomes
    /// the pill's internal padding (it is included in DesiredSize), and wrapping/ellipsised text elements set
    /// their own MaxWidth so the unconstrained pass still self-limits.
    /// </summary>
    private (double w, double h) TargetSize(IslandMode mode)
    {
        if (mode == IslandMode.Idle)
            return (SeedWidth, SeedHeight);

        FrameworkElement panel = PanelFor(mode);
        double maxWidth = mode is IslandMode.Confirm or IslandMode.Options ? ConfirmMaxWidth : MaxPillWidth;

        // Reserve the leading Mote slot (and the app-logo chip while worn) INSIDE the cap, so the TOTAL pill
        // never exceeds MaxPillWidth. Adding the slot after the clamp let a long reply reach 612px — wider
        // than the 560px host window — which clipped the rounded sides flat (the owner's "lost the island
        // shape" full-width bar).
        double reserved = 0;
        if (MoteVisibleFor(mode))
        {
            reserved = MoteSlotWidth + (AppBadge.Visibility == Visibility.Visible ? AppBadgeSlotWidth : 0);
            maxWidth = Math.Max(MinPillWidth, maxWidth - reserved);
        }

        // The reply viewer's WRAP width must fit the content cell. Its old fixed MaxWidth (440) could exceed
        // the cell once the Mote slot / app-logo chip reserve width — and the Speaking row is a horizontal
        // StackPanel, which measures children UNCONSTRAINED, so the centered overflow bled out the pill's
        // LEFT edge under the creature (the owner's "longer text gets cut on the left by the app icon").
        // 134 ≈ the row's chrome: panel margins + speaker glyph + gaps + the "tap to stop" hint.
        if (mode == IslandMode.Speaking)
            ReplyScroll.MaxWidth = Math.Max(160, maxWidth - 134);

        panel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = Math.Clamp(panel.DesiredSize.Width, MinPillWidth, maxWidth);

        panel.Measure(new System.Windows.Size(w, double.PositiveInfinity));
        double h = Math.Max(panel.DesiredSize.Height, MinPillHeight);

        if (reserved > 0)
        {
            w += reserved;
            h = Math.Max(h, MoteMinHeight);
        }

        return (w, h);
    }

    // ── Mote integration ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The modes where the Mote leads the pill with a face: the active agent states + the transient outcome
    /// peeks, where presence IS the point. During at-rest media (the compact pill) and idle the MASCOT stays
    /// away — per the owner: it must not sit on screen forever; it COMES when you hover. The hover-only modes
    /// (the expanded NowPlaying card, the idle Peek) therefore do show it. False whenever EnableMote is off.
    /// </summary>
    private bool MoteVisibleFor(IslandMode m) => _moteEnabled && m is
        IslandMode.Listening or IslandMode.Thinking or IslandMode.Speaking
        or IslandMode.Confirm or IslandMode.Done or IslandMode.Error
        or IslandMode.NowPlaying or IslandMode.Peek;

    private MoteState MapMote(IslandMode m) => m switch
    {
        IslandMode.Listening => MoteState.Listening,
        // While a tool is mid-flight the Thinking slot wears the WORK face (Acting, or WritingSkill for the
        // skill-builder tools — the design sheet's "taking action with intent" / "building capability" beats).
        IslandMode.Thinking => _workFace,
        IslandMode.Speaking => MoteState.Speaking,
        IslandMode.NowPlaying or IslandMode.NowPlayingCompact => MoteState.NowPlaying,
        IslandMode.Confirm => MoteState.Confirm,
        IslandMode.Done => MoteState.Done,
        IslandMode.Error => MoteState.Error,
        _ => MoteState.Idle, // Peek hovers as the calm, breathing default
    };

    /// <summary>Shows/hides the Mote for the new mode, animates it to the matching state, and runs its loop only while visible.</summary>
    private void UpdateMote(IslandMode target)
    {
        if (!_moteEnabled) return;
        bool show = MoteVisibleFor(target);
        MoteHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
            _mote.SetState(MapMote(target), _moteClock.Elapsed.TotalSeconds);
        if (_moteTimer is { } t)
        {
            if (show && !t.IsEnabled) t.Start();
            else if (!show && t.IsEnabled) t.Stop();
        }
    }

    private void OnMotePaint(object? sender, SKPaintSurfaceEventArgs e)
    {
        SKCanvas canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent); // composites over the pill's black via the layered window's alpha
        double now = _moteClock.Elapsed.TotalSeconds;
        if (now > _moteNextBlink)
        {
            _moteBlinkStart = now;
            _moteNextBlink = now + 2.6 + (now * 0.37 % 1.6);
        }
        float blink = MoteBlink(now - _moteBlinkStart);
        var cell = new SKRect(0, 0, e.Info.Width, e.Info.Height);
        // Full design-sheet rendering: state accents (waveform / dots / motion lines / code matrix) AND the
        // corner badges (✓/!/?) — the cell is sized wide enough (52×38) that nothing clips, and the accent
        // geometry carries pixel floors so it stays legible at this scale. Live mic level puffs the creature
        // while listening (visibly "hearing you").
        float audio = _currentMode == IslandMode.Listening ? _audioLevel : 0f;
        _mote.Render(canvas, cell, now, blink, audio, accents: true, badges: true);
    }

    private static float MoteBlink(double dt)
    {
        const double dur = 0.16;
        if (dt < 0 || dt > dur) return 1f;
        return (float)(1.0 - Math.Sin(dt / dur * Math.PI));
    }

    private FrameworkElement PanelFor(IslandMode mode) => mode switch
    {
        IslandMode.Listening         => ListeningPanel,
        IslandMode.Thinking          => ThinkingPanel,
        IslandMode.Speaking          => SpeakingPanel,
        IslandMode.NowPlayingCompact => NowPlayingCompactPanel,
        IslandMode.NowPlaying        => NowPlayingPanel,
        IslandMode.Timer             => TimerPanel,
        IslandMode.Building          => BuildingPanel,
        IslandMode.Options           => OptionsPanel,
        IslandMode.Status            => StatusPanel,
        IslandMode.Done              => DonePanel,
        IslandMode.Error             => ErrorPanel,
        IslandMode.Confirm           => ConfirmPanel,
        IslandMode.Peek              => PeekPanel,
        _                            => ListeningPanel,
    };

    // ── Thinking shimmer + dots ──────────────────────────────────────────────────────────────────────

    private void StartThinking()
    {
        // Fresh Thinking entry = a new turn's work begins → reset the work-ticker pips, the app badge, and
        // the work face (a canceled tool must not leave a stale Acting face for the next turn).
        StepPips.Children.Clear();
        StepPips.Visibility = Visibility.Collapsed;
        HideAppBadge();
        _workFace = MoteState.Thinking;

        // Shimmer: sweep the bright band's three stop offsets across the label, forever.
        AnimateStop(ShimmerStop0, -0.4, 0.6);
        AnimateStop(ShimmerStop1, -0.2, 0.8);
        AnimateStop(ShimmerStop2,  0.0, 1.0);

        // 3 staggered dots breathing from dim to bright.
        AnimateDot(Dot0, 0);
        AnimateDot(Dot1, 160);
        AnimateDot(Dot2, 320);

        // Indeterminate sliver: sweep the accent band left→right under the label so long ops read as active.
        ThinkingSliver.Visibility = Visibility.Visible;
        AnimateStop(SliverStop0, -0.5, 1.0);
        AnimateStop(SliverStop1, -0.25, 1.25);
        AnimateStop(SliverStop2,  0.0, 1.5);
    }

    private void StopThinking()
    {
        ShimmerStop0.BeginAnimation(GradientStop.OffsetProperty, null);
        ShimmerStop1.BeginAnimation(GradientStop.OffsetProperty, null);
        ShimmerStop2.BeginAnimation(GradientStop.OffsetProperty, null);
        Dot0.BeginAnimation(OpacityProperty, null);
        Dot1.BeginAnimation(OpacityProperty, null);
        Dot2.BeginAnimation(OpacityProperty, null);
        SliverStop0.BeginAnimation(GradientStop.OffsetProperty, null);
        SliverStop1.BeginAnimation(GradientStop.OffsetProperty, null);
        SliverStop2.BeginAnimation(GradientStop.OffsetProperty, null);
        ThinkingSliver.Visibility = Visibility.Collapsed;
    }

    private static void AnimateStop(GradientStop stop, double from, double to)
    {
        var anim = new DoubleAnimation(from, to, new Duration(TimeSpan.FromMilliseconds(1300)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        stop.BeginAnimation(GradientStop.OffsetProperty, anim);
    }

    private static void AnimateDot(UIElement dot, int delayMs)
    {
        var anim = new DoubleAnimation(0.3, 1.0, new Duration(TimeSpan.FromMilliseconds(500)))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        dot.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    // ── Speaking: breathing speaker glyph ──────────────────────────────────────────────────────────────

    private void StartSpeakerBreathing()
    {
        var anim = new DoubleAnimation(1.0, 1.18, new Duration(TimeSpan.FromMilliseconds(700)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        SpeakerGlyphScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        SpeakerGlyphScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void StopSpeakerBreathing()
    {
        SpeakerGlyphScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SpeakerGlyphScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    // ── Speaking watchdog (one-shot safety net, not the 60fps loop) ──────────────────────────────────────

    /// <summary>
    /// (Re)arms the one-shot Speaking watchdog. A normal reply ends via <c>State→Idle</c> when TTS completes
    /// (which collapses the pill), so this only fires if Speaking is somehow never left — e.g. the interruption
    /// path mutates <c>_state</c> directly with no follow-up event — in which case it collapses the pill.
    /// </summary>
    private void StartSpeakingWatchdog()
    {
        _speakingWatchdog ??= CreateSpeakingWatchdog();
        _speakingWatchdog.Stop();
        _speakingWatchdog.Start();
    }

    private void StopSpeakingWatchdog() => _speakingWatchdog?.Stop();

    private DispatcherTimer CreateSpeakingWatchdog()
    {
        var t = new DispatcherTimer { Interval = SpeakingWatchdog };
        t.Tick += (_, _) =>
        {
            t.Stop(); // one-shot
            if (_currentMode == IslandMode.Speaking)
            {
                _appState = AppState.Idle;
                ApplyMode();
            }
        };
        return t;
    }

    // ── Whole-pill tap-to-stop while Speaking ────────────────────────────────────────────────────────

    /// <summary>Fired by clicking anywhere on the pill; while Speaking it interrupts the spoken reply.</summary>
    public event Action? StopSpeakingRequested;

    /// <summary>
    /// Fired by tapping the pill while Thinking — cancels the in-flight turn (the model is reasoning or a tool is
    /// running). Wired by MainWindow to <c>CompanionManager.CancelTurn()</c>. Distinct from
    /// <see cref="StopSpeakingRequested"/> (which stops a SPOKEN reply) because cancelling work-in-progress is a
    /// clean abort, not a redirect of a delivered answer.
    /// </summary>
    public event Action? CancelRequested;

    /// <summary>Fired when the user TAPS a choice on the options card; carries the chosen option's label.</summary>
    public event Action<string>? OptionChosen;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_currentMode == IslandMode.Speaking)
        {
            StopSpeakingRequested?.Invoke();
            return;
        }
        // Tapping while Thinking cancels the in-flight turn (long multi-round reasoning or a slow tool) so a
        // turn is never uninterruptible. The Thinking pill is in the interactive (click-through-cleared) set
        // (IslandLogic.IsInteractive), so this handler actually receives the click.
        if (_currentMode == IslandMode.Thinking)
        {
            CancelRequested?.Invoke();
            return;
        }
        // Tap-to-toggle between the timer card and the now-playing card when BOTH are active (mac-like).
        if (_hasTimer && _hasNowPlaying &&
            _currentMode is IslandMode.Timer or IslandMode.NowPlayingCompact or IslandMode.NowPlaying)
        {
            _nowPlayingSelected = !_nowPlayingSelected;
            ApplyMode();
        }
    }

    // ── Live timer / countdown card ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Polls the soonest pending reminder (once a second) and reflects it on the countdown card: shows/hides the
    /// card as a timer appears/ends, and ticks the visible time-remaining. Ticks on the UI thread; the source is
    /// a fast local-SQLite read so the await resumes synchronously. Re-entrancy-guarded.
    /// </summary>
    private async Task RefreshTimerAsync()
    {
        if (_timerSource is null || _timerRefreshing || _closing) return;
        _timerRefreshing = true;
        try
        {
            Axon.Core.ReminderRecord? next = await _timerSource().ConfigureAwait(true);
            bool had = _hasTimer;
            string prevText = _timerText;

            if (next is null)
            {
                _hasTimer = false;
            }
            else
            {
                _hasTimer = true;
                _timerText = next.Text;
                _timerDueUtc = next.DueUtc;
                UpdateTimerCard(); // set text + countdown BEFORE any measure/fold below
            }

            if (_hasTimer != had)
            {
                if (!_hasTimer) _nowPlayingSelected = false; // timer ended → drop the toggle
                ApplyMode();                                  // show/hide the card
            }
            else if (_hasTimer && _currentMode == IslandMode.Timer &&
                     !string.Equals(prevText, _timerText, StringComparison.Ordinal))
            {
                ResizePillToContent(); // a different reminder became soonest → refit the pill width
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[Island] timer refresh failed: {ex.Message}");
        }
        finally
        {
            _timerRefreshing = false;
        }
    }

    private void UpdateTimerCard()
    {
        TimerLabelText.Text = _timerText;
        TimerCountdownText.Text = FormatCountdown(_timerDueUtc - DateTime.UtcNow);
    }

    /// <summary>"m:ss" (or "h:mm:ss" past an hour), never negative — the visible time remaining.</summary>
    private static string FormatCountdown(TimeSpan remaining)
    {
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        int total = (int)Math.Ceiling(remaining.TotalSeconds);
        int h = total / 3600, m = total % 3600 / 60, s = total % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
    }

    // ── Live "building…" card (a running delegated build) ─────────────────────────────────────────────

    /// <summary>
    /// Polls the running delegated build (once a second, alongside the timer) and reflects it on the building
    /// card: shows/hides the card as a build starts/finishes, and ticks the visible ELAPSED time. Mirrors
    /// <see cref="RefreshTimerAsync"/>; the source is a fast in-memory read so the await resumes synchronously.
    /// Re-entrancy-guarded.
    /// </summary>
    private async Task RefreshBuildAsync()
    {
        if (_buildSource is null || _buildRefreshing || _closing) return;
        _buildRefreshing = true;
        try
        {
            Axon.Execution.BuildActivity? active = await _buildSource().ConfigureAwait(true);
            bool had = _hasBuild;
            string prevName = _buildName;

            if (active is null)
            {
                _hasBuild = false;
            }
            else
            {
                _hasBuild = true;
                _buildName = active.Name;
                _buildStartedUtc = active.StartedUtc;
                UpdateBuildCard(); // set label + elapsed BEFORE any measure/fold below
            }

            if (_hasBuild != had)
            {
                ApplyMode(); // show/hide the card (it outranks the idle timer/now-playing cards while it runs)
            }
            else if (_hasBuild && _currentMode == IslandMode.Building &&
                     !string.Equals(prevName, _buildName, StringComparison.Ordinal))
            {
                ResizePillToContent(); // a different build became the surfaced one → refit the pill width
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[Island] build refresh failed: {ex.Message}");
        }
        finally
        {
            _buildRefreshing = false;
        }
    }

    private void UpdateBuildCard()
    {
        BuildingLabelText.Text = $"building {_buildName}";
        BuildingElapsedText.Text = FormatCountdown(DateTime.UtcNow - _buildStartedUtc); // counts UP from start
    }

    // ── Ambient status peek (the "welcome back" card) ───────────────────────────────────────────────────

    /// <summary>
    /// Shows the transient ambient status line ("While you were away: …") for a few seconds, then auto-clears.
    /// Informational + non-interactive; the fold gives it the idle slot only (an active state, confirm, or a
    /// pending choice all outrank it, and it simply never surfaces if one is live when it fires). Self-marshals —
    /// the idle monitor raises it from a timer.
    /// </summary>
    public void ShowStatusPeek(string text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => ShowStatusPeek(text)); return; }
        if (_closing || string.IsNullOrWhiteSpace(text)) return;

        StatusText.Text = text.Trim();
        _hasStatus = true;
        ApplyMode();

        _statusDismiss ??= CreateStatusDismiss();
        _statusDismiss.Stop();
        _statusDismiss.Start();
    }

    private DispatcherTimer CreateStatusDismiss()
    {
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = StatusPeekDuration };
        t.Tick += (_, _) =>
        {
            t.Stop(); // one-shot
            _hasStatus = false;
            ApplyMode();
        };
        return t;
    }

    // ── Options card (present_options) ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Renders (payload non-null) or clears (null) the present_options choice card: sets the prompt, rebuilds the
    /// tappable rows, flips <see cref="_hasOptions"/>, and re-folds the mode. Each row raises
    /// <see cref="OptionChosen"/> with its label on tap (the user can also answer by voice). Self-marshals
    /// defensively, though the companion event already arrives via the Dispatcher.
    /// </summary>
    public void ShowOptions(OptionsPayload? payload)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => ShowOptions(payload)); return; }
        if (_closing) return;

        bool had = _hasOptions;

        if (payload is null || payload.Options.Count == 0)
        {
            _hasOptions = false;
            OptionsList.Children.Clear();
        }
        else
        {
            OptionsPrompt.Text = payload.Prompt;
            OptionsList.Children.Clear();
            for (int i = 0; i < payload.Options.Count; i++)
                OptionsList.Children.Add(BuildOptionRow(i + 1, payload.Options[i]));
            _hasOptions = true;
        }

        if (_hasOptions != had)
            ApplyMode();                       // show/hide the card
        else if (_hasOptions && _currentMode == IslandMode.Options)
            ResizePillToContent();             // replaced one option set with another → refit
    }

    /// <summary>Builds one tappable option row ("N · label" + optional detail) that raises <see cref="OptionChosen"/>.</summary>
    private FrameworkElement BuildOptionRow(int number, OptionItem item)
    {
        // Fully-qualify Brush/Color/FontFamily/Orientation/Cursors — the App also references WinForms/System.Drawing
        // (the tray icon), so those names are ambiguous here.
        var segoe = new System.Windows.Media.FontFamily("Segoe UI");
        System.Windows.Media.Brush accent = TryFindResource("AccentBrush") as System.Windows.Media.Brush
            ?? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x78, 0xF0));

        var num = new TextBlock
        {
            Text = number.ToString(),
            Foreground = accent,
            FontFamily = segoe,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 14,
        };

        var stack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Vertical, Margin = new Thickness(10, 0, 0, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = item.Label,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEC, 0xEC, 0xF0)),
            FontFamily = segoe,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 300,
        });
        if (!string.IsNullOrWhiteSpace(item.Detail))
            stack.Children.Add(new TextBlock
            {
                Text = item.Detail,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0x9A, 0xA4)),
                FontFamily = segoe,
                FontSize = 11,
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 300,
            });

        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        row.Children.Add(num);
        row.Children.Add(stack);

        var idle = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        var hover = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        var border = new Border
        {
            Background = idle,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = row,
        };
        border.MouseEnter += (_, _) => border.Background = hover;
        border.MouseLeave += (_, _) => border.Background = idle;
        border.MouseLeftButtonUp += (_, _) => OptionChosen?.Invoke(item.Label);
        return border;
    }

    // ── Now-playing (OS System Media Transport Controls — universal, event-driven) ──────────────────────

    /// <summary>
    /// Handles a <see cref="SystemMediaService.Changed"/> push (track/play-pause/timeline/owner change). The
    /// event arrives off the WinRT thread, so marshal onto the UI Dispatcher before touching WPF, then reflect
    /// the snapshot onto the card. A null snapshot means nothing is playing → the card retires.
    /// </summary>
    private void OnMediaChanged(NowPlayingInfo? info)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnMediaChanged(info)); return; }
        if (_closing) return;
        ApplyNowPlaying(info);
    }

    private void ApplyNowPlaying(NowPlayingInfo? info)
    {
        _nowPlaying = info;

        if (info is null)
        {
            // Nothing playing: retire the card (collapsing it if it was the shown mode). The next Changed
            // push from the OS media session re-surfaces it — there is no poll loop to restart.
            if (_hasNowPlaying)
            {
                _hasNowPlaying = false;
                if (_appState == AppState.Idle) ApplyMode();
            }
            return;
        }

        TrackText.Text  = info.Track;
        ArtistText.Text = info.Artist;
        UpdateMusicBars(info.IsPlaying); // mac-style: the equalizer bounces while playing, freezes when paused
        UpdateTransportControls(info);   // enable/disable per Can* flags + reflect the play/pause glyph
        UpdateTimeLabels(info);          // elapsed / total (m:ss)
        _progressAnchorUtc = DateTime.UtcNow;

        LoadAlbumArt(info.AlbumArt, info.AlbumArtUrl);

        _hasNowPlaying = true;
        // Surfaces while Idle (per StateToMode precedence) — compact at rest, expanded on hover. ApplyMode
        // reflects that; when it's already the shown now-playing mode it just re-fits the pill to the new track.
        if (_appState == AppState.Idle)
            ApplyMode();
    }

    /// <summary>
    /// Reflects the snapshot's control-availability (the S1 Can* flags) onto the expanded card's transport
    /// buttons: each is enabled only when its action is reported available, and the play/pause glyph flips
    /// between play (▶) and pause (⏸) per <see cref="NowPlayingInfo.IsPlaying"/>.
    /// </summary>
    private void UpdateTransportControls(NowPlayingInfo info)
    {
        PrevButton.IsEnabled      = info.CanPrevious;
        NextButton.IsEnabled      = info.CanNext;
        PlayPauseButton.IsEnabled = info.CanPlayPause;
        // Segoe MDL2 Assets: E769 = Pause, E768 = Play. Show the action the button performs.
        PlayPauseButton.Content   = info.IsPlaying ? "" : "";
    }

    /// <summary>Sets the elapsed/total time labels (m:ss) from the snapshot; total blanks when no timeline.</summary>
    private void UpdateTimeLabels(NowPlayingInfo info)
    {
        ElapsedText.Text = FormatTime(info.ProgressMs);
        _lastElapsedLabel = ElapsedText.Text; // keep the glide's dedupe cache coherent with a direct snapshot write
        TotalText.Text   = info.DurationMs > 0 ? FormatTime(info.DurationMs) : string.Empty;
    }

    /// <summary>Formats a millisecond duration as m:ss (clamped non-negative).</summary>
    private static string FormatTime(double ms)
    {
        if (ms < 0 || double.IsNaN(ms)) ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }

    /// <summary>
    /// Loads the album art into BOTH now-playing faces (the expanded card's <c>AlbumArt</c> and the compact
    /// pill's <c>CompactAlbumArt</c> share one frozen <see cref="BitmapImage"/>) from whichever source the
    /// snapshot carries — preferring the in-memory <paramref name="bytes"/> (SMTC thumbnails) over a remote
    /// <paramref name="url"/> (Spotify). Redundant reloads of the SAME art are skipped, and every failure is
    /// swallowed (the art slot just stays blank).
    /// </summary>
    private void LoadAlbumArt(byte[]? bytes, string? url)
    {
        if (bytes is { Length: > 0 })
        {
            // Skip a redundant decode only if the bytes are CONTENT-equal — GSMTC hands back a fresh array on
            // every snapshot, so a reference check never matches and would re-decode (and flicker) the same art.
            if (_albumArtBytes is not null && bytes.AsSpan().SequenceEqual(_albumArtBytes))
                return;

            _albumArtBytes = bytes;
            _albumArtUrl = null;
            try
            {
                using var ms = new System.IO.MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad; // decode now so the stream can be disposed
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                SetAlbumArt(bmp);
            }
            catch
            {
                SetAlbumArt(null); // malformed thumbnail bytes — leave the art blank
            }
            return;
        }

        _albumArtBytes = null;

        if (string.IsNullOrWhiteSpace(url))
        {
            _albumArtUrl = null;
            SetAlbumArt(null);
            return;
        }

        if (string.Equals(url, _albumArtUrl, StringComparison.Ordinal))
            return; // already showing this art

        _albumArtUrl = url;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.UriSource = new Uri(url, UriKind.Absolute);
            bmp.EndInit();
            // If the URL is still loading when assigned, WPF swaps it in on completion; failures raise an event.
            bmp.DownloadFailed += (_, _) => { if (_albumArtUrl == url) SetAlbumArt(null); };
            SetAlbumArt(bmp);
        }
        catch
        {
            SetAlbumArt(null); // malformed url etc. — leave the art blank
        }
    }

    /// <summary>
    /// Points both the expanded card's and the compact pill's art Image at the same source and gently fades it
    /// in (so a track change cross-fades rather than hard-cutting). Callers already dedupe redundant reloads, so
    /// this only runs on a real art change.
    /// </summary>
    private void SetAlbumArt(ImageSource? source)
    {
        AlbumArt.Source        = source;
        CompactAlbumArt.Source = source;
        ApplyAccent(source); // tint the now-playing accent toward the art's colour (or revert to default)
        if (source is null)
            return;

        var fade = new DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        AlbumArt.BeginAnimation(System.Windows.UIElement.OpacityProperty, fade);
        CompactAlbumArt.BeginAnimation(System.Windows.UIElement.OpacityProperty, fade.Clone());
    }

    /// <summary>The default island accent family (the fixed brand blue used everywhere when no album art is present).</summary>
    private static readonly System.Windows.Media.Color DefaultAccent        = System.Windows.Media.Color.FromRgb(0x25, 0x63, 0xEB);
    private static readonly System.Windows.Media.Color DefaultAccentHover   = System.Windows.Media.Color.FromRgb(0x3B, 0x78, 0xF0);
    private static readonly System.Windows.Media.Color DefaultAccentPressed = System.Windows.Media.Color.FromRgb(0x1E, 0x55, 0xD8);

    /// <summary>Side of the square the album art is downscaled to before the vibrant pick (small ⇒ cheap, enough hue signal).</summary>
    private const int AccentSampleSize = 24;

    /// <summary>
    /// Retints the WHOLE now-playing accent family toward the album art's dominant VIBRANT colour by replacing the
    /// shared accent resources (<c>AccentColor</c>/<c>AccentBrush</c>/<c>AccentHoverBrush</c>/<c>AccentPressedBrush</c>).
    /// Every now-playing accent surface — the play/pause disc + its hover/press + glow, the progress fill, the compact
    /// equalizer, the card wash — is a <c>DynamicResource</c> reference to these, so they all re-resolve live. Reverts
    /// to the brand-blue family when there is no art (or the art has no usable hue), so the island feels alive and
    /// mac-like per album yet falls back cleanly.
    /// </summary>
    private void ApplyAccent(ImageSource? art)
    {
        if (DominantColor(art) is System.Windows.Media.Color c)
        {
            var accent = MakeLegibleAccent(c);
            SetAccentResources(accent, Lighten(accent, 0.18), Darken(accent, 0.16));
        }
        else
        {
            SetAccentResources(DefaultAccent, DefaultAccentHover, DefaultAccentPressed);
        }
    }

    /// <summary>Replaces the shared accent resources; DynamicResource references across the now-playing surfaces re-resolve.</summary>
    private void SetAccentResources(System.Windows.Media.Color baseColor,
                                    System.Windows.Media.Color hover,
                                    System.Windows.Media.Color pressed)
    {
        Resources["AccentColor"]        = baseColor;
        Resources["AccentBrush"]        = FrozenBrush(baseColor);
        Resources["AccentHoverBrush"]   = FrozenBrush(hover);
        Resources["AccentPressedBrush"] = FrozenBrush(pressed);
    }

    private static SolidColorBrush FrozenBrush(System.Windows.Media.Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static System.Windows.Media.Color Lighten(System.Windows.Media.Color c, double amt) =>
        System.Windows.Media.Color.FromRgb(
            (byte)Math.Min(255.0, c.R + (255 - c.R) * amt),
            (byte)Math.Min(255.0, c.G + (255 - c.G) * amt),
            (byte)Math.Min(255.0, c.B + (255 - c.B) * amt));

    private static System.Windows.Media.Color Darken(System.Windows.Media.Color c, double amt) =>
        System.Windows.Media.Color.FromRgb(
            (byte)(c.R * (1 - amt)), (byte)(c.G * (1 - amt)), (byte)(c.B * (1 - amt)));

    /// <summary>
    /// The dominant VIBRANT colour of the art: downscale to ~<see cref="AccentSampleSize"/>² (Bgra32), then score
    /// pixels by saturation × brightness, ignoring near-white/near-black/near-gray. So a red cover → red accent, a
    /// green cover → green, etc. (vs. a 1×1 average, which collapses a colourful cover to a muddy gray ≈ the default).
    /// Returns null if the art isn't a readable raster (e.g. mid-download).
    /// </summary>
    private static System.Windows.Media.Color? DominantColor(ImageSource? source)
    {
        if (source is not BitmapSource bmp || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0)
            return null;
        try
        {
            var bgra = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            double sx = (double)AccentSampleSize / bgra.PixelWidth;
            double sy = (double)AccentSampleSize / bgra.PixelHeight;
            var small = new TransformedBitmap(bgra, new ScaleTransform(sx, sy));
            int w = small.PixelWidth, h = small.PixelHeight;
            if (w <= 0 || h <= 0)
                return null;
            int stride = w * 4;
            var px = new byte[stride * h];
            small.CopyPixels(px, stride, 0); // rows of B, G, R, A
            return PickVibrant(px);
        }
        catch
        {
            return null; // not a readable raster — caller falls back to the brand-blue family
        }
    }

    /// <summary>
    /// PURE vibrant-colour picker over a Bgra32 pixel buffer (rows of B,G,R,A). Skips transparent, near-black,
    /// near-white and near-gray pixels; returns the surviving pixel with the highest saturation × brightness. When
    /// the cover is monochrome (no vibrant pixel survives) it falls back to the average of the opaque pixels; null
    /// only when the buffer is empty/degenerate. Static + allocation-free so it is unit-testable off a synthetic buffer.
    /// </summary>
    internal static System.Windows.Media.Color? PickVibrant(byte[] bgra)
    {
        if (bgra is null || bgra.Length < 4)
            return null;

        double bestScore = -1;
        byte br = 0, bg = 0, bb = 0;
        long sumR = 0, sumG = 0, sumB = 0, n = 0;

        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2], a = bgra[i + 3];
            if (a < 8)
                continue; // transparent — ignore
            sumR += r; sumG += g; sumB += b; n++;

            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            if (max < 32 || min > 224)
                continue; // near-black / near-white — no usable hue
            double sat = max == 0 ? 0 : (max - min) / (double)max;
            if (sat < 0.22)
                continue; // near-gray — not vibrant

            double score = sat * Math.Min(max / 255.0, 0.9); // favour saturated + reasonably bright
            if (score > bestScore)
            {
                bestScore = score;
                br = r; bg = g; bb = b;
            }
        }

        if (bestScore >= 0)
            return System.Windows.Media.Color.FromRgb(br, bg, bb);
        if (n == 0)
            return null;
        return System.Windows.Media.Color.FromRgb((byte)(sumR / n), (byte)(sumG / n), (byte)(sumB / n)); // monochrome → average
    }

    /// <summary>Brightens a colour so its strongest channel is vivid against the dark pill, preserving hue; falls back to the default only for near-black/low-information colours (the vibrant pick already filters those).</summary>
    private static System.Windows.Media.Color MakeLegibleAccent(System.Windows.Media.Color c)
    {
        int max = Math.Max(c.R, Math.Max(c.G, c.B));
        if (max < 8)
            return DefaultAccent; // near-black → no usable hue
        double scale = 210.0 / max;
        if (scale > 7.0)
            return DefaultAccent; // extremely dark/low-information → not a pleasant accent
        if (scale > 1.0)
        {
            byte Up(byte v) => (byte)Math.Min(255.0, v * scale);
            return System.Windows.Media.Color.FromRgb(Up(c.R), Up(c.G), Up(c.B));
        }
        return c; // already bright enough — keep the true hue (don't dim a vivid cover)
    }

    // ── Now-playing equalizer (mac-style music visualizer) ───────────────────────────────────────────────

    private static readonly double[] EqMin   = [5, 7, 5, 6];
    private static readonly double[] EqMax   = [14, 18, 11, 16];
    private static readonly int[]    EqDurMs = [520, 380, 460, 600];

    /// <summary>Bounces the equalizer bars while music plays; freezes them flat when paused — the mac look.</summary>
    private void UpdateMusicBars(bool playing)
    {
        if (playing && !_musicBarsAnimating) StartMusicBars();
        else if (!playing && _musicBarsAnimating) StopMusicBars();
    }

    private void StartMusicBars()
    {
        // Only the COMPACT pill carries the equalizer (the expanded card shows transport controls in its place).
        for (int i = 0; i < _compactEqBars.Length; i++)
        {
            var a = new DoubleAnimation(EqMin[i], EqMax[i], new Duration(TimeSpan.FromMilliseconds(EqDurMs[i])))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromMilliseconds(i * 90), // stagger so the bars look organic, not in lockstep
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            _compactEqBars[i].BeginAnimation(HeightProperty, a);
        }
        _musicBarsAnimating = true;
    }

    private void StopMusicBars()
    {
        for (int i = 0; i < _compactEqBars.Length; i++)
        {
            _compactEqBars[i].BeginAnimation(HeightProperty, null);
            _compactEqBars[i].Height = EqMin[i]; // designed staggered resting profile (not a flat 5) when paused
        }
        _musicBarsAnimating = false;
    }

    // ── Confirmation chip ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Reflects the router's current request onto the chip (marshalled to the UI thread by the ctor wiring).
    /// A non-null request populates + shows the Confirm chip (click-through OFF via ApplyMode); a null request
    /// means nothing is pending, so the fold returns to whatever the base state/now-playing dictate.
    /// </summary>
    private void OnConfirmationChanged(ConfirmationRequest? req)
    {
        if (req is not null)
        {
            // The compact chip shows only the concise Title + a trimmed one-/two-line Detail (now the RICH
            // per-invocation string the orchestrator builds — see IConfirmationDetailProvider); the full
            // ArgsPreview is available on demand via the "View details" toggle below, never as an always-on
            // row (which used to make the chip a block rather than a short pill).
            ConfirmTitle.Text  = req.Title;
            ConfirmDetail.Text = req.Detail;

            // W5: reveal the EXACT ArgsPreview on demand instead of dropping it silently. Reset to COLLAPSED
            // for every new request so an earlier expansion never bleeds into the next chip. Hidden entirely
            // when there is nothing worth showing (a bare, argument-less "{}").
            bool hasArgs = !string.IsNullOrWhiteSpace(req.ArgsPreview) && req.ArgsPreview != "{}";
            ArgsPreviewText.Text = req.ArgsPreview;
            ArgsPreviewBorder.Visibility = Visibility.Collapsed;
            ViewDetailsToggle.Content = "View details";
            ViewDetailsToggle.Visibility = hasArgs ? Visibility.Visible : Visibility.Collapsed;

            // C3c trust ladder: at most ONE of the two grants ever applies to a single request (the UIA
            // session-trust fields and the FILE-tool batch-trust flag are mutually exclusive — set by
            // disjoint tool sets in the orchestrator), so one checkbox with a per-request label covers both.
            if (!string.IsNullOrEmpty(req.SessionTrustProcess) && !string.IsNullOrEmpty(req.SessionTrustVerb))
            {
                TrustCheckBoxLabel.Text = $"Allow {req.SessionTrustVerb} in {req.SessionTrustProcess} for the rest of this session";
                TrustCheckBox.IsChecked = false;
                TrustCheckBox.Visibility = Visibility.Visible;
            }
            else if (req.OfferBatchTrust)
            {
                TrustCheckBoxLabel.Text = $"Allow {req.ToolName} for the rest of this request";
                TrustCheckBox.IsChecked = false;
                TrustCheckBox.Visibility = Visibility.Visible;
            }
            else
            {
                TrustCheckBox.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            // Clear when nothing is pending so the resolved request's text can't linger in the live tree or
            // flash during a later chip cross-fade before the next request populates it.
            ConfirmTitle.Text  = string.Empty;
            ConfirmDetail.Text = string.Empty;
            TrustCheckBox.Visibility = Visibility.Collapsed;
            TrustCheckBox.IsChecked = false;
            ArgsPreviewText.Text = string.Empty;
            ArgsPreviewBorder.Visibility = Visibility.Collapsed;
            ViewDetailsToggle.Visibility = Visibility.Collapsed;
        }

        ApplyMode();
    }

    /// <summary>
    /// W5: toggles the collapsible raw-args block under the compact chip. Purely a local visibility flip —
    /// it does not touch the router or the gate's decision in any way.
    /// </summary>
    private void OnViewDetailsToggleClick(object sender, RoutedEventArgs e)
    {
        bool expanding = ArgsPreviewBorder.Visibility != Visibility.Visible;
        ArgsPreviewBorder.Visibility = expanding ? Visibility.Visible : Visibility.Collapsed;
        ViewDetailsToggle.Content = expanding ? "Hide details" : "View details";
    }

    private void OnApproveClick(object sender, RoutedEventArgs e)
    {
        // C3c: the island ONLY flips the mutable box the request carries — it never writes to SessionTrust
        // or TurnContext itself. The orchestrator reads the box back on ITS OWN async flow, after the gate's
        // Task completes, and commits the actual grant there (see ReasoningOrchestrator.RunOneToolGatedAsync
        // / ConfirmationRequest.RememberChoice for why: a write from this UI thread could never flow back
        // into the orchestrator's awaiting context). Set the box BEFORE resolving, so it is visible the
        // instant the orchestrator's await unblocks (Task completion is the memory barrier).
        var current = _router.Current;
        bool trustChecked = TrustCheckBox is { Visibility: Visibility.Visible, IsChecked: true };
        if (trustChecked && current is not null && current.Value.req.RememberChoice is { } box)
        {
            box.Value = true;
        }
        // W5 approval-chain observability: the Router's own Resolve() already logs the tool + shown-duration
        // for EVERY resolution route; this line adds the one fact only the UI thread knows — whether the
        // trust-ladder checkbox was checked — so a later "why did this stop confirming?" question is
        // answerable from axon.log alone.
        Logger.Log($"[Island] Approve clicked" + (trustChecked ? " (trust checkbox checked)" : string.Empty));
        _router.Resolve(true);
    }

    private void OnDenyClick(object sender, RoutedEventArgs e)
    {
        Logger.Log("[Island] Deny clicked");
        _router.Resolve(false);
    }

    // ── Teardown ────────────────────────────────────────────────────────────────────────────────────

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;

        _renderTimer.Stop();
        _renderTimer.Tick -= OnRenderTick;

        _hoverWatch.Stop();
        _hoverWatch.Tick -= OnHoverTick;
        _hoverLinger?.Stop();
        _hoverLinger = null;

        _activityTick?.Stop();
        StopReplyTeleprompter();

        _outcomeTimer?.Stop();
        _outcomeTimer = null;

        _speakingWatchdog?.Stop();
        _speakingWatchdog = null;

        if (_moteTimer is { } mt)
        {
            mt.Stop();
            MoteSurface.PaintSurface -= OnMotePaint;
        }

        // Stop reflecting OS media-session pushes. The service itself is owned + disposed by App (it may be
        // shared / outlive a window close); we only detach our handler here.
        if (_media is not null)
            _media.Changed -= OnMediaChanged;

        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        // Fail-closed: deny every pending confirmation in one synchronous pass so no worker hangs awaiting a
        // decision. (A Resolve-until-empty loop would busy-spin here — the router's slot only advances on its
        // async completion watcher, which RunContinuationsAsynchronously forces off this stack.)
        _router.FailAllPending();
    }
}
