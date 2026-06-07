using System.Security.Cryptography;

namespace Axon.Core;

/// <summary>
/// Supplies the application-wide HMAC key used to seal the append-only audit log and the
/// hard spend cap (AXON_PRD.md §12 layers 3 + 6). The key never leaves the local machine
/// and is stored DPAPI-protected so a stolen settings folder cannot replay the audit chain.
/// </summary>
public interface IAppKeyProvider
{
    /// <summary>Returns the 32-byte plaintext HMAC key, generating + persisting it on first use.</summary>
    byte[] GetAuditHmacKey();
}

/// <summary>
/// File-backed <see cref="IAppKeyProvider"/>. On first use it generates 32 cryptographically
/// random bytes, DPAPI-Protects them (CurrentUser scope), and writes the ciphertext to
/// %APPDATA%\Axon\app.key. On subsequent use it reads + unprotects that file. The plaintext
/// key is held only transiently and a defensive copy is handed to each caller.
/// </summary>
public sealed class DpapiAppKeyProvider : IAppKeyProvider
{
    private const int KeySizeBytes = 32;
    private const string KeyFileName = "app.key";

    private readonly string _keyFilePath;
    private readonly object _gate = new();
    private byte[]? _cachedKey;

    /// <summary>Uses the default %APPDATA%\Axon directory.</summary>
    public DpapiAppKeyProvider()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Axon"))
    {
    }

    /// <param name="directory">Override directory for the key file (used by tests).</param>
    public DpapiAppKeyProvider(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Directory must be a non-empty path.", nameof(directory));

        _keyFilePath = Path.Combine(directory, KeyFileName);
    }

    public byte[] GetAuditHmacKey()
    {
        lock (_gate)
        {
            _cachedKey ??= LoadOrCreate();
            // Hand callers a defensive copy so they cannot mutate the cached master key.
            return (byte[])_cachedKey.Clone();
        }
    }

    private byte[] LoadOrCreate()
    {
        if (File.Exists(_keyFilePath))
        {
            var protectedBytes = File.ReadAllBytes(_keyFilePath);
            var key = ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            if (key.Length != KeySizeBytes)
                throw new CryptographicException($"Audit HMAC key at '{_keyFilePath}' is {key.Length} bytes; expected {KeySizeBytes}.");
            return key;
        }

        var fresh = RandomNumberGenerator.GetBytes(KeySizeBytes);
        var sealedBytes = ProtectedData.Protect(fresh, optionalEntropy: null, DataProtectionScope.CurrentUser);

        Directory.CreateDirectory(Path.GetDirectoryName(_keyFilePath)!);
        // Write atomically: stage to a temp file in the same directory, then move into place.
        var tempPath = _keyFilePath + ".tmp";
        File.WriteAllBytes(tempPath, sealedBytes);
        File.Move(tempPath, _keyFilePath, overwrite: true);

        return fresh;
    }
}
