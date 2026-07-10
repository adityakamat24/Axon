using System.Text;
using Axon.Core;
using Axon.Perception;
using Axon.Storage;

namespace Axon;

// ── WORKSTREAM F2 — MEETING NOTES, FULLY LOCAL ──────────────────────────────────────────────────────
//
// "Take meeting notes" starts capturing the microphone ("Me") + the PC's system audio ("Them", via WASAPI
// loopback), transcribes both ON-DEVICE with the existing Parakeet stack in ~20s chunks, streams interleaved
// live notes to a board, and on stop produces a locally-templated structured recap that is persisted to the
// meetings store (~30-day retention). NO cloud, NO LLM call in this pass, NO audio ever touches disk.
//
// This file holds the whole session brain:
//   • MeetingChunker        — pure chunk math (bytes ↔ ms, chunk boundary, decode floor).
//   • MeetingInterleave     — pure "Me/Them" interleaving by capture time.
//   • MeetingRecapBuilder   — pure recap template (duration, participants, topic openers, action items).
//   • MeetingNotesSession   — the state machine over two IAudioCapture seams + a decode delegate (fakeable).
//   • MeetingNotesController — App-layer glue: session lifecycle, persistence, and the recap-board hand-off.
//
// The captures sit behind IAudioCapture so tests drive the state machine with fakes; the REAL WASAPI loopback
// (MeetingCaptureService) needs a live smoke.

/// <summary>Which capture a transcript line came from: the microphone (the user) or system audio (everyone else).</summary>
public enum MeetingSpeaker { Me, Them }

/// <summary>Why a meeting-notes session ended — surfaced honestly to the user.</summary>
public enum MeetingEndReason
{
    /// <summary>The user (or the model on the user's behalf) called meeting_stop.</summary>
    Stopped,
    /// <summary>The 3-hour hard bound was hit; capture auto-stopped and the user is notified.</summary>
    AutoStopped,
    /// <summary>The microphone vanished mid-session (device unplugged) — the session ended cleanly.</summary>
    MicLost,
    /// <summary>The local STT model became unavailable mid-session — the session ended cleanly.</summary>
    ModelMissing,
}

/// <summary>One transcribed line, tagged with its speaker hint and the elapsed time it began at.</summary>
public sealed record MeetingTranscriptLine(MeetingSpeaker Speaker, string Text, TimeSpan At)
{
    /// <summary>The display label — "Me" for the mic, "Them" for system audio.</summary>
    public string Label => Speaker == MeetingSpeaker.Me ? "Me" : "Them";

    /// <summary>The full rendered line, e.g. "Me: let's ship it".</summary>
    public string Rendered => $"{Label}: {Text}";
}

/// <summary>A point-in-time view of the running session for the live board (meeting_live).</summary>
public sealed record MeetingLiveSnapshot(bool Running, TimeSpan Elapsed, IReadOnlyList<MeetingTranscriptLine> Lines);

/// <summary>The locally-built structured recap produced on stop. No LLM — pure template.</summary>
public sealed record MeetingRecap(
    TimeSpan Duration,
    IReadOnlyList<string> Participants,
    IReadOnlyList<string> Topics,
    IReadOnlyList<string> ActionItems,
    IReadOnlyList<MeetingTranscriptLine> Lines,
    string TranscriptText,
    string RecapText)
{
    public int LineCount => Lines.Count;
}

// ── Pure chunk math ─────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Pure math for slicing the two PCM streams into decode-sized chunks. 16 kHz mono PCM16 ⇒ 32000 bytes/sec.
/// A chunk is cut every <see cref="DefaultChunkSeconds"/> (or on stop); anything below <see cref="MinDecodeBytes"/>
/// (200 ms — the LocalSttService floor that avoids the native decoder's near-empty SEH fault) is not worth
/// decoding. The per-source buffer is capped at <see cref="MaxBufferBytes"/> (&lt; the recognizer's own 30 s cap).
/// </summary>
public static class MeetingChunker
{
    public const int SampleRate = 16_000;
    public const int BytesPerSample = 2;              // PCM16 mono
    public const int BytesPerSecond = SampleRate * BytesPerSample; // 32000

    /// <summary>How often a chunk is cut for live transcription (also the live-board cadence floor).</summary>
    public const int DefaultChunkSeconds = 20;

    /// <summary>Upper bound on one chunk so a decode never approaches the recognizer's internal 30 s cap.</summary>
    public const int MaxChunkSeconds = 28;

    /// <summary>200 ms — below this we don't decode (matches LocalSttService's own floor).</summary>
    public const int MinDecodeBytes = BytesPerSecond / 5;

    /// <summary>Per-source buffer capacity in bytes (headroom above one chunk before a forced cut).</summary>
    public const int MaxBufferBytes = MaxChunkSeconds * BytesPerSecond;

    /// <summary>Bytes that make up <paramref name="seconds"/> of audio.</summary>
    public static int ChunkBytes(int seconds) => Math.Max(1, seconds) * BytesPerSecond;

