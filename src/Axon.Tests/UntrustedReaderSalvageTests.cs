using System.Runtime.CompilerServices;
using Axon.Core;
using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers WORKSTREAM W6's <see cref="UntrustedReader"/> hardening:
/// <list type="bullet">
///   <item>a distillation that times out is retried ONCE with the timeout doubled;</item>
///   <item>if the retry ALSO times out, whatever partial text streamed is SALVAGED (plus a truncation
///   marker) instead of the old canned total-loss fallback — which is used only when nothing streamed at
///   all;</item>
///   <item>a body over <see cref="UntrustedReader.ChunkThresholdChars"/> is distilled in two sequential
///   halves and joined, so the tail of a large result is never silently dropped;</item>
///   <item>each chunked half gets exactly ONE attempt (no retry-doubling per half), bounding the two-halves
///   path's added latency to ~2x the timeout rather than compounding to 4x.</item>
/// </list>
/// Fully offline — a custom <see cref="ILlmClient"/> that honors the CALLER's CancellationToken (via
/// <c>Task.Delay(ct)</c>) so the reader's real internal <c>CancelAfter</c> timeout genuinely fires, letting
/// these tests use millisecond-scale timeouts (via the reader's <c>extractTimeout</c> constructor parameter)
/// instead of waiting on the real 10s production default.
/// </summary>
public sealed class UntrustedReaderSalvageTests
{
    private const string ReaderModel = "claude-haiku-4-5";

    /// <summary>
    /// A scripted <see cref="ILlmClient"/> whose behavior differs PER CALL (1-based index): each call streams
    /// its scripted partial text, then either hangs past the caller's timeout (so the reader's internal
    /// <c>CancelAfter</c> genuinely cancels it — modeling a real timeout) or completes normally.
    /// </summary>
    private sealed class ScriptedHangClient : ILlmClient
    {
        private readonly (string PartialText, bool HangsPastTimeout)[] _calls;
        private int _callIndex;
        public int CallCount => _callIndex;
        public List<int> BodyLengthsSeen { get; } = new();

        public ScriptedHangClient(params (string PartialText, bool HangsPastTimeout)[] calls) => _calls = calls;

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            int n = Interlocked.Increment(ref _callIndex) - 1;
            if (n >= _calls.Length)
                throw new InvalidOperationException($"ScriptedHangClient has no scripted call for index {n}.");
            var (partial, hangs) = _calls[n];

            var userTurn = request.Messages.Single();
            var block = (TurnText)userTurn.Blocks.Single();
            lock (BodyLengthsSeen) BodyLengthsSeen.Add(block.Text.Length);

            yield return new ContentBlockStart(0, "text");
            if (partial.Length > 0)
                yield return new TextDelta(partial);
            await Task.Yield();

            if (hangs)
            {
                // Honor the CALLER's token (the reader's internal timeout-linked CTS) — this is what makes the
                // reader's own CancelAfter genuinely fire, exactly like a real slow/hung provider call.
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }

            yield return new ContentBlockStop(0);
            yield return new MessageComplete("end_turn", new LlmUsage(1, 1, 0, 0));
        }

