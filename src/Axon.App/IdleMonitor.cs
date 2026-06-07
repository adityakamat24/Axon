using System.Windows.Threading;
using Axon.Core;

namespace Axon;

/// <summary>
/// Watches system-wide input idleness (one cheap <c>GetLastInputInfo</c> read per second) and raises
/// <see cref="ReturnedFromAway"/> the moment fresh input ends an away gap of at least <see cref="Threshold"/> —
/// the trigger for the island's "welcome back" status peek and the next turn's away-recap context. Local only:
/// no LLM, no network, no per-event cost. Owned by App; disposed on quit.
/// </summary>
public sealed class IdleMonitor : IDisposable
{
    /// <summary>How long input must be absent for the user to count as "away".</summary>
    public static readonly TimeSpan Threshold = TimeSpan.FromMinutes(5);

    private readonly DispatcherTimer _tick;
    private long _prevIdleMs;

    /// <summary>Raised on the UI thread as (awayStartUtc, awayFor) when an away gap ends.</summary>
    public event Action<DateTime, TimeSpan>? ReturnedFromAway;

    public IdleMonitor()
    {
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += OnTick;
        _tick.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        long idle = Win32.GetIdleMilliseconds();
        // The return edge: the PREVIOUS reading showed a long-away gap, and the current one shows fresh input.
        if (_prevIdleMs >= (long)Threshold.TotalMilliseconds && idle < 2000)
        {
            var awayFor = TimeSpan.FromMilliseconds(_prevIdleMs);
            Logger.Log($"[Ambient] user returned after ~{(int)awayFor.TotalMinutes} min away");
            try { ReturnedFromAway?.Invoke(DateTime.UtcNow - awayFor, awayFor); }
            catch (Exception ex) { Logger.Error($"[Ambient] return handler failed: {ex.Message}"); }
        }
        _prevIdleMs = idle;
    }

    public void Dispose()
    {
        _tick.Stop();
        _tick.Tick -= OnTick;
    }
}
