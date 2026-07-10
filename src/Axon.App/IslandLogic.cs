using Axon.Core;

namespace Axon;

/// <summary>
/// The display mode the Dynamic Island renders. Distinct from <see cref="AppState"/> because the island
/// surfaces presence the raw agent state does not carry: a §12 confirmation chip, and a Spotify now-playing
/// card shown while the agent is otherwise idle. <see cref="IslandLogic.StateToMode"/> folds those extra
/// signals onto the base state with a fixed precedence.
/// </summary>
internal enum IslandMode
{
    Idle,
    Listening,
    Thinking,
    Speaking,
    /// <summary>
    /// The COMPACT now-playing pill: a small footprint (album art + a tiny equalizer) shown whenever media is
    /// playing and the pointer is NOT near the island. It is the at-rest face of the now-playing experience —
    /// hovering it expands to the full <see cref="NowPlaying"/> card, and the pointer leaving collapses back to
    /// it after a short dwell. Like every non-Confirm mode it stays click-through (non-interactive).
    /// </summary>
    NowPlayingCompact,
    /// <summary>
    /// The EXPANDED now-playing card: album art + title/artist + a scrubbable progress bar with elapsed/total
    /// time + Previous/Play-Pause/Next controls. Shown ONLY while the pointer is hovering the island (the notch
    /// band or the pill itself) and media is playing; the pointer leaving collapses it back to
    /// <see cref="NowPlayingCompact"/> after a short linger. Click-through is cleared here (alongside Confirm) so
    /// the controls + progress receive the mouse.
    /// </summary>
    NowPlaying,
    /// <summary>
    /// A live COUNTDOWN card for an active timer/reminder: a clock glyph + the reminder text + the time
    /// remaining (e.g. "⏱ stretch — 0:47"), shown while the agent is idle. Like now-playing it is a background
    /// "live activity"; the active agent states and a pending confirm outrank it. When a timer AND now-playing
    /// are both active the user taps the pill to toggle which one is shown (the timer is selected by default,
    /// being time-sensitive).
    /// </summary>
    Timer,
    /// <summary>
    /// A live "building…" card for a running delegated build (Claude Code): a build glyph + the build name + the
    /// elapsed time / latest status (e.g. "🛠 teleprompter · 2:30"). Like the timer it is an idle "live activity",
    /// but because a build is a rare, user-initiated, time-bounded operation the user explicitly wants feedback on,
    /// it OUTRANKS the timer and now-playing cards while it runs, then yields back to them when it finishes. A
    /// pending confirm and the active agent states still outrank it.
    /// </summary>
    Building,
    /// <summary>
    /// An interactive CHOICE card (the <c>present_options</c> disambiguation primitive): a short question + a
    /// numbered, tappable list of candidates the user picks from by voice or by clicking. Shown while the agent is
    /// idle awaiting the pick; it outranks the ambient idle cards (build/timer/now-playing) because a pending
    /// choice needs a response, but the active agent states (you're answering) and a §12 Confirm still win. Like
    /// Confirm, click-through is cleared so the rows receive the mouse.
    /// </summary>
    Options,
    /// <summary>
    /// A transient, auto-dismissing AMBIENT STATUS card ("While you were away: build finished · reminder fired"),
    /// shown for a few seconds when the user returns to an idle machine after a long input gap. Informational
    /// only (non-interactive, click-through stays on); a pending choice (Options) and everything above it outrank
    /// it, but it takes the idle slot over the ambient build/timer/now-playing cards while it shows — it is the
    /// freshest information on offer.
    /// </summary>
    Status,
    /// <summary>
    /// The design sheet's "DONE — task complete, back to calm" beat: a ~2s transient peek right after a turn
    /// finishes (Speaking → Idle) where the Mote does its happy hop with the green check beside a short
    /// "Task complete" line, then the island melts to the seed. Purely celebratory feedback — every real
    /// signal (confirm/active states/a pending choice) outranks it and it expires on its own.
    /// </summary>
    Done,
    /// <summary>
    /// The design sheet's "ERROR / BLOCKED — something's off" beat: a transient peek showing the Mote's red
    /// shudder + ! badge beside the short failure line whenever the companion surfaces an error. Expires on
    /// its own; outranked by confirm/active states/options, and it outranks the Done celebration when both
    /// fire in the same instant (the user needs the failure, not the party).
    /// </summary>
    Error,
    Confirm,
    /// <summary>
    /// The mac-style hover reveal: while the agent is otherwise hidden-idle (no confirm, no active state, no
    /// media), moving the pointer into the top-center notch band brings in a subtle minimal "peek" pill. It
    /// is the LOWEST-precedence mode — every real signal (Confirm/NowPlaying/Listening/Thinking/Speaking)
    /// outranks it — so a hover never fights a state-driven mode.
    /// </summary>
    Peek,
}

