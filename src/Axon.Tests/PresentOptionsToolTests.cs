using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the <see cref="PresentOptionsTool"/> (the disambiguation primitive): it parses the prompt + options,
/// fires the show-callback with them, returns a numbered listing (so the model can map a later spoken pick), caps
/// the count, rejects a degenerate single option, and stays benign (no §12 gate). Pure + offline.
/// </summary>
public sealed class PresentOptionsToolTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public async Task Shows_Options_AndReturnsNumberedListing()
    {
        OptionsPayload? shown = null;
        var tool = new PresentOptionsTool(p => shown = p);

        var res = await tool.ExecuteAsync("u1", Json("""
            { "prompt": "Which one?", "options": [ {"label":"Jaago","detail":"Lifafa"}, {"label":"Mahive"} ] }
        """));

        Assert.False(res.IsError);
        Assert.NotNull(shown);
        Assert.Equal("Which one?", shown!.Prompt);
        Assert.Equal(2, shown.Options.Count);
        Assert.Equal("Jaago", shown.Options[0].Label);
        Assert.Equal("Lifafa", shown.Options[0].Detail);
        Assert.Contains("1) Jaago", res.Content);
        Assert.Contains("2) Mahive", res.Content);
    }

    [Fact]
    public async Task Rejects_FewerThanTwoOptions_AndDoesNotShow()
    {
        bool shown = false;
        var tool = new PresentOptionsTool(_ => shown = true);

        var res = await tool.ExecuteAsync("u1", Json("""{ "prompt": "x", "options": [ {"label":"only one"} ] }"""));

        Assert.True(res.IsError);
        Assert.False(shown); // never surfaced a one-option "choice"
    }

    [Fact]
    public async Task Caps_At_Six_Options()
    {
        OptionsPayload? shown = null;
        var tool = new PresentOptionsTool(p => shown = p);

        var res = await tool.ExecuteAsync("u1", Json("""
            { "prompt": "pick", "options": [ {"label":"1"},{"label":"2"},{"label":"3"},{"label":"4"},{"label":"5"},{"label":"6"},{"label":"7"},{"label":"8"} ] }
        """));

        Assert.False(res.IsError);
        Assert.Equal(6, shown!.Options.Count);
    }

    [Fact]
    public void Is_Benign_NoGate_NoMoney()
    {
        var tool = new PresentOptionsTool(_ => { });
        Assert.False(tool.Descriptor.Scope.IsDangerous);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.Equal(PresentOptionsTool.ToolName, tool.Descriptor.Name);
    }
}
