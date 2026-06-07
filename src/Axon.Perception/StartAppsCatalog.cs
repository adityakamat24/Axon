using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Axon.Perception;

/// <summary>One launchable Start-menu app: its display <see cref="Name"/> and its AppUserModelId (<see cref="AppId"/>).</summary>
public sealed record StartApp(string Name, string AppId);

/// <summary>
/// The catalog of ALL launchable Start-menu apps — including UWP/Store apps (Camera, Photos, Store-installed
/// Notion, …) that the Uninstall-registry list (<see cref="PerceptionReads.ListInstalledApps"/>) misses entirely.
/// It is the only comprehensive source of UWP AppUserModelIds, obtained from the built-in <c>Get-StartApps</c>
/// PowerShell cmdlet and CACHED for the session (apps rarely change; this avoids a ~0.5s spawn per query).
///
/// <para>Used for two things: (1) discovery — merged into <c>list_installed_apps</c> so "is Notion installed?"
/// is correct; (2) launch — resolving a spoken friendly name ("camera") to its AppId so
/// <see cref="SystemActions.LaunchApp"/> can open it via <c>shell:AppsFolder\&lt;AppId&gt;</c> (ShellExecute on a
/// bare UWP name can't). Degrades to an empty catalog on any failure, so callers simply fall back to their
/// prior behavior. The JSON parse + name resolution are pure/injectable so they unit-test without the spawn.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartAppsCatalog
{
    private readonly Func<string> _fetcher;
    private IReadOnlyList<StartApp>? _cache;

    /// <param name="jsonFetcher">
    /// Returns the <c>Get-StartApps | ConvertTo-Json</c> output. Defaults to the real PowerShell spawn; tests
    /// inject a fake returning sample JSON so the parse/resolve/filter logic is verified without launching anything.
    /// </param>
    public StartAppsCatalog(Func<string>? jsonFetcher = null) => _fetcher = jsonFetcher ?? FetchViaPowerShell;

    /// <summary>The cached catalog (fetched + parsed once, lazily, on first use).</summary>
    public IReadOnlyList<StartApp> Apps => _cache ??= Parse(SafeFetch());

    private string SafeFetch()
    {
        try { return _fetcher(); }
        catch { return string.Empty; }
    }

    /// <summary>Resolves a spoken/typed app name to its AppId (normalized exact match, then normalized "contains" preferring the shortest name). Null if none.</summary>
    public string? ResolveAppId(string query) => Resolve(Apps, query);

    /// <summary>The apps whose name matches <paramref name="nameFilter"/> (normalized contains; all when null/empty), capped at <paramref name="max"/>.</summary>
    public IReadOnlyList<StartApp> Find(string? nameFilter, int max)
    {
        IEnumerable<StartApp> apps = Apps;
        if (!string.IsNullOrWhiteSpace(nameFilter))
        {
            string nf = PerceptionReads.NormalizeName(nameFilter);
            if (nf.Length > 0)
                apps = apps.Where(a => PerceptionReads.NormalizeName(a.Name).Contains(nf, StringComparison.Ordinal));
        }
        return apps.Take(max > 0 ? max : int.MaxValue).ToList();
    }

    // ── Pure helpers (unit-tested) ───────────────────────────────────────────────

    /// <summary>Parses <c>Get-StartApps | ConvertTo-Json</c> output (a JSON array, or a single object when there is exactly one app). Never throws.</summary>
    internal static IReadOnlyList<StartApp> Parse(string json)
    {
        var list = new List<StartApp>();
        if (string.IsNullOrWhiteSpace(json))
            return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement el in root.EnumerateArray())
                    AddApp(el, list);
            }
            else
            {
                AddApp(root, list); // ConvertTo-Json emits a bare object for a single result
            }
        }
        catch (JsonException)
        {
            // Malformed output (e.g. an error string) → treat as no apps.
        }
        return list;
    }

    private static void AddApp(JsonElement el, List<StartApp> list)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return;
        string? name = el.TryGetProperty("Name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        string? appId = el.TryGetProperty("AppID", out JsonElement a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(appId))
            list.Add(new StartApp(name!.Trim(), appId!.Trim()));
    }

    /// <summary>Normalized name resolution: exact match first, then the shortest name that contains the query. Null if none.</summary>
    internal static string? Resolve(IReadOnlyList<StartApp> apps, string query)
    {
        if (apps.Count == 0 || string.IsNullOrWhiteSpace(query))
            return null;
        string nq = PerceptionReads.NormalizeName(query);
        if (nq.Length == 0)
            return null;

        foreach (StartApp a in apps)
            if (PerceptionReads.NormalizeName(a.Name) == nq)
                return a.AppId;

        StartApp? best = null;
        foreach (StartApp a in apps)
        {
            if (PerceptionReads.NormalizeName(a.Name).Contains(nq, StringComparison.Ordinal) &&
                (best is null || a.Name.Length < best.Name.Length))
            {
                best = a;
            }
        }
        return best?.AppId;
    }

    /// <summary>Runs <c>Get-StartApps | ConvertTo-Json</c> (built-in) and returns its stdout; "" on any failure/timeout.</summary>
    private static string FetchViaPowerShell()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"Get-StartApps | ConvertTo-Json -Compress\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process? p = Process.Start(psi);
            if (p is null)
                return string.Empty;
            string output = p.StandardOutput.ReadToEnd(); // read before WaitForExit to avoid a full-pipe stall
            if (!p.WaitForExit(8000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* best-effort */ }
                return string.Empty;
            }
            return output;
        }
        catch
        {
            return string.Empty;
        }
    }
}
