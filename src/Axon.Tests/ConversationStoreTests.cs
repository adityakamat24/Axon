using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ConversationStore"/> (AXON_PRD.md §12 layer 5): appends land in the correct channel and
/// the two channels are fully independent; the rolling window trims the OLDEST turns once a channel exceeds
/// <c>maxTurns</c>; the snapshot properties return immutable point-in-time copies (later appends are not
/// observed by an already-taken snapshot); and trimming never splits a tool_use/tool_result pair nor cuts
/// below the most recent user-turn boundary.
/// </summary>
public sealed class ConversationStoreTests
{
    private static Turn UserText(string s) => Turn.User(new TurnText(s));
    private static Turn AssistantText(string s) => Turn.Assistant(new TurnText(s));

    [Fact]
    public void Append_lands_in_the_right_channel_and_channels_are_independent()
    {
        var store = new ConversationStore();

        store.AppendPrivileged(UserText("p1"));
        store.AppendUntrusted(UserText("u1"));
        store.AppendUntrusted(UserText("u2"));

        Assert.Single(store.Privileged);
        Assert.Equal(2, store.Untrusted.Count);
        Assert.Equal("p1", ((TurnText)store.Privileged[0].Blocks[0]).Text);
        Assert.Equal("u1", ((TurnText)store.Untrusted[0].Blocks[0]).Text);
        Assert.Equal("u2", ((TurnText)store.Untrusted[1].Blocks[0]).Text);
    }

    [Fact]
    public void Appends_preserve_insertion_order_within_a_channel()
    {
        var store = new ConversationStore();
        store.AppendPrivileged(UserText("first"));
        store.AppendPrivileged(AssistantText("second"));
        store.AppendPrivileged(UserText("third"));

        var p = store.Privileged;
        Assert.Equal(3, p.Count);
        Assert.Equal("first", ((TurnText)p[0].Blocks[0]).Text);
        Assert.Equal("second", ((TurnText)p[1].Blocks[0]).Text);
        Assert.Equal("third", ((TurnText)p[2].Blocks[0]).Text);
    }

    [Fact]
    public void Rolling_window_trims_oldest_turns_when_over_the_cap()
    {
        // maxTurns=4. Append clean user turns u0..u9 (each a fresh user boundary so trimming is unconstrained).
        var store = new ConversationStore(maxTurns: 4);
        for (int i = 0; i < 10; i++)
            store.AppendPrivileged(UserText($"u{i}"));

        var p = store.Privileged;
        Assert.Equal(4, p.Count);                                   // capped at the window
        Assert.Equal("u6", ((TurnText)p[0].Blocks[0]).Text);        // oldest survivor
        Assert.Equal("u9", ((TurnText)p[3].Blocks[0]).Text);        // newest
    }

    [Fact]
    public void Window_below_cap_is_left_untouched()
    {
        var store = new ConversationStore(maxTurns: 5);
        store.AppendPrivileged(UserText("a"));
        store.AppendPrivileged(AssistantText("b"));

        Assert.Equal(2, store.Privileged.Count);
    }

    [Fact]
    public void Snapshot_is_an_immutable_copy_not_a_live_view()
    {
        var store = new ConversationStore();
        store.AppendPrivileged(UserText("one"));

        var snapshot = store.Privileged;             // taken now
        store.AppendPrivileged(UserText("two"));     // mutate after

        Assert.Single(snapshot);                     // snapshot did NOT see the later append
        Assert.Equal(2, store.Privileged.Count);     // a fresh read does

        // And the snapshot is not the backing list (defensive copy).
        Assert.NotSame(snapshot, store.Privileged);
    }

