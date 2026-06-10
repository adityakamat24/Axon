using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Authentication;

namespace Axon.Mcp;

// ── MCP remote OAuth 2.1 (AXON_PRD.md Phase 3.5) ────────────────────────────────
//
// The SDK (ModelContextProtocol.Core 1.4.0) drives the OAuth dance itself once we hand it a
// ClientOAuthOptions on HttpClientTransportOptions.OAuth. We supply two seams:
//
//   1. AuthorizationRedirectDelegate (Task<string?>(Uri authUri, Uri redirectUri, ct)) — we open the
//      SYSTEM browser to authUri and run a one-shot loopback HttpListener on the redirectUri's port to
//      collect the ?code=... query param, returning it to the SDK (or null on timeout/error/denial).
//      Verified delegate signature: https://csharp.sdk.modelcontextprotocol.io/api/ModelContextProtocol.Authentication.AuthorizationRedirectDelegate.html (2026-06-09)
//
//   2. ITokenCache — DpapiTokenCache below persists the SDK's TokenContainer (access+refresh token)
//      DPAPI-sealed per server at %APPDATA%\Axon\mcp\tokens\<server>.bin, mirroring Axon.Core's
//      DpapiAppKeyProvider (CurrentUser scope). Sign-out = delete the file.
//      Verified ITokenCache surface: GetTokensAsync(ct)->TokenContainer?, StoreTokensAsync(TokenContainer, ct).

/// <summary>
/// Pure helpers for the loopback OAuth callback — no I/O, so the URL/state/code-extraction logic is unit-testable
/// with fakes (no live OAuth server, no real browser).
/// </summary>
public static class McpOAuthLoopback
{
    /// <summary>
    /// The fixed loopback redirect URI Axon advertises to providers. A literal 127.0.0.1 host (not "localhost")
    /// per the OAuth-for-native-apps guidance; the SDK rewrites the port to a free one at runtime via
    /// <see cref="FreeLoopbackRedirect"/>. The path "/oauth/callback" is where the listener waits.
    /// </summary>
    public const string CallbackPath = "/oauth/callback";

    /// <summary>
    /// Builds a loopback redirect URI on a free local port. The provider redirects the browser here with the
    /// authorization code; the listener (see <see cref="LoopbackAuthCodeListener"/>) binds this exact prefix.
    /// </summary>
    public static Uri FreeLoopbackRedirect()
    {
        int port = FindFreeLoopbackPort();
        return new Uri($"http://127.0.0.1:{port}{CallbackPath}");
    }

