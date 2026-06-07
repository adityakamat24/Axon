using System.Runtime.Versioning;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Axon.Core;
using GsmtcManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using GsmtcSession = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using GsmtcPlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Axon.Perception;

/// <summary>
/// The UNIVERSAL now-playing source for the Dynamic Island, driven by Windows' System Media Transport
/// Controls (SMTC). Where the old island card polled Spotify's Web API and therefore showed ONLY Spotify,
/// this surfaces whatever app currently owns the OS media session — Spotify, a YouTube/Netflix tab in a
/// browser, Groove, a video player, anything that registers with SMTC — including its album art.
///
/// <para><b>What it reads</b> (per the I2 spec) from the active
/// <see cref="GlobalSystemMediaTransportControlsSession"/>:
/// <list type="bullet">
///   <item><c>TryGetMediaPropertiesAsync()</c> → Title, Artist, Thumbnail.</item>
///   <item><c>GetPlaybackInfo().PlaybackStatus</c> → Playing / Paused (drives the equalizer + glyph).</item>
///   <item><c>GetTimelineProperties()</c> → Position / EndTime for the progress bar.</item>
///   <item>The Thumbnail <see cref="IRandomAccessStreamReference"/> is opened and read to a
///   <c>byte[]</c> (the island builds the <c>BitmapImage</c> from those bytes).</item>
/// </list>
/// The result is mapped to the shared <see cref="Axon.Core.NowPlayingInfo"/> (album art as
/// <see cref="NowPlayingInfo.AlbumArt"/> bytes rather than a URL).</para>
///
/// <para><b>Event-driven.</b> We subscribe <see cref="GsmtcManager.CurrentSessionChanged"/> on the manager
/// (a different app took over playback) and, on the active session,
/// <see cref="GsmtcSession.MediaPropertiesChanged"/> /
/// <see cref="GsmtcSession.PlaybackInfoChanged"/> /
/// <see cref="GsmtcSession.TimelinePropertiesChanged"/>. Any of these fires <see cref="Changed"/> with a
/// fresh snapshot (or <c>null</c> when nothing is playing). The island marshals that onto the UI thread.</para>
///
/// <para><b>Never throws to callers.</b> SMTC/WinRT is flaky around session hand-off and process exit, so
/// every async hop and every event handler is wrapped — a failure degrades to "nothing to show" (a null
/// snapshot) rather than propagating. <see cref="Dispose"/> detaches every handler.</para>
/// </summary>
[SupportedOSPlatform("windows10.0.22000.0")]
public sealed class SystemMediaService : IDisposable
{
    private readonly object _lock = new();
    private GsmtcManager? _manager;
    private GsmtcSession? _session;        // the session we currently have per-session handlers attached to
    private bool _disposed;
    private long _snapshotSeq;             // monotonic issue counter — only the LATEST snapshot may raise Changed

    /// <summary>
    /// Fires whenever the OS media session changes in any way (track, play/pause, timeline, or which app
    /// owns playback). The argument is a fresh <see cref="NowPlayingInfo"/> snapshot, or <c>null</c> when
    /// nothing is currently playing. Raised off the WinRT event thread; the island marshals onto the UI
    /// thread via its Dispatcher.
    /// </summary>
    public event Action<NowPlayingInfo?>? Changed;

    /// <summary>
    /// Asynchronously initialises the service: requests the SMTC session manager, subscribes to
    /// <see cref="GsmtcManager.CurrentSessionChanged"/>, attaches per-session handlers to whatever is
    /// currently playing, and raises an initial <see cref="Changed"/> with the current snapshot. Never
    /// throws — on any failure the service simply stays idle and <see cref="Changed"/> never fires.
    /// </summary>
    public async Task InitAsync()
    {
        try
        {
            GsmtcManager manager = await GsmtcManager.RequestAsync();
            lock (_lock)
            {
                if (_disposed) return;
                _manager = manager;
                _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            }
            AttachToCurrentSession();
            // Push the current state once so the island reflects whatever is already playing at startup.
            await RaiseSnapshotAsync().ConfigureAwait(false);
        }
        catch
        {
            // SMTC unavailable (no media app, locked-down session, …) — stay idle; never crash the caller.
        }
    }

    // ── Manager + session subscription ────────────────────────────────────────────

    private void OnCurrentSessionChanged(GsmtcManager sender, CurrentSessionChangedEventArgs args)
    {
        try
        {
            AttachToCurrentSession();
            _ = RaiseSnapshotAsync();
        }
        catch { /* event handlers must never escape onto the WinRT thread */ }
    }

    /// <summary>
    /// Points our per-session handlers at the manager's CURRENT session, detaching them from the previous
    /// one first. Called on init and on every CurrentSessionChanged. A null current session (nothing
    /// playing) just leaves us detached.
    /// </summary>
    private void AttachToCurrentSession()
    {
        lock (_lock)
        {
            if (_disposed) return;

            GsmtcSession? current = null;
            try { current = _manager?.GetCurrentSession(); } catch { current = null; }

            if (ReferenceEquals(current, _session))
                return; // already attached to this exact session

            DetachSession();

            _session = current;
            if (_session is not null)
            {
                _session.MediaPropertiesChanged    += OnSessionChanged;
                _session.PlaybackInfoChanged       += OnSessionChanged;
                _session.TimelinePropertiesChanged += OnSessionChanged;
            }
        }
    }

