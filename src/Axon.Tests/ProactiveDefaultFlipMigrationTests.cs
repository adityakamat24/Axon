using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Workstream C3a originally flipped proactive briefings ON by default for an install that had never made an
/// explicit choice. Workstream W9 reverses that posture — proactive is OPT-IN, not opt-out — so the v2
/// migration block (still present, unmodified, for a schema-0/1 file) that performs the OLD auto-flip-on is
/// immediately followed, in the SAME <c>Migrate</c> pass, by a v5 block that reverts the exact "untouched
/// default" fingerprint it leaves behind (<c>EnableProactive=true</c> AND <c>ProactiveBriefingTime=="08:00"</c>)
/// back to off and re-queues the one-time notice — now an ASK (a real Yes/No), not an FYI. Covers: fresh
/// install / existing-with-time / existing-without-time / an install that already made an explicit choice
/// (different time, or an explicit off) is never re-touched / a second load never re-migrates. Uses an
/// explicit temp path so the real %APPDATA%\Axon\settings.json is never touched (mirrors
/// <see cref="AppSettingsSchemaVersionTests"/>).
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

    // ── fresh install: no file at all — OFF by default, no notice queued (FirstRunWizard's own checkbox covers it) ──

    [Fact]
    public void FreshInstall_DefaultsOff_NoNoticeQueued()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            var s = AppSettings.Load(path); // file does not exist

            Assert.False(s.EnableProactive);
            Assert.Equal("08:00", s.ProactiveBriefingTime); // suggested default time, inert while disabled
            Assert.False(s.ProactiveConsentNoticePending); // FirstRunWizard's own checkbox covers consent — no migration notice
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

            // The explicit choice (a non-empty, non-default time) is never overridden by either the v2 or v5 block.
            Assert.False(s.EnableProactive);
            Assert.Equal("07:30", s.ProactiveBriefingTime);
            Assert.False(s.ProactiveConsentNoticePending);
            Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
        }
        finally { CleanUp(dir); }
    }

    /// <summary>An install that explicitly chose ON at a NON-default time must survive the v5 revert (only the
    /// exact untouched fingerprint — true + "08:00" — is reverted).</summary>
    [Fact]
    public void ExistingInstall_ExplicitlyOnAtCustomTime_NeverReverted()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 4, "EnableProactive": true, "ProactiveBriefingTime": "06:15" }""");

            var s = AppSettings.Load(path);

            Assert.True(s.EnableProactive);
            Assert.Equal("06:15", s.ProactiveBriefingTime);
            Assert.False(s.ProactiveConsentNoticePending);
        }
        finally { CleanUp(dir); }
    }

    // ── existing install that never set a time: the OLD flip is undone, re-queued as a real ask ──

    [Fact]
    public void ExistingInstall_WithoutTime_MigratesToOffWithAskQueued()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "" }""");

            var s = AppSettings.Load(path);

            // v2 flips EnableProactive/ProactiveBriefingTime on; v5 (same Migrate pass) sees the untouched
            // "true + 08:00" fingerprint and reverts EnableProactive to off, re-queuing the notice as an ASK.
            Assert.False(s.EnableProactive);
            Assert.Equal("08:00", s.ProactiveBriefingTime);
            Assert.True(s.ProactiveConsentNoticePending); // App.xaml.cs shows the one-time ASK on this launch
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

            Assert.False(s.EnableProactive);
            Assert.Equal("08:00", s.ProactiveBriefingTime);
            Assert.True(s.ProactiveConsentNoticePending);
            Assert.Equal("Aditya", s.UserName); // unrelated fields untouched
        }
        finally { CleanUp(dir); }
    }

    /// <summary>An install that already went through the v2→v5 migration in a PRIOR upgrade (schema already
    /// current, EnableProactive already sitting at false with the notice pending) must NOT be touched again —
    /// there is no v2/v5 re-entry once SchemaVersion is current.</summary>
    [Fact]
    public void SecondLoad_OfAlreadyMigratedFile_DoesNotReQueueOrReMigrate()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "" }""");
            var first = AppSettings.Load(path);
            Assert.False(first.EnableProactive);
            Assert.True(first.ProactiveConsentNoticePending);
            first.Save(path); // App.xaml.cs would clear the marker before saving; simulate the notice NOT yet shown

            var second = AppSettings.Load(path);

            Assert.Equal(AppSettings.CurrentSchemaVersion, second.SchemaVersion);
            Assert.False(second.EnableProactive);
            Assert.Equal("08:00", second.ProactiveBriefingTime);
            Assert.True(second.ProactiveConsentNoticePending);
        }
        finally { CleanUp(dir); }
    }

    // ── never answered: stays off on every future load (the new default posture, not a "decline") ──

    [Fact]
    public void NeverAnswered_StaysOff_OnFutureLoads()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            // Existing-without-time install, first launch after the W9 update: migration reverts to off + queues the ask.
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "" }""");
            var afterMigration = AppSettings.Load(path);
            Assert.False(afterMigration.EnableProactive);
            Assert.True(afterMigration.ProactiveConsentNoticePending);

            // App.xaml.cs shows the ask balloon (clears the marker either way); the user never answers it —
            // the balloon's own "No"/ignore path must leave EnableProactive exactly as it already is: off.
            afterMigration.ProactiveConsentNoticePending = false;
            afterMigration.Save(path);

            var laterLoad = AppSettings.Load(path);
            Assert.False(laterLoad.EnableProactive);
            Assert.False(laterLoad.ProactiveConsentNoticePending);

            var oneMoreLoad = AppSettings.Load(path);
            Assert.False(oneMoreLoad.EnableProactive);
        }
        finally { CleanUp(dir); }
    }

    // ── explicit Yes: once the user answers the ask balloon affirmatively, it STAYS on on every future load ──

    [Fact]
    public void ExplicitYes_ThroughAskBalloon_StaysOnFutureLoads()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 1, "EnableProactive": false, "ProactiveBriefingTime": "" }""");
            var afterMigration = AppSettings.Load(path);
            Assert.False(afterMigration.EnableProactive);
            Assert.True(afterMigration.ProactiveConsentNoticePending);

            // The user clicks "Yes" on the ask balloon: App.xaml.cs sets EnableProactive true explicitly.
            afterMigration.ProactiveConsentNoticePending = false;
            afterMigration.EnableProactive = true;
            afterMigration.Save(path);

            // SchemaVersion is already current, so Migrate never runs again — the v5 "revert the untouched
            // fingerprint" check does NOT re-fire even though the time is still literally "08:00": that check
            // only ever runs once, at the schema-4→5 migration step, never on a plain load of a current file.
            var afterYes = AppSettings.Load(path);
            Assert.True(afterYes.EnableProactive);
            Assert.Equal("08:00", afterYes.ProactiveBriefingTime);
            Assert.False(afterYes.ProactiveConsentNoticePending);
        }
        finally { CleanUp(dir); }
    }
}
