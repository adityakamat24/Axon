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
    /// the model asking). A rich "daily briefing" legitimately chains many reads (datetime, reminders,
    /// weather, a couple of web searches + reads, calendar) before it can speak — eight rounds ran out
    /// mid-gather and the turn ended SILENT, so the ceiling is twelve.
    /// </summary>
    public const int MaxRounds = 12;

    /// <summary>Max times per turn the loop nudges a model that ended on an unfulfilled promise to actually act.</summary>
    private const int MaxPromiseNudges = 2;

    /// <summary>The nudge injected when the model narrates intent and stops instead of doing the thing.</summary>
    private const string FinishTheJobNudge =
        "You described what you were about to do but did NOT actually do it — you ended your turn on a promise. " +
        "Do it NOW: call the tool(s) needed to actually perform it (read the document, build the board, take the " +
        "action). If you genuinely cannot complete it, say specifically what is blocking you and what you DID " +
        "gather. Do not describe what you are about to do and stop again.";

    /// <summary>
    /// True if a finished (end_turn) reply reads as an unfulfilled PROMISE to keep going rather than a real
    /// answer — the "let me build you a comprehensive board:" → stop failure. Two signals: it ends with a colon
    /// (the content that should follow never came), or it contains an "about to act, right now" phrase without
    /// being a question back to the user ("let me know" / "would you like" are NOT promises — they hand the turn
    /// back deliberately). Pure + case-insensitive so it is exhaustively unit-testable.
    /// </summary>
    internal static bool LooksLikeUnfulfilledPromise(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return false;
        string t = reply.TrimEnd();
        if (t.EndsWith(':')) return true; // "…build you a board:" with nothing after it

        string lower = t.ToLowerInvariant();
        // Deliberate hand-backs are NOT promises — the model is asking the user, not stalling.
        if (lower.Contains("let me know") || lower.Contains("would you like") || lower.Contains("want me to"))
            return false;
        string[] aboutToAct =
        {
            "let me ", "i'll now", "i will now", "i'm going to", "i am going to", "give me a sec",
            "give me a second", "one moment", "hold on", "hang on", "let me go ahead", "i'll go ahead",
            "let me pull", "let me build", "let me create", "let me grab", "let me fetch", "let me check",
        };
        foreach (string p in aboutToAct)
            if (lower.Contains(p)) return true;
        return false;
    }

    /// <summary>
    /// Adaptive round-budget bonus (workstream W6 — "never discard gathered work"): a turn that has spent
    /// EVERY round so far on pure reads (descriptor tier <see cref="ToolTier.ReadOnlyPerception"/> or
    /// <see cref="ToolTier.AppApi"/>, never confirmation-gated/dangerous/state-mutating — see
    /// <see cref="IsReadOnlyDescriptor"/>) is a legitimate long information-gather (a pre-meeting brief chaining
    /// a dozen Gmail reads), not a flailing model — extending its budget costs nothing but a few more cheap
    /// read calls. The extension is granted AT MOST ONCE per turn (see the check at the bottom of the round
    /// loop) and NEVER when any round ran a tool outside that safe set, so a turn that starts mutating state
    /// still hits the honest <see cref="MaxRounds"/> cap.
    /// </summary>
    internal const int AdaptiveBonusRounds = 6;

    /// <summary>Hard ceiling on the adaptive extension: <see cref="MaxRounds"/> + <see cref="AdaptiveBonusRounds"/>.</summary>
    internal const int AdaptiveMaxRounds = MaxRounds + AdaptiveBonusRounds;

    /// <summary>
    /// C3c item 2: the confirmable FILE tools (declared in Axon.Actions/ActionTools.cs) eligible for
    /// turn-scoped batch approval. Deliberately a literal allowlist, NOT "any confirmable tool" — batching
    /// stays narrow to filesystem mutations; close_app/close_window/launch_app/run_powershell/delegate_build
    /// always re-confirm every call, matching "never covers a different tool [class of action]". Listed even
    /// though move_file/copy_file/rename_file are currently STATIC no-confirm (ActionTools.cs) — harmless: the
    /// eligibility check only matters when <c>needsConfirmation</c> is already true, so a non-confirming tool
    /// never reaches it.
    /// </summary>
    private static readonly HashSet<string> FileBatchTrustTools = new(StringComparer.Ordinal)
    {
        "write_file", "delete_file", "move_file", "copy_file", "rename_file", "create_directory",
    };

    /// <summary>
    /// Escalate to the stronger model from this generation onward (0-based). Round 4 = the 5th
    /// model call: the turn already ran FOUR tool rounds without finishing. Routine tool chains
    /// (data_lookup → show_view → reply = 3 rounds) are normal flow, not hardness — escalating at
    /// round 2 made every dashboard ask pay the expensive model with a full system-prompt cache
    /// write (observed live: ~$1.50/turn at Opus pricing, $14+ in one test morning).
    /// </summary>
    private const int EscalateAfterRounds = 4;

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

        // Re-arm the computer-use kill switch for this turn: a trip from a previous turn must never
        // pre-abort a fresh one (security review cond. 9 — the turn boundary is the only rearm point).
        ComputerUseKillSwitch.Instance.Rearm();

        // 1. Append the user's words to the PRIVILEGED channel.
        //    M1 SEAM: screenshots are intentionally not attached — no vision tool exists yet. When a
        //    vision tool ships, the image block(s) built from `screenshots` would be added here.
        _store.AppendPrivileged(Turn.User(new TurnText(transcript)));
        _ = screenshots; // reserved for the vision milestone

        string lastAssistantText = string.Empty;
        string activeModel = _options.Model;
        // Tracks whether THIS turn put a board on screen (a show_view/show_board/update_view succeeded), so a
        // turn that spends its output building the board and returns no assistant text still earns a spoken
        // handoff instead of dead air ("give me my daily updates" rendered a board but said nothing aloud).
        bool boardShownThisTurn = false;
        // Tracks the LAST tool that actually ran (any round), so an honest cap-hit fallback can name it instead
        // of a generic apology. Tracks the CURRENT round's tool_use blocks until their results are appended, so
        // a defensive close-out right before the cap-hit summary call (below) can never double-resolve an id
        // that already has a real tool_result.
        string? lastToolName = null;
        IReadOnlyList<AccumulatedToolUse> lastRoundToolUses = Array.Empty<AccumulatedToolUse>();

        // Per-turn dynamic context (board-on-screen / away-recap), snapshotted ONCE so every round of THIS turn
        // sends the identical block — a provider reading mutable app state mid-turn must not churn the request
        // (and re-pay cache writes) between rounds. Appended after the breakpoint block, so the cached
        // tools+system prefix is untouched whether this is null or not.
        string? turnContext = null;
        try { turnContext = _options.TurnContextProvider?.Invoke(); }
        catch (Exception ex) { Logger.Log($"[Reason] turn-context provider failed (ignored): {ex.Message}"); }

        // Per-turn untrusted taint (§12): set once a tool's untrusted content is distilled back into the loop, so
        // a later model-authored dangerous action (run_powershell) can warn the user it may have been influenced
        // by external content. Reset at the start of every turn — but CONSUME any pending seed first: when this
        // turn was itself initiated from untrusted-influenced content (e.g. a chip on a board built from web/news
        // data, set via TurnContext.SeedUntrustedForNextTurn before the turn), it starts tainted so the warning
        // fires even if no tool reads untrusted content this turn. Consuming clears the seed so it can't bleed.
        bool readUntrusted = TurnContext.ConsumeUntrustedSeed();
        TurnContext.SetReadUntrusted(readUntrusted);

        // C3c item 2: turn-scoped batch-approval trust ("Allow <tool> for the rest of this request"). Reset
        // at the ONE turn-boundary the orchestrator owns — never spans turns, same discipline as the taint
        // flag. THIS method — not the nested per-tool gate call — owns the authoritative set, for the exact
        // reason readUntrusted above is a local bool re-pushed every call rather than trusted to a nested
        // write: an AsyncLocal mutation inside a callee (RunOneToolGatedAsync) does not flow back out to
        // this method once that call returns, so every grant must be folded in HERE and re-pushed before
        // the next tool call (see the SetBatchTrustedTools calls below).
        TurnContext.ResetBatchTrustForNewTurn();
        var batchTrustedTools = new HashSet<string>(StringComparer.Ordinal);

        // Adaptive round budget (see AdaptiveBonusRounds): starts true, latched false the instant any round
        // runs a tool outside the safe read-only set — never reset back to true once tripped.
        bool allRoundsReadOnlySoFar = true;
        int effectiveMaxRounds = MaxRounds;

        // FINISH THE JOB: how many times this turn we've caught the model ending with an unfulfilled PROMISE
        // ("let me build you a board:", "I'll now pull that up") and nudged it to actually DO it instead of
        // narrating intent and stopping. Bounded so a model that keeps promising can't loop forever.
        int promiseNudges = 0;

        for (int round = 0; round < effectiveMaxRounds; round++)
        {
            ct.ThrowIfCancellationRequested();

            // Progress visibility: tell an optional listener (e.g. the island's Thinking panel) which round
            // this is (1-based) BEFORE any tool activity fires for it, so a UI surface can enrich its activity
            // label with round context ("reading an email (step 5)" — see IslandLogic.FriendlyAction's round
            // overload). Purely observational — never affects the loop or gate pipeline.
            _options.OnRoundStarted?.Invoke(round + 1);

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

            // W4: pre-round spend gate. At the daily cap a user turn still runs, pinned to the cheap router
            // model (never escalated); an already-escalated turn is pulled back down. Pure Core policy over
            // the ISpendLimiter interface — a metering failure never blocks the turn (fail-open, logged).
            try
            {
                decimal spentUsd = await _spendLimiter.SpentTodayAsync(ct).ConfigureAwait(false);
                var spendState = new SpendState(spentUsd, _spendLimiter.DailyCapUsd,
                    SpendPolicy.ComputeTier(spentUsd, _spendLimiter.DailyCapUsd));
                var spendDecision = SpendPolicy.Decide(spendState, SpendRequestKind.UserTurn);
                if (spendDecision.CheapModelOnly && activeModel != _options.Model)
                {
                    activeModel = _options.Model;
                    Logger.Log("[Reason] daily spend cap reached — pinned to the cheap router model for the rest of the turn");
                }
            }
            catch (Exception ex) { Logger.Log($"[Reason] spend gate check failed (ignored): {ex.Message}"); }

            // 2a. Build the request. One cache breakpoint on the LAST system block so tools+system
            //     cache together (AXON_PRD.md §11). The active model is the router model, or the
            //     EscalationModel once a hard turn has tripped the escalation above.
            // The volatile turn-context block (if any) goes AFTER the breakpoint block: the cached prefix ends at
            // the breakpoint, so this third block re-processes each turn without ever invalidating the cache.
            SystemBlock[] systemBlocks = BuildSystemBlocks(_options.SystemPrompt, turnContext);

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
                DisableParallelToolUse: true,
                // §3.4 token control: when on, MCP-bridged tools (DeferLoading=true) are deferred + the
                // tool-search tool is prepended. Default off (the manual loop can't yet echo the search
                // response blocks) ⇒ request shape unchanged.
                DeferToolLoading: _options.DeferToolLoading);

            // 2b. Stream and accumulate per content block, faithfully reassembling the assistant message.
            //     Wrapped in a small retry so a transient blip (rate limit, 5xx, network) doesn't abort the turn.
            StreamedMessage message = await StreamWithRetryAsync(request, ct).ConfigureAwait(false);
            lastAssistantText = message.Text;
            lastRoundToolUses = message.ToolUses;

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
                    // FINISH THE JOB: don't accept an unfulfilled PROMISE as the final answer. If the model
                    // ended by saying it's ABOUT to act ("let me…", "I'll now…", or a trailing colon whose
                    // content never came) rather than actually acting, nudge it once or twice to DO it — the
                    // exact failure from the onboarding log ("let me build you a comprehensive board:" → stop).
                    // Bounded by MaxPromiseNudges so a stubborn model can't loop forever; if it still only
                    // promises, we fall through and return its text so the user at least gets an honest reply.
                    if (promiseNudges < MaxPromiseNudges && LooksLikeUnfulfilledPromise(message.Text))
                    {
                        promiseNudges++;
                        Logger.Log($"[Reason] model ended on an unfulfilled promise — nudging it to actually do it (nudge {promiseNudges}/{MaxPromiseNudges})");
                        _store.AppendPrivileged(Turn.User(new TurnText(FinishTheJobNudge)));
                        continue; // loop again with tools available so it can actually perform the action
                    }
                    return FinalReply(message.Text, boardShownThisTurn); // a clean finish never carries unresolved tool_use blocks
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
            //
            //     A genuine user CANCEL (barge-in / the new CancelTurn affordance) can land while a tool is
            //     mid-execution: the gate pipeline rethrows the OperationCanceledException, so 2f below never
            //     runs and the assistant tool_use block stored in 2c above is left WITHOUT its matching
            //     tool_result — a dangling tool_use that 400s every later turn ("tool_use ids were found
            //     without tool_result blocks"). This is the same corruption a max_tokens truncation causes, so
            //     reuse the same repair: close the dangling tool_use(s) before the cancel unwinds out of the
            //     turn. (Sequential tool use means at most one tool_use here; closing all of message.ToolUses
            //     is exactly right because the partial toolResults were never appended.)
            var toolResults = new List<TurnBlock>(message.ToolUses.Count);
            try
            {
                foreach (AccumulatedToolUse use in message.ToolUses)
                {
                    lastToolName = use.Name;

                    // Adaptive round budget: an unresolvable tool name or one outside the safe read-only set
                    // latches allRoundsReadOnlySoFar false for the REST of the turn (never reset true again) —
                    // conservative on purpose: an unknown/mutating tool means this round is not a pure gather,
                    // regardless of whether the gate below ultimately denies/errors it.
                    if (!_registry.TryGet(use.Name, out ITool toolForBudgetCheck) ||
                        !IsReadOnlyDescriptor(toolForBudgetCheck.Descriptor))
                    {
                        allRoundsReadOnlySoFar = false;
                    }

                    // Make any prior-untrusted taint visible to THIS tool's execution (AsyncLocal flows down into
                    // it), so e.g. a run_powershell invoked after a web read warns the user about external influence.
                    TurnContext.SetReadUntrusted(readUntrusted);
                    // C3c item 2: likewise re-push this turn's authoritative batch-trust set before every call —
                    // see the declaration above for why a nested write can't just persist across calls on its own.
                    TurnContext.SetBatchTrustedTools(batchTrustedTools);

                    GateOutcome outcome = await RunGatePipelineAsync(use, transcript, ct).ConfigureAwait(false);

                    // Fold in a fresh batch-trust grant from THIS call (the checkbox was checked + approved) so
                    // the NEXT iteration's push above carries it forward.
                    if (outcome.BatchTrustGranted is { } grantedTool)
                        batchTrustedTools.Add(grantedTool);

                    // MCP Apps annotation hook: if the caller registered OnAfterToolResult, give it a
                    // chance to append a short note (e.g. "(Interactive app opened on the canvas.)")
                    // so the model knows a UI surface appeared.  The augmented text replaces the result
                    // in the loop; null means no change.  Never touches gate/audit/spend — purely additive.
                    TurnToolResult resultBlock = outcome.Result;
                    if (_options.OnAfterToolResult is { } annotate && !resultBlock.IsError)
                    {
                        try
                        {
                            string? augmented = annotate(use.Name, resultBlock.Content);
                            if (augmented is not null && augmented != resultBlock.Content)
                                resultBlock = resultBlock with { Content = augmented };
                        }
                        catch (Exception ex)
                        {
                            // Purely observational — never let a failing annotation break the loop — but match
                            // the file's own discipline for ignored failures (e.g. the turn-context provider
                            // above) instead of vanishing silently.
                            Logger.Log($"[Reason] tool-result annotation failed (ignored): {ex.Message}");
                        }
                    }

                    toolResults.Add(resultBlock);
                    if (!resultBlock.IsError && use.Name is "show_view" or "show_board" or "update_view")
                        boardShownThisTurn = true;
                    if (outcome.Image is { } image)
                        toolResults.Add(image);

                    if (outcome.ContentWasUntrusted)
                    {
                        readUntrusted = true;
                        TurnContext.SetReadUntrusted(true);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Deliberate cancel mid-tool — pair every tool_use of this assistant message with a synthetic
                // tool_result so the stored history stays well-formed, THEN let the cancel propagate.
                CloseDanglingToolUses(message.ToolUses);
                throw;
            }

            // 2f. One user turn carrying every tool_result (and any attached vision image), then loop.
            _store.AppendPrivileged(new Turn("user", toolResults));
            lastRoundToolUses = Array.Empty<AccumulatedToolUse>(); // every id above just got its result

            // Adaptive round budget: right as the loop is about to hit its current cap, a turn that has spent
            // EVERY round (including this one) on pure reads earns a one-time bonus instead of being cut off
            // mid-gather. Checked here (not every round) so it fires exactly once, at the boundary where it
            // would otherwise matter; the AdaptiveMaxRounds ceiling guarantees at most one extension per turn.
            if (round + 1 >= effectiveMaxRounds && effectiveMaxRounds < AdaptiveMaxRounds && allRoundsReadOnlySoFar)
            {
                int extended = Math.Min(AdaptiveMaxRounds, effectiveMaxRounds + AdaptiveBonusRounds);
                Logger.Log($"[Reason] round {round + 1} was read-only-only — extending the round budget {effectiveMaxRounds} -> {extended}");
                effectiveMaxRounds = extended;
            }
        }

        // Round cap hit: return the best text we accumulated rather than looping forever. If the model spent
        // its whole budget on tools and never spoke, don't go silent — hand off to the screen if a board was
        // shown; that reply is already truthful (a real board went up) so it stands as-is.
        string capped = FinalReply(lastAssistantText, boardShownThisTurn);
        if (!string.IsNullOrWhiteSpace(capped))
            return capped;

        // Nothing to hand back: the last round produced no text and no board went up. A bare "ran out of
        // steps, ask me again" apology is structurally dishonest here — it names neither what finished nor
        // what remains, so a follow-up like "keep going" has nothing concrete to resolve against. Defensively
        // close any tool_use the last round left unresolved (every branch above either closes dangling uses
        // itself or fully resolves them before the next round, so this is normally a no-op — but it keeps the
        // invariant airtight right before the extra call below) then ask the model itself, once, what actually
        // happened.
        CloseDanglingToolUses(lastRoundToolUses);
        return await SummarizeCapHitAsync(activeModel, turnContext, lastToolName, ct).ConfigureAwait(false);
    }

    /// <summary>Starting output budget for <see cref="SummarizeCapHitAsync"/>. Doubled ONCE if the reply itself
    /// comes back truncated (stop_reason == max_tokens) — a longer gathered history can genuinely need more
    /// than one short paragraph to answer honestly.</summary>
    internal const int CapHitSummaryMaxTokens = 300;

    /// <summary>
    /// Instructs the cap-hit summary call (tools OFF) to ANSWER from what was already gathered when that is
    /// honestly enough, falling back to a status line only when it genuinely is not. Previously this ALWAYS
    /// asked for a status report ("what completed / what remains"), even when the distilled tool results
    /// already sitting in the privileged history this call sees were a complete answer — a real turn ran 12
    /// rounds of Gmail reads to build a pre-meeting brief, hit the cap, and this call reported "here's what I
    /// did" instead of just giving the brief, discarding every bit of gathered work.
    /// </summary>
    internal const string CapHitSummaryInstruction =
        "You have used every step allowed for this request and must stop calling tools now. First, if the " +
        "information you have gathered is sufficient to answer the user's original request, ANSWER IT now, " +
        "concisely, exactly as you would if finishing normally — do not mention the step limit. Only if you " +
        "genuinely cannot answer yet, state in ONE or TWO short spoken sentences EXACTLY what you already " +
        "completed and what — if anything — still remains, concretely (name the specific thing, e.g. " +
        "\"I created the skill file but have not registered it yet\"). Do not say you will continue " +
        "automatically or ask the user to repeat themselves — they must explicitly ask you to carry on.";

    /// <summary>
    /// One extra, tools-OFF model call issued ONLY when the round budget is exhausted with nothing honest to
    /// say (see the call site). A bare "ran out of steps, ask me again" line is structurally dishonest — it
    /// names neither what finished nor what's left, so a follow-up like "keep going" has no concrete anchor.
    /// This asks the SAME model already running this turn (never swapped — a cached thread must not switch
    /// model mid-turn) to answer from what it gathered when possible, with <see cref="ToolChoiceMode.None"/> so
    /// it cannot ask for yet another tool (which would just restart the loop). Usage/stop-reason are logged
    /// exactly like every main-loop round (2b) — this call used to be a silent black box. A truncated reply
    /// (stop_reason == max_tokens) gets ONE retry at double the token budget; a refusal keeps the honest
    /// fallback rather than speaking the model's refusal text. The reply becomes the turn's spoken text AND is
    /// appended to history so a follow-up utterance has something real to resume from. If the call fails
    /// outright or comes back blank, falls back to an honest line naming the last tool that ran — never
    /// promising automatic resumption.
    /// </summary>
    private async Task<string> SummarizeCapHitAsync(
        string activeModel, string? turnContext, string? lastToolName, CancellationToken ct)
    {
        int maxTokens = CapHitSummaryMaxTokens;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var request = new LlmRequest(
                    Model: activeModel,
                    System: BuildSystemBlocks(_options.SystemPrompt, turnContext, new SystemBlock(CapHitSummaryInstruction)),
                    Tools: _registry.Descriptors,
                    Messages: _store.Privileged,
                    MaxTokens: maxTokens,
                    Thinking: ThinkingMode.Off,
                    Effort: null,                  // Haiku rejects the effort param; never varied per-model elsewhere either
                    ToolChoice: ToolChoice.None,    // tools off — this call must never spawn another tool round
                    DisableParallelToolUse: true,
                    DeferToolLoading: _options.DeferToolLoading);

                StreamedMessage message = await StreamWithRetryAsync(request, ct).ConfigureAwait(false);

                // Same usage/stop-reason visibility as the main loop (2b) — a truncated or refused cap-hit
                // reply used to look identical to a healthy one in the log.
                Logger.Log($"[Reason] cap-hit summary usage in={message.Usage.InputTokens} out={message.Usage.OutputTokens} " +
                           $"cacheRead={message.Usage.CacheReadInputTokens} cacheWrite={message.Usage.CacheCreationInputTokens} stop={message.StopReason}");

                // The reply itself was cut off — retry ONCE with double the budget instead of speaking (or
                // falling back on) a half-finished answer. Do not store this truncated half; only the retry's
                // outcome (success below, or the fallback at the bottom) is persisted.
                if (message.StopReason == "max_tokens" && attempt == 0)
                {
                    maxTokens *= 2;
                    Logger.Log($"[Reason] round cap hit — summary itself was truncated; retrying once with MaxTokens={maxTokens}");
                    continue;
                }

                if (message.AssistantBlocks.Count > 0)
                    _store.AppendPrivileged(new Turn("assistant", message.AssistantBlocks));

                if (message.StopReason == "refusal")
                {
                    // Keep the honest fallback (names the last tool that ran) rather than speaking the model's
                    // own refusal text as the turn's reply.
                    Logger.Log("[Reason] round cap hit — summary call refused; using the honest fallback");
                    break;
                }

                if (!string.IsNullOrWhiteSpace(message.Text))
                {
                    Logger.Log("[Reason] round cap hit — spoke the constrained summary reply");
                    return message.Text;
                }
                Logger.Log("[Reason] round cap hit — summary call returned no text; using the honest fallback");
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // genuine user cancel — never swallow
            }
            catch (Exception ex)
            {
                Logger.Log($"[Reason] round cap hit — summary call failed, using the honest fallback: {ex.Message}");
                break;
            }
        }

        // Store the fallback too (not just the primary path above) so the NEXT turn's history still has a
        // concrete anchor to resolve a follow-up against, instead of silently keeping the stale unresolved
        // tool_use round as the last thing said.
        string fallback = HonestCapHitFallback(lastToolName);
        _store.AppendPrivileged(Turn.Assistant(new TurnText(fallback)));
        return fallback;
    }

    /// <summary>An honest cap-hit line: names the last tool that ran (if any) and promises nothing.</summary>
    private static string HonestCapHitFallback(string? lastToolName) =>
        lastToolName is { Length: > 0 }
            ? $"I ran out of steps before finishing that — the last thing I did was run '{lastToolName}'. " +
              "I won't pick this up on my own, so let me know what you'd like next."
            : "I ran out of steps before finishing that, and I won't pick this up on my own — let me know what you'd like next.";

    /// <summary>
    /// The spoken reply for a finished turn: the model's own text when it has any, otherwise — if this turn
    /// rendered a board — a short verbal handoff so a board-only turn is never silent. (A genuinely empty,
    /// board-less reply stays empty: that's a deliberate end_turn with nothing to say.)
    /// </summary>
    private static string FinalReply(string text, bool boardShownThisTurn) =>
        !string.IsNullOrWhiteSpace(text) ? text
        : boardShownThisTurn ? "Here's that on your screen."
        : text;

    /// <summary>
    /// True when a tool descriptor is a pure, side-effect-free READ, safe to let a turn run past
    /// <see cref="MaxRounds"/> under the adaptive round budget: <see cref="ToolTier.ReadOnlyPerception"/> or
    /// <see cref="ToolTier.AppApi"/>, not confirmation-gated, not dangerous (no spend/fs-write), and not
    /// persisting app state (<see cref="CapabilityScope.MutatesState"/>). Descriptor-driven — no name matching.
    /// Deliberately mirrors <c>Axon.App.BoardHost.IsToolReadOnly</c>'s exact bar (same invariant: safe for
    /// unattended repetition) as an independent copy, since Axon.Reasoning cannot reference Axon.App.
    /// </summary>
    internal static bool IsReadOnlyDescriptor(ToolDescriptor descriptor) =>
        (descriptor.Tier == ToolTier.ReadOnlyPerception || descriptor.Tier == ToolTier.AppApi)
        && !descriptor.Scope.RequiresConfirmation
        && !descriptor.Scope.IsDangerous
        && !descriptor.Scope.MutatesState;

    /// <summary>
    /// Builds the system-block array for one request: the instructions block, then the ONE cache breakpoint
    /// block (tools+system cache together — AXON_PRD.md §11), then the volatile per-turn context block (if
    /// any) AFTER the breakpoint so it never invalidates the cached prefix, then an optional trailing
    /// <paramref name="extra"/> block (used only by the one-off cap-hit summary call). Shared by every round of
    /// <see cref="RunAsync"/> and by <see cref="SummarizeCapHitAsync"/> so the two never drift apart.
    /// </summary>
    private static SystemBlock[] BuildSystemBlocks(string systemPrompt, string? turnContext, SystemBlock? extra = null)
    {
        var blocks = new List<SystemBlock>(4)
        {
            new SystemBlock(TodayLine() + systemPrompt, CacheBreakpoint: false),
            new SystemBlock("(tools available; answer concisely, you are spoken aloud)", CacheBreakpoint: true),
        };
        if (!string.IsNullOrWhiteSpace(turnContext))
            blocks.Add(new SystemBlock(turnContext!, CacheBreakpoint: false));
        if (extra is { } e)
            blocks.Add(e);
        return blocks.ToArray();
    }

    /// <summary>
    /// "Today is Thursday, 2026-07-09." (local date/weekday), computed fresh each request. The system prompt
    /// otherwise carries NO notion of the current date or weekday — the direct cause of a live bug: asked to
    /// set a reminder for "Friday 9am", the model (with no weekday context) computed the wrong ISO date by
    /// hand. Folded into the FIRST system block's text (not a separate block) so the cached tools+system
    /// prefix's BLOCK COUNT/POSITION never shifts; the prefix still only invalidates at most once a day (an
    /// acceptable, expected cache miss), not per turn — unlike <c>turnContext</c>, which changes per turn and
    /// deliberately stays a separate block AFTER the cache breakpoint.
    /// </summary>
    private static string TodayLine()
    {
        DateTime now = DateTime.Now;
        return $"Today is {now:dddd}, {now:yyyy-MM-dd}.\n\n";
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
    private Task<GateOutcome> RunGatePipelineAsync(
        AccumulatedToolUse use, string transcript, CancellationToken ct) =>
        RunOneToolGatedAsync(use.Name, use.Input, use.ToolUseId, transcript, ct);

    /// <summary>
    /// THE single §12 gate pipeline for one tool invocation — shared by the LLM tool-use loop
    /// (<see cref="RunGatePipelineAsync"/>) and the fast path (<see cref="ExecuteToolGatedAsync"/>) so the
    /// safety substrate (trust pin, scope, spend, confirmation incl. <see cref="IConditionalConfirmation"/>,
    /// audit before/after, hung-tool timeout, untrusted isolation) is defined in exactly ONE place and can
    /// never drift between the two callers (single-source — see tasks/lessons.md). Returns exactly one
    /// <see cref="TurnToolResult"/> for <paramref name="toolUseId"/>; the tool runs ONLY after every gate
    /// passes and a failed gate returns an error result without ever calling the tool.
    /// </summary>
    private async Task<GateOutcome> RunOneToolGatedAsync(
        string toolName, JsonElement input, string toolUseId, string transcript, CancellationToken ct,
        bool distillUntrusted = true)
    {
        // (i) Resolve the tool. An unknown name is the model hallucinating a tool — error, audit, skip.
        if (!_registry.TryGet(toolName, out ITool tool))
        {
            await AuditAsync(toolName, scope: "(unknown)", input: input, result: "unknown_tool", ct)
                .ConfigureAwait(false);
            return new GateOutcome(new TurnToolResult(toolUseId, $"unknown tool '{toolName}'", IsError: true));
        }

        ToolDescriptor descriptor = tool.Descriptor;
        string scopeJson = SerializeScope(descriptor.Scope);

        // (ii) Trust-pin. M1 SEAM: built-in tools are not pinned (only synthesized SKILLS are pinned,
        //      in a later milestone). _trustPin is injected and ready; nothing to verify for a built-in
        //      tool, so we skip the check here rather than fabricate a pin to verify against.
        _ = _trustPin;

        // (iii) Capability scope. A tool invoked with arguments outside its declared scope is denied
        //       BEFORE execution — the input never reaches the tool.
        try
        {
            _enforcer.EnsureWithinScope(descriptor, input);
        }
        catch (ScopeViolationException ex)
        {
            await AuditAsync(toolName, scopeJson, input, "scope_violation", ct).ConfigureAwait(false);
            return new GateOutcome(new TurnToolResult(toolUseId, ex.Message, IsError: true));
        }

        // (iv) Hard spend cap. No M1 tool spends money, but the path must exist and be exercised.
        if (descriptor.Scope.SpendsMoney)
        {
            bool reserved = await _spendLimiter
                .TryReserveAsync(_options.EstimatedUsdPerCall, ct).ConfigureAwait(false);
            if (!reserved)
            {
                await AuditAsync(toolName, scopeJson, input, "spend_cap_reached", ct).ConfigureAwait(false);
                return new GateOutcome(new TurnToolResult(toolUseId, "spend cap reached", IsError: true));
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
            ? await cc.RequiresConfirmationAsync(input, ct).ConfigureAwait(false)
            : descriptor.Scope.RequiresConfirmation;

        // Set (below, only on a fresh grant this call) and threaded into every GateOutcome return from here
        // on — see the GateOutcome.BatchTrustGranted remarks for why this can't just write TurnContext here.
        string? batchTrustGrantedTool = null;

        // C3c item 2: turn-scoped batch approval. A confirmable FILE tool (write_file/delete_file/move_file
        // — the "FILE" tools declared in ActionTools.cs) that the user already approved with the dialog's
        // "Allow <tool> for the rest of this request" checkbox skips its dialog for the REST OF THIS TURN
        // ONLY (TurnContext clears the grant at every turn start — see RunAsync). Never on a tainted turn:
        // external content narrows every relaxation straight back to a per-call dialog, identically to the
        // session-trust rule the UIA tools enforce themselves in RequiresConfirmationAsync.
        bool batchTrustEligible = !TurnContext.ReadUntrustedThisTurn && FileBatchTrustTools.Contains(toolName);
        if (needsConfirmation && batchTrustEligible && TurnContext.IsToolTrustedForTurn(toolName))
            needsConfirmation = false;

        if (needsConfirmation)
        {
            // W5 informed confirmations: a tool may supply an EXACT human account of what THIS invocation
            // will do (path/recipient/literal text/byte count AND timing/reversibility) via
            // IConfirmationDetailProvider, replacing the generic static descriptor.Description that used to
            // be the ONLY thing the dialog ever showed — the email-send incident: "sends a calendar invite"
            // gave no hint the send happens NOW, not on the Friday the user asked for. Purely advisory: a
            // tool that doesn't implement the interface, or whose call throws or returns blank, falls back to
            // the exact static description — this can only make a confirmation MORE informative, never less.
            string richDescription = descriptor.Description;
            if (tool is IConfirmationDetailProvider detailProvider)
            {
                try
                {
                    string? provided = await detailProvider.DescribeConfirmationAsync(input, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(provided))
                        richDescription = provided!;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // genuine user cancel — never swallow
                }
                catch (Exception ex)
                {
                    Logger.Log($"[Reason] confirmation detail provider for {toolName} failed — falling back to the static description: {ex.Message}");
                }
            }

            // §12 taint banner (security review cond. 2): when untrusted/external content has entered this turn
            // (a web page, file body, screen text, or a board built from web/news data), EVERY confirmed
            // dangerous action — run_powershell, launch_app, vision-act click/type, the tier-4 UIA actuation —
            // prepends a warning so the human knows the action may have been steered by attacker-influenced
            // content. Centralized here so no dangerous tool can forget it. Screen-read injection is the #1
            // threat for the computer-use surface, so this is a hard gate condition for enabling it.
            string detail = TurnContext.ReadUntrustedThisTurn
                ? "⚠ This action may have been INFLUENCED BY EXTERNAL CONTENT read earlier this turn " +
                  "(a web page, file, screen text, or board data). Confirm only if you expect it.\n\n" +
                  richDescription
                : richDescription;

            // C3c item 1: a tool may offer the dialog's "Allow <verb> in <app> for the rest of this session"
            // checkbox by implementing ISessionTrustable (only the Tier-4 UIA tools do). Never offered on a
            // tainted turn — the same "narrower than granted" rule as the batch-trust skip above.
            (string ProcessName, string Verb)? trustKey = !TurnContext.ReadUntrustedThisTurn && tool is ISessionTrustable st
                ? st.SessionTrustKey(input)
                : null;

            // The mutable box the confirmation UI flips when its trust checkbox was checked. Only handed out
            // when a checkbox is actually offered; the UI never sees this at all otherwise. Read back BELOW,
            // after the gate's Task completes — never written here — so the readback is well-ordered by the
            // Task's own completion (a memory barrier), no lock needed.
            var rememberChoice = trustKey is not null || batchTrustEligible
                ? new System.Runtime.CompilerServices.StrongBox<bool>(false)
                : null;

            var confirmation = new ConfirmationRequest(
                Title: $"Allow {toolName}?",
                Detail: detail,
                ToolName: toolName,
                ArgsPreview: PreviewArgs(input),
                SessionTrustProcess: trustKey?.ProcessName,
                SessionTrustVerb: trustKey?.Verb,
                OfferBatchTrust: batchTrustEligible,
                RememberChoice: rememberChoice);

            var confirmStopwatch = System.Diagnostics.Stopwatch.StartNew();
            bool approved = await _confirmationGate.RequestAsync(confirmation, ct).ConfigureAwait(false);
            confirmStopwatch.Stop();

            // W5 approval-chain observability: the email-send incident found the ENTIRE approval chain wrote
            // zero log/audit events, so a granted confirmation was unprovable after the fact. A DISTINCT audit
            // ACTION row (never the tool name — see GlassBoards.IsDestructive, which now classifies by
            // Result) is emitted HERE, in the single canonical gate pipeline every surface (island, phone)
            // funnels through, so exactly one row exists per human decision regardless of which surface
            // answered. Deliberately a NEW row (not folded into the "declined"/"dispatched" rows below) so the
            // confirmation DECISION itself — and how long the human took — is provable independent of whether
            // the tool went on to succeed or fail.
            Logger.Log($"[Confirm] {(approved ? "GRANTED" : "DENIED")} {toolName} in {confirmStopwatch.ElapsedMilliseconds}ms");
            await AuditAsync(
                approved ? "confirm.granted" : "confirm.denied",
                scopeJson, input,
                $"{toolName} {(approved ? "approved" : "declined")} in {confirmStopwatch.ElapsedMilliseconds}ms",
                ct).ConfigureAwait(false);

            if (!approved)
            {
                await AuditAsync(toolName, scopeJson, input, "declined", ct).ConfigureAwait(false);
                return new GateOutcome(new TurnToolResult(toolUseId, "user declined", IsError: true));
            }

            // W5: let a tool remember a human approved THIS exact tool at least once (e.g. an MCP tool a
            // server hinted read-only can relax to low-friction only AFTER a real human approval, never on
            // the hint alone — see IApprovalMemory). Never called on a decline (returned above).
            if (tool is IApprovalMemory approvalMemory)
                approvalMemory.MarkApproved(input);

            // Commit the trust grant — on THIS (the orchestrator's own) async flow, never the UI thread —
            // only now that the gate resolved APPROVED and the checkbox was checked. Exactly one of the two
            // branches can fire per request: trustKey and batchTrustEligible are set by disjoint tool sets.
            if (rememberChoice is { Value: true })
            {
                if (trustKey is not null && tool is ISessionTrustable grantable)
                    grantable.GrantSessionTrust(input);
                else if (batchTrustEligible)
                    // NOTE: cannot call TurnContext directly here — this method is a nested async call from
                    // RunAsync's loop, and an AsyncLocal write made inside a callee does NOT flow back to the
                    // caller once this call returns (the same reason RunAsync itself re-asserts
                    // SetReadUntrusted before every tool call rather than trusting a nested write). Signal
                    // the grant back through GateOutcome instead; RunAsync folds it into its OWN authoritative
                    // set and re-pushes it via TurnContext.SetBatchTrustedTools before the NEXT tool call.
                    batchTrustGrantedTool = toolName;
            }
        }

        // (vi) Audit the dispatch BEFORE executing (so an interrupted/crashing tool still leaves a trail).
        await AuditAsync(toolName, scopeJson, input, "dispatched", ct).ConfigureAwait(false);

        // (vii) Execute. The OnToolActivity callback brackets the execute purely so a UI surface can show
        //       the running action; it is observational only and the finally guarantees the "finished"
        //       signal even if the tool throws — it never alters scope/spend/confirm/audit/isolation or flow.
        //       We ALSO log the call + outcome to axon.log (name + args preview, then ok/length or the error
        //       message) so a failing tool (e.g. a web lookup that came back empty or was blocked) is visible
        //       in the log instead of silently surfacing as "I couldn't do that".
        Logger.Log($"[Tool] → {toolName} {PreviewArgs(input)}");
        var toolTimeout = TimeSpan.FromMilliseconds(_options.ToolTimeoutMs);
        ToolResult execResult;
        // The raw input JSON rides along so the island can identify the action's TARGET (app icon badge);
        // GetRawText never throws for a parsed element and the value is only observed, never re-parsed here.
        string activityArgs = input.GetRawText();
        _options.OnToolActivity?.Invoke(toolName, activityArgs, true);
        try
        {
            // A throwing or HUNG tool must NOT abort the turn: catch and convert to an error result so the loop
            // continues (the model sees the failure and can try another approach). The WaitAsync is a generous
            // hung-tool backstop (well above the slowest legit tool — run_powershell self-bounds at 60s), not a
            // tight SLA. A genuine user cancel (barge-in) still propagates.
            execResult = await tool.ExecuteAsync(toolUseId, input, ct)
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
            execResult = ToolResult.Error(toolUseId, $"{toolName} failed: {why}");
        }
        finally
        {
            _options.OnToolActivity?.Invoke(toolName, activityArgs, false);
        }
        // The label must reflect what ACTUALLY happens below, not just whether the content is untrusted: a
        // board source (distillUntrusted:false) returns the RAW body for on-screen rendering and never reaches
        // the distiller (see step (x)) — logging "distilled" for that case would be flatly wrong and the
        // owner's debugging workflow reads this exact line.
        if (execResult.IsError)
            Logger.Log($"[Tool] ✗ {toolName}: {execResult.Content}");
        else if (execResult.ContentIsUntrusted)
            Logger.Log($"[Tool] ✓ {toolName} ({execResult.Content.Length} chars, " +
                       (distillUntrusted ? "untrusted→distilled)" : "untrusted→raw(board))"));
        else
            Logger.Log($"[Tool] ✓ {toolName} ({execResult.Content.Length} chars)");

        // (viii) Audit the outcome. If the tool spent money, commit the actual cost now.
        await AuditAsync(toolName, scopeJson, input, execResult.IsError ? "error" : "ok", ct)
            .ConfigureAwait(false);
        if (descriptor.Scope.SpendsMoney && !execResult.IsError)
            await _spendLimiter.CommitAsync(_options.EstimatedUsdPerCall, ct).ConfigureAwait(false);

        // (ix) Vision attachment. A successful IImageProducingTool (e.g. look_at_screen) hands back the
        //      frame it captured for THIS id; the loop will place it as a TurnImage in the same follow-up
        //      user turn as the tool_result so the model sees the screen alongside the tool's text result.
        //      Collected only on success and only for this id; everything else is unchanged.
        TurnImage? image = null;
        if (!execResult.IsError && tool is IImageProducingTool producer &&
            producer.TryTakeImage(toolUseId, out TurnImage produced))
        {
            image = produced;
        }

        // (x) Untrusted isolation (CaMeL-lite). A raw untrusted body NEVER touches the privileged
        //     channel: it is appended only to the Untrusted channel, then distilled by the tool-less
        //     reader; the EXTRACT (by value) is what re-enters the privileged loop as the tool_result.
        if (execResult.ContentIsUntrusted && !execResult.IsError)
        {
            // Board-source path: the result is serialized to the WebView as DATA (list items, chart
            // points, a stream URL) and NEVER re-enters an LLM, so the §12 distillation is both
            // unnecessary AND destructive — it would summarize the structured items/stream the board
            // binds to into prose, and a slow distillation (it's a Haiku call) blanks the board when it
            // times out. Return the RAW result for rendering and do NOT touch the conversation's
            // untrusted channel (a background refresh timer is not a turn). Isolation is preserved
            // elsewhere: the board ACTION/chip path carries its own untrusted taint (CanvasGate + the
            // companion's per-turn flag) and axboard.js HTML-escapes every rendered value. The board host
            // only ever runs read-only, non-confirm, non-dangerous tools here (BoardHost.IsToolReadOnly).
            if (!distillUntrusted)
                return new GateOutcome(
                    new TurnToolResult(toolUseId, CapToolResult(execResult.Content), IsError: false),
                    image, ContentWasUntrusted: true, BatchTrustGranted: batchTrustGrantedTool);

            _store.AppendUntrusted(Turn.User(new TurnText(execResult.Content)));

            // Ask the tool-less reader to PRESERVE source structure (exact titles, verbatim URLs, source, date,
            // snippet) when the body is a list of results/articles/items — so the privileged model can render
            // REAL, linkable content (a news board, a table) instead of a flattened prose summary. This does NOT
            // weaken §12 isolation: the reader is still tool-less (it can't act on injected instructions); only
            // its OUTPUT FORMAT changes. For prose bodies (a file, an email) it falls back to concise text.
            string whatToExtract = transcript +
                "\n\n[Formatting] If the content is a set of results, articles, products, files, emails, or items, " +
                "return EACH one as a structured entry that PRESERVES its exact title/headline, its FULL URL " +
                "verbatim, AND — critically — every IDENTIFIER exactly as given (id, file_id, fileId, message_id, " +
                "messageId, document_id, documentId, thread_id, threadId, event_id, or any similar handle) so the " +
                "assistant can OPEN that exact item on the next step; also keep the source/site, any date, and a " +
                "one-line snippet — do NOT merge them into a single summary and NEVER drop or paraphrase an id. " +
                "For calendar events, appointments, flights, or anything with a time, PRESERVE every start/end " +
                "time EXACTLY as given INCLUDING its timezone or UTC offset — never strip, convert, or flatten " +
                "the zone. " +
                "Otherwise, extract the relevant text concisely. Never invent, shorten, or alter URLs or ids — copy them exactly.";

            // Pre-cap the raw body before distillation. This cap now works WITH UntrustedReader's two-half
            // chunking (a body over its ChunkThresholdChars is split into two sequential distillations so the
            // TAIL is preserved, not dropped) — so the cap must be high enough to let a real large result reach
            // the chunker instead of being HEAD-truncated below the threshold (which used to defeat the chunker:
            // a body pre-capped to 12k could never recover its tail). 32k chars (~8k tokens) covers the largest
            // MCP results and the actionable body of any result; beyond that a head truncation is still strictly
            // better than the old total-loss timeout. The FULL body still goes to the untrusted audit channel
            // above (_store.AppendUntrusted) — only the distiller input is capped. Keep this comfortably above
            // UntrustedReader.ChunkThresholdChars so the chunk path engages for genuinely large bodies.
            const int MaxDistillInputChars = 32_000;
            string bodyToDistill = execResult.Content.Length <= MaxDistillInputChars
                ? execResult.Content
                : execResult.Content[..MaxDistillInputChars] +
                  "\n\n[body truncated before distillation — ask for fewer items if you need the tail]";
            string extract = await _untrustedReader
                .ExtractStructuredAsync(bodyToDistill, whatToExtract, ct).ConfigureAwait(false);

            return new GateOutcome(
                new TurnToolResult(toolUseId, extract, IsError: false),
                image, ContentWasUntrusted: true, BatchTrustGranted: batchTrustGrantedTool);
        }

        // Trusted content (or an error message) re-enters the privileged loop directly — but a VERY large
        // trusted result is capped first, so one big read doesn't get re-processed on every subsequent round
        // of this turn (a real latency + token cost). Errors are short and never truncated.
        string content = execResult.IsError ? execResult.Content : CapToolResult(execResult.Content);
        return new GateOutcome(
            new TurnToolResult(toolUseId, content, execResult.IsError), image,
            BatchTrustGranted: batchTrustGrantedTool);
    }

    /// <summary>
    /// Runs ONE named tool through the SAME §12 gate pipeline the model⇄tool loop uses
    /// (<see cref="RunOneToolGatedAsync"/> — trust pin, capability scope, hard spend cap, confirmation incl.
    /// <see cref="IConditionalConfirmation"/>, audit before+after, hung-tool timeout, and untrusted-content
    /// isolation through the tool-less reader). This is the FAST PATH's execution entry: the
    /// <see cref="Axon.FastPath"/> router decides WHICH tool to call with ZERO LLM calls, then hands the
    /// decision here so the action still flows through every safety gate — the substrate is REUSED, never
    /// bypassed or duplicated.
    ///
    /// <para>Unlike <see cref="RunAsync"/>, this method does NOT touch the conversation history at all (it
    /// neither appends the user transcript nor any tool block) — coherence for later LLM follow-ups is the
    /// caller's responsibility, kept as plain text turns so a truncated/odd stop can never leave a dangling
    /// <c>tool_use</c> (history-corruption lesson). A synthetic <c>tool_use</c> id is minted for audit/result
    /// correlation; a neutral "what to extract" hint stands in for the transcript if a tool's result is ever
    /// untrusted (web/file content), exactly as the loop does.</para>
    /// </summary>
    /// <param name="toolName">The tool to invoke (the router only ever names allowlisted built-ins).</param>
    /// <param name="input">The parsed JSON arguments for the tool.</param>
    public async Task<GatedToolResult> ExecuteToolGatedAsync(
        string toolName, JsonElement input, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        string toolUseId = "fastpath_" + Guid.NewGuid().ToString("N");
        // The allowlisted fast-path tools (Spotify/volume/media/screenshot/lock/launch/reminder) never return
        // untrusted content, so the untrusted-reader hint below is effectively unused; pass a neutral hint so
        // the shared pipeline stays correct if a future allowlisted tool ever did read external content.
        GateOutcome outcome = await RunOneToolGatedAsync(
                toolName, input, toolUseId, transcript: "summarize the result", ct)
            .ConfigureAwait(false);
        TurnToolResult r = outcome.Result;
        return new GatedToolResult(r.Content, r.IsError, ContentIsUntrusted: outcome.ContentWasUntrusted);
    }

    /// <summary>
    /// Runs ONE read-only tool through the SAME §12 gate pipeline (<see cref="RunOneToolGatedAsync"/>) for a
    /// LIVE BOARD SOURCE, returning the tool's RAW result for rendering. Unlike <see cref="ExecuteToolGatedAsync"/>,
    /// an untrusted result is NOT distilled by the tool-less reader and NOT appended to the conversation's
    /// untrusted channel: a board source is serialized to the WebView as DATA (headline items, chart points, a
    /// stream URL) and never re-enters an LLM, so distillation would only flatten the structured data the board
    /// binds to — and a slow distillation would blank the board when it times out. §12 isolation is preserved:
    /// the board's ACTION/chip path carries its own untrusted taint (CanvasGate + the companion's per-turn flag),
    /// axboard.js HTML-escapes all rendered values, and <see cref="Axon.BoardHost.IsToolReadOnly"/> restricts board
    /// sources to read-only, non-confirm, non-dangerous tools — so the gate here can never run a side-effecting tool.
    /// </summary>
    public async Task<GatedToolResult> ExecuteBoardSourceAsync(
        string toolName, JsonElement input, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        string toolUseId = "board_" + Guid.NewGuid().ToString("N");
        GateOutcome outcome = await RunOneToolGatedAsync(
                toolName, input, toolUseId, transcript: "render as board data", ct, distillUntrusted: false)
            .ConfigureAwait(false);
        TurnToolResult r = outcome.Result;
        return new GatedToolResult(r.Content, r.IsError, ContentIsUntrusted: outcome.ContentWasUntrusted);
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
    /// <param name="BatchTrustGranted">
    /// C3c item 2, additive: non-null when THIS call just committed a turn-scoped batch-trust grant for the
    /// named tool (the confirm dialog's checkbox was checked and approved). RunAsync — not this method's own
    /// callee frame — folds it into its OWN authoritative set and re-pushes it via
    /// <see cref="TurnContext.SetBatchTrustedTools"/> before the next tool call; see
    /// <see cref="RunOneToolGatedAsync"/>'s remarks on why an AsyncLocal write can't just happen here.
    /// </param>
    private sealed record GateOutcome(
        TurnToolResult Result, TurnImage? Image = null, bool ContentWasUntrusted = false,
        string? BatchTrustGranted = null);

    /// <summary>The fully reassembled assistant message.</summary>
    private sealed record StreamedMessage(
        string Text,
        IReadOnlyList<TurnBlock> AssistantBlocks,
        IReadOnlyList<AccumulatedToolUse> ToolUses,
        string StopReason,
        LlmUsage Usage);
}

/// <summary>
/// The outcome of <see cref="ReasoningOrchestrator.ExecuteToolGatedAsync"/>: the (possibly untrusted-distilled,
/// possibly capped) result text the tool produced after passing every §12 gate, whether it was an ERROR
/// (gate denial / scope violation / spend cap / declined / tool failure), and whether the content originated
/// from untrusted external input (so the caller can refuse to speak it verbatim). Mirrors the loop's internal
/// per-tool outcome, exposed by value so the fast-path caller never touches conversation history.
/// </summary>
public sealed record GatedToolResult(string Content, bool IsError, bool ContentIsUntrusted);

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
    Func<string?>? TurnContextProvider = null,
    // TOKEN CONTROL (§3.4): when true, tools whose ToolDescriptor.DeferLoading is set (the MCP-bridged tools) are
    // sent with defer_loading and the server-side tool-search tool is prepended, so a large external catalog does
    // not bloat every request. Default false — see AppSettings.McpDeferTools for the manual-loop blocker. When
    // false the request shape is byte-identical to before this feature (no defer, no search tool).
    bool DeferToolLoading = false,
    // OPTIONAL per-tool-result annotation: called after each tool result is produced, with
    // (toolName, resultText) → may return an augmented string or null (null = no change).
    // Used by McpAppsBridge to append "(Interactive app opened on the canvas.)" so the model
    // knows the UI surface appeared. Observational at the surface level; fires ONCE per tool call.
    Func<string, string, string?>? OnAfterToolResult = null,
    // OPTIONAL progress signal: raised with the 1-based round number at the START of each round, BEFORE that
    // round's OnToolActivity (if any) fires — so a UI surface can pair "which round" with "which tool" to
    // enrich its running-action label with round context (IslandLogic.FriendlyAction's round overload, e.g.
    // "reading an email… (step 5)"). Observational only; never affects the loop or gate pipeline. null ⇒ no call.
    Action<int>? OnRoundStarted = null);
