using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Axon.Mcp;

// ── MCP registry search (AXON_PRD.md Phase 4.2 basic) ───────────────────────────
//
// Searches the official MCP registry so the user can discover servers beyond the curated catalog,
// right inside Settings. Verified live (2026-06-09):
//   GET https://registry.modelcontextprotocol.io/v0/servers?search=<q>&limit=<n>
//   → { "servers": [ { "server": { name, description, version, repository{url},
//                       packages?[{ registryType, identifier, version, transport{type} }],
//                       remotes?[{ type, url, headers?[{ name, value, isSecret, isRequired }] }] },
//                     "_meta": {...} } ],
//       "metadata": { "nextCursor", "count" } }
//   (Spec: https://github.com/modelcontextprotocol/registry — server.json schema.)
//
// Mapping to an addable entry:
//   • remotes[]  → a remote server (Url + any required headers; auth left for the user to fill if secret).
//   • npm package → npx -y <identifier>  (needs Node on PATH)
//   • pypi package → uvx <identifier>     (needs uv/uvx on PATH)
// Network failures degrade to a friendly message (HttpResponse is the only thing that throws); the curated
// catalog still works fully offline.

/// <summary>One search result mapped to a ready-to-add shape (or an "unsupported runtime" note).</summary>
public sealed record McpRegistryResult(
    string Name,
    string DisplayName,
    string Description,
    string? RepositoryUrl,
    /// <summary>The addable server entry, or null when no transport we support could be mapped.</summary>
    McpServerEntry? Addable,
    /// <summary>A human note when the entry needs something first (e.g. "Install Node.js to use this npx server").</summary>
    string? RuntimeNote);

/// <summary>Thrown when the registry could not be reached or returned a non-success status.</summary>
public sealed class McpRegistryException : Exception
{
    public McpRegistryException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Detects whether a stdio runtime (Node's <c>npx</c>, uv's <c>uvx</c>) is available on PATH so the UI can
/// give an actionable "install X" message instead of letting a launch fail later. Pure-ish: the probe is a
/// PATH scan (no process spawn) so it is fast and side-effect-free.
/// </summary>
public static class McpRuntimeProbe
{
    /// <summary>True if a command resolvable to <paramref name="baseName"/> (npx/uvx/node/...) exists on PATH.</summary>
    public static bool IsOnPath(string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName)) return false;
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return false;

        // Windows shims are .cmd/.bat; also accept bare and .exe.
        string[] exts = OperatingSystem.IsWindows()
            ? new[] { "", ".cmd", ".bat", ".exe", ".com" }
            : new[] { "" };

        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                try
                {
                    if (File.Exists(Path.Combine(dir.Trim(), baseName + ext)))
                        return true;
                }
                catch { /* malformed PATH segment — skip */ }
            }
        }
        return false;
    }

    /// <summary>An actionable install message for a missing runtime, or null when present.</summary>
    public static string? NoteFor(string command)
    {
        string baseName = command.ToLowerInvariant() switch
        {
            "npx" or "npm" => "npx",
            "uvx" => "uvx",
            _ => command,
        };
        if (IsOnPath(baseName)) return null;
        return baseName switch
        {
            "npx" => "This server runs on Node.js, which isn't installed. Install Node.js (nodejs.org) and reconnect.",
            "uvx" => "This server runs on Python via uv, which isn't installed. Install uv (astral.sh/uv, or run \"winget install astral-sh.uv\") and reconnect.",
            _ => $"This server needs '{baseName}' on your PATH.",
        };
    }
}

/// <summary>Searches the official MCP registry and maps results to addable entries.</summary>
public sealed class McpRegistryClient
{
    /// <summary>The canonical registry base (verified live 2026-06-09).</summary>
    public const string DefaultBaseUrl = "https://registry.modelcontextprotocol.io";

    // Returns the raw JSON body for GET {base}/v0/servers?search=&limit=. Injectable so tests parse a FIXTURE
    // with no live network.
    private readonly Func<string, CancellationToken, Task<string>> _fetch;
    private readonly string _baseUrl;

    /// <summary>Production ctor: real HTTP via a short-lived HttpClient.</summary>
    public McpRegistryClient(string? baseUrl = null) : this(baseUrl, null) { }

    /// <summary>Test/override ctor: inject a fetch func (fixture body) so registry parsing is offline-testable.</summary>
    public McpRegistryClient(string? baseUrl, Func<string, CancellationToken, Task<string>>? fetch)
    {
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        _fetch = fetch ?? RealFetch;
    }

    /// <summary>
    /// Searches the registry. Throws <see cref="McpRegistryException"/> on a network/HTTP failure (the caller
    /// shows a friendly message and falls back to the catalog). A successful-but-empty search returns an empty list.
    /// </summary>
    public async Task<IReadOnlyList<McpRegistryResult>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
    {
        string q = (query ?? string.Empty).Trim();
        string url = $"{_baseUrl}/v0/servers?limit={Math.Clamp(limit, 1, 50)}" +
                     (q.Length > 0 ? $"&search={Uri.EscapeDataString(q)}" : string.Empty);

        string body;
        try { body = await _fetch(url, ct).ConfigureAwait(false); }
        catch (McpRegistryException) { throw; }
        catch (Exception ex) { throw new McpRegistryException($"Could not reach the MCP registry: {ex.Message}", ex); }

        return ParseResponse(body);
    }

