namespace Axon.Core;

/// <summary>
/// Global abort for the tier-4 computer-use (UIA actuation) loop (computer-use-v1.md §kill-switch;
/// security review cond. 9). A user-pressed global hotkey trips this; the actuator links its
/// <see cref="Token"/> into every action's cancellation token and checks it BETWEEN every act step,
/// so a runaway or wrong-looking sequence stops immediately. Rearmed at the start of every turn so a
/// trip never bleeds into a later, unrelated turn.
///
/// <para>Process-global by nature (the hotkey and the actuator are both singletons), so it exposes a
/// shared <see cref="Instance"/> — but it is an ordinary instance class so tests use a fresh one.</para>
/// </summary>
public sealed class ComputerUseKillSwitch
{
    /// <summary>The process-wide kill switch the hotkey trips and the actuator observes.</summary>
    public static ComputerUseKillSwitch Instance { get; } = new();

    private readonly object _lock = new();
    private CancellationTokenSource _cts = new();

    /// <summary>The cancellation token the actuator links into each action. Cancelled once tripped.</summary>
    public CancellationToken Token { get { lock (_lock) return _cts.Token; } }

    /// <summary>True once <see cref="Trip"/> has fired and before the next <see cref="Rearm"/>.</summary>
    public bool IsTripped { get { lock (_lock) return _cts.IsCancellationRequested; } }

    /// <summary>Abort: cancels the linked token so any in-flight or queued act stops. Idempotent.</summary>
    public void Trip()
    {
        lock (_lock)
        {
            if (!_cts.IsCancellationRequested)
                _cts.Cancel();
        }
    }

    /// <summary>
    /// Re-arms for a fresh sequence (called once at every turn start). A no-op when not tripped, so a
    /// rearm mid-sequence cannot accidentally clear a kill the user just requested for THIS sequence —
    /// the turn boundary is the only rearm point.
    /// </summary>
    public void Rearm()
    {
        lock (_lock)
        {
            if (_cts.IsCancellationRequested)
            {
                _cts.Dispose();
                _cts = new CancellationTokenSource();
            }
        }
    }
}
