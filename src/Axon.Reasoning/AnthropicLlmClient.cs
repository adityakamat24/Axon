using System.Runtime.CompilerServices;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using Axon.Core;
using SdkToolChoice = Anthropic.Models.Messages.ToolChoice;

namespace Axon.Reasoning;

/// <summary>
/// The real <see cref="ILlmClient"/> over the official Anthropic .NET SDK
/// (<c>AnthropicClient</c>, NuGet <c>Anthropic</c> 12.24.1).
///
/// <para>
/// The hot part of the mapping — our provider-neutral <see cref="LlmRequest"/> → the SDK's
/// <see cref="MessageCreateParams"/> — is factored into a PURE static function
/// (<see cref="BuildCreateParams"/>) so it can be asserted fully OFFLINE, with no network.
/// In particular it places the SINGLE <c>cache_control:{type:ephemeral}</c> breakpoint on the
/// last stable system block (the one whose <see cref="SystemBlock.CacheBreakpoint"/> is set), so
/// the tools+system prefix caches together (AXON_PRD.md §11 / prompt caching).
/// </para>
///
/// <para>
/// <see cref="StreamAsync"/> calls <c>client.Messages.CreateStreaming</c> and re-projects each SDK
/// <see cref="RawMessageStreamEvent"/> onto our <see cref="LlmStreamEvent"/> surface so the
/// orchestrator owns accumulation (input_json_delta → parse at content_block_stop) and that logic
/// stays provider-neutral and testable.
/// </para>
/// </summary>
public sealed class AnthropicLlmClient : ILlmClient
{
    private readonly AnthropicClient _client;

    /// <param name="apiKey">The Anthropic API key (x-api-key).</param>
    /// <param name="baseUrl">Optional base URL override (e.g. an internal egress proxy).</param>
    public AnthropicLlmClient(string apiKey, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key must be non-empty.", nameof(apiKey));

        var options = new ClientOptions { ApiKey = apiKey };
        if (!string.IsNullOrWhiteSpace(baseUrl))
            options.BaseUrl = baseUrl;

        _client = new AnthropicClient(options);
    }

    /// <summary>Test/DI seam: inject a pre-built SDK client (e.g. one pointed at a fake transport).</summary>
    internal AnthropicLlmClient(AnthropicClient client)
        => _client = client ?? throw new ArgumentNullException(nameof(client));

    // ── Pure mapper: LlmRequest → SDK MessageCreateParams ─────────────────────────────
    // Kept side-effect-free and SDK-typed so PromptCachePlacementTests can assert it offline.
    internal static MessageCreateParams BuildCreateParams(LlmRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);

