using System.Text;
using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// DataChannelWebSocket framing layer tests: verifies that the bridge correctly
/// chunks large outbound audio messages into audio_chunk frames, and that
/// inbound voice_chunk / voice_cancel frame routing reaches the session loop.
///
/// Uses DataChannelWebSocket directly (it is internal to Axon.App but accessible
/// from Axon.Tests which references Axon.App directly).
/// </summary>
public sealed class RtcVoiceTests
{
    // ── Outbound audio chunking ───────────────────────────────────────────────

    [Fact]
    public async Task SmallAudio_SendsAsSingleJsonAudioMessage()
    {
        // Audio that fits in one DataChannel frame must be sent as-is (not chunked).
        byte[] audioBytes = new byte[100];
        string b64 = Convert.ToBase64String(audioBytes);
        // Build the JSON that RemoteProtocol.Audio would produce.
        string audioJson = $"{{\"t\":\"audio\",\"b64\":\"{b64}\",\"mime\":\"audio/wav\"}}";

        var sent = new List<string>();
        var ws = new DataChannelWebSocket(text => sent.Add(text));

        byte[] encoded = Encoding.UTF8.GetBytes(audioJson);
        await ws.SendAsync(new ArraySegment<byte>(encoded), System.Net.WebSockets.WebSocketMessageType.Text, true, default);

        // Small audio — must be forwarded unchanged (not chunked).
        Assert.Single(sent);
        Assert.Equal(audioJson, sent[0]);
    }

    [Fact]
    public async Task LargeAudio_IsChunkedIntoAudioChunkFrames()
    {
        // Audio larger than MaxChunkBase64Chars must be split.
        // Use a binary payload large enough to produce multiple chunks.
        int binarySize = (VoiceFraming.MaxChunkBase64Chars / 4) * 3 * 3; // ~3x a chunk in binary
        byte[] audioBytes = Enumerable.Range(0, binarySize).Select(i => (byte)(i % 256)).ToArray();
        string b64 = Convert.ToBase64String(audioBytes);

        // Simulate what RemoteProtocol.Audio + camelCase serializer produces.
        string audioJson = $"{{\"t\":\"audio\",\"b64\":\"{b64}\",\"mime\":\"audio/wav\"}}";
        Assert.True(audioJson.Length > VoiceFraming.MaxChunkBase64Chars + 64,
            "pre-condition: audio json must exceed chunk limit");

        var sent = new List<string>();
        var ws = new DataChannelWebSocket(text => sent.Add(text));

        byte[] encoded = Encoding.UTF8.GetBytes(audioJson);
        await ws.SendAsync(new ArraySegment<byte>(encoded), System.Net.WebSockets.WebSocketMessageType.Text, true, default);

        // Must have produced multiple audio_chunk frames.
        Assert.True(sent.Count > 1, $"expected multiple chunks, got {sent.Count}");

        // All frames must parse as audio_chunk.
        var slices = new List<string>();
        for (int i = 0; i < sent.Count; i++)
        {
            bool ok = VoiceFraming.TryParseAudioChunk(sent[i], out int seq, out bool last, out string slice, out string fmt);
            Assert.True(ok, $"frame {i} must parse as audio_chunk");
            Assert.Equal(i, seq);
            Assert.Equal("audio/wav", fmt);
            if (i < sent.Count - 1) Assert.False(last, $"frame {i} must not be last");
            else Assert.True(last, "final frame must be last");
            slices.Add(slice);
        }

        // Reassembled b64 must exactly equal the original.
        string reassembled = string.Concat(slices);
        Assert.Equal(b64, reassembled);
        Assert.Equal(audioBytes, Convert.FromBase64String(reassembled));
    }

