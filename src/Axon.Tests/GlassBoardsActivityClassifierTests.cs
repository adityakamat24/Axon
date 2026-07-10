using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// W5 audit-board fix: <see cref="GlassBoards.Build_Activity"/> used to classify each timeline row as a
/// denial/approval by checking whether the TOOL NAME (<see cref="AuditRecord.Action"/>) contained
/// "deny/reject/error/fail" — for a gated tool the action IS the tool name (e.g. "write_file"), which almost
/// never matches, so a real decline rendered as a GREEN "ok" approval. These tests pin the fix: classification
/// now reads <see cref="AuditRecord.Result"/> instead, so a genuinely declined/errored/capped/scope-blocked row
/// renders red regardless of what the tool is called, and a tool whose NAME happens to contain a
/// scary-sounding substring (e.g. "reject_thing") is no longer misclassified just because of its name.
/// </summary>
public sealed class GlassBoardsActivityClassifierTests
{
    private static AuditRecord Row(DateTime ts, string action, string result) =>
        new(1, ts, action, "", "sha", result, "", "hmac");

    [Fact]
    public void DeclinedResult_RendersDenied_EvenThoughActionIsAnOrdinaryToolName()
    {
        var now = DateTime.UtcNow;
        // "write_file" contains none of the old name-substring keywords — the exact bug: a real decline used
        // to render green because the OLD classifier looked at this string, not at Result.
        var rows = new[] { Row(now, "write_file", "declined") };

        string html = GlassBoards.Build_Activity(rows, chainVerified: true, days: 3);

        Assert.Contains("ax-badge ax-err", html);
        Assert.Contains("denied", html);
        Assert.DoesNotContain(">ok</span>", html);
    }

    [Fact]
    public void ToolNamedWithScaryVerb_ButResultOk_RendersApproved()
    {
        // The INVERSE regression: a tool whose NAME contains "reject" (an unusual but legal tool name) must
        // NOT be misclassified as a denial just because of its name — only Result drives the badge now.
        var now = DateTime.UtcNow;
        var rows = new[] { Row(now, "reject_stale_drafts", "ok") };

        string html = GlassBoards.Build_Activity(rows, chainVerified: true, days: 3);

        Assert.Contains("ax-badge ax-ok", html);
        Assert.DoesNotContain("ax-badge ax-err", html);
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("scope_violation")]
    [InlineData("spend_cap_reached")]
    [InlineData("unknown_tool")]
    [InlineData("error")]
    public void EveryNegativeResultVocabulary_RendersDenied(string result)
    {
        var rows = new[] { Row(DateTime.UtcNow, "some_tool", result) };

        string html = GlassBoards.Build_Activity(rows, chainVerified: true, days: 3);

        Assert.Contains("ax-badge ax-err", html);
    }

    [Fact]
    public void ConfirmGrantedAndDenied_ClassifyByResult_AndHumanize()
    {
        var now = DateTime.UtcNow;
        var rows = new[]
        {
            Row(now,               "confirm.granted", "write_file approved in 42ms"),
            Row(now.AddMinutes(-1), "confirm.denied",  "delete_file declined in 10ms"),
        };

        string html = GlassBoards.Build_Activity(rows, chainVerified: true, days: 3);

        Assert.Contains("Approved a confirmation", html);
        Assert.Contains("Denied a confirmation", html);
    }

    [Fact]
    public void ApprovalsAndDenialsStats_CountByResult_NotByAction()
    {
        var now = DateTime.UtcNow;
        var rows = new[]
        {
            Row(now, "write_file", "dispatched"),
            Row(now, "write_file", "ok"),
            Row(now, "delete_file", "declined"),
        };

        string html = GlassBoards.Build_Activity(rows, chainVerified: true, days: 3);

        // 2 non-destructive (dispatched, ok) + 1 destructive (declined) — asserted against the EXACT stat
        // cell markup so this pins the actual computed count, not just the presence of the class.
        Assert.Contains("<div class=\"ax-stat ax-tone-up\" style=\"font-size:28px\">2</div>", html);   // Approvals
        Assert.Contains("<div class=\"ax-stat ax-tone-down\" style=\"font-size:28px\">1</div>", html); // Denials
    }

    [Fact]
    public void FriendlyAction_MapsNewW5Actions()
    {
        Assert.Equal("Approved a confirmation", GlassBoards.FriendlyAction("confirm.granted"));
        Assert.Equal("Denied a confirmation", GlassBoards.FriendlyAction("confirm.denied"));
        Assert.Equal("Undid a file write", GlassBoards.FriendlyAction("undo_last_file_write"));
    }
}