    /// <summary>Reserves and immediately releases a free TCP port on the loopback interface.</summary>
    public static int FindFreeLoopbackPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    /// <summary>
    /// Extracts the authorization code from a redirect callback query string, validating the OAuth state
    /// parameter against <paramref name="expectedState"/> (CSRF defense). Returns the code on success.
    /// Throws <see cref="McpOAuthException"/> on an error response, a state mismatch, or a missing code —
    /// these are the exact cases a real loopback request must reject, so testing this pure function with
    /// crafted query strings covers the security-relevant branches without a live server.
    /// </summary>
    public static string ExtractCode(string rawQuery, string? expectedState)
    {
        var q = ParseQuery(rawQuery);

        if (q.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
        {
            q.TryGetValue("error_description", out var desc);
            throw new McpOAuthException($"Authorization was denied or failed: {error}{(string.IsNullOrEmpty(desc) ? "" : $" — {desc}")}.");
        }

        // State check only when we issued one (the SDK supplies state in the authorization URL; if a provider
        // echoes it back we verify it, otherwise we don't fail a provider that omits the echo).
        q.TryGetValue("state", out var gotState);
        if (!string.IsNullOrEmpty(expectedState) && !string.IsNullOrEmpty(gotState)
            && !string.Equals(gotState, expectedState, StringComparison.Ordinal))
            throw new McpOAuthException("Authorization state did not match — possible cross-site request. Aborting sign-in.");

        if (!q.TryGetValue("code", out var code) || string.IsNullOrEmpty(code))
            throw new McpOAuthException("Authorization callback did not contain a code.");

        return code;
    }

    /// <summary>Pure query-string parser (last value wins) with URL-decoding. Leading '?' is tolerated.</summary>
    internal static Dictionary<string, string> ParseQuery(string? rawQuery)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(rawQuery)) return result;
        string s = rawQuery.StartsWith('?') ? rawQuery[1..] : rawQuery;
        foreach (var pair in s.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = eq < 0 ? pair : pair[..eq];
            string val = eq < 0 ? string.Empty : pair[(eq + 1)..];
            result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(val);
        }
        return result;
    }

    /// <summary>
    /// Reads the OAuth "state" parameter out of an authorization URL (so the loopback listener can validate the
    /// echo). Returns null when absent. Pure — testable against any URL.
    /// </summary>
    public static string? StateFromAuthorizationUri(Uri authorizationUri)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        return ParseQuery(authorizationUri.Query).TryGetValue("state", out var s) ? s : null;
    }

    /// <summary>The minimal HTML shown in the user's browser tab after a successful callback.</summary>
    public const string SuccessHtml =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>Axon</title></head>" +
        "<body style=\"font-family:Segoe UI,system-ui,sans-serif;background:#17171b;color:#ececf0;text-align:center;padding-top:18vh\">" +
        "<h2 style=\"font-weight:600\">You can close this tab.</h2>" +
        "<p style=\"color:#8c8c97\">Axon is connected.</p></body></html>";

    /// <summary>The minimal HTML shown when the callback carried an error.</summary>
    public const string FailureHtml =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>Axon</title></head>" +
        "<body style=\"font-family:Segoe UI,system-ui,sans-serif;background:#17171b;color:#ececf0;text-align:center;padding-top:18vh\">" +
        "<h2 style=\"font-weight:600\">Sign-in didn't complete.</h2>" +
        "<p style=\"color:#8c8c97\">You can close this tab and try again from Axon.</p></body></html>";
}

/// <summary>
/// Opens the system browser to the authorization URL and runs a one-shot loopback HttpListener to collect the
/// authorization code. Created per sign-in; the <see cref="Delegate"/> matches the SDK's
/// <see cref="AuthorizationRedirectDelegate"/> signature.
/// </summary>
public sealed class LoopbackAuthCodeListener
{
    private readonly TimeSpan _timeout;
    private readonly Action<string> _openBrowser;

    /// <param name="timeout">How long to wait for the user to finish in the browser (default 2 minutes).</param>
    /// <param name="openBrowser">
    /// Opens a URL in the system browser. Defaults to <c>Process.Start(UseShellExecute=true)</c>; injectable so tests
    /// never actually launch a browser.
    /// </param>
    public LoopbackAuthCodeListener(TimeSpan? timeout = null, Action<string>? openBrowser = null)
    {
        _timeout = timeout ?? TimeSpan.FromMinutes(2);
        _openBrowser = openBrowser ?? OpenInSystemBrowser;
    }

