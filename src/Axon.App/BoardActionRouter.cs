using System.Text.Json;

namespace Axon;

/// <summary>
/// PURE routing logic for action messages arriving from a board's JS shell.
/// Shared by CanvasWindow, WidgetWindow and the phone path — extracted so every
/// surface goes through exactly the same allowlist and cap logic.
///
/// <para>Security invariants (extends §12 CanvasGate):</para>
/// <list type="bullet">
///   <item>Only the four known routes are accepted; unknown routes are dropped.</item>
///   <item>route:message text is capped at 500 chars (CanvasGate.MaxAskLength).</item>
///   <item>route:context text is capped at 300 chars and added to the per-board queue.</item>
///   <item>route:open URL must be http(s) only.</item>
///   <item>route:tool delegates to BoardRuntime.RunSourceAsync which itself enforces
///         declared-sources-only + read-only tool constraint + arg caps.</item>
/// </list>
/// </summary>
public static class BoardActionRouter
{
    /// <summary>
    /// Allowed set of route values. Unknown routes are silently dropped — never error into the LLM path.
    /// </summary>
    private static readonly HashSet<string> _allowedRoutes =
        new(StringComparer.OrdinalIgnoreCase) { "tool", "message", "context", "open" };

    private const int MaxContextLen = 300;

    /// <summary>
    /// Parses and validates a raw JSON string from the JS shell (e.g. from WebView2.WebMessageReceived
    /// or a phone board_action frame). Returns null when the message should be silently ignored.
    /// </summary>
    public static BoardAction? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (raw.Length > 4 * 1024) // 4 KB hard cap — spec says JSON must be < 4 KB for phone path
            return null;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch { return null; }

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (!root.TryGetProperty("type", out var typeEl) ||
            typeEl.ValueKind != JsonValueKind.String ||
            !string.Equals(typeEl.GetString(), "action", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!root.TryGetProperty("route", out var routeEl) ||
            routeEl.ValueKind != JsonValueKind.String)
            return null;

        string route = routeEl.GetString() ?? "";
        if (!_allowedRoutes.Contains(route))
            return null;

        string? text = root.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString() : null;
        string? source = root.TryGetProperty("source", out var sEl) && sEl.ValueKind == JsonValueKind.String
            ? sEl.GetString() : null;
        string? url = root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String
            ? uEl.GetString() : null;
        JsonElement? args = root.TryGetProperty("args", out var aEl) && aEl.ValueKind == JsonValueKind.Object
            ? aEl.Clone() : null;
        string? tool = root.TryGetProperty("tool", out var toolEl) && toolEl.ValueKind == JsonValueKind.String
            ? toolEl.GetString() : null;

        return new BoardAction(route, text, source, url, args, root.Clone(), tool);
    }

    /// <summary>
    /// Validates a click-path tool NAME arriving from the shell (untrusted input): lowercase snake_case,
    /// max 64 chars — the shape every registered tool name has. Returns null for anything else.
    /// </summary>
    public static string? SanitizeToolName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string v = raw.Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(v, "^[a-z][a-z0-9_]{0,63}$") ? v : null;
    }

    /// <summary>
    /// Decides whether the ROUTE is acceptable given the origin conditions (mirrors CanvasGate logic
    /// but for structured action messages rather than plain-text ask strings). Returns false when the
    /// action must be dropped (not forwarded).
    /// </summary>
    public static bool ShouldAccept(bool boardIsShown, string? source)
    {
        if (!boardIsShown)
            return false;
        // Same origin-check logic as CanvasGate: our boards come from about:blank / data: / empty.
        if (string.IsNullOrEmpty(source))
            return true;
        return source == "about:blank" ||
               source.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns a sanitised, capped copy of a message-route text (500-char cap matching CanvasGate).
    /// Returns null when the text is empty after trimming.
    /// </summary>
    public static string? SanitizeMessageText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string v = raw.Trim();
        return v.Length > CanvasGate.MaxAskLength ? v[..CanvasGate.MaxAskLength] : v;
    }

    /// <summary>
    /// Returns a sanitised, capped copy of a context-route text (300-char cap).
    /// Returns null when the text is empty after trimming.
    /// </summary>
    public static string? SanitizeContextText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string v = raw.Trim();
        return v.Length > MaxContextLen ? v[..MaxContextLen] : v;
    }

    /// <summary>
    /// Validates and normalises an open-route URL. Returns null when the URL is not http(s).
    /// </summary>
    public static string? SanitizeOpenUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri))
            return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return null;
        return uri.ToString();
    }
}

/// <summary>
/// A parsed, validated action message from a board's JS shell.
/// </summary>
public sealed record BoardAction(
    string Route,
    string? Text,
    string? Source,
    string? Url,
    JsonElement? Args,
    JsonElement RawRoot,
    string? Tool = null);
