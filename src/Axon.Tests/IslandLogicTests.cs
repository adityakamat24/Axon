using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of <see cref="IslandLogic"/> — the PURE, WPF-free Dynamic Island helpers. Nothing here
/// constructs a window or touches Win32/the dispatcher; each helper is a deterministic function of its inputs.
/// Covers: <see cref="IslandLogic.ApplyClickThrough"/> toggling ONLY the <c>WS_EX_TRANSPARENT</c> bit
/// (idempotent set &amp; clear, all other bits preserved); <see cref="IslandLogic.StateToMode"/> for every
/// <see cref="AppState"/> plus the confirm/now-playing/hover-peek precedence;
/// <see cref="IslandLogic.IsInNotchBand"/> top-center hover hit-test (in/out, inclusive edges, DPI scaling,
/// non-zero work-area origin, defensive DPI); and <see cref="IslandLogic.ComputeTopCenter"/> DPI-aware
/// top-center math at 1.0 and 1.5 scale.
/// </summary>
public sealed class IslandLogicTests
{
    // ── FriendlyAction: tool-name → Thinking-panel narration (curated + self-narrating fallback) ──

    [Theory]
    [InlineData("web_search", "searching the web…")]
    [InlineData("show_view", "putting it on screen…")]
    [InlineData("present_options", "laying out choices…")]
    [InlineData("delegate_build", "starting a build…")]
    [InlineData("set_reminder", "setting your reminder…")]
    [InlineData("recall_memory", "thinking back…")]
    [InlineData("run_powershell", "running a script…")]
    [InlineData("get_datetime", "checking the clock…")]
    [InlineData("read_url", "reading a page…")]
    [InlineData("write_file", "writing a file…")]   // the original file map survived the move
    [InlineData("look_at_screen", "looking at your screen…")]
    public void FriendlyAction_NarratesKnownTools(string tool, string expected)
    {
        Assert.Equal(expected, IslandLogic.FriendlyAction(tool));
    }

    [Fact]
    public void FriendlyAction_SpotifyPrefix_MapsToOneLabel()
    {
        Assert.Equal("controlling Spotify…", IslandLogic.FriendlyAction("spotify_play"));
        Assert.Equal("controlling Spotify…", IslandLogic.FriendlyAction("spotify_set_volume"));
    }

    [Fact]
    public void FriendlyAction_UnknownTool_NarratesItselfFromItsName()
    {
        // A future tool self-narrates from its snake_case name instead of a dead generic "Working…".
        Assert.Equal("check build…", IslandLogic.FriendlyAction("check_build"));
        Assert.Equal("frobnicate widgets…", IslandLogic.FriendlyAction("frobnicate_widgets"));
    }

    [Fact]
    public void FriendlyAction_BlankToolName_FallsBackToWorking()
    {
        Assert.Equal("Working…", IslandLogic.FriendlyAction(""));
        Assert.Equal("Working…", IslandLogic.FriendlyAction("   "));
    }

    // ── ApplyClickThrough: toggles only WS_EX_TRANSPARENT, preserves everything else, idempotent ──

    [Fact]
    public void ApplyClickThrough_SetsTransparentBit_WhenTrue()
    {
        Assert.Equal(Win32.WS_EX_TRANSPARENT, IslandLogic.ApplyClickThrough(0, clickThrough: true));
    }

    [Fact]
    public void ApplyClickThrough_ClearsTransparentBit_WhenFalse()
    {
        Assert.Equal(0, IslandLogic.ApplyClickThrough(Win32.WS_EX_TRANSPARENT, clickThrough: false));
    }

    [Fact]
    public void ApplyClickThrough_PreservesOtherBits_WhenSetting()
    {
        // The island's always-on bits: layered + no-activate (and topmost for good measure).
        int others = Win32.WS_EX_LAYERED | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST;

        int set = IslandLogic.ApplyClickThrough(others, clickThrough: true);

        Assert.Equal(others | Win32.WS_EX_TRANSPARENT, set);
        // Every other bit survived untouched.
        Assert.Equal(others, set & ~Win32.WS_EX_TRANSPARENT);
    }

