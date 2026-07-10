using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// W5 "informed confirmations" — offline coverage of <see cref="ReasoningOrchestrator.RunOneToolGatedAsync"/>'s
/// confirmation region via the fast-path entry (<see cref="ReasoningOrchestrator.ExecuteToolGatedAsync"/>,
/// which drives the SAME single gate pipeline — see <c>OrchestratorFastPathExecuteTests</c>):
///
/// <list type="bullet">
///   <item><see cref="IConfirmationDetailProvider"/> replaces the static descriptor.Description in
///   <c>ConfirmationRequest.Detail</c> when it returns a non-blank string, and falls back cleanly to the
///   static description when the provider returns null OR throws.</item>
///   <item>The §12 untrusted-taint banner still prepends to the RICH detail (not just the static one).</item>
///   <item>A distinct <c>confirm.granted</c>/<c>confirm.denied</c> audit ACTION row is appended for every
///   gate resolution, separate from the tool-name dispatch/ok/declined rows.</item>
///   <item><see cref="IApprovalMemory.MarkApproved"/> fires on approval, never on a decline.</item>
/// </list>
/// </summary>
public sealed class InformedConfirmationOrchestratorTests
{
    private const string Model = "claude-haiku-4-5";

    private static readonly JsonElement ObjectSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;
    private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement;

