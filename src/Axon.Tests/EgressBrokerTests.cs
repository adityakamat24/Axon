using System.Net;
using System.Net.Sockets;
using System.Text;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Tests for <see cref="EgressBroker"/> (AXON_PRD.md §12 layer 2): the out-of-process network egress
/// allowlist. The headline property asserted is that a host on the skill's declared
/// <see cref="CapabilityScope.NetHosts"/> is permitted while a host not on it is refused, and that the
/// gate runs as a real separate loopback listener (not an in-process advisory check).
/// </summary>
public sealed class EgressBrokerTests
{
    [Fact]
    public async Task IsAllowed_AllowlistedHost_IsPermitted()
    {
        using var broker = new EgressBroker(new[] { "api.example.com", "example.org" });

        Assert.True(await broker.IsAllowedAsync("api.example.com", 443, CancellationToken.None));
        Assert.True(await broker.IsAllowedAsync("API.EXAMPLE.COM", 443, CancellationToken.None)); // case-insensitive
        Assert.True(await broker.IsAllowedAsync("example.org", 80, CancellationToken.None));
    }

    [Fact]
    public async Task IsAllowed_NonAllowlistedHost_IsRejected()
    {
        using var broker = new EgressBroker(new[] { "api.example.com" });

        Assert.False(await broker.IsAllowedAsync("evil.example.net", 443, CancellationToken.None));
        Assert.False(await broker.IsAllowedAsync("example.com", 443, CancellationToken.None)); // not a suffix match
        Assert.False(await broker.IsAllowedAsync("", 443, CancellationToken.None));             // empty fail-closed
    }

    [Fact]
    public async Task IsAllowed_EmptyAllowlist_IsDefaultDeny()
    {
        using var broker = new EgressBroker(Array.Empty<string>());
        Assert.False(await broker.IsAllowedAsync("anything.example.com", 443, CancellationToken.None));
    }

    [Fact]
    public async Task IsAllowed_OutOfRangePort_IsRejected()
    {
        using var broker = new EgressBroker(new[] { "api.example.com" });
        Assert.False(await broker.IsAllowedAsync("api.example.com", 0, CancellationToken.None));
        Assert.False(await broker.IsAllowedAsync("api.example.com", 70000, CancellationToken.None));
    }

    [Fact]
    public void ProxyEndpoint_ListensOnLoopback()
    {
        using var broker = new EgressBroker(new[] { "api.example.com" });

        Assert.Equal("http", broker.ProxyEndpoint.Scheme);
        Assert.True(IPAddress.IsLoopback(IPAddress.Parse(broker.ProxyEndpoint.Host)),
            $"Broker must bind loopback; bound {broker.ProxyEndpoint.Host}");
        Assert.True(broker.ProxyEndpoint.Port is > 0 and <= 65535);

        // Prove the listener is actually accepting connections on that endpoint (a real separate listener).
        using var tcp = new TcpClient();
        tcp.Connect(broker.ProxyEndpoint.Host, broker.ProxyEndpoint.Port);
        Assert.True(tcp.Connected, "Expected to connect to the broker's loopback listener.");
    }

    [Fact]
    public async Task Connect_ToNonAllowlistedHost_IsForbiddenByProxy()
    {
        using var broker = new EgressBroker(new[] { "allowed.example.com" });

        string status = await SendConnectAsync(broker.ProxyEndpoint, "blocked.example.net:443");
        Assert.Contains("403", status); // proxy refuses the non-allowlisted CONNECT target
    }

    [Fact]
    public async Task Connect_NonConnectVerb_IsRejectedByProxy()
    {
        using var broker = new EgressBroker(new[] { "allowed.example.com" });

        string status = await SendRawAsync(broker.ProxyEndpoint, "GET http://allowed.example.com/ HTTP/1.1\r\n\r\n");
        Assert.Contains("405", status); // this M1 broker only speaks CONNECT
    }

    [Fact]
    public async Task Connect_ToAllowlistedLoopbackTarget_IsTunneled()
    {
        // Stand up a tiny TCP echo server on loopback, allowlist its host, and prove the broker tunnels to
        // it: the CONNECT is accepted (200) and bytes flow end-to-end. This exercises the permit path of
        // the SAME gate that refuses non-allowlisted hosts above.
        using var echo = new EchoServer();
        using var broker = new EgressBroker(new[] { echo.Host });

        using var client = new TcpClient();
        await client.ConnectAsync(broker.ProxyEndpoint.Host, broker.ProxyEndpoint.Port);
        NetworkStream s = client.GetStream();

        byte[] req = Encoding.ASCII.GetBytes($"CONNECT {echo.Host}:{echo.Port} HTTP/1.1\r\n\r\n");
        await s.WriteAsync(req);
        await s.FlushAsync();

        string headers = await ReadHttpResponseHeadersAsync(s);
        Assert.Contains("200", headers); // CONNECT established to the allowlisted target

        // Tunnel is now raw; echo server returns whatever we send.
        byte[] payload = Encoding.ASCII.GetBytes("ping-through-broker");
        await s.WriteAsync(payload);
        await s.FlushAsync();

        var buf = new byte[payload.Length];
        int read = 0;
        while (read < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(read));
            if (n == 0) break;
            read += n;
        }
        Assert.Equal("ping-through-broker", Encoding.ASCII.GetString(buf, 0, read));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static async Task<string> SendConnectAsync(Uri proxy, string target)
        => await SendRawAsync(proxy, $"CONNECT {target} HTTP/1.1\r\n\r\n");

    private static async Task<string> SendRawAsync(Uri proxy, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(proxy.Host, proxy.Port);
        NetworkStream s = client.GetStream();
        byte[] req = Encoding.ASCII.GetBytes(request);
        await s.WriteAsync(req);
        await s.FlushAsync();
        return await ReadStatusLineAsync(s);
    }

    private static async Task<string> ReadStatusLineAsync(NetworkStream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (sb.Length < 256)
        {
            int n;
            try { n = await s.ReadAsync(one.AsMemory(0, 1), cts.Token); }
            catch (OperationCanceledException) { break; }
            if (n == 0) break;
            if (one[0] == (byte)'\n') break;
            if (one[0] != (byte)'\r') sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    /// <summary>Reads the full HTTP response head up to and including the blank-line terminator (\r\n\r\n).</summary>
    private static async Task<string> ReadHttpResponseHeadersAsync(NetworkStream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (sb.Length < 4096)
        {
            int n;
            try { n = await s.ReadAsync(one.AsMemory(0, 1), cts.Token); }
            catch (OperationCanceledException) { break; }
            if (n == 0) break;
            sb.Append((char)one[0]);
            if (sb.Length >= 4 && sb[^1] == '\n' && sb[^2] == '\r' && sb[^3] == '\n' && sb[^4] == '\r')
                break;
        }
        return sb.ToString();
    }

    /// <summary>A minimal loopback TCP echo server used as an allowlisted CONNECT target.</summary>
    private sealed class EchoServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(LoopAsync);
        }

        // Connect by the loopback literal; that is also what we allowlist, so host-matching is exercised.
        public string Host => "127.0.0.1";
        public int Port { get; }

        private async Task LoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient c = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (c)
                        {
                            NetworkStream ns = c.GetStream();
                            var buf = new byte[1024];
                            int n;
                            while ((n = await ns.ReadAsync(buf, _cts.Token)) > 0)
                                await ns.WriteAsync(buf.AsMemory(0, n), _cts.Token);
                        }
                    });
                }
            }
            catch { /* shutting down */ }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }
}
