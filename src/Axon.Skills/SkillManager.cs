using System.Text;
using System.Text.Json;
using Axon.Core;
using Axon.FastPath;

namespace Axon.Skills;

/// <summary>Whether a create-a-skill / create-a-workflow lifecycle actually persisted the skill.</summary>
public enum SkillOutcomeStatus
{
    /// <summary>The skill/routine was written to the registry (it may or may not have activated this session).</summary>
    Persisted,
    /// <summary>A policy/guard stopped it BEFORE any persist: dedupe hit, spend cap, reserved name, or user decline.</summary>
    Rejected,
    /// <summary>It was attempted but broke: synthesis produced nothing usable, or the sandbox test failed.</summary>
    Failed,
}

/// <summary>
/// The truthful result of <see cref="SkillManager.CreateSkillAsync"/> / <see cref="SkillManager.CreateWorkflowAsync"/>.
/// Every non-persisting branch used to return a success-shaped string, so the tool loop logged "✓ create_skill"
/// and the user was told it worked when NOTHING was saved. This type carries the real status alongside the
/// human/model-readable <see cref="Message"/>; the create meta-tools map a non-<see cref="Persisted"/> outcome to
/// an ERROR ToolResult so the log shows ✗ and the model must relay the reason. An implicit conversion to
/// <see cref="string"/> (the message) keeps every message-only call site reading unchanged.
/// </summary>
public sealed record SkillOutcome(SkillOutcomeStatus Status, string Message)
{
    /// <summary>True only when the skill/routine was actually written to the registry.</summary>
    public bool Persisted => Status == SkillOutcomeStatus.Persisted;

    public static SkillOutcome Ok(string message) => new(SkillOutcomeStatus.Persisted, message);
    public static SkillOutcome Reject(string message) => new(SkillOutcomeStatus.Rejected, message);
    public static SkillOutcome Fail(string message) => new(SkillOutcomeStatus.Failed, message);

    /// <summary>Back-compat: many call sites consume only the human-readable message as a bare string.</summary>
    public static implicit operator string(SkillOutcome outcome) => outcome.Message;
}

/// <summary>
/// Owns the full self-extending-skill lifecycle (AXON_PRD.md §10.2 — the signature differentiator). When
/// Axon hits a capability no existing tool covers, the <see cref="CreateSkillTool"/> meta-tool routes the
/// request to <see cref="CreateSkillAsync"/>, which runs every §12 step IN ORDER and refuses to register a
/// skill that has not passed all of them:
/// <list type="number">
///   <item><b>Dedupe.</b> Lexically <see cref="ISkillRegistry.SearchAsync"/> the existing store; a strong
///   match short-circuits with "a skill named X already covers this — call it directly" so the model reuses
///   rather than re-synthesizes (and the prompt cache is not churned by a needless new tool).</item>
///   <item><b>Synthesize.</b> Ask <see cref="SkillSynthesizer"/> (Opus, no-tools) to author a
///   <see cref="SkillCandidate"/>. A synthesis failure is audited and reported, never thrown.</item>
///   <item><b>Resolve + pin.</b> Allocate an opaque id, resolve the per-skill workspace under
///   <c>skillsWorkspaceRoot</c>, substitute the literal <c>&lt;WORKSPACE&gt;</c> token the synthesizer was
///   told to use in any declared <see cref="CapabilityScope.FsWrite"/> entry with that real path, and
///   compute the trust-pin hash over the (untouched) code body.</item>
///   <item><b>Approval (§12 layer 3).</b> Write the FULL code to a human-inspectable review file, audit
///   <c>awaiting_approval</c> (args hash = the content hash), and put the code + a human-readable scope
///   summary + the review-file path in front of the <see cref="IConfirmationGate"/>. A decline is audited
///   and the lifecycle stops — nothing is sandbox-tested, persisted, or registered.</item>
///   <item><b>Sandbox-test (§12 layer 2).</b> Run the APPROVED candidate exactly the way a registered
///   <see cref="SkillTool"/> would (a transient pinned <see cref="SkillTool"/> fed the candidate's
///   <c>exampleInput</c> on stdin), so the same OS-level confinement that will govern reuse governs the
///   test. A pass is conservatively defined as a clean tool run; any failure is audited and reported and
///   the skill is NEVER registered (fail-closed).</item>
///   <item><b>Register.</b> Only now build the persisted <see cref="SkillRecord"/> (v1, pinned),
///   <see cref="ISkillRegistry.UpsertAsync"/> it, and register a live <see cref="SkillTool"/> on the
///   <see cref="IToolRegistry"/> so the model can call it by name THIS session; audit <c>registered</c>.</item>
/// </list>
///
/// <para><see cref="RegisterPersistedSkillsAsync"/> is the startup REUSE path: every persisted skill whose
/// trust-pin still verifies is registered as a live <see cref="SkillTool"/> before turn 1 (a mismatched pin
/// is skipped + logged, never silently run — re-approval is required). This type lives in <c>Axon.Skills</c>
/// (Core + Storage only) and depends solely on Core abstractions, so it is fully offline-testable against
/// fakes; App composition injects the concrete sandbox / trust-pin / egress broker / audit / gate.</para>
/// </summary>
public sealed class SkillManager
{
    /// <summary>
    /// Minimum lexical score (from <see cref="ISkillRegistry.SearchAsync"/>'s name-weighted term overlap) at
    /// which an existing skill is considered a strong-enough match to short-circuit synthesis. The registry
    /// does not return scores, so the dedupe heuristic is "the top hit's name shares a meaningful term with
    /// the request"; see <see cref="FindStrongMatch"/>.
    /// </summary>
    public const int DedupeSearchK = 3;

    /// <summary>
    /// Estimated USD cost of ONE Opus synthesis call, reserved against the §12 <see cref="ISpendLimiter"/>
    /// daily cap BEFORE <see cref="SkillSynthesizer"/> is invoked. <c>create_skill</c> declares
    /// <see cref="CapabilityScope.SpendsMoney"/> = false (the meta-tool itself only writes the workspace), so
    /// the orchestrator's gate never reserves for it; without this, repeated proactive synthesis would bill
    /// the paid Opus model with no daily ceiling. The value need only be a sane upper-ish estimate — the
    /// reserve-then-commit pattern (mirroring <see cref="Axon.Reasoning.ReasoningOrchestrator"/>) commits this
    /// same estimate once synthesis succeeds.
    /// </summary>
    public const decimal EstimatedSynthesisUsd = 0.20m;

    private readonly ISkillRegistry _registry;
    private readonly SqliteSkillRegistry _persisted;
    private readonly SkillSynthesizer _synthesizer;
    private readonly IConfirmationGate _gate;
    private readonly IAuditLog _audit;
    private readonly ITrustPin _trustPin;
    private readonly IAppKeyProvider _appKeyProvider;
    private readonly ISandbox _sandbox;
    private readonly IToolRegistry _toolRegistry;
    private readonly ISpendLimiter _spendLimiter;
    private readonly Func<CapabilityScope, IEgressBroker?> _egressFactory;
    private readonly string _skillsWorkspaceRoot;
    private readonly IReadOnlyList<string> _realFileRoots;

    // Optional semantic embedder — when non-null, dedupe uses cosine similarity as a SECOND SIGNAL
    // in addition to the lexical term-overlap.  Both signals must independently agree that a match
    // is strong before short-circuiting synthesis (AND gate — precision over recall).
    private readonly IUtteranceEmbedder? _embedder;

