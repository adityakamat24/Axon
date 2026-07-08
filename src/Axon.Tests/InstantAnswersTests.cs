using Axon.FastPath;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Exhaustive coverage of <see cref="InstantAnswers"/> — the pure, $0, offline evaluator behind the
/// arithmetic / unit-conversion / time-in-city Tier-0 instant answers. These tests call the evaluator
/// DIRECTLY (bypassing <see cref="UtteranceNormalizer"/>), so symbol-form arithmetic ("23 * 7 + 12") is
/// exercised here even though — per <see cref="IntentCatalog"/>'s remarks — only WORD-form arithmetic is
/// actually reachable through the full FastPath pipeline (normalization strips symbol operators before any
/// Tier-0 regex ever runs). See <see cref="FastPathTests"/> for the catalog-level (word-form) coverage.
/// </summary>
public sealed class InstantAnswersTests
{
    /// <summary>
    /// Asserts <paramref name="number"/> appears in <paramref name="reply"/> as a STANDALONE numeric token
    /// (no adjoining digit/'.' on either side) — a plain <c>Assert.Contains</c> would let a buggy "3600"
    /// falsely satisfy an expected "36". Proven load-bearing: an injected percent-of bug (× instead of
    /// ÷100×) still passed under a bare substring check because 3600 contains "36".
    /// </summary>
    private static void AssertContainsNumber(string reply, string number)
    {
        var m = System.Text.RegularExpressions.Regex.Match(reply,
            @"(?<!\d)" + System.Text.RegularExpressions.Regex.Escape(number) + @"(?!\d)");
        Assert.True(m.Success, $"Expected reply '{reply}' to contain the standalone number '{number}'.");
    }

    // ── Arithmetic: symbol form ────────────────────────────────────────────────────

    [Theory]
    [InlineData("23 * 7 + 12", "173")]
    [InlineData("2 + 3", "5")]
    [InlineData("10 - 4", "6")]
    [InlineData("6 * 7", "42")]
    [InlineData("20 / 4", "5")]
    [InlineData("2 ^ 10", "1024")]
    [InlineData("(2 + 3) * 4", "20")]
    [InlineData("2 * (3 + 4)", "14")]
    [InlineData("-5 + 3", "-2")]
    [InlineData("3 + -5", "-2")]
    [InlineData("--5", "5")]
    [InlineData("10 % 3", "1")]
    [InlineData("3.5 + 2.1", "5.6")]
    [InlineData("1.5 * 2", "3")]
    [InlineData("10 / 4", "2.5")]
    [InlineData("2 + 3 * 4", "14")]      // precedence: * before +
    [InlineData("(2 + 3) * (4 - 1)", "15")]
    [InlineData("2 ^ 3 ^ 2", "512")]     // right-associative: 2^(3^2) = 2^9
    public void TryEvaluateArithmetic_SymbolForm_Computes(string expr, string expectedNumber)
    {
        Assert.True(InstantAnswers.TryEvaluateArithmetic(expr, out string reply));
        AssertContainsNumber(reply, expectedNumber);
    }

    // ── Arithmetic: word form (what FastPath actually reaches) ─────────────────────

    [Theory]
    [InlineData("23 times 7 plus 12", "173")]
    [InlineData("5 plus 3", "8")]
    [InlineData("10 minus 4", "6")]
    [InlineData("6 times 7", "42")]
    [InlineData("20 divided by 4", "5")]
    [InlineData("20 over 4", "5")]
    [InlineData("2 to the power of 10", "1024")]
    [InlineData("2 raised to 10", "1024")]
    [InlineData("10 mod 3", "1")]
    [InlineData("10 modulo 3", "1")]
    [InlineData("3 point 5 plus 2", "5.5")]
    [InlineData("negative 5 plus 3", "-2")]
    public void TryEvaluateArithmetic_WordForm_Computes(string expr, string expectedNumber)
    {
        Assert.True(InstantAnswers.TryEvaluateArithmetic(expr, out string reply));
        AssertContainsNumber(reply, expectedNumber);
    }

