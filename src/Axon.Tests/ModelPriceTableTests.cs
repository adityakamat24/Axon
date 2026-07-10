using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ModelPriceTable"/> (W4 real cost accounting): price resolution (default vs override
/// vs unknown-model fallback), USD math across all four token classes, and settings-JSON override parsing.
/// </summary>
public sealed class ModelPriceTableTests
{
    [Fact]
    public void Resolve_KnownModel_ReturnsHardcodedDefault()
    {
        ModelPrice price = ModelPriceTable.Resolve("claude-haiku-4-5");
        Assert.Equal(ModelPriceTable.Defaults["claude-haiku-4-5"], price);
    }

    [Fact]
    public void Resolve_IsCaseInsensitive()
    {
        ModelPrice price = ModelPriceTable.Resolve("CLAUDE-HAIKU-4-5");
        Assert.Equal(ModelPriceTable.Defaults["claude-haiku-4-5"], price);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("some-future-model-nobody-updated-this-table-for")]
    public void Resolve_UnknownOrBlankModel_ReturnsConservativeFallback(string? modelId)
    {
        ModelPrice price = ModelPriceTable.Resolve(modelId);
        Assert.Equal(ModelPriceTable.UnknownModelFallback, price);
    }

    [Fact]
    public void Resolve_UnknownModelFallback_IsAtLeastAsExpensiveAsEveryKnownModel()
    {
        // The whole point of the fallback is to never UNDER-count spend for a model this table hasn't
        // been updated for — it must price at or above every known model on both input and output.
        foreach (var (modelId, price) in ModelPriceTable.Defaults)
        {
            Assert.True(ModelPriceTable.UnknownModelFallback.InputPerMTok >= price.InputPerMTok,
                $"fallback input rate must be >= {modelId}'s");
            Assert.True(ModelPriceTable.UnknownModelFallback.OutputPerMTok >= price.OutputPerMTok,
                $"fallback output rate must be >= {modelId}'s");
        }
    }

    [Fact]
    public void Resolve_Override_WinsOverHardcodedDefault()
    {
        var overrides = new Dictionary<string, ModelPrice>
        {
            ["claude-haiku-4-5"] = new ModelPrice(9.99m, 9.99m, 9.99m, 9.99m),
        };

        ModelPrice price = ModelPriceTable.Resolve("claude-haiku-4-5", overrides);

        Assert.Equal(9.99m, price.InputPerMTok);
        Assert.NotEqual(ModelPriceTable.Defaults["claude-haiku-4-5"].InputPerMTok, price.InputPerMTok);
    }

    [Fact]
    public void Resolve_OverrideForUnknownModel_StillWinsOverFallback()
    {
        var overrides = new Dictionary<string, ModelPrice>
        {
            ["some-brand-new-model"] = new ModelPrice(1m, 2m, 3m, 4m),
        };

        ModelPrice price = ModelPriceTable.Resolve("some-brand-new-model", overrides);

        Assert.Equal(new ModelPrice(1m, 2m, 3m, 4m), price);
    }

    [Fact]
    public void ComputeUsd_AllFourTokenClasses_SumCorrectly()
    {
        // 1,000,000 tokens of each class at $1/$2/$3/$4 per MTok => $1 + $2 + $3 + $4 = $10 exactly.
        var usage = new LlmUsage(InputTokens: 1_000_000, OutputTokens: 1_000_000,
            CacheReadInputTokens: 1_000_000, CacheCreationInputTokens: 1_000_000);
        var price = new ModelPrice(InputPerMTok: 1m, OutputPerMTok: 2m, CacheReadPerMTok: 3m, CacheWritePerMTok: 4m);

        decimal usd = ModelPriceTable.ComputeUsd(usage, price);

        Assert.Equal(10.00000000m, usd);
    }

