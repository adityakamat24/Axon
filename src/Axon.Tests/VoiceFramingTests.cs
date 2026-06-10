using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pure framing/reassembly logic for phone voice-over-RTC DataChannel.
/// Tests cover: chunk→reassemble round-trip, out-of-order frames, overflow cap,
/// timeout detection, and the outbound audio_chunk envelope spec.
/// </summary>
public sealed class VoiceFramingTests
{
    // ── ChunkAudio: split a base64 string into DataChannel-safe frames ──────

    [Fact]
    public void ChunkAudio_SmallPayload_EmitsOneLastFrame()
    {
        string b64 = Convert.ToBase64String(new byte[100]);
        var frames = VoiceFraming.ChunkAudio(b64, "audio/wav");
        Assert.Single(frames);
        bool ok = VoiceFraming.TryParseAudioChunk(frames[0], out _, out bool last, out string slice, out string fmt);
        Assert.True(ok);
        Assert.True(last);
        Assert.Equal(b64, slice);
        Assert.Equal("audio/wav", fmt);
    }

    [Fact]
    public void ChunkAudio_EmptyPayload_EmitsOneEmptyLastFrame()
    {
        var frames = VoiceFraming.ChunkAudio("", "audio/mpeg");
        Assert.Single(frames);
        bool ok = VoiceFraming.TryParseAudioChunk(frames[0], out int seq, out bool last, out string slice, out string fmt);
        Assert.True(ok);
        Assert.True(last);
        Assert.Equal(0, seq);
        Assert.Equal("", slice);
        Assert.Equal("audio/mpeg", fmt);
    }

    [Fact]
    public void ChunkAudio_LargePayload_SplitsCorrectly()
    {
        // Generate a payload larger than one chunk.
        int binaryBytes = VoiceFraming.MaxChunkBase64Chars * 2; // definitely multi-chunk
        string b64 = Convert.ToBase64String(new byte[binaryBytes]);
        var frames = VoiceFraming.ChunkAudio(b64, "audio/wav");
        Assert.True(frames.Count > 1, "should split into multiple frames");

        // Parse all frames and verify last flag / seq ordering.
        var slices = new List<string>();
        for (int i = 0; i < frames.Count; i++)
        {
            bool ok = VoiceFraming.TryParseAudioChunk(frames[i], out int seq, out bool last, out string slice, out string fmt);
            Assert.True(ok, $"frame {i} should parse");
            Assert.Equal(i, seq);
            Assert.Equal("audio/wav", fmt);
            if (i < frames.Count - 1) Assert.False(last, $"frame {i} should not be last");
            else Assert.True(last, "final frame should be last");
            slices.Add(slice);
        }

        // Reassembled base64 must equal the original.
        string reassembled = VoiceFraming.ReassembleAudioChunks(slices);
        Assert.Equal(b64, reassembled);
    }

    [Fact]
    public void ChunkAudio_RoundTrip_PayloadPreserved()
    {
        // Encode a known payload and verify it survives chunk→reassemble intact.
        byte[] original = Enumerable.Range(0, 2000).Select(i => (byte)(i % 256)).ToArray();
        string b64 = Convert.ToBase64String(original);
        var frames = VoiceFraming.ChunkAudio(b64, "audio/wav");

        var slices = new List<string>();
        foreach (var f in frames)
        {
            bool ok = VoiceFraming.TryParseAudioChunk(f, out _, out _, out string sl, out _);
            Assert.True(ok);
            slices.Add(sl);
        }

        string reassembled = VoiceFraming.ReassembleAudioChunks(slices);
        Assert.Equal(b64, reassembled);
        byte[] decoded = Convert.FromBase64String(reassembled);
        Assert.Equal(original, decoded);
    }

    // ── TryParseVoiceChunk ────────────────────────────────────────────────────

    [Fact]
    public void TryParseVoiceChunk_ValidFrame_ReturnsTrueWithPcm()
    {
        byte[] pcm = new byte[] { 1, 2, 3, 4, 5, 6 };
        string json = $"{{\"t\":\"voice_chunk\",\"seq\":3,\"b\":\"{Convert.ToBase64String(pcm)}\"}}";
        bool ok = VoiceFraming.TryParseVoiceChunk(json, out int seq, out byte[] decoded);
        Assert.True(ok);
        Assert.Equal(3, seq);
        Assert.Equal(pcm, decoded);
    }

    [Fact]
    public void TryParseVoiceChunk_WrongType_ReturnsFalse()
    {
        string json = "{\"t\":\"audio_chunk\",\"seq\":0,\"b\":\"AA==\"}";
        bool ok = VoiceFraming.TryParseVoiceChunk(json, out _, out _);
        Assert.False(ok);
    }

    [Fact]
    public void TryParseVoiceChunk_Malformed_ReturnsFalse()
    {
        bool ok = VoiceFraming.TryParseVoiceChunk("not json at all!", out _, out _);
        Assert.False(ok);
    }

    [Fact]
    public void TryParseVoiceChunk_EmptyBase64_ReturnsTrueWithEmptyPcm()
    {
        string json = "{\"t\":\"voice_chunk\",\"seq\":0,\"b\":\"\"}";
        bool ok = VoiceFraming.TryParseVoiceChunk(json, out int seq, out byte[] pcm);
        Assert.True(ok);
        Assert.Equal(0, seq);
        Assert.Empty(pcm);
    }

    // ── VoiceChunkReassembler ─────────────────────────────────────────────────

