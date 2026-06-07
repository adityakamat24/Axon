using System.Net;
using System.Runtime.Versioning;

namespace Axon.Core;

/// <summary>
/// A one-shot loopback <see cref="HttpListener"/> for an OAuth 2.0 authorization-code redirect
/// (AXON_PRD.md §8 tier-2 AppApi connected services). After the user approves Axon in the browser,
/// the authorization server redirects to a localhost URL carrying <c>?code=…&amp;state=…</c>; this
/// listener captures that single inbound GET, hands back the authorization code, and shows the user a
/// tiny "you can close this tab" page so the browser is not left hanging.
///
/// <para>The redirect URI prefix is fixed (default <c>http://127.0.0.1:8888/callback/</c>) because the
/// Spotify developer dashboard requires the redirect URI to be registered <em>exactly</em>; a randomly
/// assigned port would never match. The port is constructor-configurable purely so tests can bind a free
/// ephemeral port instead of fighting over 8888.</para>
///
/// <para>Mirrors <see cref="Axon.Safety.EgressBroker"/>'s loopback listener discipline: bind only to the
/// loopback prefix, accept exactly one request, validate the CSRF <c>state</c> against the value Axon
/// generated (fail closed on mismatch — a forged callback must not yield a usable code), then stop and
/// dispose. <see cref="HttpListener"/> is Windows/HTTP.sys backed; the type is Windows-targeted.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LoopbackRedirectListener : IDisposable
{
    private const string ClosePageHtml =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>Axon</title></head>" +
        "<body style=\"font-family:Segoe UI,Arial,sans-serif;text-align:center;margin-top:4rem\">" +
        "<h2>Spotify connected.</h2>" +
        "<p>You can close this tab and return to Axon.</p></body></html>";

    private readonly HttpListener _listener;
    private int _disposed;

    /// <param name="redirectUriPrefix">
    /// The exact loopback redirect URI prefix to listen on, e.g. <c>http://127.0.0.1:8888/callback/</c>.
    /// Must be an absolute http(s) loopback URI and (per <see cref="HttpListener"/>) MUST end with a slash.
    /// </param>
    public LoopbackRedirectListener(string redirectUriPrefix)
    {
        if (string.IsNullOrWhiteSpace(redirectUriPrefix))
            throw new ArgumentException("Redirect URI prefix must be a non-empty loopback URL.", nameof(redirectUriPrefix));
        if (!redirectUriPrefix.EndsWith('/'))
            throw new ArgumentException("HttpListener prefixes must end with '/'.", nameof(redirectUriPrefix));

        RedirectUriPrefix = redirectUriPrefix;
        _listener = new HttpListener();
        _listener.Prefixes.Add(redirectUriPrefix);
    }

    /// <summary>The exact loopback prefix this listener binds to (matches the registered redirect URI).</summary>
    public string RedirectUriPrefix { get; }

    /// <summary>
    /// Starts the listener, awaits the single inbound redirect GET, writes the close-tab page, validates the
    /// returned <c>state</c> against <paramref name="expectedState"/>, and returns the OAuth authorization
    /// <c>code</c>. Throws <see cref="InvalidOperationException"/> if the callback reports an
    /// <c>error</c>, omits the <c>code</c>, or carries a <c>state</c> that does not match (CSRF guard —
    /// fail closed). The listener is stopped before returning regardless of outcome.
    /// </summary>
    public async Task<string> WaitForCodeAsync(string expectedState, CancellationToken ct)
    {
        _listener.Start();
        try
        {
            using var reg = ct.Register(() => { try { _listener.Stop(); } catch { /* ignore */ } });

            HttpListenerContext context = await _listener.GetContextAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            System.Collections.Specialized.NameValueCollection query = context.Request.QueryString;
            string? code = query.Get("code");
            string? state = query.Get("state");
            string? error = query.Get("error");

            await WriteClosePageAsync(context.Response, ct).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(error))
                throw new InvalidOperationException($"Spotify authorization failed: {error}");

            // CSRF guard: a callback whose state does not match the one Axon issued is rejected outright,
            // so a forged/replayed redirect can never hand us a code we would then exchange. Fail closed.
            if (!string.Equals(state, expectedState, StringComparison.Ordinal))
                throw new InvalidOperationException("OAuth state mismatch — rejecting the authorization callback.");

            if (string.IsNullOrEmpty(code))
                throw new InvalidOperationException("OAuth callback did not include an authorization code.");

            return code;
        }
        finally
        {
            try { if (_listener.IsListening) _listener.Stop(); } catch { /* ignore */ }
        }
    }

    private static async Task WriteClosePageAsync(HttpListenerResponse response, CancellationToken ct)
    {
        try
        {
            byte[] body = System.Text.Encoding.UTF8.GetBytes(ClosePageHtml);
            response.StatusCode = 200;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = body.Length;
            await response.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
            await response.OutputStream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch { /* the user's browser closing early is harmless */ }
        finally
        {
            try { response.Close(); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _listener.Close(); } catch { /* ignore */ }
    }
}
