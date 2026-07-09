using Axon;
using Axon.Storage;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="RecallCaptureService"/> (workstream F1): the PURE capture decision (exhaustive — disabled
/// default, Axon's own window, the password-manager denylist, user exclusions) and the timeline poll flow
/// (foreground-change title events + throttled same-window text events), all headless via seams.
/// </summary>
public sealed class RecallCaptureServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly AxonDatabase _db;
    private readonly RecallStore _store;

    public RecallCaptureServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "axon-recall-svc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _db = new AxonDatabase(Path.Combine(_dir, "axon.db"));
        _store = new RecallStore(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ── PURE decision — ShouldCapture ────────────────────────────────────────────

    [Fact]
    public void ShouldCapture_DisabledByDefault_NeverCaptures()
    {
        Assert.False(RecallCaptureService.ShouldCapture("chrome", "Anything", enabled: false, excludedCsv: null));
    }

    [Fact]
    public void ShouldCapture_NullOrEmptyProcess_False()
    {
        Assert.False(RecallCaptureService.ShouldCapture(null, "t", true, null));
        Assert.False(RecallCaptureService.ShouldCapture("   ", "t", true, null));
    }

    [Fact]
    public void ShouldCapture_AxonOwnWindow_False()
    {
        Assert.False(RecallCaptureService.ShouldCapture("axon", "Axon", true, null));
        Assert.False(RecallCaptureService.ShouldCapture("AXON", "Axon", true, null));
    }

    [Theory]
    [InlineData("keepass")]
    [InlineData("keepassxc")]
    [InlineData("1password")]
    [InlineData("bitwarden")]
    [InlineData("lastpass")]
    [InlineData("dashlane")]
    public void ShouldCapture_PasswordManagerDenylist_False(string process)
    {
        // Single-sourced from ScreenContext.IsDenylisted — even with an EMPTY exclusions CSV it stays blocked.
        Assert.False(RecallCaptureService.ShouldCapture(process, "Vault", true, ""));
    }

    [Fact]
    public void ShouldCapture_UserExcludedApp_False()
    {
        Assert.False(RecallCaptureService.ShouldCapture("signal", "Signal", true, "signal, telegram"));
        Assert.False(RecallCaptureService.ShouldCapture("telegram", "Telegram", true, "signal, telegram"));
    }

    [Fact]
    public void ShouldCapture_NormalApp_True()
    {
        Assert.True(RecallCaptureService.ShouldCapture("chrome", "Some article", true, "signal,telegram"));
        Assert.True(RecallCaptureService.ShouldCapture("code", null, true, null));
    }

    [Theory]
    [InlineData("signal", "signal", true)]
    [InlineData("signal", "signal.exe", true)]     // trailing .exe on the exclusion entry ignored
    [InlineData("SIGNAL", "signal", true)]         // case-insensitive
    [InlineData("chrome", "signal,telegram", false)]
    [InlineData("chrome", "", false)]
    [InlineData("chrome", null, false)]
    public void IsExcluded_Matches(string process, string? csv, bool expected)
    {
        Assert.Equal(expected, RecallCaptureService.IsExcluded(process, csv));
    }

    // ── Poll flow ──────────────────────────────────────────────────────────────

    private sealed class Harness
    {
        public bool Enabled = true;
        public string? Excluded = "";
        public int Days = 7;
        public (string? Process, string? Title) Fg = (null, null);
        public string VisibleText = "the visible on-screen text";
        public DateTime Now = new(2026, 7, 8, 12, 0, 0, DateTimeKind.Utc);
    }

    private RecallCaptureService Build(Harness h) => new(
        _store,
        snapshot: () => h.Fg,
        readVisibleText: _ => Task.FromResult(h.VisibleText),
        isEnabled: () => h.Enabled,
        retentionDays: () => h.Days,
        excludedApps: () => h.Excluded,
        utcNow: () => h.Now,
        textIntervalSeconds: 30);

    [Fact]
    public async Task Poll_Disabled_CapturesNothing()
    {
        var h = new Harness { Enabled = false, Fg = ("chrome", "A page") };
        await Build(h).PollOnceAsync();
        Assert.Equal(0, await _store.CountAsync());
    }

    [Fact]
    public async Task Poll_ForegroundChange_CapturesTitleEvent()
    {
        var h = new Harness { Fg = ("chrome", "A page") };
        var svc = Build(h);
        await svc.PollOnceAsync();

        var rows = await _store.SearchAsync(null, null, 30);
        Assert.Single(rows);
        Assert.Equal("chrome", rows[0].Process);
        Assert.Equal("A page", rows[0].Title);
        Assert.Equal("", rows[0].Text); // title-only event, no UIA read on change
    }

    [Fact]
    public async Task Poll_SameWindowBeforeInterval_NoTextEvent()
    {
        var h = new Harness { Fg = ("chrome", "A page") };
        var svc = Build(h);
        await svc.PollOnceAsync();          // change -> title event
        h.Now = h.Now.AddSeconds(10);       // < 30s
        await svc.PollOnceAsync();          // same window, too soon
        Assert.Equal(1, await _store.CountAsync());
    }

    [Fact]
    public async Task Poll_SameWindowAfterInterval_CapturesTextEvent()
    {
        var h = new Harness { Fg = ("chrome", "A page") };
        var svc = Build(h);
        await svc.PollOnceAsync();          // change -> title event
        h.Now = h.Now.AddSeconds(31);       // >= 30s
        await svc.PollOnceAsync();          // same window -> text event

        Assert.Equal(2, await _store.CountAsync());
        var withText = await _store.SearchAsync("visible", null, 30);
        Assert.Single(withText);
        Assert.Contains("visible", withText[0].Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Poll_NewForegroundWindow_CapturesAnotherTitleEvent()
    {
        var h = new Harness { Fg = ("chrome", "Page A") };
        var svc = Build(h);
        await svc.PollOnceAsync();
        h.Now = h.Now.AddSeconds(2);
        h.Fg = ("code", "Page B");
        await svc.PollOnceAsync();
        Assert.Equal(2, await _store.CountAsync());
    }

    [Fact]
    public async Task Poll_DenylistedForeground_CapturesNothing()
    {
        var h = new Harness { Fg = ("keepass", "My Vault") };
        await Build(h).PollOnceAsync();
        Assert.Equal(0, await _store.CountAsync());
    }
}
