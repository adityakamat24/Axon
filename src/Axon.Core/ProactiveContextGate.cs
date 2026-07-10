using System.Runtime.InteropServices;

namespace Axon.Core;

/// <summary>
/// OS-signal proactive suppression gate (workstream W9). <see cref="ProactivePolicy"/> answers "is this the
/// kind of moment a nudge is ALLOWED to fire at all" (quiet hours / dedup / rate-limit / mute / daily budget)
/// — a purely CALENDAR/HISTORY question. This gate answers a different, complementary question: "is the user
/// looking at something RIGHT NOW that a foreground/voice interruption would clobber?" — Do Not Disturb /
/// Focus Assist, a full-screen app/game/presentation, a locked session, or input within the last few seconds
/// (still mid-keystroke). A proactive surface must pass BOTH gates.
///
/// <para><see cref="Decide"/> is the pure decision core — no I/O, every input a plain value — so the full
/// suppression matrix is unit-testable with zero OS dependency, mirroring <see cref="ProactivePolicy.Decide"/>'s
/// own style (same <see cref="ProactiveDecision"/> result type, so a caller can combine both decisions with
/// <see cref="Combine"/>).</para>
///
/// <para><see cref="DecideLive"/> is the ONLY member that touches the OS (SHQueryUserNotificationState +
/// <see cref="Win32.GetIdleMilliseconds"/>) and it FAILS OPEN on any P/Invoke failure — logs the reason and
/// treats the failed signal as "clear" — so a broken read can never permanently silence every proactive
/// surface. Session-lock state is tracked separately as a plain settable flag (<see cref="IsSessionLocked"/>)
/// rather than this class owning a <c>Microsoft.Win32.SystemEvents.SessionSwitch</c> subscription itself:
/// Axon.Core is referenced by every project (including ones built without the WPF/WinForms desktop targets),
/// so it must never take a dependency on that surface — only the WPF host (which already references it, see
/// <c>IslandWindow.xaml.cs</c>'s <c>SystemEvents.DisplaySettingsChanged</c> subscription) needs to keep this
/// flag current (see <c>Axon.ProactiveService</c>'s constructor wiring).</para>
/// </summary>
public static class ProactiveContextGate
{
    /// <summary>
    /// True while the Windows session is locked. Defaults to false (unlocked) so a host that never wires up a
    /// <c>SystemEvents.SessionSwitch</c> handler never falsely suppresses every proactive surface. Set by the
    /// WPF host's SessionLock/SessionUnlock handler — see <c>Axon.ProactiveService</c>.
    /// </summary>
    public static bool IsSessionLocked { get; set; }

    /// <summary>
    /// Pure decision — see the class doc for the DND/fullscreen/idle rationale. Checked in this order (first
    /// suppressing reason wins, matching <see cref="ProactivePolicy.Decide"/>'s "first gate wins" style):
    /// locked → Focus Assist/DND → fullscreen/presentation → recent input. Each check is individually
    /// switchable via its own <c>respect*</c>/<c>suppress*</c> flag (<see cref="AppSettings"/>), so a user who
    /// wants proactive surfaces even during a locked session (unusual, but their choice) can turn that one
    /// check off without losing the others.
    /// </summary>
    /// <param name="suppressWhileLocked">Suppress while <paramref name="isLocked"/> is true.</param>
    /// <param name="isLocked">Current session-lock state.</param>
    /// <param name="respectFocusAssist">Suppress while <paramref name="focusAssistBusy"/> is true.</param>
    /// <param name="focusAssistBusy">Windows Focus Assist / quiet-hours is currently active.</param>
    /// <param name="respectFullscreen">Suppress while <paramref name="fullscreenBusy"/> is true.</param>
    /// <param name="fullscreenBusy">A full-screen app, an exclusive-mode game, or presentation mode is active.</param>
    /// <param name="idleSeconds">Seconds since the last keyboard/mouse input, system-wide.</param>
    /// <param name="minIdleSeconds">Suppress when <paramref name="idleSeconds"/> is below this — the user is
    /// still mid-task. 0 or negative disables this check entirely.</param>
    public static ProactiveDecision Decide(
        bool suppressWhileLocked, bool isLocked,
        bool respectFocusAssist, bool focusAssistBusy,
        bool respectFullscreen, bool fullscreenBusy,
        double idleSeconds, int minIdleSeconds)
    {
        if (suppressWhileLocked && isLocked) return new(false, "session locked");
        if (respectFocusAssist && focusAssistBusy) return new(false, "focus assist / do not disturb");
        if (respectFullscreen && fullscreenBusy) return new(false, "fullscreen / presentation");
        if (minIdleSeconds > 0 && idleSeconds < minIdleSeconds) return new(false, "user active");
        return new(true, "ok");
    }

