using Axon.Core;
using Velopack;
using Velopack.Sources;

namespace Axon;

/// <summary>
/// Background auto-update for an always-running tray app — built for politeness, not interruption: check
/// every ~6h against a GitHub-Releases feed, download silently, then surface ONE quiet affordance ("update
/// ready — restarts when you quit"); the staged update applies via WaitExitThenApplyUpdates when the user
/// quits naturally. Fully inert unless BOTH conditions hold: the app is Velopack-INSTALLED (not a dev build)
/// and <see cref="AppSettings.UpdateFeedUrl"/> is set — so day-to-day development is completely unaffected.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly UpdateManager? _manager;
    private readonly System.Threading.Timer? _timer;
    private UpdateInfo? _staged;

    /// <summary>Fired (from a worker thread) when an update has been downloaded and staged.</summary>
    public event Action<string>? UpdateStaged;

    public bool IsActive => _manager is not null;
    public bool HasStagedUpdate => _staged is not null;

    public UpdateService(AppSettings settings)
    {
        _settings = settings;
        if (string.IsNullOrWhiteSpace(settings.UpdateFeedUrl))
            return; // no feed configured — dormant
        try
        {
            var manager = new UpdateManager(new GithubSource(settings.UpdateFeedUrl, null, prerelease: false));
            if (!manager.IsInstalled)
            {
                Logger.Log("[Update] running from a non-installed build — auto-update dormant");
                return;
            }
            _manager = manager;
            // First check shortly after startup (off the startup path), then every 6h.
            _timer = new System.Threading.Timer(_ => _ = CheckAsync(manual: false),
                null, TimeSpan.FromMinutes(3), TimeSpan.FromHours(6));
            Logger.Log("[Update] auto-update active (silent download, applies on quit)");
        }
        catch (Exception ex)
        {
            Logger.Log($"[Update] init failed (updates off this session): {ex.Message}");
        }
    }

    /// <summary>One update check + silent download. Returns a human summary (for the manual flyout action).</summary>
    public async Task<string> CheckAsync(bool manual)
    {
        if (_manager is null)
            return "Auto-update isn't active (no feed configured or not an installed build).";
        try
        {
            if (_staged is not null)
                return $"Update {_staged.TargetFullRelease.Version} is already downloaded — it installs when you quit Axon.";
            UpdateInfo? info = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is null)
                return "You're on the latest version.";
            await _manager.DownloadUpdatesAsync(info).ConfigureAwait(false);
            _staged = info;
            string v = info.TargetFullRelease.Version.ToString();
            Logger.Log($"[Update] {v} downloaded and staged — applies on next quit");
            UpdateStaged?.Invoke(v);
            return $"Update {v} downloaded — it installs when you quit Axon.";
        }
        catch (Exception ex)
        {
            Logger.Log($"[Update] check failed: {ex.Message}");
            return manual ? $"Update check failed: {ex.Message}" : "";
        }
    }

    /// <summary>Called from QuitApp: if an update is staged, apply it after this process exits.</summary>
    public void ApplyOnQuitIfStaged()
    {
        if (_manager is null || _staged is null) return;
        try
        {
            _manager.WaitExitThenApplyUpdates(_staged, silent: true, restart: false);
            Logger.Log("[Update] staged update will apply after exit");
        }
        catch (Exception ex)
        {
            Logger.Log($"[Update] apply-on-quit failed: {ex.Message}");
        }
    }

    public void Dispose() => _timer?.Dispose();
}
