using System.Text.Json;
using System.Runtime.Versioning;
using Axon.Core;

namespace Axon.Actions;

/// <summary>
/// The seven Tier-2 AppApi Spotify tools (AXON_PRD.md §8 tier 2): the connected-service control surface the
/// model routes on to play, pause, resume, skip, set volume, and report what is playing. Each wraps an
/// <see cref="ISpotifyService"/> op behind an <see cref="ITool"/> — a prescriptive
/// <see cref="ToolDescriptor"/>, a JSON-schema input contract, the <see cref="ToolTier.AppApi"/> tier, and a
/// least-privilege <see cref="CapabilityScope"/>.
///
/// <para><b>Scope (§12 layer 1).</b> Every tool declares the Spotify API hosts it talks to via
/// <see cref="CapabilityScope.NetHosts"/> (<c>api.spotify.com</c>, <c>accounts.spotify.com</c>) and an EMPTY
/// filesystem scope. Playback is benign and reversible, so none spend money and none require confirmation —
/// a NetHosts-only scope is not "dangerous" (<see cref="CapabilityScope.IsDangerous"/> is false), so the
/// tools register without the dangerous-tool readiness gate, yet still flow through the audited orchestrator.</para>
///
/// <para><b>Field naming (deliberate).</b> The input fields are named <c>query</c>, <c>kind</c>, and
/// <c>percent</c> ONLY — never <c>path</c>/<c>source</c>/<c>target</c>/<c>output</c> etc. — so the
/// <see cref="Axon.Safety.CapabilityEnforcer"/>, which classifies path arguments BY NAME, never mistakes a
/// search query for a filesystem path and rejects it. <c>spotify_now_playing</c>'s result is first-party
/// playback metadata (track + artist Axon asked Spotify for), so it is trusted, not untrusted content.</para>
/// </summary>
internal static class SpotifyToolJson
{
    /// <summary>The shared tier-2 scope: the two Spotify hosts, no filesystem, no money, no confirmation.</summary>
    public static CapabilityScope NetScope() =>
        new(
            RequiresConfirmation: false,
            SpendsMoney: false,
            FsRead: Array.Empty<string>(),
            FsWrite: Array.Empty<string>(),
            NetHosts: new[] { "api.spotify.com", "accounts.spotify.com" },
            TouchesUntrustedContent: false);

    /// <summary>Turns a <see cref="SpotifyResult"/> into a tool result: Ok ⇒ success, anything else ⇒ error.</summary>
    public static ToolResult ToToolResult(string toolUseId, SpotifyResult result) =>
        result.IsOk
            ? ToolResult.Ok(toolUseId, result.Message)
            : ToolResult.Error(toolUseId, result.Message);
}

// ── spotify_play ────────────────────────────────────────────────────────────