    /// <summary>True once the buffer holds a full chunk and should be cut.</summary>
    public static bool IsChunkReady(int bufferedBytes, int chunkBytes) => bufferedBytes >= chunkBytes;

    /// <summary>True when there is at least the 200 ms floor of audio worth decoding.</summary>
    public static bool HasDecodableAudio(int bufferedBytes) => bufferedBytes >= MinDecodeBytes;

    /// <summary>Milliseconds represented by <paramref name="bytes"/> of 16 kHz mono PCM16.</summary>
    public static long BytesToMs(int bytes) => (long)bytes * 1000 / BytesPerSecond;
}

// ── Pure interleaving ───────────────────────────────────────────────────────────────────────────────

/// <summary>Pure ordering of interleaved "Me"/"Them" lines by capture time (stable on ties).</summary>
public static class MeetingInterleave
{
    /// <summary>
    /// Returns the lines ordered by their <see cref="MeetingTranscriptLine.At"/> start time. Stable: two lines
    /// that began at the same elapsed offset keep their insertion order, so a same-instant Me/Them pair reads in
    /// arrival order rather than flipping non-deterministically.
    /// </summary>
    public static IReadOnlyList<MeetingTranscriptLine> Order(IEnumerable<MeetingTranscriptLine> lines)
        => lines.OrderBy(l => l.At).ToList();
}

// ── Pure recap template ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Builds a structured recap from the interleaved transcript — PURE, no LLM, no I/O. Sections: duration,
/// participants-hint (who was heard), topic openers (the first line after each conversational gap), and action
/// items (lines that read like a commitment/task via an imperative-verb + cue-phrase heuristic). Unit-tested
/// exhaustively in <c>MeetingRecapBuilderTests</c>.
/// </summary>
public static class MeetingRecapBuilder
{
    /// <summary>A pause longer than this between consecutive lines starts a new "topic" for the openers list.</summary>
    public static readonly TimeSpan TopicGap = TimeSpan.FromSeconds(45);

