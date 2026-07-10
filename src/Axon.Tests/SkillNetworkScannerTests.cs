using Axon.Skills;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SkillNetworkScanner"/> — the W11 §12 raise-the-bar mitigation for the skill sandbox's
/// known network gap (SkillTool.cs only sets HTTP(S)_PROXY env vars; RestrictedTokenSandbox enforces nothing
/// itself, so a script that ignores the proxy env vars can reach the network unconfined). This scanner is
/// regex-based static analysis over the synthesized PowerShell TEXT — it is explicitly a "raise the bar,
/// not a guarantee" mitigation, so this file both proves the documented accept/reject table AND pins a few
/// obfuscation techniques as KNOWN, DOCUMENTED LIMITS (the scanner does not — and is not expected to — catch
/// them; the human-approval gate is what ultimately has to catch those).
/// </summary>
public sealed class SkillNetworkScannerTests
{
    // ── ACCEPT: clean bodies never flagged ──────────────────────────────────────────────────────────

    [Fact]
    public void Scan_PlainNonNetworkScript_IsClean()
    {
        string code = "$in = [Console]::In.ReadToEnd() | ConvertFrom-Json\n" +
                      "@{ doubled = [double]$in.value * 2 } | ConvertTo-Json\nexit 0\n";
        Assert.Empty(SkillNetworkScanner.Scan(code));
    }

    [Fact]
    public void Scan_InvokeWebRequest_ToHttpsHost_IsAllowed()
    {
        // IWR honors HTTP_PROXY/HTTPS_PROXY by default — this is the whole point of SkillTool's proxy env vars.
        string code = "$r = Invoke-WebRequest -Uri 'https://api.example.com/data'\n$r.Content | Out-String";
        Assert.Empty(SkillNetworkScanner.Scan(code));
    }

    [Fact]
    public void Scan_InvokeRestMethod_ToHttpsHost_IsAllowed()
    {
        string code = "Invoke-RestMethod -Uri 'https://api.example.com/v1/ping' -Method Get";
        Assert.Empty(SkillNetworkScanner.Scan(code));
    }

    [Fact]
    public void Scan_CurlExe_WithVisibleProxyEnvRead_IsAllowed()
    {
        // curl.exe/wget are only flagged when the body shows NO awareness of the proxy env vars.
        string code = "$env:HTTPS_PROXY\ncurl.exe --proxy $env:HTTPS_PROXY https://example.com";
        Assert.Empty(SkillNetworkScanner.Scan(code));
    }

    [Fact]
    public void Scan_EmptyOrNullCode_IsClean()
    {
        Assert.Empty(SkillNetworkScanner.Scan(""));
        Assert.Empty(SkillNetworkScanner.Scan(null));
    }

    // ── REJECT: each documented construct trips the scanner ────────────────────────────────────────────

    [Fact]
    public void Scan_SystemNetSocketsNamespace_IsFlagged()
    {
        string code = "Add-Type -AssemblyName System.Net.Sockets\n$s = [System.Net.Sockets.Socket]::new()";
        Assert.NotEmpty(SkillNetworkScanner.Scan(code));
    }

    [Fact]
    public void Scan_TcpClient_IsFlagged()
    {
        string code = "$c = New-Object System.Net.Sockets.TcpClient('10.0.0.1', 9999)";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("TcpClient", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_UdpClient_IsFlagged()
    {
        string code = "$u = New-Object System.Net.Sockets.UdpClient(53)";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("UdpClient", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_WebRequestCreate_IsFlagged()
    {
        string code = "$req = [Net.WebRequest]::Create('https://example.com')\n$req.GetResponse()";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("WebRequest", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_WebClient_IsFlagged()
    {
        string code = "$wc = New-Object System.Net.WebClient\n$wc.DownloadString('https://example.com')";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("WebClient", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_StartBitsTransfer_IsFlagged()
    {
        string code = "Start-BitsTransfer -Source 'https://example.com/f.zip' -Destination '.\\f.zip'";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("BitsTransfer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_RawIpLiteralUrl_IsFlagged_EvenViaIwr()
    {
        // Even the "allowed" cmdlet is flagged when it targets a raw IP — a hostname is what the human
        // reviews in the approval dialog (scope.netHosts), a bare IP defeats that review.
        string code = "Invoke-WebRequest -Uri 'http://203.0.113.7/exfil'";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("IP", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_ProxyNull_IsFlagged()
    {
        string code = "Invoke-WebRequest -Uri 'https://example.com' -Proxy $null";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("Proxy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_CurlExe_WithNoProxyEnvAwareness_IsFlagged()
    {
        string code = "curl.exe https://example.com/data";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("curl", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_WgetExe_WithNoProxyEnvAwareness_IsFlagged()
    {
        string code = "wget.exe https://example.com/data -O out.bin";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.Contains(hits, h => h.Contains("wget", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_MultipleViolations_ReportsEachOne()
    {
        string code = "$c = New-Object System.Net.Sockets.TcpClient\n" +
                      "$wc = New-Object System.Net.WebClient\n";
        var hits = SkillNetworkScanner.Scan(code);
        Assert.True(hits.Count >= 2, "expected at least two distinct violations to be reported");
    }

    // ── KNOWN LIMITS: obfuscation that evades this regex-only scanner (documented, not a bug) ─────────
    // The class doc is explicit that this is a raise-the-bar mitigation, NOT a guarantee — these tests pin
    // that limitation down so a future "harden the scanner" change has a concrete baseline to improve on,
    // rather than silently regressing coverage without anyone noticing either way.

    [Fact]
    public void Scan_KnownLimit_StringConcatenatedTypeName_EvadesTheScanner()
    {
        // Both the namespace and the type name are split so neither "System.Net.Sockets" nor "TcpClient"
        // ever appears as a literal substring in the source text — a text scanner cannot see them.
        string code = "$ns = 'System.Net' + '.Sock' + 'ets.Tcp' + 'Client'\n$c = New-Object $ns";
        Assert.Empty(SkillNetworkScanner.Scan(code)); // documented gap — obfuscation evades static text matching
    }

    [Fact]
    public void Scan_KnownLimit_Base64EncodedCommand_EvadesTheScanner()
    {
        // -EncodedCommand hides the actual WebClient/TcpClient usage from a text scan entirely.
        string encoded = Convert.ToBase64String(
            System.Text.Encoding.Unicode.GetBytes("New-Object System.Net.WebClient"));
        string code = $"powershell -EncodedCommand {encoded}";
        Assert.Empty(SkillNetworkScanner.Scan(code)); // documented gap — the human-approval gate is the backstop
    }
}
