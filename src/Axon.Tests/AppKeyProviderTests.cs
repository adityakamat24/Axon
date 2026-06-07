using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="DpapiAppKeyProvider"/>: first use generates + persists a 32-byte key,
/// a second provider over the same directory returns the identical key, the on-disk file is
/// DPAPI ciphertext (not the raw key), and callers receive defensive copies.
/// </summary>
public sealed class AppKeyProviderTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "axon-appkey-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanUp(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void FirstUse_Generates32ByteKey_AndPersistsFile()
    {
        var dir = NewTempDir();
        try
        {
            var provider = new DpapiAppKeyProvider(dir);

            var key = provider.GetAuditHmacKey();

            Assert.Equal(32, key.Length);
            Assert.True(File.Exists(Path.Combine(dir, "app.key")), "app.key should be written on first use.");
            // A real CSPRNG key is not all-zero.
            Assert.Contains(key, b => b != 0);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void SecondProvider_SameDir_ReturnsSameKey()
    {
        var dir = NewTempDir();
        try
        {
            var first = new DpapiAppKeyProvider(dir).GetAuditHmacKey();
            // Fresh provider instance, same directory ⇒ must read back the persisted key.
            var second = new DpapiAppKeyProvider(dir).GetAuditHmacKey();

            Assert.Equal(first, second);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void OnDiskKeyFile_IsNotTheRawKey()
    {
        var dir = NewTempDir();
        try
        {
            var provider = new DpapiAppKeyProvider(dir);
            var key = provider.GetAuditHmacKey();

            var onDisk = File.ReadAllBytes(Path.Combine(dir, "app.key"));

            // DPAPI ciphertext is longer than the 32-byte payload and must not equal it.
            Assert.NotEqual(key, onDisk);
            Assert.True(onDisk.Length > key.Length, "DPAPI blob should be larger than the raw key.");
            // The raw key bytes must not appear as a contiguous run inside the protected blob.
            Assert.False(ContainsSubsequence(onDisk, key), "Raw key must not be present in the on-disk blob.");
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void RepeatedCalls_SameInstance_AreStable()
    {
        var dir = NewTempDir();
        try
        {
            var provider = new DpapiAppKeyProvider(dir);

            var a = provider.GetAuditHmacKey();
            var b = provider.GetAuditHmacKey();

            Assert.Equal(a, b);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void GetAuditHmacKey_ReturnsDefensiveCopy()
    {
        var dir = NewTempDir();
        try
        {
            var provider = new DpapiAppKeyProvider(dir);

            var first = provider.GetAuditHmacKey();
            // Mutating the returned array must not corrupt the cached master key.
            first[0] ^= 0xFF;
            var second = provider.GetAuditHmacKey();

            Assert.NotEqual(first, second);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Constructor_RejectsEmptyDirectory()
    {
        Assert.Throws<ArgumentException>(() => new DpapiAppKeyProvider(""));
        Assert.Throws<ArgumentException>(() => new DpapiAppKeyProvider("   "));
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
            return false;

        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return true;
        }
        return false;
    }
}
