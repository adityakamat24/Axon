using System.Text.Json;
using Axon.FastPath;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the workstream F1 FastPath entries (show_recall, "what was I looking at…") added at the catalog END,
/// plus the show_recall allowlist entry. Mirrors <c>ShowClipboardIntentTests</c>.
/// </summary>
public sealed class ShowRecallIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("show my recall")]
    [InlineData("show recall")]
    [InlineData("show my recall timeline")]
    [InlineData("show recall history")]
    public void ShowRecallPhrasings_Match(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_recall", r!.ToolName);
        Assert.Equal(0, r.Tier);
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Fact]
    public void WhatWasILookingAt_Bare_Match_NoWhenArg()
    {
        var r = _router.TryRoute("what was I looking at", Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_recall", r!.ToolName);
        // Bare form carries no 'when' arg (empty object).
        Assert.False(r.ArgsJson.TryGetProperty("when", out _));
    }

    [Theory]
    [InlineData("what was I looking at earlier", "earlier")]
    [InlineData("what was I looking at yesterday", "yesterday")]
    public void WhatWasILookingAt_WithWhen_PassesWhenArg(string utterance, string expected)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_recall", r!.ToolName);
        Assert.True(r.ArgsJson.TryGetProperty("when", out var w));
        Assert.Equal(expected, w.GetString());
    }

    // PRECISION GUARD: trailing text beyond the anchored phrase = vague on-screen deixis, must fall through.
    [Theory]
    [InlineData("what was I looking at when it crashed")]
    [InlineData("what was I looking at in the report")]
    public void WhatWasILookingAt_WithTrailingText_DoesNotMatch(string utterance)
    {
        Assert.Null(_router.TryRoute(utterance, Ctx));
    }

    [Fact]
    public void UnrelatedRecallPhrasing_DoesNotMatch()
    {
        Assert.Null(_router.TryRoute("recall the last time we met", Ctx));
    }
}

/// <summary>Additive coverage for the show_recall allowlist entry (see also FastPathTests.AllowlistTests).</summary>
public sealed class RecallAllowlistTests
{
    [Fact]
    public void ShowRecall_IsAllowed() => Assert.True(FastPathAllowlist.IsAllowed("show_recall"));

    [Fact]
    public void RecallSearch_IsNotAllowed() => Assert.False(FastPathAllowlist.IsAllowed("recall_search"));

    [Fact]
    public void RecallPause_IsNotAllowed() => Assert.False(FastPathAllowlist.IsAllowed("recall_pause"));

    [Fact]
    public void RecallPurge_IsNotAllowed() => Assert.False(FastPathAllowlist.IsAllowed("recall_purge"));
}
