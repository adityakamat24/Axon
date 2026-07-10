using System.Text.Json;
using Axon.Core;

namespace Axon.Safety;

/// <summary>
/// USD-per-million-token pricing for one model, across the four token classes Anthropic bills
/// separately: fresh input, output, prompt-cache reads, and prompt-cache writes.
/// </summary>
public readonly record struct ModelPrice(
    decimal InputPerMTok,
    decimal OutputPerMTok,
    decimal CacheReadPerMTok,
    decimal CacheWritePerMTok);

/// <summary>
/// Per-model USD/MTok pricing used to turn a raw <see cref="LlmUsage"/> into an actual dollar figure for
/// the spend ledger (W4 — real cost accounting). Hardcoded defaults cover the models Axon actually calls
/// today per <c>AppSettings.RouterModel</c>/<c>ReasoningModel</c>/<c>EscalationModel</c> (both currently
/// <c>claude-haiku-4-5</c> and <c>claude-sonnet-4-6</c>), plus a conservative <see cref="UnknownModelFallback"/>
/// for any model id this table hasn't been updated for yet, and an optional settings-JSON override map
/// layered on top (see <c>AppSettings.SpendPriceOverridesJson</c> — W4 merge_notes) so pricing can be
/// corrected without a rebuild.
///
/// <para><b>UPDATE THIS TABLE ON EVERY MODEL SWAP.</b> Rates below are the flat, list per-MTok USD prices
/// (as documented at the time this table was written); cache-read/cache-write are derived from the
/// standard prompt-caching economics — cache reads run ~0.1x the input rate, and cache writes (the
/// default 5-minute-TTL breakpoint <see cref="Axon.Core.SystemBlock"/> always uses) run ~1.25x the input
/// rate. If a future model publishes a DIFFERENT cache multiplier, hardcode its exact rates here instead
/// of relying on the derived multiplier.</para>
/// </summary>
public static class ModelPriceTable
{
    /// <summary>Cache reads run at ~0.1x the base input rate (Anthropic prompt-caching economics).</summary>
    private const decimal CacheReadMultiplier = 0.1m;

    /// <summary>Cache writes at the default 5-minute TTL run at ~1.25x the base input rate.</summary>
    private const decimal CacheWriteMultiplier = 1.25m;

    private static ModelPrice FromInputOutput(decimal inputPerMTok, decimal outputPerMTok) => new(
        InputPerMTok: inputPerMTok,
        OutputPerMTok: outputPerMTok,
        CacheReadPerMTok: inputPerMTok * CacheReadMultiplier,
        CacheWritePerMTok: inputPerMTok * CacheWriteMultiplier);

    /// <summary>
    /// Hardcoded defaults for the models Axon actually calls (AppSettings.cs RouterModel/ReasoningModel/
    /// EscalationModel defaults). UPDATE HERE first whenever the app's default router/reasoning model changes.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, ModelPrice> Defaults =
        new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase)
        {
            // RouterModel default — every turn's cheap first hop.
            ["claude-haiku-4-5"] = FromInputOutput(1.00m, 5.00m),
            // ReasoningModel / EscalationModel default — hard-turn escalation + skill synthesis.
            ["claude-sonnet-4-6"] = FromInputOutput(3.00m, 15.00m),
        };

    /// <summary>
    /// Conservative fallback for any model id NOT in <see cref="Defaults"/> (a future model swap this
    /// table hasn't been updated for, a typo, or a test double). Priced at a deliberately EXPENSIVE tier
    /// so an unrecognized model can never under-count spend against the daily cap — the spend cap fails
    /// closed on unknown pricing the same way <see cref="SpendLimiter"/> fails closed on a tampered ledger.
    /// </summary>
    public static readonly ModelPrice UnknownModelFallback = FromInputOutput(15.00m, 75.00m);

    /// <summary>
    /// Resolves the effective price for <paramref name="modelId"/>: an <paramref name="overrides"/> entry
    /// wins over <see cref="Defaults"/>, which wins over <see cref="UnknownModelFallback"/>. Null/blank
    /// <paramref name="modelId"/> also resolves to the fallback (never throws — pricing must never abort
    /// a turn).
    /// </summary>
    public static ModelPrice Resolve(string? modelId, IReadOnlyDictionary<string, ModelPrice>? overrides = null)
    {
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            if (overrides is not null && overrides.TryGetValue(modelId, out var overridden))
                return overridden;
            if (Defaults.TryGetValue(modelId, out var known))
                return known;
        }
        return UnknownModelFallback;
    }

    /// <summary>
    /// Converts a raw <see cref="LlmUsage"/> into a USD figure at <paramref name="price"/>, covering all
    /// four token classes. Rounded to 8 decimal places (fractions of a cent) so accumulated ledger rows
    /// don't carry non-terminating decimal expansions from an override price.
    /// </summary>
    public static decimal ComputeUsd(LlmUsage usage, ModelPrice price)
    {
        // Clamp every token count to >= 0 before pricing. A malformed/corrupted usage (e.g. from a
        // user-configured self-hosted proxy) must never yield a NEGATIVE cost that would silently ERODE the
        // sealed day-total — metering fails toward zero cost, never toward subtracting from recorded spend.
        long inTok = Math.Max(0, usage.InputTokens);
        long outTok = Math.Max(0, usage.OutputTokens);
        long cacheRead = Math.Max(0, usage.CacheReadInputTokens);
        long cacheWrite = Math.Max(0, usage.CacheCreationInputTokens);
        decimal cost =
            inTok * price.InputPerMTok / 1_000_000m +
            outTok * price.OutputPerMTok / 1_000_000m +
            cacheRead * price.CacheReadPerMTok / 1_000_000m +
            cacheWrite * price.CacheWritePerMTok / 1_000_000m;
        return decimal.Round(cost, 8, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Parses an optional settings-JSON override map into a lookup of <see cref="ModelPrice"/> by model id.
    /// Expected shape: <c>{"model-id": {"input":X,"output":Y,"cacheRead":Z,"cacheWrite":W}}</c> (USD per
    /// million tokens; any of the four fields may be omitted and defaults to 0). Null/blank/malformed JSON
    /// returns an empty map rather than throwing — a broken override string must never crash metering,
    /// it just falls back to <see cref="Defaults"/>/<see cref="UnknownModelFallback"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, ModelPrice> ParseOverridesJson(string? json)
    {
        var result = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
            return result;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;
                decimal input = ReadDecimal(prop.Value, "input");
                decimal output = ReadDecimal(prop.Value, "output");
                decimal cacheRead = ReadDecimal(prop.Value, "cacheRead");
                decimal cacheWrite = ReadDecimal(prop.Value, "cacheWrite");
                result[prop.Name] = new ModelPrice(input, output, cacheRead, cacheWrite);
            }
        }
        catch (JsonException)
        {
            // Malformed override JSON: fail open to "no overrides" rather than throwing mid-turn.
            return new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }

    private static decimal ReadDecimal(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var v) && v.TryGetDecimal(out decimal d) ? d : 0m;
}
