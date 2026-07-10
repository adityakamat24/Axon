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
    // Nullable: W10 no-key degraded mode. An empty/whitespace key no longer throws at construction — it
    // leaves _client null so the app can still build the whole reasoning plane (and every LOCAL/free tool:
    // memory, reminders, tasks, clipboard, recall, notes, snippets, watchers, dictation, FastPath) with no
    // Anthropic key configured. The failure is deferred to first actual USE (StreamAsync/CountInputTokensAsync
    // — see RequireClient) with a clear, actionable message instead of killing startup outright.
    private readonly AnthropicClient? _client;

    /// <summary>
    /// Shown (as an InvalidOperationException) the first time a cloud call is actually attempted with no key
    /// configured — never at construction. Kept as a named constant so a caller/test can match on it exactly.
    /// </summary>
    internal const string NoKeyMessage =
        "No Anthropic API key configured — add one in Settings (tray → Settings… → Anthropic API " +
        "Key) to enable conversation. Local features (memory, reminders, tasks, clipboard, recall, notes, " +
        "snippets, watchers, dictation, and instant commands) keep working without it.";

    /// <param name="apiKey">The Anthropic API key (x-api-key). Empty/whitespace is now ALLOWED — the client
    /// constructs successfully in a no-cloud "local only" mode; only an actual call (StreamAsync/
    /// CountInputTokensAsync) fails, with <see cref="NoKeyMessage"/>.</param>
    /// <param name="baseUrl">Optional base URL override (e.g. an internal egress proxy). Ignored when
    /// <paramref name="apiKey"/> is empty (no client is built to apply it to).</param>
    public AnthropicLlmClient(string apiKey, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _client = null;
            return;
        }

        var options = new ClientOptions { ApiKey = apiKey };
        if (!string.IsNullOrWhiteSpace(baseUrl))
            options.BaseUrl = baseUrl;

        _client = new AnthropicClient(options);
    }

    /// <summary>Test/DI seam: inject a pre-built SDK client (e.g. one pointed at a fake transport).</summary>
    internal AnthropicLlmClient(AnthropicClient client)
        => _client = client ?? throw new ArgumentNullException(nameof(client));

    /// <summary>The single choke point every real call goes through — throws the clear no-key message instead
    /// of a bare NullReferenceException when this instance was built with no key.</summary>
    private AnthropicClient RequireClient() =>
        _client ?? throw new InvalidOperationException(NoKeyMessage);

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
            Tools = BuildTools(req.Tools, req.DeferToolLoading),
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
            Tools = BuildCountTools(req.Tools, req.DeferToolLoading),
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

    // The server-side tool-search tool's wire name (regex variant). Its TYPE discriminator
    // ("tool_search_tool_regex_20251119") is what the API keys on; the name is the handle the model
    // calls it by. Kept as a const so the offline mapping test can assert on it exactly.
    internal const string ToolSearchToolName = "tool_search_tool_regex";

    // The server-side tool-search tool's TYPE discriminator (regex variant). The API keys on this; the
    // model calls the tool by its name (ToolSearchToolName).
    internal const string ToolSearchToolType = "tool_search_tool_regex_20251119";

    // ── Tools: ToolDescriptor → SDK Tool (name/description/input_schema[/defer_loading]) ──
    // When defer is on AND at least one tool is deferred, prepend the server-side tool-search tool
    // (regex variant) so the model can load the deferred tools on demand (token control, §3.4). The
    // tool-search tool itself is NEVER deferred (the API 400s if every tool is deferred).
    private static List<ToolUnion> BuildTools(IReadOnlyList<ToolDescriptor> tools, bool defer)
    {
        bool anyDeferred = defer && AnyDeferred(tools);
        var list = new List<ToolUnion>(tools.Count + (anyDeferred ? 1 : 0));
        if (anyDeferred)
            list.Add(BuildToolSearchTool()); // Tool -> ToolUnion (implicit), same path as a custom tool
        foreach (var t in tools)
            list.Add(BuildSdkTool(t, defer));
        return list;
    }

    private static List<MessageCountTokensTool> BuildCountTools(IReadOnlyList<ToolDescriptor> tools, bool defer)
    {
        // count_tokens accepts the same tool shapes; mirror BuildTools so the pre-flight estimate matches.
        bool anyDeferred = defer && AnyDeferred(tools);
        var list = new List<MessageCountTokensTool>(tools.Count + (anyDeferred ? 1 : 0));
        if (anyDeferred)
            list.Add(BuildToolSearchTool()); // implicit Tool -> MessageCountTokensTool
        foreach (var t in tools)
            list.Add(BuildSdkTool(t, defer)); // implicit Tool -> MessageCountTokensTool
        return list;
    }

    private static bool AnyDeferred(IReadOnlyList<ToolDescriptor> tools)
    {
        foreach (var t in tools)
            if (t.DeferLoading) return true;
        return false;
    }

    /// <summary>
    /// The server-side tool-search tool (regex variant), built via the raw-dict path so it flows through
    /// the SAME <c>Tool → ToolUnion / MessageCountTokensTool</c> implicit conversions the custom tools use
    /// (avoiding the typed union's required-member + Name-is-JsonElement friction). It's a server tool, so
    /// it carries only <c>type</c> + <c>name</c> — no input_schema (FromRawUnchecked does not require one).
    /// </summary>
    private static Tool BuildToolSearchTool()
    {
        var raw = new Dictionary<string, JsonElement>
        {
            ["type"] = JsonSerializer.SerializeToElement(ToolSearchToolType),
            ["name"] = JsonSerializer.SerializeToElement(ToolSearchToolName),
        };
        return Tool.FromRawUnchecked(raw);
    }

    private static Tool BuildSdkTool(ToolDescriptor t, bool defer)
    {
        // Pass the descriptor's full JSON schema element through verbatim (lossless) so any
        // nested schema is preserved exactly as the tool advertised it.
        var raw = new Dictionary<string, JsonElement>
        {
            ["name"] = JsonSerializer.SerializeToElement(t.Name),
            ["description"] = JsonSerializer.SerializeToElement(t.Description),
            ["input_schema"] = t.InputSchema,
        };
        // Only emit defer_loading when defer is on AND this tool opted in — when off, the wire shape is
        // byte-identical to before this feature (so the cached prefix is unchanged for non-MCP turns).
        if (defer && t.DeferLoading)
            raw["defer_loading"] = JsonSerializer.SerializeToElement(true);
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
        // RequireClient() runs on first MoveNextAsync (iterator methods defer their body), i.e. the moment the
        // caller actually starts enumerating — exactly "when StreamAsync is actually called" (W10 no-key mode).
        var client = RequireClient();
        var sdkParams = BuildCreateParams(request);

        // Accumulate final usage across message_start (input/cache) and message_delta (output).
        LlmUsage usage = new(0, 0, 0, 0);
        string stopReason = "end_turn";

        await foreach (var ev in client.Messages.CreateStreaming(sdkParams, ct).WithCancellation(ct))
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
        var client = RequireClient();
        var p = BuildCountTokensParams(request);
        var result = await client.Messages.CountTokens(p, ct).ConfigureAwait(false);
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