    private static ReasoningOrchestratorOptions Options() =>
        new(Model, MaxTokens: 1024, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m);

    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider()
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++) _key[i] = (byte)(0x42 + i);
        }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private sealed class PermissiveReadiness : ISafetyReadiness
    {
        public bool DangerousToolsEnabled => true;
        public string? BlockReason => null;
    }

    private sealed class StubGate : IConfirmationGate
    {
        private readonly bool _answer;
        public StubGate(bool answer) => _answer = answer;
        public ConfirmationRequest? LastRequest { get; private set; }
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            _ = ConfirmationNeeded;
            return Task.FromResult(_answer);
        }
    }

    private sealed class ThrowingReader : IUntrustedReader
    {
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default) =>
            throw new InvalidOperationException("untrusted reader must not be called — this tool's result is trusted");
    }

    /// <summary>A confirmable tool exercising every W5 seam: rich detail (configurable), and approval-memory
    /// tracking. <see cref="DetailBehavior"/> selects RichText / Null / Throw so one class covers every
    /// fallback path.</summary>
    private sealed class RichTool : ITool, IConditionalConfirmation, IConfirmationDetailProvider, IApprovalMemory
    {
        public enum Detail { RichText, Null, Throw }
        private readonly Detail _behavior;
        public RichTool(Detail behavior, string name = "rich_tool") => (_behavior, Descriptor) = (behavior, MakeDescriptor(name));

        private static ToolDescriptor MakeDescriptor(string name) => new(
            name, "STATIC generic description.", ObjectSchema, ToolTier.AppApi,
            new CapabilityScope(RequiresConfirmation: true, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

        public ToolDescriptor Descriptor { get; }
        public int MarkApprovedCalls { get; private set; }

        public Task<bool> RequiresConfirmationAsync(JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<string?> DescribeConfirmationAsync(JsonElement input, CancellationToken ct = default) => _behavior switch
        {
            Detail.RichText => Task.FromResult<string?>("RICH: sends the message to boss@example.com NOW."),
            Detail.Null => Task.FromResult<string?>(null),
            Detail.Throw => throw new InvalidOperationException("boom — the provider itself is broken"),
            _ => throw new NotSupportedException(),
        };

        public void MarkApproved(JsonElement input) => MarkApprovedCalls++;

        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(toolUseId, "done"));
    }

    private static ToolRegistry RegistryWith(params ITool[] tools)
    {
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);
        return registry;
    }

    private sealed class Harness : IDisposable
    {
        public required ReasoningOrchestrator Orchestrator { get; init; }
        public required AxonDatabase Db { get; init; }
        public required string Dir { get; init; }
        public void Dispose()
        {
            Db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); }
            catch (IOException) { }
        }

        public List<(string Action, string Result)> AuditRows() => Db.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT action, result FROM audit ORDER BY seq ASC;";
            using var rdr = cmd.ExecuteReader();
            var list = new List<(string, string)>();
            while (rdr.Read()) list.Add((rdr.GetString(0), rdr.GetString(1)));
            return list;
        });
    }

    private static (Harness harness, SqliteAuditLog audit, StubGate gate) NewHarness(ITool tool, bool approve)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-informed-confirm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var audit = new SqliteAuditLog(db, key);
        var gate = new StubGate(approve);

        var orchestrator = new ReasoningOrchestrator(
            new Fakes.FakeLlmClient(), // never touched — fast-path takes no LLM call
            RegistryWith(tool),
            new ConversationStore(),
            new ThrowingReader(),
            audit, gate, new CapabilityEnforcer(),
            new SpendLimiter(db, key, dailyCapUsd: 5m),
            new TrustPin(),
            Options());

        return (new Harness { Orchestrator = orchestrator, Db = db, Dir = dir }, audit, gate);
    }

    // ── IConfirmationDetailProvider ──────────────────────────────────────────

    [Fact]
    public async Task RichDetailProvider_ReplacesStaticDescription()
    {
        var tool = new RichTool(RichTool.Detail.RichText);
        var (harness, _, gate) = NewHarness(tool, approve: true);
        using (harness)
        {
            await harness.Orchestrator.ExecuteToolGatedAsync(tool.Descriptor.Name, EmptyArgs);

            Assert.NotNull(gate.LastRequest);
            Assert.Equal("RICH: sends the message to boss@example.com NOW.", gate.LastRequest!.Detail);
            Assert.DoesNotContain("STATIC generic description", gate.LastRequest.Detail);
        }
    }

    [Fact]
    public async Task DetailProvider_ReturnsNull_FallsBackToStaticDescription()
    {
        var tool = new RichTool(RichTool.Detail.Null);
        var (harness, _, gate) = NewHarness(tool, approve: true);
        using (harness)
        {
            await harness.Orchestrator.ExecuteToolGatedAsync(tool.Descriptor.Name, EmptyArgs);

            Assert.Equal("STATIC generic description.", gate.LastRequest!.Detail);
        }
    }

    [Fact]
    public async Task DetailProvider_Throws_FallsBackToStaticDescription_NeverAbortsTheGate()
    {
        var tool = new RichTool(RichTool.Detail.Throw);
        var (harness, _, gate) = NewHarness(tool, approve: true);
        using (harness)
        {
            GatedToolResult result = await harness.Orchestrator.ExecuteToolGatedAsync(tool.Descriptor.Name, EmptyArgs);

            Assert.False(result.IsError); // the throwing provider must not abort the call
            Assert.Equal("STATIC generic description.", gate.LastRequest!.Detail);
        }
    }

    [Fact]
    public async Task TaintBanner_StillPrepended_ToTheRichDetail()
    {
        var tool = new RichTool(RichTool.Detail.RichText);
        var (harness, _, gate) = NewHarness(tool, approve: true);
        using (harness)
        {
            TurnContext.SetReadUntrusted(true);
            try
            {
                await harness.Orchestrator.ExecuteToolGatedAsync(tool.Descriptor.Name, EmptyArgs);
            }
            finally { TurnContext.SetReadUntrusted(false); }

            Assert.Contains("INFLUENCED BY EXTERNAL CONTENT", gate.LastRequest!.Detail);
            Assert.Contains("RICH: sends the message to boss@example.com NOW.", gate.LastRequest.Detail);
        }
    }

    // ── confirm.granted / confirm.denied audit rows ──────────────────────────

    [Fact]
    public async Task Approved_EmitsDistinctConfirmGrantedAuditRow_AndCallsMarkApproved()
    {
        var tool = new RichTool(RichTool.Detail.RichText);
        var (harness, audit, _) = NewHarness(tool, approve: true);
        using (harness)
        {
            await harness.Orchestrator.ExecuteToolGatedAsync(tool.Descriptor.Name, EmptyArgs);

            var rows = harness.AuditRows();
            Assert.Contains(rows, r => r.Action == "confirm.granted");
            Assert.DoesNotContain(rows, r => r.Action == "confirm.denied");
            Assert.Equal(1, tool.MarkApprovedCalls);
        }
    }

    [Fact]
    public async Task Denied_EmitsDistinctConfirmDeniedAuditRow_AndNeverCallsMarkApproved()
    {
        var tool = new RichTool(RichTool.Detail.RichText);
        var (harness, audit, _) = NewHarness(tool, approve: false);
        using (harness)
        {
            GatedToolResult result = await harness.Orchestrator.ExecuteToolGatedAsync(tool.Descriptor.Name, EmptyArgs);

            Assert.True(result.IsError);
            Assert.Equal("user declined", result.Content);

            var rows = harness.AuditRows();
            Assert.Contains(rows, r => r.Action == "confirm.denied");
            Assert.DoesNotContain(rows, r => r.Action == "confirm.granted");
            Assert.Equal(0, tool.MarkApprovedCalls);
        }
    }
}