    [Fact]
    public void ApplyClickThrough_PreservesOtherBits_WhenClearing()
    {
        int others = Win32.WS_EX_LAYERED | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST;
        int start = others | Win32.WS_EX_TRANSPARENT;

        int cleared = IslandLogic.ApplyClickThrough(start, clickThrough: false);

        Assert.Equal(others, cleared);
        Assert.Equal(0, cleared & Win32.WS_EX_TRANSPARENT);
    }

    [Fact]
    public void ApplyClickThrough_IsIdempotent_BothDirections()
    {
        int others = Win32.WS_EX_LAYERED | Win32.WS_EX_NOACTIVATE;

        // Setting twice == setting once.
        int setOnce  = IslandLogic.ApplyClickThrough(others, true);
        int setTwice = IslandLogic.ApplyClickThrough(setOnce, true);
        Assert.Equal(setOnce, setTwice);

        // Clearing twice == clearing once.
        int clearOnce  = IslandLogic.ApplyClickThrough(setOnce, false);
        int clearTwice = IslandLogic.ApplyClickThrough(clearOnce, false);
        Assert.Equal(clearOnce, clearTwice);

        // Round-trip set→clear lands exactly back on the input.
        Assert.Equal(others, clearOnce);
    }

    // ── IsInteractive: the single source of truth for the click-through-CLEARED (tappable) mode set ──
    // (Internal IslandMode can't ride a public [Theory] parameter — CS0051 — so cases are asserted inline.)

    [Fact]
    public void IsInteractive_Thinking_IsInteractive()
    {
        // The cancel affordance: tapping the Thinking pill cancels the in-flight turn, so the Thinking mode MUST
        // clear click-through or the tap never reaches the window (the "tap-to-stop was dead" lesson).
        Assert.True(IslandLogic.IsInteractive(IslandMode.Thinking));
    }

    [Fact]
    public void IsInteractive_IncludesEveryTappableMode()
    {
        Assert.True(IslandLogic.IsInteractive(IslandMode.Confirm));     // §12 Allow/Deny
        Assert.True(IslandLogic.IsInteractive(IslandMode.NowPlaying));  // expanded transport controls
        Assert.True(IslandLogic.IsInteractive(IslandMode.Speaking));    // tap-to-stop the reply
        Assert.True(IslandLogic.IsInteractive(IslandMode.Thinking));    // tap-to-cancel the turn
        Assert.True(IslandLogic.IsInteractive(IslandMode.Options));     // present_options rows
    }

    [Fact]
    public void IsInteractive_NonTappableModes_StayClickThrough()
    {
        // Everything not in the tappable set stays click-through (non-interactive) unless explicitly toggleable.
        Assert.False(IslandLogic.IsInteractive(IslandMode.Idle));
        Assert.False(IslandLogic.IsInteractive(IslandMode.Listening));
        Assert.False(IslandLogic.IsInteractive(IslandMode.NowPlayingCompact));
        Assert.False(IslandLogic.IsInteractive(IslandMode.Timer));
        Assert.False(IslandLogic.IsInteractive(IslandMode.Building));
        Assert.False(IslandLogic.IsInteractive(IslandMode.Status));
        Assert.False(IslandLogic.IsInteractive(IslandMode.Peek));
    }

    [Fact]
    public void IsInteractive_Toggleable_MakesLiveActivityCardsTappable()
    {
        // The mac-style timer↔now-playing toggle: the compact live-activity cards become tappable ONLY when
        // toggleable (a timer AND music both active), and never get swallowed when there is nothing to toggle.
        Assert.True(IslandLogic.IsInteractive(IslandMode.Timer, toggleable: true));
        Assert.True(IslandLogic.IsInteractive(IslandMode.NowPlayingCompact, toggleable: true));
        Assert.False(IslandLogic.IsInteractive(IslandMode.Timer, toggleable: false));
    }

    // ── StateToMode: direct AppState map, with confirm > now-playing(when Idle) > base precedence ──

    [Fact]
    public void StateToMode_DirectMap_WhenNoConfirmAndNoNowPlaying()
    {
        // The base map, with no extra signals: Idle→Idle, Listening→Listening, Processing→Thinking,
        // Speaking→Speaking. (Internal IslandMode can't ride through a public [Theory] parameter — CS0051 —
        // so each case is asserted inline.)
        static IslandMode Map(AppState s) => IslandLogic.StateToMode(s, hasNowPlaying: false, hasPendingConfirm: false);

        Assert.Equal(IslandMode.Idle,      Map(AppState.Idle));
        Assert.Equal(IslandMode.Listening, Map(AppState.Listening));
        Assert.Equal(IslandMode.Thinking,  Map(AppState.Processing));
        Assert.Equal(IslandMode.Speaking,  Map(AppState.Speaking));
    }