/// <summary>
/// PURE, WPF-free helpers for the Dynamic Island so the UI logic is unit-testable without a window.
/// Nothing here touches WPF, Win32, or the dispatcher — every method is a deterministic function of its
/// inputs. <see cref="IslandWindow"/> calls these from its (WPF-bound) members.
/// </summary>
internal static class IslandLogic
{
    /// <summary>
    /// Returns <paramref name="exStyle"/> with the <c>WS_EX_TRANSPARENT</c> (click-through) bit set when
    /// <paramref name="clickThrough"/> is true and cleared when false; ALL other extended-style bits are
    /// left untouched. The island keeps <c>WS_EX_LAYERED</c>/<c>WS_EX_NOACTIVATE</c> at all times and only
    /// toggles click-through, so this isolates that single bit.
    /// </summary>
    internal static int ApplyClickThrough(int exStyle, bool clickThrough)
        => clickThrough
            ? exStyle | Win32.WS_EX_TRANSPARENT
            : exStyle & ~Win32.WS_EX_TRANSPARENT;

    /// <summary>
    /// Folds the extra island signals onto the base <see cref="AppState"/> to pick the display mode, with a
    /// fixed precedence: a pending §12 confirmation wins over everything (<see cref="IslandMode.Confirm"/>);
    /// then the active agent states (Listening/Thinking/Speaking); then the transient turn-outcome peeks
    /// (<see cref="IslandMode.Error"/> / <see cref="IslandMode.Done"/> — the Mote's "task complete" /
    /// "something's off" beats from the design sheet); then, while the agent is Idle and something is playing,
    /// the now-playing experience — EXPANDED to the full <see cref="IslandMode.NowPlaying"/> card while the
    /// pointer hovers the island, COMPACT (<see cref="IslandMode.NowPlayingCompact"/>) otherwise; and finally,
    /// when nothing is playing, the mac-style hover reveal: only when the agent is genuinely hidden-idle
    /// (Idle, no confirm, no media) and the pointer is in the notch band does a minimal
    /// <see cref="IslandMode.Peek"/> pill show.
    ///
    /// <para>The two hover signals are deliberately distinct. <paramref name="isHovered"/> drives the
    /// now-playing compact↔expanded split (the pointer is in the notch band OR over the current pill);
    /// <paramref name="hasHoverPeek"/> is the lowest-precedence notch reveal that only fills the otherwise-empty
    /// Idle slot. All the extra signals default to <c>false</c>.</para>
    /// </summary>
    internal static IslandMode StateToMode(
        AppState state, bool hasNowPlaying, bool hasPendingConfirm,
        bool hasHoverPeek = false, bool isHovered = false,
        bool hasTimer = false, bool nowPlayingSelected = false,
        bool hasBuild = false, bool hasOptions = false,
        bool hasStatus = false, bool hasDonePeek = false, bool hasErrorPeek = false)
    {
        if (hasPendingConfirm)
            return IslandMode.Confirm;

        // An ACTIVE agent state wins over the idle "live activities" (options / build / timer / now-playing) — you're interacting.
        IslandMode baseMode = state switch
        {
            AppState.Listening  => IslandMode.Listening,
            AppState.Processing => IslandMode.Thinking,
            AppState.Speaking   => IslandMode.Speaking,
            _                   => IslandMode.Idle,
        };
        if (baseMode != IslandMode.Idle)
            return baseMode;

        // A pending choice (present_options) needs a response → it outranks the ambient idle cards below.
        if (hasOptions)
            return IslandMode.Options;

        // Turn-outcome peeks (a couple of seconds, then they expire): the Mote's ERROR shudder when something
        // failed, and the DONE hop + "task complete" beat when a turn just finished. Errors outrank the
        // celebration (if both fire, the user needs the failure), and both outrank the ambient idle cards —
        // they are the freshest signal there is.
        if (hasErrorPeek)
            return IslandMode.Error;
        if (hasDonePeek)
            return IslandMode.Done;

        // The transient "welcome back" status peek: the freshest info on offer takes the idle slot briefly
        // (it auto-dismisses in seconds), but never outranks a pending choice or an active state.
        if (hasStatus)
            return IslandMode.Status;

        // A running delegated build is a prominent, user-initiated, transient activity → it takes the idle slot
        // over the timer/now-playing cards while it runs, then yields back to them when it finishes.
        if (hasBuild)
            return IslandMode.Building;

        // Idle: surface the live activities. When BOTH a timer and now-playing are active, the timer shows by
        // default (it's time-sensitive); a pill tap flips to now-playing (nowPlayingSelected) and back.
        // Now-playing splits compact↔expanded on hover (its card carries controls); the timer card is a single
        // compact countdown.
        if (hasTimer && hasNowPlaying)
            return nowPlayingSelected
                ? (isHovered ? IslandMode.NowPlaying : IslandMode.NowPlayingCompact)
                : IslandMode.Timer;
        if (hasTimer)
            return IslandMode.Timer;
        if (hasNowPlaying)
            return isHovered ? IslandMode.NowPlaying : IslandMode.NowPlayingCompact;

        // Hover peek only fills the otherwise-empty Idle slot.
        if (hasHoverPeek)
            return IslandMode.Peek;

        return IslandMode.Idle;
    }