    // Imperative verbs that, when a sentence STARTS with them, mark it as an action item.
    private static readonly HashSet<string> ImperativeVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "send", "email", "schedule", "call", "review", "check", "update", "create", "add", "remove",
        "fix", "write", "prepare", "share", "follow", "ping", "set", "book", "draft", "finalize",
        "confirm", "ensure", "assign", "complete", "finish", "start", "plan", "organize", "contact",
        "forward", "submit", "deploy", "test", "investigate", "research", "discuss", "revisit", "sync",
        "reach", "loop", "circle", "sign", "upload", "download", "merge", "publish", "remember",
    };

    // Cue phrases anywhere in a sentence that also mark a commitment/task.
    private static readonly string[] CuePhrases =
    {
        "i'll ", "i will ", "we'll ", "we will ", "we need to ", "i need to ", "you need to ",
        "let's ", "let us ", "make sure ", "don't forget ", "do not forget ", "action item",
        "to-do", "todo", "to do:", "follow up", "follow-up", "next step", "we should ", "i should ",
        "you should ", "needs to be ", "has to be ", "make a note",
    };

    /// <summary>Builds the recap. Safe on an empty transcript (returns a minimal recap).</summary>
    public static MeetingRecap Build(IReadOnlyList<MeetingTranscriptLine> lines, TimeSpan duration)
    {
        lines ??= Array.Empty<MeetingTranscriptLine>();
        var ordered = MeetingInterleave.Order(lines);

        var participants = Participants(ordered);
        var topics = TopicOpeners(ordered, TopicGap);
        var actions = ActionItems(ordered);
        string transcriptText = string.Join("\n", ordered.Select(l => l.Rendered));
        string recapText = RenderRecapText(duration, participants, topics, actions, ordered.Count);

        return new MeetingRecap(duration, participants, topics, actions, ordered, transcriptText, recapText);
    }

    /// <summary>The participants hint — which sides were actually heard.</summary>
    public static IReadOnlyList<string> Participants(IReadOnlyList<MeetingTranscriptLine> lines)
    {
        var result = new List<string>();
        if (lines.Any(l => l.Speaker == MeetingSpeaker.Me)) result.Add("You (microphone)");
        if (lines.Any(l => l.Speaker == MeetingSpeaker.Them)) result.Add("Others (system audio)");
        return result;
    }

    /// <summary>The first line of each topic segment — a new segment starts after a gap &gt; <paramref name="gap"/>.</summary>
    public static IReadOnlyList<string> TopicOpeners(IReadOnlyList<MeetingTranscriptLine> lines, TimeSpan gap)
    {
        var openers = new List<string>();
        TimeSpan? prevAt = null;
        foreach (var line in lines)
        {
            if (prevAt is null || line.At - prevAt.Value > gap)
                openers.Add(FirstSentence(line.Text));
            prevAt = line.At;
        }
        return openers;
    }

    /// <summary>Every sentence across the transcript that reads like a task/commitment.</summary>
    public static IReadOnlyList<string> ActionItems(IReadOnlyList<MeetingTranscriptLine> lines)
    {
        var items = new List<string>();
        foreach (var line in lines)
        {
            foreach (string sentence in SplitSentences(line.Text))
            {
                if (LooksLikeActionItem(sentence))
                {
                    string clean = Clean(sentence);
                    if (clean.Length > 0) items.Add($"{line.Label}: {clean}");
                }
            }
        }
        return items;
    }

    /// <summary>Heuristic: a sentence is an action item if it opens with an imperative verb or carries a cue phrase.</summary>
    public static bool LooksLikeActionItem(string sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence)) return false;
        string s = sentence.Trim();
        string lower = s.ToLowerInvariant();

        foreach (string cue in CuePhrases)
            if (lower.Contains(cue, StringComparison.Ordinal)) return true;

        // First word (strip leading non-letters) → imperative verb?
        int i = 0;
        while (i < s.Length && !char.IsLetter(s[i])) i++;
        int j = i;
        while (j < s.Length && (char.IsLetter(s[j]) || s[j] == '\'')) j++;
        if (j > i)
        {
            string first = s[i..j];
            if (ImperativeVerbs.Contains(first)) return true;
        }
        return false;
    }

    // ── Text helpers ─────────────────────────────────────────────────────────

    /// <summary>Splits a line into sentences on . ! ? boundaries (keeps it simple; robust to no punctuation).</summary>
    public static IReadOnlyList<string> SplitSentences(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var sb = new StringBuilder();
        foreach (char c in text)
        {
            sb.Append(c);
            if (c is '.' or '!' or '?')
            {
                string s = sb.ToString().Trim();
                if (s.Length > 0) result.Add(s);
                sb.Clear();
            }
        }
        string tail = sb.ToString().Trim();
        if (tail.Length > 0) result.Add(tail);
        return result;
    }

    private static string FirstSentence(string text)
    {
        var sentences = SplitSentences(text);
        string s = sentences.Count > 0 ? sentences[0] : text.Trim();
        return Clean(s, max: 120);
    }

    private static string Clean(string s, int max = 200)
    {
        string t = s.Trim().TrimEnd('.', ' ');
        t = string.Join(' ', t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (t.Length == 0) return t;
        t = char.ToUpperInvariant(t[0]) + t[1..];
        return t.Length <= max ? t : t[..max].TrimEnd() + "…";
    }

    private static string RenderRecapText(
        TimeSpan duration, IReadOnlyList<string> participants,
        IReadOnlyList<string> topics, IReadOnlyList<string> actions, int lineCount)
    {
        var sb = new StringBuilder();
        sb.Append("Meeting recap\n");
        sb.Append($"Duration: {FormatDuration(duration)}\n");
        sb.Append($"Participants: {(participants.Count > 0 ? string.Join(", ", participants) : "—")}\n");
        sb.Append($"Lines captured: {lineCount}\n\n");

        sb.Append("Topics:\n");
        if (topics.Count == 0) sb.Append("  —\n");
        else foreach (string t in topics) sb.Append($"  • {t}\n");

        sb.Append("\nAction items:\n");
        if (actions.Count == 0) sb.Append("  —\n");
        else foreach (string a in actions) sb.Append($"  • {a}\n");

        return sb.ToString();
    }

    /// <summary>Human duration: "1h 05m", "12m 30s", "0:45".</summary>
    public static string FormatDuration(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        if (d.TotalHours >= 1) return $"{(int)d.TotalHours}h {d.Minutes:00}m";
        if (d.TotalMinutes >= 1) return $"{d.Minutes}m {d.Seconds:00}s";
        return $"0:{d.Seconds:00}";
    }

    /// <summary>Compact mm:ss / h:mm:ss clock for the live board's elapsed readout.</summary>
    public static string FormatClock(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        return d.TotalHours >= 1
            ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}"
            : $"{d.Minutes}:{d.Seconds:00}";
    }
}

// ── The session state machine ───────────────────────────────────────────────────────────────────────

/// <summary>
/// Orchestrates ONE fully-local meeting-notes session over two <see cref="IAudioCapture"/> seams (mic = "Me",
/// system-loopback = "Them") and a decode delegate. Buffers each stream in memory, cuts ~20 s chunks (or on a
/// timer tick / on stop), decodes them on-device, tags each line with its speaker + elapsed offset, and streams
/// a live snapshot out. Ends cleanly on explicit stop, the 3-hour bound, mic loss, or model loss — dropping all
/// PCM after decode (never to disk) and never logging transcript content.
///
/// <para><b>Testability.</b> All time comes from an injected clock; the periodic tick is drivable from tests
/// (<see cref="TickForTestAsync"/>); captures are fakes. <see cref="Completion"/> fires exactly once with the
/// recap regardless of who ended the session.</para>
/// </summary>
public sealed class MeetingNotesSession : IAsyncDisposable
{
    private readonly IAudioCapture _mic;
    private readonly IAudioCapture _system;
    private readonly Func<byte[], int, CancellationToken, Task<string>> _decodeAsync;
    private readonly Action<MeetingLiveSnapshot>? _onUpdate;
    private readonly Func<DateTime> _now;
    private readonly TimeSpan _maxDuration;
    private readonly int _chunkBytes;