    [Fact]
    public async Task CancelAudioSend_AbortsMidChunk()
    {
        // Generate a large payload so there are many frames to send.
        int binarySize = (VoiceFraming.MaxChunkBase64Chars / 4) * 3 * 10; // 10x
        byte[] audioBytes = new byte[binarySize];
        string b64 = Convert.ToBase64String(audioBytes);
        string audioJson = $"{{\"t\":\"audio\",\"b64\":\"{b64}\",\"mime\":\"audio/wav\"}}";

        var sent = new List<string>();
        // A backpressure delegate that always returns high bufferedAmount so the send
        // yields on every frame — giving CancelAudioSend a chance to fire mid-stream.
        long buffered = DataChannelWebSocket_BackpressureThreshold() + 1;
        var ws = new DataChannelWebSocket(text => { sent.Add(text); buffered = 0; /* release after first */ },
                                          bufferedAmount: () => buffered);

        // Fire cancel from a background task after the first frame sends.
        var cancelTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            ws.CancelAudioSend();
        });

        byte[] encoded = Encoding.UTF8.GetBytes(audioJson);
        // SendAsync cancels internally — must not throw to the caller.
        await ws.SendAsync(new ArraySegment<byte>(encoded), System.Net.WebSockets.WebSocketMessageType.Text, true, default);

        await cancelTask;
        // The send was aborted early — fewer frames than the full set.
        int fullFrameCount = VoiceFraming.ChunkAudio(b64, "audio/wav").Count;
        Assert.True(sent.Count < fullFrameCount,
            $"cancel should have aborted mid-stream: sent {sent.Count} of {fullFrameCount}");
    }

    // Reflect the constant from DataChannelWebSocket (internal — access via the framing constant as proxy).
    private static long DataChannelWebSocket_BackpressureThreshold() => 256 * 1024;

    // ── Inject / Receive round-trip ───────────────────────────────────────────

    [Fact]
    public async Task Inject_ThenReceive_DeliversSameText()
    {
        var ws = new DataChannelWebSocket(_ => { });
        string payload = "{\"t\":\"voice_chunk\",\"seq\":0,\"b\":\"AAAA\"}";
        ws.Inject(payload);

        var buf = new byte[4096];
        var result = await ws.ReceiveAsync(new ArraySegment<byte>(buf), default);
        string received = Encoding.UTF8.GetString(buf, 0, result.Count);

        Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Text, result.MessageType);
        Assert.True(result.EndOfMessage);
        Assert.Equal(payload, received);
    }

    [Fact]
    public async Task MarkClosed_ReceiveAsyncReturnsCloseFrame()
    {
        var ws = new DataChannelWebSocket(_ => { });
        ws.MarkClosed();

        var buf = new byte[64];
        var result = await ws.ReceiveAsync(new ArraySegment<byte>(buf), default);
        Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Close, result.MessageType);
    }

    // ── RemoteProtocol envelope spec ─────────────────────────────────────────

    [Fact]
    public void RemoteProtocol_Audio_FieldNamesMatchPhoneExpectation()
    {
        // The phone JS reads m.b64 and m.mime — verify the serialized JSON has those exact field names.
        var msg = RemoteProtocol.Audio(new byte[] { 1, 2, 3 }, "audio/wav");
        string json = RemoteProtocol.Serialize(msg);

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("b64", out _), "audio message must have 'b64' field");
        Assert.True(doc.RootElement.TryGetProperty("mime", out _), "audio message must have 'mime' field");
    }

    [Fact]
    public void RemoteProtocol_Parse_VoiceChunkWithSeq_RoundTrips()
    {
        // Verify that voice_chunk with seq field parses correctly.
        string json = "{\"t\":\"voice_chunk\",\"seq\":7,\"b64\":\"AAAA\"}";
        var msg = RemoteProtocol.Parse(json);
        Assert.NotNull(msg);
        Assert.Equal("voice_chunk", msg!.T);
        Assert.Equal(7, msg.Seq);
    }

    [Fact]
    public void RemoteProtocol_Parse_AudioChunk_RoundTrips()
    {
        // Verify audio_chunk parse (seq + last).
        string json = "{\"t\":\"audio_chunk\",\"seq\":2,\"last\":true,\"b64\":\"AAAA\",\"mime\":\"audio/wav\"}";
        var msg = RemoteProtocol.Parse(json);
        Assert.NotNull(msg);
        Assert.Equal("audio_chunk", msg!.T);
        Assert.Equal(2, msg.Seq);
        Assert.True(msg.Last);
    }

    // ── Text-reassembly DoS cap (MED #6) ──────────────────────────────────────

    /// <summary>
    /// A fake WebSocket that streams an ENDLESS non-final TEXT message: every ReceiveAsync returns a fixed-size
    /// fragment with EndOfMessage=false, simulating an authed peer that never terminates the message. Lets the
    /// test prove RemoteSessionService caps the reassembly buffer instead of growing it without bound.
    /// </summary>
    private sealed class EndlessFragmentWebSocket : System.Net.WebSockets.WebSocket
    {
        private readonly byte[] _chunk = Encoding.UTF8.GetBytes(new string('x', 8 * 1024));
        public long TotalDelivered { get; private set; }

        public override async Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            int n = Math.Min(_chunk.Length, buffer.Count);
            Array.Copy(_chunk, 0, buffer.Array!, buffer.Offset, n);
            TotalDelivered += n;
            // EndOfMessage:false forever — the message never completes, so it can only stop via the size cap.
            return new System.Net.WebSockets.WebSocketReceiveResult(
                n, System.Net.WebSockets.WebSocketMessageType.Text, endOfMessage: false);
        }

        public override System.Net.WebSockets.WebSocketState State => System.Net.WebSockets.WebSocketState.Open;
        public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public override string? SubProtocol => null;
        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override void Abort() { }
        public override void Dispose() { }
    }

    [Fact]
    public async Task EndlessNonFinalTextMessage_IsCapped_NotAccumulatedUnbounded()
    {
        var ws = new EndlessFragmentWebSocket();
        bool turnRan = false;
        var session = new RemoteSessionService(
            ws,
            new PairedDevice("Phone", "hash", DateTime.UtcNow),
            runTurn: _ => { turnRan = true; return Task.FromResult<CompanionManager.RemoteTurnResult?>(null); },
            synthesize: _ => Task.FromResult(RemoteAudio.None),
            sttFactory: () => throw new InvalidOperationException("no voice in this test"),
            audit: (_, _) => Task.CompletedTask);

        // RunAsync must RETURN (break out of the receive loop) once the cap is hit — not spin forever growing memory.
        // A generous timeout guards against a regression that removes the cap (which would never return / OOM).
        var run = session.RunAsync(CancellationToken.None);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(run, done); // the session loop terminated on the cap, well within the timeout
        await run;

        // It stopped near the cap (allowing one final over-cap fragment), never far beyond it, and never
        // processed the (incomplete, malicious) message as a turn.
        Assert.True(ws.TotalDelivered <= RemoteSessionService.MaxTextMessageBytes + 64 * 1024,
            $"reassembly should stop near the {RemoteSessionService.MaxTextMessageBytes}-byte cap, delivered {ws.TotalDelivered}");
        Assert.False(turnRan, "an incomplete oversize message must never reach the turn pipeline");
    }
}
