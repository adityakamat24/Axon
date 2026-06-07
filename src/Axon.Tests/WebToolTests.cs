using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Axon.Actions;
using Axon.Core;
using Axon.Perception;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of the web tools (<c>web_search</c> + <c>read_url</c>): the §12 descriptor contract (tier
/// AppApi, untrusted, not dangerous, no confirmation, scope-consistent, in-scope inputs) and execution over a
/// fake transport — proving both return <see cref="ToolResult.ContentIsUntrusted"/> = true (so the orchestrator
/// distills them) and that a refused (private/empty) request becomes a clean error, not untrusted content. No
/// LLM, no network, no spend.
/// </summary>
public sealed class WebToolTests
{
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _r;
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> r) => _r = r;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(_r(request));
    }

    private static WebReader Reader(Func<HttpRequestMessage, HttpResponseMessage> r) =>
        new(new HttpClient(new Handler(r)));

    private static HttpResponseMessage Html(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Descriptors_AreAppApi_Untrusted_NotDangerous_Consistent()
    {
        using var web = Reader(_ => Html("x"));
        var tools = WebToolFactory.CreateAll(web);
        var enforcer = new CapabilityEnforcer();

        Assert.Equal(new[] { "web_search", "read_url" }, tools.Select(t => t.Descriptor.Name).ToArray());
        foreach (var t in tools)
        {
            var d = t.Descriptor;
            Assert.Equal(ToolTier.AppApi, d.Tier);
            Assert.True(d.Scope.TouchesUntrustedContent);
            Assert.False(d.Scope.IsDangerous);          // no money/FsWrite ⇒ registers without the readiness gate
            Assert.False(d.Scope.RequiresConfirmation);
            enforcer.EnsureScopeConsistent(d);           // must not throw (AppApi may hold NetHosts)
        }

        // Inputs carry no path-like field names ⇒ call-time confinement passes (url/query/count are data).
        enforcer.EnsureWithinScope(tools[1].Descriptor, Json("""{ "url": "https://example.com/a" }"""));
        enforcer.EnsureWithinScope(tools[0].Descriptor, Json("""{ "query": "weather", "count": 3 }"""));
    }

    [Fact]
    public async Task ReadUrl_ReturnsUntrustedPageText()
    {
        using var web = Reader(_ => Html("<h1>Headline</h1><p>The body.</p>"));
        var tool = new ReadUrlTool(web);
        var r = await tool.ExecuteAsync("u1", Json("""{ "url": "http://93.184.216.34/page" }"""));
        Assert.False(r.IsError);
        Assert.True(r.ContentIsUntrusted);              // §12: the orchestrator will distill it
        Assert.Contains("Headline", r.Content);
        Assert.Contains("The body.", r.Content);
    }

    [Fact]
    public async Task ReadUrl_PrivateHost_IsCleanError_NotUntrusted()
    {
        using var web = Reader(_ => Html("should never be fetched"));
        var tool = new ReadUrlTool(web);
        var r = await tool.ExecuteAsync("u2", Json("""{ "url": "http://169.254.169.254/" }"""));
        Assert.True(r.IsError);
        Assert.False(r.ContentIsUntrusted);             // errors never carry untrusted content
        Assert.Contains("refused", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadUrl_MissingUrl_IsError()
    {
        using var web = Reader(_ => Html("x"));
        var r = await new ReadUrlTool(web).ExecuteAsync("u3", Json("""{ }"""));
        Assert.True(r.IsError);
    }

    [Fact]
    public async Task WebSearch_ReturnsUntrustedResults()
    {
        string ddg =
            "<a class=\"result__a\" href=\"//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fa\">Result One</a>" +
            "<a class=\"result__snippet\">Snippet one.</a>";
        using var web = Reader(_ => Html(ddg));
        var r = await new WebSearchTool(web).ExecuteAsync("s1", Json("""{ "query": "weather" }"""));
        Assert.False(r.IsError);
        Assert.True(r.ContentIsUntrusted);
        Assert.Contains("Result One", r.Content);
        Assert.Contains("https://example.com/a", r.Content);
    }

    [Fact]
    public async Task WebSearch_MissingQuery_IsError()
    {
        using var web = Reader(_ => Html("x"));
        var r = await new WebSearchTool(web).ExecuteAsync("s2", Json("""{ }"""));
        Assert.True(r.IsError);
    }
}
