using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// The <c>set_proactive_mute</c> tool: descriptor shape + the argument-validation ERROR path (which returns
/// BEFORE persisting, so the real settings.json is never touched — same convention as
/// <see cref="SetBriefingScheduleToolTests"/>). The actual mute-map mutation
/// (<see cref="ProactiveService.MuteCategory"/>) is covered directly, disk-free, in
/// <see cref="ProactiveServiceMuteMapTests"/>.
/// </summary>
public sealed class SetProactiveMuteToolTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement;

    [Fact]
    public void Descriptor_IsMutatesState_ReadOnlyTier_NoConfirm()
    {
        var tool = new SetProactiveMuteTool(new AppSettings());

        Assert.Equal("set_proactive_mute", tool.Descriptor.Name);
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.True(tool.Descriptor.Scope.MutatesState);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
    }

    [Fact]
    public async Task MissingKind_ReturnsError_WithoutPersisting()
    {
        var settings = new AppSettings();
        var tool = new SetProactiveMuteTool(settings);

        var r = await tool.ExecuteAsync("t", Json("{}"));

        Assert.True(r.IsError);
        Assert.Equal("", settings.ProactiveMutedCategoriesJson); // untouched — the error path never calls Save
    }

    [Fact]
    public async Task BlankKind_ReturnsError_WithoutPersisting()
    {
        var settings = new AppSettings();
        var tool = new SetProactiveMuteTool(settings);

        var r = await tool.ExecuteAsync("t", Json("""{ "kind": "   " }"""));

        Assert.True(r.IsError);
        Assert.Equal("", settings.ProactiveMutedCategoriesJson);
    }
}
