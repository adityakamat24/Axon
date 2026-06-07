using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Axon.Core;

namespace Axon;

/// <summary>
/// Mints + persists a tiny LOCAL certificate authority so Axon's phone companion can serve TRUSTED HTTPS on the
/// LAN — the secure context iOS/Android require before they'll expose the mic or allow Web Push. Per Apple's
/// rules (verified): a self-signed LEAF can't be trusted, only a ROOT CA can, so we mint a CA + a CA-signed leaf.
/// The phone installs+trusts the CA's .cer ONCE; the leaf (which carries the LAN IP in its SAN) re-mints
/// automatically when the IP changes — no re-trusting. Pure in-box .NET 8 crypto (no OpenSSL/mkcert). Keys live
/// DPAPI-protected under %APPDATA%\Axon\certs. Entirely best-effort: any failure ⇒ null ⇒ the server stays HTTP.
/// </summary>
public sealed class LanCertAuthority
{
    private const int MaxValidityDays = 820;   // under Apple's 825-day cap
    private const string CaSubject = "CN=Axon Local CA";
    private const string LeafDns = "axon.local";

    private readonly string _dir;
    private X509Certificate2? _ca;

    public LanCertAuthority(string? certDir = null)
    {
        _dir = certDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "certs");
    }

    /// <summary>The CA public certificate in DER form — served to the phone for install (never the private key).</summary>
    public byte[] CaCerBytes => EnsureCa().Export(X509ContentType.Cert);

    /// <summary>Loads the persisted root CA, or mints + persists a fresh one.</summary>
    public X509Certificate2 EnsureCa()
    {
        if (_ca is not null) return _ca;
        Directory.CreateDirectory(_dir);
        string caPath = Path.Combine(_dir, "ca.pfx");
        if (File.Exists(caPath))
        {
            try
            {
                byte[] pfx = Unprotect(File.ReadAllBytes(caPath));
                _ca = new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.EphemeralKeySet);
                if (_ca.NotAfter > DateTime.Now.AddDays(14)) return _ca; // still good
                _ca = null; // near expiry — re-mint (one-time re-trust on the phone)
            }
            catch { _ca = null; }
        }

        using RSA key = RSA.Create(2048);
        var req = new CertificateRequest(CaSubject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, false, 0, critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-5); // skew tolerance
        _ca = req.CreateSelfSigned(now, now.AddDays(MaxValidityDays));

        try
        {
            File.WriteAllBytes(caPath, Protect(_ca.Export(X509ContentType.Pkcs12)));
            File.WriteAllBytes(Path.Combine(_dir, "ca.cer"), _ca.Export(X509ContentType.Cert));
            Logger.Log("[LanHttps] minted local root CA");
        }
        catch (Exception ex) { Logger.Log($"[LanHttps] CA persist failed (in-memory only): {ex.Message}"); }
        return _ca;
    }

    /// <summary>
    /// Returns a CA-signed leaf whose SAN covers <paramref name="lanIps"/> (re-minting if the persisted leaf
    /// doesn't), ready for Kestrel UseHttps. Null on any failure (server falls back to HTTP-only).
    /// </summary>
    public X509Certificate2? EnsureLeaf(IReadOnlyList<string> lanIps)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            string leafPath = Path.Combine(_dir, "leaf.pfx");
            if (File.Exists(leafPath))
            {
                try
                {
                    var existing = LoadForTls(Unprotect(File.ReadAllBytes(leafPath)));
                    if (existing.NotAfter > DateTime.Now.AddDays(14) && SanCoversAll(existing, lanIps) && existing.HasPrivateKey)
                        return existing;
                }
                catch { /* fall through to re-mint */ }
            }

            X509Certificate2 ca = EnsureCa();
            using RSA leafKey = RSA.Create(2048);
            var req = new CertificateRequest($"CN={LeafDns}", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // serverAuth
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(LeafDns);
            foreach (string ip in lanIps)
                if (IPAddress.TryParse(ip, out IPAddress? addr))
                    san.AddIpAddress(addr);
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());

            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-5);
            DateTimeOffset notAfter = now.AddDays(MaxValidityDays);
            if (notAfter > ca.NotAfter) notAfter = new DateTimeOffset(ca.NotAfter); // leaf can't outlive its CA
            byte[] serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F; // positive
            using X509Certificate2 pub = req.Create(ca, now, notAfter, serial);
            using X509Certificate2 leaf = pub.CopyWithPrivateKey(leafKey); // Create() is public-only; TLS needs the key
            byte[] leafPfx = leaf.Export(X509ContentType.Pkcs12);

            try { File.WriteAllBytes(leafPath, Protect(leafPfx)); }
            catch (Exception ex) { Logger.Log($"[LanHttps] leaf persist failed (in-memory only): {ex.Message}"); }
            Logger.Log($"[LanHttps] minted leaf cert for {string.Join(", ", lanIps)}");
            // Re-import through PFX with a PERSISTABLE key — an EphemeralKeySet/in-memory CNG key cannot be used
            // by Windows SChannel for server TLS (the handshake silently fails). This is the load that works.
            return LoadForTls(leafPfx);
        }
        catch (Exception ex)
        {
            Logger.Error($"[LanHttps] cert generation failed — serving HTTP only: {ex.Message}");
            return null;
        }
    }

    /// <summary>A .mobileconfig profile wrapping the CA — one Safari tap to install on iOS (still needs the trust toggle).</summary>
    public string BuildMobileConfig()
    {
        string caB64 = Convert.ToBase64String(CaCerBytes);
        string uuid1 = Guid.NewGuid().ToString().ToUpperInvariant();
        string uuid2 = Guid.NewGuid().ToString().ToUpperInvariant();
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.Append("<plist version=\"1.0\"><dict>");
        sb.Append("<key>PayloadContent</key><array><dict>");
        sb.Append("<key>PayloadCertificateFileName</key><string>AxonLocalCA.cer</string>");
        sb.Append("<key>PayloadContent</key><data>").Append(caB64).Append("</data>");
        sb.Append("<key>PayloadType</key><string>com.apple.security.root</string>");
        sb.Append("<key>PayloadIdentifier</key><string>com.axon.localca.cert</string>");
        sb.Append("<key>PayloadUUID</key><string>").Append(uuid2).Append("</string>");
        sb.Append("<key>PayloadVersion</key><integer>1</integer>");
        sb.Append("<key>PayloadDisplayName</key><string>Axon Local CA</string>");
        sb.Append("</dict></array>");
        sb.Append("<key>PayloadDisplayName</key><string>Axon Local CA</string>");
        sb.Append("<key>PayloadIdentifier</key><string>com.axon.localca</string>");
        sb.Append("<key>PayloadType</key><string>Configuration</string>");
        sb.Append("<key>PayloadUUID</key><string>").Append(uuid1).Append("</string>");
        sb.Append("<key>PayloadVersion</key><integer>1</integer>");
        sb.Append("</dict></plist>");
        return sb.ToString();
    }

    /// <summary>Loads a leaf PFX with a key SChannel can use for server TLS (NOT EphemeralKeySet).</summary>
    private static X509Certificate2 LoadForTls(byte[] pfx) =>
        new(pfx, (string?)null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

    private static bool SanCoversAll(X509Certificate2 cert, IReadOnlyList<string> ips)
    {
        // SAN extension OID is 2.5.29.17 (the strongly-typed wrapper is .NET 9+, so read it raw).
        string san = cert.Extensions.FirstOrDefault(e => e.Oid?.Value == "2.5.29.17")?.Format(false) ?? "";
        return ips.Count > 0 && ips.All(ip => san.Contains(ip, StringComparison.OrdinalIgnoreCase));
    }

    // DPAPI at rest, mirroring AppSettings' secret protection (CurrentUser scope).
    private static byte[] Protect(byte[] data) => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
    private static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
}
