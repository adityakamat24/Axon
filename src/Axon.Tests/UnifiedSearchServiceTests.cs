using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="UnifiedSearchService"/> (workstream W1 — the Command Center's cross-store search
/// aggregator) with FAKE sources so the merge/ordering/bounding/isolation logic is tested in isolation from
/// the concrete stores: results from every source are merged into one newest-first list, each source is bounded,
/// the overall cap is enforced, and a throwing source contributes nothing without breaking the search.
/// </summary>
public sealed class UnifiedSearchServiceTests
{
    private static SearchHit Hit(string kind, string title, System.DateTime tsUtc) =>
        new(kind, title, title + " snippet", tsUtc, null);

    private static UnifiedSearchService.Source Source(string kind, int perSourceLimit, params SearchHit[] hits) =>
        new(kind, perSourceLimit, (q, lim, ct) => Task.FromResult<IReadOnlyList<SearchHit>>(hits));

    private static readonly System.DateTime Base = new(2026, 7, 9, 12, 0, 0, System.DateTimeKind.Utc);

    [Fact]
    public async Task Merges_Hits_From_Every_Source()
    {
        var svc = new UnifiedSearchService(new[]
        {
            Source("Recall", 10, Hit("Recall", "a", Base)),
            Source("Memory", 10, Hit("Memory", "b", Base.AddMinutes(1))),
            Source("Board",  10, Hit("Board",  "c", Base.AddMinutes(2))),
        });

        var results = await svc.SearchAsync("q");

        Assert.Equal(3, results.Count);
        Assert.Contains(results, r => r.Kind == "Recall");
        Assert.Contains(results, r => r.Kind == "Memory");
        Assert.Contains(results, r => r.Kind == "Board");
    }

    [Fact]
    public async Task Orders_By_Timestamp_Newest_First_Across_Sources()
    {
        var svc = new UnifiedSearchService(new[]
        {
            Source("A", 10, Hit("A", "old", Base)),
            Source("B", 10, Hit("B", "newest", Base.AddHours(3))),
            Source("C", 10, Hit("C", "middle", Base.AddHours(1))),
        });

        var results = await svc.SearchAsync(null);

        Assert.Equal(new[] { "newest", "middle", "old" }, results.Select(r => r.Title).ToArray());
    }

    [Fact]
    public async Task Bounds_Each_Source_Even_When_The_Source_Ignores_The_Limit()
    {
        // The source hands back 5 hits but is declared with a per-source cap of 2 → only 2 survive.
        var many = Enumerable.Range(0, 5).Select(i => Hit("Flood", "f" + i, Base.AddSeconds(i))).ToArray();
        var svc = new UnifiedSearchService(new[]
        {
            Source("Flood", perSourceLimit: 2, many),
            Source("One",   perSourceLimit: 10, Hit("One", "one", Base.AddHours(1))),
        });

        var results = await svc.SearchAsync("x");

        Assert.Equal(2, results.Count(r => r.Kind == "Flood"));
        Assert.Single(results, r => r.Kind == "One");
    }

    [Fact]
    public async Task Enforces_The_Overall_Cap()
    {
        var svc = new UnifiedSearchService(new[]
        {
            Source("A", 10, Enumerable.Range(0, 10).Select(i => Hit("A", "a" + i, Base.AddSeconds(i))).ToArray()),
            Source("B", 10, Enumerable.Range(0, 10).Select(i => Hit("B", "b" + i, Base.AddSeconds(i))).ToArray()),
        }, totalCap: 5);

        var results = await svc.SearchAsync("x");

        Assert.Equal(5, results.Count);
    }

    [Fact]
    public async Task A_Failing_Source_Is_Isolated_And_The_Rest_Still_Return()
    {
        var svc = new UnifiedSearchService(new[]
        {
            new UnifiedSearchService.Source("Boom", 10,
                (q, lim, ct) => throw new System.InvalidOperationException("store on fire")),
            Source("Healthy", 10, Hit("Healthy", "ok", Base)),
        });

        var results = await svc.SearchAsync("x");

        Assert.Single(results);
        Assert.Equal("Healthy", results[0].Kind);
    }

    [Fact]
    public async Task Passes_The_Query_And_The_Per_Source_Limit_Through()
    {
        string? seenQuery = null;
        int seenLimit = -1;
        var svc = new UnifiedSearchService(new[]
        {
            new UnifiedSearchService.Source("Probe", 7, (q, lim, ct) =>
            {
                seenQuery = q; seenLimit = lim;
                return Task.FromResult<IReadOnlyList<SearchHit>>(System.Array.Empty<SearchHit>());
            }),
        });

        await svc.SearchAsync("kubernetes");

        Assert.Equal("kubernetes", seenQuery);
        Assert.Equal(7, seenLimit);
    }

    [Fact]
    public async Task No_Sources_Returns_Empty()
    {
        var svc = new UnifiedSearchService(System.Array.Empty<UnifiedSearchService.Source>());
        Assert.Empty(await svc.SearchAsync("anything"));
    }
}
