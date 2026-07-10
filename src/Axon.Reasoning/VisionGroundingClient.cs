using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Perception;

namespace Axon.Reasoning;

/// <summary>
/// The real <see cref="IVisionGroundingClient"/>: a RAW <see cref="HttpClient"/> call to the
/// Anthropic Messages API using the Computer-Use grounding tool (AXON_PRD.md §8 tier 5).
///
/// <para>This does NOT go through the official Anthropic .NET SDK
/// (<see cref="AnthropicLlmClient"/>) because the SDK lacks a typed <c>computer_20251124</c>
/// binding. Instead it posts a hand-built JSON body with a single <c>computer</c> tool and the
/// <c>anthropic-beta: computer-use-2025-11-24</c> header, sends the (already CU-resized) screenshot
/// as an image block, and reads the model's <c>tool_use</c> coordinate back out — the proven
/// pattern from <c>reference/clicky_windows/Services/ClaudeService.DetectElementAsync</c>.</para>
///
/// <para>The ctor mirrors <see cref="AnthropicLlmClient"/> (apiKey + optional baseUrl) so the
/// same internal egress proxy applies to grounding traffic. The body-building +
/// response-parsing logic is factored into pure static helpers
/// (<see cref="BuildRequestBody"/>, <see cref="ParseCoordinate"/>) so the wire shape can be
/// asserted fully OFFLINE against an injected <see cref="HttpMessageHandler"/>.</para>
/// </summary>
public sealed class VisionGroundingClient : IVisionGroundingClient, IDisposable
{
    // Default base URL matches the Anthropic SDK default; overridden by the egress proxy in prod.
    private const string DefaultBaseUrl = "https://api.anthropic.com";
    private const string AnthropicVersion = "2023-06-01";
    private const string ComputerUseBeta = "computer-use-2025-11-24";
    private const string ComputerToolType = "computer_20251124";

    /// <summary>
    /// W4 real cost accounting: raised once per <see cref="LocateAsync"/> call that returns a successfully
    /// parsed response body, carrying the model id and the raw <see cref="LlmUsage"/> read off that
    /// response's <c>usage</c> object. This client deliberately only PARSES and REPORTS — it does not call
    /// into Axon.Safety directly (Axon.Reasoning talks to safety only via Axon.Core interfaces/DI, never a
    /// direct project reference — see Axon.Reasoning.csproj). The composition root subscribes and routes
    /// each report through <c>SpendLimiter.RecordUsageAsync(feature: "vision-grounding", model, usage)</c>
    /// (see W4 merge_notes for the exact App.xaml.cs wiring). Never throws from inside the raise — a
    /// subscriber's exception must not break vision grounding.
    /// </summary>
    public event Action<string, LlmUsage>? UsageReported;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly string _model;

    /// <param name="apiKey">The Anthropic API key (x-api-key).</param>
    /// <param name="baseUrl">Optional base URL override (e.g. an internal egress proxy). Mirrors
    /// <see cref="AnthropicLlmClient"/> so grounding egress takes the same path.</param>
    /// <param name="model">The grounding model. Must support the computer tool — defaults to
    /// <c>claude-sonnet-4-6</c> (the proven Computer-Use model).</param>
    public VisionGroundingClient(string apiKey, string? baseUrl = null, string? model = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key must be non-empty.", nameof(apiKey));

        _apiKey = apiKey;
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.TrimEnd('/');
        _model = string.IsNullOrWhiteSpace(model) ? "claude-sonnet-4-6" : model;
        _http = new HttpClient();
        _ownsHttp = true;
    }

    /// <summary>Test/DI seam: inject an <see cref="HttpClient"/> over a fake transport so the
    /// outgoing request + canned response can be asserted with no network.</summary>
    internal VisionGroundingClient(HttpClient http, string apiKey, string? baseUrl = null, string? model = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _ownsHttp = false;
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? "test-key" : apiKey;
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.TrimEnd('/');
        _model = string.IsNullOrWhiteSpace(model) ? "claude-sonnet-4-6" : model;
    }

    public async Task<PhysicalPoint?> LocateAsync(
        ScreenshotResult resizedShot,
        string description,
        int monitorWidth,
        int monitorHeight,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resizedShot);

