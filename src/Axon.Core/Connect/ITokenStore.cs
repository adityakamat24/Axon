namespace Axon.Core;

/// <summary>
/// Persistent store for a connected service's OAuth credentials (AXON_PRD.md §8 tier-2 AppApi). It hides
/// <em>where</em> the client id + refresh token live (settings file, OS credential vault, …) from the token
/// machinery that authorizes and refreshes the access token, so the auth flow can be unit-tested against a
/// fake store with no disk or DPAPI involved.
/// </summary>
public interface ITokenStore
{
    /// <summary>The developer-app client id for the PKCE flow, or null/empty if not configured yet.</summary>
    string? GetClientId();

    /// <summary>The saved OAuth refresh token, or null if none has been persisted yet.</summary>
    string? GetRefreshToken();

    /// <summary>Persists a (re)issued refresh token, replacing any previous value.</summary>
    void SaveRefreshToken(string token);
}

/// <summary>
/// <see cref="ITokenStore"/> backed by an <see cref="AppSettings"/> instance: the client id maps to
/// <see cref="AppSettings.SpotifyClientId"/> (plaintext) and the refresh token to
/// <see cref="AppSettings.SpotifyRefreshToken"/> (DPAPI-protected at rest via <see cref="AppSettings.Save()"/>).
/// Saving a token writes through to the settings file immediately so a refreshed token survives a restart.
/// </summary>
public sealed class SettingsTokenStore : ITokenStore
{
    private readonly AppSettings _settings;

    public SettingsTokenStore(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public string? GetClientId() => _settings.SpotifyClientId;

    public string? GetRefreshToken() =>
        string.IsNullOrEmpty(_settings.SpotifyRefreshToken) ? null : _settings.SpotifyRefreshToken;

    public void SaveRefreshToken(string token)
    {
        _settings.SpotifyRefreshToken = token ?? "";
        _settings.Save();
    }
}
