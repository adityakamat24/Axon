using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W11 §12 extension of AppSettings' DPAPI-at-rest protection to
/// <see cref="AppSettings.RemoteRtcTurnServers"/> (a JSON array that can carry a TURN server "credential" —
/// effectively a password — inline). Mirrors <c>SettingsDpapiTests</c>' coverage of the other four secret
/// fields exactly (round-trips as plaintext in memory, never written in the clear, hand-edited plaintext is
/// re-encrypted on next save) without touching that pre-existing shared test file. Uses an explicit temp path
/// so the real %APPDATA%\Axon\settings.json is never touched.
/// </summary>
public sealed class SettingsRemoteRtcTurnServersDpapiTests
{
    private static string NewTempSettingsPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-rtcturn-dpapi-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    private static void CleanUp(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort temp cleanup */ }
    }

    private const string TurnJson =
        """[{"urls":"turn:relay.example.com:3478","username":"axon","credential":"s3cr3t-turn-pass"}]""";

    [Fact]
    public void Save_Then_Load_RoundTripsRemoteRtcTurnServers_AsPlaintextInMemory()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            var original = new AppSettings { RemoteRtcTurnServers = TurnJson };
            original.Save(path);

            var loaded = AppSettings.Load(path);

            Assert.Equal(TurnJson, loaded.RemoteRtcTurnServers);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Save_DoesNotWriteRemoteRtcTurnServers_InPlaintextOnDisk()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            var original = new AppSettings { RemoteRtcTurnServers = TurnJson };
            original.Save(path);

            string raw = File.ReadAllText(path);
            Assert.DoesNotContain("s3cr3t-turn-pass", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("relay.example.com", raw, StringComparison.Ordinal);
            Assert.Contains("dpapi:", raw, StringComparison.Ordinal);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void Load_AcceptsHandEditedPlaintext_AndReSave_EncryptsIt()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            // Simulate a hand-edited settings.json: RemoteRtcTurnServers written as raw plaintext JSON.
            File.WriteAllText(path,
                $$"""{"RemoteRtcTurnServers":"{{TurnJson.Replace("\"", "\\\"")}}"}""");

            LoadResult result = AppSettings.LoadWithStatus(path);
            Assert.Equal(TurnJson, result.Settings.RemoteRtcTurnServers);
            Assert.True(result.NeedsReencrypt, "a hand-edited plaintext TURN config must be flagged for re-encryption");

            result.Settings.Save(path);
            string raw = File.ReadAllText(path);
            Assert.DoesNotContain("s3cr3t-turn-pass", raw, StringComparison.Ordinal);
            Assert.Contains("dpapi:", raw, StringComparison.Ordinal);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void EmptyRemoteRtcTurnServers_RoundTrips_AsEmpty()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            var original = new AppSettings(); // RemoteRtcTurnServers defaults to ""
            original.Save(path);

            var loaded = AppSettings.Load(path);
            Assert.Equal("", loaded.RemoteRtcTurnServers);
        }
        finally { CleanUp(dir); }
    }
}
