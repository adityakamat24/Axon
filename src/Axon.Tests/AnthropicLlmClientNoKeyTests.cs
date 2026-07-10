using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Workstream W10 — no-key degraded mode: <see cref="AnthropicLlmClient"/> must tolerate an empty/whitespace
/// API key at CONSTRUCTION (so the app can build the whole reasoning plane and keep every local/free tool
/// alive with no Anthropic key configured) and fail only when a cloud call is actually attempted, with a
/// clear, actionable message. No network is touched — an empty key never reaches the SDK client.
/// </summary>
public sealed class AnthropicLlmClientNoKeyTests
{
    private static LlmRequest MinimalRequest() => new(
        Model: "claude-haiku-4-5",
        System: new[] { new SystemBlock("system", CacheBreakpoint: true) },
        Tools: Array.Empty<ToolDescriptor>(),
        Messages: new[] { Turn.User(new TurnText("hi")) },
        MaxTokens: 64);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Construction_WithEmptyOrWhitespaceKey_DoesNotThrow(string? key)
    {
        var ex = Record.Exception(() => new AnthropicLlmClient(key!, null));
        Assert.Null(ex);
    }

    [Fact]
    public async Task StreamAsync_WithNoKey_ThrowsClearMessage_OnlyWhenEnumerated()
    {
        var client = new AnthropicLlmClient("", null);

        // Getting the enumerable itself must not throw (iterator methods defer their body).
        var stream = client.StreamAsync(MinimalRequest());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in stream) { }
        });
        Assert.Contains("Anthropic API key", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Settings", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CountInputTokensAsync_WithNoKey_ThrowsClearMessage()
    {
        var client = new AnthropicLlmClient("", null);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CountInputTokensAsync(MinimalRequest()));
        Assert.Contains("Anthropic API key", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoKeyMessage_MentionsLocalFeaturesStayAlive()
    {
        // The message is the ONLY signal the user gets when a cloud turn is attempted with no key — it must
        // say what still works, not just what doesn't (W10: "stop shutting the whole app down").
        Assert.Contains("memory", AnthropicLlmClient.NoKeyMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reminders", AnthropicLlmClient.NoKeyMessage, StringComparison.OrdinalIgnoreCase);
    }
}