    /// <summary>
    /// PURE: is <paramref name="mode"/> INTERACTIVE — i.e. should click-through (<c>WS_EX_TRANSPARENT</c>) be
    /// CLEARED so the pill actually receives the mouse? A click/tap handler is useless if the window is
    /// click-through in that mode (the "tap-to-stop was dead because Speaking stayed click-through" lesson), so
    /// EVERY tappable mode must be listed here — this is the single source of truth for the click-through-cleared
    /// set, read by both <c>IslandWindow.ApplyMode</c> (to toggle the bit) and the tests.
    ///
    /// <list type="bullet">
    ///   <item><description><see cref="IslandMode.Confirm"/> — the §12 chip's Allow/Deny buttons.</description></item>
    ///   <item><description><see cref="IslandMode.NowPlaying"/> — the expanded card's transport controls + scrubber.</description></item>
    ///   <item><description><see cref="IslandMode.Speaking"/> — whole-pill tap-to-stop the spoken reply.</description></item>
    ///   <item><description><see cref="IslandMode.Thinking"/> — whole-pill tap-to-CANCEL while the model is
    ///     reasoning or a tool is running (the cancel affordance).</description></item>
    ///   <item><description><see cref="IslandMode.Options"/> — the present_options rows receive taps.</description></item>
    /// </list>
    ///
    /// <para><paramref name="toggleable"/> is the orthogonal mac-style timer↔now-playing tap-to-toggle case: the
    /// live-activity cards (<see cref="IslandMode.Timer"/> / <see cref="IslandMode.NowPlayingCompact"/>) are made
    /// tappable ONLY when a timer AND music are both active, so a tap flips between them without a tap being
    /// swallowed when there is nothing to toggle.</para>
    /// </summary>
    internal static bool IsInteractive(IslandMode mode, bool toggleable = false)
        => toggleable
        || mode is IslandMode.Confirm
                or IslandMode.NowPlaying
                or IslandMode.Speaking
                or IslandMode.Thinking
                or IslandMode.Options;

