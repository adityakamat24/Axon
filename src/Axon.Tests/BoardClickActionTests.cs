using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.Storage;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the board CLICK-tool path end-to-end at the unit level: a checklist row tap posts
/// <c>{type:'action', route:'tool', tool:'task_toggle', args:{id}}</c> from the WebView shell. The pieces:
/// (1) <see cref="BoardActionRouter"/> must capture + strictly validate the untrusted tool name;
/// (2) <see cref="BoardHost.IsToolClickSafe"/> must apply the attended-one-shot bar (MutatesState allowed,
/// confirmation-required / dangerous / unregistered barred — a tap is NOT a §12 confirmation dialog);
/// (3) <c>task_toggle</c> must flip the exact item id in the store and refuse a stale id.
/// </summary>
public sealed class BoardClickActionTests
{
    private static JsonElement EmptySchema => JsonDocument.Parse("""{ "type": "object" }""").RootElement.Clone();

    // ── (1) BoardActionRouter: tool-name capture + validation ────────────────────────────────────────────

    [Fact]
    public void Parse_CapturesToolName_FromChecklistTapMessage()
    {
        var action = BoardActionRouter.Parse(
            """{ "type": "action", "route": "tool", "tool": "task_toggle", "args": { "id": "abc123" } }""");
        Assert.NotNull(action);
        Assert.Equal("task_toggle", action!.Tool);
        Assert.NotNull(action.Args);
        Assert.Equal("abc123", action.Args!.Value.GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("task_toggle", "task_toggle")]
    [InlineData("  task_toggle  ", "task_toggle")]
    [InlineData("show_tasks", "show_tasks")]
    public void SanitizeToolName_AcceptsRegisteredNameShapes(string raw, string expected)
    {
        Assert.Equal(expected, BoardActionRouter.SanitizeToolName(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Task_Toggle")]                    // uppercase — not a registered-name shape
    [InlineData("task toggle")]                    // whitespace inside
    [InlineData("task_toggle; drop tables")]       // injection-shaped
    [InlineData("../task_toggle")]                 // path-shaped
    [InlineData("9task")]                          // must start with a letter
    public void SanitizeToolName_RejectsNonToolShapes(string? raw)
    {
        Assert.Null(BoardActionRouter.SanitizeToolName(raw));
    }

    [Fact]
    public void SanitizeToolName_RejectsOverlongNames()
    {
        Assert.Null(BoardActionRouter.SanitizeToolName("a" + new string('b', 70)));
    }

    // ── (2) BoardHost.IsToolClickSafe: the attended-one-shot bar ─────────────────────────────────────────

    private sealed class FakeTool : ITool
    {
        public FakeTool(ToolDescriptor descriptor) => Descriptor = descriptor;
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(toolUseId, "{}"));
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

    private static BoardHost NewHost(StubRegistry reg) =>
        new(reg, (_, _, _) => Task.FromResult(new Axon.Reasoning.GatedToolResult("{}", false, false)));

    private static ToolDescriptor Descriptor(
        string name, bool mutatesState = false, bool requiresConfirmation = false, ToolTier tier = ToolTier.ReadOnlyPerception)
        => new(
            Name: name,
            Description: "test",
            InputSchema: EmptySchema,
            Tier: tier,
            Scope: CapabilityScope.ReadOnly() with
            {
                MutatesState = mutatesState,
                RequiresConfirmation = requiresConfirmation,
            });

    [Fact]
    public void ClickSafe_AllowsMutatesStateTool_TheTaskTogglePosture()
    {
        // The whole point of the click path: task_toggle is MutatesState (correctly barred as a TIMER-driven
        // source) but a user tap is an attended one-shot — it must be click-safe.
        var reg = new StubRegistry();
        reg.Add(new FakeTool(Descriptor("task_toggle", mutatesState: true)));
        var host = NewHost(reg);

        Assert.True(host.IsToolClickSafe("task_toggle"));
        Assert.False(host.IsToolReadOnly("task_toggle")); // and it stays barred as an unattended source
    }

    [Fact]
    public void ClickSafe_RejectsConfirmationRequiredTool()
    {
        // A tap is not a §12 confirmation dialog — anything that needs a real confirm stays barred.
        var reg = new StubRegistry();
        reg.Add(new FakeTool(Descriptor("dangerous_ish", requiresConfirmation: true)));
        var host = NewHost(reg);

        Assert.False(host.IsToolClickSafe("dangerous_ish"));
    }

    [Fact]
    public void ClickSafe_RejectsUnregisteredAndOffTierTools()
    {
        var reg = new StubRegistry();
        reg.Add(new FakeTool(Descriptor("skill_like", tier: ToolTier.KnownSkill)));
        var host = NewHost(reg);

        Assert.False(host.IsToolClickSafe("never_registered"));
        Assert.False(host.IsToolClickSafe("skill_like"));
        Assert.False(host.IsToolClickSafe(""));
    }

    // ── (3) task_toggle: exact-id flip through the store ─────────────────────────────────────────────────

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-clicktest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task TaskToggle_FlipsExactId_BothDirections()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            var (_, itemId) = await store.AddItemAsync("milk", "grocery");
            var tool = new TaskToggleTool(store);

            var input = JsonDocument.Parse($$"""{ "id": "{{itemId}}" }""").RootElement;

            var check = await tool.ExecuteAsync("t1", input);
            Assert.False(check.IsError);
            Assert.Contains("Checked off", check.Content);
            Assert.Contains("milk", check.Content);

            var uncheck = await tool.ExecuteAsync("t2", input);
            Assert.False(uncheck.IsError);
            Assert.Contains("Unchecked", uncheck.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task TaskToggle_StaleId_ReturnsHonestError()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new TaskListStore(db);
            var tool = new TaskToggleTool(store);

            var result = await tool.ExecuteAsync("t1",
                JsonDocument.Parse("""{ "id": "no-such-item" }""").RootElement);
            Assert.True(result.IsError);
            Assert.Contains("isn't on the list anymore", result.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void TaskToggle_Descriptor_IsMutatesState_SoItStaysBarredAsATimerSource()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            // The §12 posture in one assertion pair: never a board SOURCE, always click-safe.
            using var db = new AxonDatabase(path);
            var tool = new TaskToggleTool(new TaskListStore(db));
            Assert.True(tool.Descriptor.Scope.MutatesState);
            Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
            Assert.False(tool.Descriptor.Scope.IsDangerous);
        }
        finally { CleanUp(dir); }
    }
}