    private readonly object _gate = new();
    private readonly SourceBuffer _micBuf = new(MeetingSpeaker.Me);
    private readonly SourceBuffer _sysBuf = new(MeetingSpeaker.Them);
    private readonly List<MeetingTranscriptLine> _lines = new();
    private readonly System.Threading.Channels.Channel<PendingChunk> _chunks =
        System.Threading.Channels.Channel.CreateUnbounded<PendingChunk>();
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<MeetingRecap> _endedTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DateTime _startedUtc;
    private DateTime _endedUtc;
    private bool _started;
    private bool _terminated;
    private MeetingEndReason _reason = MeetingEndReason.Stopped;
    private Task? _pump;
    private System.Threading.Timer? _timer;
    private Task<MeetingRecap>? _stopTask;

    public MeetingNotesSession(
        IAudioCapture mic,
        IAudioCapture system,
        Func<byte[], int, CancellationToken, Task<string>> decodeAsync,
        Action<MeetingLiveSnapshot>? onUpdate = null,
        Func<DateTime>? now = null,
        TimeSpan? maxDuration = null,
        int chunkSeconds = MeetingChunker.DefaultChunkSeconds)
    {
        _mic = mic ?? throw new ArgumentNullException(nameof(mic));
        _system = system ?? throw new ArgumentNullException(nameof(system));
        _decodeAsync = decodeAsync ?? throw new ArgumentNullException(nameof(decodeAsync));
        _onUpdate = onUpdate;
        _now = now ?? (() => DateTime.UtcNow);
        _maxDuration = maxDuration is { } m && m > TimeSpan.Zero ? m : TimeSpan.FromHours(3);
        int cs = Math.Clamp(chunkSeconds, 1, MeetingChunker.MaxChunkSeconds);
        _chunkBytes = MeetingChunker.ChunkBytes(cs);
    }

    /// <summary>UTC instant capture began (valid after <see cref="Start"/>).</summary>
    public DateTime StartedUtc { get { lock (_gate) return _startedUtc; } }

    /// <summary>UTC instant capture ended (valid after termination).</summary>
    public DateTime EndedUtc { get { lock (_gate) return _endedUtc; } }

    /// <summary>Why the session ended (valid after termination).</summary>
    public MeetingEndReason EndReason { get { lock (_gate) return _reason; } }

    /// <summary>True while capturing.</summary>
    public bool IsRunning { get { lock (_gate) return _started && !_terminated; } }

    /// <summary>Completes exactly once, with the recap, whenever the session ends (any reason).</summary>
    public Task<MeetingRecap> Completion => _endedTcs.Task;

