using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon.Reasoning;

/// <summary>
/// The MANUAL tool_use ⇄ tool_result loop (AXON_PRD.md §8/§12) that replaces the scaffold's
/// single-shot [POINT] flow. This is the crux of the milestone: every model turn that asks for a
/// tool is driven through the §12 gate pipeline — capability scope, spend cap, confirmation gate,
/// and the append-only audit log — <em>before</em> the tool is ever executed, and untrusted tool
/// output is isolated through the tool-less reader so a prompt injection in a file/web body can
/// never reach a privileged tool.
///
/// <para><b>Model choice (M1).</b> The loop runs entirely on the cheap RouterModel
/// (<c>claude-haiku-4-5</c>) — a single model keeps the loop fast and inexpensive. The
/// <see cref="ReasoningOrchestratorOptions.Model"/> seam exists precisely so a later milestone can
/// escalate hard turns to the ReasoningModel (Opus); see the comment in <see cref="RunAsync"/>.</para>
///
/// <para><b>Isolation invariant (test-enforced).</b> A raw untrusted tool body is appended ONLY to
/// the <see cref="Channel.Untrusted"/> channel; what re-enters the <see cref="Channel.Privileged"/>
/// loop as a <c>tool_result</c> is the reader's by-value extract, never the raw body.</para>
/// </summary>
public sealed class ReasoningOrchestrator : Axon.Core.IReasoningOrchestrator
{
    /// <summary>
    /// Hard cap on the number of model⇄tool rounds before the loop gives up and returns its best
    /// text. Guards against a model that ping-pongs tool calls forever (or a buggy tool that keeps
    /// the model asking). Eight rounds is generous for M1's read-only perception tier.
    /// </summary>
    public const int MaxRounds = 8;

    /// <summary>Escalate to the stronger model from this generation onward (0-based): round 2 = the 3rd model call, i.e. the turn already ran two tool rounds without finishing — a hard turn.</summary>
    private const int EscalateAfterRounds = 2;

    private readonly ILlmClient _llm;
    private readonly IToolRegistry _registry;
    private readonly IConversationStore _store;
    private readonly IUntrustedReader _untrustedReader;
    private readonly IAuditLog _audit;
    private readonly IConfirmationGate _confirmationGate;
    private readonly ICapabilityEnforcer _enforcer;
    private readonly ISpendLimiter _spendLimiter;
    private readonly ITrustPin _trustPin;
    private readonly ReasoningOrchestratorOptions _options;

