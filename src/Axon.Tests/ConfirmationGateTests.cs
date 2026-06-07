using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ConfirmationGate"/> (AXON_PRD.md §12 layer 3): a subscriber that approves/denies on a
/// different thread is observed by the awaiting <see cref="ConfirmationGate.RequestAsync"/>; cancelling the
/// token denies (deny-on-cancel); an unwired gate denies (fail-closed, never auto-approves); and a resolve
/// from a thread-pool thread does not deadlock the awaiter (the <c>RunContinuationsAsynchronously</c>
/// property) — asserted by completing inside a tight timeout.
/// </summary>
public sealed class ConfirmationGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static ConfirmationRequest SampleRequest() =>
        new("Send email", "To: ceo@example.com", "email.send", "{\"to\":\"ceo@example.com\"}");

    [Fact]
    public async Task Subscriber_approving_on_another_thread_returns_true()
    {
        var gate = new ConfirmationGate();
        gate.ConfirmationNeeded += (_, tcs) =>
        {
            // Resolve from a distinct thread-pool thread, not inline on the caller's stack.
            Task.Run(() => tcs.TrySetResult(true));
        };

        bool result = await gate.RequestAsync(SampleRequest()).WaitAsync(Timeout);

        Assert.True(result);
    }

    [Fact]
    public async Task Subscriber_denying_returns_false()
    {
        var gate = new ConfirmationGate();
        gate.ConfirmationNeeded += (_, tcs) =>
        {
            Task.Run(() => tcs.TrySetResult(false));
        };

        bool result = await gate.RequestAsync(SampleRequest()).WaitAsync(Timeout);

        Assert.False(result);
    }

    [Fact]
    public async Task Cancelling_the_token_returns_false()
    {
        var gate = new ConfirmationGate();
        // A subscriber that never resolves — only cancellation can complete the request.
        bool handlerSawRequest = false;
        gate.ConfirmationNeeded += (_, _) => handlerSawRequest = true;

        using var cts = new CancellationTokenSource();
        Task<bool> pending = gate.RequestAsync(SampleRequest(), cts.Token);

        Assert.False(pending.IsCompleted);  // still awaiting a human
        cts.Cancel();

        bool result = await pending.WaitAsync(Timeout);

        Assert.False(result);               // deny on cancel
        Assert.True(handlerSawRequest);     // the UI was actually asked
    }

    [Fact]
    public async Task Already_cancelled_token_returns_false_without_asking()
    {
        var gate = new ConfirmationGate();
        bool handlerInvoked = false;
        gate.ConfirmationNeeded += (_, _) => handlerInvoked = true;

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        bool result = await gate.RequestAsync(SampleRequest(), cts.Token).WaitAsync(Timeout);

        Assert.False(result);
        Assert.False(handlerInvoked);       // already-cancelled ⇒ short-circuit deny, never bother the UI
    }

    [Fact]
    public async Task No_subscriber_returns_false_fail_closed()
    {
        var gate = new ConfirmationGate();   // nothing wired to ConfirmationNeeded

        bool result = await gate.RequestAsync(SampleRequest()).WaitAsync(Timeout);

        Assert.False(result);                // fail-closed: never auto-approve when there is no human
    }

    [Fact]
    public async Task Unsubscribed_after_wiring_returns_false_fail_closed()
    {
        var gate = new ConfirmationGate();
        Action<ConfirmationRequest, TaskCompletionSource<bool>> handler = (_, _) => { };
        gate.ConfirmationNeeded += handler;
        gate.ConfirmationNeeded -= handler;  // the only subscriber left

        bool result = await gate.RequestAsync(SampleRequest()).WaitAsync(Timeout);

        Assert.False(result);                // back to unwired ⇒ deny
    }

    [Fact]
    public async Task Resolving_from_threadpool_thread_does_not_deadlock()
    {
        // Block the test thread synchronously on the gate's task. If the gate completed the awaiter's
        // continuation INLINE on the resolving thread (i.e. without RunContinuationsAsynchronously), a
        // resolver could be hijacked; here we prove the resolve thread is free to complete and the
        // awaiter unblocks within a tight timeout regardless of which thread resolves.
        var gate = new ConfirmationGate();
        var resolverFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        gate.ConfirmationNeeded += (_, tcs) =>
        {
            Task.Run(() =>
            {
                tcs.TrySetResult(true);
                // Prove the resolving thread is not stuck running the awaiter's continuation inline:
                // it reaches this line promptly even though the awaiter below blocks on the same task.
                resolverFinished.TrySetResult(true);
            });
        };

        Task<bool> request = gate.RequestAsync(SampleRequest());

        // Synchronous block on a different thread to model a worker awaiting the decision.
        bool result = await Task.Run(() => request.Wait(Timeout) && request.Result);

        Assert.True(result);
        Assert.True(await resolverFinished.Task.WaitAsync(Timeout));
    }

    [Fact]
    public void RequestAsync_null_request_throws()
    {
        var gate = new ConfirmationGate();
        // ThrowIfNull throws synchronously (before the Task is returned), so this is a plain
        // synchronous Action — discard the returned task so the call is not seen as an async lambda.
        System.Action act = () => { _ = gate.RequestAsync(null!); };
        Assert.Throws<ArgumentNullException>(act);
    }

    [Fact]
    public async Task First_resolution_wins_late_cancel_is_ignored()
    {
        // Approval lands first; a subsequent token cancel must not flip the already-true result.
        var gate = new ConfirmationGate();
        var approve = new TaskCompletionSource();
        gate.ConfirmationNeeded += (_, tcs) =>
        {
            tcs.TrySetResult(true);
            approve.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        bool result = await gate.RequestAsync(SampleRequest(), cts.Token).WaitAsync(Timeout);
        await approve.Task.WaitAsync(Timeout);
        cts.Cancel();  // too late — TrySetResult(false) is a no-op on a completed TCS

        Assert.True(result);
    }
}
