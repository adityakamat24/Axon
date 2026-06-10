using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Axon.Mcp;

// ── McpConfig ──────────────────────────────────────────────────────────────────
//
// Parses and serialises the de-facto MCP server config superset written to
//   %APPDATA%\Axon\mcp.json
//
// Schema (mirrors Claude Desktop + all major MCP hosts):
// {
//   "mcpServers": {
//     "<name>": {
//       "type"?    : "stdio" | "http" | "sse"   (inferred from command/url when absent)
//       "command"? : "npx"                       (stdio only)
//       "args"?    : ["@modelcontextprotocol/server-everything"]
//       "env"?     : { "KEY": "VALUE" }
//       "url"?     : "https://..."               (http/sse only)
//       "headers"? : { "Authorization": "Bearer …" }
//       "enabled"? : true                        (default true)
//     }
//   }
// }
//
// Validation is strict and surfaces human-readable error messages because these
// messages are shown directly in the consent/error UI.

/// <summary>
/// The parsed, validated representation of one MCP server entry from mcp.json.
/// </summary>
public sealed record McpServerEntry(
    string Name,
    McpServerType ServerType,
    // stdio
    string? Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env,
    // http/sse
    Uri? Url,
    IReadOnlyDictionary<string, string> Headers,
    bool Enabled,
    // OAuth (remote only). Default None ⇒ byte-identical behaviour to a pre-OAuth entry. When OAuth or
    // OAuthClientId, the HTTP transport wires ClientOAuthOptions (browser sign-in + DPAPI token cache).
    // Persisted under an "axonAuth" block in mcp.json so power users can still hand-edit.
    McpServerAuthKind AuthKind = McpServerAuthKind.None,
    string? OAuthClientId = null,
    string? OAuthClientSecret = null);

public enum McpServerType { Stdio, Http, Sse }

/// <summary>
/// How a server authenticates. <see cref="None"/> is the default (no OAuth wiring — API-key servers carry
/// their key in Headers/Env, exactly as before). <see cref="OAuth"/> = dynamic client registration (Axon
/// opens the browser; no app setup). <see cref="OAuthClientId"/> = the user supplies their own client id
/// (+ optional secret) from the provider's console (e.g. Google, Asana V2).
/// </summary>
public enum McpServerAuthKind { None, OAuth, OAuthClientId }

/// <summary>
/// Helpers that produce the EXACT, untruncated launch description shown in the consent dialog so the user
/// approves precisely what will run (post-rewrite for stdio, the URL for remote).
/// </summary>
public static class McpServerDescribe
{
    /// <summary>
    /// The full launch line a user is consenting to. For stdio this is the POST-REWRITE command + args
    /// (exactly what Process launches, e.g. <c>cmd.exe /c npx -y server</c>), each token space-joined and
    /// quoted if it contains whitespace. For http/sse it is the absolute URL. Never truncated.
    /// </summary>
    public static string LaunchLine(McpServerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.ServerType == McpServerType.Stdio)
        {
            McpCommandRewriter.Rewrite(entry.Command ?? string.Empty, entry.Args, out var cmd, out var args);
            var sb = new System.Text.StringBuilder(Quote(cmd));
            foreach (var a in args)
            {
                sb.Append(' ');
                sb.Append(Quote(a));
            }
            return sb.ToString();
        }
        return entry.Url?.AbsoluteUri ?? "(no url)";
    }

    private static string Quote(string token) =>
        token.Length == 0 || token.IndexOfAny(new[] { ' ', '\t' }) >= 0 ? $"\"{token}\"" : token;
}

/// <summary>
/// Parses and round-trips %APPDATA%\Axon\mcp.json.
/// Validation errors carry human-readable strings for the consent UI.
/// </summary>
public sealed class McpConfig
{
    /// <summary>The default path for mcp.json.</summary>
    public static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Axon", "mcp.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public IReadOnlyList<McpServerEntry> Servers { get; }

    private McpConfig(IReadOnlyList<McpServerEntry> servers) => Servers = servers;

