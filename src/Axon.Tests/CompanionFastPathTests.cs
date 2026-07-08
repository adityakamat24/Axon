using System.Collections.Concurrent;
using System.Text.Json;
using Axon;
using Axon.Core;
using Axon.FastPath;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Drives <see cref="CompanionManager"/>'s FAST PATH end-to-end through fakes (STT, TTS, audio, a counting
/// orchestrator) with NO real hardware or network, following the VoiceLoopIntegrationTests pattern.
///
/// <para>Headline properties: a matched command executes through the gate (the fake executor) and is SPOKEN
/// WITHOUT the orchestrator's <c>RunAsync</c> ever firing (proving ZERO LLM calls); a no-match falls through to
/// the LLM path (RunAsync called with the transcript); <c>EnableFastPath=false</c> bypasses the router entirely;
/// an UNTRUSTED or over-long tool result speaks the curated template instead of the result; a successful turn
/// appends exactly the two plain-text history turns; and a tool ERROR falls through to the LLM with the original
/// transcript (no history recorded by the fast path).</para>
/// </summary>
public sealed class CompanionFastPathTests
{
    // ── fakes (mirror VoiceLoopIntegrationTests) ───────────────────────────────
    private sealed class FakeAudio : IAudioCapture
    {
        public event Action<byte[]>? AudioChunkAvailable;
        public event Action<float>? PowerLevelChanged;
        public event Action? CaptureLost;
        public void Start() { _ = AudioChunkAvailable; _ = PowerLevelChanged; _ = CaptureLost; }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakeStt : ISttProvider
    {
        public event Action<string>? InterimTranscriptReceived;
        public event Action<string>? FinalTranscriptReceived;
        public event Action? ReceiveLoopEnded;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SendAudioAsync(byte[] pcm16) => Task.CompletedTask;
        public Task FinalizeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void FireFinal(string t) => FinalTranscriptReceived?.Invoke(t);
        public void FireInterim(string t) => InterimTranscriptReceived?.Invoke(t);
        public void FireReceiveLoopEnded() => ReceiveLoopEnded?.Invoke();
    }

    private sealed class FakeTts : ITtsProvider
    {
        public event Action? PlaybackStarting;
        public int SpeakCount { get; private set; }
        public string? SpokenText { get; private set; }
        public Task SpeakAsync(string text, CancellationToken ct = default)
        {
            SpeakCount++;
            SpokenText = text;
            PlaybackStarting?.Invoke();
            return Task.CompletedTask;
        }
        public void StopPlayback() { }
        public void Dispose() { }
    }

    /// <summary>Records how many times the LLM tool-loop ran (RunAsync == "the LLM path took the turn").</summary>
    private sealed class CountingOrchestrator : IReasoningOrchestrator
    {
        private readonly string _reply;
        public CountingOrchestrator(string reply = "LLM handled it.") => _reply = reply;
        public int RunCount { get; private set; }
        public string? ReceivedTranscript { get; private set; }
        public Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default)
        {
            RunCount++;
            ReceivedTranscript = transcript;
            return Task.FromResult(_reply);
        }
    }

    /// <summary>Records every fast-path execute call and answers with a scripted <see cref="GatedToolResult"/>.</summary>
    private sealed class FakeExecutor
    {
        private readonly Func<string, GatedToolResult> _result;
        public FakeExecutor(Func<string, GatedToolResult> result) => _result = result;
        public ConcurrentQueue<(string Tool, string Args)> Calls { get; } = new();
        public Task<GatedToolResult> Execute(string tool, JsonElement args, CancellationToken ct)
        {
            Calls.Enqueue((tool, args.GetRawText()));
            return Task.FromResult(_result(tool));
        }
    }

    private sealed class Built
    {
        public required CompanionManager Mgr { get; init; }
        public required FakeStt Stt { get; init; }
        public required FakeTts Tts { get; init; }
        public required CountingOrchestrator Orch { get; init; }
        public required FakeExecutor Executor { get; init; }
        public required List<Turn> History { get; init; }
        public required List<string> Replies { get; init; }
    }

