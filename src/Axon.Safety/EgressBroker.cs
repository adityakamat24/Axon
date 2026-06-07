using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Axon.Core;

namespace Axon.Safety;

/// <summary>
/// Layer 2 of the §12 safety substrate (AXON_PRD.md): the <b>out-of-process network egress broker</b>.
///
/// <para>The Tier-1 restricted-token sandbox confines the <em>filesystem</em>, but a no-admin restricted
/// token cannot impose an OS-level network default-deny (that needs WFP/AppContainer/a firewall rule,
/// i.e. elevation or a higher tier). So network egress for sandboxed skills is mediated here instead: a
/// skill is configured to use this broker as its <b>only</b> route off-box, and the broker forwards a
/// connection only when the target host is on the skill's declared <see cref="CapabilityScope.NetHosts"/>
/// allowlist. Anything not on the list is refused.</para>
///
/// <para><b>Why a separate listener and not an in-process check.</b> If the allowlist were enforced by a
/// library call inside the sandboxed process, the untrusted child could simply not call it — open its own
/// socket and reach anywhere the machine's network ACLs allow. Putting the gate in a <em>different
/// process</em> (here, a loopback TCP <c>CONNECT</c> proxy) that does not share the child's token or
/// address space means the child cannot reach past it by tampering with in-process state: the only egress
/// path the sandbox is given is the proxy endpoint, and the proxy is the thing that holds and checks the
/// allowlist. In the shipped wiring the sandbox child is launched with no direct outbound capability and
/// <c>HTTP(S)_PROXY</c> pointed at <see cref="ProxyEndpoint"/>; this M1 broker enforces the allowlist on
/// the <c>CONNECT</c> verb. It is intentionally not yet hardened for hostile traffic (no auth, no TLS
/// MITM, no per-skill identity) — that is a later milestone — but it <em>does</em> enforce the allowlist,
/// which is the security property M1 asserts.</para>
///
/// <para>The allowlist is host-based and case-insensitive; ports are accepted by default and may be
/// constrained by callers via <see cref="IsAllowedAsync"/>. The broker binds to <c>127.0.0.1</c> on an
/// OS-assigned free port so multiple brokers can coexist and nothing is exposed off the loopback
/// interface. Dispose stops the listener.</para>
/// </summary>
public sealed class EgressBroker : IEgressBroker, IDisposable
{
    private readonly HashSet<string> _allowedHosts;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentBag<TcpClient> _clients = new();
    private int _disposed;

    /// <param name="allowedHosts">
    /// The skill's declared <see cref="CapabilityScope.NetHosts"/>. Matched case-insensitively against the
    /// CONNECT target host. An empty/null list means default-deny: nothing is allowed.
    /// </param>
    /// <param name="loopback">Loopback address to bind (defaults to 127.0.0.1).</param>
    public EgressBroker(IEnumerable<string> allowedHosts, IPAddress? loopback = null)
    {
        _allowedHosts = new HashSet<string>(
            (allowedHosts ?? Enumerable.Empty<string>())
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Select(NormalizeHost),
            StringComparer.OrdinalIgnoreCase);

        IPAddress bind = loopback ?? IPAddress.Loopback;
        _listener = new TcpListener(bind, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        ProxyEndpoint = new Uri($"http://{bind}:{port}");

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>The loopback proxy URI a sandboxed skill is configured to route all egress through.</summary>
    public Uri ProxyEndpoint { get; }

    /// <summary>
    /// True iff <paramref name="host"/> is on the allowlist. Host comparison is case-insensitive and
    /// strips a trailing dot (the FQDN root). <paramref name="port"/> must be a valid 1..65535 TCP port;
    /// an out-of-range port is rejected regardless of host. The check is fail-closed: an unknown or empty
    /// host is never allowed.
    /// </summary>
    public Task<bool> IsAllowedAsync(string host, int port, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) return Task.FromResult(false);
        if (port < 1 || port > 65535) return Task.FromResult(false);
        return Task.FromResult(_allowedHosts.Contains(NormalizeHost(host)));
    }

    // ── CONNECT proxy loop ───────────────────────────────────────────────────

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            _clients.Add(client);
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                (string? method, string? target) = await ReadRequestLineAsync(stream, ct).ConfigureAwait(false);

                if (!string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase) || target is null)
                {
                    await WriteStatusAsync(stream, "405 Method Not Allowed", ct).ConfigureAwait(false);
                    GracefulHalfClose(client);
                    return;
                }