    /// <summary>
    /// Cosine-similarity threshold above which the embedding signal considers a skill a match.
    /// Combined with the lexical term-overlap gate (AND logic). Conservative default: a skill must
    /// be clearly semantically related, not merely in the same neighbourhood.
    /// </summary>
    internal const float DedupeSemanticThreshold = 0.82f;

    /// <param name="persistedRegistry">
    /// The concrete SQLite store. It is BOTH the <see cref="ISkillRegistry"/> the lifecycle searches/upserts
    /// against AND the source of <see cref="SqliteSkillRegistry.GetAllAsync"/> for startup re-registration
    /// (which is not on the interface, so the manager depends on the concrete type).
    /// </param>
    /// <param name="synthesizer">Authors a <see cref="SkillCandidate"/> from a capability request (Opus, no-tools).</param>
    /// <param name="gate">The §12 confirmation gate shown the code + scope + review-file path for human approval.</param>
    /// <param name="audit">The hash-chained audit log; every lifecycle branch appends a record.</param>
    /// <param name="trustPin">Computes/verifies the content-hash pin that binds approval to the exact code body.</param>
    /// <param name="appKeyProvider">
    /// Supplies the DPAPI-protected application HMAC key (the SAME key the audit log and spend ledger use) so the
    /// trust-pin can be KEYED: the persisted <see cref="SkillRecord.ContentHash"/> is an HMAC over the code body,
    /// which a local <c>axon.db</c> tamperer cannot forge without the key. Re-registration verifies the keyed pin.
    /// </param>
    /// <param name="sandbox">The OS-level confinement the sandbox-test and every reuse runs under.</param>
    /// <param name="toolRegistry">The live tool set a newly-created (or persisted) skill is registered into.</param>
    /// <param name="spendLimiter">
    /// The §12 layer-3 daily money cap. Synthesis runs the paid Opus model, so its estimated cost is reserved
    /// against the cap BEFORE <see cref="SkillSynthesizer"/> is called and committed once it succeeds — the same
    /// reserve-then-commit the <see cref="Axon.Reasoning.ReasoningOrchestrator"/> applies to a money-spending tool.
    /// </param>
    /// <param name="egressFactory">Produces an <see cref="IEgressBroker"/> for a net-declaring scope (null for net-less).</param>
    /// <param name="skillsWorkspaceRoot">Root directory under which each skill's per-run workspaces live.</param>
    /// <param name="realFileRoots">
    /// The granted file roots a created/persisted skill may read inputs from and publish outputs to (the SAME
    /// set the action tools use, e.g. user profile + D:\). The synthesizer's <c>&lt;USERFILES&gt;</c> scope token
    /// is substituted to these, and they are passed to each live <see cref="SkillTool"/> as its publish boundary.
    /// </param>
    /// <param name="embedder">
    /// Optional semantic embedder for dedupe: when non-null, <see cref="FindStrongMatch"/> also checks cosine
    /// similarity between the capability request and existing skill descriptions. Both lexical AND semantic
    /// signals must independently agree before short-circuiting synthesis (AND gate — precision over recall).
    /// Null = lexical-only dedupe (original behaviour).
    /// </param>
    public SkillManager(
        SqliteSkillRegistry persistedRegistry,
        SkillSynthesizer synthesizer,
        IConfirmationGate gate,
        IAuditLog audit,
        ITrustPin trustPin,
        IAppKeyProvider appKeyProvider,
        ISandbox sandbox,
        IToolRegistry toolRegistry,
        ISpendLimiter spendLimiter,
        Func<CapabilityScope, IEgressBroker?> egressFactory,
        string skillsWorkspaceRoot,
        IReadOnlyList<string>? realFileRoots = null,
        IUtteranceEmbedder? embedder = null)
    {
        ArgumentNullException.ThrowIfNull(persistedRegistry);
        ArgumentNullException.ThrowIfNull(synthesizer);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(trustPin);
        ArgumentNullException.ThrowIfNull(appKeyProvider);
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(toolRegistry);
        ArgumentNullException.ThrowIfNull(spendLimiter);
        ArgumentNullException.ThrowIfNull(egressFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);

        _persisted = persistedRegistry;
        _registry = persistedRegistry;
        _synthesizer = synthesizer;
        _gate = gate;
        _audit = audit;
        _trustPin = trustPin;
        _appKeyProvider = appKeyProvider;
        _sandbox = sandbox;
        _toolRegistry = toolRegistry;
        _spendLimiter = spendLimiter;
        _egressFactory = egressFactory;
        _skillsWorkspaceRoot = skillsWorkspaceRoot;
        _realFileRoots = realFileRoots ?? Array.Empty<string>();
        _embedder = embedder;
    }

    /// <summary>The audit <c>action</c> tag every skill-lifecycle record carries, with a per-step suffix.</summary>
    private const string AuditAction = "skill_create";

    /// <summary>The audit <c>action</c> tag for the EDIT/replace lifecycle (awaiting_approval/declined/sandbox_test_failed/updated).</summary>
    private const string AuditEditAction = "skill_edit";

    /// <summary>The audit <c>action</c> tag for the WORKFLOW-skill create lifecycle (routines that orchestrate tools).</summary>
    private const string AuditWorkflowAction = "workflow_create";

    /// <summary>The audit <c>action</c> tag for the DELETE lifecycle (removed/not_found).</summary>
    private const string AuditDeleteAction = "skill_delete";

    /// <summary>
    /// Runs the full create-a-skill lifecycle for a natural-language <paramref name="capability"/> request and
    /// returns a truthful <see cref="SkillOutcome"/> (already-exists, spend cap, synthesis failure, reserved name,
    /// cancelled, sandbox-test failure, or success) so the caller can tell a PERSISTED skill from a rejected or
    /// failed one — not just a status string. NEVER throws on a model/sandbox failure — every branch returns an
    /// outcome and audits itself; only an explicit cancellation propagates.
    /// </summary>
    public async Task<SkillOutcome> CreateSkillAsync(string capability, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);

        // (1) DEDUPE. If an existing skill already covers this, tell the model to call it by name rather than
        // synthesize a near-duplicate (and avoid the prompt-cache cost of registering another tool).
        IReadOnlyList<SkillRecord> matches = await _registry.SearchAsync(capability, DedupeSearchK, ct).ConfigureAwait(false);
        SkillRecord? existing = FindStrongMatch(capability, matches, _embedder);
        if (existing is not null)
        {
            await _audit.AppendAsync(
                AuditAction + ":duplicate", ScopeSummary(existing.Scope),
                Sha(capability), "skill '" + existing.Name + "' already covers this", ct).ConfigureAwait(false);
            return SkillOutcome.Reject(
                $"A skill named '{existing.Name}' already covers this ({existing.Description}). " +
                "Call it directly instead of creating a new one.");
        }

        // (1b) SPEND CAP (§12 layer 3). Synthesis runs the PAID reasoning model. W4: real usage is now
        // recorded by the metering decorator DURING the synthesizer's own LLM call (SpendContext feature
        // "skill-synth"), so the old flat-$0.20 reserve/commit guess would double-count. What remains here
        // is the pre-check: at the cap, refuse to start a paid synthesis at all — after dedupe (a dedupe
        // hit must never spend) and BEFORE calling the synthesizer.
        {
            decimal spentUsd = await _spendLimiter.SpentTodayAsync(ct).ConfigureAwait(false);
            var spendState = new SpendState(spentUsd, _spendLimiter.DailyCapUsd,
                SpendPolicy.ComputeTier(spentUsd, _spendLimiter.DailyCapUsd));
            var spendDecision = SpendPolicy.Decide(spendState, SpendRequestKind.SkillSynthesis);
            if (!spendDecision.Allowed)
            {
                await _audit.AppendAsync(
                    AuditAction + ":spend_cap_reached", "n/a", Sha(capability),
                    "daily spend cap reached; skill synthesis was not run", ct).ConfigureAwait(false);
                return SkillOutcome.Reject(
                    "I can't create a new skill right now — the daily spend cap has been reached. " +
                    "Synthesis uses a paid model, so it was skipped. Try again after the cap resets.");
            }
        }

