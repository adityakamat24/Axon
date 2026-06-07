using Axon;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pure-logic coverage for the FREE local TTS backup chain: quota-error classification (drives the
/// ElevenLabs backoff so dead turns stop paying the 6s watchdog), the official model-release URL shape,
/// and the float→PCM16 conversion the NAudio playback consumes. The heavy paths (model download, ONNX
/// inference, audio device) are exercised live, not in unit tests.
/// </summary>
public sealed class LocalTtsFallbackTests
{
    // ── Quota classification: the exact ElevenLabs 401 body must arm the backoff; other failures must not ──

    [Theory]
    [InlineData("""ElevenLabs error 401: {"detail":{"type":"invalid_request","code":"quota_exceeded","message":"This request exceeds your quota of 30580. You have 1 credits remaining, while 5 credits are required for this request.","status":"quota_exceeded"}}""")]
    [InlineData("QUOTA_EXCEEDED")]
    [InlineData("you have exceeded your Quota for this billing period")]
    public void IsTtsQuotaError_True_ForQuotaShapedFailures(string message)
        => Assert.True(CompanionManager.IsTtsQuotaError(message));

    [Theory]
    [InlineData("The operation has timed out.")]
    [InlineData("No such host is known. (api.elevenlabs.io:443)")]
    [InlineData("ElevenLabs error 401: invalid api key")]
    [InlineData("")]
    public void IsTtsQuotaError_False_ForOtherFailures(string message)
        => Assert.False(CompanionManager.IsTtsQuotaError(message));

    // ── Model URL: resolved against the official sherpa-onnx tts-models release, by name ──

    [Fact]
    public void ModelUrlFor_PointsAtTheOfficialSherpaRelease()
        => Assert.Equal(
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-en_US-amy-medium.tar.bz2",
            LocalTtsService.ModelUrlFor("vits-piper-en_US-amy-medium"));

    // ── float → PCM16: correct scaling, clamping, and little-endian layout ──

    [Fact]
    public void FloatToPcm16_ScalesClampsAndPacksLittleEndian()
    {
        byte[] pcm = LocalTtsService.FloatToPcm16(new[] { 0f, 1f, -1f, 0.5f, 2.0f, -2.0f });

        short At(int i) => (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));

        Assert.Equal(12, pcm.Length);            // 2 bytes per sample
        Assert.Equal(0, At(0));                  // silence
        Assert.Equal(32767, At(1));              // full scale
        Assert.Equal(-32767, At(2));             // full negative scale
        Assert.Equal(16384, At(3));              // half scale (rounded)
        Assert.Equal(short.MaxValue, At(4));     // clamped overdrive
        Assert.Equal(short.MinValue, At(5));     // clamped negative overdrive
    }

    [Fact]
    public void FloatToPcm16_EmptyInput_ProducesEmptyOutput()
        => Assert.Empty(LocalTtsService.FloatToPcm16(Array.Empty<float>()));
}
