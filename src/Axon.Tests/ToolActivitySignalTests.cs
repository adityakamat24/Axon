using System.Collections.Concurrent;
using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the OPTIONAL, purely-observational <see cref="ReasoningOrchestratorOptions.OnToolActivity"/>
/// callback the island uses to show the running action. The callback brackets the tool's execute as
/// <c>(name, true)</c> immediately before and <c>(name, false)</c> in a finally afterward — and it MUST
/// be observational only: supplying it cannot change the §12 gate pipeline's behavior.
///
/// <para>Headline properties: the callback fires <c>(name,true)</c> then <c>(name,false)</c> EXACTLY once
/// around a single tool execution, in that order; and the gate outcome (final spoken text + the tool_result
/// content/error) plus the persisted audit records are byte-for-byte IDENTICAL whether or not the callback
/// is supplied. The test mirrors <see cref="ToolLoopTests"/>' scripted-LLM + real-substrate harness.</para>
/// </summary>
public sealed class ToolActivitySignalTests
{
    // ── Shared test fixtures (mirror ToolLoopTests) ───────────────────────────────

    private const string Model = "claude-haiku-4-5";

    private static readonly JsonElement ObjectSchema =
        JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private static ReasoningOrchestratorOptions Options(Action<string, string?, bool>? onToolActivity = null) =>
        new(Model, MaxTokens: 1024, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m,
            OnToolActivity: onToolActivity);

    /// <summary>Deterministic 32-byte HMAC key — reproducible, DPAPI-independent (mirrors AuditLogTests).</summary>
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key;
        public FixedKeyProvider(byte seed = 0x42)
        {
            _key = new byte[32];
            for (int i = 0; i < _key.Length; i++) _key[i] = (byte)(seed + i);
        }
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    /// <summary>A fake tool that records every (id,input) it executes and returns scripted content.</summary>
    private sealed class RecordingTool : ITool
    {
        private readonly Func<string, JsonElement, ToolResult> _result;
        public RecordingTool(ToolDescriptor descriptor, Func<string, JsonElement, ToolResult>? result = null)
        {
            Descriptor = descriptor;
            _result = result ?? ((id, _) => ToolResult.Ok(id, "ok"));
        }
        public ToolDescriptor Descriptor { get; }
        public ConcurrentQueue<(string Id, string InputJson)> Calls { get; } = new();
        public int CallCount => Calls.Count;

        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
        {
            Calls.Enqueue((toolUseId, input.GetRawText()));
            return Task.FromResult(_result(toolUseId, input));
        }
    }

    private sealed class PermissiveReadiness : ISafetyReadiness
    {
        public bool DangerousToolsEnabled => true;
        public string? BlockReason => null;
    }

    private static ToolDescriptor ReadOnlyDescriptor(string name) =>
        new(name, $"{name} tool.", ObjectSchema, ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: false, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

    private static ToolRegistry RegistryWith(params ITool[] tools)
    {
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        foreach (var t in tools) registry.Register(t);
        return registry;
    }

    private static IReadOnlyList<TurnBlock> BlocksOfLastUserTurn(ConversationStore store) =>
        store.Privileged.Last(t => t.Role == "user").Blocks;

    /// <summary>An orchestrator over a temp-file audit DB; hands back the disposable harness.</summary>
    private sealed class Harness : IDisposable
    {
        public required ReasoningOrchestrator Orchestrator { get; init; }
        public required ConversationStore Store { get; init; }
        public required SqliteAuditLog Audit { get; init; }
        public required AxonDatabase Db { get; init; }
        public required string Dir { get; init; }

        /// <summary>The persisted audit rows' content fields, ordered by seq — for byte-for-byte parity checks.</summary>
        public List<(string Action, string Scope, string ArgsSha256, string Result)> AuditRows()
        {
            return Db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT action, scope, args_sha256, result FROM audit ORDER BY seq ASC;";
                using var reader = cmd.ExecuteReader();
                var rows = new List<(string, string, string, string)>();
                while (reader.Read())
                    rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
                return rows;
            });
        }

