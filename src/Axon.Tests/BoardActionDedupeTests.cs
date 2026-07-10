using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="BoardActionDedupe"/> — the server-side half of the double-fire fix (belt-
/// and-braces alongside axboard.js's client-side click-guard). Drops an IDENTICAL
/// (board, route, argsJson) dispatch arriving within <see cref="BoardActionDedupe.Window"/> of the
/// previous one; a genuinely different signature, or the same one after the window elapses, is
/// never blocked.
/// </summary>
public sealed class BoardActionDedupeTests
{
    public BoardActionDedupeTests() => BoardActionDedupe.ResetForTests();

    [Fact]
    public void FirstDispatch_OfAnySignature_IsAllowed()
    {
        var now = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{}", now));
    }

    [Fact]
    public void IdenticalSignature_WithinWindow_IsDropped()
    {
        var t0 = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":1}", t0));
        // 800ms later — the exact real-world gap observed for the toggle/revert double-fire.
        Assert.False(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":1}", t0.AddMilliseconds(800)));
    }

    [Fact]
    public void IdenticalSignature_AfterWindowElapses_IsAllowedAgain()
    {
        var t0 = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":1}", t0));
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":1}", t0.Add(BoardActionDedupe.Window).AddMilliseconds(1)));
    }

    [Fact]
    public void DifferentBoardId_SameRouteAndArgs_IsNotDeduped()
    {
        var t0 = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch("board-a", "tool", "{}", t0));
        Assert.True(BoardActionDedupe.ShouldDispatch("board-b", "tool", "{}", t0));
    }

    [Fact]
    public void DifferentRoute_SameBoardAndArgs_IsNotDeduped()
    {
        var t0 = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{}", t0));
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "open", "{}", t0));
    }

    [Fact]
    public void DifferentArgs_SameBoardAndRoute_IsNotDeduped()
    {
        var t0 = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":1}", t0));
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":2}", t0));
    }

    [Fact]
    public void DroppedDuplicate_DoesNotRefreshTheWindow()
    {
        // The window is measured from the ORIGINAL dispatch, not from each successive duplicate —
        // otherwise a burst of duplicates within the window would extend suppression indefinitely.
        var t0 = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{}", t0));
        Assert.False(BoardActionDedupe.ShouldDispatch("b1", "tool", "{}", t0.AddMilliseconds(500))); // dropped, doesn't refresh
        // 1.05s after the ORIGINAL (t0), not the dropped duplicate — must be allowed again.
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{}", t0.AddMilliseconds(1050)));
    }

    [Fact]
    public void NullSegments_DoNotThrow_AndStillDedupe()
    {
        var t0 = DateTime.UtcNow;
        Assert.True(BoardActionDedupe.ShouldDispatch(null!, null!, null!, t0));
        Assert.False(BoardActionDedupe.ShouldDispatch(null!, null!, null!, t0.AddMilliseconds(10)));
    }

    [Fact]
    public void ManyDistinctSignatures_StayBounded_OldestEvictedFirst()
    {
        var t0 = DateTime.UtcNow;
        // Flood well past the internal cap (64) with distinct signatures.
        for (int i = 0; i < 200; i++)
            Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":" + i + "}", t0.AddMilliseconds(i)));

        // The very first signature was long ago evicted (bounded LRU) — dispatching it again,
        // even well within what WOULD be its cooldown window had it been retained, must be
        // ALLOWED (proves the map didn't grow unbounded and forgot the eviction never happened).
        Assert.True(BoardActionDedupe.ShouldDispatch("b1", "tool", "{\"id\":0}", t0.AddMilliseconds(200)));
    }
}
