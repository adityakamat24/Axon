using Axon.Core;

namespace Axon.Safety;

/// <summary>
/// The real <see cref="ISafetyReadiness"/> that OPENS the §12 dangerous-tools gate
/// (AXON_PRD.md §12). It is the §12 invariant expressed in code: dangerous (money /
/// write / skill-execution) tools may register with the <see cref="IToolRegistry"/>
/// <em>only</em> when the safety substrate has been proven intact.
///
/// <para>This type holds no policy of its own — it is a thin, immutable carrier of a single
/// boolean decision. The host computes <paramref name="enabled"/> from a <b>startup self-check</b>
/// of the substrate: the hash-chained audit log must replay and verify clean
/// (<see cref="IAuditLog.VerifyChainAsync"/> returns <c>true</c>, i.e. no tamper) and the
/// confirmation gate must be wired to a real UI handler before any tool is registered. Only when
/// that self-check passes does the host construct this readiness with <c>enabled: true</c>; if the
/// audit chain fails to verify (a sign of tampering) the host constructs it with <c>enabled: false</c>
/// and a <paramref name="blockReason"/>, and the registry then refuses every dangerous tool.</para>
///
/// <para>Contrast with <see cref="DefaultSafetyReadiness"/>, which is fail-closed
/// <em>unconditionally</em> (dangerous tools always disabled). This implementation is fail-closed
/// <em>by default</em> — it opens the gate only on a positive proof of substrate integrity — which is
/// precisely the §12 invariant: the gate opens ONLY when the substrate is proven intact, never by
/// trust or by build order.</para>
/// </summary>
public sealed class SafetyReadiness : ISafetyReadiness
{
    private readonly string? _blockReason;

    /// <summary>
    /// Constructs the readiness from the host's startup self-check result.
    /// </summary>
    /// <param name="enabled">
    /// <c>true</c> only when the host has positively verified the §12 substrate is intact (audit
    /// chain verifies clean and the confirmation gate is wired). When <c>false</c>, every dangerous
    /// tool is refused at registration.
    /// </param>
    /// <param name="blockReason">
    /// Optional explanation surfaced when <paramref name="enabled"/> is <c>false</c>. Ignored when
    /// enabled; defaulted to a generic message when omitted.
    /// </param>
    public SafetyReadiness(bool enabled, string? blockReason = null)
    {
        DangerousToolsEnabled = enabled;
        _blockReason = blockReason;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>true</c> only when the host's startup self-check proved the substrate intact; the registry
    /// consults this before registering any dangerous (money/write) tool.
    /// </remarks>
    public bool DangerousToolsEnabled { get; }

    /// <inheritdoc />
    /// <remarks>
    /// <c>null</c> when the gate is open (nothing to explain); otherwise the supplied reason, or a
    /// generic fallback, stating why dangerous tools are refused.
    /// </remarks>
    public string? BlockReason => DangerousToolsEnabled ? null : (_blockReason ?? "dangerous tools disabled");
}
