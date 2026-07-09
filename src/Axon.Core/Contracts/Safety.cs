namespace Axon.Core;

// ── Append-only audit log (AXON_PRD.md §12 layer 6) ──────────────────────────

/// <summary>One immutable, hash-chained audit row. Separate from the dev Logger (which truncates).</summary>
public sealed record AuditRecord(
    long Seq,
    DateTime TsUtc,
    string Action,
    string Scope,
    string ArgsSha256,   // hash of args, not raw args (privacy)
    string Result,
    string PrevHash,
    string Hmac);

public interface IAuditLog
{
    /// <summary>Append a tamper-evident record; returns the new sequence number.</summary>
    Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default);
    /// <summary>Replay and verify the whole hash chain + HMAC. False ⇒ tampering detected.</summary>
    Task<bool> VerifyChainAsync(CancellationToken ct = default);
    Task<long> CountAsync(CancellationToken ct = default);
}

// ── Confirmation gate (AXON_PRD.md §12 layer 3) ──────────────────────────────

/// <param name="Title">Short headline shown on the confirm chip.</param>
/// <param name="Detail">The tool description (+ taint warning when applicable).</param>
/// <param name="ToolName">The tool being confirmed.</param>
/// <param name="ArgsPreview">A short, non-sensitive preview of the arguments.</param>
/// <param name="SessionTrustProcess">
/// C3c trust ladder, additive/optional: non-null (together with <paramref name="SessionTrustVerb"/>) offers
/// the dialog's "Allow &lt;verb&gt; in &lt;app&gt; for the rest of this session" checkbox — checking it and
/// approving records the pair in <see cref="SessionTrust"/>. Only set for Tier-4 UIA confirmations on an
/// UNTAINTED turn (see <see cref="ISessionTrustable"/>); null everywhere else, including every existing
/// caller, so this is a pure addition with no behavior change unless a caller opts in.
/// </param>
/// <param name="SessionTrustVerb">Paired with <paramref name="SessionTrustProcess"/>; the tool name to trust.</param>
/// <param name="OfferBatchTrust">
/// C3c trust ladder, additive/optional: true offers the dialog's "Allow &lt;tool&gt; for the rest of this
/// request" checkbox — checking it and approving records the tool name in the TURN-scoped batch trust
/// (<see cref="TurnContext"/>), so later calls to the SAME tool THIS turn skip the dialog. Never true on a
/// tainted turn. Defaults to false, so every existing caller is unaffected.
/// </param>
/// <param name="RememberChoice">
/// C3c trust ladder, additive/optional: a mutable box the confirmation UI flips to true when the user
/// checked ITS trust checkbox before clicking Approve — non-null exactly when
/// <paramref name="SessionTrustProcess"/>/<paramref name="SessionTrustVerb"/> or
/// <paramref name="OfferBatchTrust"/> offered one. Deliberately read back by the ORCHESTRATOR after the
/// gate's <c>Task</c> completes (never written to by the orchestrator, never read by the UI thread after
/// posting) so the actual trust-store writes always happen on the orchestrator's own async flow — see
/// <see cref="TurnContext"/>'s remarks on why that matters. <c>Task</c> completion is a memory barrier, so
/// this plain field needs no lock. Null for every caller that doesn't offer a checkbox.
/// </param>
public sealed record ConfirmationRequest(
    string Title,
    string Detail,
    string ToolName,
    string ArgsPreview,
    string? SessionTrustProcess = null,
    string? SessionTrustVerb = null,
    bool OfferBatchTrust = false,
    System.Runtime.CompilerServices.StrongBox<bool>? RememberChoice = null);

/// <summary>
/// Human-in-the-loop gate for irreversible/external/money actions. Implemented with the
/// same TaskCompletionSource-before-show + RunContinuationsAsynchronously idiom as the
/// transcript handshake, so the worker can await while the UI thread resolves it.
/// </summary>
public interface IConfirmationGate
{
    Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default);
    event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
}

// ── Capability enforcement (AXON_PRD.md §12 layer 1) ─────────────────────────

public sealed class ScopeViolationException : Exception
{
    public ScopeViolationException(string message) : base(message) { }
}

public interface ICapabilityEnforcer
{
    /// <summary>Throws <see cref="ScopeViolationException"/> if the input exceeds the tool's declared scope.</summary>
    void EnsureWithinScope(ToolDescriptor tool, System.Text.Json.JsonElement input);

