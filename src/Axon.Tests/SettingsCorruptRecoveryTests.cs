using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="AppSettings.LoadWithStatus(string)"/> (Batch 6 onboarding): a CORRUPT settings.json is
/// backed up + recovered to defaults (instead of silently wiped), a valid file round-trips its DPAPI secret
/// with no spurious backup, a missing file is treated as a first run (NOT corruption), and the legacy
/// <c>Load(path)</c> overload still returns defaults without throwing. Fully offline (temp dir + DPAPI CurrentUser).
/// </summary>
public sealed class SettingsCorruptRecoveryTests
{
    private static string NewTempDir(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-settings-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    private static void CleanUp(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Corrupt_File_IsBackedUp_AndDefaultsReturned()
    {
        string path = NewTempDir(out string dir);
        try
        {
            const string corrupt = "{ this is not valid json :: ";
            File.WriteAllText(path, corrupt);

            LoadResult result = AppSettings.LoadWithStatus(path);

            Assert.True(result.WasCorrupt);
            Assert.NotNull(result.BackupPath);
            Assert.True(File.Exists(result.BackupPath!), "the corrupt file should have been backed up");
            Assert.Equal(corrupt, File.ReadAllText(result.BackupPath!)); // backup preserves the original bytes
            Assert.False(File.Exists(path), "the corrupt file should have been moved out of the way");
            Assert.Equal("claude-haiku-4-5", result.Settings.RouterModel); // fresh defaults
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Valid_File_WithSecret_RoundTrips_NoBackup()
    {
        string path = NewTempDir(out string dir);
        try
        {
            new AppSettings { AnthropicApiKey = "sk-ant-secret-123", RouterModel = "claude-haiku-4-5" }.Save(path);

            LoadResult result = AppSettings.LoadWithStatus(path);

            Assert.False(result.WasCorrupt);
            Assert.Null(result.BackupPath);
            Assert.Equal("sk-ant-secret-123", result.Settings.AnthropicApiKey); // DPAPI round-trip intact
            // No spurious backup file was created next to the valid settings.
            Assert.Empty(Directory.GetFiles(dir, "settings.corrupt-*.json"));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void DpapiBlobThatFailsToDecrypt_IsNOTCorrupt_FilePreserved_NoReencrypt()
    {
        // A valid-JSON file whose secret is a dpapi: blob that fails to Unprotect (foreign Windows user / DPAPI
        // reset) must NOT be treated as corruption (no backup, file kept), the secret fails closed to "", and
        // NeedsReencrypt is FALSE — so the app never re-Saves and never wipes the recoverable ciphertext.
        string path = NewTempDir(out string dir);
        try
        {
            string garbageBlob = "dpapi:" + Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }); // valid base64, invalid ciphertext
            File.WriteAllText(path, $"{{ \"AnthropicApiKey\": \"{garbageBlob}\", \"RouterModel\": \"claude-haiku-4-5\" }}");

            LoadResult result = AppSettings.LoadWithStatus(path);

            Assert.False(result.WasCorrupt);
            Assert.Null(result.BackupPath);
            Assert.True(File.Exists(path), "a valid-JSON file with an undecryptable secret must NOT be backed up/removed");
            Assert.Equal("", result.Settings.AnthropicApiKey); // fail-closed
            Assert.False(result.NeedsReencrypt);               // a dpapi: blob is not plaintext → no re-save
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void PlaintextSecret_SetsNeedsReencrypt()
    {
        string path = NewTempDir(out string dir);
        try
        {
            // Hand-edited PLAINTEXT key (no dpapi: prefix) → loads as-is AND flags a re-encrypt.
            File.WriteAllText(path, "{ \"AnthropicApiKey\": \"sk-ant-plaintext\" }");
            LoadResult result = AppSettings.LoadWithStatus(path);
            Assert.False(result.WasCorrupt);
            Assert.Equal("sk-ant-plaintext", result.Settings.AnthropicApiKey);
            Assert.True(result.NeedsReencrypt);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Missing_File_IsFirstRun_NotCorrupt()
    {
        string path = NewTempDir(out string dir);
        try
        {
            // No file written.
            LoadResult result = AppSettings.LoadWithStatus(path);
            Assert.False(result.WasCorrupt);
            Assert.Null(result.BackupPath);
            Assert.Equal("claude-haiku-4-5", result.Settings.RouterModel);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void LegacyLoad_OnCorruptFile_ReturnsDefaults_NoThrow()
    {
        string path = NewTempDir(out string dir);
        try
        {
            File.WriteAllText(path, "}{ broken");
            AppSettings settings = AppSettings.Load(path); // the 11-callers overload — must not throw
            Assert.Equal("claude-haiku-4-5", settings.RouterModel);
        }
        finally { CleanUp(dir); }
    }
}