    /// <summary>
    /// Combines a <see cref="ProactivePolicy"/> taste decision with this gate's context decision: BOTH must
    /// surface for the combined result to surface. Whichever decision blocks first wins the reason (checked in
    /// the order given — pass the taste decision first so its more specific reasons — quiet hours, dedup,
    /// mute, budget — take precedence when both would block).
    /// </summary>
    public static ProactiveDecision Combine(ProactiveDecision policy, ProactiveDecision context) =>
        !policy.Surface ? policy : !context.Surface ? context : policy;

    /// <summary>
    /// Live-read convenience entry point: pulls <see cref="IsSessionLocked"/> plus a fresh
    /// <see cref="ReadNotificationState"/> + <see cref="ReadIdleSeconds"/> and calls <see cref="Decide"/>. This
    /// is the ONLY member that touches the OS; every read inside fails open (never contributes to suppression
    /// on a P/Invoke failure).
    /// </summary>
    public static ProactiveDecision DecideLive(
        bool suppressWhileLocked, bool respectFocusAssist, bool respectFullscreen, int minIdleSeconds)
    {
        (bool focusAssistBusy, bool fullscreenBusy) = ReadNotificationState();
        double idleSeconds = ReadIdleSeconds();
        return Decide(
            suppressWhileLocked, IsSessionLocked,
            respectFocusAssist, focusAssistBusy,
            respectFullscreen, fullscreenBusy,
            idleSeconds, minIdleSeconds);
    }

    // ── Live OS-signal reads (fail-open) ────────────────────────────────────────────────────────────────────

    /// <summary>Mirrors the Win32 <c>QUERY_USER_NOTIFICATION_STATE</c> enum (shell32.dll).</summary>
    private enum Quns
    {
        NotPresent = 1,           // screensaver / locked / a non-active fast-user-switch session
        Busy = 2,                 // a full-screen (non-D3D) app is running
        RunningD3dFullScreen = 3, // a full-screen exclusive-mode Direct3D app (a game) is running
        PresentationMode = 4,     // the user turned on Windows presentation settings
        AcceptsNotifications = 5, // none of the other states — notifications may be freely sent
        QuietTime = 6,            // Focus Assist / Windows Quiet Hours is active
        App = 7,                  // a full-screen Windows Store app is running but still accepts notifications
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out Quns state);

    /// <summary>
    /// Reads the current DND/fullscreen state via ONE <c>SHQueryUserNotificationState</c> call. Maps
    /// <see cref="Quns.QuietTime"/> (Focus Assist) to <c>FocusAssistBusy</c>; <see cref="Quns.Busy"/>,
    /// <see cref="Quns.RunningD3dFullScreen"/>, <see cref="Quns.PresentationMode"/>, and
    /// <see cref="Quns.NotPresent"/> (screensaver/lock/fast-user-switch — a screensaver is exactly as
    /// interruption-hostile as a full-screen app) to <c>FullscreenBusy</c>. Fails open to
    /// <c>(false, false)</c> on a non-S_OK HRESULT or any P/Invoke exception, logging the reason.
    /// </summary>
    internal static (bool FocusAssistBusy, bool FullscreenBusy) ReadNotificationState()
    {
        try
        {
            int hr = SHQueryUserNotificationState(out Quns state);
            if (hr != 0) // S_OK
            {
                Logger.Log($"[ProactiveGate] SHQueryUserNotificationState failed (hr=0x{hr:X8}) — failing open");
                return (false, false);
            }
            bool focusAssist = state == Quns.QuietTime;
            bool fullscreen = state is Quns.Busy or Quns.RunningD3dFullScreen or Quns.PresentationMode or Quns.NotPresent;
            return (focusAssist, fullscreen);
        }
        catch (Exception ex)
        {
            Logger.Log($"[ProactiveGate] SHQueryUserNotificationState threw ({ex.Message}) — failing open");
            return (false, false);
        }
    }

    /// <summary>
    /// Seconds since the last keyboard/mouse input, via <see cref="Win32.GetIdleMilliseconds"/> — a call that
    /// itself never throws and returns 0 when the underlying <c>GetLastInputInfo</c> fails (its own documented
    /// "0 if unavailable" sentinel). This gate is consulted on a roughly per-minute cadence, not per-keystroke,
    /// so an EXACT 0ms reading is for all practical purposes only ever the failure sentinel — treated as
    /// "unavailable" and reported as effectively infinite idle time so the recent-input check never suppresses
    /// on a broken read (fail open). A genuine unexpected exception is caught the same way.
    /// </summary>
    internal static double ReadIdleSeconds()
    {
        try
        {
            long ms = Win32.GetIdleMilliseconds();
            if (ms <= 0) return double.MaxValue; // sentinel: unavailable → fail open
            return ms / 1000.0;
        }
        catch (Exception ex)
        {
            Logger.Log($"[ProactiveGate] idle read failed ({ex.Message}) — failing open");
            return double.MaxValue;
        }
    }
}