    /// <summary>The SDK-shaped delegate. Returns the code, or null on timeout/cancel/error (the SDK treats null as a clean failure).</summary>
    public async Task<string?> HandleAsync(Uri authorizationUri, Uri redirectUri, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        ArgumentNullException.ThrowIfNull(redirectUri);

        // HttpListener needs a prefix ending in '/'. Bind the redirect's authority + path.
        string prefix = $"{redirectUri.Scheme}://{redirectUri.Authority}{redirectUri.AbsolutePath}";
        if (!prefix.EndsWith('/')) prefix += "/";

        string? expectedState = McpOAuthLoopback.StateFromAuthorizationUri(authorizationUri);

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        try { listener.Start(); }
        catch (Exception ex)
        {
            Core.Logger.Error($"[McpOAuth] could not start loopback listener on {prefix}: {ex.Message}");
            return null;
        }

        // Open the browser AFTER the listener is up so the redirect can't race a not-yet-listening socket.
        try { _openBrowser(authorizationUri.AbsoluteUri); }
        catch (Exception ex)
        {
            Core.Logger.Error($"[McpOAuth] could not open the browser: {ex.Message}");
            listener.Stop();
            return null;
        }

        using var timeoutCts = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            var getContext = listener.GetContextAsync();
            var completed = await Task.WhenAny(getContext, Task.Delay(Timeout.Infinite, linked.Token)).ConfigureAwait(false);
            if (completed != getContext)
            {
                Core.Logger.Log("[McpOAuth] sign-in timed out or was cancelled before the browser redirect arrived.");
                return null;
            }

            var ctx = await getContext.ConfigureAwait(false);
            try
            {
                string code = McpOAuthLoopback.ExtractCode(ctx.Request.Url?.Query ?? string.Empty, expectedState);
                await WriteResponseAsync(ctx, McpOAuthLoopback.SuccessHtml).ConfigureAwait(false);
                return code;
            }
            catch (McpOAuthException ex)
            {
                Core.Logger.Error($"[McpOAuth] {ex.Message}");
                await WriteResponseAsync(ctx, McpOAuthLoopback.FailureHtml).ConfigureAwait(false);
                return null;
            }
        }
        catch (Exception ex)
        {
            Core.Logger.Error($"[McpOAuth] loopback listener failed: {ex.Message}");
            return null;
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    private static async Task WriteResponseAsync(HttpListenerContext ctx, string html)
    {
        try
        {
            byte[] body = Encoding.UTF8.GetBytes(html);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
            ctx.Response.OutputStream.Close();
        }
        catch { /* best-effort: the user already has their code */ }
    }

    private static void OpenInSystemBrowser(string url) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
}

/// <summary>
/// A DPAPI-sealed, per-server <see cref="ITokenCache"/>. The SDK calls <see cref="StoreTokensAsync"/> with the
/// freshly-minted <see cref="TokenContainer"/> (access + refresh token); we JSON-serialise it, DPAPI-Protect it
/// (CurrentUser scope, mirroring <c>DpapiAppKeyProvider</c>), and write it to
/// <c>%APPDATA%\Axon\mcp\tokens\&lt;server&gt;.bin</c>. On the next connect the SDK calls <see cref="GetTokensAsync"/>;
/// we unprotect + deserialise so the user is not re-prompted. Sign-out = delete the file (<see cref="DeleteTokens"/>).
/// </summary>
public sealed class DpapiTokenCache : ITokenCache
{
    private readonly string _path;
    private readonly object _gate = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <param name="serverName">The mcp.json server name (used for the token file name).</param>
    /// <param name="tokensDir">Override directory for tests; defaults to %APPDATA%\Axon\mcp\tokens.</param>
    public DpapiTokenCache(string serverName, string? tokensDir = null)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            throw new ArgumentException("Server name must be non-empty.", nameof(serverName));
        _path = Path.Combine(tokensDir ?? DefaultTokensDir, SafeFileName(serverName) + ".bin");
    }

    /// <summary>The default token directory: %APPDATA%\Axon\mcp\tokens.</summary>
    public static string DefaultTokensDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Axon", "mcp", "tokens");

