using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pure tests for <see cref="TurnContext"/>'s C3c turn-scoped batch-trust surface (item 2):
/// <see cref="TurnContext.SetBatchTrustedTools"/> / <see cref="TurnContext.IsToolTrustedForTurn"/> /
/// <see cref="TurnContext.ResetBatchTrustForNewTurn"/>. Backed by <c>AsyncLocal</c> (see the class remarks
/// on why the orchestrator PUSHES a snapshot before every call rather than mutating in place), so state
/// flows within THIS test method's own async call tree and never leaks to a concurrently-running test.
/// </summary>
public sealed class TurnBatchTrustTests
{
    [Fact]
    public void Untrusted_tool_ReturnsFalse()
    {
        TurnContext.ResetBatchTrustForNewTurn();
        Assert.False(TurnContext.IsToolTrustedForTurn("delete_file"));
    }

    [Fact]
    public void Trusted_tool_ReturnsTrue()
    {
        TurnContext.ResetBatchTrustForNewTurn();
        TurnContext.SetBatchTrustedTools(new[] { "delete_file" });
        Assert.True(TurnContext.IsToolTrustedForTurn("delete_file"));
    }

    [Fact]
    public void Trust_DoesNotCover_ADifferentTool()
    {
        TurnContext.ResetBatchTrustForNewTurn();
        TurnContext.SetBatchTrustedTools(new[] { "delete_file" });
        Assert.False(TurnContext.IsToolTrustedForTurn("move_file"), "batch trust must never span tools");
    }

    [Fact]
    public void Reset_ClearsEveryGrant()
    {
        TurnContext.ResetBatchTrustForNewTurn();
        TurnContext.SetBatchTrustedTools(new[] { "delete_file", "write_file" });
        TurnContext.ResetBatchTrustForNewTurn();
        Assert.False(TurnContext.IsToolTrustedForTurn("delete_file"));
        Assert.False(TurnContext.IsToolTrustedForTurn("write_file"));
    }

    [Fact]
    public void SetBatchTrustedTools_EmptyCollection_TrustsNothing()
    {
        TurnContext.ResetBatchTrustForNewTurn();
        TurnContext.SetBatchTrustedTools(Array.Empty<string>());
        Assert.False(TurnContext.IsToolTrustedForTurn("delete_file"));
    }

    [Fact]
    public void SetBatchTrustedTools_ReplacesThePreviousSnapshot_DoesNotAccumulate()
    {
        TurnContext.ResetBatchTrustForNewTurn();
        TurnContext.SetBatchTrustedTools(new[] { "delete_file" });
        TurnContext.SetBatchTrustedTools(new[] { "write_file" }); // a fresh push REPLACES, not merges
        Assert.False(TurnContext.IsToolTrustedForTurn("delete_file"));
        Assert.True(TurnContext.IsToolTrustedForTurn("write_file"));
    }

    [Fact]
    public void IsToolTrustedForTurn_BlankInput_ReturnsFalse()
    {
        TurnContext.ResetBatchTrustForNewTurn();
        TurnContext.SetBatchTrustedTools(new[] { "delete_file" });
        Assert.False(TurnContext.IsToolTrustedForTurn(null));
        Assert.False(TurnContext.IsToolTrustedForTurn(""));
    }
}
