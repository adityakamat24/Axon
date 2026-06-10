using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the DPAPI-at-rest upgrade to <see cref="AppSettings"/>: secrets round-trip through
/// Save→Load as plaintext in memory, are never written in the clear, hand-edited plaintext is
/// still accepted, and non-secret fields are left untouched. Uses an explicit temp path so the
/// real %APPDATA%\Axon\settings.json is never touched.
/// </summary>
public sealed class SettingsDpapiTests
{
    private static string NewTempSettingsPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-settings-test-" + Guid.NewGuid().ToString("N"));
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
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void Save_Then_Load_RoundTripsSecretsAsPlaintextInMemory()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            const string anthropic = "sk-ant-secret-ABC123";
            const string eleven = "el-secret-XYZ789";
            const string assembly = "aai-secret-QWE456";

            var original = new AppSettings
            {
                AnthropicApiKey = anthropic,
                ElevenLabsApiKey = eleven,
                AssemblyAiApiKey = assembly,
            };
            original.Save(path);

            var loaded = AppSettings.Load(path);

            Assert.Equal(anthropic, loaded.AnthropicApiKey);
            Assert.Equal(eleven, loaded.ElevenLabsApiKey);
            Assert.Equal(assembly, loaded.AssemblyAiApiKey);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Save_DoesNotWriteSecretsInPlaintextOnDisk()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            const string anthropic = "sk-ant-secret-ABC123";
            const string eleven = "el-secret-XYZ789";
            const string assembly = "aai-secret-QWE456";

            new AppSettings
            {
                AnthropicApiKey = anthropic,
                ElevenLabsApiKey = eleven,
                AssemblyAiApiKey = assembly,
            }.Save(path);

            var raw = File.ReadAllText(path);

            // The plaintext secret values must be absent from the file...
            Assert.DoesNotContain(anthropic, raw);
            Assert.DoesNotContain(eleven, raw);
            Assert.DoesNotContain(assembly, raw);
            // ...and the encrypted markers present (one per non-empty secret field).
            Assert.Contains("dpapi:", raw);
            Assert.Equal(3, CountOccurrences(raw, "dpapi:"));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Load_AcceptsHandEditedPlaintextSecret()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            // Simulate a user who hand-edited the JSON and pasted a raw key (no dpapi: prefix).
            const string handEdited = "sk-ant-hand-edited-PLAINTEXT";
            var json = $$"""
                {
                  "AnthropicApiKey": "{{handEdited}}",
                  "ElevenLabsApiKey": "",
                  "AssemblyAiApiKey": ""
                }
                """;
            File.WriteAllText(path, json);

            var loaded = AppSettings.Load(path);

            Assert.Equal(handEdited, loaded.AnthropicApiKey);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Load_ReEncryptsPlaintextSecretOnNextSave()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            const string handEdited = "sk-ant-hand-edited-PLAINTEXT";
            File.WriteAllText(path, $$"""{ "AnthropicApiKey": "{{handEdited}}" }""");

            // Load (accepts plaintext) then Save (must encrypt it).
            var loaded = AppSettings.Load(path);
            loaded.Save(path);

            var raw = File.ReadAllText(path);
            Assert.DoesNotContain(handEdited, raw);
            Assert.Contains("dpapi:", raw);

            // And it still round-trips back to the original plaintext.
            Assert.Equal(handEdited, AppSettings.Load(path).AnthropicApiKey);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Save_Then_Load_RoundTripsSpotifyRefreshTokenAsPlaintextInMemory()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            const string refreshToken = "AQ-spotify-refresh-token-abc123XYZ";

            new AppSettings { SpotifyRefreshToken = refreshToken }.Save(path);

            var loaded = AppSettings.Load(path);

            Assert.Equal(refreshToken, loaded.SpotifyRefreshToken);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Save_StoresSpotifyRefreshTokenDpapiPrefixed_ButClientIdPlaintext()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            const string refreshToken = "AQ-spotify-refresh-token-abc123XYZ";
            const string clientId = "spotify-client-id-PUBLIC-0011";

            new AppSettings
            {
                SpotifyRefreshToken = refreshToken,
                SpotifyClientId = clientId,
            }.Save(path);

            var raw = File.ReadAllText(path);

            // The refresh token is a SECRET: never written in the clear, stored under a dpapi: marker.
            Assert.DoesNotContain(refreshToken, raw);
            // The client id is NOT a secret: it stays plaintext (outside the Protect/Unprotect path).
            Assert.Contains(clientId, raw);
            // Exactly one dpapi: marker here — the refresh token (the API-key fields are all empty).
            Assert.Equal(1, CountOccurrences(raw, "dpapi:"));

