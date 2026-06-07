using System.Collections.Generic;
using Axon.Core;
using Axon.Tests.Fakes;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Sanity coverage for the scripted <see cref="FakeLlmClient"/> harness that later stages depend on:
/// scripting a text response then a tool_use response yields the expected event sequences over two
/// <see cref="FakeLlmClient.StreamAsync"/> calls, and both requests are recorded in order.
/// </summary>
public sealed class FakeLlmClientTests
{
    private static async Task<List<LlmStreamEvent>> DrainAsync(FakeLlmClient client, LlmRequest req)
    {
        var events = new List<LlmStreamEvent>();
        await foreach (var e in client.StreamAsync(req))
            events.Add(e);
        return events;
    }

    private static LlmRequest Req(string marker) =>
        new(Model: "test",
            System: new[] { new SystemBlock(marker, CacheBreakpoint: true) },
            Tools: Array.Empty<ToolDescriptor>(),
            Messages: new[] { Turn.User(new TurnText(marker)) },
            MaxTokens: 1024);

    [Fact]
    public async Task Scripts_text_then_tool_use_over_two_calls_and_records_both_requests()
    {
        var client = new FakeLlmClient(
            FakeLlmClient.Text("hello there"),
            FakeLlmClient.ToolUse("tu_1", "read_file", "{\"path\":\"a.txt\"}"));

        // ── Call 1: a plain end_turn text response ──
        var first = await DrainAsync(client, Req("first"));

        Assert.Collection(first,
            e => Assert.Equal(new ContentBlockStart(0, "text"), e),
            e => Assert.Equal(new TextDelta("hello there"), e),
            e => Assert.Equal(new ContentBlockStop(0), e),
            e =>
            {
                var mc = Assert.IsType<MessageComplete>(e);
                Assert.Equal("end_turn", mc.StopReason);
            });

        // ── Call 2: a tool_use response ──
        var second = await DrainAsync(client, Req("second"));

        Assert.Collection(second,
            e =>
            {
                var s = Assert.IsType<ContentBlockStart>(e);
                Assert.Equal(0, s.Index);
                Assert.Equal("tool_use", s.BlockType);
                Assert.Equal("tu_1", s.ToolUseId);
                Assert.Equal("read_file", s.ToolName);
            },
            e =>
            {
                var d = Assert.IsType<ToolInputDelta>(e);
                Assert.Equal(0, d.Index);
                Assert.Equal("{\"path\":\"a.txt\"}", d.PartialJson);
            },
            e => Assert.Equal(new ContentBlockStop(0), e),
            e =>
            {
                var mc = Assert.IsType<MessageComplete>(e);
                Assert.Equal("tool_use", mc.StopReason);
            });

        // ── Recording: both requests captured in order ──
        Assert.Equal(2, client.ReceivedRequests.Count);
        Assert.Equal("first", client.ReceivedRequests[0].System[0].Text);
        Assert.Equal("second", client.ReceivedRequests[1].System[0].Text);
        Assert.True(client.ReceivedRequests[0].System[0].CacheBreakpoint);
        Assert.Equal(0, client.RemainingResponses);
    }

    [Fact]
    public async Task Builder_emits_thinking_then_text_then_parallel_tool_uses_in_order()
    {
        var client = new FakeLlmClient(
            FakeLlmClient.Script()
                .WithThinking("let me think", signature: "sig-xyz")
                .WithText("on it")
                .WithToolUse("a", "tool_a", "{\"x\":1}")
                .WithToolUse("b", "tool_b", "{\"y\":2}", splitInto: 2)
                .Build());

        var events = await DrainAsync(client, Req("r"));

        // thinking(0), text(1), tool_use(2) single-delta, tool_use(3) split into 2 deltas, complete.
        Assert.Equal(new ContentBlockStart(0, "thinking"), events[0]);
        Assert.Equal(new ThinkingDelta("let me think"), events[1]);
        Assert.Equal(new ContentBlockStop(0), events[2]);

        Assert.Equal(new ContentBlockStart(1, "text"), events[3]);
        Assert.Equal(new TextDelta("on it"), events[4]);
        Assert.Equal(new ContentBlockStop(1), events[5]);

        var startA = Assert.IsType<ContentBlockStart>(events[6]);
        Assert.Equal(2, startA.Index);
        Assert.Equal("tool_use", startA.BlockType);
        Assert.Equal("a", startA.ToolUseId);
        Assert.Equal(new ToolInputDelta(2, "{\"x\":1}"), events[7]);
        Assert.Equal(new ContentBlockStop(2), events[8]);

        var startB = Assert.IsType<ContentBlockStart>(events[9]);
        Assert.Equal(3, startB.Index);
        Assert.Equal("b", startB.ToolUseId);
        // Two ToolInputDeltas for the split block; concatenation must reconstruct the full JSON.
        var d1 = Assert.IsType<ToolInputDelta>(events[10]);
        var d2 = Assert.IsType<ToolInputDelta>(events[11]);
        Assert.Equal(3, d1.Index);
        Assert.Equal(3, d2.Index);
        Assert.Equal("{\"y\":2}", d1.PartialJson + d2.PartialJson);
        Assert.Equal(new ContentBlockStop(3), events[12]);

        var mc = Assert.IsType<MessageComplete>(events[13]);
        Assert.Equal("tool_use", mc.StopReason);   // inferred because tool_uses are present
        Assert.Equal(14, events.Count);
    }

    [Fact]
    public async Task CountInputTokens_returns_constant_and_records_request()
    {
        var client = new FakeLlmClient(FakeLlmClient.Text("x")) { InputTokenCount = 250 };

        int n = await client.CountInputTokensAsync(Req("counted"));

        Assert.Equal(250, n);
        Assert.Single(client.ReceivedRequests);
        Assert.Equal("counted", client.ReceivedRequests[0].System[0].Text);
    }

    [Fact]
    public async Task Unscripted_call_throws_rather_than_silently_no_op()
    {
        var client = new FakeLlmClient(FakeLlmClient.Text("only one"));
        _ = await DrainAsync(client, Req("first"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => DrainAsync(client, Req("second")));
    }

    [Fact]
    public async Task ParallelToolUse_helper_scripts_multiple_tool_uses_in_one_message()
    {
        var client = new FakeLlmClient(
            FakeLlmClient.ParallelToolUse(
                ("t1", "alpha", "{}"),
                ("t2", "beta", "{}")));

        var events = await DrainAsync(client, Req("r"));

        var starts = events.OfType<ContentBlockStart>().Where(s => s.BlockType == "tool_use").ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal("t1", starts[0].ToolUseId);
        Assert.Equal("t2", starts[1].ToolUseId);
        Assert.Equal("tool_use", Assert.IsType<MessageComplete>(events[^1]).StopReason);
    }
}
