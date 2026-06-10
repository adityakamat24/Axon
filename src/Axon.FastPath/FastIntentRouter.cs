using System.Text.Json;
using System.Text.RegularExpressions;

namespace Axon.FastPath;

/// <summary>
/// The fast-path decision engine. Maps a voice transcript to a known tool invocation
/// with ZERO LLM calls.
///
/// <para><b>Design invariants:</b>
/// <list type="bullet">
/// <item>PURE: no side effects — only decides. All execution happens later via the §12 gate pipeline.</item>
/// <item>SAFE: only routes to the explicit <see cref="FastPathAllowlist"/>. Destructive, gated, or
///   high-risk tools are never fast-pathed.</item>
/// <item>PRECISE over RECALL: ambiguous or low-confidence matches return null (LLM handles it).
///   A wrong fast-path action is worse than a slow correct one.</item>
/// <item>PRECONDITION AWARE: if a precondition fails (e.g. Spotify not configured), returns null
///   rather than producing a result that would immediately error in the execution layer.</item>
/// </list>
/// </para>
///
/// <para><b>Tiers:</b>
/// <list type="number">
/// <item>Tier 0: regex/template catalog. First match wins. Confidence = 1.0.</item>
/// <item>Tier 1: <see cref="EmbeddingIntentMatcher"/> cosine similarity. Used when Tier 0 has no match
///   AND an <see cref="IUtteranceEmbedder"/> is supplied. Ambiguity/threshold guard → null.</item>
/// </list>
/// If Tier 0 and Tier 1 disagree (both match but different intents), returns null.
/// </para>
/// </summary>
public sealed class FastIntentRouter
{
    private readonly IntentCatalog _catalog;
    private readonly IClock _clock;
    private readonly EmbeddingIntentMatcher? _tier1;

    /// <summary>
    /// Constructs the router with only Tier-0 (regex) matching.
    /// </summary>
    public FastIntentRouter() : this(SystemClock.Instance, null) { }

    /// <summary>
    /// Constructs the router with Tier-0 and optional Tier-1 (embedding) matching.
    /// </summary>
    /// <param name="clock">Clock seam for time/date replies.</param>
    /// <param name="tier1Matcher">Optional Tier-1 embedding matcher (null ⇒ Tier-1 disabled).</param>
    public FastIntentRouter(IClock clock, EmbeddingIntentMatcher? tier1Matcher)
    {
        _clock   = clock   ?? throw new ArgumentNullException(nameof(clock));
        _catalog = new IntentCatalog();
        _tier1   = tier1Matcher;
    }

    /// <summary>
    /// Attempts to route <paramref name="transcript"/> to a known tool invocation.
    /// Returns null when the transcript is unrecognised, ambiguous, or when a
    /// precondition is not met — the LLM should handle those cases.
    /// </summary>
    /// <param name="transcript">Raw voice transcript (any casing, punctuation, spacing).</param>
    /// <param name="ctx">Runtime flags from the wiring layer.</param>
    public FastRouteResult? TryRoute(string transcript, FastPathContext ctx)
    {
        if (string.IsNullOrWhiteSpace(transcript)) return null;

        string normalized = UtteranceNormalizer.Normalize(transcript);
        if (string.IsNullOrWhiteSpace(normalized)) return null;

        // ── Tier 0: regex catalog ─────────────────────────────────────────────
        FastRouteResult? tier0 = TryTier0(normalized, ctx);

        if (_tier1 == null)
            return tier0; // Tier 1 not configured; return Tier-0 result as-is

        // ── Tier 1: embedding matcher ─────────────────────────────────────────
        var tier1Match = _tier1.TryMatch(normalized);

        // If both tiers fire: agree = return Tier-0 (has exact args), disagree = fall through
        if (tier0 != null && tier1Match.HasValue)
        {
            bool agree = string.Equals(tier0.IntentName, tier1Match.Value.IntentName,
                StringComparison.OrdinalIgnoreCase);
            return agree ? tier0 : null; // disagreement → LLM
        }

        // Only Tier 0 fired
        if (tier0 != null) return tier0;

        // Only Tier 1 fired — route to the Tier-1 matched intent via the catalog
        if (tier1Match.HasValue)
            return BuildTier1Result(tier1Match.Value.IntentName, tier1Match.Value.Confidence,
                normalized, ctx);

        return null;
    }

    // ── Tier-0 matching ───────────────────────────────────────────────────────

    private FastRouteResult? TryTier0(string normalized, FastPathContext ctx)
    {
        foreach (var entry in _catalog.Entries)
        {
            Match m = entry.Pattern.Match(normalized);
            if (!m.Success) continue;

            // Allowlist guard (double-check: the catalog should only contain allowed tools)
            if (!FastPathAllowlist.IsAllowed(entry.ToolName))
                continue;

            // Precondition guard
            if (entry.Precondition != null && !entry.Precondition(ctx))
                continue;

            // Build args (null args mean the match failed argument extraction)
            JsonElement? args = entry.BuildArgs(m, _clock, ctx);
            if (args == null) continue;

            string templateReply = entry.TemplateReplyFactory?.Invoke(m, _clock)
                                   ?? string.Empty;

            return new FastRouteResult
            {
                IntentName    = entry.IntentName,
                ToolName      = entry.ToolName,
                ArgsJson      = args.Value,
                ReplyStrategy = entry.ReplyStrategy,
                TemplateReply = templateReply,
                Tier          = 0,
                Confidence    = 1.0f,
            };
        }
        return null;
    }

    // ── Tier-1 result construction ────────────────────────────────────────────

    private FastRouteResult? BuildTier1Result(string intentName, float confidence,
        string normalized, FastPathContext ctx)
    {
        // Find the matching catalog entry to get tool name, args builder, etc.
        IntentEntry? entry = null;
        foreach (var e in _catalog.Entries)
        {
            if (string.Equals(e.IntentName, intentName, StringComparison.OrdinalIgnoreCase))
            {
                entry = e;
                break;
            }
        }
        if (entry == null) return null;

        if (!FastPathAllowlist.IsAllowed(entry.ToolName)) return null;
        if (entry.Precondition != null && !entry.Precondition(ctx)) return null;

        // For Tier-1 we can't extract precise slots from the match (no captures),
        // so args will be an empty object or null. Only emit Tier-1 for zero-arg intents.
        // For intents that require slot extraction (like set_reminder), return null
        // since we can't build complete args without a regex match.
        JsonElement? args;
        try
        {
            // Pass a dummy empty match
            Match dummyMatch = Regex.Match(string.Empty, string.Empty);
            args = entry.BuildArgs(dummyMatch, _clock, ctx);
        }
        catch
        {
            args = null;
        }

        if (args == null) return null;

        string templateReply;
        try
        {
            Match dummyMatch = Regex.Match(string.Empty, string.Empty);
            templateReply = entry.TemplateReplyFactory?.Invoke(dummyMatch, _clock) ?? string.Empty;
        }
        catch
        {
            templateReply = string.Empty;
        }

        return new FastRouteResult
        {
            IntentName    = entry.IntentName,
            ToolName      = entry.ToolName,
            ArgsJson      = args.Value,
            ReplyStrategy = entry.ReplyStrategy,
            TemplateReply = templateReply,
            Tier          = 1,
            Confidence    = confidence,
        };
    }
}
