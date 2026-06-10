using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Axon.Mcp;
using ModelContextProtocol.Authentication;
using Xunit;

// ── MCP EXPERIENCE offline tests (Phase 3.5 OAuth + curated catalog + registry search) ──
// Everything here is offline: pure URL/state/code helpers with fakes, a DPAPI roundtrip on a temp dir,
// catalog well-formedness over the static list, and registry parsing over a FIXTURE (no live network).

namespace Axon.Tests;

// ─────────────────────────────────────────────────────────────────────────────
// 1. Curated catalog well-formedness
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpCatalogTests
{
    [Fact]
    public void Catalog_IsNonEmpty_AndSpansEnoughVariety()
    {
        // 27 entries minus Google's 2 broken hosted servers plus the community google-workspace = 26.
        // Range allows for future additions without breaking this test.
        Assert.InRange(McpCatalog.Entries.Count, 25, 50);
    }

    [Fact]
    public void Catalog_NamesAreUnique_AndValidServerNames()
    {
        var names = McpCatalog.Entries.Select(e => e.Name).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());

        foreach (var e in McpCatalog.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Name));
            Assert.True(e.Name.Length <= 64);
            // Each name must survive the strict config validator (it becomes part of tool ids).
            Assert.All(e.Name, c => Assert.True(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'));
        }
    }

    [Fact]
    public void Catalog_EveryEntry_HasBlurbTitleDocsAndProvenance()
    {
        foreach (var e in McpCatalog.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Title), $"{e.Name} title");
            Assert.False(string.IsNullOrWhiteSpace(e.Blurb), $"{e.Name} blurb");
            Assert.False(string.IsNullOrWhiteSpace(e.Provenance), $"{e.Name} provenance");
            Assert.True(Uri.TryCreate(e.DocsUrl, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps,
                $"{e.Name} docs url must be absolute https: {e.DocsUrl}");
        }
    }

    [Fact]
    public void Catalog_TransportComboIsValid_ExactlyRemoteOrStdio()
    {
        foreach (var e in McpCatalog.Entries)
        {
            // IsRemote covers: static Url, ApiKeyUrlTemplate (key-in-URL), and UrlTemplate (user-supplied base URL).
            bool remote = e.IsRemote;
            bool stdio = !string.IsNullOrWhiteSpace(e.Command);
            Assert.True(remote ^ stdio, $"{e.Name} must be EITHER remote OR stdio (Command), not both/neither");

            if (remote)
            {
                // Static Url must be absolute https (user-supplied UrlTemplate URLs and ApiKeyUrlTemplate are validated at add-time).
                if (!string.IsNullOrWhiteSpace(e.Url))
                    Assert.True(Uri.TryCreate(e.Url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps,
                        $"{e.Name} static url must be absolute https: {e.Url}");
                // ApiKeyUrlTemplate must start with https.
                if (!string.IsNullOrWhiteSpace(e.ApiKeyUrlTemplate))
                    Assert.StartsWith("https://", e.ApiKeyUrlTemplate, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.NotEmpty(e.Args);   // every stdio entry passes args (npx -y <pkg>)
            }
        }
    }

    [Fact]
    public void Catalog_ApiKeyEntries_DeclareFieldOrEnvVarAndLabel()
    {
        foreach (var e in McpCatalog.Entries.Where(e => e.AuthKind == McpAuthKind.ApiKey))
        {
            // Each ApiKey entry must declare WHERE the key goes: a header field, an env var, or a key-in-URL template.
            bool hasDestination = !string.IsNullOrWhiteSpace(e.ApiKeyField)
                || !string.IsNullOrWhiteSpace(e.ApiKeyEnvVar)
                || !string.IsNullOrWhiteSpace(e.ApiKeyUrlTemplate);
            Assert.True(hasDestination, $"{e.Name}: ApiKey entry must set ApiKeyField, ApiKeyEnvVar, or ApiKeyUrlTemplate");
            Assert.False(string.IsNullOrWhiteSpace(e.ApiKeyLabel), $"{e.Name} ApiKeyLabel");
        }
    }

    [Fact]
    public void Catalog_OAuthClientIdEntries_HaveAnHonestAuthNote()
    {
        foreach (var e in McpCatalog.Entries.Where(e => e.AuthKind == McpAuthKind.OAuthClientId))
            Assert.False(string.IsNullOrWhiteSpace(e.AuthNote), $"{e.Name} must explain the bring-your-own-credentials step");
    }

    [Fact]
    public void Catalog_HasAtLeastTwoKeylessLocalUtilities()
    {
        int keyless = McpCatalog.Entries.Count(e => e.AuthKind == McpAuthKind.None && !e.IsRemote);
        Assert.True(keyless >= 2, "need at least two no-auth local utilities for a 30-second first try");
    }

    [Theory]
    [InlineData("everything")]
    [InlineData("github")]
    [InlineData("notion")]
    [InlineData("google-workspace")]
    public void Catalog_ContainsExpectedSignatureEntries(string name)
    {
        Assert.NotNull(McpCatalog.FindByName(name));
    }

    [Fact]
    public void ToServerEntry_NoAuthStdio_BuildsValidStdioEntry()
    {
        var e = McpCatalog.FindByName("everything")!;
        var entry = McpCatalog.ToServerEntry(e);
        Assert.Equal(McpServerType.Stdio, entry.ServerType);
        Assert.Equal("npx", entry.Command);
        Assert.Contains("@modelcontextprotocol/server-everything", entry.Args);
        Assert.Equal(McpServerAuthKind.None, entry.AuthKind);
    }

    [Fact]
    public void ToServerEntry_OAuthRemote_CarriesAuthKind()
    {
        // notion, not github: GitHub's authorization server has no dynamic client registration, so its
        // catalog entry is ApiKey (PAT) — live-verified 2026-06-09. Notion is the canonical OAuth entry.
        var e = McpCatalog.FindByName("notion")!;
        var entry = McpCatalog.ToServerEntry(e);
        Assert.Equal(McpServerType.Http, entry.ServerType);
        Assert.Equal(McpServerAuthKind.OAuth, entry.AuthKind);
        Assert.NotNull(entry.Url);
    }

    [Fact]
    public void Catalog_GitHub_IsApiKeyNotOAuth_BecauseNoDcr()
    {
        // Regression guard: an OAuth GitHub entry can never connect from a third-party host
        // ("Authorization server does not support dynamic client registration").
        var e = McpCatalog.FindByName("github")!;
        Assert.Equal(McpAuthKind.ApiKey, e.AuthKind);
    }

    [Fact]
    public void ToServerEntry_ApiKeyRemote_TemplatesIntoHeader()
    {
        var e = McpCatalog.FindByName("stripe")!;
        var entry = McpCatalog.ToServerEntry(e, apiKey: "rk_test_123");
        Assert.Equal("Bearer rk_test_123", entry.Headers["Authorization"]);
        Assert.Equal(McpServerAuthKind.None, entry.AuthKind);   // API-key servers don't use the SDK OAuth path
    }

    [Fact]
    public void ToServerEntry_ApiKeyMissing_Throws()
    {
        var e = McpCatalog.FindByName("stripe")!;
        Assert.Throws<McpConfigException>(() => McpCatalog.ToServerEntry(e, apiKey: null));
    }

    [Fact]
    public void ToServerEntry_OAuthClientId_RequiresClientId_AndPersistsIt()
    {
        var e = McpCatalog.FindByName("asana")!;
        Assert.Throws<McpConfigException>(() => McpCatalog.ToServerEntry(e, oauthClientId: null));

        var entry = McpCatalog.ToServerEntry(e, oauthClientId: "my-client", oauthClientSecret: "my-secret");
        Assert.Equal(McpServerAuthKind.OAuthClientId, entry.AuthKind);
        Assert.Equal("my-client", entry.OAuthClientId);
        Assert.Equal("my-secret", entry.OAuthClientSecret);
    }

    [Fact]
    public void CatalogEntry_RoundTripsThroughConfigSerialization()
    {
        // A catalog OAuthClientId entry → server entry → mcp.json text → parse must preserve the axonAuth block.
        var e = McpCatalog.FindByName("asana")!;
        var entry = McpCatalog.ToServerEntry(e, oauthClientId: "cid", oauthClientSecret: "csec");
        string json = McpConfig.FromEntries(new[] { entry }).ToJson();
        var parsed = McpConfig.Parse(json).Servers.Single();
        Assert.Equal(McpServerAuthKind.OAuthClientId, parsed.AuthKind);
        Assert.Equal("cid", parsed.OAuthClientId);
        Assert.Equal("csec", parsed.OAuthClientSecret);
    }

    // ── HOST FEATURE A: ApiKeyEnvVar — key lands in Env map, not a header ──────

    [Fact]
    public void ToServerEntry_ApiKeyEnvVar_LandsInEnv_NotHeaders()
    {
        var e = McpCatalog.FindByName("resend")!;
        Assert.NotNull(e);
        Assert.Equal("RESEND_API_KEY", e.ApiKeyEnvVar);
        var entry = McpCatalog.ToServerEntry(e, apiKey: "re_test_abc123");
        Assert.Equal(McpServerType.Stdio, entry.ServerType);
        Assert.Equal("re_test_abc123", entry.Env["RESEND_API_KEY"]);
        Assert.Empty(entry.Headers);
    }

    [Fact]
    public void ToServerEntry_ApiKeyEnvVar_BraveSearch_LandsInEnv()
    {
        var e = McpCatalog.FindByName("brave-search")!;
        Assert.NotNull(e);
        var entry = McpCatalog.ToServerEntry(e, apiKey: "BSA-testkey");
        Assert.Equal("BSA-testkey", entry.Env["BRAVE_API_KEY"]);
        Assert.Empty(entry.Headers);
    }

    [Fact]
    public void ToServerEntry_ApiKeyEnvVar_ElevenLabs_LandsInEnv()
    {
        var e = McpCatalog.FindByName("elevenlabs")!;
        Assert.NotNull(e);
        var entry = McpCatalog.ToServerEntry(e, apiKey: "sk_elevenlabs_test");
        Assert.Equal("sk_elevenlabs_test", entry.Env["ELEVENLABS_API_KEY"]);
        Assert.Equal("uvx", entry.Command);
    }

    [Fact]
    public void ToServerEntry_ApiKeyEnvVar_RoundTripsViaConfig()
    {
        // Env-var key must survive the mcp.json round-trip.
        var e = McpCatalog.FindByName("exa")!;
        Assert.NotNull(e);
        var serverEntry = McpCatalog.ToServerEntry(e, apiKey: "exa-test-key");
        string json = McpConfig.FromEntries(new[] { serverEntry }).ToJson();
        var parsed = McpConfig.Parse(json).Servers.Single();
        Assert.Equal("exa-test-key", parsed.Env["EXA_API_KEY"]);
    }

    // ── HOST FEATURE B: UrlPrompt + UrlTemplate ──────────────────────────────────

    [Fact]
    public void ToServerEntry_UrlTemplate_SubstitutesHost()
    {
        var e = McpCatalog.FindByName("home-assistant")!;
        Assert.NotNull(e);
        Assert.NotNull(e.UrlPrompt);
        Assert.NotNull(e.UrlTemplate);
        var entry = McpCatalog.ToServerEntry(e, apiKey: "my-ha-token",
            userBaseUrl: "http://homeassistant.local:8123");
        Assert.Equal(McpServerType.Http, entry.ServerType);
        Assert.Equal("http://homeassistant.local:8123/api/mcp/", entry.Url!.AbsoluteUri);
        Assert.Equal("Bearer my-ha-token", entry.Headers["Authorization"]);
    }

    [Fact]
    public void ToServerEntry_UrlTemplate_TrailingSlashStripped()
    {
        var e = McpCatalog.FindByName("home-assistant")!;
        // URL with trailing slash must produce the same result.
        var entry = McpCatalog.ToServerEntry(e, apiKey: "tok",
            userBaseUrl: "http://homeassistant.local:8123/");
        Assert.Equal("http://homeassistant.local:8123/api/mcp/", entry.Url!.AbsoluteUri);
    }

    [Fact]
    public void ToServerEntry_UrlTemplate_MissingBaseUrl_Throws()
    {
        var e = McpCatalog.FindByName("home-assistant")!;
        Assert.Throws<McpConfigException>(() =>
            McpCatalog.ToServerEntry(e, apiKey: "tok", userBaseUrl: null));
    }

    [Fact]
    public void ToServerEntry_UrlTemplate_InvalidBaseUrl_Throws()
    {
        var e = McpCatalog.FindByName("home-assistant")!;
        Assert.Throws<McpConfigException>(() =>
            McpCatalog.ToServerEntry(e, apiKey: "tok", userBaseUrl: "not-a-url"));
    }

    [Fact]
    public void ToServerEntry_UrlTemplate_RoundTripsViaConfig()
    {
        var e = McpCatalog.FindByName("home-assistant")!;
        var serverEntry = McpCatalog.ToServerEntry(e, apiKey: "long-lived-token",
            userBaseUrl: "http://192.168.1.50:8123");
        string json = McpConfig.FromEntries(new[] { serverEntry }).ToJson();
        var parsed = McpConfig.Parse(json).Servers.Single();
        Assert.Equal("http://192.168.1.50:8123/api/mcp/", parsed.Url!.AbsoluteUri);
        Assert.Equal("Bearer long-lived-token", parsed.Headers["Authorization"]);
    }

    // ── ApiKeyUrlTemplate (key-in-URL, e.g. Tavily) ───────────────────────────────

    [Fact]
    public void ToServerEntry_Tavily_KeyInUrl()
    {
        var e = McpCatalog.FindByName("tavily")!;
        Assert.NotNull(e);
        Assert.NotNull(e.ApiKeyUrlTemplate);
        var entry = McpCatalog.ToServerEntry(e, apiKey: "tvly-testkey");
        Assert.Equal(McpServerType.Http, entry.ServerType);
        Assert.Contains("tvly-testkey", entry.Url!.AbsoluteUri);
        Assert.Contains("tavilyApiKey", entry.Url.AbsoluteUri);
        Assert.Empty(entry.Headers);
    }

    [Fact]
    public void ToServerEntry_Tavily_MissingKey_Throws()
    {
        var e = McpCatalog.FindByName("tavily")!;
        Assert.Throws<McpConfigException>(() => McpCatalog.ToServerEntry(e, apiKey: null));
    }

    // ── HOST FEATURE C: uvx runtime probe for uvx-based entries ─────────────────

    [Fact]
    public void Catalog_ExcelEntry_UsesUvx()
    {
        var e = McpCatalog.FindByName("excel")!;
        Assert.NotNull(e);
        Assert.Equal("uvx", e.Command);
        Assert.Equal(new[] { "excel-mcp-server", "stdio" }, e.Args);
        Assert.Equal(McpAuthKind.None, e.AuthKind);
    }

    [Fact]
    public void Catalog_ElevenLabsEntry_UsesUvx()
    {
        var e = McpCatalog.FindByName("elevenlabs")!;
        Assert.Equal("uvx", e.Command);
    }

    // ── Playwright regression guard: --isolated present, --no-sandbox absent ─────

    [Fact]
    public void Playwright_Args_ContainIsolated_NotNoSandbox()
    {
        var e = McpCatalog.FindByName("playwright")!;
        Assert.NotNull(e);
        Assert.Contains("--isolated", e.Args);
        Assert.DoesNotContain("--no-sandbox", e.Args);
        Assert.Equal("npx", e.Command);
        Assert.Contains("@playwright/mcp@latest", e.Args);
    }

    // ── New entry presence and field completeness ─────────────────────────────────

    [Theory]
    [InlineData("playwright")]
    [InlineData("excel")]
    [InlineData("resend")]
    [InlineData("home-assistant")]
    [InlineData("tavily")]
    [InlineData("elevenlabs")]
    [InlineData("context7")]
    [InlineData("brave-search")]
    [InlineData("exa")]
    [InlineData("neon")]
    [InlineData("google-maps")]
    [InlineData("replicate")]
    public void Catalog_ContainsAllNewEntries(string name)
    {
        Assert.NotNull(McpCatalog.FindByName(name));
    }

    [Fact]
    public void Catalog_Neon_IsOAuth_WithCorrectUrl()
    {
        var e = McpCatalog.FindByName("neon")!;
        Assert.Equal(McpAuthKind.OAuth, e.AuthKind);
        Assert.Equal("https://mcp.neon.tech/mcp", e.Url);
    }

    [Fact]
    public void Catalog_GoogleMaps_IsEnvVarApiKey_WithStdioFlag()
    {
        var e = McpCatalog.FindByName("google-maps")!;
        Assert.Equal("GOOGLE_MAPS_API_KEY", e.ApiKeyEnvVar);
        Assert.Equal("npx", e.Command);
        Assert.Contains("--stdio", e.Args);
    }

    [Fact]
    public void ToServerEntry_GoogleMaps_KeyInEnv()
    {
        var e = McpCatalog.FindByName("google-maps")!;
        var entry = McpCatalog.ToServerEntry(e, apiKey: "AIza-test");
        Assert.Equal("AIza-test", entry.Env["GOOGLE_MAPS_API_KEY"]);
        Assert.Empty(entry.Headers);
    }

    [Fact]
    public void ToServerEntry_Replicate_KeyInEnv()
    {
        var e = McpCatalog.FindByName("replicate")!;
        var entry = McpCatalog.ToServerEntry(e, apiKey: "r8_testtoken");
        Assert.Equal("r8_testtoken", entry.Env["REPLICATE_API_TOKEN"]);
        Assert.Equal("npx", entry.Command);
    }

    [Fact]
    public void Catalog_Context7_IsKeyless_Stdio()
    {
        var e = McpCatalog.FindByName("context7")!;
        Assert.Equal(McpAuthKind.None, e.AuthKind);
        Assert.Equal("npx", e.Command);
        Assert.Contains("@upstash/context7-mcp", e.Args);
    }

    // ── Google: the community Workspace server REPLACES Google's broken hosted servers ─────────────
    // GROUND TRUTH (live-probed GET, 2026-06-09): Google's hosted gmail/calendar /mcp/v1 endpoints declare a
    // ROOT "/mcp" resource in their RFC 9728 metadata, so ModelContextProtocol.Core 1.4.0's strict resource
    // check rejects every connection (an ecosystem bug, unfixable from our side). Those two entries (and their
    // URL-guard tests) were removed; the reliable Google path is the community Workspace server below.

    [Fact]
    public void Catalog_HasGoogleWorkspace_AndNotTheBrokenHostedEntries()
    {
        Assert.NotNull(McpCatalog.FindByName("google-workspace"));
        Assert.Null(McpCatalog.FindByName("google-gmail"));
        Assert.Null(McpCatalog.FindByName("google-calendar"));
    }

    [Fact]
    public void Catalog_GoogleWorkspace_IsPinnedUvxStdio_WithClientIdSecretEnvVars_AndStaticInsecureTransport()
    {
        var e = McpCatalog.FindByName("google-workspace")!;
        // Stdio via uvx, version PINNED (an abandoned same-name package exists), core tool tier.
        Assert.Equal("uvx", e.Command);
        Assert.Contains("workspace-mcp==1.21.1", e.Args);
        Assert.Contains("--tool-tier", e.Args);
        Assert.Contains("core", e.Args);
        // The server runs its OWN browser OAuth in the child process — Axon must NOT wire the SDK OAuth path.
        Assert.Equal(McpAuthKind.None, e.AuthKind);
        // Client id + secret land in named env vars; OAUTHLIB_INSECURE_TRANSPORT is a static (always-on) env var.
        Assert.Equal("GOOGLE_OAUTH_CLIENT_ID", e.OAuthClientIdEnvVar);
        Assert.Equal("GOOGLE_OAUTH_CLIENT_SECRET", e.OAuthClientSecretEnvVar);
        Assert.Equal("1", e.StaticEnv["OAUTHLIB_INSECURE_TRANSPORT"]);
    }

    [Fact]
    public void ToServerEntry_GoogleWorkspace_PutsClientIdSecretAndStaticEnvInEnv()
    {
        var e = McpCatalog.FindByName("google-workspace")!;
        var entry = McpCatalog.ToServerEntry(e, oauthClientId: "cid.apps.googleusercontent.com", oauthClientSecret: "GOCSPX-secret");

        Assert.Equal(McpServerType.Stdio, entry.ServerType);
        Assert.Equal("uvx", entry.Command);
        // Both supplied credentials land in their named env vars.
        Assert.Equal("cid.apps.googleusercontent.com", entry.Env["GOOGLE_OAUTH_CLIENT_ID"]);
        Assert.Equal("GOCSPX-secret", entry.Env["GOOGLE_OAUTH_CLIENT_SECRET"]);
        // Static env var is always merged in.
        Assert.Equal("1", entry.Env["OAUTHLIB_INSECURE_TRANSPORT"]);
        // AuthKind None ⇒ no SDK OAuth wiring; creds travel via Env, not the axonAuth block.
        Assert.Equal(McpServerAuthKind.None, entry.AuthKind);
        Assert.Null(entry.OAuthClientId);
        Assert.Null(entry.OAuthClientSecret);
        Assert.Empty(entry.Headers);
    }

    [Fact]
    public void ToServerEntry_GoogleWorkspace_MissingClientIdOrSecret_Throws()
    {
        var e = McpCatalog.FindByName("google-workspace")!;
        // Client ID required.
        Assert.Throws<McpConfigException>(() => McpCatalog.ToServerEntry(e, oauthClientId: null, oauthClientSecret: "s"));
        // Client secret required when the secret env var is declared.
        Assert.Throws<McpConfigException>(() => McpCatalog.ToServerEntry(e, oauthClientId: "cid", oauthClientSecret: null));
    }

    [Fact]
    public void ToServerEntry_GoogleWorkspace_RoundTripsCredentialsAndStaticEnv()
    {
        var e = McpCatalog.FindByName("google-workspace")!;
        var serverEntry = McpCatalog.ToServerEntry(e, oauthClientId: "cid", oauthClientSecret: "csec");
        string json = McpConfig.FromEntries(new[] { serverEntry }).ToJson();
        var parsed = McpConfig.Parse(json).Servers.Single();
        Assert.Equal("cid", parsed.Env["GOOGLE_OAUTH_CLIENT_ID"]);
        Assert.Equal("csec", parsed.Env["GOOGLE_OAUTH_CLIENT_SECRET"]);
        Assert.Equal("1", parsed.Env["OAUTHLIB_INSECURE_TRANSPORT"]);
        Assert.Equal(McpServerAuthKind.None, parsed.AuthKind);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. OAuth loopback: pure URL / state / code handling (no live OAuth)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpOAuthLoopbackTests
{
    [Fact]
    public void FreeLoopbackRedirect_IsLoopbackHttp_WithCallbackPath()
    {
        var uri = McpOAuthLoopback.FreeLoopbackRedirect();
        Assert.Equal("127.0.0.1", uri.Host);
        Assert.Equal(Uri.UriSchemeHttp, uri.Scheme);
        Assert.Equal(McpOAuthLoopback.CallbackPath, uri.AbsolutePath);
        Assert.InRange(uri.Port, 1, 65535);
    }

    [Fact]
    public void FindFreeLoopbackPort_ReturnsUsablePort()
    {
        int p = McpOAuthLoopback.FindFreeLoopbackPort();
        Assert.InRange(p, 1, 65535);
    }

    [Fact]
    public void ExtractCode_HappyPath_ReturnsCode()
    {
        string code = McpOAuthLoopback.ExtractCode("?code=abc123&state=xyz", expectedState: "xyz");
        Assert.Equal("abc123", code);
    }

    [Fact]
    public void ExtractCode_NoExpectedState_StillReturnsCode()
    {
        string code = McpOAuthLoopback.ExtractCode("code=abc123&state=whatever", expectedState: null);
        Assert.Equal("abc123", code);
    }

    [Fact]
    public void ExtractCode_StateMismatch_Throws()
    {
        var ex = Assert.Throws<McpOAuthException>(() =>
            McpOAuthLoopback.ExtractCode("?code=abc&state=evil", expectedState: "good"));
        Assert.Contains("state", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExtractCode_ProviderError_Throws()
    {
        var ex = Assert.Throws<McpOAuthException>(() =>
            McpOAuthLoopback.ExtractCode("?error=access_denied&error_description=user%20said%20no", expectedState: null));
        Assert.Contains("access_denied", ex.Message);
        Assert.Contains("user said no", ex.Message);
    }

    [Fact]
    public void ExtractCode_MissingCode_Throws()
    {
        Assert.Throws<McpOAuthException>(() => McpOAuthLoopback.ExtractCode("?state=xyz", expectedState: "xyz"));
    }

    [Fact]
    public void StateFromAuthorizationUri_ReadsStateParam()
    {
        var uri = new Uri("https://auth.example.com/authorize?client_id=abc&state=s-123&scope=read");
        Assert.Equal("s-123", McpOAuthLoopback.StateFromAuthorizationUri(uri));
    }

    [Fact]
    public void StateFromAuthorizationUri_AbsentState_ReturnsNull()
    {
        var uri = new Uri("https://auth.example.com/authorize?client_id=abc");
        Assert.Null(McpOAuthLoopback.StateFromAuthorizationUri(uri));
    }

    [Fact]
    public void ParseQuery_UrlDecodes_AndLastValueWins()
    {
        var q = McpOAuthLoopback.ParseQuery("a=1&b=hello%20world&a=2");
        Assert.Equal("2", q["a"]);
        Assert.Equal("hello world", q["b"]);
    }

    [Fact]
    public async Task Listener_OpensBrowser_AndReturnsCodeFromLoopback()
    {
        // Drive the REAL loopback listener end to end with a FAKE browser that posts the redirect back to
        // the listener (no real OAuth server, no real browser). Verifies the round trip and the success page.
        var listener = new LoopbackAuthCodeListener(
            timeout: TimeSpan.FromSeconds(10),
            openBrowser: url =>
            {
                // Simulate the provider redirecting the browser to our loopback redirect with a code+state.
                _ = Task.Run(async () =>
                {
                    var auth = new Uri(url);
                    string? state = McpOAuthLoopback.StateFromAuthorizationUri(auth);
                    // The redirect uri is encoded in the auth url's redirect_uri param in a real flow; here the
                    // listener bound the redirect we pass below, so reconstruct it from the auth url's port hint.
                    // Instead, the test passes the redirect explicitly via the closure-captured variable.
                    var cb = _redirect!;
                    using var http = new System.Net.Http.HttpClient();
                    try { await http.GetAsync($"{cb.GetLeftPart(UriPartial.Path)}?code=THE_CODE&state={state}"); }
                    catch { /* listener may already have responded */ }
                });
            });

        _redirect = McpOAuthLoopback.FreeLoopbackRedirect();
        var authUri = new Uri($"https://auth.example.com/authorize?state=st-99&redirect_uri={Uri.EscapeDataString(_redirect.AbsoluteUri)}");

        string? code = await listener.HandleAsync(authUri, _redirect, default);
        Assert.Equal("THE_CODE", code);
    }

    private Uri? _redirect;
}

// ─────────────────────────────────────────────────────────────────────────────
// 3. DPAPI token cache roundtrip (real DPAPI on this machine, temp dir)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class DpapiTokenCacheTests
{
    [Fact]
    public async Task StoreThenGet_RoundTripsTokenContainer()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon_mcp_tok_" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new DpapiTokenCache("acme-server", dir);
            Assert.False(cache.HasTokens());
            Assert.Null(await cache.GetTokensAsync());

            var token = new TokenContainer
            {
                AccessToken = "at-12345",
                RefreshToken = "rt-67890",
                ExpiresIn = 3600,
                TokenType = "Bearer",
                Scope = "read write",
                ObtainedAt = DateTimeOffset.UtcNow,
            };
            await cache.StoreTokensAsync(token);

            Assert.True(cache.HasTokens());
            var got = await cache.GetTokensAsync();
            Assert.NotNull(got);
            Assert.Equal("at-12345", got!.AccessToken);
            Assert.Equal("rt-67890", got.RefreshToken);
            Assert.Equal("Bearer", got.TokenType);

            // A fresh cache instance over the SAME dir must read it back (persisted, not just in-memory).
            var reopened = new DpapiTokenCache("acme-server", dir);
            Assert.True(reopened.HasTokens());
            Assert.Equal("at-12345", (await reopened.GetTokensAsync())!.AccessToken);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DeleteTokens_IsSignOut()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon_mcp_tok_" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new DpapiTokenCache("acme", dir);
            Assert.False(cache.DeleteTokens());   // nothing to delete yet

            await cache.StoreTokensAsync(new TokenContainer { AccessToken = "x", TokenType = "Bearer", ObtainedAt = DateTimeOffset.UtcNow });
            Assert.True(cache.HasTokens());
            Assert.True(cache.DeleteTokens());     // sign out removes the file
            Assert.False(cache.HasTokens());
            Assert.False(DpapiTokenCache.HasTokensFor("acme", dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TokenFile_LivesUnderTokensDir_PerServer()
    {
        var cache = new DpapiTokenCache("my.server", "/tmp/x");
        Assert.EndsWith("my.server.bin", cache.TokenFilePath.Replace('\\', '/'));
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// 4. Registry search: parse a FIXTURE response (no live network)
// ─────────────────────────────────────────────────────────────────────────────

public sealed class McpRegistryClientTests
{
    // A trimmed, REAL-shaped fixture captured from registry.modelcontextprotocol.io/v0/servers (2026-06-09):
    // one remote (streamable-http, secret header), one npm package (stdio), one pypi package, one with no transport.
    private const string Fixture = """
    {
      "servers": [
        {
          "server": {
            "name": "ai.smithery/example-remote",
            "description": "A remote example server.",
            "version": "1.0.0",
            "repository": { "url": "https://github.com/example/remote", "source": "github" },
            "remotes": [
              { "type": "streamable-http", "url": "https://server.example.com/mcp",
                "headers": [ { "name": "Authorization", "value": "Bearer {api_key}", "isSecret": true, "isRequired": true } ] }
            ]
          },
          "_meta": {}
        },
        {
          "server": {
            "name": "io.github.acme/cool-npm-tool",
            "description": "An npm packaged tool.",
            "version": "2.1.0",
            "packages": [ { "registryType": "npm", "identifier": "cool-mcp-tool", "version": "2.1.0", "transport": { "type": "stdio" } } ]
          },
          "_meta": {}
        },
        {
          "server": {
            "name": "io.github.acme/py-tool",
            "description": "A python packaged tool.",
            "version": "0.3.0",
            "packages": [ { "registryType": "pypi", "identifier": "py-mcp-tool", "transport": { "type": "stdio" } } ]
          },
          "_meta": {}
        },
        {
          "server": {
            "name": "io.github.acme/no-transport",
            "description": "No remote or package."
          },
          "_meta": {}
        }
      ],
      "metadata": { "nextCursor": "io.github.acme/no-transport:0", "count": 4 }
    }
    """;

    [Fact]
    public void ParseResponse_MapsAllShapes()
    {
        var results = McpRegistryClient.ParseResponse(Fixture);
        Assert.Equal(4, results.Count);

        var remote = results.Single(r => r.DisplayName == "example-remote");
        Assert.NotNull(remote.Addable);
        Assert.Equal(McpServerType.Http, remote.Addable!.ServerType);
        Assert.Equal("https://server.example.com/mcp", remote.Addable.Url!.AbsoluteUri);
        // The secret/templated header is NOT auto-filled; a note tells the user to add it.
        Assert.False(remote.Addable.Headers.ContainsKey("Authorization"));
        Assert.NotNull(remote.RuntimeNote);

        var npm = results.Single(r => r.DisplayName == "cool-npm-tool");
        Assert.NotNull(npm.Addable);
        Assert.Equal("npx", npm.Addable!.Command);
        Assert.Contains("cool-mcp-tool", npm.Addable.Args);

        var py = results.Single(r => r.DisplayName == "py-tool");
        Assert.NotNull(py.Addable);
        Assert.Equal("uvx", py.Addable!.Command);
        Assert.Contains("py-mcp-tool", py.Addable.Args);

        var none = results.Single(r => r.DisplayName == "no-transport");
        Assert.Null(none.Addable);
        Assert.NotNull(none.RuntimeNote);
    }

    [Fact]
    public void ParseResponse_SafeServerNames_SanitizeReverseDns()
    {
        var results = McpRegistryClient.ParseResponse(Fixture);
        foreach (var r in results)
            Assert.All(r.Name, c => Assert.True(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'));
    }

    [Fact]
    public void ParseResponse_EmptyServers_ReturnsEmpty()
    {
        Assert.Empty(McpRegistryClient.ParseResponse("""{"servers":[],"metadata":{"count":0}}"""));
        Assert.Empty(McpRegistryClient.ParseResponse("""{"metadata":{"count":0}}"""));
    }

    [Fact]
    public void ParseResponse_MalformedJson_Throws()
    {
        Assert.Throws<McpRegistryException>(() => McpRegistryClient.ParseResponse("not json"));
    }

    [Fact]
    public async Task SearchAsync_WithInjectedFetch_ParsesFixture()
    {
        string? requestedUrl = null;
        var client = new McpRegistryClient(baseUrl: "https://registry.example.io",
            fetch: (url, ct) => { requestedUrl = url; return Task.FromResult(Fixture); });

        var results = await client.SearchAsync("acme", limit: 10);
        Assert.Equal(4, results.Count);
        Assert.Contains("/v0/servers?limit=10", requestedUrl);
        Assert.Contains("search=acme", requestedUrl);
    }

    [Fact]
    public async Task SearchAsync_NetworkFailure_ThrowsRegistryException()
    {
        var client = new McpRegistryClient(baseUrl: "https://registry.example.io",
            fetch: (url, ct) => throw new System.Net.Http.HttpRequestException("offline"));
        await Assert.ThrowsAsync<McpRegistryException>(() => client.SearchAsync("x"));
    }

    [Fact]
    public void RuntimeProbe_KnownPresentRuntime_NoNote_KnownAbsent_HasNote()
    {
        // cmd.exe is always on PATH on Windows; a bogus name never is. This avoids depending on Node/uv presence.
        if (OperatingSystem.IsWindows())
            Assert.True(McpRuntimeProbe.IsOnPath("cmd"));
        Assert.False(McpRuntimeProbe.IsOnPath("definitely-not-a-real-runtime-xyz"));
        Assert.NotNull(McpRuntimeProbe.NoteFor("definitely-not-a-real-runtime-xyz"));
    }
}