        public void Dispose()
        {
            Db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); }
            catch (IOException) { }
        }
    }

    private static Harness NewHarness(ILlmClient llm, IToolRegistry registry, Action<string, string?, bool>? onToolActivity = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-activity-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var audit = new SqliteAuditLog(db, key);
        var store = new ConversationStore();

        var orchestrator = new ReasoningOrchestrator(
            llm,
            registry,
            store,
            new RecordingReaderStub("(no relevant info)"),
            audit,
            new StubGate(true),
            new CapabilityEnforcer(),
            new SpendLimiter(db, key, dailyCapUsd: 5m),
            new TrustPin(),
            Options(onToolActivity));

        return new Harness { Orchestrator = orchestrator, Store = store, Audit = audit, Db = db, Dir = dir };
    }

    /// <summary>A reader that returns a fixed benign extract (no untrusted body is produced in these tests).</summary>
    private sealed class RecordingReaderStub : IUntrustedReader
    {
        private readonly string _extract;
        public RecordingReaderStub(string extract) => _extract = extract;
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default) =>
            Task.FromResult(_extract);
    }

    /// <summary>A confirmation gate stub with a fixed yes/no answer (no UI).</summary>
    private sealed class StubGate : IConfirmationGate
    {
        private readonly bool _answer;
        public StubGate(bool answer) => _answer = answer;
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            _ = ConfirmationNeeded; // satisfy the interface event
            return Task.FromResult(_answer);
        }
    }

    // ── The callback fires (name,true) then (name,false) exactly once around one execute ──

    [Fact]
    public async Task OnToolActivity_FiresStartedThenFinished_ExactlyOnce_AroundOneExecute()
    {
        var tool = new RecordingTool(ReadOnlyDescriptor("list_files"),
            (id, _) => ToolResult.Ok(id, "a.txt\nb.txt"));
        var registry = RegistryWith(tool);

        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "list_files", """{"glob":"*"}"""),
            Fakes.FakeLlmClient.Text("You have two files."));

        var activity = new List<(string Name, bool Started)>();
        var argsSeen = new List<string?>();
        using var h = NewHarness(llm, registry, onToolActivity: (n, a, s) => { activity.Add((n, s)); argsSeen.Add(a); });

        await h.Orchestrator.RunAsync("what files do I have", null, default);

        // The tool ran once, and the callback bracketed exactly that one execute: (name,true) then (name,false).
        Assert.Equal(1, tool.CallCount);
        Assert.Equal(
            new[] { ("list_files", true), ("list_files", false) },
            activity.ToArray());
        // Both brackets carry the tool input's raw JSON (the island uses it to identify the action's target).
        Assert.Equal(2, argsSeen.Count);
        Assert.All(argsSeen, a => Assert.Equal("""{"glob":"*"}""", a));
    }

    // ── The "started" signal precedes execute; "finished" still fires when the tool throws ──

    [Fact]
    public async Task OnToolActivity_StartedBeforeExecute_FinishedFiresEvenWhenToolThrows()
    {
        var observed = new List<(string Name, bool Started)>();
        int callsAtStarted = -1;

        var tool = new RecordingTool(ReadOnlyDescriptor("boom"),
            (_, _) => throw new InvalidOperationException("tool blew up"));
        var registry = RegistryWith(tool);

        var llm = new Fakes.FakeLlmClient(
            Fakes.FakeLlmClient.ToolUse("tu_1", "boom", "{}"),
            Fakes.FakeLlmClient.Text("recovered after the tool failed"));

        using var h = NewHarness(llm, registry, onToolActivity: (n, _, s) =>
        {
            if (s) callsAtStarted = tool.CallCount;   // the (started) signal must precede the execute
            observed.Add((n, s));
        });

        // Resilience (Batch 1): a throwing tool is now CAUGHT and converted to an error tool_result, so the loop
        // CONTINUES (returns the next model turn) instead of aborting. We still assert the "finished" signal fires
        // in the finally so the island never sticks on a running action.
        string reply = await h.Orchestrator.RunAsync("explode", null, default);
        Assert.Equal("recovered after the tool failed", reply); // the throw did not abort the turn

        Assert.Equal(0, callsAtStarted); // (started) fired BEFORE the tool was invoked
        Assert.Equal(
            new[] { ("boom", true), ("boom", false) },
            observed.ToArray());
    }

    // ── Observational only: gate outcome + audit records identical with vs without the callback ──

    [Fact]
    public async Task OnToolActivity_DoesNotAlterGateOutcomeOrAuditRecords()
    {
        // Same scripted model + same tool in both runs; the ONLY difference is whether the callback is supplied.
        static Fakes.FakeLlmClient NewLlm() => new(
            Fakes.FakeLlmClient.ToolUse("tu_1", "list_files", """{"glob":"*"}"""),
            Fakes.FakeLlmClient.Text("You have two files: a.txt and b.txt."));

        // Run WITHOUT the callback.
        var toolA = new RecordingTool(ReadOnlyDescriptor("list_files"), (id, _) => ToolResult.Ok(id, "a.txt\nb.txt"));
        using var hA = NewHarness(NewLlm(), RegistryWith(toolA), onToolActivity: null);
        string finalA = await hA.Orchestrator.RunAsync("what files do I have", null, default);
        var resultA = BlocksOfLastUserTurn(hA.Store).OfType<TurnToolResult>().Single();
        long countA = await hA.Audit.CountAsync();
        var rowsA = hA.AuditRows();

        // Run WITH the callback.
        var toolB = new RecordingTool(ReadOnlyDescriptor("list_files"), (id, _) => ToolResult.Ok(id, "a.txt\nb.txt"));
        var sink = new List<(string, bool)>();
        using var hB = NewHarness(NewLlm(), RegistryWith(toolB), onToolActivity: (n, _, s) => sink.Add((n, s)));
        string finalB = await hB.Orchestrator.RunAsync("what files do I have", null, default);
        var resultB = BlocksOfLastUserTurn(hB.Store).OfType<TurnToolResult>().Single();
        long countB = await hB.Audit.CountAsync();
        var rowsB = hB.AuditRows();

        // The callback fired (sanity) — but changed nothing observable in the gate pipeline.
        Assert.Equal(new[] { ("list_files", true), ("list_files", false) }, sink.ToArray());

        // Gate outcome identical: final spoken text + the tool_result content/error/id.
        Assert.Equal(finalA, finalB);
        Assert.Equal(resultA.ToolUseId, resultB.ToolUseId);
        Assert.Equal(resultA.IsError, resultB.IsError);
        Assert.Equal(resultA.Content, resultB.Content);

        // Audit records identical: same count and same content fields (action/scope/args_sha256/result)
        // row-for-row. The hash-chain links differ only by timestamp, which is excluded from this content
        // comparison; both chains verify clean.
        Assert.Equal(countA, countB);
        Assert.Equal(rowsA, rowsB);
        Assert.True(await hA.Audit.VerifyChainAsync());
        Assert.True(await hB.Audit.VerifyChainAsync());
    }
}
