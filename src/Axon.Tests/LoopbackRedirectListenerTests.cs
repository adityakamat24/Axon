using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Tests for <see cref="LoopbackRedirectListener"/> (AXON_PRD.md §8 tier-2 AppApi OAuth redirect): the
/// one-shot loopback listener that captures the authorization-code callback. The headline properties are
/// (1) a well-formed callback whose <c>state</c> matches the expected value yields the <c>code</c>, and
/// (2) a callback whose <c>state</c> does NOT match is rejected (CSRF guard fails closed — no code escapes).
///
/// <para>The listener binds an OS-assigned high ephemeral port (NOT the production fixed 8888) so the test
/// never collides with a real callback listener or another test run. <see cref="HttpListener"/> requires
/// Windows; the suite is Windows-targeted to match the rest of the harness.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LoopbackRedirectListenerTests
{
    /// <summary>
    /// Reserves a free loopback TCP port by binding to port 0, then releasing it; the kernel is very
    /// unlikely to hand the same port to another listener before we re-bind it as an HttpListener prefix.
    /// </summary>
    private static int FreeLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string PrefixForPort(int port) => $"http://127.0.0.1:{port}/callback/";
    private static string UrlForPort(int port, string query) => $"http://127.0.0.1:{port}/callback?{query}";

    [Fact]
    public async Task WaitForCode_MatchingState_ReturnsCode()
    {
        int port = FreeLoopbackPort();
        using var listener = new LoopbackRedirectListener(PrefixForPort(port));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task<string> waiting = listener.WaitForCodeAsync("XYZ", cts.Token);

        // Fire the synthetic redirect GET the browser would make after the user approves.
        using var http = new HttpClient();
        HttpResponseMessage resp = await http.GetAsync(UrlForPort(port, "code=ABC&state=XYZ"), cts.Token);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string body = await resp.Content.ReadAsStringAsync(cts.Token);
        Assert.Contains("close this tab", body);

        string code = await waiting;
        Assert.Equal("ABC", code);
    }

    [Fact]
    public async Task WaitForCode_MismatchedState_IsRejected()
    {
        int port = FreeLoopbackPort();
        using var listener = new LoopbackRedirectListener(PrefixForPort(port));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Expected state is "XYZ" but the callback carries a forged "EVIL".
        Task<string> waiting = listener.WaitForCodeAsync("XYZ", cts.Token);

        using var http = new HttpClient();
        await http.GetAsync(UrlForPort(port, "code=ABC&state=EVIL"), cts.Token);

        // The CSRF guard fails closed: no code is returned, the task throws.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        Assert.Contains("state mismatch", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WaitForCode_ErrorCallback_IsRejected()
    {
        int port = FreeLoopbackPort();
        using var listener = new LoopbackRedirectListener(PrefixForPort(port));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // The user denied access: Spotify redirects with ?error=access_denied (no code).
        Task<string> waiting = listener.WaitForCodeAsync("XYZ", cts.Token);

        using var http = new HttpClient();
        await http.GetAsync(UrlForPort(port, "error=access_denied&state=XYZ"), cts.Token);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        Assert.Contains("access_denied", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ctor_PrefixWithoutTrailingSlash_Throws()
    {
        Assert.Throws<ArgumentException>(() => new LoopbackRedirectListener("http://127.0.0.1:8888/callback"));
    }
}
