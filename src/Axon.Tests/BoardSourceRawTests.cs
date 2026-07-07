using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Locks in the live-board fix: a board SOURCE (e.g. <c>news_lookup</c>) must receive the tool's RAW result
/// for rendering — NOT the §12 untrusted distillation the model⇄tool loop applies. The board serializes the
/// result to the WebView as DATA (a headline list bound to <c>$.news.items</c>); it never re-enters an LLM, so
/// distilling it would (a) flatten the structured items the board binds to into prose, and (b) blank the board
/// when the distiller (a small Haiku call) times out — the exact production bug where "get me the news" showed
/// an empty board (<c>[Untrusted] distillation timed out after 20s — returning fallback</c> → 35-char result).
///
/// <para>The two entry points must DIFFER: <see cref="ReasoningOrchestrator.ExecuteToolGatedAsync"/> (model/fast
/// path) distills; <see cref="ReasoningOrchestrator.ExecuteBoardSourceAsync"/> (board source) does not. Both still
/// run the full §12 gate. Fully OFFLINE — no model, no network.</para>
/// </summary>
public sealed class BoardSourceRawTests
{
    private const string Model = "claude-haiku-4-5";

    /// <summary>Raw structured news body the tool returns — what a board binds <c>$.news.items</c> to.</summary>
    private const string RawNews =
        """{"items":[{"title":"Real headline one","href":"https://ex.com/1"},{"title":"Real headline two","href":"https://ex.com/2"}]}""";

    /// <summary>What the distiller would replace it with (proves the model path summarizes the structure away).</summary>
    private const string Distilled = "(distilled summary — structure flattened)";

    private static readonly JsonElement ObjectSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement;
    private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement;

    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key = Enumerable.Range(0, 32).Select(i => (byte)(0x42 + i)).ToArray();
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    /// <summary>An AppApi-tier, read-only, untrusted-content tool (same posture as <c>news_lookup</c>).</summary>
    private sealed class FakeNewsTool : ITool
    {
        public FakeNewsTool() =>
            Descriptor = new ToolDescriptor(
                "news_lookup", "Fetches news.", ObjectSchema, ToolTier.AppApi,
                CapabilityScope.ReadOnly(touchesUntrustedContent: true));
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(toolUseId, RawNews, untrusted: true));
    }

    /// <summary>Reader that ALWAYS replaces the body with a fixed distilled string (stands in for the LLM call).</summary>
    private sealed class DistillingReader : IUntrustedReader
    {
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default)
            => Task.FromResult(Distilled);
    }

    private sealed class StubGate : IConfirmationGate
    {
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            _ = ConfirmationNeeded;
            return Task.FromResult(true);
        }
    }

    private sealed class PermissiveReadiness : ISafetyReadiness
    {
        public bool DangerousToolsEnabled => true;
        public string? BlockReason => null;
    }

    [Fact]
    public async Task BoardSource_GetsRawResult_While_ModelPath_Distills()
    {
        var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
        registry.Register(new FakeNewsTool());
        var store = new ConversationStore();

        string dir = Path.Combine(Path.GetTempPath(), "axon-boardraw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        try
        {
            var key = new FixedKeyProvider();
            // No model turns are needed — we call the gate entry points directly — but the ctor requires a client.
            var llm = new Fakes.FakeLlmClient(Fakes.FakeLlmClient.Text("unused"));
            var orchestrator = new ReasoningOrchestrator(
                llm, registry, store, new DistillingReader(),
                new SqliteAuditLog(db, key), new StubGate(), new CapabilityEnforcer(),
                new SpendLimiter(db, key, dailyCapUsd: 5m), new TrustPin(),
                new ReasoningOrchestratorOptions(Model, 1024, "You are Axon.", 0.01m));

            // Board source path FIRST: RAW result, so $.news.items still has the real, structured headlines.
            GatedToolResult boardPath = await orchestrator.ExecuteBoardSourceAsync("news_lookup", EmptyArgs, default);
            Assert.False(boardPath.IsError);
            Assert.True(boardPath.ContentIsUntrusted);          // still flagged untrusted (taint bookkeeping)
            Assert.Equal(RawNews, boardPath.Content);           // but NOT distilled
            Assert.Contains("Real headline one", boardPath.Content);
            Assert.Contains("Real headline two", boardPath.Content);

            // The board refresh must NOT pollute the conversation channels (a background timer is not a turn).
            Assert.Empty(store.Untrusted);
            Assert.Empty(store.Privileged);

            // Model / fast path: the SAME tool's untrusted content IS distilled (structure summarized away)
            // and the raw body is appended to the Untrusted channel — the deliberate contrast with the board path.
            GatedToolResult modelPath = await orchestrator.ExecuteToolGatedAsync("news_lookup", EmptyArgs, default);
            Assert.False(modelPath.IsError);
            Assert.True(modelPath.ContentIsUntrusted);
            Assert.Equal(Distilled, modelPath.Content);
            Assert.DoesNotContain("Real headline", modelPath.Content);
            Assert.NotEmpty(store.Untrusted);                   // model path DID append raw body to untrusted channel
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
