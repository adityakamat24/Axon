using System.Text.Json;

namespace Axon.Core;

// ── LLM client abstraction ───────────────────────────────────────────────────
// A provider-neutral surface over the Anthropic Messages API. The orchestrator
// depends only on these types, so it is fully testable against a FakeLlmClient and
// the real AnthropicLlmClient (Axon.Reasoning) is swappable.

public enum ThinkingMode { Off, Adaptive }

public enum ToolChoiceMode { Auto, Any, None, Tool }

/// <summary>How the model may use tools this turn (maps to Anthropic tool_choice).</summary>
public readonly record struct ToolChoice(ToolChoiceMode Mode, string? ToolName = null)
{
    public static ToolChoice Auto => new(ToolChoiceMode.Auto);
    public static ToolChoice Any => new(ToolChoiceMode.Any);
    public static ToolChoice None => new(ToolChoiceMode.None);
    public static ToolChoice Force(string toolName) => new(ToolChoiceMode.Tool, toolName);
}

/// <summary>
/// A system-prompt block. Exactly one block in a request should set
/// <see cref="CacheBreakpoint"/> = true (the LAST stable one), which places the single
/// cache_control breakpoint so tools+system are cached together (AXON_PRD.md §11 / caching).
/// </summary>
public sealed record SystemBlock(string Text, bool CacheBreakpoint = false);

public sealed record LlmRequest(
    string Model,
    IReadOnlyList<SystemBlock> System,
    IReadOnlyList<ToolDescriptor> Tools,
    IReadOnlyList<Turn> Messages,
    int MaxTokens,
    ThinkingMode Thinking = ThinkingMode.Off,
    string? Effort = null,                 // null for Haiku (which rejects the param)
    ToolChoice ToolChoice = default,       // default(ToolChoice) == Auto
    bool DisableParallelToolUse = false,
    // When true, tools whose ToolDescriptor.DeferLoading is set are sent with defer_loading:true and the
    // server-side tool-search tool (regex variant) is prepended so the model loads them on demand (token
    // control, §3.4). When false (the default), DeferLoading is IGNORED and every tool is sent normally —
    // so the cached prefix shape is byte-identical to before this feature when the flag is off.
    bool DeferToolLoading = false);

public sealed record LlmUsage(
    int InputTokens,
    int OutputTokens,
    int CacheReadInputTokens,
    int CacheCreationInputTokens);

// Streaming events mirror the Anthropic SSE shape closely so the orchestrator owns the
// accumulation (input_json_delta → parse at content_block_stop) and that logic is testable.
public abstract record LlmStreamEvent;
public sealed record TextDelta(string Text) : LlmStreamEvent;
public sealed record ThinkingDelta(string Text) : LlmStreamEvent;
public sealed record ContentBlockStart(int Index, string BlockType, string? ToolUseId = null, string? ToolName = null) : LlmStreamEvent;
public sealed record ToolInputDelta(int Index, string PartialJson) : LlmStreamEvent;
public sealed record ContentBlockStop(int Index) : LlmStreamEvent;
public sealed record MessageComplete(string StopReason, LlmUsage Usage) : LlmStreamEvent;

public interface ILlmClient
{
    IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, CancellationToken ct = default);
    /// <summary>Pre-flight token estimate for the spend cap (Anthropic count_tokens).</summary>
    Task<int> CountInputTokensAsync(LlmRequest request, CancellationToken ct = default);
}

// ── Speech providers (swappable; AXON_PRD.md §13/§17) ────────────────────────

/// <summary>Streaming speech-to-text. The event surface matches the scaffold's AssemblyAI client.</summary>
public interface ISttProvider : IAsyncDisposable
{
    event Action<string>? InterimTranscriptReceived;
    event Action<string>? FinalTranscriptReceived;  // fires even with "" (silence)
    event Action? ReceiveLoopEnded;
    Task ConnectAsync(CancellationToken ct = default);
    Task SendAudioAsync(byte[] pcm16);
    Task FinalizeAsync(CancellationToken ct = default);  // AssemblyAI u3: {"type":"ForceEndpoint"}
}

/// <summary>Low-latency text-to-speech with the spinner-covers-fetch hook.</summary>
public interface ITtsProvider : IDisposable
{
    event Action? PlaybackStarting;  // fired the instant audio actually begins
    Task SpeakAsync(string text, CancellationToken ct = default);
    void StopPlayback();
}

/// <summary>
/// Generate-to-bytes seam for the OFFLINE local voices (Piper / Kokoro): synthesize a reply to a self-contained
/// WAV the PHONE companion can play, WITHOUT routing the audio through the PC's NAudio device. Implemented by the
/// local TTS services alongside <see cref="ITtsProvider"/> — it REUSES the same loaded engine (no second model
/// instance), so when the phone is voiced locally there is no extra RAM and no sound on the desk speakers.
/// </summary>
public interface IWavTts
{
    /// <summary>
    /// Synthesizes <paramref name="text"/> to a complete WAV (16-bit PCM) byte array. Returns an empty array for
    /// empty input. Never plays on the PC. Throws only on a genuine engine/model failure (the caller falls back).
    /// </summary>
    Task<byte[]> GenerateWavAsync(string text, CancellationToken ct = default);
}

/// <summary>
/// Microphone capture surface the voice loop drives (start on key-down, stop on key-up). Abstracted so the
/// full push-to-talk state machine can be tested WITHOUT opening a real WASAPI device (which throws on a
/// machine with no default capture device). The real implementation is the scaffold's WASAPI capture.
/// </summary>
public interface IAudioCapture : IDisposable
{
    event Action<byte[]>? AudioChunkAvailable; // PCM16 frames as captured
    event Action<float>? PowerLevelChanged;    // 0..1 mic level for the UI
    /// <summary>
    /// Fires when capture stops UNEXPECTEDLY mid-session — the device vanished (a Bluetooth headset dropped, a
    /// USB mic was unplugged), NOT a normal <see cref="Stop"/>. Lets the voice loop abort the in-flight turn
    /// with a distinct "microphone disconnected" notice instead of hanging on a dead device.
    /// </summary>
    event Action? CaptureLost;
    void Start();
    void Stop();
}

/// <summary>Produces an embedding vector for a piece of text (local ONNX by default).</summary>
public interface IEmbedder
{
    string ModelId { get; }
    int Dimension { get; }
    Task<float[]> EmbedAsync(string text, CancellationToken ct = default);
}
