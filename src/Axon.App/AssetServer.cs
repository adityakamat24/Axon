using System.IO;
using System.Reflection;
using Axon.Core;
using Microsoft.Web.WebView2.Core;

namespace Axon;

/// <summary>
/// Extracts the bundled chart assets (echarts.min.js, chart.umd.min.js) to a versioned
/// directory under %LOCALAPPDATA%\Axon\assets\&lt;version&gt;\ on first run, then maps the virtual host
/// <c>https://assets.axon.test/</c> to that folder on a WebView2 instance so boards can load them
/// without inlining 1MB+ of JS into every HTML document.
///
/// <para>axboard.js is intentionally excluded: it is compiled into the assembly as an embedded resource
/// and inlined directly by <see cref="CanvasTemplateSpec"/>. It is never present in the output
/// Assets/ folder, so listing it here would cause the <c>alreadyExtracted</c> check to always fail
/// and re-copy 1.3 MB of JS on every launch.</para>
///
/// The version stamp comes from the app assembly version, so an upgrade always writes fresh files.
/// Extraction is idempotent — if the version directory already contains all expected files it is skipped entirely.
/// </summary>
internal static class AssetServer
{
    private const string VirtualHostName = "assets.axon.test";

    // The asset filenames bundled in Assets/ that we copy out to the versioned folder.
    // axboard.js is excluded: it is an embedded resource inlined by CanvasTemplateSpec —
    // it never exists on disk in the Assets/ folder, so including it would bust the
    // alreadyExtracted idempotency check on every launch.
    private static readonly string[] AssetFiles = ["echarts.min.js", "chart.umd.min.js", "hls.min.js"];

    private static string? _extractedDir;
    private static readonly object _lock = new();

    /// <summary>
    /// Returns the on-disk assets directory (extracting if needed). Thread-safe; call once at startup.
    /// Returns null if extraction fails — callers fall back to CDN gracefully.
    /// </summary>
    public static string? EnsureExtracted()
    {
        if (_extractedDir is not null) return _extractedDir;
        lock (_lock)
        {
            if (_extractedDir is not null) return _extractedDir;
            try
            {
                string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
                string root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Axon", "assets", version);

                // Skip extraction if the directory already contains all expected files.
                bool alreadyExtracted = Directory.Exists(root) &&
                    AssetFiles.All(f => File.Exists(Path.Combine(root, f)));

                if (!alreadyExtracted)
                {
                    Directory.CreateDirectory(root);
                    string assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");
                    foreach (string file in AssetFiles)
                    {
                        string src = Path.Combine(assetsDir, file);
                        if (File.Exists(src))
                            File.Copy(src, Path.Combine(root, file), overwrite: true);
                    }
                }

                _extractedDir = root;
                Logger.Log($"[AssetServer] assets at {root}");
                return root;
            }
            catch (Exception ex)
            {
                Logger.Error($"[AssetServer] extraction failed — charts will use CDN: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Maps <c>https://assets.axon.test/</c> to the on-disk assets folder on <paramref name="core"/>.
    /// Safe to call even when extraction failed — just a no-op if the folder is unavailable.
    /// </summary>
    public static void MapVirtualHost(CoreWebView2 core)
    {
        string? dir = EnsureExtracted();
        if (dir is null) return;
        try
        {
            core.SetVirtualHostNameToFolderMapping(
                VirtualHostName, dir,
                CoreWebView2HostResourceAccessKind.Allow);
            Logger.Log($"[AssetServer] virtual host mapped: https://{VirtualHostName}/ → {dir}");
        }
        catch (Exception ex)
        {
            Logger.Error($"[AssetServer] SetVirtualHostNameToFolderMapping failed: {ex.Message}");
        }
    }
}