    // ── Percent-of ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("15% of 240", "36")]
    [InlineData("15 percent of 240", "36")]
    [InlineData("50 percent of 10", "5")]
    [InlineData("200 percent of 4", "8")]
    public void TryEvaluateArithmetic_PercentOf_Computes(string expr, string expectedNumber)
    {
        Assert.True(InstantAnswers.TryEvaluateArithmetic(expr, out string reply));
        AssertContainsNumber(reply, expectedNumber);
        Assert.Contains("of", reply);
    }

    [Fact]
    public void TryEvaluateArithmetic_PercentOf_EmbeddedInLargerExpression()
    {
        // "50 percent of 10 + 1" → (50/100*10) + 1 = 6
        Assert.True(InstantAnswers.TryEvaluateArithmetic("50 percent of 10 + 1", out string reply));
        AssertContainsNumber(reply, "6");
    }

    // ── Division / modulo by zero: answered, not a parse failure ───────────────────

    [Theory]
    [InlineData("5 / 0")]
    [InlineData("5 divided by 0")]
    [InlineData("5 % 0")]
    public void TryEvaluateArithmetic_DivideOrModByZero_AnswersGracefully(string expr)
    {
        Assert.True(InstantAnswers.TryEvaluateArithmetic(expr, out string reply));
        Assert.Contains("divide by zero", reply, StringComparison.OrdinalIgnoreCase);
    }

    // ── Precision negatives: must NOT match ─────────────────────────────────────────

    [Theory]
    [InlineData("what is love")]
    [InlineData("convert this file")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("5 dollars please")]
    [InlineData("hello world")]
    [InlineData("5 +")]           // dangling operator
    [InlineData("(2 + 3")]        // unbalanced paren
    [InlineData("2 + 3)")]
    [InlineData("2 ** 3")]        // not a recognized operator shape
    public void TryEvaluateArithmetic_NonArithmetic_ReturnsFalse(string? expr)
    {
        Assert.False(InstantAnswers.TryEvaluateArithmetic(expr, out _));
    }

    // ── Unit conversion ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("convert 5 km to miles", "3.11")]
    [InlineData("5km in miles", "3.11")]
    [InlineData("5 km into miles", "3.11")]
    [InlineData("1 mi to km", "1.61")]
    [InlineData("1 kg to lb", "2.2")]
    [InlineData("10 lb to kg", "4.54")]
    [InlineData("1 gb to mb", "1024")]
    [InlineData("1024 kb to mb", "1")]
    [InlineData("100 kmh to mph", "62.14")]
    [InlineData("1 gal to l", "3.79")]
    [InlineData("1 l to ml", "1000")]
    [InlineData("60 min to h", "1")]
    [InlineData("1 day to h", "24")]
    [InlineData("100 cm to m", "1")]
    [InlineData("12 in to cm", "30.48")]
    public void TryConvertUnits_KnownUnits_Computes(string phrase, string expectedNumberPrefix)
    {
        Assert.True(InstantAnswers.TryConvertUnits(phrase, out string reply));
        AssertContainsNumber(reply, expectedNumberPrefix);
    }

    [Theory]
    [InlineData("0 c to f", "32")]
    [InlineData("100 c to f", "212")]
    [InlineData("32 f to c", "0")]
    [InlineData("0 c to k", "273.15")]
    public void TryConvertUnits_Temperature_UsesFormulasNotLinearFactor(string phrase, string expectedNumber)
    {
        Assert.True(InstantAnswers.TryConvertUnits(phrase, out string reply));
        AssertContainsNumber(reply, expectedNumber);
    }

    [Theory]
    [InlineData("5 km to kg")]     // category mismatch
    [InlineData("5 dogs to cats")] // unknown units
    [InlineData("convert this file")]
    [InlineData("what is love")]
    [InlineData("")]
    [InlineData(null)]
    public void TryConvertUnits_Invalid_ReturnsFalse(string? phrase)
    {
        Assert.False(InstantAnswers.TryConvertUnits(phrase, out _));
    }

    // ── Time in city ──────────────────────────────────────────────────────────────

