using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the W8 terminal-theme plumbing: <see cref="BoardSpec"/> accepting <c>"terminal"</c>,
/// and <see cref="CanvasTemplateSpec.ThemeClass"/>'s tri-state resolution (spec-explicit theme
/// always wins; an unthemed board falls back to the process-wide global preference; an invalid
/// theme value falls back too). Deliberately does NOT touch
/// <see cref="CanvasTemplateSpec.DefaultBoardTheme"/> except in short, try/finally-guarded
/// blocks — it is a process-wide static also mutated by the pre-existing
/// <c>CanvasTemplateSpecEmbedTests</c>, and xUnit runs different test classes concurrently by
/// default, so most cases here exercise the EXPLICIT-theme path (which never consults the
/// global default) to stay race-free.
/// </summary>
public sealed class CanvasTemplateTerminalThemeTests
{
    // ── BoardSpec validation ─────────────────────────────────────────────────────

    [Fact]
    public void BoardSpec_Theme_Terminal_IsValid()
    {
        var r = BoardSpec.Validate(
            """{"v":2,"title":"T","theme":"terminal","body":[{"t":"text","content":"x"}]}""");
        Assert.True(r.Ok, string.Join("; ", r.Errors));
    }

    [Fact]
    public void BoardSpec_Theme_StillRejectsUnknownValues_TerminalDidNotWidenTheGate()
    {
        var r = BoardSpec.Validate(
            """{"v":2,"title":"T","theme":"neon","body":[{"t":"text","content":"x"}]}""");
        Assert.False(r.Ok);
        Assert.Contains(r.Errors, e => e.Contains("theme") && e.Contains("neon"));
    }

    // ── ThemeClass: explicit theme always wins (no shared-state dependency) ────────

    [Fact]
    public void ThemeClass_ExplicitTerminal_AlwaysMapsToTerminalClass()
    {
        Assert.Equal("ax-theme-terminal", CanvasTemplateSpec.ThemeClass("""{"theme":"terminal"}"""));
    }

    [Fact]
    public void ThemeClass_ExplicitOps_AlwaysMapsToOpsClass()
    {
        Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"theme":"ops"}"""));
    }

    [Fact]
    public void ThemeClass_ExplicitHud_AlwaysMapsToHudClass()
    {
        Assert.Equal("ax-theme-hud", CanvasTemplateSpec.ThemeClass("""{"theme":"hud"}"""));
    }

    [Fact]
    public void BuildSpec_TerminalTheme_StampsBodyClass()
    {
        string doc = CanvasTemplateSpec.BuildSpec(
            "T", """{"v":2,"title":"T","theme":"terminal","body":[{"t":"text","content":"x"}]}""", "board");
        Assert.Contains("<body class=\"ax-theme-terminal\">", doc, StringComparison.Ordinal);
    }

    // ── ThemeClass: global-default fallback (tri-state) — short try/finally windows ─

    [Fact]
    public void ThemeClass_UnthemedBoard_FallsBackToGlobalDefault_Terminal()
    {
        string saved = CanvasTemplateSpec.DefaultBoardTheme;
        try
        {
            CanvasTemplateSpec.DefaultBoardTheme = "terminal";
            Assert.Equal("ax-theme-terminal", CanvasTemplateSpec.ThemeClass("""{"title":"T"}"""));
            // Explicit theme still wins even when the global default is terminal.
            Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"theme":"ops"}"""));
        }
        finally { CanvasTemplateSpec.DefaultBoardTheme = saved; }
    }

    [Fact]
    public void ThemeClass_UnthemedBoard_FallsBackToGlobalDefault_Ops()
    {
        string saved = CanvasTemplateSpec.DefaultBoardTheme;
        try
        {
            CanvasTemplateSpec.DefaultBoardTheme = "ops";
            Assert.Equal("ax-theme-ops", CanvasTemplateSpec.ThemeClass("""{"title":"T"}"""));
        }
        finally { CanvasTemplateSpec.DefaultBoardTheme = saved; }
    }

    [Fact]
    public void ThemeClass_UnthemedBoard_FallsBackToGlobalDefault_Hud()
    {
        string saved = CanvasTemplateSpec.DefaultBoardTheme;
        try
        {
            CanvasTemplateSpec.DefaultBoardTheme = "hud";
            Assert.Equal("ax-theme-hud", CanvasTemplateSpec.ThemeClass("""{"title":"T"}"""));
        }
        finally { CanvasTemplateSpec.DefaultBoardTheme = saved; }
    }

    [Fact]
    public void ThemeClass_GarbageGlobalDefault_FallsBackToTerminal()
    {
        string saved = CanvasTemplateSpec.DefaultBoardTheme;
        try
        {
            CanvasTemplateSpec.DefaultBoardTheme = "not-a-real-theme";
            Assert.Equal("ax-theme-terminal", CanvasTemplateSpec.ThemeClass("""{"title":"T"}"""));
        }
        finally { CanvasTemplateSpec.DefaultBoardTheme = saved; }
    }

    // ── Back-compat DefaultThemeIsHud shim (still used by App.xaml.cs call sites) ──

    [Fact]
    public void DefaultThemeIsHud_Setter_MapsToBoardTheme_TrueIsHud_FalseIsOps()
    {
        string saved = CanvasTemplateSpec.DefaultBoardTheme;
        try
        {
            CanvasTemplateSpec.DefaultThemeIsHud = true;
            Assert.Equal("hud", CanvasTemplateSpec.DefaultBoardTheme);
            Assert.True(CanvasTemplateSpec.DefaultThemeIsHud);

            CanvasTemplateSpec.DefaultThemeIsHud = false;
            Assert.Equal("ops", CanvasTemplateSpec.DefaultBoardTheme);
            Assert.False(CanvasTemplateSpec.DefaultThemeIsHud);
        }
        finally { CanvasTemplateSpec.DefaultBoardTheme = saved; }
    }

    [Fact]
    public void DefaultThemeIsHud_Getter_IsFalseForTerminal_NotJustForOps()
    {
        string saved = CanvasTemplateSpec.DefaultBoardTheme;
        try
        {
            CanvasTemplateSpec.DefaultBoardTheme = "terminal";
            Assert.False(CanvasTemplateSpec.DefaultThemeIsHud);
        }
        finally { CanvasTemplateSpec.DefaultBoardTheme = saved; }
    }
}