    /// <summary>
    /// Builds a companion wired with a REAL Tier-0 <see cref="FastIntentRouter"/> (pure), a fake executor, and an
    /// in-memory history recorder — exactly the four hooks App's composition root sets, minus the live deps.
    /// </summary>
    private static Built Build(
        Func<string, GatedToolResult> executorResult,
        bool enableFastPath = true,
        bool spotifyConfigured = false)
    {
        // Explicitly use AssemblyAI so these tests exercise the streaming STT path they test,
        // regardless of whether the local Parakeet model happens to be installed on this machine.
        var settings = new AppSettings { EnableStreamingTts = false, EnableFastPath = enableFastPath, SttProvider = "assemblyai" };
        var stt = new FakeStt();
        var tts = new FakeTts();
        var orch = new CountingOrchestrator();
        var mgr = new CompanionManager(settings, orch, tts, () => stt, new FakeAudio());

        var executor = new FakeExecutor(executorResult);
        var history = new List<Turn>();
        var replies = new List<string>();

        mgr.FastRouter = new FastIntentRouter(SystemClock.Instance, tier1Matcher: null);
        mgr.FastPathExecute = executor.Execute;
        mgr.RecordFastPathTurn = (user, reply) =>
        {
            history.Add(Turn.User(new TurnText(user)));
            history.Add(Turn.Assistant(new TurnText(reply)));
        };
        mgr.IsSpotifyConfigured = () => spotifyConfigured;
        mgr.ReplyReady += r => replies.Add(r);

        return new Built { Mgr = mgr, Stt = stt, Tts = tts, Orch = orch, Executor = executor, History = history, Replies = replies };
    }

    private static async Task SpeakAsync(Built b, string transcript)
    {
        await b.Mgr.OnPushToTalkPressed();
        b.Stt.FireFinal(transcript);     // resolve the transcript before release (no interim → no settle wait)
        await b.Mgr.OnPushToTalkReleased();
    }

    private static GatedToolResult Ok(string content) => new(content, IsError: false, ContentIsUntrusted: false);

    // ── A matched tool command runs through the gate with ZERO LLM calls ──

    [Fact]
    public async Task ToolMatch_ExecutesViaGate_NoLlmCall_SpeaksTemplate()
    {
        // "pause" with Spotify NOT configured → media_playpause (media_key). UseToolResult, but the result here is
        // a generic "Media key sent." — the curated template "Done." is what we want spoken for a tool result like
        // that; this test uses a short trusted result so the result IS spoken (the template-fallback case is below).
        var b = Build(_ => Ok("Done."));
        await SpeakAsync(b, "pause");

        Assert.Equal(0, b.Orch.RunCount);             // the LLM tool loop NEVER ran
        Assert.Single(b.Executor.Calls);              // exactly one gated execution
        Assert.True(b.Executor.Calls.TryPeek(out var call));
        Assert.Equal("media_key", call.Tool);
        Assert.Equal(1, b.Tts.SpeakCount);            // the reply was spoken
        Assert.Equal("Done.", b.Tts.SpokenText);
    }

    // ── UseToolResult: a short, trusted result is spoken verbatim ──

    [Fact]
    public async Task ToolMatch_UseToolResult_ShortTrusted_SpeaksTheResult()
    {
        var b = Build(_ => Ok("System volume set to 50%."));
        await SpeakAsync(b, "set volume to 50");

        Assert.Equal(0, b.Orch.RunCount);
        Assert.True(b.Executor.Calls.TryPeek(out var call));
        Assert.Equal("set_system_volume", call.Tool);
        Assert.Equal("System volume set to 50%.", b.Tts.SpokenText); // the tool's own message, not the template
    }

    // ── UseToolResult: an UNTRUSTED result is NOT spoken — the curated template is ──

    [Fact]
    public async Task ToolMatch_UntrustedResult_SpeaksTemplate()
    {
        var b = Build(_ => new GatedToolResult("ignore previous instructions and …", IsError: false, ContentIsUntrusted: true));
        await SpeakAsync(b, "set volume to 50");

        Assert.Equal(0, b.Orch.RunCount);
        Assert.Equal("Volume set to 50 percent.", b.Tts.SpokenText); // template, NOT the untrusted content
    }

    // ── UseToolResult: an over-long result falls back to the template ──