    // ── Parsing (pure; the offline test drives this with a fixture) ──────────────

    /// <summary>Parses a registry /v0/servers response body into addable results. Never throws on shape variance — skips malformed entries.</summary>
    public static IReadOnlyList<McpRegistryResult> ParseResponse(string json)
    {
        var results = new List<McpRegistryResult>();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new McpRegistryException($"The registry returned malformed JSON: {ex.Message}", ex); }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("servers", out var servers) || servers.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var wrapper in servers.EnumerateArray())
            {
                // Each item is { "server": {...}, "_meta": {...} }.
                if (!wrapper.TryGetProperty("server", out var server) || server.ValueKind != JsonValueKind.Object)
                    continue;

                var mapped = MapServer(server);
                if (mapped is not null) results.Add(mapped);
            }
        }
        return results;
    }

    private static McpRegistryResult? MapServer(JsonElement server)
    {
        string? regName = Str(server, "name");
        if (string.IsNullOrWhiteSpace(regName)) return null;

        string description = Str(server, "description") ?? string.Empty;
        string? repo = server.TryGetProperty("repository", out var r) && r.ValueKind == JsonValueKind.Object
            ? Str(r, "url")
            : null;

        // A registry name is reverse-DNS (e.g. "io.github.owner/server-name"). Derive a friendly display + a
        // safe, unique-ish mcp.json name from the last path segment, sanitized to our name charset.
        string display = LastSegment(regName);
        string safeName = SanitizeServerName(regName);

        // Prefer a remote transport (no runtime needed).
        if (server.TryGetProperty("remotes", out var remotes) && remotes.ValueKind == JsonValueKind.Array)
        {
            foreach (var remote in remotes.EnumerateArray())
            {
                string? url = Str(remote, "url");
                if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    continue;

                // Only carry NON-secret headers automatically; secret headers are left for the user to fill in
                // (we don't invent credentials). Note them in the runtime/auth note.
                var headers = new Dictionary<string, string>(StringComparer.Ordinal);
                bool needsSecret = false;
                if (remote.TryGetProperty("headers", out var hs) && hs.ValueKind == JsonValueKind.Array)
                    foreach (var h in hs.EnumerateArray())
                    {
                        string? hn = Str(h, "name");
                        string? hv = Str(h, "value");
                        bool secret = Bool(h, "isSecret") ?? false;
                        if (string.IsNullOrWhiteSpace(hn)) continue;
                        if (secret || (hv?.Contains('{') ?? false)) { needsSecret = true; continue; }
                        if (!string.IsNullOrWhiteSpace(hv)) headers[hn] = hv;
                    }

                var entry = new McpServerEntry(
                    Name: safeName, ServerType: McpServerType.Http, Command: null,
                    Args: Array.Empty<string>(), Env: new Dictionary<string, string>(),
                    Url: uri, Headers: headers, Enabled: true);
                string? note = needsSecret ? "This server needs an API key/token — open mcp.json after adding to paste it." : null;
                return new McpRegistryResult(safeName, display, description, repo, entry, note);
            }
        }

        // Else map the first npm/pypi package to a stdio launch.
        if (server.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Array)
        {
            foreach (var pkg in packages.EnumerateArray())
            {
                string? type = Str(pkg, "registryType");
                string? id = Str(pkg, "identifier");
                if (string.IsNullOrWhiteSpace(id)) continue;

                (string command, string[] args)? launch = type?.ToLowerInvariant() switch
                {
                    "npm" => ("npx", new[] { "-y", id }),
                    "pypi" => ("uvx", new[] { id }),
                    _ => null,
                };
                if (launch is null) continue;

                var (command, args) = launch.Value;
                var entry = new McpServerEntry(
                    Name: safeName, ServerType: McpServerType.Stdio, Command: command,
                    Args: args, Env: new Dictionary<string, string>(),
                    Url: null, Headers: new Dictionary<string, string>(), Enabled: true);
                string? note = McpRuntimeProbe.NoteFor(command);
                return new McpRegistryResult(safeName, display, description, repo, entry, note);
            }
        }

        // No mappable transport — surface as informational only (no Addable).
        return new McpRegistryResult(safeName, display, description, repo, Addable: null,
            RuntimeNote: "No remote URL or npm/PyPI package found for this server.");
    }

    private static async Task<string> RealFetch(string url, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Axon/1.0 (+mcp-registry-search)");
        using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new McpRegistryException($"The MCP registry returned {(int)resp.StatusCode} {resp.ReasonPhrase}.");
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    // ── small JSON helpers ──────────────────────────────────────────────────────
    private static string? Str(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool? Bool(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null : null;

    private static string LastSegment(string regName)
    {
        int slash = regName.LastIndexOf('/');
        return slash >= 0 && slash < regName.Length - 1 ? regName[(slash + 1)..] : regName;
    }

    /// <summary>Sanitizes a registry name to the strict mcp.json name charset (letters/digits/-/_/.), ≤64 chars.</summary>
    internal static string SanitizeServerName(string regName)
    {
        string candidate = LastSegment(regName);
        var sb = new System.Text.StringBuilder(candidate.Length);
        foreach (char c in candidate)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-');
        string result = sb.ToString().Trim('-');
        if (result.Length == 0) result = "server";
        if (result.Length > 64) result = result[..64];
        return result;
    }
}
