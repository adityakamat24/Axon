using System.Security.Cryptography.X509Certificates;
using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the self-signed LAN certificate authority — the cert must satisfy Apple's trust rules (SAN with the
/// LAN IP, serverAuth EKU, ≤825-day validity, CA:TRUE on the root) and chain leaf→CA, or iOS silently refuses
/// the HTTPS handshake. All offline; certs are minted into a temp dir and cleaned up.
/// </summary>
public sealed class LanCertAuthorityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "axon-ca-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Ca_IsAProperRoot_AndLeafMeetsAppleTrustRules()
    {
        var ca = new LanCertAuthority(_dir);
        using X509Certificate2 root = ca.EnsureCa();

        var bc = root.Extensions.OfType<X509BasicConstraintsExtension>().First();
        Assert.True(bc.CertificateAuthority); // CA:TRUE — iOS only shows the trust toggle for a CA

        using X509Certificate2? leaf = ca.EnsureLeaf(new[] { "192.168.1.50" });
        Assert.NotNull(leaf);
        Assert.True(leaf!.HasPrivateKey); // CopyWithPrivateKey ran — Kestrel TLS needs the key

        // SAN must carry the LAN IP (CN alone fails on iOS) + the DNS name.
        string san = leaf.Extensions.First(e => e.Oid?.Value == "2.5.29.17").Format(false);
        Assert.Contains("192.168.1.50", san);
        Assert.Contains("axon.local", san);

        // serverAuth EKU.
        var eku = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().First();
        Assert.Contains(eku.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>(), o => o.Value == "1.3.6.1.5.5.7.3.1");

        // Validity within Apple's 825-day cap, and ≥2048-bit RSA.
        Assert.True((leaf.NotAfter - leaf.NotBefore).TotalDays <= 825);
        using var rsa = leaf.GetRSAPublicKey();
        Assert.True(rsa!.KeySize >= 2048);

        // Leaf chains to the CA (CA supplied as a custom trust anchor — mirrors the phone trusting the CA).
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        Assert.True(chain.Build(leaf), "leaf must chain to the Axon CA");
    }

    [Fact]
    public void Leaf_ReMintsWhenIpChanges_AndReusesWhenCovered()
    {
        var ca = new LanCertAuthority(_dir);
        using X509Certificate2? a = ca.EnsureLeaf(new[] { "192.168.1.50" });
        using X509Certificate2? sameIp = ca.EnsureLeaf(new[] { "192.168.1.50" });
        Assert.Equal(a!.Thumbprint, sameIp!.Thumbprint); // covered ⇒ reused (no churn)

        using X509Certificate2? newIp = ca.EnsureLeaf(new[] { "10.0.0.9" });
        Assert.NotEqual(a.Thumbprint, newIp!.Thumbprint);  // IP changed ⇒ re-minted
        Assert.Contains("10.0.0.9", newIp.Extensions.First(e => e.Oid?.Value == "2.5.29.17").Format(false));
    }

    [Fact]
    public void CaCer_IsPublicOnlyDer_AndMobileConfigWrapsTheRoot()
    {
        var ca = new LanCertAuthority(_dir);
        byte[] der = ca.CaCerBytes;
        Assert.NotEmpty(der);
        using var fromDer = new X509Certificate2(der);
        Assert.False(fromDer.HasPrivateKey); // the served CA must NEVER carry the private key

        string mc = ca.BuildMobileConfig();
        Assert.Contains("com.apple.security.root", mc);
        Assert.Contains(Convert.ToBase64String(der), mc);
    }
}
