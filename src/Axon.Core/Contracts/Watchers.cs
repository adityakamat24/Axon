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
/// <param name="Fired">1 once tripped — one-shot; cancel deletes the row. Standing watchers stay 0 forever
/// (they re-arm instead of retiring) — see <see cref="Standing"/>.</param>
/// <param name="CreatedUtc">When the watcher was set.</param>
/// <param name="Arg3">
/// C3b: a third kind-specific argument. Currently only <see cref="WatcherKinds.DataThreshold"/> uses it — the
/// comparator, "below" or "above". "" for every other kind (unused).
/// </param>
/// <param name="Value">
/// C3b: <see cref="WatcherKinds.DataThreshold"/>'s threshold number (compared against the live price/temperature).
/// Null for every other kind (unused).
/// </param>
/// <param name="Standing">
/// C3b: false (default) is today's byte-identical fire-once behavior — the watcher retires the instant it
/// trips. True keeps it ACTIVE after a trip: it re-arms once the underlying condition RESETS (the same
/// edge-triggered evaluators in <c>WatcherEval</c> already model reset-then-retrigger; a standing watcher
/// simply isn't retired so they keep running) AND <see cref="CooldownSec"/> has elapsed since the last trip
/// — the de-bounce that stops a borderline/flapping value from spamming.
/// </param>
/// <param name="CooldownSec">
/// C3b, dual-purpose (clamped via <c>WatcherStanding.ClampCooldownSec</c>, default 300s / 5 min, floor 60s /
/// 1 min): for a <see cref="Standing"/> watcher of ANY kind, the minimum time between trips. For a
/// <see cref="WatcherKinds.DataThreshold"/> watcher specifically (standing or not), ALSO the minimum time
/// between actual network polls of the data source — so a 15s sweep cadence never hammers a keyless API.
/// </param>
/// <param name="Notify">
/// C3b: "spoken" (default) announces through the normal voice/island path. "silent" never speaks — instead
/// it refreshes <see cref="Widget"/>'s pinned board (if bound) so the trip shows up as a quietly-updated
/// widget. See <c>WatcherNotifyRouting</c> (Axon.Reminders) for the pure routing decision.
/// </param>
/// <param name="Widget">
/// C3b: the pinned board name (<c>BoardRuntimeRegistry</c> id) to refresh on a <see cref="Notify"/>="silent"
/// trip. "" (default) = no widget bound — a silent trip with no widget is simply recorded, never shown.
/// </param>
public sealed record WatcherRecord(
    string Id,
    string Kind,
    string Arg1,
    string Arg2,
    string Describe,
    string React,
    bool Fired,
    DateTime CreatedUtc,
    string Arg3 = "",
    double? Value = null,
    bool Standing = false,
    int CooldownSec = 300,
    string Notify = "spoken",
    string Widget = "");

/// <summary>The known watcher kinds (the strings stored in <see cref="WatcherRecord.Kind"/>).</summary>
public static class WatcherKinds
{
    public const string FileAppears = "file_appears";
    public const string ProcessStarts = "process_starts";
    public const string ProcessStops = "process_stops";
    public const string BatteryBelow = "battery_below";

    /// <summary>
    /// C3b: a data-driven threshold — "tell me when BTC drops below 60k", "let me know if it's over 30°C in
    /// London". Polls the existing keyless <c>DataLookupReader</c> (market via Yahoo/CoinGecko, weather via
    /// Open-Meteo) directly, on <see cref="WatcherRecord.CooldownSec"/>. Arg1=kind_of_data ("market"|"weather"),
    /// Arg2=symbol_or_city, Arg3=comparator ("below"|"above"), Value=threshold.
    /// </summary>
    public const string DataThreshold = "data_threshold";

    public static readonly string[] All = [FileAppears, ProcessStarts, ProcessStops, BatteryBelow, DataThreshold];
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