        var (cuW, cuH) = CoordinateHelper.DetectComputerUseResolution(monitorWidth, monitorHeight);

        JsonObject body = BuildRequestBody(_model, resizedShot.Base64, description, cuW, cuH);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/messages")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        request.Headers.TryAddWithoutValidation("anthropic-beta", ComputerUseBeta);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Computer-Use grounding error {(int)response.StatusCode}: {json}");

        // Report usage even on a "not located" outcome (coord below can legitimately be null) — the grounding
        // call was still made and billed. Swallow a bad/absent subscriber exception; never let cost reporting
        // break the actual grounding result.
        if (ParseUsage(json) is { } usage)
        {
            try { UsageReported?.Invoke(_model, usage); }
            catch (Exception ex) { Logger.Log($"[VisionGrounding] UsageReported subscriber threw (ignored): {ex.Message}"); }
        }

        if (ParseCoordinate(json) is not { } coord)
            return null;

        var (cuX, cuY) = coord;
        var (physX, physY) = CoordinateHelper.ComputerUseToPhysicalForMonitor(
            cuX, cuY, monitorWidth, monitorHeight);
        return new PhysicalPoint(physX, physY);
    }

    /// <summary>
    /// Pure builder for the Computer-Use grounding request body: model + a single
    /// <c>computer_20251124</c> tool sized to the CU resolution, and a user message carrying the
    /// base64 JPEG image block followed by the locate-and-move text. Kept side-effect-free so
    /// tests can assert the exact wire shape.
    /// </summary>
    internal static JsonObject BuildRequestBody(
        string model, string base64Jpeg, string description, int cuW, int cuH) =>
        new()
        {
            ["model"] = model,
            ["max_tokens"] = 256,
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = ComputerToolType,
                    ["name"] = "computer",
                    ["display_width_px"] = cuW,
                    ["display_height_px"] = cuH,
                },
            },
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = "image/jpeg",
                                ["data"] = base64Jpeg,
                            },
                        },
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = $"Locate '{description}' and move the mouse to it.",
                        },
                    },
                },
            },
        };

    /// <summary>
    /// Pure parser: pulls the first <c>computer</c> tool_use block's <c>input.coordinate</c> [x,y]
    /// out of a Messages API response body. Returns null when there is no such coordinate (the
    /// element was not located). Tolerant of malformed JSON (returns null).
    /// </summary>
    internal static (int x, int y)? ParseCoordinate(string responseJson)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(responseJson); }
        catch { return null; }

        var content = node?["content"] as JsonArray;
        if (content is null)
            return null;

        foreach (var block in content)
        {
            if (block?["type"]?.GetValue<string>() != "tool_use")
                continue;
            if (block?["name"]?.GetValue<string>() != "computer")
                continue;

            var coord = block?["input"]?["coordinate"] as JsonArray;
            if (coord is null || coord.Count < 2)
                continue;

            try
            {
                int x = coord[0]!.GetValue<int>();
                int y = coord[1]!.GetValue<int>();
                return (x, y);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Pure parser: pulls the top-level <c>usage</c> object out of a Messages API response body into an
    /// <see cref="LlmUsage"/> (input/output/cache-read/cache-write tokens). Missing fields default to 0
    /// (the computer-use grounding request never sets extended thinking or tools beyond the single
    /// <c>computer</c> tool, so cache fields are commonly absent/zero). Returns null for malformed JSON or
    /// a response with no <c>usage</c> object — mirrors <see cref="ParseCoordinate"/>'s tolerance.
    /// </summary>
    internal static LlmUsage? ParseUsage(string responseJson)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(responseJson); }
        catch { return null; }

        if (node?["usage"] is not JsonObject usage)
            return null;

        return new LlmUsage(
            InputTokens: ReadInt(usage, "input_tokens"),
            OutputTokens: ReadInt(usage, "output_tokens"),
            CacheReadInputTokens: ReadInt(usage, "cache_read_input_tokens"),
            CacheCreationInputTokens: ReadInt(usage, "cache_creation_input_tokens"));
    }

    private static int ReadInt(JsonObject obj, string propertyName)
    {
        try { return obj[propertyName]?.GetValue<int>() ?? 0; }
        catch { return 0; }
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
