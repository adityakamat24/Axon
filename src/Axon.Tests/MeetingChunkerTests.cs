using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pure math for workstream F2's audio chunker (<see cref="MeetingChunker"/>): the byte↔ms conversions, the
/// chunk-boundary predicate, the 200 ms decode floor, and the buffer cap. All offline, no audio.
/// </summary>
public sealed class MeetingChunkerTests
{
    [Fact]
    public void BytesPerSecond_Is_16kHz_Mono_Pcm16()
        => Assert.Equal(32_000, MeetingChunker.BytesPerSecond);

    [Theory]
    [InlineData(1, 32_000)]
    [InlineData(20, 640_000)]
    [InlineData(0, 32_000)]   // clamped to at least 1 second
    public void ChunkBytes_Scales_With_Seconds(int seconds, int expected)
        => Assert.Equal(expected, MeetingChunker.ChunkBytes(seconds));

    [Theory]
    [InlineData(32_000, 1_000)]
    [InlineData(16_000, 500)]
    [InlineData(6_400, 200)]
    public void BytesToMs_Is_Correct(int bytes, long expectedMs)
        => Assert.Equal(expectedMs, MeetingChunker.BytesToMs(bytes));

    [Theory]
    [InlineData(639_999, 640_000, false)]
    [InlineData(640_000, 640_000, true)]
    [InlineData(640_001, 640_000, true)]
    public void IsChunkReady_At_Boundary(int buffered, int chunkBytes, bool expected)
        => Assert.Equal(expected, MeetingChunker.IsChunkReady(buffered, chunkBytes));

    [Theory]
    [InlineData(0, false)]
    [InlineData(6_399, false)]   // just under 200 ms
    [InlineData(6_400, true)]    // exactly 200 ms
    [InlineData(32_000, true)]
    public void HasDecodableAudio_Respects_200ms_Floor(int buffered, bool expected)
        => Assert.Equal(expected, MeetingChunker.HasDecodableAudio(buffered));

    [Fact]
    public void MinDecodeBytes_Is_200ms()
        => Assert.Equal(6_400, MeetingChunker.MinDecodeBytes);

    [Fact]
    public void MaxBufferBytes_Below_Recognizer_30s_Cap()
    {
        // The per-source buffer must stay under the recognizer's own 30 s internal cap.
        Assert.True(MeetingChunker.MaxBufferBytes < 30 * MeetingChunker.BytesPerSecond);
        Assert.Equal(28 * 32_000, MeetingChunker.MaxBufferBytes);
    }
}