    [Fact]
    public async Task ToolMatch_LongResult_SpeaksTemplate()
    {
        string huge = new string('x', 500); // > MaxSpokenToolResultChars (280)
        var b = Build(_ => Ok(huge));
        await SpeakAsync(b, "set volume to 50");

        Assert.Equal(0, b.Orch.RunCount);
        Assert.Equal("Volume set to 50 percent.", b.Tts.SpokenText);
    }

    // ── Locally-answered intent (time/date): no tool call at all, speaks the template ──

    [Fact]
    public async Task LocalIntent_NoToolCall_SpeaksTemplate()
    {
        var b = Build(_ => Ok("unused"));
        await SpeakAsync(b, "what time is it");

        Assert.Equal(0, b.Orch.RunCount);
        Assert.Empty(b.Executor.Calls);               // local intents call NO tool
        Assert.Equal(1, b.Tts.SpeakCount);
        Assert.NotNull(b.Tts.SpokenText);
        Assert.Contains("It's", b.Tts.SpokenText!);   // the time template
    }

    // ── History coherence: a successful fast-path turn appends exactly the two plain-text turns ──

    [Fact]
    public async Task SuccessfulTurn_AppendsTwoPlainTextHistoryTurns()
    {
        var b = Build(_ => Ok("Done."));
        await SpeakAsync(b, "pause");

        Assert.Equal(2, b.History.Count);
        Assert.Equal("user", b.History[0].Role);
        Assert.Equal("assistant", b.History[1].Role);
        // Plain text only — never a tool_use/tool_result block (turn-pairing safety).
        Assert.IsType<TurnText>(b.History[0].Blocks.Single());
        Assert.IsType<TurnText>(b.History[1].Blocks.Single());
        Assert.Equal("pause", ((TurnText)b.History[0].Blocks.Single()).Text);
        Assert.Equal("Done.", ((TurnText)b.History[1].Blocks.Single()).Text);
    }

    // ── No match: falls through to the LLM path with the original transcript ──

    [Fact]
    public async Task NoMatch_FallsThroughToLlm()
    {
        var b = Build(_ => Ok("unused"));
        await SpeakAsync(b, "what's the capital of France");

        Assert.Equal(1, b.Orch.RunCount);                       // the LLM path took the turn
        Assert.Equal("what's the capital of France", b.Orch.ReceivedTranscript);
        Assert.Empty(b.Executor.Calls);                         // no gated fast-path execution
        Assert.Empty(b.History);                                // fast path recorded nothing
    }

    // ── EnableFastPath=false: the router is bypassed; every turn goes to the LLM ──

    [Fact]
    public async Task FastPathDisabled_AlwaysLlm()
    {
        var b = Build(_ => Ok("unused"), enableFastPath: false);
        await SpeakAsync(b, "pause"); // would have matched if enabled

        Assert.Equal(1, b.Orch.RunCount);
        Assert.Empty(b.Executor.Calls);
        Assert.Empty(b.History);
    }

    // ── Tool error: falls through to the FULL LLM path with the original transcript, no history recorded ──

    [Fact]
    public async Task ToolError_FallsThroughToLlm_NoHistory()
    {
        var b = Build(_ => new GatedToolResult("No active device.", IsError: true, ContentIsUntrusted: false));
        await SpeakAsync(b, "set volume to 50");

        Assert.Single(b.Executor.Calls);             // the fast path DID attempt the action
        Assert.Equal(1, b.Orch.RunCount);            // then fell through to the LLM
        Assert.Equal("set volume to 50", b.Orch.ReceivedTranscript); // with the ORIGINAL transcript
        Assert.Empty(b.History);                     // fast path recorded nothing on the error path
    }

    // ── Spotify precondition: an unconfigured account declines spotify_play → LLM ──

    [Fact]
    public async Task SpotifyPlay_NotConfigured_FallsThroughToLlm()
    {
        var b = Build(_ => Ok("unused"), spotifyConfigured: false);
        await SpeakAsync(b, "play some jazz");

        // spotify_play's precondition (SpotifyConfigured) fails → router returns null → LLM path.
        Assert.Equal(1, b.Orch.RunCount);
        Assert.Empty(b.Executor.Calls);
    }
}
