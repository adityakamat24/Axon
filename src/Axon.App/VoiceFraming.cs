using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// Pure, stateless framing helpers for voice-over-RTC DataChannel.
///
/// INBOUND voice (phone → PC):
///   The phone sends PCM16 mono 16kHz as base64-encoded chunks bracketed by
///   voice_start / voice_end protocol messages.  Each chunk arrives as a JSON text frame:
///     { "t": "voice_chunk", "seq": N, "b": "&lt;base64-PCM16&gt;" }
///   The PC reassembles them in <see cref="VoiceChunkReassembler"/> and feeds the result to the
///   existing LocalSttPhoneAdapter pipeline (unchanged).
///
/// OUTBOUND audio (PC → phone):
///   The PC synthesizes a full WAV or MP3 reply.  For DataChannel the effective limit is ~15 KB
///   per send (SIPSorcery / some Android WebRTC stacks start dropping beyond ~65 KB; we use a
///   conservative 12 KB payload per frame).  <see cref="ChunkAudio"/> splits the base64 audio
///   payload into a sequence of frames:
///     { "t": "audio_chunk", "seq": N, "last": true|false, "b": "&lt;base64-slice&gt;", "fmt": "audio/wav" }
///   The phone reassembles them and hands the complete base64 to its Web Audio playback path.
///
/// OUTBOUND oversized frames (PC → phone): board / board_data / boards frames routinely exceed
///   the DataChannel safe size (a rebuilt spec-board page is ~300 KB; RtcPeerHost drops single
///   frames over 64 KB).  <see cref="ChunkFrame"/> wraps the WHOLE serialized frame as
///   base64(UTF-8) and splits it into:
///     { "t": "board_chunk", "seq": N, "total": T, "data": "&lt;base64-slice&gt;" }
///   The phone joins the slices in seq order, base64-decodes back to the UTF-8 JSON frame, and
///   feeds it through its normal message handler.  seq is 0-based; the final marker is
///   seq == total-1 (the DataChannel is reliable+ordered, so total arrives with the first frame).
///
/// CONSTANTS are shared between C# and the phone JS — any change here requires a matching change
/// in PhonePage.cs.
/// </summary>
public static class VoiceFraming
{
    // Maximum base64 payload bytes per DataChannel frame.
    // 12 288 base64 chars ≈ 9 216 binary bytes — comfortably under all platform limits.
    public const int MaxChunkBase64Chars = 12_288;

    // Frames whose UTF-8 size is at or below this are sent verbatim (one DataChannel message);
    // larger non-audio frames are split into board_chunk frames. Kept under the universally safe
    // ~16 KB DataChannel message size with headroom for the JSON envelope.
    public const int MaxPlainFrameBytes = 15_000;

    // Backpressure high-water mark: while the DataChannel's bufferedAmount exceeds this, chunked
    // sends yield until the SCTP queue drains (poll interval / max wait live in the sender).
    public const long BackpressureHighWaterBytes = 256 * 1024;

    /// <summary>Pure backpressure threshold: true ⇒ the sender should yield before the next chunk.</summary>
    public static bool ShouldYield(long bufferedAmount) => bufferedAmount > BackpressureHighWaterBytes;

    // Maximum inbound utterance: 10 MB of raw PCM16 ≈ 312 s at 16kHz mono (≫ any real turn).
    // We cap lower for safety: 10 MB raw = ~13.3 MB base64 — ~1 085 chunks.  Actual 30-s cap
    // is enforced by LocalSttPhoneAdapter; this is the over-the-wire guard.
    public const int MaxInboundPcmBytes = 10 * 1024 * 1024;

    // After voice_start, if no voice_end arrives within this many seconds, tear down and drop.
    public const int InboundTimeoutSeconds = 90;

    // ── Outbound: split a base64 string into DataChannel-safe frames ─────────

