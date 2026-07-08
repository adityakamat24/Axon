using Axon.FastPath;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the workstream C2b FastPath entries (show_clipboard, "what did I copy") added at the catalog END,
/// plus the show_clipboard allowlist entry. Mirrors <c>ShowTasksIntentTests</c>.
/// </summary>
public sealed class ShowClipboardIntentTests
{
    private static readonly FastPathContext Ctx = new();
    private readonly FastIntentRouter _router = new(SystemClock.Instance, null);

    [Theory]
    [InlineData("show my clipboard")]
    [InlineData("show clipboard")]
    [InlineData("show my clipboard history")]
    [InlineData("show clipboard history")]
    public void ShowClipboardPhrasings_Match(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_clipboard", r!.ToolName);
        Assert.Equal(0, r.Tier);
        // Template, never UseToolResult: show_clipboard's tool result is an LLM-facing directive, same
        // reasoning as show_tasks/show_briefing.
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
        Assert.False(string.IsNullOrWhiteSpace(r.TemplateReply));
    }

    [Theory]
    [InlineData("what did I copy")]
    [InlineData("what did i copy")]
    [InlineData("what did I just copy")]
    public void WhatDidICopyPhrasings_Match(string utterance)
    {
        var r = _router.TryRoute(utterance, Ctx);
        Assert.NotNull(r);
        Assert.Equal("show_clipboard", r!.ToolName);
        Assert.Equal(ReplyStrategy.Template, r.ReplyStrategy);
    }

    // PRECISION GUARD: trailing text after "copy" makes this vague meta-chat about something already on
    // screen, not a request for clipboard history — must fall through to the LLM.
    [Theory]
    [InlineData("what did I copy it for")]
    [InlineData("what did I copy that for")]
    [InlineData("what did I copy this morning")]
    public void WhatDidICopyWithTrailingText_DoesNotMatch(string utterance)
    {
        Assert.Null(_router.TryRoute(utterance, Ctx));
    }

    [Fact]
    public void UnrelatedShowPhrasing_DoesNotMatch()
    {
        Assert.Null(_router.TryRoute("show me clips from the game", Ctx));
    }
}

/// <summary>Additive coverage for the show_clipboard allowlist entry (see also FastPathTests.AllowlistTests).</summary>
public sealed class ClipboardAllowlistTests
{
    [Fact]
    public void ShowClipboard_IsAllowed()
        => Assert.True(FastPathAllowlist.IsAllowed("show_clipboard"));

    [Fact]
    public void ClipboardClear_IsNotAllowed()
        => Assert.False(FastPathAllowlist.IsAllowed("clipboard_clear"));

    [Fact]
    public void ClipboardRestore_IsNotAllowed()
        => Assert.False(FastPathAllowlist.IsAllowed("clipboard_restore"));

    [Fact]
    public void ClipboardSearch_IsNotAllowed()
        => Assert.False(FastPathAllowlist.IsAllowed("clipboard_search"));
}
