using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the generative-artifact tools <see cref="ShowViewTool"/> / <see cref="CloseViewTool"/>: they parse the
/// title + HTML, fire the render-callback (non-null to show, null to close), reject an empty document, and stay
/// benign (no §12 gate — they only DISPLAY HTML the model produced). The WebView2 CanvasWindow itself is live-verified.
/// </summary>
public sealed class ShowViewToolTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public async Task ShowView_RendersHtml_AndIsBenign()
    {
        ViewPayload? shown = null;
        bool called = false;
        var tool = new ShowViewTool(p => { called = true; shown = p; });

        // Benign: read-only, no money, no confirmation.
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.False(tool.Descriptor.Scope.IsDangerous);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
        Assert.Equal(ShowViewTool.ToolName, tool.Descriptor.Name);

        var res = await tool.ExecuteAsync("u1", Json("""
            { "title": "Top news", "html": "<html><body><h1>Hi</h1></body></html>" }
        """));

        Assert.False(res.IsError);
        Assert.True(called);
        Assert.NotNull(shown);
        Assert.Equal("Top news", shown!.Title);
        Assert.Contains("<h1>Hi</h1>", shown.Html);
    }

    [Fact]
    public async Task ShowView_EmptyHtml_IsError_AndDoesNotRender()
    {
        bool called = false;
        var tool = new ShowViewTool(_ => called = true);

        var res = await tool.ExecuteAsync("u1", Json("""{ "title": "x" }"""));

        Assert.True(res.IsError);
        Assert.Contains("html", res.Content);
        Assert.False(called);
    }

    [Fact]
    public async Task ShowView_DefaultsTitle_WhenOmitted()
    {
        ViewPayload? shown = null;
        var tool = new ShowViewTool(p => shown = p);
        var res = await tool.ExecuteAsync("u1", Json("""{ "html": "<p>x</p>" }"""));
        Assert.False(res.IsError);
        Assert.Equal("Axon", shown!.Title);
    }

    [Fact]
    public async Task CloseView_RendersNull_AndIsBenign()
    {
        bool called = false;
        ViewPayload? captured = new ViewPayload("sentinel", "x");
        var tool = new CloseViewTool(p => { called = true; captured = p; });

        Assert.False(tool.Descriptor.Scope.IsDangerous);
        Assert.Equal(CloseViewTool.ToolName, tool.Descriptor.Name);

        var res = await tool.ExecuteAsync("u1", Json("{}"));

        Assert.False(res.IsError);
        Assert.True(called);
        Assert.Null(captured); // null payload => hide the canvas
    }
}