    /// <summary>
    /// Maps a tool name to the friendly running-action narration shown in the Thinking panel — the JARVIS-style
    /// "what I'm doing right now" line ("searching the web…", "putting it on screen…"). Curated lines cover the
    /// shipped tools; an MCP-bridged tool (Axon.Mcp's <c>mcp_&lt;server&gt;_&lt;tool&gt;</c> naming) gets a
    /// curated mapping for known method-name tails or a humanized generic fallback (see
    /// <see cref="FriendlyMcpOrGenericAction"/>) so it never narrates the literal wire name; ANY OTHER
    /// unknown/future tool falls back to narrating itself from its own name ("check_build" → "check build…")
    /// instead of a dead generic "Working…", so new tools feel alive the moment they're registered without
    /// touching this map.
    ///
    /// <para><paramref name="round"/> is the OPTIONAL 1-based round number of a multi-round turn; when given,
    /// it is appended as round context ("reading an email… (step 5)") so a long tool chain shows progress
    /// instead of looking stuck on one line. Omitted (the default) ⇒ output identical to before this
    /// parameter existed.</para>
    /// </summary>
    internal static string FriendlyAction(string toolName, int? round = null)
    {
        string action = FriendlyActionText(toolName);
        return round is int r ? $"{action} (step {r})" : action;
    }

    private static string FriendlyActionText(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return "Working…";
        return toolName switch
        {
            // Files
            "write_file"       => "writing a file…",
            "create_file"      => "creating a file…",
            "create_directory" => "creating a folder…",
            "move_file"        => "moving a file…",
            "rename_file"      => "renaming a file…",
            "copy_file"        => "copying a file…",
            "delete_file"      => "deleting a file…",
            "read_file"        => "reading a file…",
            "file_metadata"    => "checking a file…",
            "list_directory" or "list_files" => "looking through files…",
            "search_files"     => "searching your files…",
            // Web
            "web_search"       => "searching the web…",
            "read_url"         => "reading a page…",
            // Canvas + choices
            "show_view"        => "putting it on screen…",
            "close_view"       => "clearing the screen…",
            "present_options"  => "laying out choices…",
            // Apps + windows + system
            "launch_app"       => "launching an app…",
            "close_app"        => "closing an app…",
            "focus_window"     => "switching windows…",
            "close_window"     => "closing a window…",
            "minimize_window" or "maximize_window" => "arranging windows…",
            "enumerate_windows" or "list_processes" or "list_installed_apps" or "get_system_stats"
                               => "checking your system…",
            // Screen + input
            "look_at_screen"   => "looking at your screen…",
            "read_pdf"         => "reading a PDF…",
            "click_element"    => "clicking on screen…",
            "type_text"        => "typing…",
            "press_key"        => "pressing keys…",
            "scroll"           => "scrolling…",
            "set_clipboard" or "write_clipboard" => "copying to the clipboard…",
            "read_clipboard"   => "reading the clipboard…",
            // Time, reminders, memory
            "get_datetime"     => "checking the clock…",
            "set_reminder"     => "setting your reminder…",
            "cancel_reminder"  => "canceling a reminder…",
            "list_reminders"   => "checking your reminders…",
            "remember_fact"    => "noting that down…",
            "recall_memory"    => "thinking back…",
            "forget_facts"     => "forgetting that…",
            // Power tools — the slow paths get clear labels so they never look frozen
            "run_powershell"   => "running a script…",
            "delegate_build"   => "starting a build…",
            "create_skill"     => "creating a new skill…",
            "update_skill"     => "updating a skill…",
            "delete_skill"     => "removing a skill…",
            _ when toolName.StartsWith("spotify_", StringComparison.Ordinal) => "controlling Spotify…",
            _ => FriendlyMcpOrGenericAction(toolName),
        };
    }

