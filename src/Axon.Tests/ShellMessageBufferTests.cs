using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ShellMessageBuffer"/> — the queue-don't-drop guard for host→shell frames posted before
/// the board's WebView2 shell is ready (the proven "boards render blank while the log says ok" root cause):
/// messages posted before readiness are buffered and delivered IN ORDER on the first readiness signal, then
/// pass through directly; re-arming for a new navigation preserves in-progress first-boot buffering.
/// </summary>
public sealed class ShellMessageBufferTests
{
    [Fact]
    public void MessagesBeforeReady_AreBuffered_ThenDeliveredInOrder()
    {
        var buf = new ShellMessageBuffer();

        // Every pre-ready Offer returns null (buffered, not posted now).
        Assert.Null(buf.Offer("a"));
        Assert.Null(buf.Offer("b"));
        Assert.Null(buf.Offer("c"));
        Assert.Equal(3, buf.PendingCount);
        Assert.False(buf.IsReady);

        // On readiness they drain in FIFO order.
        var drained = buf.MarkReadyAndDrain();
        Assert.Equal(new[] { "a", "b", "c" }, drained);
        Assert.True(buf.IsReady);
        Assert.Equal(0, buf.PendingCount);
    }

    [Fact]
    public void AfterReady_MessagesPassThroughDirectly()
    {
        var buf = new ShellMessageBuffer();
        buf.MarkReadyAndDrain(); // ready, nothing buffered

        Assert.Equal("x", buf.Offer("x")); // returned to post NOW
        Assert.Equal(0, buf.PendingCount);
    }

    [Fact]
    public void MarkReadyAndDrain_IsIdempotent()
    {
        var buf = new ShellMessageBuffer();
        buf.Offer("one");
        Assert.Single(buf.MarkReadyAndDrain());
        Assert.Empty(buf.MarkReadyAndDrain()); // second call has nothing left
    }

    [Fact]
    public void Cap_DropsOldest_WhenExceeded()
    {
        var buf = new ShellMessageBuffer(cap: 2);
        buf.Offer("1");
        buf.Offer("2");
        buf.Offer("3"); // "1" evicted
        Assert.Equal(new[] { "2", "3" }, buf.MarkReadyAndDrain());
    }

    [Fact]
    public void Rearm_WhileBufferingInProgress_PreservesPending()
    {
        // First-boot buffering: the pending frames belong to the shell about to appear — a navigate re-arm
        // must NOT discard them (this is the first-render briefing case).
        var buf = new ShellMessageBuffer();
        buf.Offer("data1");
        buf.Offer("data2");
        buf.RearmForNavigation(); // not ready yet → no-op

        Assert.False(buf.IsReady);
        Assert.Equal(new[] { "data1", "data2" }, buf.MarkReadyAndDrain());
    }

    [Fact]
    public void Rearm_AfterReady_ResetsForNewShell()
    {
        // A previous shell readied and drained; navigating to a new board re-arms buffering so the next
        // shell's boot-window frames queue again rather than firing at a not-yet-listening document.
        var buf = new ShellMessageBuffer();
        buf.MarkReadyAndDrain();
        Assert.Equal("live", buf.Offer("live")); // posts directly while ready

        buf.RearmForNavigation();
        Assert.False(buf.IsReady);
        Assert.Null(buf.Offer("boot")); // buffered again for the new shell
        Assert.Equal(new[] { "boot" }, buf.MarkReadyAndDrain());
    }
}
