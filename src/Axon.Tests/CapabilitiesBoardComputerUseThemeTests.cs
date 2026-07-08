using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers Workstream B1's second half: <see cref="CapabilitiesBoard.ThemeOf"/> gaining a dedicated
/// "computer-use" bucket for the UIA actuation tools (ui_click/ui_set_text/ui_toggle/ui_select/ui_invoke_menu),
/// which previously fell into the generic "files" catch-all — hiding a headline capability. Proves every actual
/// <c>ui_*</c> tool name (verified against <c>UiaActionTools.cs</c>) maps to the new theme, and that unrelated
/// tools (including ones whose name merely CONTAINS the substring "ui", like "build_ui_report") are untouched.
/// </summary>
public sealed class CapabilitiesBoardComputerUseThemeTests
{
    [Theory]
    [InlineData("ui_click")]
    [InlineData("ui_set_text")]
    [InlineData("ui_toggle")]
    [InlineData("ui_select")]
    [InlineData("ui_invoke_menu")]
    public void ThemeOf_MapsEveryUiaActuationTool_ToComputerTheme(string toolName)
    {
        Assert.Equal("computer", CapabilitiesBoard.ThemeOf(toolName));
    }

    [Theory]
    [InlineData("delegate_build", "build")]      // "build" contains "ui" as a bare substring — must NOT match
    [InlineData("build_ui_report", "build")]     // "ui" appears mid-word, not as a "ui_" tool-name prefix
    [InlineData("read_screen_text", "see")]      // perception (not actuation) — stays in "see", unaffected
    [InlineData("look_at_screen", "see")]
    public void ThemeOf_UnrelatedTools_AreNotCapturedByTheComputerBucket(string toolName, string expectedTheme)
    {
        Assert.Equal(expectedTheme, CapabilitiesBoard.ThemeOf(toolName));
    }

    [Fact]
    public void Build_HonestlyDescribesComputerUseAsGated_WhenARegisteredUiToolIsPresent()
    {
        var tools = new[] { Tool("ui_click"), Tool("show_view") };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>());

        Assert.Contains("Control your computer", html);
        Assert.Contains("security review", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("setting", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_OmitsComputerSection_WhenNoUiToolsRegistered()
    {
        var tools = new[] { Tool("show_view") };
        string html = CapabilitiesBoard.Build(tools, Array.Empty<string>());

        Assert.DoesNotContain("Control your computer", html);
    }

    private static Axon.Core.ToolDescriptor Tool(string name) => new(
        Name: name, Description: "test", InputSchema: System.Text.Json.JsonDocument.Parse("{}").RootElement,
        Tier: Axon.Core.ToolTier.ReadOnlyPerception, Scope: Axon.Core.CapabilityScope.ReadOnly());
}