        // (2) SYNTHESIZE. A bad model reply is a reportable failure, not an exception in the tool loop.
        SkillSynthesizer.Result synth = await _synthesizer.SynthesizeAsync(capability, ct).ConfigureAwait(false);
        if (!synth.Success || synth.Candidate is null)
        {
            await _audit.AppendAsync(
                AuditAction + ":synth_failed", "n/a", Sha(capability),
                synth.Error ?? "synthesis produced no usable skill", ct).ConfigureAwait(false);
            return SkillOutcome.Fail(
                "Could not synthesize a skill for that request: " + (synth.Error ?? "no usable skill was produced") + ".");
        }

        SkillCandidate candidate = synth.Candidate;

        // (2a) §12 NETWORK SCANNER (raise-the-bar mitigation — see SkillNetworkScanner's remarks). The
        // sandbox's HTTP(S)_PROXY env vars are COOPERATIVE ONLY; reject a candidate that contains a construct
        // known to bypass them, with a hint the model can act on by re-synthesizing. Runs on EVERY candidate
        // regardless of the declared scope (a skill could touch the network without declaring netHosts) and
        // strictly BEFORE the human ever sees the code — this does not replace the approval gate below, it is
        // a precondition for reaching it.
        IReadOnlyList<string> netScanHits = SkillNetworkScanner.Scan(candidate.Code);
        if (netScanHits.Count > 0)
        {
            string hint = string.Join("; ", netScanHits);
            await _audit.AppendAsync(
                AuditAction + ":network_scan_rejected", "n/a", Sha(capability),
                "candidate '" + candidate.Name + "' rejected by network scanner: " + hint, ct).ConfigureAwait(false);
            return SkillOutcome.Reject(
                $"I can't register '{candidate.Name}' as written — it uses network constructs that bypass " +
                $"Axon's proxy controls: {hint}. Ask again and I'll rewrite it using Invoke-WebRequest / " +
                "Invoke-RestMethod (which honor the sandbox's HTTP_PROXY/HTTPS_PROXY) against a declared " +
                "hostname instead.");
        }

        // (2b) RESERVED/TAKEN NAME GUARD. Never persist a skill whose name collides with a built-in tool —
        // especially create_skill itself. A persisted 'create_skill' would, on the NEXT startup, register
        // first and then make create_skill's own registration throw, disabling the ENTIRE skills subsystem
        // for every future session. Reject BEFORE any persist so a collision can never reach the DB.
        if (string.Equals(candidate.Name, CreateSkillTool.ToolName, StringComparison.Ordinal) ||
            _toolRegistry.TryGet(candidate.Name, out _))
        {
            await _audit.AppendAsync(
                AuditAction + ":reserved_name", "n/a", Sha(capability),
                "candidate name '" + candidate.Name + "' is reserved or already a registered tool", ct).ConfigureAwait(false);
            return SkillOutcome.Reject(
                $"I can't create a skill named '{candidate.Name}' — that name is already used by another tool. " +
                "Ask again and it'll choose a different name.");
        }

        // (3) RESOLVE + PIN. Allocate the opaque id, resolve this skill's workspace root, substitute the
        // synthesizer's literal <WORKSPACE> token in any declared fsWrite entry with the real path, and pin
        // the content hash over the UNCHANGED code body (the body is what gets approved + run + verified).
        string id = Guid.NewGuid().ToString("N");
        string workspaceRoot = Path.Combine(_skillsWorkspaceRoot, id);
        CapabilityScope scope = SubstituteScopeTokens(candidate.Scope, workspaceRoot);
        // KEYED pin (§12 layer 4): HMAC the body under the application key so a local axon.db tamperer can't
        // swap the body AND recompute a matching pin. The same key (zeroed after use) verifies it before each run.
        byte[] key = _appKeyProvider.GetAuditHmacKey();
        string contentHash;
        try
        {
            contentHash = _trustPin.ComputeKeyedPin(candidate.Code, key);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }

        // (4) APPROVAL (§12 layer 3). Persist the full code to a human-inspectable review file, audit that we
        // are awaiting approval (args hash = the content pin), then put the code + a plain-language scope
        // summary + the review path in front of the gate. A decline ends the lifecycle here.
        string reviewPath = await WriteReviewFileAsync(id, candidate.Code, ct).ConfigureAwait(false);
        await _audit.AppendAsync(
            AuditAction + ":awaiting_approval", ScopeSummary(scope), contentHash,
            "skill '" + candidate.Name + "' awaiting human approval", ct).ConfigureAwait(false);

        var request = new ConfirmationRequest(
            Title: $"Create skill '{candidate.Name}'?",
            Detail: BuildApprovalDetail(candidate, scope, reviewPath),
            ToolName: CreateSkillTool.ToolName,
            ArgsPreview: PreviewCode(candidate.Code));

        bool approved = await _gate.RequestAsync(request, ct).ConfigureAwait(false);
        if (!approved)
        {
            await _audit.AppendAsync(
                AuditAction + ":declined", ScopeSummary(scope), contentHash,
                "user declined skill '" + candidate.Name + "'", ct).ConfigureAwait(false);
            return SkillOutcome.Reject(
                $"Skill creation cancelled: the user declined to approve '{candidate.Name}'. Do NOT retry or " +
                "re-ask — they chose not to create it. Move on.");
        }

        // (5) SANDBOX-TEST (§12 layer 2). Run the APPROVED candidate exactly as a registered SkillTool would —
        // a transient pinned SkillTool fed the candidate's exampleInput on stdin, under the same OS-level
        // confinement that will govern every later reuse. Pass = a clean tool run; any failure is fail-closed.
        var testRecord = BuildRecord(id, candidate.Name, candidate, scope, contentHash);
        var probe = new SkillTool(
            testRecord, _sandbox, _trustPin, _appKeyProvider, _egressFactory, _skillsWorkspaceRoot,
            _realFileRoots, isProbe: true);
        ToolResult test = await probe.ExecuteAsync(
            "skill-test-" + id, ParseExampleInput(candidate.ExampleInputJson), ct).ConfigureAwait(false);
        if (test.IsError)
        {
            await _audit.AppendAsync(
                AuditAction + ":sandbox_test_failed", ScopeSummary(scope), contentHash,
                test.Content, ct).ConfigureAwait(false);
            return SkillOutcome.Fail(
                $"Skill '{candidate.Name}' was approved but FAILED its sandbox test, so it was not registered: " +
                test.Content);
        }

