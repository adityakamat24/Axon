using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Regression cover for the board-source gate hole (A4 finding 1): a read-only-perception-tiered tool that
/// nonetheless PERSISTS app state (set_user_profile / set_briefing_schedule) must NOT be admissible as an
/// autonomous, timer-driven board source. The fix is the additive <see cref="CapabilityScope.MutatesState"/>
/// flag, set on those two tools and rejected in <see cref="BoardHost.IsToolReadOnly"/>. A pure read tool at the
/// same tier stays admissible, so no legitimate board source is affected.
/// </summary>
public sealed class BoardSourceGateTests
{
    private static JsonElement EmptySchema => JsonDocument.Parse("""{ "type": "object" }""").RootElement.Clone();

    private static BoardHost NewHost(StubRegistry reg) =>
        new(reg, (_, _, _) => Task.FromResult(new Axon.Reasoning.GatedToolResult("{}", false, false)));

    /// <summary>A bare tool with a caller-chosen descriptor — enough to exercise the read-only predicate.</summary>
    private sealed class FakeTool : ITool
    {
        public FakeTool(ToolDescriptor descriptor) => Descriptor = descriptor;
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(toolUseId, "{}"));
    }

    private static ToolDescriptor Descriptor(string name, bool mutatesState) =>
        new(
            Name: name,
            Description: "test",
            InputSchema: EmptySchema,
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = mutatesState });

    [Fact]
    public void IsToolReadOnly_RejectsMutatesStateTool_AtReadOnlyTier()
    {
        var reg = new StubRegistry();
        reg.Add(new FakeTool(Descriptor("persisting_read", mutatesState: true)));
        var host = NewHost(reg);

        // The gate hole: a ReadOnlyPerception, non-confirm, non-dangerous tool that mutates state must be barred.
        Assert.False(host.IsToolReadOnly("persisting_read"));
    }

    [Fact]
    public void IsToolReadOnly_AdmitsPureReadTool_AtReadOnlyTier()
    {
        var reg = new StubRegistry();
        reg.Add(new FakeTool(Descriptor("pure_read", mutatesState: false)));
        var host = NewHost(reg);

        // Control: an identical descriptor WITHOUT MutatesState stays a valid board source (no over-broad reject).
        Assert.True(host.IsToolReadOnly("pure_read"));
    }

    [Fact]
    public void SetProfileTool_IsFlaggedMutatesState_AndBarredAsBoardSource()
    {
        var tool = new SetProfileTool(new AppSettings());
        Assert.True(tool.Descriptor.Scope.MutatesState);      // the descriptor honestly declares the persist
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.False(tool.Descriptor.Scope.IsDangerous);      // still not §12-dangerous (no fs/net/money)

        var reg = new StubRegistry();
        reg.Add(tool);
        Assert.False(NewHost(reg).IsToolReadOnly(SetProfileTool.ToolName));
    }

    [Fact]
    public void SetBriefingScheduleTool_IsFlaggedMutatesState_AndBarredAsBoardSource()
    {
        var tool = new SetBriefingScheduleTool(new AppSettings());
        Assert.True(tool.Descriptor.Scope.MutatesState);
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.False(tool.Descriptor.Scope.IsDangerous);

        var reg = new StubRegistry();
        reg.Add(tool);
        Assert.False(NewHost(reg).IsToolReadOnly(SetBriefingScheduleTool.ToolName));
    }

    // ── Minimal registry (mirrors DataToolsTests/BoardHostTests) ─────────────────────────────────────

    private sealed class StubRegistry : IToolRegistry
    {
        private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
        private readonly List<ToolDescriptor> _ordered = new();

        public void Add(ITool tool)
        {
            _tools[tool.Descriptor.Name] = tool;
            _ordered.Add(tool.Descriptor);
        }

        public IReadOnlyList<ToolDescriptor> Descriptors => _ordered;
        public bool TryGet(string name, out ITool tool) => _tools.TryGetValue(name, out tool!);
        public void Register(ITool tool) => Add(tool);
        public void Replace(ITool tool) { }
        public void Remove(string name) { }
    }
}
