using System.Runtime.CompilerServices;

namespace Axon.Core;

/// <summary>Where today's spend sits relative to the daily cap.</summary>
public enum SpendTier
{
    /// <summary>Under 80% of the daily cap — no restriction.</summary>
    Ok,
    /// <summary>At or above 80% of the daily cap but under it — allow everything, flag a warning.</summary>
    Warn80,
    /// <summary>At or above the daily cap (or the cap is non-positive) — graceful degradation applies.</summary>
    Capped,
}

/// <summary>Today's spend vs the cap, pre-classified into a <see cref="SpendTier"/>.</summary>
public sealed record SpendState(decimal SpentUsd, decimal CapUsd, SpendTier Tier);

/// <summary>The kind of request asking permission to spend, for <see cref="SpendPolicy.Decide"/>.</summary>
public enum SpendRequestKind
{
    /// <summary>An interactive user turn (voice/hotkey) — the router-model hop of the §12 tool loop.</summary>
    UserTurn,
    /// <summary>A scheduled/unattended turn (a fired reminder, a watcher reaction, a proactive briefing task).</summary>
    Background,
    /// <summary>A hard-turn escalation from the router model to the stronger reasoning model mid-turn.</summary>
    Escalation,
    /// <summary>Skill synthesis (<c>create_skill</c>/<c>update_skill</c>) — a paid stronger-model call.</summary>
    SkillSynthesis,
}

/// <summary>
/// The outcome of <see cref="SpendPolicy.Decide"/>: whether the request may proceed, whether the caller
/// should surface a near-cap warning, an honest deny message when it must not proceed, and whether it
/// must be pinned to the cheap router model instead of an escalation/stronger model.
/// </summary>
public sealed record SpendDecision(bool Allowed, bool Warn, string? DenyReason, bool CheapModelOnly);

/// <summary>
/// Pure, side-effect-free cap-degradation policy (W4). Takes a <see cref="SpendState"/> (from the concrete
/// limiter's <c>GetStateAsync</c>, or computed inline via <see cref="ComputeTier"/> against the
/// <see cref="ISpendLimiter"/> interface's <c>SpentTodayAsync</c>/<c>DailyCapUsd</c> members) and a
/// <see cref="SpendRequestKind"/>, and returns what the caller should do. Never touches the database or the
/// network — every branch is a total function of its two inputs, so it is exhaustively unit-testable as a
/// decision matrix. Lives in Axon.Core (not Axon.Safety) so Axon.Reasoning/Axon.Skills can consult it via
/// their existing Core reference without crossing the "safety via Core interfaces only" project boundary.
///
/// <list type="bullet">
///   <item><description><b>Ok</b> — allow, no warning.</description></item>
///   <item><description><b>Warn80</b> — allow everything, flag a warning the caller MAY surface.</description></item>
///   <item><description><b>Capped</b> — <see cref="SpendRequestKind.UserTurn"/> is still allowed but pinned
///   to the cheap router model (<see cref="SpendDecision.CheapModelOnly"/>, which also implies denying any
///   further escalation this turn); <see cref="SpendRequestKind.Escalation"/>,
///   <see cref="SpendRequestKind.Background"/>, and <see cref="SpendRequestKind.SkillSynthesis"/> are
///   denied outright with an honest <see cref="SpendDecision.DenyReason"/>.</description></item>
/// </list>
/// </summary>
public static class SpendPolicy
{
    /// <summary>Warn80 begins at 80% of the cap; Capped begins at (or a non-positive cap always is) 100%.</summary>
    private const decimal WarnThresholdFraction = 0.8m;

    /// <summary>
    /// Classifies <paramref name="spentUsd"/> against <paramref name="capUsd"/> into a <see cref="SpendTier"/>.
    /// A non-positive cap is always <see cref="SpendTier.Capped"/> (there is no headroom to spend against).
    /// </summary>
    public static SpendTier ComputeTier(decimal spentUsd, decimal capUsd)
    {
        if (capUsd <= 0m) return SpendTier.Capped;
        if (spentUsd >= capUsd) return SpendTier.Capped;
        if (spentUsd >= capUsd * WarnThresholdFraction) return SpendTier.Warn80;
        return SpendTier.Ok;
    }

