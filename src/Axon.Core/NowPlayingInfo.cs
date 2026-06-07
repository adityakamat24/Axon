namespace Axon.Core;

/// <summary>
/// A structured snapshot of what is currently playing — the machine-readable model the Dynamic Island
/// presence UI renders (album art, the track/artist, the play/paused glyph, and a progress bar). It is the
/// SHARED contract between the two producers of now-playing data: the OS System Media Transport Controls
/// (<c>Axon.Perception.SystemMediaService</c>, the universal display driver that surfaces whatever app is
/// playing — Spotify, a browser tab, Groove, …) and the tier-2 <c>Axon.Actions.SpotifyService</c> (the
/// Spotify-only structured sibling of its spoken now-playing string).
///
/// <para>The record lives in <see cref="Axon.Core"/> — which depends on nothing — so both
/// <c>Axon.Perception</c> and <c>Axon.App</c> can share it WITHOUT <c>Axon.Perception</c> taking a reference
/// on <c>Axon.Actions</c> (which would be a layering inversion). It is the clean, acyclic home.</para>
///
/// <para><b>Album art, unified.</b> The two sources expose art differently — Spotify gives a remote image
/// <see cref="AlbumArtUrl"/>; GSMTC hands back the bytes of an already-decoded thumbnail
/// <see cref="AlbumArt"/>. The record carries BOTH (each optional) so the island can render from whichever
/// the producer filled in: it prefers the in-memory <see cref="AlbumArt"/> bytes when present, else loads
/// the <see cref="AlbumArtUrl"/>. A producer fills exactly one (or neither, when no art is exposed).</para>
/// </summary>
/// <param name="Track">The track title (or episode/other item name).</param>
/// <param name="Artist">The artist(s), comma-joined; an empty string when none are known.</param>
/// <param name="AlbumArtUrl">A remote album-art image URL (Spotify), or null when none / the art is in <see cref="AlbumArt"/>.</param>
/// <param name="IsPlaying">True while playing, false while paused.</param>
/// <param name="ProgressMs">How far into the track playback currently is, in milliseconds.</param>
/// <param name="DurationMs">The total track length in milliseconds (0 when the source exposes no timeline).</param>
/// <param name="AlbumArt">The raw bytes of an already-decoded album-art thumbnail (GSMTC), or null when none / the art is a <see cref="AlbumArtUrl"/>.</param>
/// <param name="CanPlayPause">True when the current session reports that play/pause is available — drives whether the island's play/pause control is live.</param>
/// <param name="CanNext">True when the current session reports that "skip next" is available.</param>
/// <param name="CanPrevious">True when the current session reports that "skip previous" is available.</param>
/// <param name="CanSeek">True when the current session reports that changing the playback position (scrubbing) is available.</param>
public sealed record NowPlayingInfo(
    string Track,
    string Artist,
    string? AlbumArtUrl,
    bool IsPlaying,
    int ProgressMs,
    int DurationMs,
    byte[]? AlbumArt = null,
    bool CanPlayPause = false,
    bool CanNext = false,
    bool CanPrevious = false,
    bool CanSeek = false);
