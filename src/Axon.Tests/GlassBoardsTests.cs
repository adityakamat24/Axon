using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the PURE Glass Box board builders (<see cref="GlassBoards"/>) — Axon's transparency rendered to ax-*
/// HTML from already-persisted data. Verifies the activity timeline groups + the verification badge flips with
/// the chain result, the spend board's cap bar + subscription-usage parse, the skills library's permission
/// rows + empty state, and the friendly-action humanization (curated + fallback).
/// Design-v3: stat-strip summary cells, ax-section-label headers, timeline entries, tone badges.
/// </summary>
public sealed class GlassBoardsTests
{
    private static AuditRecord Row(DateTime ts, string action, string result = "ok") =>
        new(1, ts, action, "", "sha", result, "", "hmac");

    [Fact]
    public void Activity_VerifiedBadge_GroupsByDay_AndHumanizes()
    {
        var now = DateTime.UtcNow;
        var rows = new[]
        {
            Row(now, "write_file"),
            Row(now.AddHours(-1), "build_completed", "subscription-usage~$0.40"),
            Row(now.AddDays(-1), "frobnicate_thing"),  // unknown → humanized
        };

        string verified = GlassBoards.Build_Activity(rows, chainVerified: true, days: 3);
        // design-v3: compact stat strip + quiet tone badge (not a banner)
        Assert.Contains("ax-section-strip", verified);          // summary strip present
        Assert.Contains("ax-stat-cell", verified);              // stat cells in strip
        Assert.Contains("chain verified", verified);            // verified badge text
        Assert.Contains("ax-badge ax-ok", verified);            // emerald tone badge
        Assert.Contains("Wrote a file", verified);
        Assert.Contains("Finished a background build", verified);
        Assert.Contains("Frobnicate thing", verified);          // fallback humanize (cap + spaces)
        Assert.Contains("ax-timeline", verified);
        Assert.Contains("ax-spark", verified);                  // per-day sparkline

        string broken = GlassBoards.Build_Activity(rows, chainVerified: false, days: 3);
        Assert.Contains("chain unverified", broken);            // warn badge text
        Assert.Contains("ax-badge ax-warn", broken);            // warn tone
        Assert.DoesNotContain("chain verified", broken);
    }

    [Fact]
    public void Activity_EmptyWindow_ShowsFriendlyNothing()
    {
        var old = new[] { Row(DateTime.UtcNow.AddDays(-40), "write_file") }; // outside a 3-day window
        string html = GlassBoards.Build_Activity(old, true, 3);
        Assert.Contains("Nothing logged", html);
    }

    [Theory]
    [InlineData("write_file", "Wrote a file")]
    [InlineData("run_powershell", "Ran a PowerShell script (you approved it)")]
    [InlineData("skill.create", "Wrote itself a new skill")]
    [InlineData("reminder.set", "Set a reminder")]
    [InlineData("some_new_action", "Some new action")]
    public void FriendlyAction_MapsAndHumanizes(string action, string expected)
    {
        Assert.Equal(expected, GlassBoards.FriendlyAction(action));
    }

    [Fact]
    public void Spending_ShowsTodayVsCap_BarPct_AndParsesBuildUsage()
    {
        var rows = new[]
        {
            Row(DateTime.UtcNow, "build_completed", "exit=0 files=12 subscription-usage~$1.25 done"),
            Row(DateTime.UtcNow, "build_completed", "subscription-usage~$0.75"),
            Row(DateTime.UtcNow, "write_file"),
        };
        string html = GlassBoards.Build_Spending(today: 2.50m, cap: 5.00m, rows);

        Assert.Contains("$2.50", html);
        Assert.Contains("$5.00", html);
        Assert.Contains("--v:50", html);     // 2.50 / 5.00 = 50% of cap
        Assert.Contains("$2.00", html);      // 1.25 + 0.75 build subscription usage
        // design-v3: compact stat strip, section label for breakdown table
        Assert.Contains("ax-section-strip", html);
        Assert.Contains("ax-stat-cell", html);
        Assert.Contains("ax-section-label", html);          // floating caps label not a boxed header
        Assert.Contains("ax-table", html);                  // breakdown as table
    }

    [Fact]
    public void Spending_ZeroCap_DoesNotDivideByZero()
    {
        string html = GlassBoards.Build_Spending(0m, 0m, System.Array.Empty<AuditRecord>());
        Assert.Contains("$0.00", html);
        Assert.Contains("--v:0", html);
    }

    [Fact]
    public void Spending_NearCap_ShowsWarnBadge()
    {
        // 80%+ triggers the near-cap warn badge
        string html = GlassBoards.Build_Spending(today: 4.10m, cap: 5.00m, System.Array.Empty<AuditRecord>());
        Assert.Contains("ax-badge ax-warn", html);          // --warn tone badge, not a giant callout
        Assert.Contains("Near cap", html);
    }

    [Fact]
    public void Skills_ListRowPerSkill_WithPermissions_AndEmptyState()
    {
        Assert.Contains("No custom skills yet", GlassBoards.Build_Skills(System.Array.Empty<SkillRecord>()));

        var scope = new CapabilityScope(false, false,
            FsRead: new[] { "C:\\Users\\me\\Downloads" }, FsWrite: System.Array.Empty<string>(),
            NetHosts: new[] { "api.example.com" }, TouchesUntrustedContent: false);
        var skill = new SkillRecord("id1", "png_to_jpg", "Convert a PNG to JPG", "{n}->{out}", scope,
            "code", 2, "hmac:x", System.DateTime.UtcNow, "lexical-v1", 0);

        string html = GlassBoards.Build_Skills(new[] { skill });
        Assert.Contains("png_to_jpg", html);
        Assert.Contains("Convert a PNG to JPG", html);
        Assert.Contains("v2", html);                        // skill version badge
        Assert.Contains("api.example.com", html);          // network permission surfaced
        Assert.Contains("Downloads", html);                 // read permission surfaced
        Assert.Contains("Spends nothing", html);
        // design-v3: list-row layout, not full-width cards
        Assert.Contains("ax-section-label", html);         // floating caps label for section
        Assert.DoesNotContain("ax-card", html);            // no card-per-tool grids
    }
}
