using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the PURE Empathic Voice classifier (<see cref="ProsodyMeter"/>): the conservative bucket matrix
/// (None is the default — wrong emotion reads are worse than none), the guidance lines, the clamped TTS
/// nudges, and the words-per-minute computation guards.
/// </summary>
public sealed class ProsodyMeterTests
{
    // A learned personal baseline for the energy tests (the user's "normal" mean).
    private const double Baseline = 0.30;

    [Fact]
    public void Classify_DefaultsToNone_ForOrdinarySpeech()
    {
        // Typical turn at the user's own normal energy, ~140 wpm.
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(0.60f, 0.30f, 140, Baseline));
        // No timing available (short utterance) + normal energy → None.
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(0.60f, 0.30f, 0, Baseline));
        // Zero everything (no speech captured) → None, never a hallucinated read.
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(0f, 0f, 0, Baseline));
    }

    [Fact]
    public void Classify_EnergyHints_RequireALearnedBaseline()
    {
        // HOT MIC, no baseline yet: mean 0.46 absolute would have read "Intense" on a fixed scale —
        // without calibration the meter must stay rate-only (the real-log regression that forced this design).
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(1.00f, 0.46f, 121, baselineMean: 0));
        // Same turn judged against a learned hot-mic baseline of 0.45 → that IS their normal → None.
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(1.00f, 0.46f, 121, baselineMean: 0.45));
        // But 1.6× their normal → Intense.
        Assert.Equal(EmotionHint.Intense, ProsodyMeter.Classify(1.00f, 0.72f, 121, baselineMean: 0.45));
    }

    [Fact]
    public void Classify_Rushed_OnHighRate_WorksWithoutBaseline()
    {
        Assert.Equal(EmotionHint.Rushed, ProsodyMeter.Classify(0.30f, 0.12f, 210, 0));
        Assert.Equal(EmotionHint.Rushed, ProsodyMeter.Classify(0.30f, 0.12f, ProsodyMeter.RushedWpm, Baseline));
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(0.30f, 0.12f, ProsodyMeter.RushedWpm - 1, Baseline));
    }

    [Fact]
    public void Classify_Low_NeedsQuietRelativeToBaseline_AndSlow_Together()
    {
        Assert.Equal(EmotionHint.Low, ProsodyMeter.Classify(0.10f, 0.10f, 80, Baseline)); // 1/3 of normal + slow
        // Quiet but normal-rate → None (just speaking softly for a moment).
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(0.10f, 0.10f, 140, Baseline));
        // Slow but at normal energy → None (deliberate speech, not subdued).
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(0.60f, 0.30f, 80, Baseline));
        // Slow with no baseline learned → None — never guess loudness on an absolute scale.
        Assert.Equal(EmotionHint.None, ProsodyMeter.Classify(0.10f, 0.10f, 80, 0));
    }

    [Fact]
    public void UpdateBaseline_LearnsAsEma_AndIgnoresSilence()
    {
        double b = 0;
        b = ProsodyMeter.UpdateBaseline(b, 0.40f);   // first speech turn seeds it
        Assert.Equal(0.40, b, 2);
        b = ProsodyMeter.UpdateBaseline(b, 0.50f);   // EMA drifts toward new levels
        Assert.Equal(0.42, b, 2);
        Assert.Equal(b, ProsodyMeter.UpdateBaseline(b, 0.01f)); // silence never erodes the baseline
    }

    [Fact]
    public void Guidance_NonNullOnlyForRealHints_AndNudgesAreSmall()
    {
        Assert.Null(ProsodyMeter.Guidance(EmotionHint.None));
        foreach (var hint in new[] { EmotionHint.Rushed, EmotionHint.Intense, EmotionHint.Low })
        {
            Assert.NotNull(ProsodyMeter.Guidance(hint));
            var n = ProsodyMeter.Nudge(hint);
            Assert.InRange(System.Math.Abs(n.SpeedDelta), 0.01, 0.15);     // delivery nudges, not a new voice
            Assert.InRange(System.Math.Abs(n.StyleDelta), 0.01, 0.20);
        }
        Assert.Equal(default, ProsodyMeter.Nudge(EmotionHint.None));
    }

    [Fact]
    public void WordsPerMinute_GuardsShortUtterances()
    {
        Assert.Equal(0, ProsodyMeter.WordsPerMinute(2, 5000));       // too few words
        Assert.Equal(0, ProsodyMeter.WordsPerMinute(10, 500));       // too short a span
        Assert.Equal(150, ProsodyMeter.WordsPerMinute(10, 4000), 0); // 10 words in 4s = 150 wpm
    }
}