    /// <summary>The on-disk token file path for this server (for sign-out / has-token checks).</summary>
    public string TokenFilePath => _path;

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return ValueTask.FromResult<TokenContainer?>(null);
                byte[] sealedBytes = File.ReadAllBytes(_path);
                byte[] plain = ProtectedData.Unprotect(sealedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
                var token = JsonSerializer.Deserialize<TokenContainer>(plain, JsonOpts);
                return ValueTask.FromResult(token);
            }
            catch (Exception ex)
            {
                // A corrupt/undecryptable token file must not block sign-in: treat as "no token" and re-auth.
                Core.Logger.Error($"[McpOAuth] could not read token cache '{_path}': {ex.Message}");
                return ValueTask.FromResult<TokenContainer?>(null);
            }
        }
    }

    public ValueTask StoreTokensAsync(TokenContainer token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_gate)
        {
            try
            {
                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(token, JsonOpts);
                byte[] sealedBytes = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                // Atomic stage-then-move (same discipline as DpapiAppKeyProvider).
                string tmp = _path + ".tmp";
                File.WriteAllBytes(tmp, sealedBytes);
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                Core.Logger.Error($"[McpOAuth] could not persist token cache '{_path}': {ex.Message}");
            }
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>True if a token file exists for this server (the user has signed in).</summary>
    public bool HasTokens()
    {
        lock (_gate) { return File.Exists(_path); }
    }

    /// <summary>Sign-out: deletes the token file. Returns true if a file was removed.</summary>
    public bool DeleteTokens()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return false;
                File.Delete(_path);
                return true;
            }
            catch (Exception ex)
            {
                Core.Logger.Error($"[McpOAuth] could not delete token cache '{_path}': {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>Static sign-out by server name without constructing a full cache instance.</summary>
    public static bool DeleteTokensFor(string serverName, string? tokensDir = null) =>
        new DpapiTokenCache(serverName, tokensDir).DeleteTokens();

    /// <summary>Static has-token check by server name.</summary>
    public static bool HasTokensFor(string serverName, string? tokensDir = null) =>
        new DpapiTokenCache(serverName, tokensDir).HasTokens();

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return sb.ToString();
    }

    internal static string SafeFileNamePublic(string name) => SafeFileName(name);
}

/// <summary>
/// Persists the DYNAMIC CLIENT REGISTRATION (client id + optional secret) a provider issued during the
/// first browser sign-in, so later launches can REFRESH the access token without re-registering.
///
/// <para><b>Why this exists.</b> Providers like Notion/Linear don't pre-issue an OAuth client — the SDK
/// dynamically registers one (RFC 7591) on first connect and gets back a <c>client_id</c>. The
/// <see cref="DpapiTokenCache"/> only stores the access/refresh tokens, NOT that client_id. On the next
/// launch the SDK had the refresh token but no client id, so refresh failed with "Client ID is not
/// available" and the user was forced to sign in AGAIN every restart (the reported infinite loop). We now
/// capture the registration response and feed the saved client id/secret back into
/// <c>ClientOAuthOptions.ClientId/ClientSecret</c> on reconnect, so the refresh-token flow works and the
/// sign-in sticks.</para>
/// </summary>
public sealed class DpapiClientRegistrationCache
{
    public sealed record Registration(string ClientId, string? ClientSecret);

    private readonly string _path;
    private readonly object _gate = new();

    public DpapiClientRegistrationCache(string serverName, string? tokensDir = null)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            throw new ArgumentException("Server name must be non-empty.", nameof(serverName));
        _path = Path.Combine(tokensDir ?? DpapiTokenCache.DefaultTokensDir,
            DpapiTokenCache.SafeFileNamePublic(serverName) + ".reg.bin");
    }

    public Registration? Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return null;
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), null, DataProtectionScope.CurrentUser);
                return JsonSerializer.Deserialize<Registration>(plain);
            }
            catch (Exception ex)
            {
                Core.Logger.Error($"[McpOAuth] could not read client-registration '{_path}': {ex.Message}");
                return null;
            }
        }
    }

    public void Save(string clientId, string? clientSecret)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        lock (_gate)
        {
            try
            {
                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new Registration(clientId, clientSecret));
                byte[] sealedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string tmp = _path + ".tmp";
                File.WriteAllBytes(tmp, sealedBytes);
                File.Move(tmp, _path, overwrite: true);
                Core.Logger.Log($"[McpOAuth] saved dynamic client registration for refresh-after-restart");
            }
            catch (Exception ex)
            {
                Core.Logger.Error($"[McpOAuth] could not persist client-registration '{_path}': {ex.Message}");
            }
        }
    }

    public void Delete()
    {
        lock (_gate) { try { if (File.Exists(_path)) File.Delete(_path); } catch { } }
    }
}

/// <summary>Thrown for OAuth callback validation failures (error response, state mismatch, missing code).</summary>
public sealed class McpOAuthException : Exception
{
    public McpOAuthException(string message) : base(message) { }
}
