namespace Axon.Core;

/// <summary>
/// A reusable async "one at a time" gate: <see cref="RunAsync"/> serializes concurrent callers through a
/// single <see cref="SemaphoreSlim"/>(1,1), running each action to completion (never overlapping with
/// another) before the next queued caller begins.
///
/// <para>Use this where multiple independent call sites share ONE non-thread-safe resource whose
/// creation/acquisition is ALREADY guarded separately, but the actual USE of that resource is not — e.g.
/// <c>LocalSttService</c>'s shared native <c>OfflineRecognizer</c>: its lazy creation is guarded by its own
/// gate, but nothing previously stopped two callers (push-to-talk, phone, meeting-notes) from calling
/// <c>Decode</c> on it concurrently.</para>
/// </summary>
public sealed class AsyncSerialGate : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Runs <paramref name="action"/> after acquiring the gate; releases it even if the action throws.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}
