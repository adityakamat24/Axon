using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers Fix 6 — <see cref="ShowBriefingTool"/> resolves the weather city as: explicit 'city' arg →
/// injected profile city → "London" last resort. FastPath briefing phrases call with no city, so the
/// profile fallback is what makes "give me my briefing" use the user's home city instead of London.
/// </summary>
public sealed class BriefingCityFallbackTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private sealed class EmptyRegistry : IToolRegistry
    {
        public IReadOnlyList<ToolDescriptor> Descriptors => Array.Empty<ToolDescriptor>();
        public bool TryGet(string name, out ITool tool) { tool = null!; return false; }
        public void Register(ITool tool) { }
        public void Replace(ITool tool) { }
        public void Remove(string name) { }
    }

    private static async Task<ViewPayload?> RunBriefingAsync(Func<string?>? cityProvider, string inputJson)
    {
        ViewPayload? shown = null;
        var tool = new ShowBriefingTool(new EmptyRegistry(), p => shown = p, boardHost: null, cityProvider: cityProvider);
        var res = await tool.ExecuteAsync("u1", Json(inputJson));
        Assert.False(res.IsError);
        Assert.NotNull(shown);
        Assert.NotNull(shown!.SpecJson);
        return shown;
    }

    [Fact]
    public async Task NoCityArg_UsesProfileCity()
    {
        var shown = await RunBriefingAsync(() => "Paris", "{}");
        Assert.Contains("\"symbol\":\"Paris\"", shown!.SpecJson);
        Assert.DoesNotContain("London", shown.SpecJson);
    }

    [Fact]
    public async Task ExplicitCityArg_WinsOverProfile()
    {
        var shown = await RunBriefingAsync(() => "Paris", """{"city":"Tokyo"}""");
        Assert.Contains("\"symbol\":\"Tokyo\"", shown!.SpecJson);
        Assert.DoesNotContain("Paris", shown.SpecJson);
    }

    [Fact]
    public async Task NoArg_NoProfile_FallsBackToLondon()
    {
        var shown = await RunBriefingAsync(cityProvider: null, "{}");
        Assert.Contains("\"symbol\":\"London\"", shown!.SpecJson);
    }

    [Fact]
    public async Task BlankProfileCity_FallsBackToLondon()
    {
        var shown = await RunBriefingAsync(() => "   ", "{}");
        Assert.Contains("\"symbol\":\"London\"", shown!.SpecJson);
    }
}
