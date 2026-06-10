using System.Text.Json;

namespace Axon;

/// <summary>
/// PURE helper that classifies a raw web-message string coming from a board's JS shell.
/// Used by both <see cref="CanvasWindow"/> and <see cref="WidgetWindow"/> so the routing
/// logic is not duplicated and can be unit-tested headless.
///
/// <para>Classification rules:</para>
/// <list type="bullet">
///   <item><b>Protocol</b> — parses as a JSON object AND has a "type" property AND does NOT
///   have a "route" property.  These are shell lifecycle frames ({type:"ready"}, {type:"data"},
///   etc.) that the host must handle explicitly and NEVER route as user input.</item>
///   <item><b>Action</b> — parses as a JSON object that has BOTH "type"=="action" and a
///   "route" property (i.e. <see cref="BoardActionRouter.Parse"/> will succeed).  These are
///   the structured board actions (tool | message | context | open).</item>
///   <item><b>Ask</b> — everything else (plain text chip taps, non-JSON strings).
///   Gated by <see cref="CanvasGate.ShouldAccept"/> before forwarding as a user turn.</item>
/// </list>
///
/// <para>Security invariant: a message that parses as a JSON object with "type" but no
/// "route" is ALWAYS a protocol frame and is dropped from the user-input path, regardless
/// of whether the type value is recognised. This prevents the {type:"ready"} boot frame
/// from becoming a fake user turn (§12 guard).</para>
/// </summary>
internal static class BoardProtocol
{
    // ── Classification ────────────────────────────────────────────────────────────

    /// <summary>Classification of a raw web-message string.</summary>
    internal enum Kind
    {
        /// <summary>A shell lifecycle frame: JSON object with "type" but no "route".</summary>
        Protocol,
        /// <summary>A structured board action: JSON object with "type"=="action" and "route".</summary>
        Action,
        /// <summary>A plain-text chip tap or other non-structured string.</summary>
        Ask
    }

    /// <summary>
    /// Classifies <paramref name="raw"/> into <see cref="Kind"/> and (when
    /// <see cref="Kind.Protocol"/>) returns the "type" string value.
    /// </summary>
    /// <param name="raw">The raw web-message string (never null — callers gate on null/whitespace first).</param>
    /// <param name="protocolType">
    /// When the result is <see cref="Kind.Protocol"/>, the value of the "type" property
    /// (lower-cased for the caller's convenience). Null for other kinds.
    /// </param>
    /// <returns>The <see cref="Kind"/> of the message.</returns>
    internal static Kind Classify(string raw, out string? protocolType)
    {
        protocolType = null;

        // Fast exit: if it doesn't start with '{' it cannot be a JSON object → plain text ask.
        if (raw.Length == 0 || raw[0] != '{')
            return Kind.Ask;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch { return Kind.Ask; }
        using JsonDocument owned = doc; // pooled buffers — must be returned on every exit path

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return Kind.Ask;

        // Must have a "type" property to be a protocol or action frame.
        if (!root.TryGetProperty("type", out var typeEl) ||
            typeEl.ValueKind != JsonValueKind.String)
            return Kind.Ask;

        string typeValue = typeEl.GetString() ?? "";

        // Has "route" → treat as action frame (BoardActionRouter.Parse will validate fully).
        if (root.TryGetProperty("route", out _))
            return Kind.Action;

        // JSON object with "type" but no "route" → protocol frame.
        protocolType = typeValue.ToLowerInvariant();
        return Kind.Protocol;
    }
}