    /// <summary>
    /// Splits <paramref name="fullBase64"/> into a sequence of JSON text frames suitable for
    /// DataChannel delivery.  Each frame is under <see cref="MaxChunkBase64Chars"/> base64 chars.
    /// At least one frame is always emitted (even for empty audio).
    /// </summary>
    public static IReadOnlyList<string> ChunkAudio(string fullBase64, string mime)
    {
        var frames = new List<string>();
        if (fullBase64.Length == 0)
        {
            // Emit one empty last frame so the phone knows the utterance is complete.
            frames.Add(SerializeAudioChunk(seq: 0, last: true, b64Slice: "", fmt: mime));
            return frames;
        }

        int seq = 0;
        for (int offset = 0; offset < fullBase64.Length; offset += MaxChunkBase64Chars)
        {
            int take = Math.Min(MaxChunkBase64Chars, fullBase64.Length - offset);
            bool last = (offset + take) >= fullBase64.Length;
            frames.Add(SerializeAudioChunk(seq, last, fullBase64.Substring(offset, take), mime));
            seq++;
        }
        return frames;
    }

    private static string SerializeAudioChunk(int seq, bool last, string b64Slice, string fmt)
    {
        // Hand-write JSON to avoid any reflection overhead in the hot path.
        // Schema: {"t":"audio_chunk","seq":N,"last":true|false,"b":"...","fmt":"..."}
        var sb = new StringBuilder(b64Slice.Length + 80);
        sb.Append("{\"t\":\"audio_chunk\",\"seq\":");
        sb.Append(seq);
        sb.Append(",\"last\":");
        sb.Append(last ? "true" : "false");
        sb.Append(",\"b\":\"");
        sb.Append(b64Slice);
        sb.Append("\",\"fmt\":\"");
        sb.Append(fmt);
        sb.Append("\"}");
        return sb.ToString();
    }

    // ── Inbound: parse a voice_chunk frame ───────────────────────────────────

