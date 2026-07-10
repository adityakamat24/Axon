using Axon.Mcp;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W11 §12 credential-encryption upgrade to <see cref="McpConfig"/>: secret-looking Env/Headers
/// VALUES (key name matching token|secret|key|authorization|password, case-insensitive) and
/// <see cref="McpServerEntry.OAuthClientSecret"/> are DPAPI-sealed at rest by <see cref="McpConfig.ToJson"/>
/// and transparently unsealed by <see cref="McpConfig.Parse"/> — mirroring <c>AppSettings</c>' DpapiPrefix +
/// Protect/Unprotect pattern (every in-memory <see cref="McpServerEntry"/> always carries plaintext values). A
/// hand-edited plaintext value round-trips as-is and is re-sealed on the next save; non-secret keys are never
/// touched.
/// </summary>
public sealed class McpConfigDpapiTests
{
    // ── Env/Headers: secret-looking keys are sealed on disk, transparent in memory ─────────────────

    [Fact]
    public void Save_SealsSecretLookingEnvValue_OnDisk()
    {
        var entry = new McpServerEntry(
            Name: "s", ServerType: McpServerType.Stdio, Command: "npx",
            Args: Array.Empty<string>(),
            Env: new Dictionary<string, string> { ["GITHUB_TOKEN"] = "ghp_supersecret123" },
            Url: null, Headers: new Dictionary<string, string>(), Enabled: true);

        string json = McpConfig.FromEntries(new[] { entry }).ToJson();

        Assert.DoesNotContain("ghp_supersecret123", json, StringComparison.Ordinal);
        Assert.Contains("dpapi:", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_Then_Parse_RoundTripsSecretEnvValue_AsPlaintextInMemory()
    {
        var entry = new McpServerEntry(
            Name: "s", ServerType: McpServerType.Stdio, Command: "npx",
            Args: Array.Empty<string>(),
            Env: new Dictionary<string, string> { ["API_KEY"] = "sk-live-abc123" },
            Url: null, Headers: new Dictionary<string, string>(), Enabled: true);

        string json = McpConfig.FromEntries(new[] { entry }).ToJson();
        var parsed = McpConfig.Parse(json).Servers.Single();

        Assert.Equal("sk-live-abc123", parsed.Env["API_KEY"]);
    }

    [Fact]
    public void Save_SealsAuthorizationHeader_AndRoundTrips()
    {
        var entry = new McpServerEntry(
            Name: "remote", ServerType: McpServerType.Http, Command: null, Args: Array.Empty<string>(),
            Env: new Dictionary<string, string>(),
            Url: new Uri("https://example.com/mcp"),
            Headers: new Dictionary<string, string> { ["Authorization"] = "Bearer super-secret-token" },
            Enabled: true);

        string json = McpConfig.FromEntries(new[] { entry }).ToJson();
        Assert.DoesNotContain("super-secret-token", json, StringComparison.Ordinal);

        var parsed = McpConfig.Parse(json).Servers.Single();
        Assert.Equal("Bearer super-secret-token", parsed.Headers["Authorization"]);
    }

    [Fact]
    public void Save_NonSecretKeys_AreNeverSealed_StayPlaintextOnDisk()
    {
        var entry = new McpServerEntry(
            Name: "s", ServerType: McpServerType.Stdio, Command: "npx",
            Args: Array.Empty<string>(),
            Env: new Dictionary<string, string> { ["NODE_ENV"] = "production", ["REGION"] = "us-east-1" },
            Url: null, Headers: new Dictionary<string, string>(), Enabled: true);

        string json = McpConfig.FromEntries(new[] { entry }).ToJson();

        // Neither key name matches a secret marker, so both values stay human-readable on disk.
        Assert.Contains("production", json, StringComparison.Ordinal);
        Assert.Contains("us-east-1", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_OAuthClientSecret_IsSealed_AndRoundTrips()
    {
        var entry = new McpServerEntry(
            Name: "asana", ServerType: McpServerType.Http, Command: null, Args: Array.Empty<string>(),
            Env: new Dictionary<string, string>(),
            Url: new Uri("https://example.com/mcp"),
            Headers: new Dictionary<string, string>(), Enabled: true,
            AuthKind: McpServerAuthKind.OAuthClientId,
            OAuthClientId: "public-client-id",
            OAuthClientSecret: "very-secret-oauth-value");

        string json = McpConfig.FromEntries(new[] { entry }).ToJson();
        Assert.DoesNotContain("very-secret-oauth-value", json, StringComparison.Ordinal);
        // The non-secret client id is left readable (not a secret field).
        Assert.Contains("public-client-id", json, StringComparison.Ordinal);

        var parsed = McpConfig.Parse(json).Servers.Single();
        Assert.Equal("very-secret-oauth-value", parsed.OAuthClientSecret);
        Assert.Equal("public-client-id", parsed.OAuthClientId);
    }

    // ── Hand-edit: plaintext value accepted as-is, re-sealed on next save ──────────────────────────

    [Fact]
    public void Parse_AcceptsHandEditedPlaintextSecret_AndReSaveSealsIt()
    {
        // Simulates a user pasting a raw server snippet with a plaintext token straight into mcp.json.
        const string raw = """
        {"mcpServers": {"gh": {"command": "npx", "args": ["-y","server"],
          "env": {"GITHUB_TOKEN": "ghp_handEditedPlaintext"}}}}
        """;
        var cfg = McpConfig.Parse(raw);
        var entry = cfg.Servers.Single();
        Assert.Equal("ghp_handEditedPlaintext", entry.Env["GITHUB_TOKEN"]); // accepted as-is, no crash

        string resealed = cfg.ToJson();
        Assert.DoesNotContain("ghp_handEditedPlaintext", resealed, StringComparison.Ordinal);
        Assert.Contains("dpapi:", resealed, StringComparison.Ordinal);

        // And it still round-trips correctly after being sealed.
        var reparsed = McpConfig.Parse(resealed).Servers.Single();
        Assert.Equal("ghp_handEditedPlaintext", reparsed.Env["GITHUB_TOKEN"]);
    }

    [Fact]
    public void Parse_CorruptDpapiValue_FailsClosed_ToEmptyString_NeverThrows()
    {
        // A "dpapi:"-prefixed value that is not valid base64/ciphertext (e.g. edited by hand, or sealed under
        // a different Windows user) must fail closed to "" rather than throwing out of Parse.
        const string raw = """
        {"mcpServers": {"s": {"command": "npx", "env": {"API_KEY": "dpapi:not-valid-base64!!"}}}}
        """;
        var entry = McpConfig.Parse(raw).Servers.Single();
        Assert.Equal("", entry.Env["API_KEY"]);
    }

    [Fact]
    public void RoundTrip_StdioServer_NonSecretEnvKey_StillRoundTrips()
    {
        // Regression guard: existing plain env round-trip (McpTests.RoundTrip_StdioServer's "KEY"/"VAL") must
        // still work byte-for-byte in VALUE even though "KEY" itself matches the secret-key substring rule
        // (case-insensitive "key") and therefore now gets sealed+unsealed rather than passed through raw.
        var cfg = McpConfig.Parse("""{"mcpServers": {"myserver": {"command": "npx", "env": {"KEY": "VAL"}}}}""");
        var roundTripped = McpConfig.Parse(cfg.ToJson());
        Assert.Equal("VAL", roundTripped.Servers[0].Env["KEY"]);
    }
}
