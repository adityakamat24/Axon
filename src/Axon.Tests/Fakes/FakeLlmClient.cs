using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Axon.Core;

namespace Axon.Tests.Fakes;

/// <summary>
/// A SCRIPTED, fully-offline <see cref="ILlmClient"/> for the test suite. It NEVER touches the network.
///
/// <para><b>Scripting.</b> Construct it with an ordered queue of <see cref="ScriptedResponse"/>s (or use
/// <see cref="Builder"/>). Each call to <see cref="StreamAsync"/> dequeues the next scripted response and
/// yields its pre-built <see cref="LlmStreamEvent"/> sequence asynchronously. A scripted response models a
/// single assistant message:
/// <list type="bullet">
///   <item><description>optional thinking (emitted as <see cref="ContentBlockStart"/>{thinking} +
///   <see cref="ThinkingDelta"/>s + <see cref="ContentBlockStop"/>),</description></item>
///   <item><description>optional text (emitted as <see cref="ContentBlockStart"/>{text} +
///   <see cref="TextDelta"/>s + <see cref="ContentBlockStop"/>),</description></item>
///   <item><description>zero or more tool_use blocks (each emitted as <see cref="ContentBlockStart"/>{tool_use}
///   carrying id+name + one or more <see cref="ToolInputDelta"/>s + <see cref="ContentBlockStop"/>),</description></item>
///   <item><description>a terminal <see cref="MessageComplete"/> carrying the stop reason + usage.</description></item>
/// </list>
/// Content-block indices are assigned in emission order (thinking, text, then tool_uses), matching the
/// Anthropic SSE shape so the orchestrator's accumulation logic is exercised faithfully.</para>
///
/// <para><b>Recording.</b> Every <see cref="LlmRequest"/> passed to <see cref="StreamAsync"/> is captured in
/// <see cref="ReceivedRequests"/> (in call order) so tests can assert exactly what was sent: echoed assistant
/// content, tool_result turns, the tools array, and system cache-breakpoint placement.</para>
///
/// <para><b>Token counting.</b> <see cref="CountInputTokensAsync"/> returns a configurable constant
/// (<see cref="InputTokenCount"/>, default 100) and records the request too.</para>
///
/// <para>If <see cref="StreamAsync"/> is called more times than there are scripted responses, it throws —
/// an unscripted call is a test bug, not a silent no-op.</para>
/// </summary>
public sealed class FakeLlmClient : ILlmClient
{
    private readonly ConcurrentQueue<ScriptedResponse> _responses;
    private readonly List<LlmRequest> _received = new();
    private readonly object _gate = new();

    public FakeLlmClient(IEnumerable<ScriptedResponse> responses)
    {
        ArgumentNullException.ThrowIfNull(responses);
        _responses = new ConcurrentQueue<ScriptedResponse>(responses);
    }

    public FakeLlmClient(params ScriptedResponse[] responses)
        : this((IEnumerable<ScriptedResponse>)responses) { }

    /// <summary>Constant returned by <see cref="CountInputTokensAsync"/>. Default 100.</summary>
    public int InputTokenCount { get; set; } = 100;

    /// <summary>Every request received by <see cref="StreamAsync"/> OR <see cref="CountInputTokensAsync"/>, in order.</summary>
    public IReadOnlyList<LlmRequest> ReceivedRequests
    {
        get { lock (_gate) { return _received.ToArray(); } }
    }

    /// <summary>Number of scripted responses not yet consumed by <see cref="StreamAsync"/>.</summary>
    public int RemainingResponses => _responses.Count;