    /// <summary>
    /// Parses a <c>voice_chunk</c> JSON text frame arriving from the phone DataChannel.
    /// Returns true and fills <paramref name="seq"/> / <paramref name="pcm16"/> on success.
    /// Never throws — malformed input → false.
    /// </summary>
    public static bool TryParseVoiceChunk(string json, out int seq, out byte[] pcm16)
    {
        seq = 0;
        pcm16 = Array.Empty<byte>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("t", out var t) || t.GetString() != "voice_chunk") return false;
            if (!root.TryGetProperty("seq", out var seqProp)) return false;
            seq = seqProp.GetInt32();
            if (!root.TryGetProperty("b", out var bProp)) return false;
            string? b64 = bProp.GetString();
            if (string.IsNullOrEmpty(b64)) { pcm16 = Array.Empty<byte>(); return true; }
            pcm16 = Convert.FromBase64String(b64);
            return true;
        }
        catch { return false; }
    }

    // ── Outbound: parse an audio_chunk frame (used by tests / phone emulation) ──

    /// <summary>
    /// Parses an <c>audio_chunk</c> frame. Returns true on success. Used in tests.
    /// </summary>
    public static bool TryParseAudioChunk(string json, out int seq, out bool last, out string b64Slice, out string fmt)
    {
        seq = 0; last = false; b64Slice = ""; fmt = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("t", out var t) || t.GetString() != "audio_chunk") return false;
            if (!root.TryGetProperty("seq", out var sp)) return false;
            seq = sp.GetInt32();
            if (root.TryGetProperty("last", out var lp)) last = lp.GetBoolean();
            b64Slice = root.TryGetProperty("b", out var bp) ? (bp.GetString() ?? "") : "";
            fmt = root.TryGetProperty("fmt", out var fp) ? (fp.GetString() ?? "audio/wav") : "audio/wav";
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Reassembles a sequence of base64 slices (from audio_chunk frames) into the full base64 string.
    /// Used in tests to verify round-trip correctness.
    /// </summary>
    public static string ReassembleAudioChunks(IEnumerable<string> b64Slices) =>
        string.Concat(b64Slices);

    // ── Oversized frames: board_chunk (generic whole-frame chunking) ──────────

    /// <summary>
    /// Splits ANY serialized protocol frame into DataChannel-safe <c>board_chunk</c> frames:
    /// the frame's UTF-8 bytes are base64-encoded and sliced into &lt;= <see cref="MaxChunkBase64Chars"/>
    /// pieces.  Base64 slices are pure ASCII, so the envelope size is exact and no JSON escaping
    /// can inflate a chunk past the DataChannel limit (board html is full of quotes — slicing the
    /// raw JSON string instead would re-escape unpredictably).
    /// </summary>
    public static IReadOnlyList<string> ChunkFrame(string frameJson)
    {
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(frameJson));
        int total = Math.Max(1, (b64.Length + MaxChunkBase64Chars - 1) / MaxChunkBase64Chars);
        var frames = new List<string>(total);
        for (int seq = 0; seq < total; seq++)
        {
            int offset = seq * MaxChunkBase64Chars;
            int take = Math.Min(MaxChunkBase64Chars, b64.Length - offset);
            frames.Add(SerializeBoardChunk(seq, total, b64.Substring(offset, take)));
        }
        return frames;
    }

    /// <summary>Builds one board_chunk frame. The data slice is base64 (ASCII) — no escaping needed.</summary>
    public static string SerializeBoardChunk(int seq, int total, string dataSlice)
    {
        var sb = new StringBuilder(dataSlice.Length + 64);
        sb.Append("{\"t\":\"board_chunk\",\"seq\":");
        sb.Append(seq);
        sb.Append(",\"total\":");
        sb.Append(total);
        sb.Append(",\"data\":\"");
        sb.Append(dataSlice);
        sb.Append("\"}");
        return sb.ToString();
    }

    /// <summary>Parses a board_chunk frame. Never throws — malformed input → false.</summary>
    public static bool TryParseBoardChunk(string json, out int seq, out int total, out string data)
    {
        seq = 0; total = 0; data = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("t", out var t) || t.GetString() != "board_chunk") return false;
            if (!root.TryGetProperty("seq", out var sp) || !root.TryGetProperty("total", out var tp)) return false;
            seq = sp.GetInt32();
            total = tp.GetInt32();
            data = root.TryGetProperty("data", out var dp) ? (dp.GetString() ?? "") : "";
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Joins board_chunk data slices (in seq order) and decodes back to the original frame JSON.
    /// Returns null when the joined payload is not valid base64/UTF-8.  Used in tests and by the
    /// phone JS equivalent (createBoardChunkAssembler in PhonePage.cs).
    /// </summary>
    public static string? ReassembleFrameChunks(IEnumerable<string> dataSlices)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(dataSlices)));
        }
        catch { return null; }
    }
}

/// <summary>
/// Stateful inbound reassembler for phone → PC voice chunks.
/// One instance per voice utterance; call <see cref="Reset"/> to reuse.
///
/// Thread-safety: all methods must be called from the SAME task (the RemoteSessionService receive loop).
///
/// Design:
///   • Chunks arrive as {t:"voice_chunk", seq:N, b:"base64-PCM16"} frames.
///   • The protocol does NOT require strict ordering within an utterance — the phone always sends
///     chunks in order over the reliable ordered DataChannel, so seq is monotonic in practice.
///     We accept out-of-order up to a 64-frame window for defensive robustness; gaps cause the
///     chunk to be buffered until filled or timed out.
///   • Timeout: if no activity for InboundTimeoutSeconds after Start, the utterance is discarded.
///   • Overflow: once total buffered PCM exceeds MaxInboundPcmBytes, subsequent chunks are dropped
///     with a warning.
///
/// Usage: the caller feeds each decoded PCM frame to the ISttProvider via its SendAudioAsync — do
/// not buffer all PCM here; just call <see cref="TryAcceptChunk"/> and feed the returned PCM
/// directly to the ASR.  The reassembler only tracks sequence numbers for out-of-order detection.
/// </summary>
public sealed class VoiceChunkReassembler
{
    // ── Gap / reorder buffer ───────────────────────────────────────────────────
    private const int ReorderWindow = 64;
    private readonly byte[]?[] _pending = new byte[]?[ReorderWindow];
    private int _nextExpected;
    private int _totalPcmBytes;
    private bool _overflowWarned;
    private DateTime _lastActivity = DateTime.MinValue;
    private bool _active;

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <summary>Starts a new utterance. Resets all state.</summary>
    public void Start()
    {
        Array.Clear(_pending, 0, _pending.Length);
        _nextExpected = 0;
        _totalPcmBytes = 0;
        _overflowWarned = false;
        _lastActivity = DateTime.UtcNow;
        _active = true;
    }