    public ReasoningOrchestrator(
        ILlmClient llm,
        IToolRegistry registry,
        IConversationStore store,
        IUntrustedReader untrustedReader,
        IAuditLog audit,
        IConfirmationGate confirmationGate,
        ICapabilityEnforcer enforcer,
        ISpendLimiter spendLimiter,
        ITrustPin trustPin,
        ReasoningOrchestratorOptions options)
    {
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _untrustedReader = untrustedReader ?? throw new ArgumentNullException(nameof(untrustedReader));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _confirmationGate = confirmationGate ?? throw new ArgumentNullException(nameof(confirmationGate));
        _enforcer = enforcer ?? throw new ArgumentNullException(nameof(enforcer));
        _spendLimiter = spendLimiter ?? throw new ArgumentNullException(nameof(spendLimiter));
        _trustPin = trustPin ?? throw new ArgumentNullException(nameof(trustPin));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Runs one full reasoning turn: appends the user's transcript, then drives the model⇄tool loop
    /// until the model stops asking for tools (or the round cap is hit), returning the final spoken text.
    /// </summary>
    /// <param name="transcript">The user's (already-finalized) spoken transcript for this turn.</param>
    /// <param name="screenshots">
    /// Captured screenshots for this turn. M1 SEAM: there is no vision tool yet, so these are NOT
    /// attached to the request — the parameter and this comment mark where vision plugs in later.
    /// </param>
    public async Task<string> RunAsync(
        string transcript,
        IReadOnlyList<ScreenshotResult>? screenshots,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transcript);

        // 1. Append the user's words to the PRIVILEGED channel.
        //    M1 SEAM: screenshots are intentionally not attached — no vision tool exists yet. When a
        //    vision tool ships, the image block(s) built from `screenshots` would be added here.
        _store.AppendPrivileged(Turn.User(new TurnText(transcript)));
        _ = screenshots; // reserved for the vision milestone

        string lastAssistantText = string.Empty;
        string activeModel = _options.Model;

        // Per-turn dynamic context (board-on-screen / away-recap), snapshotted ONCE so every round of THIS turn
        // sends the identical block — a provider reading mutable app state mid-turn must not churn the request
        // (and re-pay cache writes) between rounds. Appended after the breakpoint block, so the cached
        // tools+system prefix is untouched whether this is null or not.
        string? turnContext = null;
        try { turnContext = _options.TurnContextProvider?.Invoke(); }
        catch (Exception ex) { Logger.Log($"[Reason] turn-context provider failed (ignored): {ex.Message}"); }

        // Per-turn untrusted taint (§12): set once a tool's untrusted content is distilled back into the loop, so
        // a later model-authored dangerous action (run_powershell) can warn the user it may have been influenced
        // by external content. Reset at the start of every turn.
        bool readUntrusted = false;
        TurnContext.SetReadUntrusted(false);

        for (int round = 0; round < MaxRounds; round++)
        {
            ct.ThrowIfCancellationRequested();

            // Escalation: a turn still going at the 3rd generation (round >= 2, i.e. it already ran two tool
            // rounds without finishing) is HARD — switch to the stronger EscalationModel for the rest of the turn
            // so it recovers instead of flailing/giving up. At most once per turn; simple 1–2 round turns never
            // reach here, so they stay on the cheap router model. The stronger model inherits the full
            // conversation (including the failed attempts) and continues from there.
            if (_options.EscalationModel is { Length: > 0 } esc && round >= EscalateAfterRounds && activeModel != esc)
            {
                activeModel = esc;
                Logger.Log($"[Reason] hard turn (round {round + 1}) — escalating to {esc} for the rest of the turn");
            }

            // 2a. Build the request. One cache breakpoint on the LAST system block so tools+system
            //     cache together (AXON_PRD.md §11). The active model is the router model, or the
            //     EscalationModel once a hard turn has tripped the escalation above.
            // The volatile turn-context block (if any) goes AFTER the breakpoint block: the cached prefix ends at
            // the breakpoint, so this third block re-processes each turn without ever invalidating the cache.
            SystemBlock[] systemBlocks = string.IsNullOrWhiteSpace(turnContext)
                ? new[]
                {
                    new SystemBlock(_options.SystemPrompt, CacheBreakpoint: false),
                    new SystemBlock("(tools available; answer concisely, you are spoken aloud)", CacheBreakpoint: true),
                }
                : new[]
                {
                    new SystemBlock(_options.SystemPrompt, CacheBreakpoint: false),
                    new SystemBlock("(tools available; answer concisely, you are spoken aloud)", CacheBreakpoint: true),
                    new SystemBlock(turnContext!, CacheBreakpoint: false),
                };

            var request = new LlmRequest(
                Model: activeModel,
                System: systemBlocks,
                Tools: _registry.Descriptors,
                Messages: _store.Privileged,
                MaxTokens: _options.MaxTokens,
                Thinking: ThinkingMode.Off,
                Effort: null,                 // Haiku rejects the effort param
                ToolChoice: ToolChoice.Auto,
                // SEQUENTIAL tool use (one tool per round). Parallel tool use let the model fire many tools in a
                // single message; that path produced malformed follow-up requests (tool_use blocks without all
                // their tool_result blocks → BadRequest, killing the turn). Sequential rounds ALWAYS pair one
                // tool_use with one tool_result, and it is the better UX for a §12-gated voice agent anyway —
                // each confirmation/audit resolves one action at a time, in order. The small extra latency
                // (N rounds vs one) is well worth the robustness.
                DisableParallelToolUse: true);

            // 2b. Stream and accumulate per content block, faithfully reassembling the assistant message.
            //     Wrapped in a small retry so a transient blip (rate limit, 5xx, network) doesn't abort the turn.
            StreamedMessage message = await StreamWithRetryAsync(request, ct).ConfigureAwait(false);
            lastAssistantText = message.Text;

            // Observe prompt-cache effectiveness: cacheRead > 0 means the cached tools+system prefix
            // was reused (≈10× cheaper input + lower latency). Visible in axon.log per model turn.
            Logger.Log($"[Reason] usage in={message.Usage.InputTokens} out={message.Usage.OutputTokens} " +
                       $"cacheRead={message.Usage.CacheReadInputTokens} cacheWrite={message.Usage.CacheCreationInputTokens} stop={message.StopReason}");

            // 2c. Echo the FULL assistant content array back into the privileged channel, in block order.
            //     This is REQUIRED: a follow-up turn with tool_results errors if the assistant message
            //     it answers is missing its tool_use blocks.
            if (message.AssistantBlocks.Count > 0)
                _store.AppendPrivileged(new Turn("assistant", message.AssistantBlocks));

            // 2d. Non-tool stop reasons terminate the loop.
            switch (message.StopReason)
            {
                case "tool_use":
                    break; // fall through to the gate pipeline below
                case "pause_turn":
                    continue; // server asked us to re-send to continue a long turn
                case "end_turn":
                    return message.Text; // a clean finish never carries unresolved tool_use blocks
                default:
                    // ANY other terminating stop (max_tokens, refusal, stop_sequence, unknown) can land
                    // MID-TOOL-CALL: when the response is truncated (esp. stop_reason == max_tokens) the
                    // assistant message we just stored in 2c carries tool_use block(s). Leaving those without
                    // matching tool_result blocks corrupts the conversation — the NEXT request then fails with
                    // "tool_use ids were found without tool_result blocks" and EVERY later turn is broken until
                    // restart. Close the dangling tool_use(s) with synthetic results before returning.
                    CloseDanglingToolUses(message.ToolUses);
                    return message.StopReason switch
                    {
                        "refusal" => "I'm sorry, I can't help with that.",
                        // Keep the spoken reply honest if the truncation left no usable text.
                        "max_tokens" => message.Text.Length > 0 ? message.Text : "(response was cut off before completing)",
                        _ => message.Text,
                    };
            }

            // 2e. stop_reason == tool_use: run the gate pipeline for EACH tool_use block, producing
            //     exactly one tool_result per id. A vision tool (IImageProducingTool) may ALSO hand back
            //     an image for its id; we collect it as a TurnImage in the SAME follow-up user turn so the
            //     model sees the picture alongside the tool_result it answers. Ordering is preserved
            //     (each tool's image follows its tool_result); there is still exactly one tool_result per id.
            var toolResults = new List<TurnBlock>(message.ToolUses.Count);
            foreach (AccumulatedToolUse use in message.ToolUses)
            {
                // Make any prior-untrusted taint visible to THIS tool's execution (AsyncLocal flows down into it),
                // so e.g. a run_powershell invoked after a web read warns the user about external influence.
                TurnContext.SetReadUntrusted(readUntrusted);

                GateOutcome outcome = await RunGatePipelineAsync(use, transcript, ct).ConfigureAwait(false);
                toolResults.Add(outcome.Result);
                if (outcome.Image is { } image)
                    toolResults.Add(image);

                if (outcome.ContentWasUntrusted)
                {
                    readUntrusted = true;
                    TurnContext.SetReadUntrusted(true);
                }
            }

            // 2f. One user turn carrying every tool_result (and any attached vision image), then loop.
            _store.AppendPrivileged(new Turn("user", toolResults));
        }

        // Round cap hit: return the best text we accumulated rather than looping forever.
        return lastAssistantText;
    }

