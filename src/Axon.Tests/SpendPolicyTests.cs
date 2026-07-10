using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Exhaustively covers <see cref="SpendPolicy"/> (W4 item 5 — the pure cap-degradation policy): tier
/// classification boundaries via <see cref="SpendPolicy.ComputeTier"/>, and the full
/// <see cref="SpendTier"/> x <see cref="SpendRequestKind"/> decision matrix via <see cref="SpendPolicy.Decide"/>.
/// Every case is a total function of its two inputs — no database, no network.
/// </summary>
public sealed class SpendPolicyTests
{
    // ── ComputeTier boundaries ───────────────────────────────────────────────

    [Fact]
    public void ComputeTier_WellUnder80Percent_IsOk()
    {
        Assert.Equal(SpendTier.Ok, SpendPolicy.ComputeTier(spentUsd: 1m, capUsd: 10m));
    }

    [Fact]
    public void ComputeTier_ExactlyZeroSpent_IsOk()
    {
        Assert.Equal(SpendTier.Ok, SpendPolicy.ComputeTier(spentUsd: 0m, capUsd: 10m));
    }

    [Fact]
    public void ComputeTier_JustBelow80Percent_IsOk()
    {
        // 7.99 / 10 = 79.9% — still Ok.
        Assert.Equal(SpendTier.Ok, SpendPolicy.ComputeTier(spentUsd: 7.99m, capUsd: 10m));
    }

    [Fact]
    public void ComputeTier_ExactlyAt80Percent_IsWarn80()
    {
        Assert.Equal(SpendTier.Warn80, SpendPolicy.ComputeTier(spentUsd: 8m, capUsd: 10m));
    }

    [Fact]
    public void ComputeTier_Between80And100Percent_IsWarn80()
    {
        Assert.Equal(SpendTier.Warn80, SpendPolicy.ComputeTier(spentUsd: 9.5m, capUsd: 10m));
    }

    [Fact]
    public void ComputeTier_JustBelowCap_IsWarn80()
    {
        Assert.Equal(SpendTier.Warn80, SpendPolicy.ComputeTier(spentUsd: 9.99m, capUsd: 10m));
    }

    [Fact]
    public void ComputeTier_ExactlyAtCap_IsCapped()
    {
        Assert.Equal(SpendTier.Capped, SpendPolicy.ComputeTier(spentUsd: 10m, capUsd: 10m));
    }

    [Fact]
    public void ComputeTier_OverCap_IsCapped()
    {
        Assert.Equal(SpendTier.Capped, SpendPolicy.ComputeTier(spentUsd: 15m, capUsd: 10m));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ComputeTier_NonPositiveCap_IsAlwaysCapped(decimal cap)
    {
        Assert.Equal(SpendTier.Capped, SpendPolicy.ComputeTier(spentUsd: 0m, capUsd: cap));
    }

    // ── Decide: Ok tier — always allow, never warn ───────────────────────────

    [Theory]
    [InlineData(SpendRequestKind.UserTurn)]
    [InlineData(SpendRequestKind.Background)]
    [InlineData(SpendRequestKind.Escalation)]
    [InlineData(SpendRequestKind.SkillSynthesis)]
    public void Decide_OkTier_AllowsEveryRequestKind_NoWarning(SpendRequestKind kind)
    {
        var state = new SpendState(SpentUsd: 1m, CapUsd: 10m, Tier: SpendTier.Ok);

        SpendDecision decision = SpendPolicy.Decide(state, kind);

        Assert.True(decision.Allowed);
        Assert.False(decision.Warn);
        Assert.Null(decision.DenyReason);
        Assert.False(decision.CheapModelOnly);
    }

    // ── Decide: Warn80 tier — always allow, always warn ──────────────────────

    [Theory]
    [InlineData(SpendRequestKind.UserTurn)]
    [InlineData(SpendRequestKind.Background)]
    [InlineData(SpendRequestKind.Escalation)]
    [InlineData(SpendRequestKind.SkillSynthesis)]
    public void Decide_Warn80Tier_AllowsEveryRequestKind_AndWarns(SpendRequestKind kind)
    {
        var state = new SpendState(SpentUsd: 8.5m, CapUsd: 10m, Tier: SpendTier.Warn80);

        SpendDecision decision = SpendPolicy.Decide(state, kind);

        Assert.True(decision.Allowed);
        Assert.True(decision.Warn);
        Assert.Null(decision.DenyReason);
        Assert.False(decision.CheapModelOnly);
    }

    // ── Decide: Capped tier — the graceful-degradation matrix ────────────────

    [Fact]
    public void Decide_Capped_UserTurn_AllowedOnCheapModelOnly()
    {
        var state = new SpendState(SpentUsd: 10m, CapUsd: 10m, Tier: SpendTier.Capped);

        SpendDecision decision = SpendPolicy.Decide(state, SpendRequestKind.UserTurn);

        Assert.True(decision.Allowed);
        Assert.True(decision.Warn);
        Assert.True(decision.CheapModelOnly);
        Assert.Null(decision.DenyReason);
    }

    [Fact]
    public void Decide_Capped_Escalation_Denied()
    {
        var state = new SpendState(SpentUsd: 10m, CapUsd: 10m, Tier: SpendTier.Capped);

        SpendDecision decision = SpendPolicy.Decide(state, SpendRequestKind.Escalation);

        Assert.False(decision.Allowed);
        Assert.True(decision.Warn);
        Assert.NotNull(decision.DenyReason);
        Assert.NotEmpty(decision.DenyReason!);
    }

    [Fact]
    public void Decide_Capped_Background_DeniedWithHonestMessage()
    {
        var state = new SpendState(SpentUsd: 12m, CapUsd: 10m, Tier: SpendTier.Capped);

        SpendDecision decision = SpendPolicy.Decide(state, SpendRequestKind.Background);

        Assert.False(decision.Allowed);
        Assert.True(decision.Warn);
        Assert.False(decision.CheapModelOnly);
        Assert.Contains("cap", decision.DenyReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Decide_Capped_SkillSynthesis_DeniedWithHonestMessage()
    {
        var state = new SpendState(SpentUsd: 10m, CapUsd: 10m, Tier: SpendTier.Capped);

        SpendDecision decision = SpendPolicy.Decide(state, SpendRequestKind.SkillSynthesis);

        Assert.False(decision.Allowed);
        Assert.True(decision.Warn);
        Assert.False(decision.CheapModelOnly);
        Assert.Contains("skill", decision.DenyReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Decide_Capped_NonPositiveCap_UserTurnStillDegradesRatherThanCrashing()
    {
        var state = new SpendState(SpentUsd: 0m, CapUsd: 0m, Tier: SpendPolicy.ComputeTier(0m, 0m));

        SpendDecision decision = SpendPolicy.Decide(state, SpendRequestKind.UserTurn);

        Assert.Equal(SpendTier.Capped, state.Tier);
        Assert.True(decision.Allowed);
        Assert.True(decision.CheapModelOnly);
    }

    [Fact]
    public void Decide_NullState_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SpendPolicy.Decide(null!, SpendRequestKind.UserTurn));
    }
}