    /// <summary>
    /// Registration-time least-privilege check. Throws <see cref="ScopeViolationException"/> if a tool's
    /// declared <see cref="CapabilityScope"/> claims more authority than its <see cref="ToolTier"/> permits
    /// (e.g. a <see cref="ToolTier.ReadOnlyPerception"/> tool that declares money/network/write scope).
    /// The tool registry consults this before storing any tool.
    /// </summary>
    void EnsureScopeConsistent(ToolDescriptor tool);
}

// ── Hard spend cap (AXON_PRD.md §12 layer 3) ─────────────────────────────────

/// <summary>
/// Daily money cap. Deliberately NOT exposed as a tool — the model cannot call it.
/// State lives in the HMAC-keyed audit DB so a poisoned agent cannot silently rewrite it.
/// </summary>
public interface ISpendLimiter
{
    decimal DailyCapUsd { get; }
    Task<bool> TryReserveAsync(decimal estimatedUsd, CancellationToken ct = default);
    Task CommitAsync(decimal actualUsd, CancellationToken ct = default);
    Task<decimal> SpentTodayAsync(CancellationToken ct = default);
}

// ── Trust-pinning (AXON_PRD.md §12 layer 4) ──────────────────────────────────

public interface ITrustPin
{
    string ComputeContentHash(string body);
    bool Verify(string storedHash, string body);

    /// <summary>
    /// Computes a KEYED trust-pin over <paramref name="body"/>: an <c>HMAC-SHA256</c> (under the
    /// application HMAC <paramref name="key"/>) of the SAME canonical form <see cref="ComputeContentHash"/>
    /// normalizes, returned with a distinguishing <c>hmac:</c> prefix. Unlike the keyless content hash, a
    /// local tamperer who swaps <see cref="SkillRecord.CodeBody"/> cannot recompute a matching pin without
    /// the key, so the pin is tamper-EVIDENT (it binds approval to both the exact body and this machine).
    /// </summary>
    string ComputeKeyedPin(string body, ReadOnlySpan<byte> key);

    /// <summary>
    /// Verifies that <paramref name="body"/> still produces the keyed <paramref name="storedPin"/> under the
    /// given <paramref name="key"/>, using a constant-time comparison. Returns <c>false</c> (fail-closed) for
    /// a tampered body, a foreign/wrong key, a missing pin, or a pin lacking the <c>hmac:</c> prefix.
    /// </summary>
    bool VerifyKeyed(string storedPin, string body, ReadOnlySpan<byte> key);
}

// ── Sandbox + egress broker (AXON_PRD.md §12 layer 2) ────────────────────────

public enum SandboxTier { RestrictedToken = 1, AppContainer = 2, MicroVm = 3 }

public sealed record SandboxSpec(
    string WorkspaceDir,
    CapabilityScope Scope,
    string Executable,
    IReadOnlyList<string> Args,
    string? StdIn = null,
    // Optional, trailing: when non-null, the child is launched with EXACTLY this environment block
    // (CREATE_UNICODE_ENVIRONMENT) instead of inheriting the parent's — used to redirect a child's own
    // temp/cache/appdata writes into the write-confined workspace. Null ⇒ inherit (no behavior change).
    IReadOnlyDictionary<string, string>? Environment = null,
    // Optional, trailing: wall-clock budget in milliseconds. On expiry the sandbox terminates the whole
    // job tree and returns a timeout SandboxResult (exit 124, ScopeViolated:false) — it does NOT throw;
    // OperationCanceledException stays reserved for an explicit caller cancel via the CancellationToken.
    int? TimeoutMs = null);

public sealed record SandboxResult(int ExitCode, string Stdout, string Stderr, bool ScopeViolated, string? ViolationDetail = null);

/// <summary>
/// Runs untrusted self-written code under OS-level confinement, no admin. M1 ships the
/// Tier-1 restricted-token implementation; Firecracker-in-WSL2 (MicroVm) drops in later.
/// </summary>
public interface ISandbox
{
    SandboxTier Tier { get; }
    Task<SandboxResult> RunAsync(SandboxSpec spec, CancellationToken ct = default);
}

/// <summary>
/// Out-of-process network gate. Because the no-admin sandbox cannot enforce OS-level
/// network default-deny, all skill network goes through this proxy which checks the
/// skill's declared host allowlist.
/// </summary>
public interface IEgressBroker
{
    Uri ProxyEndpoint { get; }
    Task<bool> IsAllowedAsync(string host, int port, CancellationToken ct = default);
}
