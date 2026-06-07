using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="MessageNormalizer.CoalesceAdjacentSameRole"/> — the wire-normalization that guarantees the
/// Anthropic Messages API sees ALTERNATING roles even though the store can buffer back-to-back same-role turns
/// (a max_tokens/round-cap turn's synthetic <c>user(tool_result)</c> closer + the next <c>user(transcript)</c>).
/// This is the offline guard for the "two consecutive user turns → 400 on strict gateways" regression.
/// </summary>
public sealed class MessageNormalizerTests
{
    private static readonly JsonElement Obj = JsonDocument.Parse("{}").RootElement;

    [Fact]
    public void Coalesces_ConsecutiveUserTurns_PreservingBlockOrder_ToolResultFirst()
    {
        var turns = new List<Turn>
        {
            Turn.Assistant(new TurnToolUse("tu1", "noop", Obj)),
            Turn.User(new TurnToolResult("tu1", "(not run)", IsError: true)), // synthetic closer
            Turn.User(new TurnText("can you launch it?")),                    // next-turn transcript
        };

        var result = MessageNormalizer.CoalesceAdjacentSameRole(turns);

        Assert.Equal(2, result.Count);                       // the two user turns merged
        AssertAlternating(result);
        Assert.Equal("assistant", result[0].Role);
        Assert.Equal("user", result[1].Role);
        // tool_result stays FIRST (adjacency rule), transcript text second.
        Assert.IsType<TurnToolResult>(result[1].Blocks[0]);
        Assert.IsType<TurnText>(result[1].Blocks[1]);
        Assert.Equal("can you launch it?", ((TurnText)result[1].Blocks[1]).Text);
    }

    [Fact]
    public void AlreadyAlternating_IsUnchanged()
    {
        var turns = new List<Turn>
        {
            Turn.User(new TurnText("hi")),
            Turn.Assistant(new TurnText("hello")),
            Turn.User(new TurnText("bye")),
        };
        var result = MessageNormalizer.CoalesceAdjacentSameRole(turns);
        Assert.Equal(3, result.Count);
        AssertAlternating(result);
    }

    [Fact]
    public void MergesARunOfThreeSameRole_IntoOne()
    {
        var turns = new List<Turn>
        {
            Turn.User(new TurnText("a")),
            Turn.User(new TurnText("b")),
            Turn.User(new TurnText("c")),
        };
        var result = MessageNormalizer.CoalesceAdjacentSameRole(turns);
        Assert.Single(result);
        Assert.Equal(3, result[0].Blocks.Count);
    }

    [Fact]
    public void Empty_ReturnsEmpty()
    {
        Assert.Empty(MessageNormalizer.CoalesceAdjacentSameRole(Array.Empty<Turn>()));
    }

    private static void AssertAlternating(IReadOnlyList<Turn> turns)
    {
        for (int i = 1; i < turns.Count; i++)
            Assert.NotEqual(turns[i - 1].Role, turns[i].Role);
    }
}
