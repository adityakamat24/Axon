using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// The <c>set_briefing_schedule</c> tool's QUIET-HOURS HONESTY (Workstream A5, fix 6): a briefing time that lands
/// inside quiet hours must be reported truthfully — it slips to when quiet hours end, or (past the 2h late-window)
/// never fires — instead of a blanket "Done". Also covers the optional quiet_start/quiet_end validation. The pure
/// <see cref="SetBriefingScheduleTool.DescribeQuietConflict"/> is asserted directly (no disk); ExecuteAsync is
/// exercised only on its error paths (which return BEFORE persisting, so the real settings.json is never touched).
/// </summary>
public sealed class SetBriefingScheduleToolTests
{
    // ── DescribeQuietConflict: the honest prediction of what the engine will actually do ──

    [Fact]
    public void OutsideQuietHours_NoConflictNote()
    {
        // 8am with the default 22:00-07:00 quiet window — fires as asked.
        Assert.Equal("", SetBriefingScheduleTool.DescribeQuietConflict(new TimeOnly(8, 0), 22, 7));
    }

    [Fact]
    public void InsideQuiet_WithinLateWindow_SaysItSlipsToQuietEnd()
    {
        // 6am is inside 22:00-07:00; quiet ends at 07:00, only 1h away (≤2h) → it slips to 07:00.
        string note = SetBriefingScheduleTool.DescribeQuietConflict(new TimeOnly(6, 0), 22, 7);
        Assert.Contains("quiet hours", note);
        Assert.Contains("7:00 AM", note);
        Assert.DoesNotContain("won't fire", note);
    }

    [Fact]
    public void InsideQuiet_BeyondLateWindow_SaysItWontFire()
    {
        // 3am is inside 22:00-07:00; quiet ends 4h later (>2h) → it never fires.
        string note = SetBriefingScheduleTool.DescribeQuietConflict(new TimeOnly(3, 0), 22, 7);
        Assert.Contains("won't fire", note);
    }

    [Fact]
    public void LateNightInsideQuiet_QuietEndEarlierOnClock_SaysItWontFire()
    {
        // 11pm is inside 22:00-07:00; quiet-end 07:00 is EARLIER on the clock than 23:00, so the engine's
        // "not time yet" guard means it never reaches the fire — reported honestly.
        string note = SetBriefingScheduleTool.DescribeQuietConflict(new TimeOnly(23, 0), 22, 7);
        Assert.Contains("won't fire", note);
    }

    // ── ExecuteAsync error paths (no persistence, so the real settings.json is untouched) ──

    private static SetBriefingScheduleTool NewTool() => new(new AppSettings());
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public async Task OutOfRangeQuietHour_ReturnsError()
    {
        var r = await NewTool().ExecuteAsync("t", Json("""{ "time": "8", "quiet_start": 25 }"""));
        Assert.True(r.IsError);
        Assert.Contains("0 to 23", r.Content);
    }

    [Fact]
    public async Task UnparseableTime_ReturnsError()
    {
        var r = await NewTool().ExecuteAsync("t", Json("""{ "time": "banana" }"""));
        Assert.True(r.IsError);
    }

    [Fact]
    public async Task EmptyInput_NoTimeNoQuiet_ReturnsError()
    {
        var r = await NewTool().ExecuteAsync("t", Json("{}"));
        Assert.True(r.IsError);
    }
}