    /// <summary>Adds another scripted response to the back of the queue (handy for incremental scripting).</summary>
    public void Enqueue(ScriptedResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        _responses.Enqueue(response);
    }

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate) { _received.Add(request); }

        if (!_responses.TryDequeue(out var response))
            throw new InvalidOperationException(
                $"FakeLlmClient has no scripted response for StreamAsync call #{ReceivedRequests.Count}. " +
                "Script one more response (e.g. via FakeLlmClient.Builder) for each expected model turn.");

        foreach (var evt in response.ToEvents())
        {
            ct.ThrowIfCancellationRequested();
            yield return evt;
            await Task.Yield(); // make the enumeration genuinely asynchronous
        }
    }

    public Task<int> CountInputTokensAsync(LlmRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate) { _received.Add(request); }
        return Task.FromResult(InputTokenCount);
    }

    /// <summary>Starts a fluent builder for a single scripted assistant message.</summary>
    public static Builder Script() => new();

    // ── Fluent builder ───────────────────────────────────────────────────────

    /// <summary>
    /// Ergonomic fluent builder for one <see cref="ScriptedResponse"/>. Order of the <c>With*</c> calls does
    /// not matter; the resulting event stream is always emitted as thinking → text → tool_uses → complete.
    /// </summary>
    public sealed class Builder
    {
        private string? _thinking;
        private string? _thinkingSignature;
        private string? _text;
        private readonly List<ScriptedToolUse> _toolUses = new();
        private string? _stopReason;
        private LlmUsage? _usage;

        public Builder WithThinking(string thinking, string? signature = "sig")
        {
            _thinking = thinking;
            _thinkingSignature = signature;
            return this;
        }

        public Builder WithText(string text)
        {
            _text = text;
            return this;
        }

        /// <summary>
        /// Adds a tool_use block. <paramref name="inputJson"/> is the FULL input JSON string; it is emitted as
        /// a single <see cref="ToolInputDelta"/> unless <paramref name="splitInto"/> &gt; 1, in which case it is
        /// chunked into that many <see cref="ToolInputDelta"/>s to exercise the orchestrator's reassembly.
        /// </summary>
        public Builder WithToolUse(string id, string name, string inputJson, int splitInto = 1)
        {
            ArgumentException.ThrowIfNullOrEmpty(id);
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(inputJson);
            if (splitInto < 1) throw new ArgumentOutOfRangeException(nameof(splitInto));
            _toolUses.Add(new ScriptedToolUse(id, name, inputJson, splitInto));
            return this;
        }

        /// <summary>Sets a non-default stop reason. Inferred automatically when omitted.</summary>
        public Builder WithStopReason(string stopReason)
        {
            _stopReason = stopReason;
            return this;
        }

        public Builder WithUsage(LlmUsage usage)
        {
            _usage = usage;
            return this;
        }

        public Builder WithUsage(
            int inputTokens = 100,
            int outputTokens = 20,
            int cacheReadInputTokens = 0,
            int cacheCreationInputTokens = 0) =>
            WithUsage(new LlmUsage(inputTokens, outputTokens, cacheReadInputTokens, cacheCreationInputTokens));

        public ScriptedResponse Build()
        {
            // Infer the stop reason if not set: tool_use present ⇒ "tool_use", else "end_turn".
            string stop = _stopReason ?? (_toolUses.Count > 0 ? "tool_use" : "end_turn");
            var usage = _usage ?? new LlmUsage(InputTokens: 100, OutputTokens: 20,
                CacheReadInputTokens: 0, CacheCreationInputTokens: 0);
            return new ScriptedResponse(
                _thinking, _thinkingSignature, _text, _toolUses.ToArray(), stop, usage);
        }

        /// <summary>Builds and returns this response (sugar for <c>.Build()</c> when read top-to-bottom).</summary>
        public static implicit operator ScriptedResponse(Builder b) => b.Build();
    }

    // ── Convenience scripters for the common cases ─────────────────────────────

    /// <summary>A single end_turn text response.</summary>
    public static ScriptedResponse Text(string text) =>
        Script().WithText(text).Build();

    /// <summary>One tool_use block then a tool_use stop (the model wants a tool run).</summary>
    public static ScriptedResponse ToolUse(string id, string name, string inputJson, string? leadingText = null)
    {
        var b = Script();
        if (leadingText is not null) b.WithText(leadingText);
        return b.WithToolUse(id, name, inputJson).Build();
    }

    /// <summary>Multiple tool_use blocks in ONE assistant message (parallel tool use).</summary>
    public static ScriptedResponse ParallelToolUse(params (string id, string name, string inputJson)[] tools)
    {
        var b = Script();
        foreach (var (id, name, inputJson) in tools)
            b.WithToolUse(id, name, inputJson);
        return b.Build();
    }
}

/// <summary>One scripted tool_use block: its id, name, full input JSON, and how many deltas to split it into.</summary>
public sealed record ScriptedToolUse(string Id, string Name, string InputJson, int SplitInto = 1);

/// <summary>
/// An immutable description of one scripted assistant message. <see cref="ToEvents"/> expands it into the
/// ordered <see cref="LlmStreamEvent"/> sequence the Anthropic SSE stream would produce.
/// </summary>
public sealed record ScriptedResponse(
    string? Thinking,
    string? ThinkingSignature,
    string? Text,
    IReadOnlyList<ScriptedToolUse> ToolUses,
    string StopReason,
    LlmUsage Usage)
{
    /// <summary>Expands this response into its ordered stream of <see cref="LlmStreamEvent"/>s.</summary>
    public IEnumerable<LlmStreamEvent> ToEvents()
    {
        int index = 0;

        if (Thinking is not null)
        {
            yield return new ContentBlockStart(index, "thinking");
            yield return new ThinkingDelta(Thinking);
            yield return new ContentBlockStop(index);
            index++;
        }

        if (Text is not null)
        {
            yield return new ContentBlockStart(index, "text");
            yield return new TextDelta(Text);
            yield return new ContentBlockStop(index);
            index++;
        }

        foreach (var tu in ToolUses)
        {
            yield return new ContentBlockStart(index, "tool_use", tu.Id, tu.Name);
            foreach (var chunk in SplitJson(tu.InputJson, tu.SplitInto))
                yield return new ToolInputDelta(index, chunk);
            yield return new ContentBlockStop(index);
            index++;
        }

        yield return new MessageComplete(StopReason, Usage);
    }

    private static IEnumerable<string> SplitJson(string json, int parts)
    {
        if (parts <= 1 || json.Length == 0)
        {
            yield return json;
            yield break;
        }

        int size = (int)Math.Ceiling(json.Length / (double)parts);
        for (int i = 0; i < json.Length; i += size)
            yield return json.Substring(i, Math.Min(size, json.Length - i));
    }
}