/// <summary>Plays a track, artist, or playlist matching a search query. Fields: <c>query</c> (required), <c>kind</c>.</summary>
public sealed class SpotifyPlayTool : ITool
{
    private readonly ISpotifyService _spotify;
    public SpotifyPlayTool(ISpotifyService spotify) => _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "spotify_play",
        Description:
            "Use this when the user asks to play music on Spotify — e.g. \"play Bohemian Rhapsody\", \"put on " +
            "some Taylor Swift\", \"play my discover weekly\". Searches Spotify for the query and starts " +
            "playing the top match on the user's active Spotify device. Set kind to 'track' for a specific " +
            "song (the default), 'artist' to play an artist, or 'playlist' for a playlist. To play a MOOD or " +
            "vibe (e.g. \"something low energy and instrumental\", \"upbeat workout music\"), turn it into a " +
            "descriptive search query and play a matching playlist (kind=playlist). The user must have " +
            "connected Spotify and have it open on a device.",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "What to search for and play (a song, artist, playlist, or a descriptive mood)." },
                "kind": { "type": "string", "enum": ["track", "artist", "playlist"], "description": "What kind of result to play. Defaults to track." }
              },
              "required": ["query"]
            }
            """),
        Tier: ToolTier.AppApi,
        Scope: SpotifyToolJson.NetScope());

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            string query = ActionToolJson.ReqString(input, "query");
            string kind = ActionToolJson.OptString(input, "kind") ?? "track";
            SpotifyResult r = await _spotify.PlayAsync(query, kind, ct).ConfigureAwait(false);
            return SpotifyToolJson.ToToolResult(toolUseId, r);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"spotify_play failed: {ex.Message}");
        }
    }
}

// ── spotify_pause ─────────────────────────────────────────────────────────────

/// <summary>Pauses Spotify playback. No fields.</summary>
public sealed class SpotifyPauseTool : ITool
{
    private readonly ISpotifyService _spotify;
    public SpotifyPauseTool(ISpotifyService spotify) => _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "spotify_pause",
        Description:
            "Use this when the user asks to pause or stop the music on Spotify — e.g. \"pause\", \"stop the " +
            "music\", \"hold the music\". Pauses playback on the user's active Spotify device.",
        InputSchema: ActionToolJson.Schema("""
            { "type": "object", "properties": {} }
            """),
        Tier: ToolTier.AppApi,
        Scope: SpotifyToolJson.NetScope());

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            SpotifyResult r = await _spotify.PauseAsync(ct).ConfigureAwait(false);
            return SpotifyToolJson.ToToolResult(toolUseId, r);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"spotify_pause failed: {ex.Message}");
        }
    }
}

// ── spotify_resume ────────────────────────────────────────────────────────────

/// <summary>Resumes paused Spotify playback. No fields.</summary>
public sealed class SpotifyResumeTool : ITool
{
    private readonly ISpotifyService _spotify;
    public SpotifyResumeTool(ISpotifyService spotify) => _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "spotify_resume",
        Description:
            "Use this when the user asks to resume or continue the music on Spotify — e.g. \"resume\", \"keep " +
            "playing\", \"unpause\", \"play\" (when something is already cued). Resumes playback on the user's " +
            "active Spotify device.",
        InputSchema: ActionToolJson.Schema("""
            { "type": "object", "properties": {} }
            """),
        Tier: ToolTier.AppApi,
        Scope: SpotifyToolJson.NetScope());

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            SpotifyResult r = await _spotify.ResumeAsync(ct).ConfigureAwait(false);
            return SpotifyToolJson.ToToolResult(toolUseId, r);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"spotify_resume failed: {ex.Message}");
        }
    }
}

// ── spotify_next ──────────────────────────────────────────────────────────────

/// <summary>Skips to the next track on Spotify. No fields.</summary>
public sealed class SpotifyNextTool : ITool
{
    private readonly ISpotifyService _spotify;
    public SpotifyNextTool(ISpotifyService spotify) => _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "spotify_next",
        Description:
            "Use this when the user asks to skip the current song on Spotify — e.g. \"next\", \"skip this\", " +
            "\"next song\", \"I don't like this one\". Skips to the next track on the user's active Spotify device.",
        InputSchema: ActionToolJson.Schema("""
            { "type": "object", "properties": {} }
            """),
        Tier: ToolTier.AppApi,
        Scope: SpotifyToolJson.NetScope());

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            SpotifyResult r = await _spotify.NextAsync(ct).ConfigureAwait(false);
            return SpotifyToolJson.ToToolResult(toolUseId, r);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"spotify_next failed: {ex.Message}");
        }
    }
}

// ── spotify_previous ──────────────────────────────────────────────────────────

/// <summary>Skips to the previous track on Spotify. No fields.</summary>
public sealed class SpotifyPreviousTool : ITool
{
    private readonly ISpotifyService _spotify;
    public SpotifyPreviousTool(ISpotifyService spotify) => _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "spotify_previous",
        Description:
            "Use this when the user asks to go back to the previous song on Spotify — e.g. \"previous\", \"go " +
            "back\", \"play that last song again\", \"back a track\". Skips to the previous track on the user's " +
            "active Spotify device.",
        InputSchema: ActionToolJson.Schema("""
            { "type": "object", "properties": {} }
            """),
        Tier: ToolTier.AppApi,
        Scope: SpotifyToolJson.NetScope());

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            SpotifyResult r = await _spotify.PreviousAsync(ct).ConfigureAwait(false);
            return SpotifyToolJson.ToToolResult(toolUseId, r);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"spotify_previous failed: {ex.Message}");
        }
    }
}

// ── spotify_set_volume ──────────────────────────────────────────────────────────

/// <summary>Sets the Spotify volume. Field: <c>percent</c> (0–100).</summary>
public sealed class SpotifySetVolumeTool : ITool
{
    private readonly ISpotifyService _spotify;
    public SpotifySetVolumeTool(ISpotifyService spotify) => _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "spotify_set_volume",
        Description:
            "Use this when the user asks to change the Spotify volume — e.g. \"turn it up\", \"set the volume " +
            "to 30\", \"make it quieter\", \"max volume\". Sets the playback volume on the user's active " +
            "Spotify device. Pass percent as a number from 0 (mute) to 100 (loudest).",
        InputSchema: ActionToolJson.Schema("""
            {
              "type": "object",
              "properties": {
                "percent": { "type": "integer", "minimum": 0, "maximum": 100, "description": "Volume level from 0 to 100." }
              },
              "required": ["percent"]
            }
            """),
        Tier: ToolTier.AppApi,
        Scope: SpotifyToolJson.NetScope());

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            // -1 sentinel ⇒ the field was absent/unparseable; reject rather than silently picking a volume.
            int percent = ActionToolJson.OptInt(input, "percent", -1);
            if (percent < 0)
                return ToolResult.Error(toolUseId, "spotify_set_volume needs a 'percent' from 0 to 100.");

            SpotifyResult r = await _spotify.SetVolumeAsync(percent, ct).ConfigureAwait(false);
            return SpotifyToolJson.ToToolResult(toolUseId, r);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"spotify_set_volume failed: {ex.Message}");
        }
    }
}

// ── spotify_now_playing ──────────────────────────────────────────────────────────

/// <summary>Reports what is currently playing on Spotify. No fields. Result is trusted first-party metadata.</summary>
public sealed class SpotifyNowPlayingTool : ITool
{
    private readonly ISpotifyService _spotify;
    public SpotifyNowPlayingTool(ISpotifyService spotify) => _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));

    public ToolDescriptor Descriptor { get; } = new(
        Name: "spotify_now_playing",
        Description:
            "Use this when the user asks what is currently playing on Spotify — e.g. \"what's this song?\", " +
            "\"who sings this?\", \"what's playing right now?\". Reports the current track and artist and " +
            "whether it is playing or paused on the user's active Spotify device.",
        InputSchema: ActionToolJson.Schema("""
            { "type": "object", "properties": {} }
            """),
        Tier: ToolTier.AppApi,
        Scope: SpotifyToolJson.NetScope());

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            SpotifyResult r = await _spotify.NowPlayingAsync(ct).ConfigureAwait(false);
            return SpotifyToolJson.ToToolResult(toolUseId, r);
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"spotify_now_playing failed: {ex.Message}");
        }
    }
}

// ── Factory ───────────────────────────────────────────────────────────────────

/// <summary>
/// Builds all seven Tier-2 Spotify tools over a shared <see cref="ISpotifyService"/> so the App composition
/// root registers them in one call, in a STABLE order for prompt-cache stability.
/// </summary>
public static class SpotifyToolFactory
{
    public static IReadOnlyList<ITool> CreateAll(ISpotifyService spotify)
    {
        ArgumentNullException.ThrowIfNull(spotify);
        return new ITool[]
        {
            new SpotifyPlayTool(spotify),
            new SpotifyPauseTool(spotify),
            new SpotifyResumeTool(spotify),
            new SpotifyNextTool(spotify),
            new SpotifyPreviousTool(spotify),
            new SpotifySetVolumeTool(spotify),
            new SpotifyNowPlayingTool(spotify),
        };
    }
}