            // Both survive the round-trip with the token transparently decrypted back to plaintext.
            var loaded = AppSettings.Load(path);
            Assert.Equal(refreshToken, loaded.SpotifyRefreshToken);
            Assert.Equal(clientId, loaded.SpotifyClientId);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Save_LeavesNonSecretFieldsInPlaintext()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            var original = new AppSettings
            {
                AnthropicApiKey = "sk-ant-secret",
                ClaudeProxyUrl = "https://proxy.example/claude",
                ElevenLabsVoiceId = "voice-1234",
                ClaudeModel = "claude-sonnet-4-6",
                Language = "fr",
                RouterModel = "claude-haiku-4-5",
            };
            original.Save(path);

            var raw = File.ReadAllText(path);

            // Non-secret fields stay readable in the clear.
            Assert.Contains("https://proxy.example/claude", raw);
            Assert.Contains("voice-1234", raw);
            Assert.Contains("claude-sonnet-4-6", raw);
            Assert.Contains("\"Language\": \"fr\"", raw);
            Assert.Contains("claude-haiku-4-5", raw);

            // And they survive the round-trip unchanged.
            var loaded = AppSettings.Load(path);
            Assert.Equal("https://proxy.example/claude", loaded.ClaudeProxyUrl);
            Assert.Equal("voice-1234", loaded.ElevenLabsVoiceId);
            Assert.Equal("fr", loaded.Language);
            Assert.Equal("claude-haiku-4-5", loaded.RouterModel);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Defaults_MatchAxonSpec()
    {
        var s = new AppSettings();

        Assert.Equal("en", s.Language);
        Assert.Equal("claude-haiku-4-5", s.RouterModel);
        // Budget-first: hard-turn escalation lands on Sonnet; Opus is an explicit opt-in.
        Assert.Equal("claude-sonnet-4-6", s.ReasoningModel);
        Assert.Equal(5.00m, s.MaxSpendUsd);
        Assert.Equal("", s.AuditDbPath);
        Assert.False(s.EnableVerboseTranscriptLogging);
        Assert.Equal("claude-sonnet-4-6", s.ClaudeModel);
        // The self-extending skills subsystem is the signature differentiator: ON by default.
        Assert.True(s.EnableSkills);
    }

    [Fact]
    public void EnableSkills_RoundTrips_BothValues()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            // Default (true) survives a round-trip.
            new AppSettings().Save(path);
            Assert.True(AppSettings.Load(path).EnableSkills);

            // And an explicit OFF (the kill-switch) is persisted in the on-disk snapshot, not silently dropped.
            new AppSettings { EnableSkills = false }.Save(path);
            Assert.False(AppSettings.Load(path).EnableSkills);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void NewSettings_Defaults_SurviveRoundTrip()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            new AppSettings().Save(path);
            var loaded = AppSettings.Load(path);

            Assert.Equal("en", loaded.Language);
            Assert.Equal("claude-haiku-4-5", loaded.RouterModel);
            Assert.Equal("claude-sonnet-4-6", loaded.ReasoningModel);
            Assert.Equal(5.00m, loaded.MaxSpendUsd);
            Assert.Equal("", loaded.AuditDbPath);
            Assert.False(loaded.EnableVerboseTranscriptLogging);
            Assert.True(loaded.EnableSkills);
            // Empty secrets stay empty (no dpapi: noise for absent keys).
            Assert.Equal("", loaded.AnthropicApiKey);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    // ── New settings: KokoroMeasuredRtf + SttIdleUnloadMinutes (Task 1/2) ────────────────────────

    [Fact]
    public void KokoroMeasuredRtf_Default_IsZero()
    {
        var s = new AppSettings();
        Assert.Equal(0.0, s.KokoroMeasuredRtf);
    }

    [Fact]
    public void SttIdleUnloadMinutes_Default_Is20()
    {
        var s = new AppSettings();
        Assert.Equal(20, s.SttIdleUnloadMinutes);
    }

    [Fact]
    public void KokoroMeasuredRtf_RoundTrips()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            const double rtf = 1.57;
            new AppSettings { KokoroMeasuredRtf = rtf }.Save(path);
            var loaded = AppSettings.Load(path);
            Assert.Equal(rtf, loaded.KokoroMeasuredRtf, precision: 10);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void SttIdleUnloadMinutes_RoundTrips_BothExtremes()
    {
        var path = NewTempSettingsPath(out var dir);
        try
        {
            // 0 = disabled
            new AppSettings { SttIdleUnloadMinutes = 0 }.Save(path);
            Assert.Equal(0, AppSettings.Load(path).SttIdleUnloadMinutes);

            // custom value
            new AppSettings { SttIdleUnloadMinutes = 45 }.Save(path);
            Assert.Equal(45, AppSettings.Load(path).SttIdleUnloadMinutes);
        }
        finally { CleanUp(dir); }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}
