using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="StartAppsCatalog"/> — the Start-menu/UWP app catalog that lets Axon find AND launch Store
/// apps (Camera, Notion, …) the Uninstall registry omits. The PowerShell <c>Get-StartApps</c> spawn is the live
/// part; the JSON parse, normalized name resolution, and filtering are pure and verified here with a fake fetcher.
/// </summary>
public sealed class StartAppsCatalogTests
{
    private const string TwoApps =
        """[{"Name":"Windows Camera","AppID":"Microsoft.WindowsCamera_8wekyb3d8bbwe!App"},{"Name":"Notion","AppID":"Notion.Notion_xyz!Notion"}]""";

    [Fact]
    public void Parse_Array_ReadsNameAndAppId()
    {
        var apps = StartAppsCatalog.Parse(TwoApps);
        Assert.Equal(2, apps.Count);
        Assert.Contains(apps, a => a.Name == "Windows Camera" && a.AppId.StartsWith("Microsoft.WindowsCamera"));
        Assert.Contains(apps, a => a.Name == "Notion");
    }

    [Fact]
    public void Parse_SingleObject_ReadsOne()
    {
        // ConvertTo-Json emits a bare object (not an array) when there is exactly one result.
        var apps = StartAppsCatalog.Parse("""{"Name":"Photos","AppID":"Microsoft.Windows.Photos_8we!App"}""");
        Assert.Single(apps);
        Assert.Equal("Photos", apps[0].Name);
    }

    [Fact]
    public void Parse_GarbageOrEmpty_ReturnsEmpty_NeverThrows()
    {
        Assert.Empty(StartAppsCatalog.Parse(""));
        Assert.Empty(StartAppsCatalog.Parse("   "));
        Assert.Empty(StartAppsCatalog.Parse("Get-StartApps : The term is not recognized"));
        Assert.Empty(StartAppsCatalog.Parse("{ not json"));
    }

    [Fact]
    public void Resolve_NormalizedExactThenContains()
    {
        var apps = StartAppsCatalog.Parse(TwoApps);

        // Exact-normalized: "windows camera" == "Windows Camera".
        Assert.StartsWith("Microsoft.WindowsCamera", StartAppsCatalog.Resolve(apps, "windows camera")!);
        // Contains: a bare "camera" still resolves to Windows Camera.
        Assert.StartsWith("Microsoft.WindowsCamera", StartAppsCatalog.Resolve(apps, "camera")!);
        // Notion by name.
        Assert.StartsWith("Notion.Notion", StartAppsCatalog.Resolve(apps, "Notion")!);
        // No match → null.
        Assert.Null(StartAppsCatalog.Resolve(apps, "nonexistent app"));
    }

    [Fact]
    public void Find_FiltersByName_AndCaps()
    {
        var catalog = new StartAppsCatalog(() => TwoApps); // fake fetcher — no PowerShell spawn

        var camera = catalog.Find("camera", 10);
        Assert.Single(camera);
        Assert.Equal("Windows Camera", camera[0].Name);

        Assert.Empty(catalog.Find("zzz-no-such", 10));
        Assert.True(catalog.Find(null, 1).Count <= 1); // cap honored
    }

    [Fact]
    public void Apps_EmptyOnFetcherFailure()
    {
        var catalog = new StartAppsCatalog(() => throw new InvalidOperationException("powershell missing"));
        Assert.Empty(catalog.Apps); // degrades gracefully — callers fall back to prior behavior
    }
}
