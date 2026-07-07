using Microsoft.Win32;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Tests for <see cref="Axon.StartupRegistration"/> — the "start Axon when I sign in" HKCU Run-key helper. Pure
/// path-formatting is tested directly; the read/write round trip runs against a disposable SCRATCH subkey (never
/// the real <see cref="Axon.StartupRegistration.RunSubKey"/>) so this never touches the test account's actual
/// startup list. The scratch subkey is deleted in a finally block on every test.
/// </summary>
public sealed class StartupRegistrationTests
{
    // ── FormatCommand: pure, no registry access ──────────────────────────────

    [Fact]
    public void FormatCommand_QuotesPathWithSpaces()
    {
        Assert.Equal("\"C:\\Program Files\\Axon\\Axon.exe\"",
            Axon.StartupRegistration.FormatCommand(@"C:\Program Files\Axon\Axon.exe"));
    }

    [Fact]
    public void FormatCommand_IsIdempotent_OnAlreadyQuotedPath()
    {
        Assert.Equal("\"C:\\Axon\\Axon.exe\"",
            Axon.StartupRegistration.FormatCommand("\"C:\\Axon\\Axon.exe\""));
    }

    [Fact]
    public void FormatCommand_TrimsWhitespace()
    {
        Assert.Equal("\"C:\\Axon\\Axon.exe\"",
            Axon.StartupRegistration.FormatCommand("  C:\\Axon\\Axon.exe  "));
    }

    // ── IsEnabled / SetEnabled round trip on a scratch subkey ────────────────

    private const string ScratchSubKey = @"Software\AxonWorktreeTests\StartupRegistrationTests";

    [Fact]
    public void IsEnabled_FalseWhenSubKeyMissing()
    {
        if (!OperatingSystem.IsWindows()) return;
        CleanupScratchKey();
        try
        {
            Assert.False(Axon.StartupRegistration.IsEnabled(subKey: ScratchSubKey));
        }
        finally { CleanupScratchKey(); }
    }

    [Fact]
    public void SetEnabled_True_ThenIsEnabled_ReturnsTrue_AndValueIsQuotedPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        CleanupScratchKey();
        try
        {
            bool ok = Axon.StartupRegistration.SetEnabled(true, @"C:\fake\Axon.exe", subKey: ScratchSubKey);
            Assert.True(ok);
            Assert.True(Axon.StartupRegistration.IsEnabled(subKey: ScratchSubKey));

            using var key = Registry.CurrentUser.OpenSubKey(ScratchSubKey, writable: false);
            Assert.Equal("\"C:\\fake\\Axon.exe\"", key?.GetValue(Axon.StartupRegistration.DefaultValueName));
        }
        finally { CleanupScratchKey(); }
    }

    [Fact]
    public void SetEnabled_False_DeletesValue_IsEnabledReturnsFalse()
    {
        if (!OperatingSystem.IsWindows()) return;
        CleanupScratchKey();
        try
        {
            Axon.StartupRegistration.SetEnabled(true, @"C:\fake\Axon.exe", subKey: ScratchSubKey);
            Assert.True(Axon.StartupRegistration.IsEnabled(subKey: ScratchSubKey));

            bool ok = Axon.StartupRegistration.SetEnabled(false, @"C:\fake\Axon.exe", subKey: ScratchSubKey);
            Assert.True(ok);
            Assert.False(Axon.StartupRegistration.IsEnabled(subKey: ScratchSubKey));
        }
        finally { CleanupScratchKey(); }
    }

    [Fact]
    public void SetEnabled_False_OnAlreadyAbsentValue_StillReturnsTrue()
    {
        // DeleteValue(throwOnMissingValue: false) must not turn a no-op disable into a reported failure.
        if (!OperatingSystem.IsWindows()) return;
        CleanupScratchKey();
        try
        {
            bool ok = Axon.StartupRegistration.SetEnabled(false, @"C:\fake\Axon.exe", subKey: ScratchSubKey);
            Assert.True(ok);
        }
        finally { CleanupScratchKey(); }
    }

    private static void CleanupScratchKey()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(ScratchSubKey, throwOnMissingSubKey: false); } catch { }
    }
}
