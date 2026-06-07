using System.Net.Http;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="LlmErrorClassifier"/> — the pure, SDK-agnostic mapping from an LLM-call exception to
/// (transient?, spoken message). Transient (rate-limit / 5xx / timeout / network) ⇒ the orchestrator retries
/// and the user hears "busy/connection"; non-transient (auth / bad-request) ⇒ fail fast with a key/plan hint.
/// </summary>
public sealed class LlmErrorClassifierTests
{
    [Theory]
    [InlineData("401 unauthorized")]
    [InlineData("invalid x-api-key")]
    [InlineData("authentication_error")]
    [InlineData("403 forbidden")]
    [InlineData("400 bad request")]
    public void Auth_And_BadRequest_AreNotTransient(string message)
    {
        var v = LlmErrorClassifier.Classify(new Exception(message));
        Assert.False(v.Transient);
        Assert.NotEmpty(v.SpokenMessage);
    }

    [Theory]
    [InlineData("429 rate limit exceeded")]
    [InlineData("too many requests")]
    [InlineData("529 overloaded")]
    [InlineData("503 service unavailable")]
    [InlineData("502 bad gateway")]
    [InlineData("500 internal server error")]
    public void RateLimit_And_ServerErrors_AreTransient(string message)
    {
        Assert.True(LlmErrorClassifier.Classify(new Exception(message)).Transient);
    }

    [Fact]
    public void NetworkAndTimeout_AreTransient()
    {
        Assert.True(LlmErrorClassifier.Classify(new HttpRequestException("connection refused")).Transient);
        Assert.True(LlmErrorClassifier.Classify(new TimeoutException("the operation timed out")).Transient);
        Assert.True(LlmErrorClassifier.Classify(new Exception("No such host is known")).Transient);
    }

    [Fact]
    public void InspectsInnerExceptions()
    {
        var ex = new Exception("request failed", new HttpRequestException("503 overloaded"));
        Assert.True(LlmErrorClassifier.Classify(ex).Transient);
    }

    [Fact]
    public void Auth_GivesAKeyHint()
    {
        var v = LlmErrorClassifier.Classify(new Exception("HTTP 401 Unauthorized: invalid api key"));
        Assert.Contains("key", v.SpokenMessage, System.StringComparison.OrdinalIgnoreCase);
        Assert.False(v.Transient);
    }

    [Fact]
    public void OutOfCredit_IsNotTransient_AndNamesCredits()
    {
        // The REAL body Axon hit (logged): a 400 invalid_request_error whose message is the billing wall. It must
        // NOT fall into the generic bad-request bucket — the user needs to know it's credits, not a malformed call.
        var ex = new Exception(
            "Status Code: BadRequest\n{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\"," +
            "\"message\":\"Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits.\"}}");
        var v = LlmErrorClassifier.Classify(ex);
        Assert.False(v.Transient);
        Assert.Contains("credit", v.SpokenMessage, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Something was wrong", v.SpokenMessage, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Unknown_IsNotTransient_WithGenericMessage()
    {
        var v = LlmErrorClassifier.Classify(new Exception("something weird happened"));
        Assert.False(v.Transient);
        Assert.NotEmpty(v.SpokenMessage);
    }
}
