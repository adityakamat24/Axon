using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W8 viewer-theme migration: the old <c>UseCinematicHudTheme</c> bool became the
/// tri-state <see cref="AppSettings.BoardTheme"/> string ("ops"|"hud"|"terminal", default
/// "terminal"). The matrix: absent (no prior settings.json, or a truly old pre-bool file) →
/// "terminal"; an existing file with the legacy bool true → "hud"; false → "ops" (an existing
/// user's explicit choice must survive the schema bump unchanged). Uses an explicit temp path so
/// the real %APPDATA%\Axon\settings.json is never touched.
/// </summary>
public sealed class AppSettingsBoardThemeMigrationTests
{
    private static string NewTempSettingsPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-boardtheme-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    private static void CleanUp(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    [Fact]
    public void FreshInstall_NoSettingsFile_DefaultsToTerminal()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            var loaded = AppSettings.Load(path); // file does not exist -> new AppSettings() defaults
            Assert.Equal("terminal", loaded.BoardTheme);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void NewSettings_InMemory_DefaultsToTerminal_BeforeAnySaveLoad()
    {
        Assert.Equal("terminal", new AppSettings().BoardTheme);
    }

    [Fact]
    public void OldFile_PredatingTheBool_SchemaZero_MigratesTo_Terminal()
    {
        // A truly old file (schema 0, before UseCinematicHudTheme even existed) has no legacy key.
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 0, "UserName": "Aditya" }""");
            var loaded = AppSettings.Load(path);

            Assert.Equal("terminal", loaded.BoardTheme);
            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void OldFile_LegacyBoolTrue_MigratesTo_Hud()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 2, "UseCinematicHudTheme": true }""");
            var loaded = AppSettings.Load(path);

            Assert.Equal("hud", loaded.BoardTheme);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void OldFile_LegacyBoolFalse_MigratesTo_Ops_NotTerminal()
    {
        // The critical case: an existing install's EXPLICIT "off" (ops) choice must survive the
        // bump — it must NOT silently become the new "terminal" default.
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 2, "UseCinematicHudTheme": false }""");
            var loaded = AppSettings.Load(path);

            Assert.Equal("ops", loaded.BoardTheme);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void MigratedFile_ReSaved_OmitsLegacyKey_AndStaysStableOnReload()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 2, "UseCinematicHudTheme": true }""");
            var loaded = AppSettings.Load(path);
            Assert.Equal("hud", loaded.BoardTheme);

            loaded.Save(path);
            string raw = File.ReadAllText(path);
            Assert.DoesNotContain("UseCinematicHudTheme", raw);
            Assert.Contains("\"BoardTheme\": \"hud\"", raw);

            // Reloading the already-migrated file is stable (no legacy key left to re-fold).
            var reloaded = AppSettings.Load(path);
            Assert.Equal("hud", reloaded.BoardTheme);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void ExplicitBoardTheme_OnDisk_RoundTrips_Unmigrated()
    {
        // A file already written by a NEW build (has BoardTheme, no legacy key) passes through untouched.
        var path = NewTempSettingsPath(out var dir);
        try
        {
            new AppSettings { BoardTheme = "ops" }.Save(path);
            var loaded = AppSettings.Load(path);
            Assert.Equal("ops", loaded.BoardTheme);
        }
        finally { CleanUp(dir); }
    }
}