    /// <summary>
    /// Curated method-name mapping for MCP-bridged tools, PLUS a humanized generic fallback for any other
    /// mcp_-prefixed tool, PLUS the plain self-narrating fallback for a non-MCP unknown tool (unchanged
    /// behavior from before this method existed). The curated tails are matched by suffix — independent of
    /// Axon.Mcp's <c>mcp_&lt;server&gt;_&lt;tool&gt;</c> prefixing (see McpToolBridge.SanitizeName) — so they
    /// fire whether or not the server segment is present.
    /// </summary>
    private static string FriendlyMcpOrGenericAction(string toolName)
    {
        if (toolName.EndsWith("search_gmail_messages", StringComparison.Ordinal)) return "searching your email…";
        if (toolName.EndsWith("get_gmail_message_content", StringComparison.Ordinal)) return "reading an email…";
        if (toolName.EndsWith("get_events", StringComparison.Ordinal)) return "checking your calendar…";

        if (toolName.StartsWith("mcp_", StringComparison.Ordinal))
        {
            // mcp_<server>_<tool...>: the server id has no reliably-positional boundary (it may itself contain
            // underscores, e.g. "google_workspace"), so we only ever drop the FIRST token after "mcp_" and
            // humanize the rest — an unknown MCP tool still narrates something sensible instead of ever
            // speaking the literal "mcp" wire prefix out loud.
            string tail = toolName["mcp_".Length..];
            int firstUnderscore = tail.IndexOf('_');
            string rest = firstUnderscore >= 0 ? tail[(firstUnderscore + 1)..] : tail;
            return string.IsNullOrEmpty(rest)
                ? "working with a connected app…"
                : rest.Replace('_', ' ') + "…";
        }

        // Smart fallback: a future non-MCP tool narrates itself from its snake_case name.
        return toolName.Replace('_', ' ') + "…";
    }

    /// <summary>
    /// PURE: the Mote face the Thinking slot wears while <paramref name="toolName"/> executes — the
    /// skill-builder tools read as the design sheet's WRITING SKILL ("building capability to help better"),
    /// everything else as ACTING ("taking action with intent").
    /// </summary>
    internal static Axon.MoteLab.MoteState WorkFace(string toolName) => toolName switch
    {
        "create_skill" or "update_skill" or "delete_skill" => Axon.MoteLab.MoteState.WritingSkill,
        _ => Axon.MoteLab.MoteState.Acting,
    };