    private void OnSessionChanged(GsmtcSession sender, object args)
    {
        try { _ = RaiseSnapshotAsync(); }
        catch { /* never escape onto the WinRT thread */ }
    }

    private void DetachSession()
    {
        // Caller holds _lock.
        if (_session is null) return;
        try
        {
            _session.MediaPropertiesChanged    -= OnSessionChanged;
            _session.PlaybackInfoChanged       -= OnSessionChanged;
            _session.TimelinePropertiesChanged -= OnSessionChanged;
        }
        catch { /* best effort */ }
        _session = null;
    }

    // ── Transport controls ────────────────────────────────────────────────────────
    //
    // Each acts on whatever app currently OWNS the OS media session (snapshotted under _lock so a concurrent
    // CurrentSessionChanged can't swap it mid-call). All are fully guarded: a missing session or a flaky WinRT
    // throw degrades to a no-op rather than bubbling to the island's click handler. GSMTC raises the matching
    // PlaybackInfo/Timeline events after a successful control, so the snapshot refreshes itself.

    /// <summary>Toggles play/pause on the current OS media session. No-op when nothing is playing.</summary>
    public async Task TogglePlayPauseAsync()
    {
        GsmtcSession? session;
        lock (_lock) { session = _session; }
        if (session is null) return;
        try { await session.TryTogglePlayPauseAsync(); } catch { /* control unavailable — ignore */ }
    }

    /// <summary>Skips to the next track on the current OS media session. No-op when nothing is playing.</summary>
    public async Task NextAsync()
    {
        GsmtcSession? session;
        lock (_lock) { session = _session; }
        if (session is null) return;
        try { await session.TrySkipNextAsync(); } catch { /* control unavailable — ignore */ }
    }

    /// <summary>Skips to the previous track on the current OS media session. No-op when nothing is playing.</summary>
    public async Task PreviousAsync()
    {
        GsmtcSession? session;
        lock (_lock) { session = _session; }
        if (session is null) return;
        try { await session.TrySkipPreviousAsync(); } catch { /* control unavailable — ignore */ }
    }

    /// <summary>
    /// Seeks the current OS media session to <paramref name="positionMs"/> milliseconds. GSMTC expresses the
    /// playback position in 100-nanosecond ticks, so the millisecond argument is converted via
    /// <see cref="MsToTicks"/>. No-op when nothing is playing.
    /// </summary>
    public async Task SeekAsync(long positionMs)
    {
        GsmtcSession? session;
        lock (_lock) { session = _session; }
        if (session is null) return;
        try { await session.TryChangePlaybackPositionAsync(MsToTicks(positionMs)); } catch { /* control unavailable — ignore */ }
    }

    /// <summary>
    /// PURE conversion from milliseconds to the 100-nanosecond ticks GSMTC's
    /// <c>TryChangePlaybackPositionAsync</c> expects (1 ms = 10,000 ticks). Negative inputs clamp to 0 so a
    /// stray scrub can never request a negative position. Extracted for offline unit testing.
    /// </summary>
    internal static long MsToTicks(long positionMs) => Math.Max(0, positionMs) * 10_000L;

    // ── Snapshot build ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads the active session's media/playback/timeline properties (+ album-art bytes), maps them to a
    /// <see cref="NowPlayingInfo"/> via the pure <see cref="MapSnapshot"/>, and raises <see cref="Changed"/>.
    /// A null session (nothing playing) raises a null snapshot. Fully guarded — never throws.
    /// </summary>
    private async Task RaiseSnapshotAsync()
    {
        // Concurrent GSMTC events (a track switch raises several at once) each fire-and-forget this method,
        // and there are awaits below (media props + a variable-latency thumbnail read), so an OLDER snapshot
        // can finish AFTER a newer one. Stamp each attempt with a monotonic seq and, at the end, only raise
        // Changed if this is still the latest-issued attempt — "latest wins", never a stale track/art.
        long seq = System.Threading.Interlocked.Increment(ref _snapshotSeq);

        NowPlayingInfo? snapshot = null;
        try
        {
            GsmtcSession? session;
            lock (_lock) { session = _session; }

            if (session is not null)
            {
                GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
                try { props = await session.TryGetMediaPropertiesAsync(); } catch { props = null; }

                if (props is not null)
                {
                    GlobalSystemMediaTransportControlsSessionPlaybackInfo? playback = null;
                    GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline = null;
                    try { playback = session.GetPlaybackInfo(); } catch { playback = null; }
                    try { timeline = session.GetTimelineProperties(); } catch { timeline = null; }

                    GlobalSystemMediaTransportControlsSessionPlaybackControls? controls = playback?.Controls;

                    byte[]? art = await ReadThumbnailAsync(props.Thumbnail).ConfigureAwait(false);

                    snapshot = MapSnapshot(
                        title:        props.Title,
                        artist:       props.Artist,
                        status:       playback?.PlaybackStatus ?? GsmtcPlaybackStatus.Closed,
                        position:     timeline?.Position ?? TimeSpan.Zero,
                        endTime:      timeline?.EndTime ?? TimeSpan.Zero,
                        albumArt:     art,
                        canPlay:      controls?.IsPlayEnabled ?? false,
                        canPause:     controls?.IsPauseEnabled ?? false,
                        canNext:      controls?.IsNextEnabled ?? false,
                        canPrevious:  controls?.IsPreviousEnabled ?? false,
                        canSeek:      controls?.IsPlaybackPositionEnabled ?? false);
                }
            }
        }
        catch
        {
            snapshot = null;
        }

        // Drop a stale result: if a newer snapshot attempt was issued while we awaited, let it win.
        if (System.Threading.Volatile.Read(ref _snapshotSeq) != seq)
            return;

        try { Changed?.Invoke(snapshot); }
        catch { /* a subscriber fault must not bubble back into the WinRT machinery */ }
    }

