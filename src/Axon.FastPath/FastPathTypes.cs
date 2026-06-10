using System.Text.Json;

namespace Axon.FastPath;

// ── Public API types ──────────────────────────────────────────────────────────

/// <summary>
/// Flags supplied by the wiring layer so the router can decline matches whose
/// preconditions cannot be satisfied (falling through to the LLM instead of erroring).
/// </summary>
public sealed class FastPathContext
{
    /// <summary>True when Spotify has been authenticated and a device is likely available.</summary>
    public bool SpotifyConfigured { get; init; }

    /// <summary>Additional flags for future preconditions.</summary>
    public IReadOnlyDictionary<string, bool> Extra { get; init; } = new Dictionary<string, bool>();
}

/// <summary>How the reply should be delivered to the user.</summary>
public enum ReplyStrategy
{
    /// <summary>Use <see cref="FastRouteResult.TemplateReply"/> verbatim (for local intents).</summary>
    Template,

    /// <summary>Speak the tool's result text once it returns.</summary>
    UseToolResult,
}

/// <summary>
/// The result of a successful fast-path route.
/// Tier 0 = regex/template; Tier 1 = embedding classifier.
/// </summary>
public sealed class FastRouteResult
{
    /// <summary>Logical intent name (e.g. "spotify_pause").</summary>
    public required string IntentName { get; init; }

    /// <summary>
    /// Tool name to invoke via the §12 gate, or null for locally-answerable intents
    /// (e.g. time/date which are answered from <see cref="TemplateReply"/>).
    /// </summary>
    public string? ToolName { get; init; }

    /// <summary>JSON arguments to pass to the tool (empty object when no args).</summary>
    public JsonElement ArgsJson { get; init; }

    /// <summary>Whether to use a canned reply or to echo the tool result.</summary>
    public ReplyStrategy ReplyStrategy { get; init; }

    /// <summary>
    /// Voice-friendly spoken reply. Used verbatim when <see cref="ReplyStrategy"/> is
    /// <see cref="ReplyStrategy.Template"/>; used as a fallback / pre-play prefix when
    /// <see cref="ReplyStrategy.UseToolResult"/>.
    /// </summary>
    public string TemplateReply { get; init; } = string.Empty;

    /// <summary>0 = regex/template, 1 = embedding classifier.</summary>
    public int Tier { get; init; }

    /// <summary>Match confidence in [0, 1]. Tier 0 ⇒ 1.0; Tier 1 ⇒ cosine similarity.</summary>
    public float Confidence { get; init; }
}
