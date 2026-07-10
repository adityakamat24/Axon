using System.Runtime.CompilerServices;
using Axon.Core;

namespace Axon.Safety;


/// <summary>
/// A pure <see cref="ILlmClient"/> decorator (W4 item 3): passes every call straight through to
/// <paramref name="inner"/> unchanged, and — when the stream yields its terminal <see cref="MessageComplete"/>
/// — records the call's usage into <see cref="SpendLimiter"/> under the ambient <see cref="SpendContext.Feature"/>
/// tag.
///
/// <para><b>Never adds latency or failure risk to the voice path.</b> Recording is fire-and-forget
/// (<c>_ = RecordSafelyAsync(...)</c>, not awaited before yielding) and every exception inside it is caught
/// and logged, never rethrown — a DB hiccup while metering must not abort or delay an in-flight model
/// turn. <see cref="StreamAsync"/>'s own events are yielded from <paramref name="inner"/> exactly as
/// received, so wrapping this around the real client changes zero observable behavior of the reasoning
/// loop itself.</para>
/// </summary>
public sealed class SpendMeteringLlmClient : ILlmClient
{
    private readonly ILlmClient _inner;
    private readonly SpendLimiter _limiter;

    public SpendMeteringLlmClient(ILlmClient inner, SpendLimiter limiter)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
    }

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Captured ONCE per call, before any await, so it reflects whichever SpendContext.UseFeature scope
        // was active when the caller invoked StreamAsync — not whatever happens to be ambient later when the
        // fire-and-forget recording task actually runs.
        string feature = SpendContext.Feature;
        string model = request.Model;

        await foreach (var evt in _inner.StreamAsync(request, ct).ConfigureAwait(false))
        {
            if (evt is MessageComplete complete)
            {
                // Fire-and-forget on purpose (see class remarks) — metering must never gate or slow the stream.
                _ = RecordSafelyAsync(feature, model, complete.Usage);
            }
            yield return evt;
        }
    }

    public Task<int> CountInputTokensAsync(LlmRequest request, CancellationToken ct = default)
        => _inner.CountInputTokensAsync(request, ct);

    private async Task RecordSafelyAsync(string feature, string model, LlmUsage usage)
    {
        try
        {
            // RecordUsageAsync does its SQLite transaction SYNCHRONOUSLY (it returns an already-completed
            // Task), and that write takes AxonDatabase's process-wide connection lock shared with the audit
            // log / reminders / skills. Awaiting it here would therefore run inline on the STREAM-ENUMERATING
            // thread — right before MessageComplete is yielded, the very event that triggers final-reply TTS —
            // and could block behind a concurrent DB writer. Hop to the thread pool so the ledger write can
            // never add latency to the voice path (this is what makes the fire-and-forget contract real).
            await Task.Run(() => _limiter.RecordUsageAsync(feature, model, usage)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Log-and-continue: a metering failure must never surface as a user-visible error.
            Logger.Log($"[Spend] failed to record usage (feature={feature} model={model}): {ex.Message}");
        }
    }
}
