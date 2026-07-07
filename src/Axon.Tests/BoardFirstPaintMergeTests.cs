using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers Fix 2 — first-paint hydration merges WHATEVER completed within the budget, regardless of which
/// task won the race. The proven blank-briefing bug: the old code merged the snapshot only when
/// <c>Task.WhenAll</c> of ALL sources beat the timeout, so one slow straggler (calendar at 1.69 s) discarded
/// the fast sources that had already landed. This drives <see cref="ShowViewTool.RenderSpecAsync"/> through a
/// real <see cref="BoardHost"/> with a fast + a slow source and asserts the fast value reaches first paint.
/// </summary>
public sealed class BoardFirstPaintMergeTests
{
    private sealed class StubTool : ITool
    {
        public StubTool(ToolDescriptor d) => Descriptor = d;
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string id, JsonElement input, CancellationToken ct = default)
            => Task.FromResult(ToolResult.Ok(id, "{}"));
    }

    private sealed class StubRegistry : IToolRegistry
    {
        private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
        private readonly List<ToolDescriptor> _ordered = new();
        public void Add(ITool tool) { _tools[tool.Descriptor.Name] = tool; _ordered.Add(tool.Descriptor); }
        public IReadOnlyList<ToolDescriptor> Descriptors => _ordered;
        public bool TryGet(string name, out ITool tool) => _tools.TryGetValue(name, out tool!);
        public void Register(ITool tool) => Add(tool);
        public void Replace(ITool tool) { }
        public void Remove(string name) { }
    }

    private static ITool ReadOnlyTool(string name)
    {
        var scope = new CapabilityScope(RequiresConfirmation: false, SpendsMoney: false,
            FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
            NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false);
        return new StubTool(new ToolDescriptor(name, "desc",
            JsonDocument.Parse("{}").RootElement.Clone(), ToolTier.ReadOnlyPerception, scope));
    }

    private const string TwoSourceSpec = """
        {
          "v": 2, "title": "T", "mode": "board",
          "sources": {
            "fast": { "tool": "fast_tool", "args": {} },
            "slow": { "tool": "slow_tool", "args": {} }
          },
          "body": [
            { "t": "stat", "label": "F", "value": "$.fast.v" },
            { "t": "stat", "label": "S", "value": "$.slow.v" }
          ]
        }
        """;

    private static BoardHost MakeHost(int slowDelayMs) =>
        new(BuildRegistry(), async (tool, input, ct) =>
        {
            if (tool == "slow_tool") await Task.Delay(slowDelayMs, ct);
            string content = tool == "fast_tool" ? "{\"v\":\"FASTVALUE\"}" : "{\"v\":\"SLOWVALUE\"}";
            return new Axon.Reasoning.GatedToolResult(content, IsError: false, ContentIsUntrusted: false);
        });

    private static StubRegistry BuildRegistry()
    {
        var reg = new StubRegistry();
        reg.Add(ReadOnlyTool("fast_tool"));
        reg.Add(ReadOnlyTool("slow_tool"));
        return reg;
    }

    [Fact]
    public async Task FirstPaint_MergesFastSource_EvenWhenSlowSourceStragglesPastBudget()
    {
        var host = MakeHost(slowDelayMs: 800);
        ViewPayload? shown = null;

        // Unique pin isolates the global BoardRuntimeRegistry entry from other tests.
        var res = await ShowViewTool.RenderSpecAsync(
            "u1", TwoSourceSpec, "T", pinTrimmed: "fp-merge-fast",
            render: p => shown = p, boardHost: host, ct: CancellationToken.None,
            firstPaintBudgetMs: 80);

        Assert.False(res.IsError);
        Assert.NotNull(shown);
        // Fast source landed inside the budget → it is in first paint (was WRONGLY discarded before the fix).
        Assert.Contains("FASTVALUE", shown!.Html);
        // Slow straggler did not finish in time → it is not yet embedded (arrives later via {type:"data"}).
        Assert.DoesNotContain("SLOWVALUE", shown.Html);

        BoardRuntimeRegistry.Remove("fp-merge-fast");
    }

    [Fact]
    public async Task FirstPaint_MergesBoth_WhenBudgetCoversBothSources()
    {
        var host = MakeHost(slowDelayMs: 5);
        ViewPayload? shown = null;

        var res = await ShowViewTool.RenderSpecAsync(
            "u1", TwoSourceSpec, "T", pinTrimmed: "fp-merge-both",
            render: p => shown = p, boardHost: host, ct: CancellationToken.None,
            firstPaintBudgetMs: 2000);

        Assert.False(res.IsError);
        Assert.NotNull(shown);
        Assert.Contains("FASTVALUE", shown!.Html);
        Assert.Contains("SLOWVALUE", shown.Html);

        BoardRuntimeRegistry.Remove("fp-merge-both");
    }
}