    /// <summary>Builds a config directly from validated entries (used by the manager to add/toggle servers).</summary>
    public static McpConfig FromEntries(IReadOnlyList<McpServerEntry> servers) =>
        new(servers ?? Array.Empty<McpServerEntry>());

    // ── Static factory ────────────────────────────────────────────────────────

    /// <summary>
    /// Loads mcp.json from <paramref name="path"/> (defaults to <see cref="DefaultPath"/>).
    /// Returns an empty config when the file does not exist.
    /// Throws <see cref="McpConfigException"/> on parse or validation errors.
    /// </summary>
    public static McpConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            return new McpConfig(Array.Empty<McpServerEntry>());

        string json;
        try { json = File.ReadAllText(path); }
        catch (Exception ex) { throw new McpConfigException($"Cannot read mcp.json at '{path}': {ex.Message}", ex); }

        return Parse(json);
    }

    /// <summary>
    /// Parses a pasted "Add server" snippet, accepting the THREE common shapes hosts use:
    /// <list type="number">
    ///   <item>a full config: <c>{"mcpServers": {"name": {...}}}</c></item>
    ///   <item>a bare server map: <c>{"name": {...}}</c> (the inner object of mcpServers)</item>
    ///   <item>a single server entry that names itself: <c>{"command":"npx", ...}</c> — requires a
    ///         <paramref name="fallbackName"/> since a lone entry carries no name.</item>
    /// </list>
    /// Normalises all three to an <see cref="McpConfig"/> and validates via <see cref="Parse"/>.
    /// Throws <see cref="McpConfigException"/> on parse/validation errors.
    /// </summary>
    public static McpConfig ParseAddSnippet(string json, string? fallbackName = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new McpConfigException("Paste a server config (JSON) first.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex) { throw new McpConfigException($"That isn't valid JSON: {ex.Message}", ex); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new McpConfigException("The snippet must be a JSON object.");

            // Shape 1: a full config (has "mcpServers").
            if (root.TryGetProperty("mcpServers", out _))
                return Parse(json);

            // Shape 3: a single entry that names itself (has "command" or "url").
            if (root.TryGetProperty("command", out _) || root.TryGetProperty("url", out _))
            {
                string name = string.IsNullOrWhiteSpace(fallbackName) ? "server" : fallbackName.Trim();
                ValidateName(name);
                var entry = ParseEntry(name, root);
                return new McpConfig(new[] { entry });
            }

            // Shape 2: a bare server map (each property is a server name → config object).
            var entries = new List<McpServerEntry>();
            foreach (var prop in root.EnumerateObject())
            {
                ValidateName(prop.Name);
                entries.Add(ParseEntry(prop.Name, prop.Value));
            }
            if (entries.Count == 0)
                throw new McpConfigException("No server found in the snippet. Expected {\"mcpServers\":{...}} or a single {\"command\":...} entry.");
            return new McpConfig(entries);
        }
    }

    /// <summary>Parses mcp.json from a JSON string. Throws <see cref="McpConfigException"/> on errors.</summary>
    public static McpConfig Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new McpConfigException("mcp.json is empty.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex) { throw new McpConfigException($"mcp.json is not valid JSON: {ex.Message}", ex); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new McpConfigException("mcp.json root must be a JSON object.");

            if (!root.TryGetProperty("mcpServers", out var serversEl) || serversEl.ValueKind == JsonValueKind.Null)
                return new McpConfig(Array.Empty<McpServerEntry>());

            if (serversEl.ValueKind != JsonValueKind.Object)
                throw new McpConfigException("\"mcpServers\" must be a JSON object mapping server names to config objects.");

            var entries = new List<McpServerEntry>();
            foreach (var prop in serversEl.EnumerateObject())
            {
                string name = prop.Name;
                ValidateName(name);
                var entry = ParseEntry(name, prop.Value);
                entries.Add(entry);
            }
            return new McpConfig(entries);
        }
    }

    /// <summary>Serialises the current config back to a mcp.json JSON string (round-trip safe).</summary>
    public string ToJson()
    {
        // Build the canonical on-disk representation manually to preserve the de-facto schema order.
        using var ms = new System.IO.MemoryStream();
        using var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true });

        writer.WriteStartObject();
        writer.WriteStartObject("mcpServers");
        foreach (var s in Servers)
        {
            writer.WriteStartObject(s.Name);

            writer.WriteString("type", ServerTypeString(s.ServerType));
            if (s.Command is not null)
                writer.WriteString("command", s.Command);
            if (s.Args.Count > 0)
            {
                writer.WriteStartArray("args");
                foreach (var a in s.Args) writer.WriteStringValue(a);
                writer.WriteEndArray();
            }
            if (s.Env.Count > 0)
            {
                writer.WriteStartObject("env");
                foreach (var kv in s.Env) writer.WriteString(kv.Key, kv.Value);
                writer.WriteEndObject();
            }
            if (s.Url is not null)
                writer.WriteString("url", s.Url.AbsoluteUri);
            if (s.Headers.Count > 0)
            {
                writer.WriteStartObject("headers");
                foreach (var kv in s.Headers) writer.WriteString(kv.Key, kv.Value);
                writer.WriteEndObject();
            }
            if (!s.Enabled)
                writer.WriteBoolean("enabled", false);
            if (s.AuthKind != McpServerAuthKind.None)
            {
                writer.WriteStartObject("axonAuth");
                writer.WriteString("kind", s.AuthKind == McpServerAuthKind.OAuth ? "oauth" : "oauthClientId");
                if (!string.IsNullOrWhiteSpace(s.OAuthClientId))
                    writer.WriteString("clientId", s.OAuthClientId);
                if (!string.IsNullOrWhiteSpace(s.OAuthClientSecret))
                    writer.WriteString("clientSecret", s.OAuthClientSecret);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();

        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Saves to <paramref name="path"/> (defaults to <see cref="DefaultPath"/>).</summary>
    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ToJson());
    }

    // ── Parsing helpers ───────────────────────────────────────────────────────

    private static McpServerEntry ParseEntry(string name, JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new McpConfigException($"Server \"{name}\": entry must be a JSON object.");

        string? typeStr = OptString(el, "type");
        string? command = OptString(el, "command");
        string? urlStr = OptString(el, "url");
        var args = ParseStringArray(el, "args", name);
        var env = ParseStringDict(el, "env", name);
        var headers = ParseStringDict(el, "headers", name);
        bool enabled = OptBool(el, "enabled") ?? true;

        // Infer type when omitted: command→stdio, url→http. Explicit beats inferred.
        McpServerType serverType;
        if (typeStr is not null)
        {
            serverType = typeStr.ToLowerInvariant() switch
            {
                "stdio" => McpServerType.Stdio,
                "http"  => McpServerType.Http,
                "sse"   => McpServerType.Sse,
                _ => throw new McpConfigException(
                    $"Server \"{name}\": unknown type \"{typeStr}\". Must be \"stdio\", \"http\", or \"sse\"."),
            };
        }
        else if (command is not null)
        {
            serverType = McpServerType.Stdio;
        }
        else if (urlStr is not null)
        {
            serverType = McpServerType.Http;
        }
        else
        {
            throw new McpConfigException(
                $"Server \"{name}\": cannot infer type — provide \"command\" (for stdio) or \"url\" (for http/sse).");
        }

        // Type-specific validation
        Uri? url = null;
        if (serverType == McpServerType.Stdio)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new McpConfigException($"Server \"{name}\" (stdio): \"command\" is required and must be a non-empty string.");
        }
        else // Http or Sse
        {
            if (string.IsNullOrWhiteSpace(urlStr))
                throw new McpConfigException($"Server \"{name}\" ({typeStr ?? "http"}): \"url\" is required and must be a non-empty string.");

            if (!Uri.TryCreate(urlStr, UriKind.Absolute, out url)
                || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                throw new McpConfigException(
                    $"Server \"{name}\": \"url\" must be an absolute http or https URI, got \"{urlStr}\".");
        }

        // Optional Axon-specific OAuth block: { "axonAuth": { "kind": "oauth"|"oauthClientId", "clientId": "...", "clientSecret": "..." } }
        var (authKind, clientId, clientSecret) = ParseAuthBlock(el, name);

        return new McpServerEntry(
            Name: name,
            ServerType: serverType,
            Command: string.IsNullOrWhiteSpace(command) ? null : command,
            Args: args,
            Env: env,
            Url: url,
            Headers: headers,
            Enabled: enabled,
            AuthKind: authKind,
            OAuthClientId: clientId,
            OAuthClientSecret: clientSecret);
    }

    private static (McpServerAuthKind kind, string? clientId, string? clientSecret) ParseAuthBlock(JsonElement el, string serverName)
    {
        if (!el.TryGetProperty("axonAuth", out var auth) || auth.ValueKind != JsonValueKind.Object)
            return (McpServerAuthKind.None, null, null);

        string? kindStr = OptString(auth, "kind");
        var kind = kindStr?.ToLowerInvariant() switch
        {
            null or "" or "none" => McpServerAuthKind.None,
            "oauth" => McpServerAuthKind.OAuth,
            "oauthclientid" or "oauth_client_id" => McpServerAuthKind.OAuthClientId,
            _ => throw new McpConfigException(
                $"Server \"{serverName}\": axonAuth.kind \"{kindStr}\" is invalid. Use \"oauth\", \"oauthClientId\", or \"none\"."),
        };
        return (kind, OptString(auth, "clientId"), OptString(auth, "clientSecret"));
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new McpConfigException("mcpServers contains an entry with an empty name. Server names must be non-empty.");

        // Names become part of tool identifiers; restrict to safe chars.
        foreach (char c in name)
        {
            if (!char.IsLetterOrDigit(c) && c != '-' && c != '_' && c != '.')
                throw new McpConfigException(
                    $"Server name \"{name}\" contains invalid character '{c}'. " +
                    "Names may only contain letters, digits, hyphens, underscores, and dots.");
        }

        if (name.Length > 64)
            throw new McpConfigException(
                $"Server name \"{name}\" is {name.Length} characters; maximum is 64.");
    }

    private static string? OptString(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? OptBool(JsonElement el, string key)
    {
        if (!el.TryGetProperty(key, out var v)) return null;
        return v.ValueKind == JsonValueKind.True ? true
             : v.ValueKind == JsonValueKind.False ? false
             : null;
    }

    private static IReadOnlyList<string> ParseStringArray(JsonElement el, string key, string serverName)
    {
        if (!el.TryGetProperty(key, out var v)) return Array.Empty<string>();
        if (v.ValueKind == JsonValueKind.Null) return Array.Empty<string>();
        if (v.ValueKind != JsonValueKind.Array)
            throw new McpConfigException($"Server \"{serverName}\": \"{key}\" must be an array of strings.");

        var result = new List<string>();
        int i = 0;
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new McpConfigException($"Server \"{serverName}\": \"{key}\"[{i}] must be a string.");
            result.Add(item.GetString()!);
            i++;
        }
        return result;
    }

    private static IReadOnlyDictionary<string, string> ParseStringDict(JsonElement el, string key, string serverName)
    {
        if (!el.TryGetProperty(key, out var v)) return new Dictionary<string, string>();
        if (v.ValueKind == JsonValueKind.Null) return new Dictionary<string, string>();
        if (v.ValueKind != JsonValueKind.Object)
            throw new McpConfigException($"Server \"{serverName}\": \"{key}\" must be a JSON object mapping strings to strings.");

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in v.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String)
                throw new McpConfigException(
                    $"Server \"{serverName}\": \"{key}.{prop.Name}\" must be a string value.");
            result[prop.Name] = prop.Value.GetString()!;
        }
        return result;
    }

    private static string ServerTypeString(McpServerType t) => t switch
    {
        McpServerType.Stdio => "stdio",
        McpServerType.Http  => "http",
        McpServerType.Sse   => "sse",
        _ => "stdio",
    };
}

/// <summary>Thrown when mcp.json cannot be parsed or fails validation.</summary>
public sealed class McpConfigException : Exception
{
    public McpConfigException(string message) : base(message) { }
    public McpConfigException(string message, Exception inner) : base(message, inner) { }
}
