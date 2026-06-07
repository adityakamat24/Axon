using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of <see cref="ConfirmationRouter"/> — the PURE, WPF-free FIFO that drives the Dynamic
/// Island's inline §12 confirmation chip. Mirrors <see cref="ConfirmationGateTests"/>: every
/// <see cref="TaskCompletionSource{TResult}"/> is built with
/// <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/> (the gate's idiom), and every wait is
/// bounded by a tight 5s timeout. Asserts: resolve-once completes the carried TCS and a second resolve is a
/// harmless no-op; an external <c>TrySetResult(false)</c> (the gate's deny-on-cancel) removes the item and a
/// later <see cref="ConfirmationRouter.Resolve"/> is a no-op; strict FIFO A→B promotion; and deny-path parity.
/// </summary>
public sealed class ConfirmationRouterTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static ConfirmationRequest Req(string tool) =>
        new($"Allow {tool}?", $"detail for {tool}", tool, $"{{\"tool\":\"{tool}\"}}");

    private static TaskCompletionSource<bool> NewTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Spins (with the suite's 5s ceiling) until <paramref name="condition"/> holds. The router's completion
    /// watcher runs asynchronously (the carried TCS uses RunContinuationsAsynchronously), so current-slot
    /// advances are observed shortly after a resolve rather than synchronously on the resolving call.
    /// </summary>
    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Condition not met within timeout.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Enqueue_single_then_resolve_true_completes_once_second_resolve_noops()
    {
        var router = new ConfirmationRouter();
        var tcs = NewTcs();
        ConfirmationRequest? lastChanged = null;
        int changes = 0;
        router.CurrentChanged += r => { lastChanged = r; Interlocked.Increment(ref changes); };

        bool becameCurrent = router.Enqueue(Req("delete_file"), tcs);

        Assert.True(becameCurrent);                         // nothing else pending ⇒ shown immediately
        Assert.NotNull(router.Current);
        Assert.Equal("delete_file", router.Current!.Value.req.ToolName);
        Assert.Equal("delete_file", lastChanged?.ToolName); // CurrentChanged announced the shown item

        router.Resolve(true);

        bool result = await tcs.Task.WaitAsync(Timeout);
        Assert.True(result);                                // the carried TCS completed with the decision
        await WaitUntil(() => router.Current is null);      // watcher advanced past the (now empty) queue
        await WaitUntil(() => lastChanged is null);         // CurrentChanged(null) ⇒ collapse the chip

        // A second resolve has no current item and must be a harmless no-op (no throw, no extra completion).
        router.Resolve(true);
        Assert.True(tcs.Task.IsCompletedSuccessfully);
        Assert.True(await tcs.Task);                        // still the first (winning) decision (already complete)
    }

    [Fact]
    public async Task External_cancel_removes_item_then_later_resolve_is_noop()
    {
        var router = new ConfirmationRouter();
        var tcs = NewTcs();
        ConfirmationRequest? lastChanged = null;
        router.CurrentChanged += r => lastChanged = r;

        Assert.True(router.Enqueue(Req("send_email"), tcs));
        Assert.NotNull(router.Current);

        // Simulate the gate's ct → TrySetResult(false): resolution arrives WITHOUT a button click.
        tcs.TrySetResult(false);

        await WaitUntil(() => router.Current is null);      // watcher pulled the cancelled item
        await WaitUntil(() => lastChanged is null);         // and asked the chip to collapse
        Assert.False(await tcs.Task.WaitAsync(Timeout));    // deny-on-cancel value preserved

        // A button press that lands after the cancel must not flip anything — exactly-once is intact.
        router.Resolve(true);
        Assert.False(await tcs.Task);                       // still the cancel's false (already complete)
    }

    [Fact]
    public async Task Fifo_A_then_B_resolving_A_promotes_B_then_B_resolves_its_own_tcs()
    {
        var router = new ConfirmationRouter();
        var tcsA = NewTcs();
        var tcsB = NewTcs();
        ConfirmationRequest? lastChanged = null;
        router.CurrentChanged += r => lastChanged = r;

        bool aCurrent = router.Enqueue(Req("A"), tcsA);
        bool bCurrent = router.Enqueue(Req("B"), tcsB);

        Assert.True(aCurrent);                              // A shown first
        Assert.False(bCurrent);                             // B queued behind A
        Assert.Equal("A", router.Current!.Value.req.ToolName);
        Assert.Equal("A", lastChanged?.ToolName);

        // Resolve A ⇒ A's TCS completes, B is promoted to current.
        router.Resolve(true);
        Assert.True(await tcsA.Task.WaitAsync(Timeout));
        await WaitUntil(() => router.Current is { } c && c.req.ToolName == "B");
        await WaitUntil(() => lastChanged?.ToolName == "B");
        Assert.False(tcsB.Task.IsCompleted);                // promoting B must NOT resolve it

        // Resolve B ⇒ B's own TCS completes (not A's), queue drains to empty.
        router.Resolve(false);
        Assert.False(await tcsB.Task.WaitAsync(Timeout));   // B carried its own decision
        await WaitUntil(() => router.Current is null);
        await WaitUntil(() => lastChanged is null);

        Assert.True(await tcsA.Task);                       // A's earlier decision untouched by B (already complete)
    }

    [Fact]
    public async Task Resolve_false_denies_current_parity_with_approve_path()
    {
        // Deny-path parity with the approve test: Resolve(false) completes the carried TCS with false exactly
        // once, advances past the (empty) queue, and collapses the chip.
        var router = new ConfirmationRouter();
        var tcs = NewTcs();
        ConfirmationRequest? lastChanged = null;
        router.CurrentChanged += r => lastChanged = r;

        Assert.True(router.Enqueue(Req("format_disk"), tcs));
        Assert.Equal("format_disk", lastChanged?.ToolName);

        router.Resolve(false);

        Assert.False(await tcs.Task.WaitAsync(Timeout));    // denied
        await WaitUntil(() => router.Current is null);
        await WaitUntil(() => lastChanged is null);

        router.Resolve(false);                              // second resolve ⇒ harmless no-op
        Assert.False(await tcs.Task);                       // unchanged (already complete)
    }

    [Fact]
    public async Task FailAllPending_denies_current_and_every_queued_request_once_and_empties()
    {
        // Shutdown fail-closed: the current item AND every queued item resolve to false in one synchronous
        // pass, the router empties immediately (no reliance on the async watcher), and later resolves no-op.
        var router = new ConfirmationRouter();
        var tcsA = NewTcs();
        var tcsB = NewTcs();
        var tcsC = NewTcs();

        Assert.True(router.Enqueue(Req("A"), tcsA));         // shown
        Assert.False(router.Enqueue(Req("B"), tcsB));        // queued
        Assert.False(router.Enqueue(Req("C"), tcsC));        // queued

        router.FailAllPending();

        Assert.Null(router.Current);                         // slot + queue cleared synchronously (no spin)
        Assert.False(await tcsA.Task.WaitAsync(Timeout));    // current denied
        Assert.False(await tcsB.Task.WaitAsync(Timeout));    // queued denied
        Assert.False(await tcsC.Task.WaitAsync(Timeout));    // queued denied

        // A late resolve after teardown is a harmless no-op; decisions stay denied (exactly-once).
        router.Resolve(true);
        Assert.False(await tcsA.Task);
    }
}