    /// <summary>Whether an utterance is in progress.</summary>
    public bool IsActive => _active;

    /// <summary>
    /// Accepts a decoded PCM16 chunk (from a voice_chunk frame) and returns PCM bytes to
    /// immediately send to the ASR.  Also drains any previously buffered in-order chunks.
    /// Returns empty arrays for out-of-order frames that are buffered awaiting their predecessors,
    /// or when the utterance is not active.
    /// </summary>
    public IReadOnlyList<byte[]> TryAcceptChunk(int seq, byte[] pcm)
    {
        if (!_active) return Array.Empty<byte[]>();
        _lastActivity = DateTime.UtcNow;

        // Overflow guard
        if (_totalPcmBytes + pcm.Length > VoiceFraming.MaxInboundPcmBytes)
        {
            if (!_overflowWarned)
            {
                _overflowWarned = true;
                Logger.Log("[Voice] inbound PCM overflow cap reached — dropping remaining chunks");
            }
            return Array.Empty<byte[]>();
        }

        var result = new List<byte[]>();

        if (seq == _nextExpected)
        {
            // In-order: deliver immediately then drain any buffered successors.
            if (pcm.Length > 0) { _totalPcmBytes += pcm.Length; result.Add(pcm); }
            _nextExpected++;
            DrainPending(result);
        }
        else if (seq > _nextExpected && seq - _nextExpected < ReorderWindow)
        {
            // Out-of-order future chunk: buffer it.
            int slot = seq % ReorderWindow;
            _pending[slot] = pcm;
            // Don't update _totalPcmBytes yet — we'll count when we drain.
        }
        else
        {
            // Duplicate or very out-of-order: ignore.
            Logger.Log($"[Voice] ignoring duplicate/stale chunk seq={seq} expected={_nextExpected}");
        }

        return result;
    }

    /// <summary>
    /// Checks whether the utterance has timed out (no activity for InboundTimeoutSeconds).
    /// Returns true if the caller should call <see cref="Abandon"/>.
    /// </summary>
    public bool IsTimedOut() =>
        _active && (DateTime.UtcNow - _lastActivity).TotalSeconds > VoiceFraming.InboundTimeoutSeconds;

    /// <summary>Drains any buffered pending chunks that become in-order. Appends to <paramref name="result"/>.</summary>
    private void DrainPending(List<byte[]> result)
    {
        while (true)
        {
            int slot = _nextExpected % ReorderWindow;
            byte[]? buffered = _pending[slot];
            if (buffered == null) break;
            _pending[slot] = null;
            if (buffered.Length > 0)
            {
                _totalPcmBytes += buffered.Length;
                result.Add(buffered);
            }
            _nextExpected++;
        }
    }

    /// <summary>Ends the utterance (voice_end received). The caller should then finalize the ASR.</summary>
    public void End()
    {
        _active = false;
    }

    /// <summary>Abandons the utterance (timeout or cancel). The caller should NOT finalize the ASR.</summary>
    public void Abandon()
    {
        Array.Clear(_pending, 0, _pending.Length);
        _active = false;
        _nextExpected = 0;
        _totalPcmBytes = 0;
    }
}