    /// <summary>
    /// PURE: extracts the APP a tool call is acting on (for the island's app-icon badge beside the Mote) from
    /// the tool name + its raw input JSON, or null when the tool doesn't target a nameable app. Covers the
    /// app-control tools (<c>launch_app</c>'s "app", <c>close_app</c>'s "process") and the Spotify family
    /// (always Spotify). Window tools are skipped on purpose — a window TITLE doesn't identify an app reliably.
    /// Malformed/missing JSON returns null (badge simply doesn't show); a numeric close_app pid returns the
    /// digits, which the icon resolver then fails to resolve harmlessly.
    /// </summary>
    internal static string? AppBadgeTarget(string toolName, string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        if (toolName.StartsWith("spotify_", StringComparison.Ordinal)) return "spotify";

        string? prop = toolName switch
        {
            "launch_app" => "app",
            "close_app"  => "process",
            _            => null,
        };
        if (prop is null || string.IsNullOrWhiteSpace(argsJson)) return null;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(prop, out var v) &&
                v.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                string? s = v.GetString();
                return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            }
        }
        catch (System.Text.Json.JsonException) { /* malformed args → no badge */ }
        return null;
    }

    /// <summary>
    /// PURE hit-test for the mac-style hover reveal: is the pointer inside the top-center "notch" band?
    /// The band is the strip's pill-width strip, centered horizontally over the work area and hugging its top
    /// edge down to <paramref name="bandHeightDip"/>. All work-area / cursor inputs are PHYSICAL pixels (what
    /// <see cref="Axon.Core.Win32.GetCursorPos"/> and <c>Screen.WorkingArea</c> report); the DIP geometry
    /// (<paramref name="stripWidthDip"/>, <paramref name="bandHeightDip"/>) is scaled up by
    /// <paramref name="dpiScale"/> so the comparison happens entirely in physical-pixel space.
    /// </summary>
    /// <param name="cursorX">Cursor X in physical pixels (virtual-desktop coords).</param>
    /// <param name="cursorY">Cursor Y in physical pixels.</param>
    /// <param name="workAreaPx">The primary work-area rectangle, in physical pixels.</param>
    /// <param name="dpiScale">Physical pixels per DIP.</param>
    /// <param name="stripWidthDip">The notch band's width in DIPs (the pill strip width).</param>
    /// <param name="bandHeightDip">How far down from the top edge the band reaches, in DIPs.</param>
    internal static bool IsInNotchBand(
        int cursorX, int cursorY,
        System.Drawing.Rectangle workAreaPx,
        double dpiScale, double stripWidthDip, double bandHeightDip)
    {
        if (dpiScale <= 0) return false;

        double bandWidthPx  = stripWidthDip  * dpiScale;
        double bandHeightPx = bandHeightDip  * dpiScale;

        double centerX = workAreaPx.Left + workAreaPx.Width / 2.0;
        double halfBand = bandWidthPx / 2.0;

        bool inX = cursorX >= centerX - halfBand && cursorX <= centerX + halfBand;
        bool inY = cursorY >= workAreaPx.Top    && cursorY <= workAreaPx.Top + bandHeightPx;

        return inX && inY;
    }

    /// <summary>
    /// PURE hit-test: is the pointer inside the CURRENT pill's on-screen rectangle? Used (in addition to
    /// <see cref="IsInNotchBand"/>) to keep the now-playing card EXPANDED while the pointer is over the pill or
    /// its controls — moving from the notch down onto a button must not count as "left the island". The pill is
    /// centered horizontally over the work area and hugs its top edge (TopMarginDip ≈ 0), growing downward by
    /// its current DIP height; this models that rectangle and tests the cursor against it. Like
    /// <see cref="IsInNotchBand"/>, all cursor / work-area inputs are PHYSICAL pixels and the DIP pill geometry
    /// is scaled up by <paramref name="dpiScale"/> so the comparison happens entirely in physical-pixel space.
    /// </summary>
    /// <param name="cursorX">Cursor X in physical pixels (virtual-desktop coords).</param>
    /// <param name="cursorY">Cursor Y in physical pixels.</param>
    /// <param name="workAreaPx">The primary work-area rectangle, in physical pixels.</param>
    /// <param name="dpiScale">Physical pixels per DIP.</param>
    /// <param name="pillWidthDip">The pill's current width in DIPs.</param>
    /// <param name="pillHeightDip">The pill's current height in DIPs.</param>
    /// <param name="topMarginDip">How far below the work-area top edge the pill is seated, in DIPs.</param>
    internal static bool IsInPillRect(
        int cursorX, int cursorY,
        System.Drawing.Rectangle workAreaPx,
        double dpiScale, double pillWidthDip, double pillHeightDip, double topMarginDip)
    {
        if (dpiScale <= 0 || pillWidthDip <= 0 || pillHeightDip <= 0) return false;

        double pillWidthPx  = pillWidthDip  * dpiScale;
        double pillHeightPx = pillHeightDip * dpiScale;
        double topMarginPx  = topMarginDip  * dpiScale;

        double centerX = workAreaPx.Left + workAreaPx.Width / 2.0;
        double halfPill = pillWidthPx / 2.0;
        double topPx    = workAreaPx.Top + topMarginPx;

        bool inX = cursorX >= centerX - halfPill && cursorX <= centerX + halfPill;
        bool inY = cursorY >= topPx              && cursorY <= topPx + pillHeightPx;

        return inX && inY;
    }

    /// <summary>
    /// Computes the DPI-aware top-center placement (in WPF device-independent units) for an island of width
    /// <paramref name="islandWidthDip"/> over the primary <paramref name="workAreaPx"/> (physical pixels).
    /// The work-area rectangle is converted to DIPs via <paramref name="dpiScale"/>, the strip is centered
    /// horizontally on it, and seated <paramref name="topMarginDip"/> below its top edge. Returns the
    /// (Left, Top) a WPF window should be positioned at.
    /// </summary>
    internal static (double left, double top) ComputeTopCenter(
        System.Drawing.Rectangle workAreaPx, double dpiScale, double islandWidthDip, double topMarginDip)
    {
        double workLeftDip  = workAreaPx.Left  / dpiScale;
        double workTopDip   = workAreaPx.Top   / dpiScale;
        double workWidthDip = workAreaPx.Width / dpiScale;

        double left = workLeftDip + (workWidthDip - islandWidthDip) / 2.0;
        double top  = workTopDip + topMarginDip;
        return (left, top);
    }
}