        // (6) REGISTER. Only a skill that passed every gate gets persisted + made callable. A name collision
        // surfaces as a clear message rather than a crash; registration into the tool set makes it usable now.
        try
        {
            await _registry.UpsertAsync(testRecord, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await _audit.AppendAsync(
                AuditAction + ":name_collision", ScopeSummary(scope), contentHash, ex.Message, ct).ConfigureAwait(false);
            return SkillOutcome.Fail(
                $"Skill '{candidate.Name}' passed its sandbox test but its name is already taken: {ex.Message}");
        }

        try
        {
            _toolRegistry.Register(new SkillTool(
                testRecord, _sandbox, _trustPin, _appKeyProvider, _egressFactory, _skillsWorkspaceRoot, _realFileRoots));
        }
        catch (InvalidOperationException ex)
        {
            // The registry refused the live tool (duplicate name in this session, or dangerous tools not
            // ready). The skill is persisted and will register cleanly next startup; surface the reason.
            await _audit.AppendAsync(
                AuditAction + ":register_refused", ScopeSummary(scope), contentHash, ex.Message, ct).ConfigureAwait(false);
            // The row DID persist (UpsertAsync succeeded above); it just couldn't activate this session and will
            // register cleanly on next startup — so this is a Persisted outcome with a caveat, not a rejection.
            return SkillOutcome.Ok(
                $"Skill '{candidate.Name}' was created and saved, but could not be activated this session: {ex.Message}");
        }

        await _audit.AppendAsync(
            AuditAction + ":registered", ScopeSummary(scope), contentHash,
            "skill '" + candidate.Name + "' registered", ct).ConfigureAwait(false);
        return SkillOutcome.Ok(
            $"Created and registered skill '{candidate.Name}': {candidate.Description} " +
            "You can call it by name from now on.");
    }

    /// <summary>
    /// Creates a WORKFLOW skill — a saved natural-language ROUTINE that orchestrates existing tools (no code, no
    /// sandbox, no paid synthesis). Runs the trimmed lifecycle: dedupe → reserved-name guard → keyed-pin the
    /// routine → human approval (shows the steps) → persist (<c>Kind="workflow"</c>) → register a live
    /// <see cref="WorkflowSkillTool"/> callable by name this session and every future one. Returns a status line;
    /// never throws on a benign failure. <paramref name="ioSignature"/> is an optional JSON-schema for the
    /// routine's <c>{params}</c> (permissive object when omitted).
    /// </summary>
    public async Task<SkillOutcome> CreateWorkflowAsync(
        string name, string description, string instruction, string? ioSignature = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);

        string toolName = NormalizeWorkflowName(name);
        if (toolName.Length == 0)
            return SkillOutcome.Reject(
                "I couldn't turn that into a valid routine name — give it a short name like 'standup prep'.");