    [Fact]
    public void Trim_never_orphans_a_tool_result_and_keeps_the_latest_exchange()
    {
        // Build an over-long privileged channel whose tail is a tool_use/tool_result exchange.
        // maxTurns=2 would normally cut to the last two turns (assistant tool_use + user tool_result),
        // but the desired front edge could land ON the user tool_result turn — the store must advance
        // the cut to a clean user boundary so the result is never orphaned from its tool_use.
        var store = new ConversationStore(maxTurns: 2);

        store.AppendPrivileged(UserText("q1"));                                                  // 0 user
        store.AppendPrivileged(AssistantText("a1"));                                             // 1 assistant
        store.AppendPrivileged(UserText("q2"));                                                  // 2 user (clean boundary)
        store.AppendPrivileged(Turn.Assistant(new TurnToolUse("tu1", "read", default)));         // 3 assistant tool_use
        store.AppendPrivileged(Turn.User(new TurnToolResult("tu1", "file body", false)));        // 4 user tool_result

        var p = store.Privileged;

        // The front edge must be a clean user boundary, never a turn opening with a tool_result.
        Assert.True(p.Count >= 1);
        Assert.False(p[0].Blocks[0] is TurnToolResult);

        // The tool_use and its matching tool_result are both present and correctly paired.
        var toolUse = p.SelectMany(t => t.Blocks).OfType<TurnToolUse>().Single();
        var toolResult = p.SelectMany(t => t.Blocks).OfType<TurnToolResult>().Single();
        Assert.Equal(toolUse.Id, toolResult.ToolUseId);

        // The cut landed on the "q2" user boundary (not in the middle of the exchange).
        Assert.Equal("q2", ((TurnText)p[0].Blocks[0]).Text);
    }

    [Fact]
    public void Untrusted_channel_has_its_own_independent_window()
    {
        var store = new ConversationStore(maxTurns: 2);
        for (int i = 0; i < 5; i++)
            store.AppendUntrusted(UserText($"u{i}"));

        Assert.Empty(store.Privileged);              // privileged untouched
        Assert.Equal(2, store.Untrusted.Count);
        Assert.Equal("u3", ((TurnText)store.Untrusted[0].Blocks[0]).Text);
        Assert.Equal("u4", ((TurnText)store.Untrusted[1].Blocks[0]).Text);
    }

    [Fact]
    public void Ctor_rejects_non_positive_max_turns()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConversationStore(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConversationStore(-1));
    }

    [Fact]
    public void Size_budget_ages_out_oversized_history_once_it_is_no_longer_the_latest_exchange()
    {
        // Generous turn cap but a TIGHT size budget: a single huge turn (e.g. a big file read) must be aged
        // out by the size budget — not the turn count — so later, unrelated turns stay small and fast.
        var store = new ConversationStore(maxTurns: 50, maxChars: 1000);

        store.AppendPrivileged(UserText("small q1"));
        store.AppendPrivileged(AssistantText("small a1"));
        store.AppendPrivileged(UserText(new string('x', 5000))); // a huge turn

        // While it is the most recent user turn it is retained (the model needs it to answer THIS turn).
        Assert.Contains(store.Privileged, t => ((TurnText)t.Blocks[0]).Text.Length == 5000);

        // A newer user turn arrives → the huge old turn now exceeds the budget and is trimmed.
        store.AppendPrivileged(UserText("small q2"));

        var p = store.Privileged;
        int total = p.Sum(t => t.Blocks.OfType<TurnText>().Sum(b => b.Text.Length));
        Assert.True(total <= 1000, $"retained size {total} should be within the budget");
        Assert.DoesNotContain(p, t => ((TurnText)t.Blocks[0]).Text.Length == 5000);
        Assert.Equal("small q2", ((TurnText)p[^1].Blocks[0]).Text);
    }

    [Fact]
    public void Ctor_rejects_non_positive_max_chars()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConversationStore(maxTurns: 5, maxChars: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConversationStore(maxTurns: 5, maxChars: -10));
    }

    [Fact]
    public void Append_null_turn_throws()
    {
        var store = new ConversationStore();
        Assert.Throws<ArgumentNullException>(() => store.AppendPrivileged(null!));
        Assert.Throws<ArgumentNullException>(() => store.AppendUntrusted(null!));
    }

    [Fact]
    public async Task Concurrent_appends_are_thread_safe()
    {
        // Hammer one channel from many threads; every append must be retained-or-trimmed atomically with
        // no torn state. With a huge window nothing is trimmed, so the final count is exactly the total.
        const int threads = 8, perThread = 250;
        var store = new ConversationStore(maxTurns: threads * perThread + 10);

        var tasks = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < perThread; i++)
                store.AppendPrivileged(UserText($"t{t}-{i}"));
        }));
        await Task.WhenAll(tasks);

        Assert.Equal(threads * perThread, store.Privileged.Count);
    }
}