    /// <summary>
    /// Starts capture. Returns false if already started, or if the microphone could not be opened (a meeting
    /// needs the mic — the "Me" side; system audio is optional). On mic-open failure the session is torn down.
    /// </summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_started) return false;
            _started = true;
            _startedUtc = _now();
        }

        _mic.AudioChunkAvailable += OnMicAudio;
        _mic.CaptureLost += OnMicLost;
        _system.AudioChunkAvailable += OnSystemAudio;
        _system.CaptureLost += OnSystemLost;

        _pump = Task.Run(PumpAsync);

        try
        {
            _mic.Start();
        }
        catch (Exception ex)
        {
            Logger.Log($"[Meeting] microphone failed to open: {ex.Message} — aborting session");
            Unsubscribe();
            lock (_gate) { _terminated = true; }
            try { _chunks.Writer.TryComplete(); } catch { }
            _endedTcs.TrySetResult(MeetingRecapBuilder.Build(Array.Empty<MeetingTranscriptLine>(), TimeSpan.Zero));
            return false;
        }

        // System audio is best-effort: a machine with nothing playing (or no loopback endpoint) still records
        // the user's own side. A failure here must NEVER abort the meeting.
        try { _system.Start(); }
        catch (Exception ex) { Logger.Log($"[Meeting] system-audio loopback unavailable ({ex.Message}) — capturing mic only"); }

        int chunkMs = (int)MeetingChunker.BytesToMs(_chunkBytes);
        _timer = new System.Threading.Timer(_ => OnTimer(), null, chunkMs, chunkMs);

        Logger.Log($"[Meeting] session started — chunk ~{chunkMs / 1000}s, auto-stop {_maxDuration.TotalHours:0.#}h");
        return true;
    }

    /// <summary>Stops the session (explicit user/model stop) and returns the recap.</summary>
    public Task<MeetingRecap> StopAsync() => StopAsync(MeetingEndReason.Stopped);

    internal Task<MeetingRecap> StopAsync(MeetingEndReason reason)
    {
        lock (_gate)
        {
            if (_stopTask is not null) return _stopTask;
            _terminated = true;
            _reason = reason;
            _endedUtc = _now();
            _stopTask = FinishAsync();
        }
        return _stopTask;
    }

    /// <summary>Live snapshot for the meeting_live board source. Interleaved, elapsed clock, running flag.</summary>
    public MeetingLiveSnapshot CurrentSnapshot()
    {
        lock (_gate) return SnapshotLocked();
    }

    // ── Audio ingress ────────────────────────────────────────────────────────

    private void OnMicAudio(byte[] pcm16) => Ingest(_micBuf, pcm16);
    private void OnSystemAudio(byte[] pcm16) => Ingest(_sysBuf, pcm16);

    private void Ingest(SourceBuffer sb, byte[] pcm16)
    {
        if (pcm16 is not { Length: > 0 }) return;
        PendingChunk? ready = null;
        lock (_gate)
        {
            if (_terminated || !_started) return;
            if (sb.Count == 0) sb.ChunkStart = ElapsedLocked();
            sb.Append(pcm16);
            if (MeetingChunker.IsChunkReady(sb.Count, _chunkBytes))
                ready = sb.Cut();
        }
        if (ready is { } chunk) _chunks.Writer.TryWrite(chunk);
    }

    private void OnMicLost()
    {
        Logger.Log("[Meeting] microphone lost mid-session — ending cleanly");
        _ = StopAsync(MeetingEndReason.MicLost);
    }

    private void OnSystemLost()
    {
        // System audio dropping (output device changed) is not fatal — keep recording the mic side.
        Logger.Log("[Meeting] system-audio loopback stopped mid-session — continuing with microphone only");
        try { _system.Stop(); } catch { }
    }

    // ── Periodic tick: auto-stop + partial flush ─────────────────────────────

    private void OnTimer()
    {
        if (IsRunning is false) return;
        if (ElapsedNow() >= _maxDuration)
        {
            Logger.Log("[Meeting] 3-hour bound reached — auto-stopping");
            _ = StopAsync(MeetingEndReason.AutoStopped);
            return;
        }
        FlushPartials();
    }

    /// <summary>Cuts any partial buffer that has crossed the decode floor so live notes keep flowing.</summary>
    private void FlushPartials()
    {
        var cuts = new List<PendingChunk>(2);
        lock (_gate)
        {
            if (_terminated || !_started) return;
            if (MeetingChunker.HasDecodableAudio(_micBuf.Count)) cuts.Add(_micBuf.Cut());
            if (MeetingChunker.HasDecodableAudio(_sysBuf.Count)) cuts.Add(_sysBuf.Cut());
        }
        foreach (var c in cuts) _chunks.Writer.TryWrite(c);
    }

    /// <summary>
    /// Test seam: runs one periodic tick synchronously and, if the elapsed clock has passed the bound, ends the
    /// session and awaits the recap. Returns true when the tick auto-stopped the session.
    /// </summary>
    internal async Task<bool> TickForTestAsync()
    {
        if (IsRunning is false) return false;
        if (ElapsedNow() >= _maxDuration)
        {
            await StopAsync(MeetingEndReason.AutoStopped).ConfigureAwait(false);
            return true;
        }
        FlushPartials();
        return false;
    }

    // ── Decode pump ──────────────────────────────────────────────────────────

    private async Task PumpAsync()
    {
        try
        {
            while (await _chunks.Reader.WaitToReadAsync().ConfigureAwait(false))
                while (_chunks.Reader.TryRead(out var chunk))
                    await ProcessChunkAsync(chunk).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Log($"[Meeting] decode pump error: {ex.Message}");
        }
    }

    private async Task ProcessChunkAsync(PendingChunk chunk)
    {
        string text;
        try
        {
            text = await _decodeAsync(chunk.Pcm, chunk.Count, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (ModelNotInstalledException ex)
        {
            Logger.Log($"[Meeting] STT model unavailable — ending session ({ex.Message})");
            _ = StopAsync(MeetingEndReason.ModelMissing);
            return;
        }
        catch (Exception ex)
        {
            // A single bad chunk must not kill the session — log the size only, drop it, keep going.
            Logger.Log($"[Meeting] chunk decode failed ({MeetingChunker.BytesToMs(chunk.Count)}ms): {ex.Message}");
            return;
        }

        text = (text ?? string.Empty).Trim();
        if (text.Length == 0) return;

        MeetingLiveSnapshot snap;
        lock (_gate)
        {
            _lines.Add(new MeetingTranscriptLine(chunk.Speaker, text, chunk.At));
            snap = SnapshotLocked();
        }
        Logger.Log($"[Meeting] +1 {chunk.Speaker} line ({MeetingChunker.BytesToMs(chunk.Count)}ms audio); {snap.Lines.Count} lines total");
        try { _onUpdate?.Invoke(snap); } catch (Exception ex) { Logger.Log($"[Meeting] live-update handler threw: {ex.Message}"); }
    }

    // ── Termination ──────────────────────────────────────────────────────────

    private async Task<MeetingRecap> FinishAsync()
    {
        try { _timer?.Dispose(); } catch { }
        _timer = null;
        Unsubscribe();
        try { _mic.Stop(); } catch { }
        try { _system.Stop(); } catch { }

        // Cut whatever remains in each buffer (the tail since the last tick) so nothing spoken is lost.
        var finals = new List<PendingChunk>(2);
        lock (_gate)
        {
            if (_micBuf.Count > 0) finals.Add(_micBuf.Cut());
            if (_sysBuf.Count > 0) finals.Add(_sysBuf.Cut());
        }
        foreach (var c in finals) _chunks.Writer.TryWrite(c);
        _chunks.Writer.TryComplete();

        if (_pump is not null)
        {
            try { await _pump.ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log($"[Meeting] pump drain error: {ex.Message}"); }
        }

        MeetingRecap recap;
        TimeSpan duration;
        lock (_gate)
        {
            duration = _endedUtc - _startedUtc;
            if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
            recap = MeetingRecapBuilder.Build(MeetingInterleave.Order(_lines), duration);
        }

        Logger.Log($"[Meeting] session ended ({_reason}); {(int)duration.TotalSeconds}s, " +
                   $"{recap.LineCount} lines, {recap.ActionItems.Count} action item(s)");
        _endedTcs.TrySetResult(recap);
        return recap;
    }

    private void Unsubscribe()
    {
        try { _mic.AudioChunkAvailable -= OnMicAudio; } catch { }
        try { _mic.CaptureLost -= OnMicLost; } catch { }
        try { _system.AudioChunkAvailable -= OnSystemAudio; } catch { }
        try { _system.CaptureLost -= OnSystemLost; } catch { }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private MeetingLiveSnapshot SnapshotLocked()
        => new(_started && !_terminated, ElapsedLocked(), MeetingInterleave.Order(_lines));

    private TimeSpan ElapsedNow() { lock (_gate) return ElapsedLocked(); }

    private TimeSpan ElapsedLocked()
    {
        if (!_started) return TimeSpan.Zero;
        DateTime end = _terminated ? _endedUtc : _now();
        TimeSpan e = end - _startedUtc;
        return e < TimeSpan.Zero ? TimeSpan.Zero : e;
    }

    public async ValueTask DisposeAsync()
    {
        // Hard teardown: cancel in-flight decode, complete the channel, await the pump, release the clock.
        try { await StopAsync(MeetingEndReason.Stopped).ConfigureAwait(false); } catch { }
        try { _cts.Cancel(); } catch { }
        try { _cts.Dispose(); } catch { }
        try { _timer?.Dispose(); } catch { }
    }

    // ── Per-source in-memory PCM buffer ──────────────────────────────────────

    private sealed class SourceBuffer
    {
        public readonly MeetingSpeaker Speaker;
        private byte[] _buf = new byte[MeetingChunker.MaxBufferBytes];
        public int Count;
        public TimeSpan ChunkStart;
        private bool _capWarned;

        public SourceBuffer(MeetingSpeaker speaker) => Speaker = speaker;

        /// <summary>Appends PCM, truncating anything past the buffer cap (a forced cut always precedes this).</summary>
        public void Append(byte[] pcm16)
        {
            int space = _buf.Length - Count;
            if (space <= 0)
            {
                if (!_capWarned) { Logger.Log($"[Meeting] {Speaker} buffer cap hit — truncating until next cut"); _capWarned = true; }
                return;
            }
            int take = Math.Min(pcm16.Length, space);
            Buffer.BlockCopy(pcm16, 0, _buf, Count, take);
            Count += take;
        }

        /// <summary>Cuts the accumulated audio into a chunk and resets the buffer.</summary>
        public PendingChunk Cut()
        {
            var pcm = new byte[Count];
            Buffer.BlockCopy(_buf, 0, pcm, 0, Count);
            var chunk = new PendingChunk(Speaker, pcm, Count, ChunkStart);
            Count = 0;
            _capWarned = false;
            return chunk;
        }
    }

    private readonly record struct PendingChunk(MeetingSpeaker Speaker, byte[] Pcm, int Count, TimeSpan At);
}

// ── Controller: App-layer lifecycle glue ────────────────────────────────────────────────────────────

/// <summary>Outcome of a meeting_start attempt — the tool turns each into an honest sentence.</summary>
public enum MeetingStartOutcome
{
    Started,
    AlreadyRunning,
    ModelMissing,
    CaptureFailed,
}

/// <summary>
/// The on-device, buffer-decode STT capability meeting notes needs: turn ONE chunk of captured PCM16 (from
/// EITHER the microphone "Me" stream or the system-loopback "Them" stream) into text, on demand, synchronously
/// with the call. This is deliberately narrower than <see cref="ISttProvider"/> (the app's general streaming STT
/// contract): meeting notes decodes BOTH capture streams through the SAME call, which rules out engines that own
/// their own microphone capture end-to-end — <c>WindowsSttService</c>'s <c>SendAudioAsync</c> is a documented
/// no-op because the WinRT recognizer listens to the system mic directly and cannot be fed an arbitrary buffer,
/// let alone the OTHER side's system audio. <see cref="LocalSttService"/> (Parakeet) is the only engine in this
/// codebase that offers true buffer-decode today; this interface exists so <see cref="MeetingNotesController"/>
/// depends on the CAPABILITY rather than that concrete type, so a future buffer-decodable engine can be swapped
/// in — or a shared instance injected — without touching the controller again.
/// </summary>
public interface IMeetingSttEngine
{
    /// <summary>True when the engine's model is present on disk and ready to decode right now.</summary>
    bool IsInstalled { get; }

    /// <summary>Decodes one chunk. Mirrors <see cref="LocalSttService.DecodeAsync"/>'s contract/floors.</summary>
    Task<string> DecodeAsync(byte[] pcm16, int count, CancellationToken ct);

    /// <summary>Best-effort background warm-up; never triggers a download. Safe to fire-and-forget.</summary>
    Task PrewarmAsync(CancellationToken ct);
}

/// <summary>Adapts the shared/owned Parakeet <see cref="LocalSttService"/> to <see cref="IMeetingSttEngine"/>.</summary>
public sealed class LocalSttMeetingEngine : IMeetingSttEngine
{
    private readonly LocalSttService _stt;

    public LocalSttMeetingEngine(LocalSttService stt) => _stt = stt ?? throw new ArgumentNullException(nameof(stt));

    public bool IsInstalled => LocalSttService.IsModelInstalled;

    public async Task<string> DecodeAsync(byte[] pcm16, int count, CancellationToken ct) =>
        (await _stt.DecodeAsync(pcm16, count, ct, quiet: true).ConfigureAwait(false)).Transcript;

    public Task PrewarmAsync(CancellationToken ct) => _stt.PrewarmAsync(ct);
}

/// <summary>
/// Owns the single active <see cref="MeetingNotesSession"/> and everything AROUND it: constructs the two real
/// captures, resolves the on-device decode engine, persists the recap to <see cref="MeetingStore"/> on end
/// (for EVERY end reason — explicit, auto-stop, mic-loss, model-loss), and hands the recap board to the render
/// callback. Keeping this glue OUT of the session (and out of CompanionManager) means all session STATE lives in
/// <see cref="MeetingNotesSession"/>; this class only wires it to the app.
/// </summary>
public sealed class MeetingNotesController
{
    private readonly Func<IAudioCapture> _micFactory;
    private readonly Func<IAudioCapture> _systemFactory;
    private readonly Func<IMeetingSttEngine?> _sharedStt;
    private readonly MeetingStore _store;
    private readonly Func<int> _retentionDays;
    private readonly TimeSpan _maxDuration;
    private readonly Func<DateTime> _now;
    private readonly Action<MeetingRecap> _showRecap;
    private readonly Axon.Core.AmbientLog? _ambient;

    private readonly object _lock = new();
    private MeetingNotesSession? _current;
    private IMeetingSttEngine? _ownedEngine;   // only created when no shared engine exists (Windows/AssemblyAI voice users)

    public MeetingNotesController(
        Func<IAudioCapture> micFactory,
        Func<IAudioCapture> systemFactory,
        Func<IMeetingSttEngine?> sharedStt,
        MeetingStore store,
        Func<int> retentionDays,
        TimeSpan maxDuration,
        Action<MeetingRecap> showRecap,
        Func<DateTime>? now = null,
        Axon.Core.AmbientLog? ambient = null)
    {
        _micFactory = micFactory ?? throw new ArgumentNullException(nameof(micFactory));
        _systemFactory = systemFactory ?? throw new ArgumentNullException(nameof(systemFactory));
        _sharedStt = sharedStt ?? throw new ArgumentNullException(nameof(sharedStt));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _retentionDays = retentionDays ?? (() => MeetingStore.DefaultRetentionDays);
        _maxDuration = maxDuration > TimeSpan.Zero ? maxDuration : TimeSpan.FromHours(3);
        _showRecap = showRecap ?? (_ => { });
        _now = now ?? (() => DateTime.UtcNow);
        _ambient = ambient;
    }

    /// <summary>True while a session is capturing.</summary>
    public bool IsRunning { get { lock (_lock) return _current is { } s && s.IsRunning; } }

    /// <summary>Live snapshot for meeting_live, or null when nothing is running.</summary>
    public MeetingLiveSnapshot? Snapshot()
    {
        MeetingNotesSession? s;
        lock (_lock) s = _current;
        return s is { } && s.IsRunning ? s.CurrentSnapshot() : null;
    }

    /// <summary>
    /// Starts a session. Never auto-starts — only ever called from the meeting_start tool. Degrades honestly
    /// (<see cref="MeetingStartOutcome.ModelMissing"/>) when no <see cref="IMeetingSttEngine"/> is available —
    /// e.g. the active voice provider is Windows built-in speech or AssemblyAI (neither can buffer-decode
    /// meeting audio; see <see cref="IMeetingSttEngine"/>'s doc comment) AND the owned Parakeet fallback's
    /// model isn't installed yet, so there is genuinely no on-device engine to transcribe with.
    /// </summary>
    public Task<MeetingStartOutcome> StartAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_current is { } cur && cur.IsRunning)
                return Task.FromResult(MeetingStartOutcome.AlreadyRunning);
        }

        IMeetingSttEngine engine = ResolveEngine();
        if (!engine.IsInstalled)
            return Task.FromResult(MeetingStartOutcome.ModelMissing);

        IAudioCapture mic = _micFactory();
        IAudioCapture system = _systemFactory();
        var session = new MeetingNotesSession(
            mic, system,
            decodeAsync: (pcm, n, tok) => engine.DecodeAsync(pcm, n, tok),
            onUpdate: null, // the board pulls live state through the meeting_live source (no push needed)
            now: _now,
            maxDuration: _maxDuration);

        if (!session.Start())
            return Task.FromResult(MeetingStartOutcome.CaptureFailed);

        lock (_lock) { _current = session; }
        _ = ObserveEndAsync(session);

        // Warm the engine so the first chunk doesn't pay the cold-load inside the session.
        _ = engine.PrewarmAsync(ct);
        return Task.FromResult(MeetingStartOutcome.Started);
    }

    /// <summary>
    /// Resolves the engine to decode with: whatever the app hands in via <c>sharedStt</c> (e.g. the interactive
    /// voice loop's Parakeet instance when SttProvider="local") if it is a buffer-decode-capable engine, else an
    /// OWNED Parakeet instance meeting notes lazily constructs for itself — this is how a Windows-built-in-voice
    /// or AssemblyAI user (the free/lightweight DEFAULT) still gets fully-local meeting transcription without
    /// their interactive voice path ever touching Parakeet.
    /// </summary>
    private IMeetingSttEngine ResolveEngine() =>
        _sharedStt() ?? (_ownedEngine ??= new LocalSttMeetingEngine(new LocalSttService()));

    /// <summary>
    /// Stops the running session and returns its recap (null if nothing was running). Persistence + the recap
    /// board are driven by <see cref="ObserveEndAsync"/> so they happen for auto-stop / mic-loss too.
    /// </summary>
    public async Task<MeetingRecap?> StopAsync(CancellationToken ct = default)
    {
        MeetingNotesSession? session;
        lock (_lock) session = _current;
        if (session is null) return null;
        return await session.StopAsync().ConfigureAwait(false);
    }

    /// <summary>Watches ONE session to its end and does the end-of-session work exactly once for any reason.</summary>
    private async Task ObserveEndAsync(MeetingNotesSession session)
    {
        MeetingRecap recap;
        try { recap = await session.Completion.ConfigureAwait(false); }
        catch (Exception ex) { Logger.Log($"[Meeting] session completion faulted: {ex.Message}"); return; }

        lock (_lock) { if (ReferenceEquals(_current, session)) _current = null; }

        // Persist (retention-bounded). A capture that produced no lines is not worth persisting.
        if (recap.LineCount > 0)
        {
            try
            {
                string title = BuildTitle(session.StartedUtc);
                await _store.AddAsync(
                    title, session.StartedUtc, session.EndedUtc,
                    (int)recap.Duration.TotalSeconds, recap.TranscriptText, recap.RecapText,
                    _retentionDays()).ConfigureAwait(false);
                Logger.Log($"[Meeting] recap saved ({recap.LineCount} lines, {recap.ActionItems.Count} action items)");
            }
            catch (Exception ex) { Logger.Log($"[Meeting] persist failed: {ex.Message}"); }

            // Land a content-free breadcrumb in the ambient log (the SAME sink watcher trips and missed
            // reminders already use) so the away-recap can include "you had a meeting" — never transcript
            // content, just when it started and how long it ran. Gated on LineCount like persistence above:
            // a capture with nothing said isn't worth a breadcrumb either.
            try { _ambient?.Add(BuildAmbientEntry(session.StartedUtc, recap.Duration)); }
            catch (Exception ex) { Logger.Log($"[Meeting] ambient-log append failed: {ex.Message}"); }
        }
        else
        {
            Logger.Log("[Meeting] session captured no speech — nothing persisted");
        }

        try { _showRecap(recap); } catch (Exception ex) { Logger.Log($"[Meeting] recap-board hand-off threw: {ex.Message}"); }
    }

    private static string BuildTitle(DateTime startedUtc)
        => "Meeting notes — " + startedUtc.ToLocalTime().ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>PURE: the away-recap-facing ambient-log line — "Meeting notes: &lt;when&gt; (&lt;duration&gt;)".</summary>
    internal static string BuildAmbientEntry(DateTime startedUtc, TimeSpan duration) =>
        $"Meeting notes: {startedUtc.ToLocalTime().ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)} " +
        $"({MeetingRecapBuilder.FormatDuration(duration)})";
}
