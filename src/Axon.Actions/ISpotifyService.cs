using Axon.Core;

namespace Axon.Actions;

/// <summary>
/// The outcome status of a Spotify playback/search operation (AXON_PRD.md §8 tier-2 AppApi). Each value
/// maps to a distinct, spoken-friendly situation the assistant can relay verbatim:
/// <list type="bullet">
///   <item><see cref="Ok"/> — the operation succeeded.</item>
///   <item><see cref="NotConnected"/> — no Spotify account is connected yet (no client id / refresh token).</item>
///   <item><see cref="NoPremium"/> — playback control requires Spotify Premium (the API returned 403).</item>
///   <item><see cref="NoActiveDevice"/> — no Spotify device is currently active to control (404 / NO_ACTIVE_DEVICE).</item>
///   <item><see cref="NotFound"/> — a search produced no matching result to play.</item>
///   <item><see cref="RateLimited"/> — the API is throttling us (429).</item>
///   <item><see cref="Error"/> — any other failure.</item>
/// </list>
/// </summary>
public enum SpotifyStatus
{
    Ok,
    NotConnected,
    NoPremium,
    NoActiveDevice,
    NotFound,
    RateLimited,
    Error,
}

/// <summary>
/// The result of a Spotify operation: a <see cref="SpotifyStatus"/> and a short, already-spoken-friendly
/// <see cref="Message"/>. The tool layer turns <see cref="SpotifyStatus.Ok"/> into a successful
/// <see cref="Axon.Core.ToolResult"/> and every other status into an error result carrying the same
/// <see cref="Message"/>, so the model can read the explanation aloud without rewording it.
/// </summary>
public sealed record SpotifyResult(SpotifyStatus Status, string Message)
{
    /// <summary>True only for <see cref="SpotifyStatus.Ok"/>.</summary>
    public bool IsOk => Status == SpotifyStatus.Ok;

    public static SpotifyResult Ok(string message) => new(SpotifyStatus.Ok, message);
}

/// <summary>
/// The tier-2 Spotify connected-service seam (AXON_PRD.md §8 tier-2 AppApi). It wraps the official Spotify
/// Web API behind a tiny async surface the seven <c>spotify_*</c> tools call, so the tools can be unit-tested
/// against a stub with no live OAuth or HTTP. Every op returns a <see cref="SpotifyResult"/> — never throws
/// for an expected API condition (not connected, no Premium, no active device, rate-limited, …); those are
/// mapped to a status + spoken message inside the implementation.
/// </summary>
public interface ISpotifyService
{
    /// <summary>
    /// Searches for <paramref name="query"/> as the given <paramref name="kind"/> ("track", "artist", or
    /// "playlist"), takes the top hit, and starts playback of it on the active device.
    /// </summary>
    Task<SpotifyResult> PlayAsync(string query, string kind, CancellationToken ct = default);

    /// <summary>Pauses playback on the active device.</summary>
    Task<SpotifyResult> PauseAsync(CancellationToken ct = default);

    /// <summary>Resumes paused playback on the active device.</summary>
    Task<SpotifyResult> ResumeAsync(CancellationToken ct = default);

    /// <summary>Skips to the next track.</summary>
    Task<SpotifyResult> NextAsync(CancellationToken ct = default);

    /// <summary>Skips to the previous track.</summary>
    Task<SpotifyResult> PreviousAsync(CancellationToken ct = default);

    /// <summary>Sets the playback volume to <paramref name="percent"/> (0–100) on the active device.</summary>
    Task<SpotifyResult> SetVolumeAsync(int percent, CancellationToken ct = default);

    /// <summary>Reports what is currently playing (track + artist + playing/paused).</summary>
    Task<SpotifyResult> NowPlayingAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns a structured <see cref="NowPlayingInfo"/> snapshot of the current playback for the presence UI,
    /// or null when nothing is playing / no account is connected. Like every op here it never throws for an
    /// expected condition — failures surface as a null snapshot rather than an exception.
    /// </summary>
    Task<NowPlayingInfo?> GetNowPlayingAsync(CancellationToken ct = default);
}
