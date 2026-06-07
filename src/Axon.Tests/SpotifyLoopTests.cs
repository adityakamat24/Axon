using System.Text.Json;
using System.Runtime.Versioning;
using Axon.Actions;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// END-TO-END integration of a tier-2 AppApi (Spotify) tool through the REAL
/// <see cref="ReasoningOrchestrator"/> gate pipeline (AXON_PRD.md §8/§12). It is the Spotify analogue of
/// <see cref="ActionLoopIntegrationTests"/>, but proves the OPPOSITE property at the confirmation layer:
/// playback is benign and reversible, so a NetHosts-only Spotify tool spends no money and writes no file —
/// <see cref="CapabilityScope.IsDangerous"/> is false — and therefore the §12 confirmation gate must NEVER
/// fire, yet every call is still bracketed by the append-only audit log.
///
/// <para>The whole stack is real except the two network edges (the model and Spotify), which are fakes so
/// the test is fully offline:</para>
/// <list type="bullet">
///   <item>a scripted <see cref="Axon.Tests.Fakes.FakeLlmClient"/> for the model side (no network);</item>
///   <item>the REAL safety substrate — <see cref="SqliteAuditLog"/> on a temp <see cref="AxonDatabase"/>
///   with a fixed-key fake <see cref="IAppKeyProvider"/>, the real <see cref="CapabilityEnforcer"/>, real
///   <see cref="TrustPin"/>, real <see cref="SpendLimiter"/>, a real <see cref="ConfirmationGate"/>, and a
///   <see cref="ToolRegistry"/> opened by <see cref="SafetyReadiness"/>(true);</item>
///   <item>a RECORDING fake <see cref="ISpotifyService"/> that captures the exact arguments the tool
///   forwarded and returns a scripted <see cref="SpotifyResult"/> — no SpotifyClient, OAuth, or HTTP.</item>
/// </list>
///
/// <para>Two scenarios: (1) HAPPY PATH — the model calls <c>spotify_play {query, kind:"playlist"}</c> then
/// ends the turn; the fake service receives <c>PlayAsync("low energy instrumental","playlist")</c>, the
/// confirmation gate is NEVER raised, two audit records (dispatched + ok) bracket the execute and the hash
/// chain verifies clean, and a follow-up <c>spotify_now_playing</c> returns a TRUSTED (non-untrusted)
/// tool_result. (2) NOT CONNECTED — the fake returns <see cref="SpotifyStatus.NotConnected"/>; the
/// tool_result carries the "connect Spotify from the tray" message as an is_error result, with no crash.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SpotifyLoopTests
{
    private const string Model = "claude-haiku-4-5";

    private static ReasoningOrchestratorOptions Options() =>
        new(Model, MaxTokens: 1024, SystemPrompt: "You are Axon.", EstimatedUsdPerCall: 0.01m);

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

    /// <summary>
    /// A RECORDING <see cref="ISpotifyService"/>: it captures the call arguments the tool forwarded and
    /// returns a scripted <see cref="SpotifyResult"/> — no SpotifyClient, no OAuth, no network. This is the
    /// Spotify analogue of the real-but-temp-scoped SystemActions in <see cref="ActionLoopIntegrationTests"/>:
    /// the orchestrator chain is real; only the connected-service edge is faked.
    /// </summary>
    private sealed class RecordingSpotifyService : ISpotifyService
    {
        /// <summary>The result every op returns. Tests overwrite this to drive the happy / not-connected paths.</summary>
        public SpotifyResult Next = SpotifyResult.Ok("ok");

        public int PlayCalls;
        public string? LastPlayQuery;
        public string? LastPlayKind;
        public int NowPlayingCalls;

        public Task<SpotifyResult> PlayAsync(string query, string kind, CancellationToken ct = default)
        {
            PlayCalls++;
            LastPlayQuery = query;
            LastPlayKind = kind;
            return Task.FromResult(Next);
        }

        public Task<SpotifyResult> PauseAsync(CancellationToken ct = default) => Task.FromResult(Next);
        public Task<SpotifyResult> ResumeAsync(CancellationToken ct = default) => Task.FromResult(Next);
        public Task<SpotifyResult> NextAsync(CancellationToken ct = default) => Task.FromResult(Next);
        public Task<SpotifyResult> PreviousAsync(CancellationToken ct = default) => Task.FromResult(Next);
        public Task<SpotifyResult> SetVolumeAsync(int percent, CancellationToken ct = default) => Task.FromResult(Next);

        public Task<SpotifyResult> NowPlayingAsync(CancellationToken ct = default)
        {
            NowPlayingCalls++;
            return Task.FromResult(Next);
        }

        public Task<NowPlayingInfo?> GetNowPlayingAsync(CancellationToken ct = default) =>
            Task.FromResult<NowPlayingInfo?>(null);
    }

    /// <summary>The full real-stack harness over a temp DB; disposes it on Dispose.</summary>
    private sealed class Harness : IDisposable
    {
        public required ReasoningOrchestrator Orchestrator { get; init; }
        public required ConversationStore Store { get; init; }
        public required SqliteAuditLog Audit { get; init; }
        public required ConfirmationGate Gate { get; init; }
        public required AxonDatabase Db { get; init; }
        public required RecordingSpotifyService Spotify { get; init; }
        public required string Dir { get; init; }

        /// <summary>Set true if the real <see cref="ConfirmationGate"/> ever raised its event (it must not for playback).</summary>
        public bool GateRaised { get; set; }

        public void Dispose()
        {
            Db.Dispose();
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>A tool-less reader; Spotify results are trusted status strings, so it is never invoked.</summary>
    private sealed class StubReader : IUntrustedReader
    {
        public Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default) =>
            Task.FromResult(rawBody);
    }

    private static IReadOnlyList<TurnBlock> BlocksOfLastUserTurn(ConversationStore store) =>
        store.Privileged.Last(t => t.Role == "user").Blocks;

    private static string JsonArg(object obj) => JsonSerializer.Serialize(obj);

    // ── (1) HAPPY PATH: spotify_play executes, gate never fires, audit brackets the execute, chain verifies ─

    [Fact]
    public async Task SpotifyPlay_Playlist_Executes_NoConfirmation_AuditsBracketExecute_ChainVerifies()
    {
        const string query = "low energy instrumental";

        using var h = NewHarness(
            new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_play", "spotify_play",
                    JsonArg(new { query, kind = "playlist" })),
                Fakes.FakeLlmClient.Text("Playing a low-energy instrumental playlist.")),
            new RecordingSpotifyService { Next = SpotifyResult.Ok("Playing the playlist Peaceful Piano.") });

        long auditBefore = await h.Audit.CountAsync();
        string final = await h.Orchestrator.RunAsync("put on something low energy and instrumental", null, default);

        // The fake connected-service received the play call with the query forwarded verbatim and kind mapped.
        Assert.Equal(1, h.Spotify.PlayCalls);
        Assert.Equal(query, h.Spotify.LastPlayQuery);
        Assert.Equal("playlist", h.Spotify.LastPlayKind);

        // The loop completed with the model's end_turn text.
        Assert.Equal("Playing a low-energy instrumental playlist.", final);

        // Playback is benign (NetHosts-only, no money, no FsWrite) — the confirmation gate must NEVER have fired.
        Assert.False(h.GateRaised, "playback is benign; the confirmation gate must NOT be raised");

        // The tool_result for the play is a SUCCESS (not an error) and is TRUSTED first-party metadata.
        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.Equal("tu_play", result.ToolUseId);
        Assert.False(result.IsError);
        Assert.Equal("Playing the playlist Peaceful Piano.", result.Content);

        // Exactly two audit records bracketed the execute: a "dispatched" then an outcome ("ok").
        Assert.Equal(auditBefore + 2, await h.Audit.CountAsync());

        // The hash chain still verifies clean after recording the dispatch + result.
        Assert.True(await h.Audit.VerifyChainAsync(), "audit chain must verify after the benign play");
    }

    // ── (1b) now_playing returns a TRUSTED (non-untrusted) tool_result — first-party playback metadata ──

    [Fact]
    public async Task SpotifyNowPlaying_ReturnsTrustedToolResult_NotUntrusted()
    {
        using var h = NewHarness(
            new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_np", "spotify_now_playing", "{}"),
                Fakes.FakeLlmClient.Text("Bohemian Rhapsody by Queen is playing.")),
            new RecordingSpotifyService { Next = SpotifyResult.Ok("Now playing Bohemian Rhapsody by Queen.") });

        long auditBefore = await h.Audit.CountAsync();
        string final = await h.Orchestrator.RunAsync("what's playing?", null, default);

        Assert.Equal(1, h.Spotify.NowPlayingCalls);
        Assert.Equal("Bohemian Rhapsody by Queen is playing.", final);
        Assert.False(h.GateRaised, "now_playing is a benign read; the confirmation gate must NOT be raised");

        // The result re-enters the privileged loop DIRECTLY (it is trusted) — not routed through the
        // untrusted reader. We prove "trusted" by the verbatim content + a clean is_error=false result;
        // an untrusted body would have been replaced by the reader's extract before the privileged turn.
        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.Equal("tu_np", result.ToolUseId);
        Assert.False(result.IsError);
        Assert.Equal("Now playing Bohemian Rhapsody by Queen.", result.Content);

        Assert.Equal(auditBefore + 2, await h.Audit.CountAsync());
        Assert.True(await h.Audit.VerifyChainAsync());
    }

    // ── (2) NOT CONNECTED: the tool_result carries the connect hint as an is_error result; no crash ────────

    [Fact]
    public async Task SpotifyPlay_NotConnected_ToolResultCarriesConnectHint_IsError_NoCrash()
    {
        const string connectHint = "Connect Spotify from the tray menu first.";

        using var h = NewHarness(
            new Fakes.FakeLlmClient(
                Fakes.FakeLlmClient.ToolUse("tu_play", "spotify_play",
                    JsonArg(new { query = "About You by The 1975", kind = "track" })),
                Fakes.FakeLlmClient.Text("Spotify isn't connected — use Connect Spotify in the tray.")),
            new RecordingSpotifyService
            {
                Next = new SpotifyResult(SpotifyStatus.NotConnected, connectHint),
            });

        long auditBefore = await h.Audit.CountAsync();
        string final = await h.Orchestrator.RunAsync("play About You by The 1975", null, default);

        // The play op was still attempted (the service decides it's not connected, not the gate).
        Assert.Equal(1, h.Spotify.PlayCalls);
        Assert.Equal("Spotify isn't connected — use Connect Spotify in the tray.", final);

        // No confirmation, no crash — the not-connected status surfaces as an is_error tool_result that
        // relays the spoken connect hint verbatim, so the model can read it aloud.
        Assert.False(h.GateRaised);
        var result = BlocksOfLastUserTurn(h.Store).OfType<TurnToolResult>().Single();
        Assert.Equal("tu_play", result.ToolUseId);
        Assert.True(result.IsError);
        Assert.Equal(connectHint, result.Content);

        // Even a not-connected attempt is bracketed by two audit records (dispatched + error) and verifies.
        Assert.Equal(auditBefore + 2, await h.Audit.CountAsync());
        Assert.True(await h.Audit.VerifyChainAsync());
    }

    // ── build helper ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a harness over a fresh temp DB with the REAL safety substrate, a REAL <see cref="ToolRegistry"/>
    /// (opened by <see cref="SafetyReadiness"/>(true) — fine, since the Spotify tools are not dangerous and so
    /// register regardless), the seven <c>spotify_*</c> tools over a recording fake service, and the real
    /// <see cref="ConfirmationGate"/> wired to flip <see cref="Harness.GateRaised"/> if it is ever asked.
    /// </summary>
    private static Harness NewHarness(Axon.Tests.Fakes.FakeLlmClient llm, RecordingSpotifyService spotify)
    {
        string dir = Path.Combine(Path.GetTempPath(), "axon-spotify-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var db = new AxonDatabase(Path.Combine(dir, "axon.db"));
        var key = new FixedKeyProvider();
        var audit = new SqliteAuditLog(db, key);
        var enforcer = new CapabilityEnforcer();
        var trustPin = new TrustPin();
        var spend = new SpendLimiter(db, key, dailyCapUsd: 5m);
        var store = new ConversationStore();
        var gate = new ConfirmationGate();

        // Real registry + real (open) SafetyReadiness. The Spotify tools are NetHosts-only (not dangerous),
        // so they register regardless of the gate — proving a tier-2 AppApi tool needs no readiness gate.
        var registry = new ToolRegistry(enforcer, new SafetyReadiness(enabled: true));
        foreach (ITool tool in SpotifyToolFactory.CreateAll(spotify))
            registry.Register(tool);

        var orchestrator = new ReasoningOrchestrator(
            llm, registry, store, new StubReader(), audit, gate, enforcer, spend, trustPin, Options());

        var harness = new Harness
        {
            Orchestrator = orchestrator,
            Store = store,
            Audit = audit,
            Gate = gate,
            Db = db,
            Spotify = spotify,
            Dir = dir,
        };

        // If the gate is EVER raised for a Spotify tool, that is a bug (playback is benign). Record it and
        // deny, so the assertion (GateRaised == false) catches a regression rather than the test hanging.
        gate.ConfirmationNeeded += (_, tcs) =>
        {
            harness.GateRaised = true;
            tcs.TrySetResult(false);
        };

        return harness;
    }
}
