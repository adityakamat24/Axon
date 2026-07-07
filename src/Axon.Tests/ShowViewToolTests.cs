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
    public async Task ShowView_CanvasGame_IsAllowed_NotBouncedToSpec()
    {
        ViewPayload? shown = null;
        var tool = new ShowViewTool(p => shown = p);
        var res = await tool.ExecuteAsync("u1", Json("""
            { "title": "Snake", "html": "<canvas id=\"g\" width=\"400\" height=\"400\"></canvas><script>var x=document.getElementById('g').getContext('2d');</script>" }
        """));
        Assert.False(res.IsError); // a bare <canvas> game is a legit interactive app, not a chart
        Assert.NotNull(shown);
        Assert.Contains("<canvas", shown!.Html);
    }

    [Fact]
    public async Task ShowView_ChartJs_IsStillRejected_ToSpec()
    {
        bool called = false;
        var tool = new ShowViewTool(_ => called = true);
        var res = await tool.ExecuteAsync("u1", Json("""
            { "title": "Chart", "html": "<canvas id=\"c\"></canvas><script>new Chart(document.getElementById('c'),{type:'bar'});</script>" }
        """));
        Assert.True(res.IsError);
        Assert.Contains("spec", res.Content);
        Assert.False(called);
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

    [Fact]
    public async Task ShowView_Spec_MissingTitle_TopLevelTitleArg_IsInjected_AndRenders()
    {
        ViewPayload? shown = null;
        var tool = new ShowViewTool(p => shown = p);

        // The spec carries NO top-level title; the caller passed one as the title arg. Previously the spec
        // hard-failed validation ("spec.title must be a non-empty string") BEFORE the title arg was consulted,
        // sending the model into a retry loop that burned its round budget. Now the arg is injected before
        // validation, so it renders on the first try.
        var res = await tool.ExecuteAsync("u1", Json("""
            { "title": "Daily Briefing", "spec": { "v": 2, "body": [ { "t": "text", "md": "hi" } ] } }
        """));

        Assert.False(res.IsError);
        Assert.NotNull(shown);
        Assert.Equal("Daily Briefing", shown!.Title);
    }

    [Fact]
    public async Task ShowView_Spec_NoTitleAnywhere_DefaultsInsteadOfErroring()
    {
        ViewPayload? shown = null;
        var tool = new ShowViewTool(p => shown = p);

        // No title anywhere: must still render (a default heading) rather than reject — the validation-retry
        // loop that helped end the "daily updates" turn in silence is gone.
        var res = await tool.ExecuteAsync("u1", Json("""
            { "spec": { "v": 2, "body": [ { "t": "text", "md": "hi" } ] } }
        """));

        Assert.False(res.IsError);
        Assert.NotNull(shown);
        Assert.False(string.IsNullOrWhiteSpace(shown!.Title));
    }
}