    [Fact]
    public void ComputeUsd_ZeroUsage_IsZero()
    {
        var usage = new LlmUsage(0, 0, 0, 0);
        var price = ModelPriceTable.Defaults["claude-sonnet-4-6"];

        Assert.Equal(0m, ModelPriceTable.ComputeUsd(usage, price));
    }

    [Fact]
    public void ComputeUsd_OnlyOutputTokens_PricesOutputRateOnly()
    {
        var usage = new LlmUsage(InputTokens: 0, OutputTokens: 500_000, CacheReadInputTokens: 0, CacheCreationInputTokens: 0);
        var price = ModelPriceTable.Defaults["claude-haiku-4-5"]; // $5.00/MTok output

        decimal usd = ModelPriceTable.ComputeUsd(usage, price);

        Assert.Equal(2.50m, usd);
    }

    [Fact]
    public void ComputeUsd_RoundsToEightDecimalPlaces()
    {
        // 1 token at $1/MTok = $0.000001 exactly — well within 8 decimal places, so this also proves no
        // premature truncation to (e.g.) 2 or 4 decimals is happening for small per-call costs.
        var usage = new LlmUsage(InputTokens: 1, OutputTokens: 0, CacheReadInputTokens: 0, CacheCreationInputTokens: 0);
        var price = new ModelPrice(1m, 0m, 0m, 0m);

        decimal usd = ModelPriceTable.ComputeUsd(usage, price);

        Assert.Equal(0.00000100m, usd);
    }

    [Fact]
    public void CacheRead_And_CacheWrite_AreDerivedFromInputRate()
    {
        // Standard prompt-caching economics: cache read ~0.1x input, cache write (5m TTL) ~1.25x input.
        var haiku = ModelPriceTable.Defaults["claude-haiku-4-5"];
        Assert.Equal(haiku.InputPerMTok * 0.1m, haiku.CacheReadPerMTok);
        Assert.Equal(haiku.InputPerMTok * 1.25m, haiku.CacheWritePerMTok);
    }

    // ── ParseOverridesJson ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")] // valid JSON, but not an object
    public void ParseOverridesJson_MalformedOrNonObject_ReturnsEmptyMap(string? json)
    {
        var result = ModelPriceTable.ParseOverridesJson(json);
        Assert.Empty(result);
    }

    [Fact]
    public void ParseOverridesJson_FullEntry_ParsesAllFourFields()
    {
        const string json = """{"claude-opus-4-6":{"input":5,"output":25,"cacheRead":0.5,"cacheWrite":6.25}}""";

        var result = ModelPriceTable.ParseOverridesJson(json);

        Assert.True(result.ContainsKey("claude-opus-4-6"));
        var price = result["claude-opus-4-6"];
        Assert.Equal(5m, price.InputPerMTok);
        Assert.Equal(25m, price.OutputPerMTok);
        Assert.Equal(0.5m, price.CacheReadPerMTok);
        Assert.Equal(6.25m, price.CacheWritePerMTok);
    }

    [Fact]
    public void ParseOverridesJson_PartialEntry_MissingFieldsDefaultToZero()
    {
        const string json = """{"my-model":{"input":2}}""";

        var result = ModelPriceTable.ParseOverridesJson(json);

        var price = result["my-model"];
        Assert.Equal(2m, price.InputPerMTok);
        Assert.Equal(0m, price.OutputPerMTok);
        Assert.Equal(0m, price.CacheReadPerMTok);
        Assert.Equal(0m, price.CacheWritePerMTok);
    }

    [Fact]
    public void ParseOverridesJson_MultipleModels_AllParsed()
    {
        const string json = """
            {
              "model-a": {"input": 1, "output": 2},
              "model-b": {"input": 3, "output": 4}
            }
            """;

        var result = ModelPriceTable.ParseOverridesJson(json);

        Assert.Equal(2, result.Count);
        Assert.Equal(1m, result["model-a"].InputPerMTok);
        Assert.Equal(3m, result["model-b"].InputPerMTok);
    }
}
