using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="AppSettings.SchemaVersion"/>: stamped on every <see cref="AppSettings.Save()"/>, checked
/// (and migrated forward) in <see cref="AppSettings.LoadWithStatus()"/>. Uses an explicit temp path so the
/// real %APPDATA%\Axon\settings.json is never touched.
/// </summary>
public sealed class AppSettingsSchemaVersionTests
{
    private static string NewTempSettingsPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-schema-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    private static void CleanUp(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    [Fact]
    public void Save_StampsCurrentSchemaVersion_OnDisk()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            new AppSettings().Save(path);

            var raw = File.ReadAllText(path);
            Assert.Contains($"\"SchemaVersion\": {AppSettings.CurrentSchemaVersion}", raw);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Save_Then_Load_RoundTripsSchemaVersion()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            new AppSettings().Save(path);
            var loaded = AppSettings.Load(path);

            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Load_OfFileMissingSchemaVersion_MigratesForwardToCurrent()
    {
        // Simulates a settings.json written before SchemaVersion existed: the property is simply absent.
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "UserName": "Aditya" }""");

            var loaded = AppSettings.Load(path);

            // RED before the migration check existed: SchemaVersion would stay 0 (never bumped).
            // GREEN with the fix: LoadWithStatus detects the older (missing -> 0) version and upgrades it.
            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            // The migration hook must not disturb unrelated fields.
            Assert.Equal("Aditya", loaded.UserName);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Load_OfFileWithExplicitOldSchemaVersion_MigratesForwardToCurrent()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            File.WriteAllText(path, """{ "SchemaVersion": 0, "UserCity": "Mumbai" }""");

            var loaded = AppSettings.Load(path);

            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal("Mumbai", loaded.UserCity);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void NewSettings_DefaultsSchemaVersionToZero_UntilSaved()
    {
        // A fresh in-memory AppSettings() has NOT yet been through Save/Load, so it must default to 0
        // (not CurrentSchemaVersion) — otherwise a legacy on-disk file missing the field would be
        // indistinguishable from an up-to-date one and migration would never fire.
        var s = new AppSettings();
        Assert.Equal(0, s.SchemaVersion);
    }

    [Fact]
    public void Load_OfAlreadyCurrentFile_DoesNotReMigrate()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            new AppSettings { UserName = "Test" }.Save(path);

            // Loading twice must be stable: still current, unrelated fields untouched.
            var first = AppSettings.Load(path);
            var second = AppSettings.Load(path);

            Assert.Equal(AppSettings.CurrentSchemaVersion, first.SchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, second.SchemaVersion);
            Assert.Equal("Test", second.UserName);
        }
        finally { CleanUp(dir); }
    }
}
