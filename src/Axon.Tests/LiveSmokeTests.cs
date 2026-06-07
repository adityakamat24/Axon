using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Axon.Actions;
using Axon.Core;
using Axon.Perception;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// LIVE end-to-end "brain" smoke test — exercises the REAL Anthropic API + the orchestrator's §12
/// gate pipeline + the REAL read-only perception tools, with no mic/STT/TTS (so it needs only an
/// Anthropic key, not the voice keys). It is a NO-OP unless the env var AXON_LIVE_ANTHROPIC_KEY is
/// set, so `dotnet test` in CI never makes a network call or spends money. Run it deliberately:
///   AXON_LIVE_ANTHROPIC_KEY=sk-ant-... dotnet test --filter LiveBrain_AnswersOffScreenSystemQuestion
/// The model's spoken-style reply + a short trace are written to %TEMP%\axon-live-reply.txt.
/// </summary>
public sealed class LiveSmokeTests
{
    private const string SystemPrompt =
        "You are Axon, a voice assistant on the user's Windows PC. Use the tools to read the user's " +
        "files, processes, windows, installed apps, clipboard, and system stats — even when nothing " +
        "relevant is on screen. Prefer calling a tool over guessing.\n" +
        "STYLE (important): your reply is SPOKEN ALOUD, so be brief and precise — at most one or two " +
        "short sentences. Lead with the answer; no preamble or filler (never \"Sure!\", \"Great question\", " +
        "\"I'd be happy to\"). Don't enumerate long lists — give counts and only the few most relevant items. " +
        "If you can't do something yet, say so in one short sentence.";

    [Fact]
    public async Task LiveBrain_AnswersOffScreenSystemQuestion()
    {
        string? key = Environment.GetEnvironmentVariable("AXON_LIVE_ANTHROPIC_KEY");
        if (string.IsNullOrWhiteSpace(key))
            return; // no live key → no-op (keeps CI offline and free)

        string question = Environment.GetEnvironmentVariable("AXON_LIVE_QUESTION")
            ?? "How much free disk space do I have, and is a dotnet process running right now?";

        string dbPath = Path.Combine(Path.GetTempPath(), "axon-live-" + Guid.NewGuid().ToString("N") + ".db");
        var trace = new StringBuilder();
        try
        {
            using var db = new AxonDatabase(dbPath);
            IAppKeyProvider appKey = new FixedAppKey();
            var audit = new SqliteAuditLog(db, appKey);
            var spend = new SpendLimiter(db, appKey, dailyCapUsd: 2.00m);
            var gate = new ConfirmationGate();          // no M1 tool requires it
            var enforcer = new CapabilityEnforcer();
            var trustPin = new TrustPin();
            var readiness = new DefaultSafetyReadiness();

            var llm = new AnthropicLlmClient(key!, null);
            var reader = new UntrustedReader(llm, "claude-haiku-4-5", maxTokens: 512);
            var store = new ConversationStore();

            var registry = new ToolRegistry(enforcer, readiness);
            foreach (ITool tool in PerceptionToolFactory.CreateAll(new PerceptionReads()))
                registry.Register(tool);

            var options = new ReasoningOrchestratorOptions(
                Model: "claude-haiku-4-5", MaxTokens: 1024, SystemPrompt: SystemPrompt, EstimatedUsdPerCall: 0.01m);
            var orchestrator = new ReasoningOrchestrator(
                llm, registry, store, reader, audit, gate, enforcer, spend, trustPin, options);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string reply = await orchestrator.RunAsync(question, screenshots: null, cts.Token);

            long auditCount = await audit.CountAsync();
            bool chainOk = await audit.VerifyChainAsync();

            trace.AppendLine("QUESTION: " + question);
            trace.AppendLine("REPLY: " + reply);
            trace.AppendLine("TOOLS_REGISTERED: " + registry.Descriptors.Count);
            trace.AppendLine("AUDIT_RECORDS: " + auditCount);
            trace.AppendLine("AUDIT_CHAIN_OK: " + chainOk);
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "axon-live-reply.txt"), trace.ToString());

            Assert.False(string.IsNullOrWhiteSpace(reply), "Live reply was empty.");
            Assert.Equal(9, registry.Descriptors.Count);
            Assert.True(chainOk, "Audit chain failed to verify after the live run.");
        }
        catch (Exception ex)
        {
            trace.AppendLine("EXCEPTION: " + ex);
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "axon-live-reply.txt"), trace.ToString());
            throw;
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    private sealed class FixedAppKey : IAppKeyProvider
    {
        private static readonly byte[] Key = new byte[32]
        {
            1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,
            17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32
        };
        public byte[] GetAuditHmacKey() => (byte[])Key.Clone();
    }
}