    // A fixed UTC instant: 2026-01-15 12:00:00 UTC (a Thursday).
    private static readonly DateTime FixedUtc = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("tokyo", "9:00 PM")]     // UTC+9
    [InlineData("london", "12:00 PM")]   // UTC+0 (GMT in January)
    [InlineData("new york", "7:00 AM")]  // UTC-5 (EST in January)
    [InlineData("los angeles", "4:00 AM")] // UTC-8 (PST in January)
    [InlineData("mumbai", "5:30 PM")]    // UTC+5:30
    [InlineData("sydney", "11:00 PM")]   // UTC+11 (AEDT in January, southern summer)
    public void TryTimeInCity_KnownCity_ConvertsFromFixedUtc(string city, string expectedTime)
    {
        Assert.True(InstantAnswers.TryTimeInCity(city, FixedUtc, out string reply));
        Assert.Contains(expectedTime, reply);
    }

    [Fact]
    public void TryTimeInCity_IsCaseInsensitiveAndTrimsWhitespace()
    {
        Assert.True(InstantAnswers.TryTimeInCity("  ToKyO  ", FixedUtc, out string a));
        Assert.True(InstantAnswers.TryTimeInCity("tokyo", FixedUtc, out string b));
        Assert.Equal(a, b);
    }

    [Theory]
    [InlineData("atlantis")]
    [InlineData("narnia")]
    [InlineData("")]
    [InlineData(null)]
    public void TryTimeInCity_UnknownCity_ReturnsFalse(string? city)
    {
        Assert.False(InstantAnswers.TryTimeInCity(city, FixedUtc, out _));
    }

    [Fact]
    public void TryTimeInCity_ProductionOverload_UsesRealUtcNow()
    {
        // Just proves the convenience overload runs end-to-end and produces a well-formed reply;
        // exact-value assertions live on the deterministic (fixed-utcNow) overload above.
        Assert.True(InstantAnswers.TryTimeInCity("tokyo", out string reply));
        Assert.Contains("Tokyo", reply);
        Assert.Matches(@"It's \d{1,2}:\d{2} (AM|PM) in Tokyo\.", reply);
    }

    // ── Every city in the curated map resolves without throwing (guards the .NET 8 Windows
    // IANA-id claim documented on InstantAnswers.CityTimeZones) ──
    [Theory]
    [InlineData("new york")] [InlineData("nyc")] [InlineData("boston")] [InlineData("miami")]
    [InlineData("los angeles")] [InlineData("san francisco")] [InlineData("seattle")]
    [InlineData("chicago")] [InlineData("denver")] [InlineData("phoenix")] [InlineData("honolulu")]
    [InlineData("anchorage")] [InlineData("toronto")] [InlineData("vancouver")] [InlineData("mexico city")]
    [InlineData("sao paulo")] [InlineData("buenos aires")] [InlineData("london")] [InlineData("dublin")]
    [InlineData("paris")] [InlineData("berlin")] [InlineData("madrid")] [InlineData("rome")]
    [InlineData("amsterdam")] [InlineData("zurich")] [InlineData("stockholm")] [InlineData("athens")]
    [InlineData("istanbul")] [InlineData("moscow")] [InlineData("cairo")] [InlineData("johannesburg")]
    [InlineData("lagos")] [InlineData("dubai")] [InlineData("mumbai")] [InlineData("delhi")]
    [InlineData("new delhi")] [InlineData("bangalore")] [InlineData("tokyo")] [InlineData("beijing")]
    [InlineData("shanghai")] [InlineData("hong kong")] [InlineData("singapore")] [InlineData("seoul")]
    [InlineData("bangkok")] [InlineData("jakarta")] [InlineData("manila")] [InlineData("kuala lumpur")]
    [InlineData("sydney")] [InlineData("melbourne")] [InlineData("auckland")]
    public void TryTimeInCity_EveryCuratedCity_ResolvesOnDotNet8Windows(string city)
    {
        Assert.True(InstantAnswers.TryTimeInCity(city, FixedUtc, out string reply));
        Assert.StartsWith("It's ", reply);
    }
}
