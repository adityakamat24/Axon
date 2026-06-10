using System.Text;
using System.Text.Json;
using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Phase-B phone vertical: voice over the RTC DataChannel end-to-end (the EXACT wire frames the
/// phone JS emits — regression for the "b" vs "b64" field mismatch that silently dropped all PCM),
/// board browsing (boards_list / board_get) at the protocol level with a fake store, and the
/// generic board_chunk framing for oversized PC→phone frames with backpressure.
///
/// All tests run the REAL RemoteSessionService over the REAL DataChannelWebSocket — no network.
/// </summary>
public sealed class RtcPhoneVerticalTests
{
    // ── fakes ────────────────────────────────────────────────────────────────

#pragma warning disable 67 // Interim event is part of the seam but not raised by the fake
    private sealed class FakeStt : ISttProvider
    {
        public readonly List<byte[]> Received = new();
        public volatile bool Connected;
        public volatile bool Finalized;
        public volatile bool Disposed;
        public string FinalText = "hello from the phone";

        public event Action<string>? InterimTranscriptReceived;
        public event Action<string>? FinalTranscriptReceived;
        public event Action? ReceiveLoopEnded;

        public Task ConnectAsync(CancellationToken ct = default) { Connected = true; return Task.CompletedTask; }
        public Task SendAudioAsync(byte[] pcm16) { lock (Received) Received.Add(pcm16); return Task.CompletedTask; }
        public Task FinalizeAsync(CancellationToken ct = default)
        {
            Finalized = true;
            FinalTranscriptReceived?.Invoke(FinalText);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { Disposed = true; ReceiveLoopEnded?.Invoke(); return ValueTask.CompletedTask; }
    }
#pragma warning restore 67

    private sealed class Harness : IAsyncDisposable
    {
        public readonly List<string> Sent = new();
        public readonly List<string> Turns = new();
        public readonly FakeStt Stt = new();
        public readonly DataChannelWebSocket Ws;
        public readonly RemoteSessionService Session;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _run;

        public Harness(Func<long>? bufferedAmount = null)
        {
            Ws = new DataChannelWebSocket(t => { lock (Sent) Sent.Add(t); }, bufferedAmount);
            Session = new RemoteSessionService(
                Ws,
                new PairedDevice("TestPhone", "hash", DateTime.UtcNow),
                runTurn: t =>
                {
                    lock (Turns) Turns.Add(t);
                    return Task.FromResult<CompanionManager.RemoteTurnResult?>(
                        new CompanionManager.RemoteTurnResult("ok: " + t, null));
                },
                synthesize: _ => Task.FromResult(RemoteAudio.None),
                sttFactory: () => Stt,
                audit: (_, _) => Task.CompletedTask);
            _run = Session.RunAsync(_cts.Token);
        }

        public List<string> Snapshot() { lock (Sent) return new List<string>(Sent); }

        public async Task<bool> Eventually(Func<bool> probe, int ms = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < deadline)
            {
                if (probe()) return true;
                await Task.Delay(20);
            }
            return probe();
        }

        public async ValueTask DisposeAsync()
        {
            Ws.MarkClosed();
            _cts.Cancel();
            try { await Task.WhenAny(_run, Task.Delay(2000)); } catch { }
            _cts.Dispose();
        }
    }

    // ── TASK 1: voice over the RTC DataChannel, end to end ───────────────────

    [Fact]
    public async Task VoiceOverRtc_ExactPhoneWireFrames_FeedPcmToStt_AndRunTheTurn()
    {
        await using var h = new Harness();

        // 1. voice_start (exactly what transport.send(JSON.stringify({t:'voice_start'})) produces)
        h.Ws.Inject("{\"t\":\"voice_start\"}");
        Assert.True(await h.Eventually(() => h.Stt.Connected), "ASR must connect on voice_start");
        Assert.True(await h.Eventually(() => h.Snapshot().Any(f => f.Contains("\"listening\""))),
            "listening state must be pushed to the phone");

        // 2. voice_chunk frames in the EXACT phone format: {"t":"voice_chunk","seq":N,"b":"<base64>"}
        //    (JSON.stringify preserves this key order; the field is "b", NOT "b64" — the regression.)
        byte[] pcm = Enumerable.Range(0, 20_000).Select(i => (byte)(i % 251)).ToArray();
        const int sliceBytes = 9_216; // the phone's pcmSlices cap
        int seq = 0;
        for (int off = 0; off < pcm.Length; off += sliceBytes)
        {
            byte[] slice = pcm.Skip(off).Take(sliceBytes).ToArray();
            h.Ws.Inject($"{{\"t\":\"voice_chunk\",\"seq\":{seq++},\"b\":\"{Convert.ToBase64String(slice)}\"}}");
        }

        Assert.True(await h.Eventually(() =>
        {
            lock (h.Stt.Received) return h.Stt.Received.Sum(c => c.Length) == pcm.Length;
        }), "ALL PCM bytes must reach the STT seam");
        byte[] received;
        lock (h.Stt.Received) received = h.Stt.Received.SelectMany(c => c).ToArray();
        Assert.Equal(pcm, received); // byte-exact reassembly, in order

        // 3. voice_end → finalize → transcript → the SAME turn pipeline as text
        h.Ws.Inject("{\"t\":\"voice_end\"}");
        Assert.True(await h.Eventually(() => { lock (h.Turns) return h.Turns.Count == 1; }),
            "the final transcript must run a turn");
        lock (h.Turns) Assert.Equal("hello from the phone", h.Turns[0]);
        Assert.True(await h.Eventually(() => h.Snapshot().Any(f => f.Contains("ok: hello from the phone"))),
            "the reply must be sent back to the phone");
    }

    [Fact]
    public async Task VoiceCancel_BargeIn_TearsDownAsr_AndSettlesIdle()
    {
        await using var h = new Harness();

        h.Ws.Inject("{\"t\":\"voice_start\"}");
        Assert.True(await h.Eventually(() => h.Stt.Connected));
        int idleBefore = h.Snapshot().Count(f => f.Contains("\"idle\""));

        h.Ws.Inject("{\"t\":\"voice_cancel\"}");
        Assert.True(await h.Eventually(() => h.Stt.Disposed), "barge-in must dispose the ASR");
        Assert.True(await h.Eventually(() => h.Snapshot().Count(f => f.Contains("\"idle\"")) > idleBefore),
            "barge-in must settle the phone back to idle");
        Assert.False(h.Stt.Finalized, "a cancelled utterance must NOT finalize into a turn");
    }

    [Fact]
    public async Task VoiceChunks_BeforeVoiceStart_AreDroppedSafely()
    {
        await using var h = new Harness();
        h.Ws.Inject("{\"t\":\"voice_chunk\",\"seq\":0,\"b\":\"AAAA\"}");
        h.Ws.Inject("{\"t\":\"ping\"}");
        Assert.True(await h.Eventually(() => h.Snapshot().Any(f => f.Contains("\"pong\""))),
            "the session must keep running after an orphan voice_chunk");
        Assert.Empty(h.Stt.Received);
    }

    // ── TASK 2: board browsing at the protocol level (fake store) ────────────

    [Fact]
    public async Task BoardsList_RoundTrip_SendsMetadataOnly()
    {
        await using var h = new Harness();
        var updated = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
        h.Session.ListBoards = () => new[]
        {
            new BoardRecord("news", "Morning News", "<div>html-that-must-not-ride-the-list</div>", updated),
            new BoardRecord("portfolio", "My Portfolio", "<div>p</div>", updated.AddHours(-3)),
        };

        h.Ws.Inject("{\"t\":\"boards_list\"}");
        Assert.True(await h.Eventually(() => h.Snapshot().Any(f => f.StartsWith("{\"t\":\"boards\"", StringComparison.Ordinal))));

        string frame = h.Snapshot().First(f => f.StartsWith("{\"t\":\"boards\"", StringComparison.Ordinal));
        var msg = RemoteProtocol.Parse(frame);
        Assert.NotNull(msg);
        Assert.Equal("boards", msg!.T);
        using var doc = JsonDocument.Parse(msg.Json!);
        var items = doc.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal("news", items[0].GetProperty("name").GetString());
        Assert.Equal("Morning News", items[0].GetProperty("title").GetString());
        Assert.StartsWith("2026-06-10T12:00:00", items[0].GetProperty("updated").GetString());
        Assert.DoesNotContain("html-that-must-not-ride-the-list", frame); // metadata only
    }

    /// <summary>
    /// Parsed view of every outbound frame, with board_chunk groups reassembled — what the phone's
    /// handleServerMessage (+ assembler) effectively sees. JSON string escapes (' etc.) are
    /// resolved by parsing, so assertions never depend on the serializer's escape choices.
    /// </summary>
    private static List<RemoteProtocol.Msg> EffectiveFrames(IEnumerable<string> sent)
    {
        var result = new List<RemoteProtocol.Msg>();
        var slices = new SortedDictionary<int, string>();
        int total = -1;
        foreach (string f in sent)
        {
            if (VoiceFraming.TryParseBoardChunk(f, out int seq, out int tot, out string data))
            {
                if (total >= 0 && tot != total) { slices.Clear(); }
                total = tot;
                slices[seq] = data;
                if (slices.Count == total &&
                    VoiceFraming.ReassembleFrameChunks(slices.Values) is { } inner &&
                    RemoteProtocol.Parse(inner) is { } innerMsg)
                {
                    result.Add(innerMsg);
                    slices.Clear();
                    total = -1;
                }
                continue;
            }
            if (RemoteProtocol.Parse(f) is { } msg) result.Add(msg);
        }
        return result;
    }

    [Fact]
    public async Task BoardsList_WithoutSeam_ReturnsHonestError()
    {
        await using var h = new Harness(); // ListBoards left null
        h.Ws.Inject("{\"t\":\"boards_list\"}");
        Assert.True(await h.Eventually(() => EffectiveFrames(h.Snapshot())
            .Any(m => m.T == "error" && m.MsgText!.Contains("isn't available"))));
    }

    [Fact]
    public async Task BoardGet_LegacyBoard_ArrivesWrappedLikeTheTurnPath()
    {
        await using var h = new Harness();
        h.Session.GetBoard = name => name == "news"
            ? new BoardRecord("news", "Morning News", "<div class=\"x\">hello-board</div>", DateTime.UtcNow)
            : null;

        // NOTE: even a tiny fragment exceeds MaxPlainFrameBytes once CanvasTemplate wraps it in the
        // full canvas page, so the frame may arrive board_chunk-framed — exactly like on a real phone.
        h.Ws.Inject("{\"t\":\"board_get\",\"id\":\"news\"}");
        Assert.True(await h.Eventually(() => EffectiveFrames(h.Snapshot()).Any(m => m.T == "board")));

        var msg = EffectiveFrames(h.Snapshot()).First(m => m.T == "board");
        Assert.Equal("Morning News", msg.Title);
        Assert.Contains("hello-board", msg.Html);
        Assert.Contains("<!doctype", msg.Html!, StringComparison.OrdinalIgnoreCase); // CanvasTemplate full-page wrap
    }

    [Fact]
    public async Task BoardGet_UnknownName_ReturnsHonestError()
    {
        await using var h = new Harness();
        h.Session.GetBoard = _ => null;
        h.Ws.Inject("{\"t\":\"board_get\",\"id\":\"nope\"}");
        Assert.True(await h.Eventually(() => EffectiveFrames(h.Snapshot())
            .Any(m => m.T == "error" && m.MsgText!.Contains("No saved board called 'nope'"))));
    }

    [Fact]
    public async Task BoardGet_LargeBoard_IsChunked_AndReassemblesByteExact()
    {
        await using var h = new Harness();
        // ~200 KB body — way past MaxPlainFrameBytes, like a real spec-board page.
        string bigBody = "<div id=\"marker-start\">" + new string('x', 200_000) + "</div>";
        h.Session.GetBoard = _ => new BoardRecord("big", "Big Board", bigBody, DateTime.UtcNow);

        h.Ws.Inject("{\"t\":\"board_get\",\"id\":\"big\"}");
        Assert.True(await h.Eventually(() =>
        {
            var s = h.Snapshot();
            // complete when the final chunk (seq == total-1) has arrived
            return s.Any(f => VoiceFraming.TryParseBoardChunk(f, out int sq, out int tot, out _) && sq == tot - 1);
        }, ms: 10_000));

        var chunks = h.Snapshot().Where(f => f.StartsWith("{\"t\":\"board_chunk\"", StringComparison.Ordinal)).ToList();
        Assert.True(chunks.Count > 1, $"a 200 KB board must be chunked (got {chunks.Count} frame(s))");

        var slices = new SortedDictionary<int, string>();
        int expectedTotal = -1;
        foreach (string c in chunks)
        {
            Assert.True(VoiceFraming.TryParseBoardChunk(c, out int seq, out int total, out string data));
            Assert.True(Encoding.UTF8.GetByteCount(c) <= 16_000, "every chunk frame must stay under the 16 KB safe size");
            if (expectedTotal < 0) expectedTotal = total;
            Assert.Equal(expectedTotal, total);
            slices[seq] = data;
        }
        Assert.Equal(expectedTotal, slices.Count); // no gaps, no dupes

        string? innerFrame = VoiceFraming.ReassembleFrameChunks(slices.Values);
        Assert.NotNull(innerFrame);
        var msg = RemoteProtocol.Parse(innerFrame!);
        Assert.Equal("board", msg!.T);
        Assert.Equal("Big Board", msg.Title);
        Assert.Contains("marker-start", msg.Html);
        Assert.Contains(new string('x', 200_000), msg.Html); // byte-exact payload survived
    }

    [Fact]
    public void BuildSavedBoardHtml_SpecBoard_RebuildsThroughBuildSpec_NotThePlaceholder()
    {
        var record = new BoardRecord("spec", "Spec Board",
            "<!-- spec board: re-rendered from SpecJson -->", DateTime.UtcNow,
            SpecJson: "{\"mode\":\"board\",\"components\":[]}");
        string html = RemoteSessionService.BuildSavedBoardHtml(record);
        Assert.Contains("ax-spec", html);                                    // the spec payload script
        Assert.DoesNotContain("re-rendered from SpecJson", html);            // placeholder must NOT ship
    }

    [Fact]
    public void BuildSavedBoardHtml_LegacyBoard_WrapsStoredHtml()
    {
        var record = new BoardRecord("old", "Old Board", "<div>legacy-content</div>", DateTime.UtcNow);
        string html = RemoteSessionService.BuildSavedBoardHtml(record);
        Assert.Contains("legacy-content", html);
        Assert.Contains("<!doctype", html, StringComparison.OrdinalIgnoreCase);
    }

    // ── chunk framing + backpressure (pure) ──────────────────────────────────

    [Fact]
    public void ChunkFrame_RoundTrips_UnicodeByteExact()
    {
        string frame = "{\"t\":\"board\",\"html\":\"<div>héllo → 世界 " + new string('y', 50_000) + "</div>\",\"title\":\"Tëst\"}";
        var chunks = VoiceFraming.ChunkFrame(frame);
        Assert.True(chunks.Count > 1);

        var slices = new List<string>();
        for (int i = 0; i < chunks.Count; i++)
        {
            Assert.True(VoiceFraming.TryParseBoardChunk(chunks[i], out int seq, out int total, out string data));
            Assert.Equal(i, seq);
            Assert.Equal(chunks.Count, total);
            Assert.True(Encoding.UTF8.GetByteCount(chunks[i]) <= 16_000);
            slices.Add(data);
        }
        Assert.Equal(frame, VoiceFraming.ReassembleFrameChunks(slices));
    }

    [Fact]
    public void ChunkFrame_SmallFrame_StillOneWellFormedChunk()
    {
        var chunks = VoiceFraming.ChunkFrame("{\"t\":\"ping\"}");
        Assert.Single(chunks);
        Assert.True(VoiceFraming.TryParseBoardChunk(chunks[0], out int seq, out int total, out _));
        Assert.Equal(0, seq);
        Assert.Equal(1, total);
        Assert.Equal("{\"t\":\"ping\"}", VoiceFraming.ReassembleFrameChunks(new[] { "" }.Where(_ => false).Append(
            JsonDocument.Parse(chunks[0]).RootElement.GetProperty("data").GetString()!)));
    }

    [Fact]
    public void ReassembleFrameChunks_GarbageBase64_ReturnsNull()
    {
        Assert.Null(VoiceFraming.ReassembleFrameChunks(new[] { "not!!base64@@" }));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(256 * 1024, false)]      // exactly at the high water — no yield
    [InlineData(256 * 1024 + 1, true)]   // one byte over — yield
    [InlineData(1_000_000, true)]
    public void Backpressure_ShouldYield_ThresholdIsExact(long buffered, bool expect)
    {
        Assert.Equal(expect, VoiceFraming.ShouldYield(buffered));
    }

    [Fact]
    public async Task ChunkedFrameSend_RespectsBackpressure_ThenDrainsCompletely()
    {
        // bufferedAmount stays above the high water for ~5 polls, then drains; ALL chunks must
        // still arrive, and the first send must happen only after the drain.
        int polls = 0;
        long buffered() { polls++; return polls < 5 ? VoiceFraming.BackpressureHighWaterBytes + 1 : 0; }

        var sent = new List<string>();
        var ws = new DataChannelWebSocket(t => sent.Add(t), buffered);

        string frame = "{\"t\":\"board\",\"html\":\"" + new string('z', 60_000) + "\",\"title\":\"B\"}";
        byte[] payload = Encoding.UTF8.GetBytes(frame);
        await ws.SendAsync(new ArraySegment<byte>(payload), System.Net.WebSockets.WebSocketMessageType.Text, true, default);

        var expected = VoiceFraming.ChunkFrame(frame);
        Assert.Equal(expected.Count, sent.Count);
        Assert.True(polls >= 5, "the sender must have polled the bufferedAmount before sending");
        Assert.Equal(expected, sent);
    }
}
