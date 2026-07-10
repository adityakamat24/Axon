using Axon;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W4 real-cost-accounting extension to <see cref="GlassBoards.Build_Spending"/>: the new
/// 5-arg overload renders a per-feature and per-model USD breakdown from metered <see cref="SpendLedgerEntry"/>
/// rows plus a 7-day rollup, degrades gracefully to the existing board when no ledger rows are supplied
/// (proving the back-compat 3-arg overload — used by <c>GlassBoxTools.ShowSpendingTool</c> and
/// <c>GlassBoardsTests</c> — is unaffected), and keeps the existing near-cap warning styling untouched.
/// </summary>
public sealed class GlassBoardsSpendingLedgerTests
{
    private static SpendLedgerEntry Row(string feature, string model, decimal usd, DateTime? ts = null) =>
        new(1, ts ?? DateTime.UtcNow, feature, model, 1000, 500, 0, 0, usd);

    [Fact]
    public void Build_Spending_NoLedgerRows_OmitsMeteredBreakdown_ButKeepsExistingSections()
    {
        string html = GlassBoards.Build_Spending(
            today: 2.50m, cap: 5.00m, rows: Array.Empty<AuditRecord>(),
            ledgerToday: Array.Empty<SpendLedgerEntry>(), ledger7Day: Array.Empty<SpendLedgerEntry>());

        Assert.Contains("Spent today", html);
        Assert.Contains("Daily cap", html);
        Assert.DoesNotContain("Metered spend today", html);
        Assert.DoesNotContain("Last 7 days (metered)", html);
    }

    [Fact]
    public void Build_Spending_BackCompatOverload_MatchesFiveArgOverload_WithEmptyLedger()
    {
        var rows = Array.Empty<AuditRecord>();
        string threeArg = GlassBoards.Build_Spending(1.00m, 5.00m, rows);
        string fiveArgEmpty = GlassBoards.Build_Spending(
            1.00m, 5.00m, rows, Array.Empty<SpendLedgerEntry>(), Array.Empty<SpendLedgerEntry>());

        Assert.Equal(fiveArgEmpty, threeArg);
    }

    [Fact]
    public void Build_Spending_WithLedgerToday_RendersPerFeatureAndPerModelBreakdown()
    {
        var ledgerToday = new[]
        {
            Row("reasoning", "claude-haiku-4-5", 0.0050m),
            Row("reasoning", "claude-haiku-4-5", 0.0025m),
            Row("dictation", "claude-haiku-4-5", 0.0010m),
            Row("skill-synth", "claude-sonnet-4-6", 0.1500m),
        };

        string html = GlassBoards.Build_Spending(
            today: 0.16m, cap: 5.00m, rows: Array.Empty<AuditRecord>(),
            ledgerToday: ledgerToday, ledger7Day: ledgerToday);

        Assert.Contains("Metered spend today", html);
        Assert.Contains("reasoning", html);
        Assert.Contains("dictation", html);
        Assert.Contains("skill-synth", html);
        Assert.Contains("claude-haiku-4-5", html);
        Assert.Contains("claude-sonnet-4-6", html);
        // The highest-spend feature (skill-synth, $0.15) sorts first in the breakdown.
        int skillSynthIdx = html.IndexOf("skill-synth", StringComparison.Ordinal);
        int reasoningIdx = html.IndexOf(">reasoning<", StringComparison.Ordinal);
        Assert.True(skillSynthIdx >= 0 && reasoningIdx >= 0 && skillSynthIdx < reasoningIdx);
    }

    [Fact]
    public void Build_Spending_WithLedger7Day_RendersRollupTotal()
    {
        var ledger7Day = new[]
        {
            Row("reasoning", "claude-haiku-4-5", 1.2500m),
            Row("reasoning", "claude-haiku-4-5", 0.7500m),
        };

        string html = GlassBoards.Build_Spending(
            today: 1.00m, cap: 5.00m, rows: Array.Empty<AuditRecord>(),
            ledgerToday: Array.Empty<SpendLedgerEntry>(), ledger7Day: ledger7Day);

        Assert.Contains("Last 7 days (metered)", html);
        Assert.Contains("$2.00 total across 2 metered call(s)", html);
    }

    [Fact]
    public void Build_Spending_NearCapWarning_StillRendersWithLedgerData()
    {
        var ledgerToday = new[] { Row("reasoning", "claude-haiku-4-5", 0.01m) };

        string html = GlassBoards.Build_Spending(
            today: 4.50m, cap: 5.00m, rows: Array.Empty<AuditRecord>(),
            ledgerToday: ledgerToday, ledger7Day: ledgerToday);

        Assert.Contains("ax-badge ax-warn", html);
        Assert.Contains("Near cap", html);
    }
}
