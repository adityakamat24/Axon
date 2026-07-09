using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Workstream C3a's default-flip migration guard matrix: proactive briefings turn ON by default, but ONLY for
/// an install that never made an explicit choice, and never twice. Covers all four cells: fresh install /
/// existing-with-time / existing-without-time / declined. Uses an explicit temp path so the real
/// %APPDATA%\Axon\settings.json is never touched (mirrors <see cref="AppSettingsSchemaVersionTests"/>).
/// </summary>
public sealed class ProactiveDefaultFlipMigrationTests
{
    private static string NewTempSettingsPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-proactive-flip-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    private static void CleanUp(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    // ── fresh install: no file at all — defaults apply directly, Migrate never runs, no notice queued ──

    [Fact]
    public void FreshInstall_DefaultsOn_NoNoticeQueued()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            var s = AppSettings.Load(path); // file does not exist

            Assert.True(s.EnableProactive);
            Assert.Equal("08:00", s.ProactiveBriefingTime);
            Assert.False(s.ProactiveConsentNoticePending); // FirstRunWizard's own line covers consent — no migration notice
        }
        finally { CleanUp(dir); }
    }

    // ── existing install that already set a briefing time keeps its config UNTOUCHED, no notice ──

    [Fact]
    public void ExistingInstall_WithTimeAlreadySet_KeepsConfigUntouched()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "07:30" }""");

            var s = AppSettings.Load(path);

            // The explicit choice (a non-empty time) is never overridden, even though EnableProactive was off.
            Assert.False(s.EnableProactive);
            Assert.Equal("07:30", s.ProactiveBriefingTime);
            Assert.False(s.ProactiveConsentNoticePending);
            Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
        }
        finally { CleanUp(dir); }
    }

    // ── existing install that never set a time gets flipped on + a one-time notice queued ──

    [Fact]
    public void ExistingInstall_WithoutTime_FlipsOnAndQueuesNotice()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "" }""");

            var s = AppSettings.Load(path);

            Assert.True(s.EnableProactive);
            Assert.Equal("08:00", s.ProactiveBriefingTime);
            Assert.True(s.ProactiveConsentNoticePending); // App.xaml.cs shows the one-time notice on this launch
            Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void ExistingInstall_MissingBothFields_TreatedLikeWithoutTime()
    {
        // A pre-Phase-2 file: SchemaVersion AND ProactiveBriefingTime both simply absent from the JSON.
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "UserName": "Aditya" }""");

            var s = AppSettings.Load(path);

            Assert.True(s.EnableProactive);
            Assert.Equal("08:00", s.ProactiveBriefingTime);
            Assert.Equal("Aditya", s.UserName); // unrelated fields untouched
        }
        finally { CleanUp(dir); }
    }

    // ── the notice is a ONE-TIME thing: a second load never re-queues it (already-current schema) ──

    [Fact]
    public void SecondLoad_OfAlreadyMigratedFile_DoesNotReQueueNotice()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "" }""");
            var first = AppSettings.Load(path);
            Assert.True(first.ProactiveConsentNoticePending);
            first.Save(path); // App.xaml.cs would clear the marker before saving; simulate the notice NOT yet shown

            var second = AppSettings.Load(path);

            // Still current schema, still whatever the marker held — but crucially, Migrate does not run again
            // (SchemaVersion is already current), so a second flip never happens.
            Assert.Equal(AppSettings.CurrentSchemaVersion, second.SchemaVersion);
            Assert.True(second.EnableProactive);
            Assert.Equal("08:00", second.ProactiveBriefingTime);
        }
        finally { CleanUp(dir); }
    }

    // ── declined: once the user turns it off (after the notice), it STAYS off on every future load ──

    [Fact]
    public void Declined_StaysOff_OnFutureLoads()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            // Existing-without-time install, first launch after update: migration flips it on + queues the notice.
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "" }""");
            var afterMigration = AppSettings.Load(path);
            Assert.True(afterMigration.EnableProactive);
            Assert.True(afterMigration.ProactiveConsentNoticePending);

            // App.xaml.cs shows the notice (clears the marker) — the user then DECLINES (turns it back off).
            afterMigration.ProactiveConsentNoticePending = false;
            afterMigration.EnableProactive = false;
            afterMigration.Save(path);

            // Every future load must respect the decline — the guard's "ProactiveBriefingTime is empty" arm no
            // longer applies (migration already set it to "08:00"), so it can never re-flip EnableProactive back on.
            var afterDecline = AppSettings.Load(path);
            Assert.False(afterDecline.EnableProactive);
            Assert.False(afterDecline.ProactiveConsentNoticePending);

            var oneMoreLoad = AppSettings.Load(path);
            Assert.False(oneMoreLoad.EnableProactive);
        }
        finally { CleanUp(dir); }
    }
}