    /// <summary>The graceful-degradation decision for one <paramref name="requestKind"/> given <paramref name="state"/>.</summary>
    public static SpendDecision Decide(SpendState state, SpendRequestKind requestKind)
    {
        ArgumentNullException.ThrowIfNull(state);

        return state.Tier switch
        {
            SpendTier.Ok => new SpendDecision(Allowed: true, Warn: false, DenyReason: null, CheapModelOnly: false),
            SpendTier.Warn80 => new SpendDecision(Allowed: true, Warn: true, DenyReason: null, CheapModelOnly: false),
            SpendTier.Capped => requestKind switch
            {
                SpendRequestKind.UserTurn => new SpendDecision(
                    Allowed: true, Warn: true, DenyReason: null, CheapModelOnly: true),
                SpendRequestKind.Escalation => new SpendDecision(
                    Allowed: false, Warn: true,
                    DenyReason: "The daily spend cap has been reached — staying on the cheap model instead of escalating.",
                    CheapModelOnly: true),
                SpendRequestKind.Background => new SpendDecision(
                    Allowed: false, Warn: true,
                    DenyReason: "The daily spend cap has been reached — background/scheduled work is paused until it resets.",
                    CheapModelOnly: false),
                SpendRequestKind.SkillSynthesis => new SpendDecision(
                    Allowed: false, Warn: true,
                    DenyReason: "The daily spend cap has been reached — learning new skills is paused until it resets.",
                    CheapModelOnly: false),
                _ => new SpendDecision(
                    Allowed: false, Warn: true, DenyReason: "The daily spend cap has been reached.", CheapModelOnly: false),
            },
            _ => new SpendDecision(Allowed: true, Warn: false, DenyReason: null, CheapModelOnly: false),
        };
    }
}

/// <summary>
/// Ambient "which feature is this LLM call for" tag, read by the spend-metering decorator when it records
/// usage so every call site's spend attributes to the right feature WITHOUT threading an extra parameter
/// through every <see cref="ILlmClient"/> caller (many of which — <c>UntrustedReader</c>,
/// <c>SkillSynthesizer</c>, the App.xaml.cs dictation/directedness closures — share one
/// <see cref="ILlmClient"/> instance).
///
/// <para>Backed by an <see cref="AsyncLocal{T}"/> so the tag flows correctly across <c>await</c> boundaries
/// within one logical call chain and never leaks across concurrent/unrelated chains (each async flow gets
/// its own copy-on-write value). <see cref="Feature"/> defaults to <see cref="DefaultFeature"/>
/// ("reasoning") when nothing has scoped it — the main §12 tool-use loop's calls need no wrapping.</para>
/// </summary>
public static class SpendContext
{
    /// <summary>The feature tag used when no <see cref="UseFeature"/> scope is active (the main reasoning loop).</summary>
    public const string DefaultFeature = "reasoning";

    private static readonly AsyncLocal<string?> _feature = new();

    /// <summary>The feature tag the CURRENT async flow is scoped to, or <see cref="DefaultFeature"/> if none.</summary>
    public static string Feature => _feature.Value is { Length: > 0 } f ? f : DefaultFeature;

    /// <summary>
    /// Scopes <see cref="Feature"/> to <paramref name="feature"/> for the lifetime of the returned
    /// <see cref="IDisposable"/> (use in a <c>using</c> block around one <see cref="ILlmClient"/> call).
    /// Restores whatever was active before on <c>Dispose</c>, so nested/sequential scopes compose safely.
    /// </summary>
    public static IDisposable UseFeature(string feature)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(feature);
        string? previous = _feature.Value;
        _feature.Value = feature;
        return new FeatureScope(previous);
    }

    private sealed class FeatureScope : IDisposable
    {
        private readonly string? _previous;
        private bool _disposed;

        public FeatureScope(string? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _feature.Value = _previous;
        }
    }
}
