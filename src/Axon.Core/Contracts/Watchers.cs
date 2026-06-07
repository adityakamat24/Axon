namespace Axon.Core;

/// <summary>
/// One ambient WATCHER — a user-defined local trigger ("tell me when a PDF lands in Downloads", "ping me when
/// OBS closes", "when my battery drops under 20%"). The background <c>WatcherService</c> checks each watcher's
/// condition with CHEAP LOCAL reads (directory listing, process names, battery API) — no LLM, no network — and
/// fires it ONCE on the condition's edge. Firing either announces <see cref="Describe"/> or, when
/// <see cref="React"/> is set, runs it as a normal §12-gated turn (the user authored the reaction when they set
/// the watcher — scheduling their own request, not new authority).
/// </summary>
/// <param name="Id">Stable id (GUID string).</param>
/// <param name="Kind">file_appears | process_starts | process_stops | battery_below.</param>
/// <param name="Arg1">The kind's primary argument: folder path / process name / threshold percent.</param>
/// <param name="Arg2">The kind's secondary argument: file pattern for file_appears ("" ⇒ all files); "" otherwise.</param>
/// <param name="Describe">The human description spoken/shown when it trips ("a new PDF in Downloads").</param>
/// <param name="React">Optional user-authored instruction to RUN on trip ("" ⇒ announce only).</param>
/// <param name="Fired">1 once tripped — one-shot; cancel deletes the row.</param>
/// <param name="CreatedUtc">When the watcher was set.</param>
public sealed record WatcherRecord(
    string Id,
    string Kind,
    string Arg1,
    string Arg2,
    string Describe,
    string React,
    bool Fired,
    DateTime CreatedUtc);

/// <summary>The known watcher kinds (the strings stored in <see cref="WatcherRecord.Kind"/>).</summary>
public static class WatcherKinds
{
    public const string FileAppears = "file_appears";
    public const string ProcessStarts = "process_starts";
    public const string ProcessStops = "process_stops";
    public const string BatteryBelow = "battery_below";

    public static readonly string[] All = [FileAppears, ProcessStarts, ProcessStops, BatteryBelow];
}

/// <summary>
/// The persistent watcher store, mirroring <see cref="IReminderStore"/>'s shape over the shared database
/// (serialized access, delete-on-cancel, mark-on-fire).
/// </summary>
public interface IWatcherStore
{
    /// <summary>Persists a watcher (upsert on id).</summary>
    Task AddAsync(WatcherRecord watcher, CancellationToken ct = default);

    /// <summary>Watchers not yet fired — what the service evaluates and <c>list_watchers</c> shows.</summary>
    Task<IReadOnlyList<WatcherRecord>> GetActiveAsync(CancellationToken ct = default);

    /// <summary>Marks the watcher fired so it never trips twice. No-op for an unknown id.</summary>
    Task MarkFiredAsync(string id, CancellationToken ct = default);

    /// <summary>Permanently deletes the watchers with these ids (cancel); returns how many were removed.</summary>
    Task<int> CancelAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);
}
