using System;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Axon.Core;
using Axon.Perception;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of the tier-5 grounding path (AXON_PRD.md §8 tier 5 — vision): the raw
/// Computer-Use HTTP call in <see cref="VisionGroundingClient"/> and the per-monitor CU->physical
/// math in <see cref="CoordinateHelper"/>. NO live Computer-Use calls — a fake
/// <see cref="HttpMessageHandler"/> captures the outgoing request and returns a canned response.
///
/// <para>The load-bearing invariants: the request advertises a single <c>computer_20251124</c>
/// tool, carries the <c>anthropic-beta: computer-use-2025-11-24</c> header and a base64 image block,
/// and a canned <c>tool_use</c> coordinate scales to the expected <see cref="PhysicalPoint"/> for a
/// given monitor size + CU resolution.</para>
/// </summary>
public sealed class VisionGroundingTests
{
    // ── Fake transport: captures the request, returns a canned body ────────────────────
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseJson;
        private readonly HttpStatusCode _status;

        public HttpRequestMessage? CapturedRequest { get; private set; }
        public string? CapturedBody { get; private set; }

        public CapturingHandler(string responseJson, HttpStatusCode status = HttpStatusCode.OK)
        {
            _responseJson = responseJson;
            _status = status;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedRequest = request;
            CapturedBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_responseJson),
            };
        }
    }

    private static string CannedCoordinateResponse(int cuX, int cuY) =>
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
        }.ToJsonString();

    private static ScreenshotResult ResizedShot(string base64 = "QUJD") =>
        new(JpegBytes: new byte[] { 1, 2, 3 }, Base64: base64, Label: "Resized 1024x768",
            Bounds: new PixelRect(0, 0, 1920, 1080));

    // ── Request shape: tool type + beta header + image block ───────────────────────────

    [Fact]
    public async Task LocateAsync_request_advertises_computer_tool_with_beta_header_and_image()
    {
        // A 1024x768 monitor → CU 1024x768 (DetectComputerUseResolution picks the nearest ratio).
        var handler = new CapturingHandler(CannedCoordinateResponse(512, 384));
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test", baseUrl: "https://proxy.local");

        await client.LocateAsync(ResizedShot("BASE64DATA"), "the Save button", 1024, 768);

        var req = handler.CapturedRequest!;

        // Endpoint + beta header + auth headers.
        Assert.Equal("https://proxy.local/v1/messages", req.RequestUri!.ToString());
        Assert.Contains("computer-use-2025-11-24", req.Headers.GetValues("anthropic-beta"));
        Assert.Contains("sk-test", req.Headers.GetValues("x-api-key"));
        Assert.Contains("2023-06-01", req.Headers.GetValues("anthropic-version"));

        var body = JsonNode.Parse(handler.CapturedBody!)!;

        // tools[0].type == "computer_20251124", sized to the CU resolution.
        var tool0 = body["tools"]!.AsArray()[0]!;
        Assert.Equal("computer_20251124", tool0["type"]!.GetValue<string>());
        Assert.Equal("computer", tool0["name"]!.GetValue<string>());
        Assert.Equal(1024, tool0["display_width_px"]!.GetValue<int>());
        Assert.Equal(768, tool0["display_height_px"]!.GetValue<int>());

        // First content block is the base64 JPEG image.
        var content = body["messages"]!.AsArray()[0]!["content"]!.AsArray();
        var imageBlock = content[0]!;
        Assert.Equal("image", imageBlock["type"]!.GetValue<string>());
        Assert.Equal("base64", imageBlock["source"]!["type"]!.GetValue<string>());
        Assert.Equal("image/jpeg", imageBlock["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal("BASE64DATA", imageBlock["source"]!["data"]!.GetValue<string>());

        // Followed by the locate-and-move text including the description.
        var textBlock = content[1]!;
        Assert.Equal("text", textBlock["type"]!.GetValue<string>());
        Assert.Contains("the Save button", textBlock["text"]!.GetValue<string>());
    }

    // ── Coordinate scaling: CU coordinate → physical pixel point ───────────────────────

    [Fact]
    public async Task LocateAsync_scales_CU_coordinate_to_physical_point_for_monitor()
    {
        // 1920x1080 monitor → CU 1366x768 (nearest ratio). CU center (683,384) maps to monitor
        // center: physX = 683/1366 * 1920 = 960 ; physY = 384/768 * 1080 = 540.
        var handler = new CapturingHandler(CannedCoordinateResponse(683, 384));
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test");

        var point = await client.LocateAsync(ResizedShot(), "anything", 1920, 1080);

        Assert.NotNull(point);
        Assert.Equal(960, point!.Value.X);
        Assert.Equal(540, point.Value.Y);
    }

    [Fact]
    public async Task LocateAsync_returns_null_when_no_coordinate_in_response()
    {
        // A response with only a text block (model declined to point) → null, not an exception.
        var noCoord = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = "I cannot find that element." },
            },
        }.ToJsonString();

        var handler = new CapturingHandler(noCoord);
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test");

        var point = await client.LocateAsync(ResizedShot(), "missing thing", 1920, 1080);

        Assert.Null(point);
    }

    [Fact]
    public async Task LocateAsync_throws_on_http_error_status()
    {
        var handler = new CapturingHandler("{\"error\":\"bad\"}", HttpStatusCode.BadRequest);
        using var http = new HttpClient(handler);
        using var client = new VisionGroundingClient(http, apiKey: "sk-test");

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.LocateAsync(ResizedShot(), "x", 1920, 1080));
    }

    [Fact]
    public void Ctor_rejects_empty_api_key()
    {
        Assert.Throws<ArgumentException>(() => new VisionGroundingClient(""));
        Assert.Throws<ArgumentException>(() => new VisionGroundingClient("   "));
    }

    // ── CoordinateHelper per-monitor math (pure, no P/Invoke) ──────────────────────────

    [Fact]
    public void ComputerUseToPhysicalForMonitor_scales_against_target_monitor_resolution()
    {
        // A 1920x1080 monitor → CU 1366x768. Top-left, center, and bottom-right corners.
        Assert.Equal((0, 0), CoordinateHelper.ComputerUseToPhysicalForMonitor(0, 0, 1920, 1080));
        // CU center (683,384) → physical monitor center (960,540).
        Assert.Equal((960, 540), CoordinateHelper.ComputerUseToPhysicalForMonitor(683, 384, 1920, 1080));

        // Bottom-right CU corner (1365,767) clamps to the last valid CU pixel and scales near the far edge.
        var (brX, brY) = CoordinateHelper.ComputerUseToPhysicalForMonitor(1365, 767, 1920, 1080);
        Assert.Equal((int)(1365.0 / 1366 * 1920), brX);
        Assert.Equal((int)(767.0 / 768 * 1080), brY);
    }

    [Fact]
    public void ComputerUseToPhysicalForMonitor_clamps_out_of_range_CU_coordinates()
    {
        // Coordinates beyond the CU resolution clamp to the last valid pixel (no overflow past the monitor).
        var (x, y) = CoordinateHelper.ComputerUseToPhysicalForMonitor(5000, 5000, 1920, 1080);
        Assert.True(x < 1920);
        Assert.True(y < 1080);
        Assert.Equal((int)(1365.0 / 1366 * 1920), x);   // clamps to cuW-1 = 1365
        Assert.Equal((int)(767.0 / 768 * 1080), y);     // clamps to cuH-1 = 767
    }

    [Fact]
    public void ComputerUseToPhysicalForMonitor_uses_per_monitor_resolution_not_primary()
    {
        // Two monitors of different sizes (both 16:9 → CU 1366x768), SAME CU center coordinate →
        // DIFFERENT physical points, proving the scale uses the TARGET monitor's resolution.
        var small = CoordinateHelper.ComputerUseToPhysicalForMonitor(683, 384, 1280, 720);
        var large = CoordinateHelper.ComputerUseToPhysicalForMonitor(683, 384, 1920, 1080);

        Assert.NotEqual(small, large);
        Assert.Equal((640, 360), small);   // 683/1366*1280, 384/768*720
        Assert.Equal((960, 540), large);   // 683/1366*1920, 384/768*1080
    }
}