    /// <summary>
    /// The §12 gate pipeline for a single tool_use block. Returns exactly one <see cref="TurnToolResult"/>
    /// for the block's id — either an is_error result (unknown tool / scope violation / spend cap /
    /// declined) or the executed tool's (possibly untrusted-isolated) content. The tool is executed ONLY
    /// after every gate has passed; a failed gate returns an error result and never calls the tool.
    ///
    /// <para>When the tool implements <see cref="IImageProducingTool"/> and executed successfully, any image
    /// it produced for this id is attached to the returned <see cref="GateOutcome.Image"/> so the loop can
    /// place it in the same follow-up user turn as the tool_result.</para>
    /// </summary>
    private async Task<GateOutcome> RunGatePipelineAsync(
        AccumulatedToolUse use, string transcript, CancellationToken ct)
    {
        // (i) Resolve the tool. An unknown name is the model hallucinating a tool — error, audit, skip.
        if (!_registry.TryGet(use.Name, out ITool tool))
        {
            await AuditAsync(use.Name, scope: "(unknown)", input: use.Input, result: "unknown_tool", ct)
                .ConfigureAwait(false);
            return new GateOutcome(new TurnToolResult(use.ToolUseId, $"unknown tool '{use.Name}'", IsError: true));
        }

        ToolDescriptor descriptor = tool.Descriptor;
        string scopeJson = SerializeScope(descriptor.Scope);
        string argsSha = Sha256Hex(CanonicalJson(use.Input));

        // (ii) Trust-pin. M1 SEAM: built-in tools are not pinned (only synthesized SKILLS are pinned,
        //      in a later milestone). _trustPin is injected and ready; nothing to verify for a built-in
        //      tool, so we skip the check here rather than fabricate a pin to verify against.
        _ = _trustPin;

        // (iii) Capability scope. A tool invoked with arguments outside its declared scope is denied
        //       BEFORE execution — the input never reaches the tool.
        try
        {
            _enforcer.EnsureWithinScope(descriptor, use.Input);
        }
        catch (ScopeViolationException ex)
        {
            await AuditAsync(use.Name, scopeJson, use.Input, "scope_violation", ct).ConfigureAwait(false);
            return new GateOutcome(new TurnToolResult(use.ToolUseId, ex.Message, IsError: true));
        }

        // (iv) Hard spend cap. No M1 tool spends money, but the path must exist and be exercised.
        if (descriptor.Scope.SpendsMoney)
        {
            bool reserved = await _spendLimiter
                .TryReserveAsync(_options.EstimatedUsdPerCall, ct).ConfigureAwait(false);
            if (!reserved)
            {
                await AuditAsync(use.Name, scopeJson, use.Input, "spend_cap_reached", ct).ConfigureAwait(false);
                return new GateOutcome(new TurnToolResult(use.ToolUseId, "spend cap reached", IsError: true));
            }
        }

        // (v) Human-in-the-loop confirmation for irreversible/external actions. A tool may refine the
        //     static descriptor flag per-invocation via IConditionalConfirmation (e.g. write_file confirms
        //     only when it would OVERWRITE an existing file; a tier-5 vision tool grounds the click and
        //     shows the target preview on the overlay during this READ-ONLY step, so the human sees where
        //     the action will land BEFORE the dialog). A tool that does not implement it keeps the exact
        //     static behavior. This decision affects ONLY whether the gate runs — scope, spend, audit,
        //     execute, and untrusted-isolation are unchanged, and confirmation still runs BEFORE execute
        //     with deny skipping the tool entirely (so a denied/not-located vision action injects nothing).
        bool needsConfirmation = tool is IConditionalConfirmation cc
            ? await cc.RequiresConfirmationAsync(use.Input, ct).ConfigureAwait(false)
            : descriptor.Scope.RequiresConfirmation;
        if (needsConfirmation)
        {
            var confirmation = new ConfirmationRequest(
                Title: $"Allow {use.Name}?",
                Detail: descriptor.Description,
                ToolName: use.Name,
                ArgsPreview: PreviewArgs(use.Input));

            bool approved = await _confirmationGate.RequestAsync(confirmation, ct).ConfigureAwait(false);
            if (!approved)
            {
                await AuditAsync(use.Name, scopeJson, use.Input, "declined", ct).ConfigureAwait(false);
                return new GateOutcome(new TurnToolResult(use.ToolUseId, "user declined", IsError: true));
            }
        }

        // (vi) Audit the dispatch BEFORE executing (so an interrupted/crashing tool still leaves a trail).
        await AuditAsync(use.Name, scopeJson, use.Input, "dispatched", ct).ConfigureAwait(false);

        // (vii) Execute. The OnToolActivity callback brackets the execute purely so a UI surface can show
        //       the running action; it is observational only and the finally guarantees the "finished"
        //       signal even if the tool throws — it never alters scope/spend/confirm/audit/isolation or flow.
        //       We ALSO log the call + outcome to axon.log (name + args preview, then ok/length or the error
        //       message) so a failing tool (e.g. a web lookup that came back empty or was blocked) is visible
        //       in the log instead of silently surfacing as "I couldn't do that".
        Logger.Log($"[Tool] → {use.Name} {PreviewArgs(use.Input)}");
        var toolTimeout = TimeSpan.FromMilliseconds(_options.ToolTimeoutMs);
        ToolResult execResult;
        // The raw input JSON rides along so the island can identify the action's TARGET (app icon badge);
        // GetRawText never throws for a parsed element and the value is only observed, never re-parsed here.
        string activityArgs = use.Input.GetRawText();
        _options.OnToolActivity?.Invoke(use.Name, activityArgs, true);
        try
        {
            // A throwing or HUNG tool must NOT abort the turn: catch and convert to an error result so the loop
            // continues (the model sees the failure and can try another approach). The WaitAsync is a generous
            // hung-tool backstop (well above the slowest legit tool — run_powershell self-bounds at 60s), not a
            // tight SLA. A genuine user cancel (barge-in) still propagates.
            execResult = await tool.ExecuteAsync(use.ToolUseId, use.Input, ct)
                .WaitAsync(toolTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // barge-in / real cancel — propagate (the finally still fires the activity-off)
        }
        catch (Exception ex)
        {
            string why = ex is TimeoutException
                ? $"timed out after {toolTimeout.TotalSeconds:0}s and was abandoned"
                : ex.Message;
            execResult = ToolResult.Error(use.ToolUseId, $"{use.Name} failed: {why}");
        }
        finally
        {
            _options.OnToolActivity?.Invoke(use.Name, activityArgs, false);
        }
        if (execResult.IsError)
            Logger.Log($"[Tool] ✗ {use.Name}: {execResult.Content}");
        else
            Logger.Log($"[Tool] ✓ {use.Name} ({execResult.Content.Length} chars" +
                       (execResult.ContentIsUntrusted ? ", untrusted→distilled)" : ")"));

        // (viii) Audit the outcome. If the tool spent money, commit the actual cost now.
        await AuditAsync(use.Name, scopeJson, use.Input, execResult.IsError ? "error" : "ok", ct)
            .ConfigureAwait(false);
        if (descriptor.Scope.SpendsMoney && !execResult.IsError)
            await _spendLimiter.CommitAsync(_options.EstimatedUsdPerCall, ct).ConfigureAwait(false);

        // (ix) Vision attachment. A successful IImageProducingTool (e.g. look_at_screen) hands back the
        //      frame it captured for THIS id; the loop will place it as a TurnImage in the same follow-up
        //      user turn as the tool_result so the model sees the screen alongside the tool's text result.
        //      Collected only on success and only for this id; everything else is unchanged.
        TurnImage? image = null;
        if (!execResult.IsError && tool is IImageProducingTool producer &&
            producer.TryTakeImage(use.ToolUseId, out TurnImage produced))
        {
            image = produced;
        }

        // (x) Untrusted isolation (CaMeL-lite). A raw untrusted body NEVER touches the privileged
        //     channel: it is appended only to the Untrusted channel, then distilled by the tool-less
        //     reader; the EXTRACT (by value) is what re-enters the privileged loop as the tool_result.
        if (execResult.ContentIsUntrusted && !execResult.IsError)
        {
            _store.AppendUntrusted(Turn.User(new TurnText(execResult.Content)));

            // Ask the tool-less reader to PRESERVE source structure (exact titles, verbatim URLs, source, date,
            // snippet) when the body is a list of results/articles/items — so the privileged model can render
            // REAL, linkable content (a news board, a table) instead of a flattened prose summary. This does NOT
            // weaken §12 isolation: the reader is still tool-less (it can't act on injected instructions); only
            // its OUTPUT FORMAT changes. For prose bodies (a file, an email) it falls back to concise text.
            string whatToExtract = transcript +
                "\n\n[Formatting] If the content is a set of results, articles, products, or items, return EACH one " +
                "as a structured entry that PRESERVES its exact title/headline, its FULL URL verbatim, the " +
                "source/site, any date, and a one-line snippet — do NOT merge them into a single summary. " +
                "Otherwise, extract the relevant text concisely. Never invent, shorten, or alter URLs — copy them exactly.";

            string extract = await _untrustedReader
                .ExtractStructuredAsync(execResult.Content, whatToExtract, ct).ConfigureAwait(false);

            return new GateOutcome(new TurnToolResult(use.ToolUseId, extract, IsError: false), image, ContentWasUntrusted: true);
        }

        // Trusted content (or an error message) re-enters the privileged loop directly — but a VERY large
        // trusted result is capped first, so one big read doesn't get re-processed on every subsequent round
        // of this turn (a real latency + token cost). Errors are short and never truncated.
        string content = execResult.IsError ? execResult.Content : CapToolResult(execResult.Content);
        return new GateOutcome(new TurnToolResult(use.ToolUseId, content, execResult.IsError), image);
    }

    /// <summary>Maximum chars of a single TRUSTED tool result that re-enters the loop (~8k tokens); larger is truncated.</summary>
    private const int MaxTrustedToolResultChars = 32_000;

    /// <summary>Truncates an oversized trusted tool result with a clear marker telling the model how to get more.</summary>
    private static string CapToolResult(string content)
    {
        if (string.IsNullOrEmpty(content) || content.Length <= MaxTrustedToolResultChars)
            return content;
        int dropped = content.Length - MaxTrustedToolResultChars;
        return content[..MaxTrustedToolResultChars] +
            $"\n\n[truncated — {dropped} more characters omitted. If you need more, call the tool again with a " +
            "narrower scope (e.g. a smaller maxBytes/maxChars/maxPages or a more specific path).]";
    }

    /// <summary>
    /// Streams one assistant message and reassembles it from the SSE-shaped events: text/thinking
    /// deltas accumulate; tool_use input_json deltas accumulate per block and are JSON-parsed at
    /// content_block_stop (never raw-string-matched); a parse failure yields an is_error tool_result
    /// for that id rather than crashing the loop. Blocks are emitted into the assistant turn in stream
    /// order so the echoed content array is faithful.
    /// </summary>
    /// <summary>Backoff schedule for transient LLM failures (3 attempts total).</summary>
    private static readonly int[] RetryDelaysMs = { 400, 1000, 2000 };

    /// <summary>
    /// Runs <see cref="StreamAndAccumulateAsync"/> with a small retry on TRANSIENT errors (rate limit / 5xx /
    /// timeout / network, per <see cref="LlmErrorClassifier"/>). Re-running is safe: the call is idempotent — it
    /// builds local accumulators and does NOT mutate the conversation store (that happens after it returns). A
    /// real user cancel (the turn's <paramref name="ct"/>) is never retried; non-transient errors fail fast.
    /// </summary>
    private async Task<StreamedMessage> StreamWithRetryAsync(LlmRequest request, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await StreamAndAccumulateAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // genuine user cancel (barge-in) — never retry
            }
            catch (Exception ex)
            {
                bool lastAttempt = attempt >= RetryDelaysMs.Length;
                if (lastAttempt || !LlmErrorClassifier.Classify(ex).Transient)
                    throw; // out of retries, or a non-transient error (auth/bad-request) — surface it
                Logger.Log($"[Reason] transient LLM error (attempt {attempt + 1}/{RetryDelaysMs.Length + 1}): {ex.Message} — retrying in {RetryDelaysMs[attempt]}ms");
                await Task.Delay(RetryDelaysMs[attempt], ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<StreamedMessage> StreamAndAccumulateAsync(LlmRequest request, CancellationToken ct)
    {
        var blocks = new Dictionary<int, BlockAccumulator>();
        var order = new List<int>();
        var textBuffer = new StringBuilder();
        string stopReason = "end_turn";
        LlmUsage usage = new(0, 0, 0, 0);

        // text_delta / thinking_delta carry no index (see Providers.cs) — they apply to the currently
        // OPEN content block, i.e. the one whose ContentBlockStart most recently fired and whose
        // ContentBlockStop has not yet arrived. tool_input_delta DOES carry its own index. We track the
        // current open block so the deltas land in the right accumulator even with interleaved blocks.
        int currentIndex = -1;

        await foreach (LlmStreamEvent evt in _llm.StreamAsync(request, ct).ConfigureAwait(false))
        {
            switch (evt)
            {
                case ContentBlockStart start:
                    if (!blocks.ContainsKey(start.Index))
                    {
                        blocks[start.Index] = new BlockAccumulator(start.BlockType, start.ToolUseId, start.ToolName);
                        order.Add(start.Index);
                    }
                    currentIndex = start.Index;
                    break;

                case TextDelta td:
                    textBuffer.Append(td.Text);
                    if (currentIndex >= 0)
                        GetOrAdd(blocks, order, currentIndex, "text").Text.Append(td.Text);
                    _options.OnReplyTextDelta?.Invoke(td.Text); // feed the streaming-TTS consumer (no-op if none)
                    break;

                case ThinkingDelta thd:
                    if (currentIndex >= 0)
                        GetOrAdd(blocks, order, currentIndex, "thinking").Text.Append(thd.Text);
                    break;

                case ToolInputDelta tid:
                    GetOrAdd(blocks, order, tid.Index, "tool_use").Json.Append(tid.PartialJson);
                    break;

                case ContentBlockStop stop:
                    if (blocks.TryGetValue(stop.Index, out var acc) && acc.Type == "tool_use")
                        acc.FinalizeToolInput();
                    if (currentIndex == stop.Index)
                        currentIndex = -1;
                    break;

                case MessageComplete complete:
                    stopReason = complete.StopReason;
                    usage = complete.Usage;
                    break;
            }
        }

        // Build the assistant content array + the parallel tool_use list, in stream order.
        var assistantBlocks = new List<TurnBlock>(order.Count);
        var toolUses = new List<AccumulatedToolUse>();

        foreach (int index in order)
        {
            BlockAccumulator acc = blocks[index];
            switch (acc.Type)
            {
                case "thinking":
                    assistantBlocks.Add(new TurnThinking(acc.Text.ToString(), acc.Signature));
                    break;

                case "text":
                    assistantBlocks.Add(new TurnText(acc.Text.ToString()));
                    break;

                case "tool_use":
                    string id = acc.ToolUseId ?? string.Empty;
                    string name = acc.ToolName ?? string.Empty;
                    assistantBlocks.Add(new TurnToolUse(id, name, acc.ParsedInput ?? EmptyObject()));
                    toolUses.Add(new AccumulatedToolUse(id, name, acc.ParsedInput ?? EmptyObject(), acc.ParseError));
                    break;
            }
        }

        return new StreamedMessage(textBuffer.ToString(), assistantBlocks, toolUses, stopReason, usage);
    }

    /// <summary>
    /// Appends a synthetic tool_result for every tool_use in a TERMINATING assistant message, so the stored
    /// history never contains a tool_use without a matching tool_result. Without this, a turn that ends
    /// mid-tool-call (most commonly <c>stop_reason == max_tokens</c> truncating the response while the model
    /// was still emitting a tool_use block) leaves a dangling tool_use, and EVERY subsequent turn then fails
    /// the Anthropic request with "tool_use ids were found without tool_result blocks". No-op when there are
    /// no tool_use blocks (the normal end_turn case never reaches here with any).
    /// </summary>
    private void CloseDanglingToolUses(IReadOnlyList<AccumulatedToolUse> toolUses)
    {
        if (toolUses.Count == 0)
            return;
        var closers = new List<TurnBlock>(toolUses.Count);
        foreach (AccumulatedToolUse use in toolUses)
            closers.Add(new TurnToolResult(use.ToolUseId, "(not run — the reply ended before this step completed)", IsError: true));
        _store.AppendPrivileged(new Turn("user", closers));
    }

    /// <summary>Appends one audit record; hashes the canonical args (never the raw args — privacy).</summary>
    private Task<long> AuditAsync(string action, string scope, JsonElement input, string result, CancellationToken ct) =>
        _audit.AppendAsync(action, scope, Sha256Hex(CanonicalJson(input)), result, ct);

    private static BlockAccumulator GetOrAdd(
        Dictionary<int, BlockAccumulator> blocks, List<int> order, int index, string type)
    {
        if (!blocks.TryGetValue(index, out var acc))
        {
            // A delta arrived before its start event (defensive — the SDK always sends start first).
            acc = new BlockAccumulator(type, null, null);
            blocks[index] = acc;
            order.Add(index);
        }
        return acc;
    }

    /// <summary>Stable, sorted-key JSON for hashing/preview so logically-equal inputs hash identically.</summary>
    private static string CanonicalJson(JsonElement input)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteCanonical(input, writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonical(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonical(prop.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                    WriteCanonical(item, writer);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static string Sha256Hex(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static string SerializeScope(CapabilityScope scope) =>
        JsonSerializer.Serialize(new
        {
            scope.RequiresConfirmation,
            scope.SpendsMoney,
            scope.FsRead,
            scope.FsWrite,
            scope.NetHosts,
            scope.TouchesUntrustedContent,
        });

    private static string PreviewArgs(JsonElement input)
    {
        string json = CanonicalJson(input);
        return json.Length <= 256 ? json : json[..256] + "…";
    }

    private static JsonElement EmptyObject() =>
        JsonDocument.Parse("{}").RootElement.Clone();

    // ── Accumulation state ────────────────────────────────────────────────────────

    /// <summary>Per-content-block accumulation state during streaming.</summary>
    private sealed class BlockAccumulator
    {
        public BlockAccumulator(string type, string? toolUseId, string? toolName)
        {
            Type = type;
            ToolUseId = toolUseId;
            ToolName = toolName;
        }

        public string Type { get; }
        public string? ToolUseId { get; }
        public string? ToolName { get; }
        public string? Signature { get; set; }
        public StringBuilder Text { get; } = new();
        public StringBuilder Json { get; } = new();
        public JsonElement? ParsedInput { get; private set; }
        public string? ParseError { get; private set; }

        /// <summary>
        /// Parse the FULL accumulated tool input JSON exactly once at content_block_stop. An empty
        /// payload is treated as the empty object (a no-argument tool call). A parse failure is recorded
        /// (not thrown) so the loop can emit an is_error tool_result for this id and keep going.
        /// </summary>
        public void FinalizeToolInput()
        {
            string raw = Json.ToString();
            if (raw.Length == 0)
            {
                ParsedInput = JsonDocument.Parse("{}").RootElement.Clone();
                return;
            }
            try
            {
                ParsedInput = JsonDocument.Parse(raw).RootElement.Clone();
            }
            catch (JsonException ex)
            {
                ParseError = $"tool input was not valid JSON: {ex.Message}";
                ParsedInput = JsonDocument.Parse("{}").RootElement.Clone();
            }
        }
    }

    /// <summary>One reassembled tool_use block ready for the gate pipeline.</summary>
    private sealed record AccumulatedToolUse(string ToolUseId, string Name, JsonElement Input, string? ParseError);

    /// <summary>
    /// The result of running the gate pipeline for one tool_use: the single tool_result for the id, plus an
    /// OPTIONAL image a vision tool produced for that id (null for every non-image tool and on any failure).
    /// </summary>
    private sealed record GateOutcome(TurnToolResult Result, TurnImage? Image = null, bool ContentWasUntrusted = false);

    /// <summary>The fully reassembled assistant message.</summary>
    private sealed record StreamedMessage(
        string Text,
        IReadOnlyList<TurnBlock> AssistantBlocks,
        IReadOnlyList<AccumulatedToolUse> ToolUses,
        string StopReason,
        LlmUsage Usage);
}

/// <summary>
/// Options for the <see cref="ReasoningOrchestrator"/> loop.
/// </summary>
/// <param name="Model">
/// The model id used for EVERY turn of the loop. M1 uses the RouterModel (<c>claude-haiku-4-5</c>) —
/// a single cheap model. SEAM: a later milestone can pass the ReasoningModel (Opus) here, or escalate
/// mid-loop, without changing the orchestrator's flow.
/// </param>
/// <param name="MaxTokens">The output token budget per model turn.</param>
/// <param name="SystemPrompt">The first (uncached) system block's text — the assistant's instructions.</param>
/// <param name="EstimatedUsdPerCall">
/// The estimated USD cost used for the spend-cap pre-check (<see cref="ISpendLimiter.TryReserveAsync"/>)
/// and the post-execution commit for any money-spending tool. No M1 tool spends money, but the value
/// must be sane so the path is correct when one does.
/// </param>
/// <param name="OnToolActivity">
/// OPTIONAL purely-observational callback raised around each tool execution as
/// <c>(toolName, argsJson, started)</c> — <c>true</c> immediately before execute, <c>false</c> in a finally
/// afterward. <c>argsJson</c> is the tool input's raw JSON, so a UI surface (the island) can show the running
/// action AND identify its target (e.g. the app being launched, for the app-icon badge); it CANNOT affect the
/// §12 gate pipeline (scope/spend/confirm/audit/isolation) or control flow. Defaults to <c>null</c>
/// (no call-site breaks; the loop behaves identically).
/// </param>
public sealed record ReasoningOrchestratorOptions(
    string Model,
    int MaxTokens,
    string SystemPrompt,
    decimal EstimatedUsdPerCall,
    Action<string, string?, bool>? OnToolActivity = null,
    // When set, a HARD turn (still calling tools after a couple of rounds) switches to THIS model (the stronger
    // ReasoningModel/Opus) for the remaining rounds so it can finish instead of giving up. null ⇒ no escalation
    // (every round uses Model). Escalation happens at most once per turn and only from the 3rd generation on, so
    // simple 1–2 round turns stay on the cheap Model.
    string? EscalationModel = null,
    // OPTIONAL: raised with each reply TEXT delta as it streams from the model, so a UI/TTS surface can speak the
    // reply sentence-by-sentence (Batch 2 streaming TTS). Observational only — it never affects the loop or gate
    // pipeline; null ⇒ no call. (Fires for every round's text; the consumer no-ops when no streaming session is active.)
    Action<string>? OnReplyTextDelta = null,
    // Hung-tool backstop in ms: a tool that doesn't return within this is abandoned with an error result so a
    // hung tool can't freeze the turn. Generous (well above the slowest legit tool) — not a tight SLA. Configurable
    // mainly so tests can exercise the timeout without waiting two minutes.
    int ToolTimeoutMs = 120_000,
    // OPTIONAL per-turn dynamic context (what's on the user's screen / what happened while they were away).
    // Snapshotted ONCE at the start of each turn and appended as a THIRD system block AFTER the cache-breakpoint
    // block, so the cached tools+system prefix stays byte-identical (the volatile context never invalidates it)
    // and the block is constant across the turn's rounds. null result ⇒ no extra block (requests are unchanged).
    Func<string?>? TurnContextProvider = null);