                (string host, int port) = ParseAuthority(target);
                if (!await IsAllowedAsync(host, port, ct).ConfigureAwait(false))
                {
                    // The security-critical branch: a host not on the allowlist is refused, full stop.
                    await WriteStatusAsync(stream, "403 Forbidden", ct).ConfigureAwait(false);
                    GracefulHalfClose(client);
                    return;
                }

                await TunnelAsync(stream, host, port, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (IOException) { /* peer closed */ }
        catch (SocketException) { /* upstream unreachable; client already informed where possible */ }
    }

    /// <summary>
    /// Gracefully half-closes after a terminal status response: shut the SEND side so the FIN flushes the
    /// already-written response bytes (an abortive close can otherwise discard them with an RST), then
    /// drain the client's send side to EOF so the OS does not reset the unread inbound data on dispose.
    /// </summary>
    private static void GracefulHalfClose(TcpClient client)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            // Briefly drain anything the client still sends so its read of our response completes cleanly.
            client.Client.ReceiveTimeout = 250;
            var sink = new byte[256];
            try { while (client.Client.Receive(sink) > 0) { } } catch { /* timeout/closed */ }
        }
        catch { /* socket already gone */ }
    }

    private static async Task<(string? method, string? target)> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        // Consume the ENTIRE request head up to and including the blank-line terminator (\r\n\r\n), parsing
        // only the first line ("CONNECT host:port HTTP/1.1"). Draining the whole head matters: if we only
        // read the request line, the remaining header bytes (and the client's trailing \r\n) would stay in
        // the socket buffer and be forwarded verbatim into the tunnel, corrupting the proxied stream.
        var head = new StringBuilder(256);
        string? firstLine = null;
        var one = new byte[1];
        while (head.Length < 16384)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) break;
            char c = (char)one[0];
            head.Append(c);

            if (firstLine is null && c == '\n')
                firstLine = head.ToString().TrimEnd('\r', '\n');

            // End of head: a blank line (\r\n\r\n). Also accept bare \n\n from lenient clients.
            int len = head.Length;
            bool crlfBlank = len >= 4 && head[len - 1] == '\n' && head[len - 2] == '\r'
                                       && head[len - 3] == '\n' && head[len - 4] == '\r';
            bool lfBlank = len >= 2 && head[len - 1] == '\n' && head[len - 2] == '\n';
            if (crlfBlank || lfBlank) break;
        }

        firstLine ??= head.ToString().TrimEnd('\r', '\n');
        string[] parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return (null, null);
        return (parts[0], parts[1]);
    }

    private static (string host, int port) ParseAuthority(string target)
    {
        // CONNECT target is "host:port". IPv6 literals are bracketed: "[::1]:443".
        int colon = target.LastIndexOf(':');
        if (target.StartsWith('[') && target.Contains(']'))
        {
            int close = target.IndexOf(']');
            string h = target.Substring(1, close - 1);
            int p = 443;
            if (close + 1 < target.Length && target[close + 1] == ':')
                int.TryParse(target[(close + 2)..], out p);
            return (h, p == 0 ? 443 : p);
        }
        if (colon <= 0) return (target, 443);
        string host = target[..colon];
        return int.TryParse(target[(colon + 1)..], out int port) && port > 0 ? (host, port) : (host, 443);
    }

    private static async Task TunnelAsync(NetworkStream client, string host, int port, CancellationToken ct)
    {
        using var upstream = new TcpClient();
        await upstream.ConnectAsync(host, port, ct).ConfigureAwait(false);
        await WriteStatusAsync(client, "200 Connection Established", ct).ConfigureAwait(false);

        NetworkStream up = upstream.GetStream();
        Task a = client.CopyToAsync(up, ct);
        Task b = up.CopyToAsync(client, ct);
        await Task.WhenAny(a, b).ConfigureAwait(false);
    }

    private static async Task WriteStatusAsync(NetworkStream stream, string status, CancellationToken ct)
    {
        byte[] resp = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nProxy-Agent: Axon-EgressBroker\r\n\r\n");
        await stream.WriteAsync(resp, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string NormalizeHost(string host)
    {
        string h = host.Trim();
        if (h.EndsWith('.')) h = h[..^1]; // strip FQDN root dot
        return h;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* ignore */ }
        try { _listener.Stop(); } catch { /* ignore */ }
        foreach (TcpClient c in _clients)
        {
            try { c.Close(); } catch { /* ignore */ }
        }
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
        _cts.Dispose();
    }
}
