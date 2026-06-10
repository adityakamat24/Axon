using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the productionization round's PURE pieces: <see cref="KeyFormat"/> (soft onboarding validation —
/// warn, never block) and <see cref="CapabilitiesBoard"/> (the self-documenting "what can you do" board built
/// from the LIVE tool registry).
/// </summary>
public sealed class ProductionPolishTests
{
    [Theory]
    [InlineData(null, KeyFormat.Verdict.Empty)]
    [InlineData("  ", KeyFormat.Verdict.Empty)]
    [InlineData("sk-ant-api03-abcdefghij1234567890", KeyFormat.Verdict.LooksRight)]
    [InlineData("sk-proj-openai-key-shape-here-123", KeyFormat.Verdict.LooksWrong)] // OpenAI-shaped
    [InlineData("nonsense", KeyFormat.Verdict.LooksWrong)]
    public void KeyFormat_Anthropic_FlagsOnlyTheObviouslyWrong(string? key, KeyFormat.Verdict expected)
    {
        Assert.Equal(expected, KeyFormat.Anthropic(key));
    }

    [Fact]
    public void KeyFormat_VoiceKeys_RejectTheAnthropicKeyPastedInTheWrongBox()
    {
        // The classic onboarding mistake: same key pasted everywhere.
        Assert.Equal(KeyFormat.Verdict.LooksWrong, KeyFormat.ElevenLabs("sk-ant-api03-abcdefghij1234567890"));
        Assert.Equal(KeyFormat.Verdict.LooksWrong, KeyFormat.AssemblyAi("sk-ant-api03-abcdefghij1234567890"));
        Assert.Equal(KeyFormat.Verdict.LooksRight, KeyFormat.ElevenLabs("a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5"));
        Assert.Equal(KeyFormat.Verdict.LooksRight, KeyFormat.AssemblyAi("a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5"));
    }

    private static ToolDescriptor Tool(string name) => new(
        name, "d", System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone(),
        ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly());

    [Fact]
    public void CapabilitiesBoard_GroupsByTheme_TappableExamples_AndHonestDisabledNotes()
    {
        var tools = new[]
        {
            Tool("web_search"), Tool("read_url"),                  // web
            Tool("show_view"), Tool("show_board"),                  // show
            Tool("look_at_screen"),                                 // see
            Tool("set_reminder"),                                   // time
            Tool("recall_episode"), Tool("remember_fact"),          // memory
            Tool("delegate_build"),                                 // build
            Tool("show_activity"),                                  // trust
            Tool("write_file"),                                     // files
        };
        string html = CapabilitiesBoard.Build(tools, new[] { "PowerShell (off in Settings)" });

        Assert.Contains("Search &amp; read the web", html);
        Assert.Contains("Show things beautifully", html);
        Assert.Contains("See your screen", html);
        Assert.Contains("Know you &amp; your history", html);
        Assert.Contains("Build software for you", html);
        Assert.Contains("data-ask=", html);                          // tappable example chips
        Assert.Contains("11 abilities", html);
        Assert.Contains("PowerShell (off in Settings)", html);       // honest about what's off
        Assert.DoesNotContain("Control your music", html);           // no Spotify tools registered => not advertised
        // design-v3: sections with caps labels, list rows, not card grids
        Assert.Contains("ax-section-label", html);                   // floating caps labels
        Assert.Contains("ax-action", html);                          // action chips
        Assert.DoesNotContain("ax-grid", html);                      // no card-per-tool grid
    }

    [Theory]
    [InlineData("look_at_screen", "see")]
    [InlineData("web_search", "web")]
    [InlineData("show_view", "show")]
    [InlineData("spotify_play", "music")]
    [InlineData("set_reminder", "time")]
    [InlineData("set_watcher", "watch")]
    [InlineData("recall_episode", "memory")]
    [InlineData("delegate_build", "build")]
    [InlineData("create_skill", "skills")]
    [InlineData("show_activity", "trust")]
    [InlineData("move_file", "files")]
    public void CapabilitiesBoard_ThemeHeuristics_RouteToolsSensibly(string tool, string theme)
    {
        Assert.Equal(theme, CapabilitiesBoard.ThemeOf(tool));
    }
}
