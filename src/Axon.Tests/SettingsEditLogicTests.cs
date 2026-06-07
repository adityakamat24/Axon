using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the pure, WPF-free settings helpers (Batch 6): the secret-clobber guard, write-roots parsing,
/// corrupt-backup naming, and the hotkey description (which must mirror App.GetHotkeyDescription). Fully offline.
/// </summary>
public sealed class SettingsEditLogicTests
{
    private const string Placeholder = "••••••••";

    [Fact]
    public void SecretEdit_Placeholder_KeepsExistingKey()
    {
        Assert.Equal("sk-real-key", SecretEdit.Resolve(Placeholder, Placeholder, "sk-real-key"));
    }

    [Fact]
    public void SecretEdit_NewValue_StoredTrimmed()
    {
        Assert.Equal("sk-new", SecretEdit.Resolve("  sk-new  ", Placeholder, "sk-old"));
    }

    [Fact]
    public void SecretEdit_EmptyBox_ClearsKey()
    {
        Assert.Equal("", SecretEdit.Resolve("", Placeholder, "sk-old"));
    }

    [Fact]
    public void SecretEdit_NoExistingAndPlaceholder_StaysEmpty()
    {
        Assert.Equal("", SecretEdit.Resolve(Placeholder, Placeholder, ""));
    }

    [Fact]
    public void SecretEdit_OrdinalComparison_CaseChangeIsARealEdit()
    {
        // A value differing from the placeholder (here a plainly different string) is treated as a real edit.
        Assert.Equal("ABC", SecretEdit.Resolve("ABC", Placeholder, "sk-old"));
    }

    [Theory]
    [InlineData("•••••••")]      // a stray backspace left 7 bullets
    [InlineData("•••••••••")]    // an accidental extra bullet
    [InlineData("•")]            // mostly deleted
    public void SecretEdit_PartialBulletEdit_KeepsExistingKey_NeverStoresBullets(string boxText)
    {
        // A box still holding ONLY bullet characters must NEVER be persisted as the real key.
        Assert.Equal("sk-real", SecretEdit.Resolve(boxText, Placeholder, "sk-real"));
    }

    [Fact]
    public void SplitWriteRoots_SplitsTrimsAndDropsBlanks()
    {
        var roots = SettingsParse.SplitWriteRoots("C:\\a\r\nD:\\b\n  \nE:\\c");
        Assert.Equal(new[] { "C:\\a", "D:\\b", "E:\\c" }, roots);
    }

    [Fact]
    public void SplitWriteRoots_NullOrWhitespace_Empty()
    {
        Assert.Empty(SettingsParse.SplitWriteRoots(null));
        Assert.Empty(SettingsParse.SplitWriteRoots("   \r\n  "));
    }

    [Fact]
    public void SplitWriteRoots_SingleRoot_OneElement()
    {
        Assert.Equal(new[] { "D:\\dev" }, SettingsParse.SplitWriteRoots("D:\\dev"));
    }

    [Fact]
    public void CorruptBackup_NamesByUtcStamp_InSameDirectory()
    {
        string path = Path.Combine("C:", "Users", "x", "AppData", "Roaming", "Axon", "settings.json");
        var when = new DateTime(2026, 6, 2, 13, 45, 7, 123, DateTimeKind.Utc);
        string backup = CorruptBackup.BackupPathFor(path, when);
        Assert.EndsWith("settings.corrupt-20260602-134507123.json", backup);
        Assert.Equal(Path.GetDirectoryName(path), Path.GetDirectoryName(backup));
    }

    [Theory]
    // Mirrors App.GetHotkeyDescription EXACTLY — modifier order is Shift, Ctrl, Alt, Win (so "Ctrl+Shift" prints "Shift+Ctrl").
    [InlineData(0x0002u | 0x0004u, 0x20u, "Shift+Ctrl+Space")]
    [InlineData(0x0002u, 0x20u, "Ctrl+Space")]
    [InlineData(0x0002u | 0x0004u, 0x41u, "Shift+Ctrl+Key(0x41)")]
    [InlineData(0x0008u, 0x20u, "Win+Space")]
    public void Hotkey_Describe_MirrorsAppFormat(uint mods, uint vk, string expected)
    {
        Assert.Equal(expected, SettingsHotkey.Describe(mods, vk));
    }
}