    [Theory]
    [InlineData(AppState.Idle)]
    [InlineData(AppState.Listening)]
    [InlineData(AppState.Processing)]
    [InlineData(AppState.Speaking)]
    public void StateToMode_Confirm_OutranksEverything(AppState state)
    {
        // Confirm wins regardless of base state OR now-playing.
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(state, hasNowPlaying: true,  hasPendingConfirm: true));
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(state, hasNowPlaying: false, hasPendingConfirm: true));
    }

    [Fact]
    public void StateToMode_NowPlaying_CompactWhenIdleAndNotHovered()
    {
        // Idle + something playing + pointer NOT on the island → the COMPACT pill (the at-rest face). The
        // ISLAND stays; it's the MOTE that sits out the at-rest media card (MoteVisibleFor) — per the owner:
        // the mascot must not squat on screen for a whole song; it comes back on hover.
        Assert.Equal(IslandMode.NowPlayingCompact,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false));
    }

    [Fact]
    public void StateToMode_NowPlaying_ExpandsWhenIdleAndHovered()
    {
        // Idle + something playing + pointer ON the island → the EXPANDED card (controls + scrubbable progress).
        Assert.Equal(IslandMode.NowPlaying,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, isHovered: true));
    }

    [Fact]
    public void StateToMode_NowPlaying_DoesNotOverrideActiveStates()
    {
        // When the agent is actively doing something, the base state wins over now-playing — even hovered.
        static IslandMode Map(AppState s) =>
            IslandLogic.StateToMode(s, hasNowPlaying: true, hasPendingConfirm: false, isHovered: true);

        Assert.Equal(IslandMode.Listening, Map(AppState.Listening));
        Assert.Equal(IslandMode.Thinking,  Map(AppState.Processing));
        Assert.Equal(IslandMode.Speaking,  Map(AppState.Speaking));
    }

    [Fact]
    public void StateToMode_Confirm_OutranksHoveredNowPlaying()
    {
        // A pending §12 confirm wins over the expanded (hovered) now-playing card too.
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: true, isHovered: true));
    }

    [Fact]
    public void StateToMode_Listening_AlwaysMapsToListening_FromAnyPriorOutcomeOrActivity()
    {
        // INVARIANT (the follow-up "no waveform" bug): when the mic re-opens for a hands-free FOLLOW-UP, the
        // companion is in AppState.Listening WHILE the just-finished turn's Done/Error outcome peek is still
        // live (and possibly media/timer/options too). Listening is an ACTIVE state and MUST win the fold so
        // the island shows the Listening waveform variant — never lingers on the prior Done/Error/now-playing
        // face. (The visual entry path then primes the waveform; this pins the MAPPING half of the invariant.)
        Assert.Equal(IslandMode.Listening, IslandLogic.StateToMode(
            AppState.Listening, hasNowPlaying: false, hasPendingConfirm: false, hasDonePeek: true));
        Assert.Equal(IslandMode.Listening, IslandLogic.StateToMode(
            AppState.Listening, hasNowPlaying: false, hasPendingConfirm: false, hasErrorPeek: true));
        // Even with EVERY non-confirm signal piled on, Listening still wins.
        Assert.Equal(IslandMode.Listening, IslandLogic.StateToMode(
            AppState.Listening, hasNowPlaying: true, hasPendingConfirm: false, isHovered: true,
            hasTimer: true, hasBuild: true, hasOptions: true, hasStatus: true,
            hasDonePeek: true, hasErrorPeek: true));
        // Only a §12 confirm (a response is required) outranks the active Listening state.
        Assert.Equal(IslandMode.Confirm, IslandLogic.StateToMode(
            AppState.Listening, hasNowPlaying: false, hasPendingConfirm: true, hasDonePeek: true));
    }

    [Fact]
    public void StateToMode_Idle_NoNowPlaying_IsIdle()
    {
        Assert.Equal(IslandMode.Idle,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false));
    }

    // ── StateToMode: the hover peek fills ONLY the empty idle slot; every real signal outranks it ──

    [Fact]
    public void StateToMode_HoverPeek_ShownOnlyWhenIdle_AndNothingElse()
    {
        // Hidden-idle + pointer in the notch band → the minimal peek pill.
        Assert.Equal(IslandMode.Peek,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false, hasHoverPeek: true));
    }

    [Fact]
    public void StateToMode_HoverPeek_DoesNotOverrideNowPlaying()
    {
        // Idle + media playing → the now-playing experience wins over a hover peek (the peek only fills the
        // EMPTY idle slot). Not hovered → compact pill; hovered → expanded card. The peek never shows here.
        Assert.Equal(IslandMode.NowPlayingCompact,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, hasHoverPeek: true));
        Assert.Equal(IslandMode.NowPlaying,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, hasHoverPeek: true, isHovered: true));
    }

    [Fact]
    public void StateToMode_HoverPeek_DoesNotOverrideConfirm()
    {
        // A pending §12 confirm always wins, even with a hover peek active.
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: true, hasHoverPeek: true));
    }

    [Fact]
    public void StateToMode_HoverPeek_DoesNotOverrideActiveStates()
    {
        // While the agent is actively listening/thinking/speaking, the base state wins over a hover peek.
        static IslandMode Map(AppState s) =>
            IslandLogic.StateToMode(s, hasNowPlaying: false, hasPendingConfirm: false, hasHoverPeek: true);

        Assert.Equal(IslandMode.Listening, Map(AppState.Listening));
        Assert.Equal(IslandMode.Thinking,  Map(AppState.Processing));
        Assert.Equal(IslandMode.Speaking,  Map(AppState.Speaking));
    }

    [Fact]
    public void StateToMode_HoverPeekDefault_PreservesLegacyIdleBehavior()
    {
        // The hasHoverPeek default (false) must leave the original 3-arg behavior untouched.
        Assert.Equal(IslandMode.Idle,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false));
    }

    // ── StateToMode: the live timer/countdown card + tap-to-toggle with now-playing ──

    [Fact]
    public void StateToMode_Timer_ShownWhenIdleAndTimerActive()
    {
        Assert.Equal(IslandMode.Timer,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false, hasTimer: true));
    }

    [Fact]
    public void StateToMode_Timer_PrioritizedOverNowPlaying_ByDefault()
    {
        // Both a timer and music are active, idle, nothing selected yet → the time-sensitive timer wins by default.
        Assert.Equal(IslandMode.Timer,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, hasTimer: true));
    }

    [Fact]
    public void StateToMode_TapToggle_FlipsBetweenTimerAndNowPlaying()
    {
        // Default (nowPlayingSelected=false) → timer; tapped (true) → now-playing (compact, not hovered).
        Assert.Equal(IslandMode.Timer,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, hasTimer: true, nowPlayingSelected: false));
        Assert.Equal(IslandMode.NowPlayingCompact,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, hasTimer: true, nowPlayingSelected: true));
        // When the now-playing card is the selected one AND hovered, it expands.
        Assert.Equal(IslandMode.NowPlaying,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, isHovered: true, hasTimer: true, nowPlayingSelected: true));
    }

    [Fact]
    public void StateToMode_Timer_DoesNotOverrideActiveStatesOrConfirm()
    {
        // While actively listening/thinking/speaking, the base state wins over the timer card.
        static IslandMode Map(AppState s) =>
            IslandLogic.StateToMode(s, hasNowPlaying: false, hasPendingConfirm: false, hasTimer: true);
        Assert.Equal(IslandMode.Listening, Map(AppState.Listening));
        Assert.Equal(IslandMode.Thinking,  Map(AppState.Processing));
        Assert.Equal(IslandMode.Speaking,  Map(AppState.Speaking));
        // A pending confirm outranks the timer too.
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: true, hasTimer: true));
    }

    [Fact]
    public void StateToMode_Timer_DefaultsOff_PreservesLegacyBehavior()
    {
        // With hasTimer defaulted false, every prior case is unchanged.
        Assert.Equal(IslandMode.Idle,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false));
        Assert.Equal(IslandMode.NowPlayingCompact,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false));
    }

    // ── StateToMode: the live "building…" card (a running delegated build) ──

    [Fact]
    public void StateToMode_Building_ShownWhenIdleAndBuildRunning()
    {
        Assert.Equal(IslandMode.Building,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false, hasBuild: true));
    }

    [Fact]
    public void StateToMode_Building_OutranksTimerAndNowPlaying_WhileRunning()
    {
        // A running build takes the idle slot over BOTH idle live-activities (it's a rare, user-initiated op).
        Assert.Equal(IslandMode.Building,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false,
                isHovered: true, hasTimer: true, nowPlayingSelected: true, hasBuild: true));
    }

    [Theory]
    [InlineData(AppState.Listening)]
    [InlineData(AppState.Processing)]
    [InlineData(AppState.Speaking)]
    public void StateToMode_Building_DoesNotOverrideActiveStatesOrConfirm(AppState state)
    {
        // Active agent states still win (you're interacting)…
        Assert.NotEqual(IslandMode.Building,
            IslandLogic.StateToMode(state, hasNowPlaying: false, hasPendingConfirm: false, hasBuild: true));
        // …and a pending confirm outranks even a running build.
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: true, hasBuild: true));
    }

    [Fact]
    public void StateToMode_Building_DefaultsOff_PreservesLegacyBehavior()
    {
        // With hasBuild defaulted false, the timer/now-playing precedence is unchanged.
        Assert.Equal(IslandMode.Timer,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, hasTimer: true));
    }

    // ── StateToMode: the present_options choice card ──

    [Fact]
    public void StateToMode_Options_ShownWhenIdleAndPending()
    {
        Assert.Equal(IslandMode.Options,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false, hasOptions: true));
    }

    [Fact]
    public void StateToMode_Options_OutranksAllAmbientIdleCards()
    {
        // A pending choice needs a response → it beats build, timer, and now-playing while idle.
        Assert.Equal(IslandMode.Options,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false,
                isHovered: true, hasTimer: true, nowPlayingSelected: true, hasBuild: true, hasOptions: true));
    }

    [Theory]
    [InlineData(AppState.Listening)]
    [InlineData(AppState.Processing)]
    [InlineData(AppState.Speaking)]
    public void StateToMode_Options_YieldsToActiveStatesAndConfirm(AppState state)
    {
        // While you're interacting (answering), the active state wins…
        Assert.NotEqual(IslandMode.Options,
            IslandLogic.StateToMode(state, hasNowPlaying: false, hasPendingConfirm: false, hasOptions: true));
        // …and a §12 confirm outranks even a pending choice.
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: true, hasOptions: true));
    }

    [Fact]
    public void StateToMode_Options_DefaultsOff_PreservesLegacyBehavior()
    {
        // With hasOptions defaulted false, the build/timer/now-playing precedence is unchanged.
        Assert.Equal(IslandMode.Building,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false, hasTimer: true, hasBuild: true));
    }

    // ── IsInNotchBand: pure top-center hit-test (physical px in, DIP band geometry scaled by DPI) ──

    // A 1920×1080 work area at the origin, a 560-DIP strip, an 8-DIP band. Centered at x=960; the band spans
    // x∈[680,1240], y∈[0,8] at 100% DPI.
    private static readonly System.Drawing.Rectangle WorkArea1080 = new(0, 0, 1920, 1080);

    [Fact]
    public void IsInNotchBand_DeadCenterTop_IsInside()
    {
        Assert.True(IslandLogic.IsInNotchBand(960, 0, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
        // A couple of pixels down, still horizontally centered.
        Assert.True(IslandLogic.IsInNotchBand(960, 4, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
    }

    [Fact]
    public void IsInNotchBand_BelowBand_IsOutside()
    {
        // y just past the 8px band bottom.
        Assert.False(IslandLogic.IsInNotchBand(960, 9, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
        // Far down the screen, dead center horizontally.
        Assert.False(IslandLogic.IsInNotchBand(960, 540, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
    }

    [Fact]
    public void IsInNotchBand_LeftOrRightOfStrip_IsOutside()
    {
        // Band x∈[680,1240]; just outside each edge at the very top.
        Assert.False(IslandLogic.IsInNotchBand(679, 0, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
        Assert.False(IslandLogic.IsInNotchBand(1241, 0, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
        // Top-left corner of the screen (the OverlayWindow's dot home) is well outside the centered strip.
        Assert.False(IslandLogic.IsInNotchBand(0, 0, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
    }

    [Fact]
    public void IsInNotchBand_StripEdges_AreInclusive()
    {
        // The exact strip edges (x=680 and x=1240) count as inside.
        Assert.True(IslandLogic.IsInNotchBand(680, 0, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
        Assert.True(IslandLogic.IsInNotchBand(1240, 0, WorkArea1080, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
    }

    [Fact]
    public void IsInNotchBand_At150PercentDpi_ScalesBandToPhysicalPixels()
    {
        // 1920×1080 logical at 150% → 2880×1620 physical work area. Center x = 1440. The band is the 560-DIP
        // strip × 1.5 = 840px wide → x∈[1020,1860]; the 8-DIP height × 1.5 = 12px → y∈[0,12].
        var workArea = new System.Drawing.Rectangle(0, 0, 2880, 1620);

        Assert.True(IslandLogic.IsInNotchBand(1440, 0,  workArea, dpiScale: 1.5, stripWidthDip: 560, bandHeightDip: 8));
        Assert.True(IslandLogic.IsInNotchBand(1440, 12, workArea, dpiScale: 1.5, stripWidthDip: 560, bandHeightDip: 8));
        // y past the scaled 12px band, and x past the scaled 840px-wide strip, are outside.
        Assert.False(IslandLogic.IsInNotchBand(1440, 13,   workArea, dpiScale: 1.5, stripWidthDip: 560, bandHeightDip: 8));
        Assert.False(IslandLogic.IsInNotchBand(1861, 0,    workArea, dpiScale: 1.5, stripWidthDip: 560, bandHeightDip: 8));
    }

    [Fact]
    public void IsInNotchBand_RespectsNonZeroWorkAreaOrigin()
    {
        // A taskbar-offset / secondary work area at 100% DPI: origin (100, 40), 1280×960. Center x = 100 + 640 = 740;
        // the 560-DIP band spans x∈[460,1020], y∈[40,48].
        var workArea = new System.Drawing.Rectangle(100, 40, 1280, 960);

        Assert.True(IslandLogic.IsInNotchBand(740, 40, workArea, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
        // The band hugs the work-area TOP (y=40), so a point at the screen's y=0 (above the work area) is outside.
        Assert.False(IslandLogic.IsInNotchBand(740, 0, workArea, dpiScale: 1.0, stripWidthDip: 560, bandHeightDip: 8));
    }

    [Fact]
    public void IsInNotchBand_NonPositiveDpi_IsOutside()
    {
        // Defensive: a bogus DPI scale never reveals the island.
        Assert.False(IslandLogic.IsInNotchBand(960, 0, WorkArea1080, dpiScale: 0.0, stripWidthDip: 560, bandHeightDip: 8));
    }

    // ── IsInPillRect: pure hit-test of the cursor against the CURRENT centered pill rectangle ──

    [Fact]
    public void IsInPillRect_InsideTheCenteredRect_IsInside()
    {
        // A 300×60-DIP pill centered over the 1920-wide work area (center x=960) at 100% DPI, hugging the top
        // (topMargin 0). The rect spans x∈[810,1110], y∈[0,60].
        Assert.True(IslandLogic.IsInPillRect(
            960, 30, WorkArea1080, dpiScale: 1.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
        // Near a corner but still inside.
        Assert.True(IslandLogic.IsInPillRect(
            820, 55, WorkArea1080, dpiScale: 1.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
    }

    [Fact]
    public void IsInPillRect_OutsideHorizontallyOrVertically_IsOutside()
    {
        // Just left/right of the x∈[810,1110] band, and just below the 60px-tall rect.
        Assert.False(IslandLogic.IsInPillRect(
            809, 30, WorkArea1080, dpiScale: 1.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
        Assert.False(IslandLogic.IsInPillRect(
            1111, 30, WorkArea1080, dpiScale: 1.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
        Assert.False(IslandLogic.IsInPillRect(
            960, 61, WorkArea1080, dpiScale: 1.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
    }

    [Fact]
    public void IsInPillRect_Edges_AreInclusive()
    {
        // The exact rect edges count as inside (so a cursor resting on the pill border keeps the card open).
        Assert.True(IslandLogic.IsInPillRect(
            810, 0, WorkArea1080, dpiScale: 1.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
        Assert.True(IslandLogic.IsInPillRect(
            1110, 60, WorkArea1080, dpiScale: 1.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
    }

    [Fact]
    public void IsInPillRect_ScalesWithDpi()
    {
        // 1920×1080 logical at 150% → 2880×1620 physical, center x=1440. A 300-DIP pill × 1.5 = 450px wide →
        // x∈[1215,1665]; a 60-DIP height × 1.5 = 90px → y∈[0,90].
        var workArea = new System.Drawing.Rectangle(0, 0, 2880, 1620);
        Assert.True(IslandLogic.IsInPillRect(
            1440, 90, workArea, dpiScale: 1.5, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
        Assert.False(IslandLogic.IsInPillRect(
            1440, 91, workArea, dpiScale: 1.5, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
        Assert.False(IslandLogic.IsInPillRect(
            1666, 0, workArea, dpiScale: 1.5, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
    }

    [Fact]
    public void IsInPillRect_RespectsTopMargin_AndNonZeroOrigin()
    {
        // Work area origin (100,40), 1280×960 at 100% DPI → center x=740. A 200-DIP pill seated 10 DIP below the
        // top: rect x∈[640,840], y∈[50,90].
        var workArea = new System.Drawing.Rectangle(100, 40, 1280, 960);
        Assert.True(IslandLogic.IsInPillRect(
            740, 50, workArea, dpiScale: 1.0, pillWidthDip: 200, pillHeightDip: 40, topMarginDip: 10));
        // Above the seated top (y=49 < 50) is outside.
        Assert.False(IslandLogic.IsInPillRect(
            740, 49, workArea, dpiScale: 1.0, pillWidthDip: 200, pillHeightDip: 40, topMarginDip: 10));
    }

    [Fact]
    public void IsInPillRect_DefensiveInputs_AreOutside()
    {
        // Bogus DPI / zero-size pill (the collapsed seed before it grows) never counts as a hover hit.
        Assert.False(IslandLogic.IsInPillRect(
            960, 0, WorkArea1080, dpiScale: 0.0, pillWidthDip: 300, pillHeightDip: 60, topMarginDip: 0));
        Assert.False(IslandLogic.IsInPillRect(
            960, 0, WorkArea1080, dpiScale: 1.0, pillWidthDip: 0, pillHeightDip: 0, topMarginDip: 0));
    }

    // ── ComputeTopCenter: DPI-aware top-center on the primary work area ──

    [Fact]
    public void ComputeTopCenter_At100PercentDpi_CentersHorizontally()
    {
        // 1920×1080 work area at the origin, 560-wide island, 12 DIP top margin.
        var workArea = new System.Drawing.Rectangle(0, 0, 1920, 1080);

        var (left, top) = IslandLogic.ComputeTopCenter(workArea, dpiScale: 1.0, islandWidthDip: 560, topMarginDip: 12);

        Assert.Equal((1920 - 560) / 2.0, left, precision: 6); // 680
        Assert.Equal(12.0, top, precision: 6);
    }

    [Fact]
    public void ComputeTopCenter_At150PercentDpi_ConvertsWorkAreaToDips()
    {
        // The OS reports the work area in PHYSICAL pixels: a 1920×1080 logical desktop at 150% scale is
        // 2880×1620 px. After dividing by 1.5 the centering math operates in DIPs, so the island lands at
        // the same logical position as the 100% case.
        var workArea = new System.Drawing.Rectangle(0, 0, 2880, 1620);

        var (left, top) = IslandLogic.ComputeTopCenter(workArea, dpiScale: 1.5, islandWidthDip: 560, topMarginDip: 12);

        // workWidthDip = 2880 / 1.5 = 1920 → left = (1920 - 560) / 2 = 680.
        Assert.Equal(680.0, left, precision: 6);
        Assert.Equal(12.0, top, precision: 6);
    }

    [Fact]
    public void ComputeTopCenter_RespectsNonZeroWorkAreaOrigin()
    {
        // A secondary-positioned / taskbar-offset work area at 100% DPI: origin (100, 40), 1280×960.
        var workArea = new System.Drawing.Rectangle(100, 40, 1280, 960);

        var (left, top) = IslandLogic.ComputeTopCenter(workArea, dpiScale: 1.0, islandWidthDip: 560, topMarginDip: 12);

        // left = workLeft + (workWidth - islandWidth) / 2 = 100 + (1280 - 560)/2 = 100 + 360 = 460.
        Assert.Equal(460.0, left, precision: 6);
        // top = workTop + margin = 40 + 12 = 52.
        Assert.Equal(52.0, top, precision: 6);
    }

    // ── StateToMode: the transient DONE / ERROR outcome peeks (the design sheet's beats) ──

    [Fact]
    public void StateToMode_DonePeek_TakesTheIdleSlot_AndExpiresOutOfTheFold()
    {
        // A just-finished turn shows the Done beat over the ambient cards (status/build/timer/now-playing)…
        Assert.Equal(IslandMode.Done,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false,
                hasTimer: true, hasBuild: true, hasStatus: true, hasDonePeek: true));
        // …and once the peek expires the fold is exactly what it would have been.
        Assert.Equal(IslandMode.Building,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: true, hasPendingConfirm: false,
                hasTimer: true, hasBuild: true, hasDonePeek: false));
    }

    [Fact]
    public void StateToMode_ErrorPeek_OutranksDone_ButLosesToOptionsConfirmAndActiveStates()
    {
        // Both fire in the same instant → the user needs the failure, not the party.
        Assert.Equal(IslandMode.Error,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false,
                hasDonePeek: true, hasErrorPeek: true));
        // A pending choice still wins (it needs a response; the peek can expire unseen).
        Assert.Equal(IslandMode.Options,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: false,
                hasOptions: true, hasErrorPeek: true));
        // Confirm and the active agent states outrank every peek.
        Assert.Equal(IslandMode.Confirm,
            IslandLogic.StateToMode(AppState.Idle, hasNowPlaying: false, hasPendingConfirm: true, hasErrorPeek: true));
        Assert.Equal(IslandMode.Listening,
            IslandLogic.StateToMode(AppState.Listening, hasNowPlaying: false, hasPendingConfirm: false,
                hasDonePeek: true, hasErrorPeek: true));
    }

    // ── WorkFace: the Mote face the Thinking slot wears while a tool runs ──

    [Theory]
    [InlineData("create_skill", Axon.MoteLab.MoteState.WritingSkill)]
    [InlineData("update_skill", Axon.MoteLab.MoteState.WritingSkill)]
    [InlineData("delete_skill", Axon.MoteLab.MoteState.WritingSkill)]
    [InlineData("launch_app", Axon.MoteLab.MoteState.Acting)]
    [InlineData("web_search", Axon.MoteLab.MoteState.Acting)]
    public void WorkFace_SkillToolsWriteSkill_EverythingElseActs(string tool, Axon.MoteLab.MoteState expected)
        => Assert.Equal(expected, IslandLogic.WorkFace(tool));

    // ── AppBadgeTarget: which app a tool call acts on (drives the Mote's app-icon badge) ──

    [Theory]
    [InlineData("launch_app", """{"app":"spotify"}""", "spotify")]
    [InlineData("launch_app", """{"app":"C:\\Tools\\foo.exe","args":"-x"}""", "C:\\Tools\\foo.exe")]
    [InlineData("close_app", """{"process":"notepad"}""", "notepad")]
    [InlineData("spotify_play", """{"query":"lofi"}""", "spotify")]
    [InlineData("spotify_pause", null, "spotify")]
    public void AppBadgeTarget_ExtractsTheActedOnApp(string tool, string? args, string expected)
        => Assert.Equal(expected, IslandLogic.AppBadgeTarget(tool, args));

    [Theory]
    [InlineData("launch_app", null)]                          // no args → nothing to extract
    [InlineData("launch_app", "not json at all")]             // malformed → no badge, never a throw
    [InlineData("launch_app", """{"app":"  "}""")]            // blank target
    [InlineData("launch_app", """{"app":42}""")]              // wrong type
    [InlineData("focus_window", """{"title":"Spotify"}""")]   // window titles don't identify apps
    [InlineData("write_file", """{"path":"a.txt"}""")]        // non-app tool
    [InlineData("", """{"app":"x"}""")]                       // empty tool name
    public void AppBadgeTarget_ReturnsNull_WhenNoNameableApp(string tool, string? args)
        => Assert.Null(IslandLogic.AppBadgeTarget(tool, args));
}
