using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Perception;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W4 real-cost-accounting addition to <see cref="VisionGroundingClient"/>: the pure
/// <see cref="VisionGroundingClient.ParseUsage"/> parser, and the <see cref="VisionGroundingClient.UsageReported"/>
/// event firing exactly once per successful <see cref="VisionGroundingClient.LocateAsync"/> call with the
/// grounding model id and the parsed <see cref="LlmUsage"/> — including on a "not located" outcome (the
/// call still billed) and NOT firing on an HTTP error.
/// </summary>
public sealed class VisionGroundingUsageTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseJson;
        private readonly HttpStatusCode _status;

        public CapturingHandler(string responseJson, HttpStatusCode status = HttpStatusCode.OK)
        {
            _responseJson = responseJson;
            _status = status;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_responseJson) });
    }

    private static string CannedResponse(int cuX, int cuY, int inputTokens, int outputTokens, int cacheRead = 0, int cacheWrite = 0) =>
        new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "tool_use",
                    ["name"] = "computer",
                    ["input"] = new JsonObject
                    {
                        ["action"] = "mouse_move",
                        ["coordinate"] = new JsonArray { cuX, cuY },
                    },
                },
            },
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = inputTokens,
                ["output_tokens"] = outputTokens,
                ["cache_read_input_tokens"] = cacheRead,
                ["cache_creation_input_tokens"] = cacheWrite,
            },
        }.ToJsonString();

    private static ScreenshotResult ResizedShot() =>
        new(JpegBytes: new byte[] { 1, 2, 3 }, Base64: "QUJD", Label: "Resized",
            Bounds: new PixelRect(0, 0, 1920, 1080));

    // ── ParseUsage: pure parser ─────────────────────────────────────────────────

    [Fact]
    public void ParseUsage_ReadsAllFourTokenClasses()
    {
        string json = CannedResponse(0, 0, inputTokens: 120, outputTokens: 15, cacheRead: 30, cacheWrite: 8);

        LlmUsage? usage = VisionGroundingClient.ParseUsage(json);

        Assert.NotNull(usage);
        Assert.Equal(120, usage!.InputTokens);
        Assert.Equal(15, usage.OutputTokens);
        Assert.Equal(30, usage.CacheReadInputTokens);
        Assert.Equal(8, usage.CacheCreationInputTokens);
    }

    [Fact]
    public void ParseUsage_MissingUsageObject_ReturnsNull()
    {
        string json = new JsonObject { ["content"] = new JsonArray() }.ToJsonString();
        Assert.Null(VisionGroundingClient.ParseUsage(json));
    }

    [Fact]
    public void ParseUsage_MalformedJson_ReturnsNull()
    {
        Assert.Null(VisionGroundingClient.ParseUsage("{not json"));
    }

    [Fact]
    public void ParseUsage_MissingIndividualFields_DefaultToZero()
    {
        string json = new JsonObject
        {
            ["usage"] = new JsonObject { ["input_tokens"] = 50 },
        }.ToJsonString();

        LlmUsage? usage = VisionGroundingClient.ParseUsage(json);

        Assert.NotNull(usage);
        Assert.Equal(50, usage!.InputTokens);
        Assert.Equal(0, usage.OutputTokens);
        Assert.Equal(0, usage.CacheReadInputTokens);
        Assert.Equal(0, usage.CacheCreationInputTokens);
    }

    // ── UsageReported event ──────────────────────────────────────────────────────

    [Fact]
    public async Task LocateAsync_RaisesUsageReported_WithModelAndUsage_OnSuccess()
    {
        var handler = new CapturingHandler(CannedResponse(512, 384, inputTokens: 200, outputTokens: 20));
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test", model: "claude-sonnet-4-6");

        (string model, LlmUsage usage)? reported = null;
        client.UsageReported += (model, usage) => reported = (model, usage);

        await client.LocateAsync(ResizedShot(), "the Save button", 1920, 1080);

        Assert.NotNull(reported);
        Assert.Equal("claude-sonnet-4-6", reported!.Value.model);
        Assert.Equal(200, reported.Value.usage.InputTokens);
        Assert.Equal(20, reported.Value.usage.OutputTokens);
    }

    [Fact]
    public async Task LocateAsync_RaisesUsageReported_EvenWhenNoCoordinateFound()
    {
        // The model declined to point (no tool_use block), but the call still happened and was billed —
        // usage must still be reported even though LocateAsync itself returns null.
        string json = new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "cannot find it" } },
            ["usage"] = new JsonObject { ["input_tokens"] = 90, ["output_tokens"] = 5 },
        }.ToJsonString();
        var handler = new CapturingHandler(json);
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test");

        int reportCount = 0;
        LlmUsage? seen = null;
        client.UsageReported += (_, usage) => { reportCount++; seen = usage; };

        var point = await client.LocateAsync(ResizedShot(), "missing", 1920, 1080);

        Assert.Null(point);
        Assert.Equal(1, reportCount);
        Assert.Equal(90, seen!.InputTokens);
    }

    [Fact]
    public async Task LocateAsync_DoesNotRaiseUsageReported_OnHttpError()
    {
        var handler = new CapturingHandler("{\"error\":\"bad\"}", HttpStatusCode.BadRequest);
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test");

        bool fired = false;
        client.UsageReported += (_, _) => fired = true;

        await Assert.ThrowsAsync<HttpRequestException>(() => client.LocateAsync(ResizedShot(), "x", 1920, 1080));

        Assert.False(fired);
    }

    [Fact]
    public async Task LocateAsync_SubscriberException_IsSwallowed_AndDoesNotBreakGrounding()
    {
        var handler = new CapturingHandler(CannedResponse(100, 200, inputTokens: 10, outputTokens: 2));
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test");

        client.UsageReported += (_, _) => throw new InvalidOperationException("boom");

        // Must not propagate the subscriber's exception — grounding still returns its point normally.
        var point = await client.LocateAsync(ResizedShot(), "anything", 1920, 1080);

        Assert.NotNull(point);
    }

    [Fact]
    public async Task LocateAsync_WithNoSubscriber_DoesNotThrow()
    {
        var handler = new CapturingHandler(CannedResponse(1, 1, inputTokens: 1, outputTokens: 1));
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test");

        var point = await client.LocateAsync(ResizedShot(), "anything", 1920, 1080);

        Assert.NotNull(point);
    }
}