        public Task<int> CountInputTokensAsync(LlmRequest request, CancellationToken ct = default) => Task.FromResult(1);
    }

    private static readonly TimeSpan TinyTimeout = TimeSpan.FromMilliseconds(80);

    // ── Retry-on-timeout, then salvage if the retry also times out ─────────────────

    [Fact]
    public async Task Timeout_RetriesOnceWithDoubledBudget_ThenSucceeds()
    {
        var client = new ScriptedHangClient(
            ("partial output so far", true),      // 1st attempt: streams SOME text (forward progress), then hangs past the tiny timeout
            ("Meeting at 3pm in room 4", false)); // 2nd attempt (the retry, allowed because progress was made): completes normally
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        string result = await reader.ExtractStructuredAsync("some untrusted body", "meeting time");

        Assert.Equal("Meeting at 3pm in room 4", result);
        Assert.Equal(2, client.CallCount);
    }

    [Fact]
    public async Task Timeout_BothAttemptsTimeOut_SalvagesPartialText_NotTheOldCannedFallback()
    {
        var client = new ScriptedHangClient(
            ("Meeting at 3pm", true),   // 1st attempt streams SOME text, then hangs
            (" in room 4", true));      // retry streams MORE text, then also hangs
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        string result = await reader.ExtractStructuredAsync("some untrusted body", "meeting time");

        // The retry's OWN partial text is what gets salvaged (not the first attempt's — each attempt is
        // independent), plus a truncation marker, instead of the old "(couldn't read the content in time)".
        Assert.Contains(" in room 4", result);
        Assert.Contains("truncated", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("couldn't read the content in time", result);
        Assert.Equal(2, client.CallCount);
    }

    [Fact]
    public async Task Timeout_NoPartialOutput_DoesNotRetry_FallsBackToTheCannedLine()
    {
        var client = new ScriptedHangClient(("", true), ("", true));
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        string result = await reader.ExtractStructuredAsync("some untrusted body", "meeting time");

        // A first attempt that streamed NOTHING is a stalled/rate-limited call — the progress-gated retry does
        // NOT fire (that would only triple the stall for no benefit), so there is exactly ONE call, and the
        // total-loss fallback is used (nothing was ever salvageable).
        Assert.Equal("(couldn't read the content in time)", result);
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task Success_NoTimeout_SingleCall_NoRetry()
    {
        var client = new ScriptedHangClient(("all good", false));
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        string result = await reader.ExtractStructuredAsync("body", "anything");

        Assert.Equal("all good", result);
        Assert.Equal(1, client.CallCount); // a healthy call never retries
    }

    // ── Large bodies: chunked (each <= threshold) and distilled IN PARALLEL, joined, no per-chunk retry ──

    [Fact]
    public async Task LargeBody_ChunksToThreshold_DistillsInParallel_CoversWholeBody()
    {
        string bigBody = new string('a', UntrustedReader.ChunkThresholdChars + 500); // → 2 chunks (threshold + 500)
        var client = new ScriptedHangClient(("CHUNK RESULT A", false), ("CHUNK RESULT B", false));
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        string result = await reader.ExtractStructuredAsync(bigBody, "everything");

        Assert.Equal(2, client.CallCount);
        // Both chunk extracts are present and joined (label-to-chunk mapping is not asserted: the chunks run
        // concurrently, so a content-agnostic scripted client hands its responses out by arrival order — what
        // matters is that BOTH chunks were distilled and neither was dropped).
        Assert.Contains("CHUNK RESULT A", result);
        Assert.Contains("CHUNK RESULT B", result);

        // No chunk exceeds the single-call threshold (the fix: a 16k half used to blow past it and time out),
        // and together the chunks cover the ENTIRE body — nothing silently dropped.
        Assert.Equal(2, client.BodyLengthsSeen.Count);
        Assert.All(client.BodyLengthsSeen, len => Assert.InRange(len, 1, UntrustedReader.ChunkThresholdChars));
        Assert.Equal(bigBody.Length, client.BodyLengthsSeen.Sum());
    }

    [Fact]
    public async Task VeryLargeBody_SplitsIntoMoreThanTwoChunks_EachUnderThreshold()
    {
        // ~2.5x the threshold must become THREE chunks each <= threshold (the old two-halves split would have
        // made two oversized ~1.25x-threshold halves that time out).
        string bigBody = new string('a', (UntrustedReader.ChunkThresholdChars * 5) / 2);
        var client = new ScriptedHangClient(("A", false), ("B", false), ("C", false));
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        await reader.ExtractStructuredAsync(bigBody, "everything");

        Assert.Equal(3, client.CallCount);
        Assert.All(client.BodyLengthsSeen, len => Assert.InRange(len, 1, UntrustedReader.ChunkThresholdChars));
        Assert.Equal(bigBody.Length, client.BodyLengthsSeen.Sum());
    }

    [Fact]
    public async Task BodyAtOrUnderThreshold_NeverChunks_SingleCall()
    {
        string body = new string('a', UntrustedReader.ChunkThresholdChars); // exactly at the threshold
        var client = new ScriptedHangClient(("ok", false));
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        string result = await reader.ExtractStructuredAsync(body, "anything");

        Assert.Equal("ok", result);
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task LargeBody_OneHalfTimesOut_SalvagesThatHalf_NoPerHalfRetry()
    {
        string bigBody = new string('b', UntrustedReader.ChunkThresholdChars + 200);
        var client = new ScriptedHangClient(
            ("first half text", false),      // first half: succeeds normally
            ("second half partial", true));  // second half: times out (salvaged, no retry)
        var reader = new UntrustedReader(client, ReaderModel, extractTimeout: TinyTimeout);

        string result = await reader.ExtractStructuredAsync(bigBody, "anything");

        // Exactly 2 calls total (one per half) — proves a chunked half does NOT get its own retry-doubling,
        // which would otherwise make the worst case 4x the timeout instead of ~2x.
        Assert.Equal(2, client.CallCount);
        Assert.Contains("first half text", result);
        Assert.Contains("second half partial", result);
        Assert.Contains("truncated", result, StringComparison.OrdinalIgnoreCase);
    }
}
