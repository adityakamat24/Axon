using System.Collections.Generic;
using Axon.Actions;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// OFFLINE coverage of the vision image-attachment seam in <see cref="ReasoningOrchestrator"/>: when the
/// model calls the real <see cref="LookAtScreenTool"/> (an <see cref="IImageProducingTool"/>) and then ends
/// its turn, the orchestrator must place the tool's text <c>tool_result</c> AND a <see cref="TurnImage"/>
/// (the captured frame) into the SAME follow-up user turn, and the audit log must record the tool's
/// dispatch + ok. Capture is stubbed (a CI desktop may be blank), so we assert the PLUMBING — that the image
/// rides alongside the tool_result with the matching id — not the pixel content.
/// </summary>
public sealed class LookAtScreenLoopTests
{
    private const string Model = "claude-haiku-4-5";

    /// <summary>A fixed, DPAPI-independent 32-byte HMAC key (mirrors the other audit tests).</summary>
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

    /// <summary>A stubbed capture: one fake monitor frame with a known base64 payload (no real desktop needed).</summary>
    private static IReadOnlyList<ScreenshotResult> FakeCapture() => new[]
    {
        new ScreenshotResult(
            JpegBytes: new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, // minimal JPEG SOI/EOI marker bytes
            Base64: "/9j/2Q==",                               // base64 of the bytes above
            Label: "Display 'FAKE' (primary display with cursor)",
            Bounds: new PixelRect(0, 0, 1920, 1080)),
    };

    [Fact]
    public async Task LookAtScreen_then_endTurn_attaches_image_beside_toolResult_and_audits_dispatch_ok()
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-vision-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        try
        {
            var key = new FixedKeyProvider();
            var audit = new SqliteAuditLog(db, key);
            var store = new ConversationStore();

            // The real tool, fed a stubbed capture so it never touches the live desktop.
            var lookTool = new LookAtScreenTool(FakeCapture);
            var registry = new ToolRegistry(new CapabilityEnforcer(), new PermissiveReadiness());
            registry.Register(lookTool);

            // Script: model calls look_at_screen (no args), then ends its turn.
            var llm = new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_look", "look_at_screen", "{}"),
                Fakes.FakeLlmClient.Text("Your screen shows the desktop."));

            var orchestrator = new ReasoningOrchestrator(
                llm,
                registry,
                store,
                new RecordingReader("(distilled: a desktop)"), // the frame is untrusted → reader distills the text
                audit,
                confirmationGate: new StubGate(true),
                enforcer: new CapabilityEnforcer(),
                spendLimiter: new SpendLimiter(db, key, dailyCapUsd: 5m),
                trustPin: new TrustPin(),
                options: new ReasoningOrchestratorOptions(Model, MaxTokens: 512, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m));

            long auditBefore = await audit.CountAsync();
            string final = await orchestrator.RunAsync("what's on my screen", null, default);

            Assert.Equal("Your screen shows the desktop.", final);

            // The follow-up user turn carries BOTH the tool_result (matching id) AND a TurnImage.
            Turn followUp = store.Privileged.First(t =>
                t.Role == "user" && t.Blocks.Any(b => b is TurnToolResult));

            var result = followUp.Blocks.OfType<TurnToolResult>().Single();
            Assert.Equal("tu_look", result.ToolUseId);
            Assert.False(result.IsError);

            var image = followUp.Blocks.OfType<TurnImage>().Single();
            Assert.Equal("image/jpeg", image.MediaType);
            Assert.Equal("/9j/2Q==", image.Base64Data);

            // The image came AFTER its tool_result in the same turn (ordering preserved).
            int resultIdx = followUp.Blocks.ToList().FindIndex(b => b is TurnToolResult);
            int imageIdx = followUp.Blocks.ToList().FindIndex(b => b is TurnImage);
            Assert.True(imageIdx > resultIdx, "the image must follow its tool_result in the same user turn");

            // The image was handed over exactly once (the stash is now empty for that id).
            Assert.False(lookTool.TryTakeImage("tu_look", out _));

            // Audit recorded the tool's dispatch + ok (two appends bracketing the execute), and the chain verifies.
            Assert.Equal(auditBefore + 2, await audit.CountAsync());
            Assert.True(await audit.VerifyChainAsync(), "audit chain must verify after the vision loop");

            var rows = db.WithConnection(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT action, result FROM audit ORDER BY seq ASC;";
                using var reader = cmd.ExecuteReader();
                var list = new List<(string Action, string Result)>();
                while (reader.Read())
                    list.Add((reader.GetString(0), reader.GetString(1)));
                return list;
            });

            Assert.Contains(("look_at_screen", "dispatched"), rows);
            Assert.Contains(("look_at_screen", "ok"), rows);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    // ── Local stubs (mirror ToolLoopTests) ──────────────────────────────────────────

    private sealed class RecordingReader : IUntrustedReader
    {
        private readonly string _extract;
        public RecordingReader(string extract) => _extract = extract;
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default)
            => Task.FromResult(_extract);
    }

    private sealed class StubGate : IConfirmationGate
    {
        private readonly bool _answer;
        public StubGate(bool answer) => _answer = answer;
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            _ = ConfirmationNeeded;
            return Task.FromResult(_answer);
        }
    }
}
