using Axon.Core;

namespace Axon.Safety;

/// <summary>
/// The Milestone-1 implementation of <see cref="ISafetyReadiness"/> — the §12 invariant
/// (AXON_PRD.md §12) expressed in code rather than merely as build order.
///
/// <para>For M1 this readiness reports <see cref="DangerousToolsEnabled"/> = <c>false</c>
/// unconditionally. The full §12 substrate (hash-chained audit log, confirmation gate, hard
/// spend cap, restricted-token sandbox, least-privilege scopes, and trust-pinning) is built and
/// tested, but write / money / skill-execution capabilities are intentionally NOT switched on
/// yet: a dangerous tool literally cannot register with the <see cref="IToolRegistry"/> while this
/// readiness says no, so there is no path by which a poisoned or buggy agent could perform an
/// irreversible action in M1.</para>
///
/// <para><b>Forward note — a later milestone replaces this with a real readiness check.</b> The
/// successor implementation must not return <c>true</c> by fiat. It should flip to enabled only
/// after positively verifying, at construction/probe time, that the substrate is actually live and
/// sound: the audit chain replays and verifies (<see cref="IAuditLog.VerifyChainAsync"/> returns
/// true), the confirmation gate is wired to a real UI handler, the hard spend cap is loaded and
/// enforcing, and a sandbox of at least <see cref="SandboxTier.RestrictedToken"/> is present. Only
/// when all of those hold should <see cref="DangerousToolsEnabled"/> become <c>true</c> — and even
/// then, gated behind explicit user go-ahead. Until that milestone ships, this fail-closed default
/// is the correct behavior.</para>
/// </summary>
public sealed class DefaultSafetyReadiness : ISafetyReadiness
{
    /// <summary>
    /// The explanation surfaced when a dangerous-tool registration is refused. Kept as a constant so
    /// callers (and tests) can assert on it, and so the registry can throw it verbatim as the reason
    /// dangerous tools cannot register in M1.
    /// </summary>
    internal const string M1BlockReason =
        "Milestone 1: write/money/skill-execution capabilities are not yet enabled. " +
        "The §12 substrate (audit log, confirmation gate, spend cap, sandbox, scopes, trust-pin) " +
        "exists and is tested; enabling dangerous tools is the next milestone, pending user go-ahead.";

    /// <inheritdoc />
    /// <remarks>M1: always <c>false</c>. See the type-level note on the future real readiness check.</remarks>
    public bool DangerousToolsEnabled => false;

    /// <inheritdoc />
    /// <remarks>Non-null in M1 precisely because dangerous tools are disabled; it states why.</remarks>
    public string? BlockReason => M1BlockReason;
}