    /// <summary>
    /// PURE mapping (no WinRT objects, no I/O) from raw SMTC session property values to the shared
    /// <see cref="NowPlayingInfo"/> — the offline-testable core of the service.
    /// <list type="bullet">
    ///   <item><paramref name="status"/> == Playing ⇒ <see cref="NowPlayingInfo.IsPlaying"/> true; every
    ///   other status (Paused/Stopped/Closed/Changing/Opened) ⇒ false.</item>
    ///   <item>Returns <c>null</c> when there is no real title (an empty/whitespace title means SMTC has a
    ///   session but no usable media to display).</item>
    ///   <item>Progress = <paramref name="position"/>, duration = <paramref name="endTime"/>, both clamped
    ///   to non-negative milliseconds (SMTC reports the timeline as Position/EndTime TimeSpans).</item>
    ///   <item>Album art is the already-decoded thumbnail bytes (or null); there is no URL for SMTC, so
    ///   <see cref="NowPlayingInfo.AlbumArtUrl"/> is always null here.</item>
    ///   <item>The control-availability flags come straight from the session's
    ///   <c>GetPlaybackInfo().Controls</c>: <see cref="NowPlayingInfo.CanPlayPause"/> is the OR of the play
    ///   and pause toggles (SMTC exposes them separately by current state); the rest map one-to-one.</item>
    /// </list>
    /// </summary>
    internal static NowPlayingInfo? MapSnapshot(
        string? title,
        string? artist,
        GsmtcPlaybackStatus status,
        TimeSpan position,
        TimeSpan endTime,
        byte[]? albumArt,
        bool canPlay = false,
        bool canPause = false,
        bool canNext = false,
        bool canPrevious = false,
        bool canSeek = false)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null; // a session with no media to show is "nothing playing" for the island

        bool isPlaying = status == GsmtcPlaybackStatus.Playing;

        int progressMs = (int)Math.Clamp(position.TotalMilliseconds, 0, int.MaxValue);
        int durationMs = (int)Math.Clamp(endTime.TotalMilliseconds, 0, int.MaxValue);

        return new NowPlayingInfo(
            Track:        title.Trim(),
            Artist:       (artist ?? string.Empty).Trim(),
            AlbumArtUrl:  null,
            IsPlaying:    isPlaying,
            ProgressMs:   progressMs,
            DurationMs:   durationMs,
            AlbumArt:     albumArt is { Length: > 0 } ? albumArt : null,
            CanPlayPause: canPlay || canPause, // SMTC reports play/pause separately per current state
            CanNext:      canNext,
            CanPrevious:  canPrevious,
            CanSeek:      canSeek);
    }

    /// <summary>
    /// Opens the SMTC thumbnail <see cref="IRandomAccessStreamReference"/> and reads it fully into a
    /// <c>byte[]</c> the island turns into a <c>BitmapImage</c>. Returns null when there is no thumbnail or
    /// the read fails (the card just shows a blank art slot). Never throws.
    /// </summary>
    private static async Task<byte[]?> ReadThumbnailAsync(IRandomAccessStreamReference? thumbnail)
    {
        if (thumbnail is null) return null;
        try
        {
            using IRandomAccessStreamWithContentType stream = await thumbnail.OpenReadAsync();
            uint size = (uint)stream.Size;
            if (size == 0) return null;

            using var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync(size);
            var bytes = new byte[size];
            reader.ReadBytes(bytes);
            return bytes;
        }
        catch
        {
            return null; // no/broken thumbnail — leave the art blank
        }
    }

    // ── Teardown ──────────────────────────────────────────────────────────────────

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            DetachSession();

            if (_manager is not null)
            {
                try { _manager.CurrentSessionChanged -= OnCurrentSessionChanged; } catch { /* best effort */ }
                _manager = null;
            }
        }

        Changed = null;
    }
}