        // (1) DEDUPE — if a routine/skill already covers this, reuse it rather than register a near-duplicate.
        IReadOnlyList<SkillRecord> matches = await _registry.SearchAsync(toolName + " " + description, DedupeSearchK, ct).ConfigureAwait(false);
        SkillRecord? existing = FindStrongMatch(toolName + " " + description, matches, _embedder);
        if (existing is not null)
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":duplicate", "read-only", Sha(toolName),
                "routine '" + existing.Name + "' already covers this", ct).ConfigureAwait(false);
            return SkillOutcome.Reject(
                $"A routine named '{existing.Name}' already covers this ({existing.Description}). " +
                "Say its name to run it, or delete it first to redefine.");
        }

        // (2) RESERVED/TAKEN NAME GUARD — never shadow a built-in tool or an existing skill (a shadow would break
        // registration on next startup). No paid synthesis + no sandbox test: a routine runs no code of its own.
        if (string.Equals(toolName, CreateSkillTool.ToolName, StringComparison.Ordinal) ||
            string.Equals(toolName, CreateWorkflowTool.ToolName, StringComparison.Ordinal) ||
            _toolRegistry.TryGet(toolName, out _))
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":reserved_name", "read-only", Sha(toolName),
                "name '" + toolName + "' is reserved or already a registered tool", ct).ConfigureAwait(false);
            return SkillOutcome.Reject(
                $"I can't name a routine '{toolName}' — that name is already used by another tool or skill. " +
                "Pick a different name.");
        }

        // (3) PIN the routine text under the app key (§12 layer 4), so a routine tampered in axon.db fails
        // verification and must be re-approved before it can run.
        byte[] key = _appKeyProvider.GetAuditHmacKey();
        string contentHash;
        try { contentHash = _trustPin.ComputeKeyedPin(instruction, key); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }

        // (4) APPROVAL — the human sees the exact routine before it is saved (each STEP still confirms at run time).
        await _audit.AppendAsync(
            AuditWorkflowAction + ":awaiting_approval", "read-only", contentHash,
            "routine '" + toolName + "' awaiting human approval", ct).ConfigureAwait(false);
        var request = new ConfirmationRequest(
            Title: $"Save routine '{toolName}'?",
            Detail: "Save a reusable routine you can trigger by saying its name.\n\n" +
                    $"Name: {toolName}\nWhen to run: {description}\n\nSteps:\n{instruction}\n\n" +
                    "(Running it later performs these steps with your normal tools — each action still asks you " +
                    "before anything changes.)",
            ToolName: CreateWorkflowTool.ToolName,
            ArgsPreview: instruction.Length <= 400 ? instruction : instruction[..400] + " …");

        bool approved = await _gate.RequestAsync(request, ct).ConfigureAwait(false);
        if (!approved)
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":declined", "read-only", contentHash,
                "user declined routine '" + toolName + "'", ct).ConfigureAwait(false);
            return SkillOutcome.Reject(
                $"Routine creation cancelled: the user declined to save '{toolName}'. Do NOT retry or re-ask — " +
                "they chose not to save it. Move on.");
        }

        // (5) PERSIST + REGISTER. A workflow skill: Kind="workflow", the routine in CodeBody, a read-only scope.
        var record = new SkillRecord(
            Id: Guid.NewGuid().ToString("N"),
            Name: toolName,
            Description: description,
            IoSignature: string.IsNullOrWhiteSpace(ioSignature) ? "{\"type\":\"object\"}" : ioSignature!,
            Scope: CapabilityScope.ReadOnly(),
            CodeBody: instruction,
            Version: 1,
            ContentHash: contentHash,
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId,
            EmbeddingDim: SqliteSkillRegistry.LexicalDim,
            Kind: SkillKinds.Workflow);

        try
        {
            await _registry.UpsertAsync(record, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":name_collision", "read-only", contentHash, ex.Message, ct).ConfigureAwait(false);
            return SkillOutcome.Fail($"Couldn't save routine '{toolName}': {ex.Message}");
        }

        try
        {
            _toolRegistry.Register(new WorkflowSkillTool(record, _trustPin, _appKeyProvider));
        }
        catch (InvalidOperationException ex)
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":register_refused", "read-only", contentHash, ex.Message, ct).ConfigureAwait(false);
            // The row DID persist (UpsertAsync succeeded above); it just couldn't activate this session.
            return SkillOutcome.Ok(
                $"Routine '{toolName}' was saved, but couldn't be activated this session: {ex.Message}");
        }

        await _audit.AppendAsync(
            AuditWorkflowAction + ":registered", "read-only", contentHash,
            "routine '" + toolName + "' registered", ct).ConfigureAwait(false);
        return SkillOutcome.Ok(
            $"Saved the routine '{toolName}'. Say \"{toolName.Replace('_', ' ')}\" anytime and I'll run it.");
    }

    /// <summary>
    /// Seeds ONE first-party starter workflow with the SAME lifecycle as <see cref="CreateWorkflowAsync"/> —
    /// reserved-name guard, keyed trust-pin over the routine text (§12 layer 4), <c>Kind="workflow"</c>
    /// persist, live <see cref="WorkflowSkillTool"/> registration — EXCEPT it skips the interactive
    /// <see cref="IConfirmationGate"/> approval: this is shipped, owner-reviewed content, not a user request
    /// made in the moment. Everything else matches a real user-created workflow record exactly, so a seeded
    /// starter is fully editable/deletable by the user afterward like any other routine.
    ///
    /// <para>Fail-soft and idempotent BY NAME: a name collision (reserved/registered tool, or a row already
    /// persisted under this exact name — e.g. a user re-running this before the caller's one-time
    /// <c>AppSettings</c> marker is set) is a normal <see cref="SkillOutcome.Reject"/>, not an error. The
    /// caller (<c>StarterWorkflowSeeder</c>) is responsible for the "seed at most once EVER" guarantee via a
    /// persisted marker checked BEFORE calling this — this method alone does not remember prior deletions.</para>
    /// </summary>
    public async Task<SkillOutcome> SeedStarterWorkflowAsync(
        string name, string description, string instruction, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);

        string toolName = NormalizeWorkflowName(name);
        if (toolName.Length == 0)
            return SkillOutcome.Reject($"Starter workflow name '{name}' did not normalize to a valid routine name; skipped.");

        // RESERVED/TAKEN NAME GUARD — never shadow a built-in tool, an already-registered skill, or another
        // starter registered earlier this same startup pass.
        if (string.Equals(toolName, CreateSkillTool.ToolName, StringComparison.Ordinal) ||
            string.Equals(toolName, CreateWorkflowTool.ToolName, StringComparison.Ordinal) ||
            _toolRegistry.TryGet(toolName, out _))
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":seed_skipped_reserved", "read-only", Sha(toolName),
                "starter '" + toolName + "' name is reserved or already registered", ct).ConfigureAwait(false);
            return SkillOutcome.Reject($"Starter routine '{toolName}' was skipped — that name is already taken.");
        }

        // DEDUPE BY EXACT NAME — a row already persisted under this name (e.g. the user hand-authored one with
        // the same name) is left untouched rather than overwritten.
        SkillRecord? existingByName = await _persisted.GetByNameAsync(toolName, ct).ConfigureAwait(false);
        if (existingByName is not null)
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":seed_skipped_existing", "read-only", Sha(toolName),
                "a routine named '" + toolName + "' already exists; starter left it untouched", ct).ConfigureAwait(false);
            return SkillOutcome.Reject($"Starter routine '{toolName}' already exists; left it untouched.");
        }

        // KEYED PIN (§12 layer 4) — identical to the user-create path: an unpinned or mismatched-pin seed
        // would refuse to run (see WorkflowSkillTool.VerifyKeyedPin), so this pin is mandatory, not optional.
        byte[] key = _appKeyProvider.GetAuditHmacKey();
        string contentHash;
        try { contentHash = _trustPin.ComputeKeyedPin(instruction, key); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }

        await _audit.AppendAsync(
            AuditWorkflowAction + ":seed_approved", "read-only", contentHash,
            "starter routine '" + toolName + "' is first-party shipped content; bypasses interactive approval", ct)
            .ConfigureAwait(false);

        var record = new SkillRecord(
            Id: Guid.NewGuid().ToString("N"),
            Name: toolName,
            Description: description,
            IoSignature: "{\"type\":\"object\"}",
            Scope: CapabilityScope.ReadOnly(),
            CodeBody: instruction,
            Version: 1,
            ContentHash: contentHash,
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId,
            EmbeddingDim: SqliteSkillRegistry.LexicalDim,
            Kind: SkillKinds.Workflow);

        try
        {
            await _registry.UpsertAsync(record, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":seed_name_collision", "read-only", contentHash, ex.Message, ct).ConfigureAwait(false);
            return SkillOutcome.Fail($"Couldn't seed starter routine '{toolName}': {ex.Message}");
        }

        try
        {
            _toolRegistry.Register(new WorkflowSkillTool(record, _trustPin, _appKeyProvider));
        }
        catch (InvalidOperationException ex)
        {
            await _audit.AppendAsync(
                AuditWorkflowAction + ":seed_register_refused", "read-only", contentHash, ex.Message, ct).ConfigureAwait(false);
            // The row DID persist; it just couldn't activate this session and will register cleanly next
            // startup via RegisterPersistedSkillsAsync — a Persisted outcome with a caveat, not a rejection.
            return SkillOutcome.Ok(
                $"Starter routine '{toolName}' was seeded, but could not be activated this session: {ex.Message}");
        }

        await _audit.AppendAsync(
            AuditWorkflowAction + ":seeded", "read-only", contentHash,
            "starter routine '" + toolName + "' seeded (first-party, no confirmation)", ct).ConfigureAwait(false);
        return SkillOutcome.Ok($"Seeded starter routine '{toolName}'.");
    }

    /// <summary>Sanitizes a user/model-supplied routine name to a snake_case tool identifier (lowercase, spaces
    /// and punctuation → single underscores, alphanumerics kept). "Standup Prep!" → "standup_prep".</summary>
    private static string NormalizeWorkflowName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool lastUnderscore = false;
        foreach (char c in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) { sb.Append(c); lastUnderscore = false; }
            else if (!lastUnderscore && sb.Length > 0) { sb.Append('_'); lastUnderscore = true; }
        }
        return sb.ToString().Trim('_');
    }

    /// <summary>
    /// EDITS an existing skill in place: the missing lifecycle path that lets the user CHANGE a skill they
    /// created (rather than being told "it already exists"). Resolves the target by exact name, re-synthesizes
    /// from its current body + the requested change, RE-APPROVES it as a replacement (the human sees the new
    /// code + old→new permissions), reuses the SAME id and bumps the version, re-pins, sandbox-tests, and — only
    /// on a passing test — UPSERTS in place and swaps the LIVE tool via <see cref="IToolRegistry.Replace"/>.
    /// Fail-closed: a synthesis/test failure leaves the OLD working skill untouched. NEVER throws on a
    /// model/sandbox failure; every branch returns a status line and audits itself.
    /// </summary>
    public async Task<string> EditSkillAsync(string targetName, string changeRequest, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        ArgumentException.ThrowIfNullOrWhiteSpace(changeRequest);

        // (1) RESOLVE the target deterministically by exact name (NOT fuzzy search). No skill → tell the model
        // to create one instead; this is the edit path, not a backdoor create.
        SkillRecord? existing = await _persisted.GetByNameAsync(targetName, ct).ConfigureAwait(false);
        if (existing is null)
        {
            await _audit.AppendAsync(
                AuditEditAction + ":not_found", "n/a", Sha(targetName),
                "no skill named '" + targetName + "' to edit", ct).ConfigureAwait(false);
            return $"There's no skill named '{targetName}' to edit. Use create_skill to make a new one.";
        }

        // (2) SPEND CAP (§12 layer 3) — edit re-runs the PAID synthesizer. W4: real usage is recorded by the
        // metering decorator during the synthesizer's own LLM call ("skill-synth"), so this is a pre-check
        // only (no flat estimate to reserve/commit — that would double-count).
        {
            decimal spentUsd = await _spendLimiter.SpentTodayAsync(ct).ConfigureAwait(false);
            var spendState = new SpendState(spentUsd, _spendLimiter.DailyCapUsd,
                SpendPolicy.ComputeTier(spentUsd, _spendLimiter.DailyCapUsd));
            if (!SpendPolicy.Decide(spendState, SpendRequestKind.SkillSynthesis).Allowed)
            {
                await _audit.AppendAsync(
                    AuditEditAction + ":spend_cap_reached", "n/a", Sha(targetName),
                    "daily spend cap reached; skill edit was not run", ct).ConfigureAwait(false);
                return "I can't edit that skill right now — the daily spend cap has been reached (editing uses a " +
                       "paid model). Try again after the cap resets.";
            }
        }

        // (3) RE-SYNTHESIZE, seeding the model with the CURRENT body + the requested change so it edits rather
        // than rewrites from scratch. Keep the exact name. A bad reply is reported, not thrown.
        string editRequest =
            "You are EDITING an existing skill named '" + existing.Name + "'. Keep this EXACT name. " +
            "Here is its CURRENT PowerShell body:\n```powershell\n" + existing.CodeBody + "\n```\n" +
            "Apply this change and return the COMPLETE updated skill (same two-block format): " + changeRequest;
        SkillSynthesizer.Result synth = await _synthesizer.SynthesizeAsync(editRequest, ct).ConfigureAwait(false);
        if (!synth.Success || synth.Candidate is null)
        {
            await _audit.AppendAsync(
                AuditEditAction + ":synth_failed", "n/a", Sha(targetName),
                synth.Error ?? "synthesis produced no usable skill", ct).ConfigureAwait(false);
            return "Could not produce an edited version of '" + existing.Name + "': " +
                   (synth.Error ?? "no usable skill was produced") + ". The existing skill is unchanged.";
        }
        SkillCandidate candidate = synth.Candidate;

        // (3a) §12 NETWORK SCANNER — same raise-the-bar mitigation as the create path (see
        // SkillNetworkScanner's remarks): reject an edited body that reintroduces a proxy-bypassing/raw-socket
        // construct, BEFORE it is ever shown to the human for re-approval. Fail-closed: the existing skill is
        // left completely untouched.
        IReadOnlyList<string> editNetScanHits = SkillNetworkScanner.Scan(candidate.Code);
        if (editNetScanHits.Count > 0)
        {
            string editHint = string.Join("; ", editNetScanHits);
            await _audit.AppendAsync(
                AuditEditAction + ":network_scan_rejected", "n/a", Sha(targetName),
                "edit of '" + existing.Name + "' rejected by network scanner: " + editHint, ct).ConfigureAwait(false);
            return $"Could not apply the edit to '{existing.Name}' — the new code uses network constructs " +
                   $"that bypass Axon's proxy controls: {editHint}. Ask again with the change and I'll rewrite " +
                   "it using Invoke-WebRequest/Invoke-RestMethod against a declared hostname instead. The " +
                   "existing skill is unchanged.";
        }

        // (4) RESOLVE + PIN. REUSE the existing id (so the upsert updates in place) and FORCE the existing name
        // (so an accidental rename can't fork the skill); bump the version. Re-pin over the new body.
        string workspaceRoot = Path.Combine(_skillsWorkspaceRoot, existing.Id);
        CapabilityScope scope = SubstituteScopeTokens(candidate.Scope, workspaceRoot);
        int newVersion = existing.Version + 1;
        byte[] key = _appKeyProvider.GetAuditHmacKey();
        string contentHash;
        try { contentHash = _trustPin.ComputeKeyedPin(candidate.Code, key); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }

        // (5) RE-APPROVAL (§12 layer 3). A replacement of pinned, already-approved code MUST be re-approved by a
        // human, who sees the new code + the new AND previous permissions so they can judge the change.
        string reviewPath = await WriteReviewFileAsync(existing.Id, candidate.Code, ct).ConfigureAwait(false);
        await _audit.AppendAsync(
            AuditEditAction + ":awaiting_approval", ScopeSummary(scope), contentHash,
            "edit of skill '" + existing.Name + "' (v" + newVersion + ") awaiting human approval", ct).ConfigureAwait(false);

        var detail = new StringBuilder();
        detail.Append("REPLACE the existing skill '").Append(existing.Name).Append("' with an updated version.\n\nNew behavior: ");
        detail.Append(candidate.Description.TrimEnd('.', ' ')).Append(".\n\nNew permissions:\n").Append(HumanScope(scope));
        detail.Append("\n\nPrevious permissions:\n").Append(HumanScope(existing.Scope));
        detail.Append("\n\nThe full updated PowerShell script is saved for review at:\n").Append(reviewPath);

        var request = new ConfirmationRequest(
            Title: $"Replace skill '{existing.Name}'?",
            Detail: detail.ToString(),
            ToolName: UpdateSkillTool.ToolName,
            ArgsPreview: PreviewCode(candidate.Code));

        bool approved = await _gate.RequestAsync(request, ct).ConfigureAwait(false);
        if (!approved)
        {
            await _audit.AppendAsync(
                AuditEditAction + ":declined", ScopeSummary(scope), contentHash,
                "user declined the edit of '" + existing.Name + "'", ct).ConfigureAwait(false);
            return $"Edit cancelled: you declined to replace '{existing.Name}'. It is unchanged.";
        }

        // (6) SANDBOX-TEST the new body. FAIL-CLOSED: if it fails, the OLD skill row + live tool are left intact.
        var updatedRecord = BuildRecord(existing.Id, existing.Name, candidate, scope, contentHash, newVersion);
        var probe = new SkillTool(
            updatedRecord, _sandbox, _trustPin, _appKeyProvider, _egressFactory, _skillsWorkspaceRoot,
            _realFileRoots, isProbe: true);
        ToolResult test = await probe.ExecuteAsync(
            "skill-edit-test-" + existing.Id, ParseExampleInput(candidate.ExampleInputJson), ct).ConfigureAwait(false);
        if (test.IsError)
        {
            await _audit.AppendAsync(
                AuditEditAction + ":sandbox_test_failed", ScopeSummary(scope), contentHash,
                test.Content, ct).ConfigureAwait(false);
            return $"The edited '{existing.Name}' was approved but FAILED its sandbox test, so it was NOT applied — " +
                   $"the existing version still works: {test.Content}";
        }

        // (7) APPLY. Same id ⇒ UpsertAsync updates the row IN PLACE (no UNIQUE violation); Replace swaps the
        // live tool at its existing slot so the new body is callable THIS session without reordering tools.
        try
        {
            await _registry.UpsertAsync(updatedRecord, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await _audit.AppendAsync(
                AuditEditAction + ":upsert_failed", ScopeSummary(scope), contentHash, ex.Message, ct).ConfigureAwait(false);
            return $"The edited '{existing.Name}' passed its test but could not be saved: {ex.Message}";
        }

        try
        {
            _toolRegistry.Replace(new SkillTool(
                updatedRecord, _sandbox, _trustPin, _appKeyProvider, _egressFactory, _skillsWorkspaceRoot, _realFileRoots));
        }
        catch (InvalidOperationException ex)
        {
            await _audit.AppendAsync(
                AuditEditAction + ":replace_refused", ScopeSummary(scope), contentHash, ex.Message, ct).ConfigureAwait(false);
            return $"The edited '{existing.Name}' was saved but could not be re-activated this session: {ex.Message}";
        }

        await _audit.AppendAsync(
            AuditEditAction + ":updated", ScopeSummary(scope), contentHash,
            "skill '" + existing.Name + "' updated to v" + newVersion, ct).ConfigureAwait(false);
        return $"Updated skill '{existing.Name}' (now v{newVersion}): {candidate.Description} " +
               "It's ready to use right away.";
    }

    /// <summary>
    /// DELETES a skill by exact name: removes its persisted row (so it won't reload next startup) and unregisters
    /// the live tool (so it's no longer callable this session). The completing lifecycle piece — lets a wrong or
    /// obsolete skill be cleaned up. No code runs, no spend, no approval gate (deleting is benign + reversible by
    /// re-creating). NEVER throws; audits <c>skill_delete:removed</c> / <c>:not_found</c>.
    /// </summary>
    public async Task<string> DeleteSkillAsync(string targetName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);

        SkillRecord? existing = await _persisted.GetByNameAsync(targetName, ct).ConfigureAwait(false);
        if (existing is null)
        {
            await _audit.AppendAsync(
                AuditDeleteAction + ":not_found", "n/a", Sha(targetName),
                "no skill named '" + targetName + "' to delete", ct).ConfigureAwait(false);
            return $"There's no skill named '{targetName}' to delete.";
        }

        bool removed = await _persisted.DeleteAsync(existing.Name, ct).ConfigureAwait(false);
        _toolRegistry.Remove(existing.Name);   // stop it being callable this session (no-op if not registered)

        await _audit.AppendAsync(
            AuditDeleteAction + ":removed", ScopeSummary(existing.Scope), existing.ContentHash,
            "skill '" + existing.Name + "' deleted", ct).ConfigureAwait(false);
        return removed
            ? $"Deleted skill '{existing.Name}'. It's no longer available."
            : $"Skill '{existing.Name}' was already gone from storage; unregistered it.";
    }

    /// <summary>
    /// Startup REUSE path: re-registers every persisted skill whose trust-pin still verifies as a live
    /// <see cref="SkillTool"/> on the <see cref="IToolRegistry"/>, so the model can call them by name from
    /// turn 1. A skill whose stored code no longer hashes to its pinned <see cref="SkillRecord.ContentHash"/>
    /// is SKIPPED (and logged) — a mutated body must be re-approved by a human, never silently registered or
    /// run. A skill the registry refuses (e.g. a name already registered this composition) is likewise
    /// skipped + logged. Returns the number of skills actually registered.
    /// </summary>
    public async Task<int> RegisterPersistedSkillsAsync(CancellationToken ct = default)
    {
        IReadOnlyList<SkillRecord> all = await _persisted.GetAllAsync(ct).ConfigureAwait(false);

        // Fetch the application key once for all keyed-pin checks; zero it when done (it never lives longer
        // than this load pass). A tampered body OR a pin sealed under a foreign key fails VerifyKeyed below.
        byte[] key = _appKeyProvider.GetAuditHmacKey();
        try
        {
            int registered = 0;
            foreach (SkillRecord record in all)
            {
                // §12 layer 4 at load time: a skill whose body no longer matches its KEYED pin has mutated on
                // disk (or was sealed under a different key); do NOT register it (registering would make a
                // tampered body callable). Re-approval is required.
                if (!_trustPin.VerifyKeyed(record.ContentHash, record.CodeBody, key))
                {
                    Logger.Log(
                        $"[WARN] Skill '{record.Name}' (id {record.Id}) failed trust-pin verification on load; " +
                        "skipping registration — its code must be re-approved.");
                    continue;
                }

                try
                {
                    // A workflow skill (a saved routine, no code) registers as a WorkflowSkillTool; a code skill
                    // registers as the sandboxed SkillTool. Both re-verify the keyed pin above before this point.
                    ITool tool = string.Equals(record.Kind, SkillKinds.Workflow, StringComparison.Ordinal)
                        ? new WorkflowSkillTool(record, _trustPin, _appKeyProvider)
                        : new SkillTool(record, _sandbox, _trustPin, _appKeyProvider, _egressFactory, _skillsWorkspaceRoot, _realFileRoots);
                    _toolRegistry.Register(tool);
                    registered++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ScopeViolationException)
                {
                    Logger.Log($"[WARN] Skill '{record.Name}' (id {record.Id}) could not be registered on load: {ex.Message}");
                }
            }

            return registered;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    // ── Internals ────────────────────────────────────────────────────────────

    /// <summary>
    /// Decides whether the top dedupe hit is a strong-enough match to short-circuit synthesis. The lexical
    /// registry already returns only rows that share at least one query term, ranked best-first; we treat the
    /// top hit as a strong match when its NAME shares a term with the request (a skill literally about the
    /// thing being asked for), rather than merely overlapping on a description word. Returns null when there
    /// is no such match, so a genuine capability gap proceeds to synthesis.
    ///
    /// <para>When <paramref name="embedder"/> is non-null, ALSO checks cosine similarity between the
    /// capability request and the top skill's name+description. Both signals must agree (AND gate) — the
    /// embedding adds a second guard that prevents false positives from shared stopword-free tokens.
    /// When no embedder is available, the original lexical-only logic applies unchanged.</para>
    /// </summary>
    private static SkillRecord? FindStrongMatch(
        string capability, IReadOnlyList<SkillRecord> matches, IUtteranceEmbedder? embedder)
    {
        if (matches.Count == 0)
            return null;

        // Exclude stopwords from BOTH sides. Without this, a ubiquitous token in a skill NAME would match
        // nearly every request: a skill named "png_to_jpg" tokenizes to png/to/jpg, and the stopword "to"
        // appears in almost any phrasing ("start a Claude session", "open terminal"), so every new-skill
        // request false-matched the one existing skill and short-circuited synthesis ("it keeps returning the
        // PNG converter result instead of creating new"). A strong match now requires a shared CONTENT term.
        var requestTerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (string term in Tokenize(capability))
            if (!DedupeStopwords.Contains(term))
                requestTerms.Add(term);
        if (requestTerms.Count == 0)
            return null;

        SkillRecord top = matches[0];

        // ── Lexical gate ──────────────────────────────────────────────────────────
        bool lexicalMatch = false;
        foreach (string nameTerm in Tokenize(top.Name))
        {
            if (!DedupeStopwords.Contains(nameTerm) && requestTerms.Contains(nameTerm))
            {
                lexicalMatch = true;
                break;
            }
        }
        if (!lexicalMatch)
            return null;

        // ── Semantic gate (second signal when embedder available) ────────────────
        // Both gates must agree: if the embedding says the skill is NOT similar, let synthesis proceed.
        if (embedder is not null)
        {
            try
            {
                float[] capEmb = embedder.Embed(capability);
                float[] skillEmb = embedder.Embed(top.Name + " " + top.Description);
                if (capEmb.Length > 0 && skillEmb.Length == capEmb.Length)
                {
                    float similarity = CosineSimilarityStatic(capEmb, skillEmb);
                    if (similarity < DedupeSemanticThreshold)
                        return null; // lexical said yes but embedding says no — let synthesis proceed
                }
                // If embedding fails (empty vector / dimension mismatch), fall through to lexical-only result.
            }
            catch
            {
                // Embedding failure is non-fatal — fall through to lexical-only result.
            }
        }

        return top;
    }

    private static float CosineSimilarityStatic(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0f;
        float dot = 0f, na = 0f, nb = 0f;
        for (int i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        float denom = MathF.Sqrt(na) * MathF.Sqrt(nb);
        return denom < 1e-8f ? 0f : dot / denom;
    }

    /// <summary>
    /// Common English stopwords excluded from the dedupe term-overlap (see <see cref="FindStrongMatch"/>), so a
    /// throwaway connective in a skill name (e.g. the "to" in "png_to_jpg") cannot make every request look like
    /// a duplicate of that skill. Kept deliberately small — only words that carry no capability meaning.
    /// </summary>
    private static readonly HashSet<string> DedupeStopwords = new(StringComparer.Ordinal)
    {
        "to", "the", "a", "an", "of", "and", "or", "in", "on", "for", "with", "from",
        "my", "me", "it", "that", "this", "is", "be", "as", "at", "by", "into", "off", "up",
    };

    /// <summary>The synthesizer's placeholder for this skill's (then-unknown) per-run workspace root.</summary>
    private const string WorkspaceToken = "<WORKSPACE>";

    /// <summary>
    /// The synthesizer's placeholder for "the user's real files" — substituted to the granted
    /// <see cref="_realFileRoots"/>. A file-transform skill declares its read/write scope as this single token;
    /// resolving it lets the §12 enforcer admit the REAL source/destination paths in the tool input, while the
    /// physical sandbox still confines the body to its workspace (the trusted <see cref="SkillTool"/> brokers
    /// the real-file copy in/out). A single token expands to ALL granted roots.
    /// </summary>
    private const string UserFilesToken = "<USERFILES>";

    /// <summary>
    /// Returns a copy of <paramref name="scope"/> with the synthesizer's placeholder tokens resolved in BOTH its
    /// read and write roots: every <see cref="WorkspaceToken"/> becomes <paramref name="workspaceRoot"/>, and a
    /// lone <see cref="UserFilesToken"/> entry expands to the granted <see cref="_realFileRoots"/>. Other entries
    /// are carried through unchanged.
    /// </summary>
    private CapabilityScope SubstituteScopeTokens(CapabilityScope scope, string workspaceRoot) =>
        scope with
        {
            FsRead = ExpandRootTokens(scope.FsRead, workspaceRoot),
            FsWrite = ExpandRootTokens(scope.FsWrite, workspaceRoot),
        };

    private IReadOnlyList<string> ExpandRootTokens(IReadOnlyList<string> roots, string workspaceRoot)
    {
        if (roots.Count == 0)
            return roots;

        var resolved = new List<string>(roots.Count);
        foreach (string entry in roots)
        {
            if (string.Equals(entry, UserFilesToken, StringComparison.Ordinal))
                resolved.AddRange(_realFileRoots);                                  // one token → all granted roots
            else
                resolved.Add(entry.Replace(WorkspaceToken, workspaceRoot, StringComparison.Ordinal));
        }
        return resolved;
    }

    /// <summary>
    /// Builds the persisted <see cref="SkillRecord"/> for a freshly-approved candidate. <paramref name="name"/>
    /// is passed explicitly (the EDIT path FORCES the existing skill's name regardless of what the model
    /// returned, so an edit always targets the same skill); <paramref name="version"/> is 1 for a create and
    /// the prior version + 1 for an edit.
    /// </summary>
    private static SkillRecord BuildRecord(
        string id, string name, SkillCandidate candidate, CapabilityScope scope, string contentHash, int version = 1) =>
        new(
            Id: id,
            Name: name,
            Description: candidate.Description,
            // Store the JSON-Schema input contract (not the human-readable signature) so the SkillTool
            // advertises a real schema to the model — see the Stage 4 SkillTool contract.
            IoSignature: candidate.InputSchemaJson,
            Scope: scope,
            CodeBody: candidate.Code,
            Version: version,
            ContentHash: contentHash,
            LastVerified: DateTime.UtcNow,
            EmbeddingModelId: SqliteSkillRegistry.LexicalModelId,
            EmbeddingDim: SqliteSkillRegistry.LexicalDim);

    /// <summary>Writes the full skill code to <c>&lt;root&gt;\_review\&lt;id&gt;.ps1</c> so a human can inspect exactly what was approved.</summary>
    private async Task<string> WriteReviewFileAsync(string id, string code, CancellationToken ct)
    {
        string reviewDir = Path.Combine(_skillsWorkspaceRoot, "_review");
        Directory.CreateDirectory(reviewDir);
        string reviewPath = Path.Combine(reviewDir, id + ".ps1");
        await File.WriteAllTextAsync(reviewPath, code, ct).ConfigureAwait(false);
        return reviewPath;
    }

    /// <summary>
    /// Builds the human-readable approval detail: what the skill does, the EXACT permissions it is requesting
    /// in plain language (so the user can judge the scope, not just the code), and where the full reviewable
    /// script lives on disk.
    /// </summary>
    private static string BuildApprovalDetail(SkillCandidate candidate, CapabilityScope scope, string reviewPath)
    {
        var sb = new StringBuilder();
        sb.Append(candidate.Description.TrimEnd('.', ' '));
        sb.Append(".\n\nPermissions it is requesting:\n");
        sb.Append(HumanScope(scope));
        sb.Append("\n\nThe full PowerShell script is saved for review at:\n");
        sb.Append(reviewPath);
        return sb.ToString();
    }

    /// <summary>Renders a scope as a bulleted, plain-language permission list for the approval dialog.</summary>
    private static string HumanScope(CapabilityScope scope)
    {
        var lines = new List<string>();
        lines.Add(scope.SpendsMoney ? "- Spends money" : "- Does NOT spend money");
        lines.Add(scope.FsWrite.Count > 0
            ? "- Writes files only inside: " + string.Join(", ", scope.FsWrite)
            : "- Writes no files");
        lines.Add(scope.FsRead.Count > 0
            ? "- Reads files only inside: " + string.Join(", ", scope.FsRead)
            : "- Reads no files");
        if (scope.NetHosts.Count > 0)
        {
            string hosts = string.Join(", ", scope.NetHosts);
            lines.Add("- Network access only to: " + hosts);
            // §12: the sandbox's proxy confinement is COOPERATIVE ONLY (SkillNetworkScanner raises the bar at
            // synthesis time, but a determined/obfuscated script could still evade it) — say so plainly here
            // so the human approving this code knows it is not OS-enforced.
            lines.Add($"- NOTE: network access to {hosts} — enforcement is cooperative, review the code");
        }
        else
        {
            lines.Add("- No network access");
        }
        lines.Add(scope.TouchesUntrustedContent
            ? "- May handle untrusted content (its output is isolated)"
            : "- Handles only trusted content");
        return string.Join("\n", lines);
    }

    /// <summary>A compact one-line scope tag for the audit log's <c>scope</c> column (not raw args — privacy).</summary>
    private static string ScopeSummary(CapabilityScope scope) =>
        $"money={scope.SpendsMoney};write={scope.FsWrite.Count};read={scope.FsRead.Count};" +
        $"net={scope.NetHosts.Count};untrusted={scope.TouchesUntrustedContent}";

    /// <summary>The first ~8 lines of the code, for the gate's collapsed args preview.</summary>
    private static string PreviewCode(string code)
    {
        string[] lines = code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        const int max = 8;
        if (lines.Length <= max)
            return code.TrimEnd();
        return string.Join("\n", lines, 0, max) + "\n…";
    }

    /// <summary>Parses the candidate's example input (a validated JSON object) into the element fed to the test run.</summary>
    private static JsonElement ParseExampleInput(string exampleInputJson)
    {
        using JsonDocument doc = JsonDocument.Parse(exampleInputJson);
        return doc.RootElement.Clone();
    }

    /// <summary>SHA-256 (lowercase hex) of a string — used as the audit <c>argsSha256</c> for the capability text.</summary>
    private static string Sha(string text)
    {
        byte[] digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>Lowercase alphanumeric tokens of length ≥ 2 (matches the registry's tokenizer for dedupe parity).</summary>
    private static IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text))
            yield break;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool isWordChar = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWordChar)
            {
                if (start < 0)
                    start = i;
            }
            else if (start >= 0)
            {
                string token = text.Substring(start, i - start).ToLowerInvariant();
                start = -1;
                if (token.Length >= 2 && seen.Add(token))
                    yield return token;
            }
        }
    }
}