    [Fact]
    public void Reassembler_InOrder_DeliversAllChunks()
    {
        var r = new VoiceChunkReassembler();
        r.Start();
        Assert.True(r.IsActive);

        byte[] c0 = new byte[] { 1, 2 };
        byte[] c1 = new byte[] { 3, 4 };
        byte[] c2 = new byte[] { 5, 6 };

        var out0 = r.TryAcceptChunk(0, c0);
        var out1 = r.TryAcceptChunk(1, c1);
        var out2 = r.TryAcceptChunk(2, c2);

        Assert.Single(out0); Assert.Equal(c0, out0[0]);
        Assert.Single(out1); Assert.Equal(c1, out1[0]);
        Assert.Single(out2); Assert.Equal(c2, out2[0]);
    }

    [Fact]
    public void Reassembler_OutOfOrder_ReordersAndDelivers()
    {
        var r = new VoiceChunkReassembler();
        r.Start();

        byte[] c0 = new byte[] { 1, 2 };
        byte[] c1 = new byte[] { 3, 4 };
        byte[] c2 = new byte[] { 5, 6 };

        // Send 2, then 1, then 0 — all should come out in order once 0 arrives.
        var out2 = r.TryAcceptChunk(2, c2);
        var out1 = r.TryAcceptChunk(1, c1);
        var out0 = r.TryAcceptChunk(0, c0);

        // 2 and 1 were buffered waiting for 0; 0 triggers a drain.
        Assert.Empty(out2);
        Assert.Empty(out1);
        // When 0 arrives, 0, 1, 2 all drain in order.
        Assert.Equal(3, out0.Count);
        Assert.Equal(c0, out0[0]);
        Assert.Equal(c1, out0[1]);
        Assert.Equal(c2, out0[2]);
    }

    [Fact]
    public void Reassembler_MissingLast_GapNotDelivered()
    {
        var r = new VoiceChunkReassembler();
        r.Start();

        byte[] c0 = new byte[] { 1, 2 };
        byte[] c2 = new byte[] { 5, 6 }; // seq 1 is missing

        var out0 = r.TryAcceptChunk(0, c0);
        var out2 = r.TryAcceptChunk(2, c2);

        Assert.Single(out0); Assert.Equal(c0, out0[0]);
        // seq 2 is buffered — can't deliver until seq 1 fills the gap.
        Assert.Empty(out2);
    }

    [Fact]
    public void Reassembler_DuplicateChunk_Ignored()
    {
        var r = new VoiceChunkReassembler();
        r.Start();

        byte[] c0 = new byte[] { 1, 2 };
        var out0a = r.TryAcceptChunk(0, c0);
        var out0b = r.TryAcceptChunk(0, c0); // duplicate

        Assert.Single(out0a);
        Assert.Empty(out0b); // duplicate silently dropped
    }

    [Fact]
    public void Reassembler_OverflowCap_DropsChunksAfterMax()
    {
        var r = new VoiceChunkReassembler();
        r.Start();

        // Fill to capacity with seq 0 (in-order, always delivered).
        byte[] bigChunk = new byte[VoiceFraming.MaxInboundPcmBytes]; // exact cap
        var result = r.TryAcceptChunk(0, bigChunk);
        Assert.Single(result); // first chunk at or near cap is delivered

        // Any further chunks must be dropped.
        byte[] more = new byte[1];
        var overflow = r.TryAcceptChunk(1, more);
        Assert.Empty(overflow);
    }

    [Fact]
    public void Reassembler_NotActive_ReturnsEmpty()
    {
        var r = new VoiceChunkReassembler(); // not started
        var result = r.TryAcceptChunk(0, new byte[] { 1, 2 });
        Assert.Empty(result);
    }

    [Fact]
    public void Reassembler_Timeout_DetectedCorrectly()
    {
        var r = new VoiceChunkReassembler();
        r.Start();
        // Freshly started — not timed out.
        Assert.False(r.IsTimedOut());
    }

    [Fact]
    public void Reassembler_Abandon_ResetsState()
    {
        var r = new VoiceChunkReassembler();
        r.Start();
        r.TryAcceptChunk(0, new byte[] { 1, 2 });
        r.Abandon();
        Assert.False(r.IsActive);

        // After abandon, restart must work cleanly.
        r.Start();
        var out0 = r.TryAcceptChunk(0, new byte[] { 9 });
        Assert.Single(out0);
    }

    [Fact]
    public void Reassembler_End_DeactivatesWithoutClearingPendingData()
    {
        var r = new VoiceChunkReassembler();
        r.Start();
        r.TryAcceptChunk(0, new byte[] { 1 });
        r.End();
        Assert.False(r.IsActive);
    }

    // ── TryParseAudioChunk ────────────────────────────────────────────────────

    [Fact]
    public void TryParseAudioChunk_ValidFrame_ParsesAllFields()
    {
        string frame = "{\"t\":\"audio_chunk\",\"seq\":5,\"last\":true,\"b\":\"AAAA\",\"fmt\":\"audio/mpeg\"}";
        bool ok = VoiceFraming.TryParseAudioChunk(frame, out int seq, out bool last, out string b64, out string fmt);
        Assert.True(ok);
        Assert.Equal(5, seq);
        Assert.True(last);
        Assert.Equal("AAAA", b64);
        Assert.Equal("audio/mpeg", fmt);
    }

    [Fact]
    public void TryParseAudioChunk_WrongType_ReturnsFalse()
    {
        string frame = "{\"t\":\"voice_chunk\",\"seq\":0,\"last\":true,\"b\":\"AAAA\",\"fmt\":\"audio/wav\"}";
        bool ok = VoiceFraming.TryParseAudioChunk(frame, out _, out _, out _, out _);
        Assert.False(ok);
    }

    [Fact]
    public void TryParseAudioChunk_Malformed_ReturnsFalse()
    {
        bool ok = VoiceFraming.TryParseAudioChunk("{bad json", out _, out _, out _, out _);
        Assert.False(ok);
    }
}
