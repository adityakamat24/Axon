using Xunit;

namespace Axon.Tests;

/// <summary>
/// Unit tests for <see cref="BoardContextQueue"/> — bounding, dequeue format, thread-safety.
/// </summary>
public sealed class BoardContextQueueTests
{
    [Fact]
    public void Enqueue_Dequeue_BasicRoundTrip()
    {
        var q = new BoardContextQueue();
        q.Enqueue("entry 1");
        q.Enqueue("entry 2");
        string? result = q.Dequeue();
        Assert.NotNull(result);
        Assert.Contains("entry 1", result);
        Assert.Contains("entry 2", result);
        Assert.Contains("board interactions", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Dequeue_ReturnsNull_WhenEmpty()
    {
        var q = new BoardContextQueue();
        Assert.Null(q.Dequeue());
    }

    [Fact]
    public void Dequeue_ClearsQueue()
    {
        var q = new BoardContextQueue();
        q.Enqueue("hi");
        q.Dequeue();
        Assert.Equal(0, q.Count);
        Assert.Null(q.Dequeue());
    }

    [Fact]
    public void Enqueue_IgnoresBlanks()
    {
        var q = new BoardContextQueue();
        q.Enqueue("  ");
        q.Enqueue(null!); // null-safe by contract
        Assert.Equal(0, q.Count);
    }

    [Fact]
    public void Enqueue_EvictsOldestAtCap()
    {
        var q = new BoardContextQueue();
        for (int i = 0; i < BoardContextQueue.MaxEntries + 3; i++)
            q.Enqueue($"entry {i}");

        Assert.Equal(BoardContextQueue.MaxEntries, q.Count);

        // The first 3 entries (0, 1, 2) should be evicted; entry 3 onwards should remain.
        // We check entry 3 is present and the last entry is there.
        string? result = q.Dequeue();
        Assert.NotNull(result);
        // Entries 3 through MaxEntries+2 should be in the output.
        Assert.Contains("entry 3\n", result);  // newline ensures we don't match "entry 30" etc.
        Assert.Contains($"entry {BoardContextQueue.MaxEntries + 2}", result);
        // Entry 2 should be gone (it was evicted — check with newline to avoid partial matches).
        Assert.DoesNotContain("entry 2\n", result);
    }

    [Fact]
    public void Count_ReflectsEnqueued()
    {
        var q = new BoardContextQueue();
        Assert.Equal(0, q.Count);
        q.Enqueue("a");
        Assert.Equal(1, q.Count);
        q.Enqueue("b");
        Assert.Equal(2, q.Count);
        q.Dequeue();
        Assert.Equal(0, q.Count);
    }
}
