using Axon.Core;

namespace Axon.Safety;

/// <summary>
/// Human-in-the-loop confirmation gate (AXON_PRD.md §12 layer 3). Blocks an agent worker on a
/// human yes/no decision before an irreversible / external / money-moving action proceeds.
///
/// <para><b>Idiom.</b> Implemented with the same <see cref="TaskCompletionSource{TResult}"/>-before-show
/// + <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/> handshake as the transcript
/// pipeline (see <c>Axon.App\CompanionManager.cs</c>): the TCS is constructed and fully owned
/// <em>before</em> the <see cref="ConfirmationNeeded"/> event is raised, so a UI handler that resolves
/// the decision synchronously — even on the same call stack — can never complete the result before the
/// awaiter is wired. <c>RunContinuationsAsynchronously</c> guarantees the awaiting worker's continuation
/// is not run inline on whichever thread calls <c>TrySetResult</c> (e.g. the WPF dispatcher thread), so a
/// resolver thread never deadlocks or is hijacked by the continuation.</para>
///
/// <para><b>Fail-closed.</b> If nothing is subscribed to <see cref="ConfirmationNeeded"/> there is no
/// human able to approve, so the gate <em>denies</em> (returns <c>false</c>) rather than auto-approving.
/// A missing UI must never silently green-light a destructive action. Likewise, cancellation of the
/// supplied token resolves the decision to <c>false</c> (deny on cancel): a torn-down or timed-out
/// request is a denial, not an approval.</para>
///
/// <para><b>Threading.</b> The gate itself is stateless between calls — each <see cref="RequestAsync"/>
/// owns its own TCS — so concurrent requests are independent and safe. The event read is snapshotted into
/// a local before the null-check so a concurrent unsubscribe cannot turn a non-null check into a
/// null-invocation race.</para>
/// </summary>
public sealed class ConfirmationGate : IConfirmationGate
{
    /// <inheritdoc />
    public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;

    /// <inheritdoc />
    public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Already-cancelled token ⇒ deny immediately without bothering the UI.
        if (ct.IsCancellationRequested)
            return Task.FromResult(false);

        // Snapshot the handler so a concurrent unsubscribe between the null-check and the invoke
        // cannot race us into a NullReferenceException, and so "is anyone listening?" and "tell them"
        // observe the same delegate.
        var handler = ConfirmationNeeded;

        // Fail closed: with no subscriber there is no human able to approve — deny, never auto-approve.
        if (handler is null)
            return Task.FromResult(false);

        // Create the TCS *before* raising the event. RunContinuationsAsynchronously keeps the awaiting
        // worker's continuation off the resolver's thread, so a handler that resolves synchronously (or a
        // resolve from the WPF dispatcher / a thread-pool thread) cannot deadlock or run inline.
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // W5 approval-chain observability: this is the ONE choke point every surface's decision funnels
        // through (the island's Approve/Deny via ConfirmationRouter.Resolve, a paired phone's answer via
        // RemoteSessionService.TryRouteConfirmation, deny-on-cancel below, or FailAllPending at shutdown) — so
        // logging HERE, on tcs.Task's completion, captures every resolution path with how long the human (or
        // the timeout/cancel) took, regardless of which surface answered. Dev-log only (Logger, not the
        // hash-chained audit log — this gate has no IAuditLog seam); the durable, provable audit ROW is
        // written by the orchestrator right after it awaits this same request (see
        // ReasoningOrchestrator.RunOneToolGatedAsync's confirm.granted/confirm.denied audit row).
        var requestStopwatch = System.Diagnostics.Stopwatch.StartNew();
        Logger.Log($"[ConfirmationGate] asking: {request.ToolName} — {request.Title}");
        tcs.Task.ContinueWith(
            static (t, state) =>
            {
                var (req, sw) = ((ConfirmationRequest, System.Diagnostics.Stopwatch))state!;
                Logger.Log($"[ConfirmationGate] resolved: {req.ToolName} → {(t.Result ? "APPROVED" : "DENIED")} in {sw.ElapsedMilliseconds}ms");
            },
            (request, requestStopwatch),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // Deny on cancel. Registered before raising the event so a cancellation that races the show
        // still lands a deny; whichever of {handler, cancellation} wins, the other's TrySetResult is a
        // harmless no-op. Dispose the registration once the decision is in to avoid leaking it for the
        // lifetime of the token.
        CancellationTokenRegistration reg = default;
        if (ct.CanBeCanceled)
        {
            reg = ct.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false), tcs);
            tcs.Task.ContinueWith(
                static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
                reg,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        // Hand the request + resolver to the subscriber(s). The awaiter (tcs.Task) is already fully
        // wired above, so a synchronous resolve inside this call is safe.
        handler(request, tcs);

        return tcs.Task;
    }
}