        return new MessageCreateParams
        {
            Model = req.Model,
            MaxTokens = req.MaxTokens,
            System = BuildSystem(req.System),
            Tools = BuildTools(req.Tools),
            Messages = BuildMessages(req.Messages),
            Thinking = BuildThinking(req.Thinking),
            OutputConfig = BuildOutputConfig(req.Effort),
            ToolChoice = BuildToolChoice(req.ToolChoice, req.DisableParallelToolUse),
        };
    }

    // ── Count tokens (pre-flight spend estimate) ──────────────────────────────────────
    internal static MessageCountTokensParams BuildCountTokensParams(LlmRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);

        return new MessageCountTokensParams
        {
            Model = req.Model,
            System = BuildCountSystem(req.System),
            Tools = BuildCountTools(req.Tools),
            Messages = BuildMessages(req.Messages),
            Thinking = BuildThinking(req.Thinking),
            ToolChoice = BuildToolChoice(req.ToolChoice, req.DisableParallelToolUse),
        };
    }

    // ── System blocks: one ephemeral cache_control on the last stable block ───────────
    private static MessageCreateParamsSystem BuildSystem(IReadOnlyList<SystemBlock> blocks)
    {
        var list = new List<TextBlockParam>(blocks.Count);
        foreach (var b in blocks)
        {
            list.Add(b.CacheBreakpoint
                ? new TextBlockParam(b.Text) { CacheControl = new CacheControlEphemeral() }
                : new TextBlockParam(b.Text));
        }
        return list;
    }

    private static MessageCountTokensParamsSystem BuildCountSystem(IReadOnlyList<SystemBlock> blocks)
    {
        var list = new List<TextBlockParam>(blocks.Count);
        foreach (var b in blocks)
        {
            list.Add(b.CacheBreakpoint
                ? new TextBlockParam(b.Text) { CacheControl = new CacheControlEphemeral() }
                : new TextBlockParam(b.Text));
        }
        return list;
    }

    // ── Tools: ToolDescriptor → SDK Tool (name/description/input_schema), wrapped as ToolUnion ──
    private static List<ToolUnion> BuildTools(IReadOnlyList<ToolDescriptor> tools)
    {
        var list = new List<ToolUnion>(tools.Count);
        foreach (var t in tools)
            list.Add(BuildTool(t));
        return list;
    }

    private static List<MessageCountTokensTool> BuildCountTools(IReadOnlyList<ToolDescriptor> tools)
    {
        // count_tokens accepts the same custom-tool shape; reuse the raw Tool body.
        var list = new List<MessageCountTokensTool>(tools.Count);
        foreach (var t in tools)
            list.Add(BuildSdkTool(t)); // implicit Tool -> MessageCountTokensTool
        return list;
    }

    private static ToolUnion BuildTool(ToolDescriptor t) => BuildSdkTool(t);

    private static Tool BuildSdkTool(ToolDescriptor t)
    {
        // Pass the descriptor's full JSON schema element through verbatim (lossless) so any
        // nested schema is preserved exactly as the tool advertised it.
        var raw = new Dictionary<string, JsonElement>
        {
            ["name"] = JsonSerializer.SerializeToElement(t.Name),
            ["description"] = JsonSerializer.SerializeToElement(t.Description),
            ["input_schema"] = t.InputSchema,
        };
        return Tool.FromRawUnchecked(raw);
    }

    // ── Messages: Turn list → SDK MessageParam list ───────────────────────────────────
    private static List<MessageParam> BuildMessages(IReadOnlyList<Turn> turns)
    {
        // Coalesce adjacent same-role turns so the wire always alternates user/assistant (strict gateways 400
        // otherwise). The store is a faithful append log and CAN hold back-to-back same-role turns (e.g. a
        // max_tokens/round-cap turn's synthetic tool_result closer + the next user transcript); normalize here.
        turns = MessageNormalizer.CoalesceAdjacentSameRole(turns);
        var list = new List<MessageParam>(turns.Count);
        foreach (var turn in turns)
        {
            var content = new List<ContentBlockParam>(turn.Blocks.Count);
            foreach (var block in turn.Blocks)
                content.Add(MapBlock(block));

            list.Add(new MessageParam
            {
                Role = ParseRole(turn.Role),
                Content = content,
            });
        }
        return list;
    }

    private static Role ParseRole(string role) =>
        string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase)
            ? Role.Assistant
            : Role.User;

    private static ContentBlockParam MapBlock(TurnBlock block) => block switch
    {
        TurnText t => new TextBlockParam(t.Text),

        TurnToolUse u => new ToolUseBlockParam
        {
            ID = u.Id,
            Name = u.Name,
            Input = ToInputDictionary(u.Input),
        },

        TurnToolResult r => new ToolResultBlockParam(r.ToolUseId)
        {
            Content = r.Content,
            IsError = r.IsError,
        },

        // Signature is preserved verbatim for replay (required when thinking is echoed back).
        TurnThinking th => new ThinkingBlockParam
        {
            Thinking = th.Text,
            Signature = th.Signature ?? string.Empty,
        },

        // A base64 image content block (vision): {type:"image", source:{type:"base64", media_type, data}}.
        // ImageBlockParam.Source takes a Base64ImageSource (implicit ImageBlockParamSource conversion); its
        // MediaType ApiEnum accepts the wire string ("image/jpeg") directly. ImageBlockParam → ContentBlockParam
        // is implicit, matching the other arms.
        TurnImage img => new ImageBlockParam
        {
            Source = new Base64ImageSource
            {
                Data = img.Base64Data,
                MediaType = img.MediaType,
            },
        },

        _ => throw new NotSupportedException($"Unknown turn block type: {block.GetType().Name}"),
    };

    /// <summary>Flattens a tool-input JSON object into the SDK's top-level input dictionary.</summary>
    private static Dictionary<string, JsonElement> ToInputDictionary(JsonElement input)
    {
        var dict = new Dictionary<string, JsonElement>();
        if (input.ValueKind == JsonValueKind.Object)
            foreach (var prop in input.EnumerateObject())
                dict[prop.Name] = prop.Value.Clone();
        return dict;
    }

    // ── tool_choice ───────────────────────────────────────────────────────────────────
    private static SdkToolChoice? BuildToolChoice(Core.ToolChoice choice, bool disableParallel)
    {
        return choice.Mode switch
        {
            ToolChoiceMode.Auto => new ToolChoiceAuto { DisableParallelToolUse = disableParallel },
            ToolChoiceMode.Any => new ToolChoiceAny { DisableParallelToolUse = disableParallel },
            ToolChoiceMode.None => new ToolChoiceNone(),
            ToolChoiceMode.Tool => new ToolChoiceTool(choice.ToolName ?? throw new ArgumentException(
                                       "ToolChoiceMode.Tool requires a ToolName."))
            { DisableParallelToolUse = disableParallel },
            _ => new ToolChoiceAuto { DisableParallelToolUse = disableParallel },
        };
    }

    // ── Thinking / effort (adaptive thinking; effort omitted entirely for Haiku) ───────
    private static ThinkingConfigParam? BuildThinking(ThinkingMode mode)
    {
        if (mode != ThinkingMode.Adaptive)
            return null;
        return new ThinkingConfigAdaptive();
    }

    private static OutputConfig? BuildOutputConfig(string? effort)
        => effort is { Length: > 0 } e ? new OutputConfig { Effort = e } : null;

    // ── Streaming: SDK RawMessageStreamEvent → our LlmStreamEvent ──────────────────────
    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var sdkParams = BuildCreateParams(request);

        // Accumulate final usage across message_start (input/cache) and message_delta (output).
        LlmUsage usage = new(0, 0, 0, 0);
        string stopReason = "end_turn";

        await foreach (var ev in _client.Messages.CreateStreaming(sdkParams, ct).WithCancellation(ct))
        {
            if (ev.TryPickContentBlockStart(out var start))
            {
                var cb = start.ContentBlock;
                yield return new ContentBlockStart(
                    Index: (int)start.Index,
                    BlockType: ResolveBlockType(cb),
                    ToolUseId: string.IsNullOrEmpty(cb.ID) ? null : cb.ID,
                    ToolName: cb.TryPickToolUse(out var tu) ? tu.Name : null);
            }
            else if (ev.TryPickContentBlockDelta(out var delta))
            {
                var index = (int)delta.Index;
                var d = delta.Delta;
                if (d.TryPickText(out var td))
                    yield return new Core.TextDelta(td.Text);
                else if (d.TryPickInputJson(out var ijd))
                    yield return new ToolInputDelta(index, ijd.PartialJson);
                else if (d.TryPickThinking(out var thd))
                    yield return new Core.ThinkingDelta(thd.Thinking);
                // signature_delta / citations_delta carry no surface event in our contract.
            }
            else if (ev.TryPickContentBlockStop(out var stop))
            {
                yield return new ContentBlockStop((int)stop.Index);
            }
            else if (ev.TryPickStart(out var msgStart))
            {
                // message_start carries the prompt-side usage (input + cache tokens).
                usage = MergeStartUsage(usage, msgStart.Message.Usage);
            }
            else if (ev.TryPickDelta(out var msgDelta))
            {
                if (msgDelta.Delta.StopReason is { } sr)
                    stopReason = StopReasonToWire(sr);
                usage = MergeDeltaUsage(usage, msgDelta.Usage);
            }
            else if (ev.TryPickStop(out _))
            {
                yield return new MessageComplete(stopReason, usage);
            }
        }
    }

    public async Task<int> CountInputTokensAsync(LlmRequest request, CancellationToken ct = default)
    {
        var p = BuildCountTokensParams(request);
        var result = await _client.Messages.CountTokens(p, ct).ConfigureAwait(false);
        return (int)result.InputTokens;
    }

    // ── Stream helpers ─────────────────────────────────────────────────────────────────
    private static string ResolveBlockType(RawContentBlockStartEventContentBlock cb)
    {
        if (cb.TryPickText(out _)) return "text";
        if (cb.TryPickToolUse(out _)) return "tool_use";
        if (cb.TryPickThinking(out _)) return "thinking";
        if (cb.TryPickRedactedThinking(out _)) return "redacted_thinking";
        if (cb.TryPickServerToolUse(out _)) return "server_tool_use";
        // Fall back to the wire "type" discriminator the SDK exposes on the union.
        return cb.Type.ValueKind == JsonValueKind.String ? cb.Type.GetString() ?? "unknown" : "unknown";
    }

    private static string StopReasonToWire(ApiEnum<string, StopReason> sr)
    {
        // The ApiEnum carries the raw wire string (e.g. "tool_use"); prefer it verbatim.
        string raw = sr;
        return string.IsNullOrEmpty(raw) ? "end_turn" : raw;
    }

    private static LlmUsage MergeStartUsage(LlmUsage current, Usage u) => current with
    {
        InputTokens = (int)u.InputTokens,
        OutputTokens = (int)u.OutputTokens,
        CacheReadInputTokens = (int)(u.CacheReadInputTokens ?? 0),
        CacheCreationInputTokens = (int)(u.CacheCreationInputTokens ?? 0),
    };

    private static LlmUsage MergeDeltaUsage(LlmUsage current, MessageDeltaUsage u) => current with
    {
        // message_delta restates output tokens (and may restate input/cache); keep the latest non-null.
        InputTokens = u.InputTokens is { } i ? (int)i : current.InputTokens,
        OutputTokens = (int)u.OutputTokens,
        CacheReadInputTokens = u.CacheReadInputTokens is { } cr ? (int)cr : current.CacheReadInputTokens,
        CacheCreationInputTokens = u.CacheCreationInputTokens is { } cc ? (int)cc : current.CacheCreationInputTokens,
    };
}
