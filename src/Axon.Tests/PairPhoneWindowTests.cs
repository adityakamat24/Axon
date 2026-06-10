using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline tests for Phase B+C pairing/QR logic:
/// - AppSettings.RemoteHostedShellUrl default
/// - PairPhoneWindow.UseRtcPath() predicate
/// - PairPhoneWindow.BuildRtcQrPayload() pure function
/// - PairPhoneWindow.BuildLanQrPayload() pure function
/// - LAN-vs-RTC selection logic
/// </summary>
public sealed class PairPhoneWindowTests
{
    // ── RemoteHostedShellUrl default ─────────────────────────────────────────

    [Fact]
    public void RemoteHostedShellUrl_DefaultIsEmpty()
    {
        var s = new AppSettings();
        Assert.Equal("", s.RemoteHostedShellUrl);
    }

    [Fact]
    public void RemoteHostedShellUrl_RoundTripsViaSettingsSave()
    {
        // Verifies the property is persisted (not silently dropped by MemberwiseClone/Save).
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"axon-test-{System.Guid.NewGuid()}.json");
        try
        {
            var s = new AppSettings { RemoteHostedShellUrl = "https://axon.example.pages.dev" };
            s.Save(tmp);
            var loaded = AppSettings.Load(tmp);
            Assert.Equal("https://axon.example.pages.dev", loaded.RemoteHostedShellUrl);
        }
        finally
        {
            try { System.IO.File.Delete(tmp); } catch { }
        }
    }

    // ── UseRtcPath predicate ──────────────────────────────────────────────────

    [Fact]
    public void UseRtcPath_BothSet_ReturnsTrue()
    {
        var s = new AppSettings
        {
            RemoteHostedShellUrl = "https://axon.pages.dev",
            RemoteSignalingUrl = "wss://relay.workers.dev",
        };
        Assert.True(PairPhoneWindow.UseRtcPath(s));
    }

    [Fact]
    public void UseRtcPath_OnlyShellSet_ReturnsFalse()
    {
        var s = new AppSettings
        {
            RemoteHostedShellUrl = "https://axon.pages.dev",
            RemoteSignalingUrl = "",
        };
        Assert.False(PairPhoneWindow.UseRtcPath(s));
    }

    [Fact]
    public void UseRtcPath_OnlyRelaySet_ReturnsFalse()
    {
        var s = new AppSettings
        {
            RemoteHostedShellUrl = "",
            RemoteSignalingUrl = "wss://relay.workers.dev",
        };
        Assert.False(PairPhoneWindow.UseRtcPath(s));
    }

    [Fact]
    public void UseRtcPath_NeitherSet_ReturnsFalse()
    {
        var s = new AppSettings
        {
            RemoteHostedShellUrl = "",
            RemoteSignalingUrl = "",
        };
        Assert.False(PairPhoneWindow.UseRtcPath(s));
    }

    [Fact]
    public void UseRtcPath_DefaultSettings_ReturnsFalse()
    {
        // Default AppSettings has empty URLs — LAN path is unchanged out of the box.
        Assert.False(PairPhoneWindow.UseRtcPath(new AppSettings()));
    }

    // ── BuildRtcQrPayload ────────────────────────────────────────────────────

    [Fact]
    public void BuildRtcQrPayload_ContainsAllComponents()
    {
        string shell = "https://axon.pages.dev";
        string code = "ABCDEFGH";
        string relay = "wss://relay.workers.dev";

        string payload = PairPhoneWindow.BuildRtcQrPayload(shell, code, relay);

        // Format: <shell>/?cb=<ticks>#c=<code>&s=<relay> — the ?cb= cache-buster defeats stale
        // PWA caches (a phone re-scanning must always fetch the freshest shell), and the code rides
        // in the #fragment so it never reaches the server.
        Assert.StartsWith("https://axon.pages.dev/?cb=", payload);
        Assert.Contains("#c=ABCDEFGH", payload);
        Assert.Contains("s=wss://relay.workers.dev", payload);
    }

    [Fact]
    public void BuildRtcQrPayload_NormalizesCode_Uppercase()
    {
        string payload = PairPhoneWindow.BuildRtcQrPayload(
            "https://axon.pages.dev", "abcd-efgh", "wss://r.dev");
        // NormalizeCode strips dashes and uppercases
        Assert.Contains("c=ABCDEFGH", payload);
    }

    [Fact]
    public void BuildRtcQrPayload_StripsTrailingSlashFromShell()
    {
        string payload = PairPhoneWindow.BuildRtcQrPayload(
            "https://axon.pages.dev/", "CODE", "wss://r.dev");
        // Should NOT have double slash before the query (trailing slash trimmed, then /?cb=…#…)
        Assert.StartsWith("https://axon.pages.dev/?cb=", payload);
        Assert.DoesNotContain(".dev//", payload);
    }

    [Fact]
    public void BuildRtcQrPayload_HashParamPrefix()
    {
        // The hash fragment must use '#' so the code never reaches the server
        string payload = PairPhoneWindow.BuildRtcQrPayload(
            "https://shell.dev", "XYZ123", "wss://relay.dev");
        Assert.Contains("#c=", payload);
        Assert.DoesNotContain("?c=", payload);
    }

    // ── BuildLanQrPayload ────────────────────────────────────────────────────

    [Fact]
    public void BuildLanQrPayload_ContainsCodeAndOrigin()
    {
        string payload = PairPhoneWindow.BuildLanQrPayload("http://192.168.1.5:8377/", "MYCODE");
        Assert.StartsWith("http://192.168.1.5:8377/", payload);
        Assert.Contains("code=MYCODE", payload);
    }

    [Fact]
    public void BuildLanQrPayload_StripsTrailingSlash()
    {
        string payload = PairPhoneWindow.BuildLanQrPayload("http://192.168.1.5:8377/", "CODE");
        // Should produce .../? not ...//?
        Assert.Contains("/?code=", payload);
        Assert.DoesNotContain("//?code=", payload);
    }
}
