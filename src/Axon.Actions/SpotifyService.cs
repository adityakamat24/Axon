using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using Axon.Core;
using SpotifyAPI.Web;

namespace Axon.Actions;

/// <summary>
/// The tier-2 Spotify connected-service implementation (AXON_PRD.md §8 tier-2 AppApi) over
/// <c>SpotifyAPI.Web</c> 7.4.2. It owns two responsibilities:
///
/// <list type="number">
///   <item><b>Connect</b> (<see cref="ConnectAsync"/>): the one-time PKCE authorize flow the tray menu
///   drives — generate a verifier/challenge, open the system browser to Spotify's consent page, capture the
///   redirect on the loopback listener, exchange the code for tokens, and persist the refresh token via the
///   <see cref="ITokenStore"/>. PKCE means no client secret is ever held.</item>
///
///   <item><b>Player/search ops</b>: from the stored refresh token a <see cref="SpotifyClient"/> is built
///   lazily with a <see cref="PKCEAuthenticator"/> that auto-refreshes the short-lived access token, then
///   play / pause / resume / next / previous / set-volume / now-playing are issued through it.</item>
/// </list>
///
/// <para><b>Error discipline.</b> Every public op returns a <see cref="SpotifyResult"/> and never throws for
/// an expected API condition. Spotify <see cref="APIException"/> status codes are mapped to spoken-friendly
/// statuses: 403 ⇒ <see cref="SpotifyStatus.NoPremium"/>, 404 / NO_ACTIVE_DEVICE ⇒
/// <see cref="SpotifyStatus.NoActiveDevice"/>, 429 ⇒ <see cref="SpotifyStatus.RateLimited"/>; a missing
/// client id / refresh token ⇒ <see cref="SpotifyStatus.NotConnected"/>; an empty search ⇒
/// <see cref="SpotifyStatus.NotFound"/>; anything else ⇒ <see cref="SpotifyStatus.Error"/>.</para>
///
/// <para><b>Confinement.</b> The class does NO safety gating itself — the §12 substrate (scope enforcer,
/// audit, spend cap, gate) owns policy one layer up, exactly like <see cref="SystemActions"/>. Playback is
/// benign, so the tools require no confirmation; everything still flows through the audited orchestrator.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SpotifyService : ISpotifyService
{
    /// <summary>
    /// The loopback redirect URI registered in the Spotify developer dashboard. Spotify requires an exact
    /// match, so this is fixed (not an ephemeral port). The <see cref="LoopbackRedirectListener"/> prefix is
    /// the same URI with the trailing slash <see cref="HttpListener"/> demands.
    /// </summary>
    private const string RedirectUri = "http://127.0.0.1:8888/callback";
    private const string RedirectUriPrefix = "http://127.0.0.1:8888/callback/";

    private static readonly string[] PkceScopes =
    {
        Scopes.UserReadPlaybackState,
        Scopes.UserModifyPlaybackState,
        Scopes.UserReadCurrentlyPlaying,
    };

    private readonly ITokenStore _tokens;

    // The lazily-built client is cached against the refresh token it was built from, so a token change
    // (a fresh connect) rebuilds it rather than silently reusing the old account's authenticator.
    private SpotifyClient? _client;
    private string? _clientForRefreshToken;

    public SpotifyService(ITokenStore tokens)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    // ── Connect (tray flow) ──────────────────────────────────────────────────

    /// <summary>
    /// Runs the one-time PKCE authorize flow: generate codes, open the browser to Spotify's consent page,
    /// await the loopback redirect, exchange the authorization code for tokens, and persist the refresh
    /// token. Returns <see cref="SpotifyStatus.Ok"/> on success or a mapped status on failure. Requires a
    /// configured client id (the user's Spotify developer-app id) in the token store.
    /// </summary>
    public async Task<SpotifyResult> ConnectAsync(CancellationToken ct = default)
    {
        string? clientId = _tokens.GetClientId();
        if (string.IsNullOrWhiteSpace(clientId))
            return new SpotifyResult(SpotifyStatus.NotConnected,
                "Add your Spotify client id in settings first, then connect from the tray menu.");

        try
        {
            (string verifier, string challenge) = PKCEUtil.GenerateCodes();

            // A random CSRF state the loopback listener validates the callback against (fail closed on mismatch).
            string state = Guid.NewGuid().ToString("N");

            var login = new LoginRequest(new Uri(RedirectUri), clientId, LoginRequest.ResponseType.Code)
            {
                CodeChallengeMethod = "S256",
                CodeChallenge = challenge,
                State = state,
                Scope = PkceScopes,
            };

            using var listener = new LoopbackRedirectListener(RedirectUriPrefix);

            // Open the user's default browser to the consent page (shell-execute, same as launch_app).
            Process.Start(new ProcessStartInfo
            {
                FileName = login.ToUri().ToString(),
                UseShellExecute = true,
            });

            string code = await listener.WaitForCodeAsync(state, ct).ConfigureAwait(false);

            var oauth = new OAuthClient();
            PKCETokenResponse token = await oauth
                .RequestToken(new PKCETokenRequest(clientId, code, new Uri(RedirectUri), verifier), ct)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(token.RefreshToken))
                return new SpotifyResult(SpotifyStatus.Error,
                    "Spotify did not return a refresh token; please try connecting again.");

            _tokens.SaveRefreshToken(token.RefreshToken);

            // Invalidate any cached client so the next op rebuilds against the newly-connected account.
            _client = null;
            _clientForRefreshToken = null;

            return SpotifyResult.Ok("Spotify connected.");
        }
        catch (OperationCanceledException)
        {
            return new SpotifyResult(SpotifyStatus.Error, "Connecting to Spotify was cancelled.");
        }
        catch (Exception ex)
        {
            return Map(ex);
        }
    }

    // ── Player / search ops ──────────────────────────────────────────────────

    public Task<SpotifyResult> PlayAsync(string query, string kind, CancellationToken ct = default) =>
        RunAsync(async client =>
        {
            if (string.IsNullOrWhiteSpace(query))
                return new SpotifyResult(SpotifyStatus.NotFound, "Tell me what to play.");

            SearchRequest.Types type = SearchTypeFor(kind, out string normalizedKind);
            SearchResponse search = await client.Search
                .Item(new SearchRequest(type, query), ct).ConfigureAwait(false);

            // Resolve a device to play on BEFORE issuing playback. If Spotify isn't open anywhere, this
            // launches the desktop app and waits for it to come online — so "play X" just works instead of
            // erroring with "no active device". Null means we truly couldn't get a device.
            string? deviceId = await EnsureActiveDeviceAsync(client, ct).ConfigureAwait(false);
            if (deviceId is null)
                return new SpotifyResult(SpotifyStatus.NoActiveDevice,
                    "I couldn't find a Spotify device — make sure the Spotify app is installed, or open it on your phone, then ask again.");

            // A track plays via its Uris list; an artist/playlist plays via the ContextUri. The resolved
            // DeviceId targets (and wakes) that device so playback starts even if it was idle.
            if (normalizedKind == "track")
            {
                FullTrack? track = search.Tracks?.Items?.FirstOrDefault();
                if (track is null)
                    return new SpotifyResult(SpotifyStatus.NotFound, $"I couldn't find a track for '{query}'.");

                await client.Player
                    .ResumePlayback(new PlayerResumePlaybackRequest { Uris = new[] { track.Uri }, DeviceId = deviceId }, ct)
                    .ConfigureAwait(false);
                return SpotifyResult.Ok($"Playing {track.Name} by {JoinArtists(track.Artists)}.");
            }

            if (normalizedKind == "artist")
            {
                FullArtist? artist = search.Artists?.Items?.FirstOrDefault();
                if (artist is null)
                    return new SpotifyResult(SpotifyStatus.NotFound, $"I couldn't find an artist for '{query}'.");

                await client.Player
                    .ResumePlayback(new PlayerResumePlaybackRequest { ContextUri = artist.Uri, DeviceId = deviceId }, ct)
                    .ConfigureAwait(false);
                return SpotifyResult.Ok($"Playing {artist.Name}.");
            }

            // playlist
            FullPlaylist? playlist = search.Playlists?.Items?.FirstOrDefault();
            if (playlist is null)
                return new SpotifyResult(SpotifyStatus.NotFound, $"I couldn't find a playlist for '{query}'.");

            await client.Player
                .ResumePlayback(new PlayerResumePlaybackRequest { ContextUri = playlist.Uri, DeviceId = deviceId }, ct)
                .ConfigureAwait(false);
            return SpotifyResult.Ok($"Playing the playlist {playlist.Name}.");
        }, ct);

    public Task<SpotifyResult> PauseAsync(CancellationToken ct = default) =>
        RunAsync(async client =>
        {
            await client.Player.PausePlayback(ct).ConfigureAwait(false);
            return SpotifyResult.Ok("Paused.");
        }, ct);

    public Task<SpotifyResult> ResumeAsync(CancellationToken ct = default) =>
        RunAsync(async client =>
        {
            await client.Player.ResumePlayback(ct).ConfigureAwait(false);
            return SpotifyResult.Ok("Playing.");
        }, ct);

    public Task<SpotifyResult> NextAsync(CancellationToken ct = default) =>
        RunAsync(async client =>
        {
            await client.Player.SkipNext(ct).ConfigureAwait(false);
            return SpotifyResult.Ok("Skipped to the next track.");
        }, ct);

    public Task<SpotifyResult> PreviousAsync(CancellationToken ct = default) =>
        RunAsync(async client =>
        {
            await client.Player.SkipPrevious(ct).ConfigureAwait(false);
            return SpotifyResult.Ok("Went back to the previous track.");
        }, ct);

    public Task<SpotifyResult> SetVolumeAsync(int percent, CancellationToken ct = default) =>
        RunAsync(async client =>
        {
            int clamped = Math.Clamp(percent, 0, 100);
            await client.Player.SetVolume(new PlayerVolumeRequest(clamped), ct).ConfigureAwait(false);
            return SpotifyResult.Ok($"Volume set to {clamped} percent.");
        }, ct);

    public Task<SpotifyResult> NowPlayingAsync(CancellationToken ct = default) =>
        RunAsync(async client =>
        {
            CurrentlyPlayingContext? playback = await client.Player
                .GetCurrentPlayback(ct).ConfigureAwait(false);

            if (playback?.Item is null)
                return SpotifyResult.Ok("Nothing is playing right now.");

            string verb = playback.IsPlaying ? "Now playing" : "Paused on";
            if (playback.Item is FullTrack track)
                return SpotifyResult.Ok($"{verb} {track.Name} by {JoinArtists(track.Artists)}.");
            if (playback.Item is FullEpisode episode)
                return SpotifyResult.Ok($"{verb} {episode.Name}.");

            return SpotifyResult.Ok($"{verb} something on Spotify.");
        }, ct);

    public Task<NowPlayingInfo?> GetNowPlayingAsync(CancellationToken ct = default) =>
        RunAsync<NowPlayingInfo?>(async client =>
        {
            CurrentlyPlayingContext? playback = await client.Player
                .GetCurrentPlayback(ct).ConfigureAwait(false);
            return MapNowPlaying(playback);
        }, fallback: null, ct);

    // ── Internals ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves the lazily-built client, runs <paramref name="op"/> against it, and funnels every failure
    /// through <see cref="Map"/> so an op never throws for an expected API condition. When no account is
    /// connected the op short-circuits to <see cref="SpotifyStatus.NotConnected"/> without touching the network.
    /// </summary>
    private async Task<SpotifyResult> RunAsync(Func<SpotifyClient, Task<SpotifyResult>> op, CancellationToken ct)
    {
        SpotifyClient? client = TryGetClient();
        if (client is null)
            return new SpotifyResult(SpotifyStatus.NotConnected, "Connect Spotify from the tray menu first.");

        try
        {
            ct.ThrowIfCancellationRequested();
            return await op(client).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new SpotifyResult(SpotifyStatus.Error, "That Spotify request was cancelled.");
        }
        catch (APIException api) when (IsTransient(api) && !ct.IsCancellationRequested)
        {
            // Transient Spotify server hiccup — most often a 500 "Failed to remove token" during a token
            // refresh. The failure happens at the FIRST call (the refresh), before the action runs, so the
            // op is safe to retry: rebuild the client (fresh authenticator) and run it ONCE more after a
            // short backoff. (Even next/previous are safe — no skip happened on the failed attempt.)
            LogSpotifyException(api);
            InvalidateClient();
            try
            {
                await Task.Delay(700, ct).ConfigureAwait(false);
                SpotifyClient? retry = TryGetClient();
                if (retry is not null)
                    return await op(retry).ConfigureAwait(false);
            }
            catch (Exception retryEx)
            {
                return Map(retryEx);
            }
            return Map(api);
        }
        catch (Exception ex)
        {
            return Map(ex);
        }
    }

    /// <summary>A 5xx from Spotify is a server-side hiccup worth one retry (includes the flaky 500 "Failed to remove token").</summary>
    private static bool IsTransient(APIException api)
    {
        int? code = (int?)api.Response?.StatusCode;
        return code is 500 or 502 or 503 or 504;
    }

    /// <summary>Drops the cached client so the next call rebuilds a fresh authenticator from the stored token.</summary>
    private void InvalidateClient()
    {
        _client = null;
        _clientForRefreshToken = null;
    }

    /// <summary>
    /// The non-spoken sibling of the <see cref="SpotifyResult"/> <see cref="RunAsync"/>, for ops (like the
    /// structured now-playing snapshot) whose result is a plain value rather than a spoken status. It keeps
    /// the identical never-throw discipline: when no account is connected, the op is cancelled, or any error
    /// is raised, it returns <paramref name="fallback"/> instead of propagating — the UI treats that as
    /// "nothing to show" rather than crashing.
    /// </summary>
    private async Task<T> RunAsync<T>(Func<SpotifyClient, Task<T>> op, T fallback, CancellationToken ct)
    {
        SpotifyClient? client = TryGetClient();
        if (client is null)
            return fallback;

        try
        {
            ct.ThrowIfCancellationRequested();
            return await op(client).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogSpotifyException(ex);
            return fallback;
        }
    }

    /// <summary>
    /// Pure mapping from a Spotify <see cref="CurrentlyPlayingContext"/> to a structured
    /// <see cref="NowPlayingInfo"/> for the presence UI. Returns null when nothing is playing or the playing
    /// item is not a <see cref="FullTrack"/> (e.g. a podcast episode the island does not render). The album
    /// art is the first image of the track's album, or null when the album exposes none. Kept side-effect
    /// free (no client / network) so it is directly unit-testable.
    /// </summary>
    internal static NowPlayingInfo? MapNowPlaying(CurrentlyPlayingContext? playback)
    {
        if (playback?.Item is not FullTrack track)
            return null;

        string? art = track.Album?.Images?.FirstOrDefault()?.Url;
        return new NowPlayingInfo(
            track.Name,
            JoinArtists(track.Artists),
            art,
            playback.IsPlaying,
            playback.ProgressMs,
            track.DurationMs);
    }

    /// <summary>
    /// Builds (and caches) a <see cref="SpotifyClient"/> from the stored client id + refresh token using a
    /// <see cref="PKCEAuthenticator"/> that auto-refreshes the access token. Returns null when no client id
    /// or refresh token is configured (the caller maps that to <see cref="SpotifyStatus.NotConnected"/>).
    /// </summary>
    private SpotifyClient? TryGetClient()
    {
        string? clientId = _tokens.GetClientId();
        string? refreshToken = _tokens.GetRefreshToken();
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(refreshToken))
            return null;

        if (_client is not null && string.Equals(_clientForRefreshToken, refreshToken, StringComparison.Ordinal))
            return _client;

        var authenticator = new PKCEAuthenticator(clientId, new PKCETokenResponse { RefreshToken = refreshToken });
        // Spotify ROTATES the refresh token on (most) access-token refreshes; persist the new one so the NEXT
        // app launch doesn't start from a stale token — a prime cause of cross-run "Spotify isn't responding".
        authenticator.TokenRefreshed += (_, token) =>
        {
            if (!string.IsNullOrWhiteSpace(token.RefreshToken))
            {
                _tokens.SaveRefreshToken(token.RefreshToken);
                _clientForRefreshToken = token.RefreshToken; // keep the cache key in sync so we don't rebuild
            }
        };
        SpotifyClientConfig config = SpotifyClientConfig.CreateDefault().WithAuthenticator(authenticator);
        _client = new SpotifyClient(config);
        _clientForRefreshToken = refreshToken;
        return _client;
    }

    /// <summary>Maps a requested play kind onto the search type and the normalized kind string.</summary>
    private static SearchRequest.Types SearchTypeFor(string? kind, out string normalized)
    {
        normalized = (kind ?? "track").Trim().ToLowerInvariant();
        return normalized switch
        {
            "artist" => SearchRequest.Types.Artist,
            "playlist" => SearchRequest.Types.Playlist,
            _ => SearchRequest.Types.Track, // default + any unknown value falls back to a track search
        };
    }

    /// <summary>
    /// Resolves a device to play on. If Spotify already exposes a device (active or idle) it returns that
    /// device's id; otherwise it LAUNCHES the Spotify desktop app and polls briefly for a device to register,
    /// so "play X" works from cold instead of erroring with "no active device". Returns null only when no
    /// device can be obtained (e.g. Spotify isn't installed and no phone/other device is online).
    /// </summary>
    private static async Task<string?> EnsureActiveDeviceAsync(SpotifyClient client, CancellationToken ct)
    {
        string? id = await PickDeviceAsync(client, ct).ConfigureAwait(false);
        if (id is not null) return id;

        Logger.Log("[Spotify] no device available — launching the Spotify app and waiting for it to come online");
        LaunchSpotifyApp();

        // Spotify cold-start can take several seconds to appear as a Connect device; poll up to ~10s.
        for (int i = 0; i < 10 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(1000, ct).ConfigureAwait(false);
            id = await PickDeviceAsync(client, ct).ConfigureAwait(false);
            if (id is not null) return id;
        }
        return null;
    }

    /// <summary>Picks the best controllable device: an already-active one, else a non-restricted computer, else any non-restricted device.</summary>
    private static async Task<string?> PickDeviceAsync(SpotifyClient client, CancellationToken ct)
    {
        DeviceResponse devices = await client.Player.GetAvailableDevices(ct).ConfigureAwait(false);
        var list = devices?.Devices;
        Logger.Log($"[Spotify] available devices: {list?.Count ?? 0}");
        if (list is null || list.Count == 0) return null;

        Device chosen = list.FirstOrDefault(d => d.IsActive)
                     ?? list.FirstOrDefault(d => !d.IsRestricted && string.Equals(d.Type, "Computer", StringComparison.OrdinalIgnoreCase))
                     ?? list.FirstOrDefault(d => !d.IsRestricted)
                     ?? list[0];
        return chosen?.Id;
    }

    /// <summary>
    /// Launches the installed Spotify desktop app via its registered <c>spotify:</c> protocol so playback has a
    /// device to target. Hardcoded to Spotify (not arbitrary process launch) and best-effort — if the protocol
    /// is not registered (Spotify not installed) it is a no-op and the caller falls back to a clear message.
    /// </summary>
    private static void LaunchSpotifyApp()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "spotify:", UseShellExecute = true });
        }
        catch
        {
            // Spotify desktop not installed / protocol unregistered — best effort only.
        }
    }

    private static string JoinArtists(IEnumerable<SimpleArtist>? artists)
    {
        string[] names = (artists ?? Enumerable.Empty<SimpleArtist>())
            .Select(a => a.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToArray();
        return names.Length == 0 ? "an unknown artist" : string.Join(", ", names);
    }

    /// <summary>
    /// Maps an exception from the Spotify API onto a spoken-friendly <see cref="SpotifyResult"/>. The status
    /// code on an <see cref="APIException"/> distinguishes the common, expected conditions (no Premium / no
    /// active device / rate-limited); everything else is a generic error.
    /// </summary>
    private static SpotifyResult Map(Exception ex)
    {
        LogSpotifyException(ex);

        if (ex is APIException api)
        {
            HttpStatusCode? code = api.Response?.StatusCode;
            string message = api.Message ?? string.Empty;

            switch (code)
            {
                case HttpStatusCode.Unauthorized: // 401 — access/refresh token rejected (stale or revoked)
                    return new SpotifyResult(SpotifyStatus.NotConnected,
                        "I lost the Spotify connection — reconnect it from the tray menu.");

                case HttpStatusCode.Forbidden: // 403
                    return new SpotifyResult(SpotifyStatus.NoPremium,
                        "You'll need Spotify Premium to control playback.");

                case HttpStatusCode.NotFound: // 404 — typically no active device
                    return new SpotifyResult(SpotifyStatus.NoActiveDevice,
                        "Open Spotify on a device first, then ask again.");

                case (HttpStatusCode)429: // Too Many Requests
                    return new SpotifyResult(SpotifyStatus.RateLimited,
                        "Spotify is busy right now; try again in a moment.");
            }

            // Some "no active device" failures surface as a 404 body or a NO_ACTIVE_DEVICE reason string
            // rather than a clean status code; catch that text too.
            if (message.Contains("NO_ACTIVE_DEVICE", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("no active device", StringComparison.OrdinalIgnoreCase))
            {
                return new SpotifyResult(SpotifyStatus.NoActiveDevice,
                    "Open Spotify on a device first, then ask again.");
            }

            return new SpotifyResult(SpotifyStatus.Error,
                "Sorry, Spotify returned an error. Please try again.");
        }

        return new SpotifyResult(SpotifyStatus.Error,
            "Sorry, I couldn't reach Spotify. Please try again.");
    }

    /// <summary>
    /// Logs the real cause of a Spotify failure (exception type, HTTP status, and Spotify's response body —
    /// which carries the actual reason, e.g. <c>invalid_grant</c> / <c>NO_ACTIVE_DEVICE</c> / Premium-required)
    /// so a generic spoken reply still leaves a precise trace in axon.log. Never throws.
    /// </summary>
    private static void LogSpotifyException(Exception ex)
    {
        try
        {
            if (ex is APIException api)
            {
                string body = api.Response?.Body?.ToString() ?? "";
                if (body.Length > 300) body = body[..300];
                Logger.Error($"[Spotify] APIException status={(int?)api.Response?.StatusCode} msg=\"{api.Message}\" body={body}");
            }
            else
            {
                Logger.Error($"[Spotify] {ex.GetType().Name}: {ex.Message}");
            }
        }
        catch { /* logging must never throw */ }
    }
}
