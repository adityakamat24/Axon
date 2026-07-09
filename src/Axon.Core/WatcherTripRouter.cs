namespace Axon.Core;

/// <summary>
/// Routes a single tripped watcher's outcome — react (a full paid §12 LLM turn) vs a silent widget refresh vs
/// the spoken build-announce fallback — through ONE shared <see cref="ProactiveDecision"/>, so the react branch
/// can no longer bypass the SAME mute/rate-limit/daily-budget gate the spoken announcement already respects.
///
/// <para>Before this existed, a watcher's REACT ran unconditionally before any proactive-taste gate: a standing
/// watcher could re-trip every cooldown and re-run its (paid) react turn indefinitely — up to ~1440 unbudgeted
/// calls/day. Extracted out of the App.xaml.cs composition root (delegate-driven, mirroring how
/// <c>WatcherService</c> takes injected snapshot sources) purely so this routing is unit-testable without
/// booting the WPF app.</para>
/// </summary>
public static class WatcherTripRouter
{
    /// <param name="hasReact">True when the watcher carries a non-blank react instruction.</param>
    /// <param name="decision">
    /// The ProactivePolicy decision for this trip — computed ONCE by the caller and reused for both the react
    /// attempt and the spoken fallback, so a single trip is judged consistently.
    /// </param>
    /// <param name="runReactAsync">Runs the react turn; returns false when declined (e.g. Axon was busy).</param>
    /// <param name="markSurfaced">Records that a budgeted surface just happened (dedup/rate/daily-budget bookkeeping).</param>
    /// <param name="isSilentNotify">True when the watcher's notify mode is 'silent'.</param>
    /// <param name="refreshSilentWidgetAsync">Re-renders the bound pinned board when silent (no budget spent — not an LLM turn).</param>
    /// <param name="announceAsync">The spoken/island build-announce fallback.</param>
    /// <param name="logSuppressed">Called with the gate's reason when a react or the spoken announce is held.</param>
    public static async Task RouteAsync(
        bool hasReact,
        ProactiveDecision decision,
        Func<Task<bool>> runReactAsync,
        Action markSurfaced,
        bool isSilentNotify,
        Func<Task> refreshSilentWidgetAsync,
        Func<Task> announceAsync,
        Action<string> logSuppressed)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(runReactAsync);
        ArgumentNullException.ThrowIfNull(markSurfaced);
        ArgumentNullException.ThrowIfNull(refreshSilentWidgetAsync);
        ArgumentNullException.ThrowIfNull(announceAsync);
        ArgumentNullException.ThrowIfNull(logSuppressed);

        if (hasReact)
        {
            if (!decision.Surface)
            {
                logSuppressed(decision.Reason);
                return;
            }
            if (await runReactAsync().ConfigureAwait(false))
            {
                markSurfaced();
                return;
            }
            // Axon declined to run (busy) — no budget was spent; fall through to the silent/spoken paths.
        }

        if (isSilentNotify)
        {
            await refreshSilentWidgetAsync().ConfigureAwait(false);
            return;
        }

        if (!decision.Surface)
        {
            logSuppressed(decision.Reason);
            return;
        }
        markSurfaced();
        await announceAsync().ConfigureAwait(false);
    }
}
