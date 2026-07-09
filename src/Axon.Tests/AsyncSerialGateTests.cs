using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="AsyncSerialGate"/> — the reusable "one at a time" gate <c>LocalSttService</c> uses
/// (finding 7) to serialize concurrent decodes (push-to-talk / phone / meeting-notes) on its shared native
/// <c>OfflineRecognizer</c>. Pure and offline: no native recognizer needed, just a fake "slow action" that
/// records concurrency, mirroring the finding's own "fake recognizer/decode delegate" test guidance.
/// </summary>
public sealed class AsyncSerialGateTests
{
    /// <summary>
    /// FINDING 7: two (or more) concurrent callers through the SAME gate must never have their actions running
    /// at the same time — the exact property that stops a meeting-notes chunk decode from overlapping a
    /// concurrent push-to-talk or phone decode on the shared native recognizer. Drives real concurrency (many
    /// parallel callers, an artificial delay inside the action) and records the MAX observed overlap via an
    /// interlocked counter. Red-then-green: bypassing the gate (calling the action directly) reproduces
    /// concurrency > 1 and fails this.
    /// </summary>
    [Fact]
    public async Task RunAsync_NeverRunsTwoActionsConcurrently()
    {
        using var gate = new AsyncSerialGate();
        int current = 0;
        int maxObserved = 0;
        var maxLock = new object();

        async Task<int> SlowAction()
        {
            int now = System.Threading.Interlocked.Increment(ref current);
            lock (maxLock) { if (now > maxObserved) maxObserved = now; }
            await Task.Delay(15); // wide enough that overlapping callers would reliably collide
            System.Threading.Interlocked.Decrement(ref current);
            return now;
        }

        var tasks = new List<Task<int>>();
        for (int i = 0; i < 20; i++)
            tasks.Add(gate.RunAsync(SlowAction));
        await Task.WhenAll(tasks);

        Assert.Equal(1, maxObserved); // never more than one action in flight at a time
    }

    [Fact]
    public async Task RunAsync_ReleasesTheGate_EvenWhenTheActionThrows()
    {
        using var gate = new AsyncSerialGate();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunAsync<int>(() => throw new InvalidOperationException("boom")));

        // The gate must be free again — a subsequent call does not hang/deadlock.
        int result = await gate.RunAsync(() => Task.FromResult(42));
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task RunAsync_RunsSequentialCallsInOrder()
    {
        using var gate = new AsyncSerialGate();
        var order = new List<int>();

        for (int i = 0; i < 5; i++)
        {
            int captured = i;
            await gate.RunAsync(() => { order.Add(captured); return Task.FromResult(captured); });
        }

        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, order);
    }
}
