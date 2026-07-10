using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using Axon.Core;
using ICSharpCode.SharpZipLib.BZip2;
using NAudio.Wave;
using SherpaOnnx;

namespace Axon.Perception;

/// <summary>
/// Higher-quality fully-offline neural TTS using the Kokoro ONNX model (sherpa-onnx 1.13.2 OfflineTts API),
/// downloaded once (~99 MB int8) from the official sherpa-onnx GitHub release. Higher quality than Piper
/// at a comparable synthesis speed on CPU (Kokoro is rated among the best open-source English voices).
///
/// <para><b>Model lifecycle.</b> The voice model downloads ONCE from the official sherpa-onnx
/// "tts-models" GitHub release into <c>%APPDATA%\Axon\tts\&lt;model&gt;</c> on first use — the same
/// auto-install and atomic-rename pattern as <see cref="LocalTtsService"/>. The engine loads lazily and
/// is reused across turns.</para>
///
/// <para><b>Synthesis and low-latency playback.</b> Kokoro synthesizes via
/// <c>GenerateWithCallback</c> which fires a per-chunk callback as audio is produced.
/// The first callback batch is enqueued immediately and playback starts right away —
/// so first audio arrives well under 700 ms on typical CPU for a short-to-medium reply.
/// Subsequent chunks are enqueued into the same <see cref="BufferedWaveProvider"/> while
/// the device is already playing.</para>
///
/// <para><b>Speaker selection.</b> Kokoro is multi-speaker (11 US/UK voices). Speaker 3 ("af_sarah")
/// is the default — a warm, natural American-English female voice that is highly rated for conversational
/// use. Override via <see cref="SpeakerId"/> or <see cref="AppSettings.KokoroSpeakerId"/>.
/// Full table: 0=af, 1=af_bella, 2=af_nicole, 3=af_sarah (DEFAULT), 4=af_sky,
/// 5=am_adam, 6=am_michael, 7=bf_emma, 8=bf_isabella, 9=bm_george, 10=bm_lewis.</para>
/// </summary>
public sealed class KokoroTtsService : ITtsProvider, IWavTts
{
    // ── Constants ──────────────────────────────────────────────────────────────────────────────────

    // int8-quantized English-only model: ~99 MB download (vs ~305 MB fp32), same 11 speakers.
    // To switch to fp32, change both constants to "kokoro-en-v0_19" and update the URL accordingly.
    internal const string ModelName = "kokoro-int8-en-v0_19";

    // Pinned release URL — same release tag as LocalTtsService's Piper models.
    internal const string ModelDownloadUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-int8-en-v0_19.tar.bz2";

    /// <summary>
    /// Pinned SHA-256 of the archive at <see cref="ModelDownloadUrl"/> (hex, lowercase; ~99 MB tar.bz2).
    /// PLACEHOLDER — not yet computed against a verified download; FILL IN BEFORE SHIPPING. Until this is a
    /// real 64-hex-char value, verification is SKIPPED with a logged warning (see
    /// <see cref="LocalSttService.LooksLikePinnedHash"/>/<see cref="LocalSttService.VerifyChecksumAsync"/>,
    /// reused here rather than duplicated) — a legitimate download is never blocked on an unset pin.
    /// </summary>
    internal const string ModelArchiveSha256 = "UNVERIFIED-PLACEHOLDER-FILL-BEFORE-SHIPPING";

    // Presence-sentinel: tokens.txt is the last file extracted and is always present when fully installed.
    private const string PresenceSentinel = "tokens.txt";

    // af_sarah (speaker id 3): warm, natural American-English female voice.
    // Best default for US-English conversational use. Override via AppSettings.KokoroSpeakerId.
    private const int DefaultSpeakerId = 3;

    private const int LeadSilenceMs = 240;   // anti-clip warm-up cushion (matches LocalTtsService / ElevenLabs path)
    private const int DeviceLatencyMs = 200; // WaveOutEvent.DesiredLatency

    // Min samples to accumulate in the callback before starting playback (100 ms at 24 kHz).
    // Keeps NAudio from under-running on the very first callback — still far below 700 ms first-audio.
    private const int ChunkStartThresholdSamples = 2400;

    // ── Fields ────────────────────────────────────────────────────────────────────────────────────

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private OfflineTts? _engine;
    private IWavePlayer? _player;
    private BufferedWaveProvider? _buffer;

    // Barge-in flag (volatile: set from the UI thread, read on the synthesis callback + drain loop).
    // Without it, a StopPlayback during mid-sentence synthesis only clears the buffer once — the
    // native callback keeps REFILLING it with the device stopped, so the drain-poll never sees an
    // empty buffer and SpeakAsync can only end via session-cancel (live bug: "tap-to-stop did
    // nothing and the app stayed Speaking/Processing"). The flag aborts synthesis (callback returns
    // 0), breaks the sentence loop, and exits the drain immediately.
    private volatile bool _stopRequested;

    /// <summary>Speaker id within the Kokoro model (0–10). Default 3 = af_sarah (warm US-English female).</summary>
    public int SpeakerId { get; set; } = DefaultSpeakerId;

    /// <summary>
    /// Audio-seconds synthesized per wall-second, measured ONCE by <see cref="MeasureRtfAsync"/> after the
    /// pre-warm. &gt; 1 means faster than realtime (can stream); &lt; 1 means SLOWER than realtime — Kokoro
    /// cannot comfortably stream first-audio on this CPU and the app should prefer Piper for instant replies.
    /// 0 until measured.
    /// </summary>
    public double MeasuredRtf { get; private set; }

    /// <summary>The thread count the engine was built with (logged alongside the measured RTF).</summary>
    public int EngineThreads { get; private set; }

    public event Action? PlaybackStarting;

    public KokoroTtsService(AppSettings settings)
    {
        _settings = settings;
        // If the user explicitly set a KokoroSpeakerId (non-zero), honour it; else use our curated default.
        if (settings.KokoroSpeakerId > 0)
            SpeakerId = settings.KokoroSpeakerId;
    }

    // ── Pure helpers (internal for unit tests) ───────────────────────────────────────────────────

    /// <summary>
    /// Returns the expected install directory for the model on this machine. PURE — unit-tested.
    /// </summary>
    public static string GetModelDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Axon", "tts", ModelName);

    /// <summary>
    /// True when the Kokoro model is already installed (tokens.txt sentinel exists). PURE — unit-tested.
    /// </summary>
    public static bool IsModelInstalled(string modelDir) =>
        File.Exists(Path.Combine(modelDir, PresenceSentinel));

    /// <summary>
    /// Converts [-1,1] float samples to 16-bit little-endian PCM, clamped.
    /// Mirrors <see cref="LocalTtsService.FloatToPcm16"/>. PURE — unit-tested.
    /// </summary>
    public static byte[] FloatToPcm16(float[] samples)
    {
        var pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short s = (short)Math.Clamp((int)MathF.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
            pcm[2 * i] = (byte)(s & 0xFF);
            pcm[2 * i + 1] = (byte)((s >> 8) & 0xFF);
        }
        return pcm;
    }

    /// <summary>
    /// The FIRST chunk is capped MUCH smaller than the rest so first-audio latency stays low even when
    /// Kokoro synthesizes SLOWER than realtime on this CPU (live: RTF ≈ 0.7 — a whole first sentence is
    /// 3–5s of synthesis before any sound). Splitting the first chunk at the first CLAUSE boundary
    /// (comma/semicolon/colon/dash) or ~45 chars means the very first audio needs only ~1–2s of synthesis.
    /// </summary>
    internal const int FirstChunkMaxChars = 45;

    /// <summary>
    /// Splits text into sentence-sized chunks so synthesis can start playing before the full text
    /// is processed. Heuristic: split at ". ", "! ", "? " (or newline) when the pending segment is
    /// at least 12 chars (guards abbreviations and decimals).
    ///
    /// <para>The FIRST emitted chunk is additionally capped (see <see cref="FirstChunkMaxChars"/>): it is
    /// cut at the first CLAUSE boundary (comma/semicolon/colon/dash followed by whitespace) or ~45 chars,
    /// whichever comes first, so first-audio arrives in ~1–2s even when synthesis runs slower than realtime.
    /// Subsequent chunks use the normal sentence boundaries.</para>
    ///
    /// PURE — unit-tested.
    /// </summary>
    public static IReadOnlyList<string> SplitSentences(string text)
    {
        const int minLen = 12;
        var sentences = new List<string>();
        int start = 0;
        bool firstEmitted = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool isEnd = c is '.' or '!' or '?';
            bool isNewline = c == '\n';

            // While the first chunk is still pending, ALSO break early at a clause boundary so first-audio
            // is short. A clause break needs a following whitespace so "3.14"/"a,b" without spaces aren't split.
            if (!firstEmitted)
            {
                bool isClause = c is ',' or ';' or ':' or '—' or '–'
                    || (c == '-' && i > start);
                bool clauseBreak = isClause && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]);
                int pendingLen = i - start + 1;

                if (clauseBreak || pendingLen >= FirstChunkMaxChars)
                {
                    // For the char-cap case, prefer to cut at the LAST whitespace within the cap so we don't
                    // slice a word in half; fall back to the hard cap when there is no space yet.
                    int cut = clauseBreak ? i + 1 : LastWhitespaceWithin(text, start, i) + 1;
                    if (cut <= start) cut = i + 1; // no usable space — hard cut
                    string head = text.Substring(start, cut - start).Trim();
                    if (head.Length >= minLen)
                    {
                        sentences.Add(head);
                        start = cut;
                        firstEmitted = true;
                        continue;
                    }
                }
            }

            if (isNewline || (isEnd && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])))
            {
                int endIdx = isNewline ? i : i + 1;
                string seg = text.Substring(start, endIdx - start).Trim();
                if (seg.Length >= minLen)
                {
                    sentences.Add(seg);
                    start = i + 1;
                    firstEmitted = true;
                }
            }
        }

        // Flush remainder
        if (start < text.Length)
        {
            string rest = text.Substring(start).Trim();
            if (rest.Length > 0)
                sentences.Add(rest);
        }

        // If nothing was split (short text, no terminal punctuation), return as one chunk.
        if (sentences.Count == 0 && !string.IsNullOrWhiteSpace(text))
            sentences.Add(text.Trim());

        return sentences;
    }

    /// <summary>Index of the last whitespace char in text[start..end] (exclusive of end), or start-1 if none.</summary>
    private static int LastWhitespaceWithin(string text, int start, int end)
    {
        for (int i = end - 1; i > start; i--)
            if (char.IsWhiteSpace(text[i])) return i;
        return start - 1;
    }

    /// <summary>
    /// Builds the <see cref="OfflineTtsConfig"/> for an installed Kokoro model directory.
    /// PURE (does not call into native code). Exposed public for unit tests and diagnostics.
    /// </summary>
    public static OfflineTtsConfig BuildConfig(string modelDir, int numThreads)
    {
        // Handles both fp32 (model.onnx) and int8 (model.int8.onnx) by searching for any .onnx file.
        string? onnxFile = Directory.EnumerateFiles(modelDir, "*.onnx").FirstOrDefault();
        if (onnxFile is null)
            throw new FileNotFoundException($"Kokoro model dir '{modelDir}' has no .onnx file");

        string voicesFile = Path.Combine(modelDir, "voices.bin");
        string tokensFile = Path.Combine(modelDir, PresenceSentinel);
        string espeakDir = Path.Combine(modelDir, "espeak-ng-data");

        var config = new OfflineTtsConfig();
        config.Model.Kokoro.Model = onnxFile;
        config.Model.Kokoro.Voices = voicesFile;
        config.Model.Kokoro.Tokens = tokensFile;
        if (Directory.Exists(espeakDir))
            config.Model.Kokoro.DataDir = espeakDir;
        config.Model.Kokoro.LengthScale = 1.0f; // speed multiplier applied at Generate() time
        config.Model.NumThreads = numThreads;
        config.Model.Provider = "cpu";
        config.Model.Debug = 0;

        return config;
    }

    // ── ITtsProvider ──────────────────────────────────────────────────────────────────────────────

    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        _stopRequested = false; // a previous barge-in must not kill this fresh utterance
        text = SpokenFormNormalizer.Normalize(text);

        OfflineTts engine = await EnsureEngineAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        float speed = (float)Math.Clamp(_settings.KokoroSpeed, 0.7, 1.5);
        int sid = Math.Max(0, SpeakerId);
        int sampleRate = engine.SampleRate;

        // ── NAudio playback device ───────────────────────────────────────────────────────────────
        _player?.Dispose();
        _player = null;

        var fmt = new WaveFormat(sampleRate, 16, 1);
        // Buffer is large because we enqueue chunks incrementally while synthesis is in flight.
        // 120s headroom means any realistic reply never overflows.
        _buffer = new BufferedWaveProvider(fmt)
        {
            BufferDuration = TimeSpan.FromSeconds(120 + LeadSilenceMs / 1000.0 + 5),
            DiscardOnBufferOverflow = false,
            ReadFully = true, // never starve device; completion detected by drain-poll below
        };

        int silenceBytes = (sampleRate * 2 * LeadSilenceMs / 1000) & ~1;
        _buffer.AddSamples(new byte[silenceBytes], 0, silenceBytes);

        var player = new WaveOutEvent { DesiredLatency = DeviceLatencyMs, NumberOfBuffers = 3 };
        _player = player;
        player.Init(_buffer);
        using var reg = ct.Register(() => { try { player.Stop(); } catch { /* already stopped */ } });

        // ── Sentence-chunked synthesis with streaming callback ───────────────────────────────────
        IReadOnlyList<string> chunks = SplitSentences(text);
        bool playbackStarted = false;
        var sw = Stopwatch.StartNew();
        float totalSeconds = 0f;

        foreach (string chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            if (_stopRequested) break; // barge-in: stop synthesizing further sentences
            if (string.IsNullOrWhiteSpace(chunk)) continue;

            // Per-sentence accumulation buffer for the callback.
            var pending = new List<float>();

            // OfflineTtsCallback: IntPtr samples, int n → return 1 to continue, 0 to abort.
            OfflineTtsCallback onChunk = (IntPtr samplesPtr, int n) =>
            {
                if (ct.IsCancellationRequested || _stopRequested) return 0; // abort native synthesis NOW

                var arr = new float[n];
                Marshal.Copy(samplesPtr, arr, 0, n);
                pending.AddRange(arr);

                // Start playback on the first callback that delivers enough samples (< 100 ms latency).
                // GUARD with !_stopRequested (Bug 3b): a zombie Task.Run still inside native synthesis after a
                // barge-in must NEVER call player.Play() and re-start audio the user already stopped.
                if (!playbackStarted && !_stopRequested && pending.Count >= ChunkStartThresholdSamples)
                {
                    byte[] pcm = FloatToPcm16(pending.ToArray());
                    pending.Clear();
                    _buffer!.AddSamples(pcm, 0, pcm.Length);
                    // Fire PlaybackStarting from the pool (not the synthesis thread) to match the
                    // CompanionManager contract: the event sets State→Speaking, which is thread-safe.
                    Task.Run(() => PlaybackStarting?.Invoke());
                    player.Play();
                    playbackStarted = true;
                }
                else if (playbackStarted && pending.Count > 0)
                {
                    // Playback already running — drain pending into the buffer immediately.
                    byte[] pcm = FloatToPcm16(pending.ToArray());
                    pending.Clear();
                    _buffer!.AddSamples(pcm, 0, pcm.Length);
                }

                return 1;
            };

            // Synthesis is CPU-bound; run it on the thread pool to keep the caller's SynchronizationContext free.
            OfflineTtsGeneratedAudio audio = await Task.Run(
                () => engine.GenerateWithCallback(chunk, speed, sid, onChunk), ct)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            // Flush any remaining buffered samples from this sentence.
            if (pending.Count > 0)
            {
                byte[] pcm = FloatToPcm16(pending.ToArray());
                _buffer!.AddSamples(pcm, 0, pcm.Length);
                if (!playbackStarted && !_stopRequested) // Bug 3b: never start audio after a barge-in
                {
                    PlaybackStarting?.Invoke();
                    player.Play();
                    playbackStarted = true;
                }
                pending.Clear();
            }

            if (audio.Samples is { Length: > 0 } s)
                totalSeconds += s.Length / (float)sampleRate;
        }

        // Guard: if synthesis produced nothing (empty model output), start the player so we don't hang.
        if (!playbackStarted && !_stopRequested)
        {
            PlaybackStarting?.Invoke();
            player.Play();
        }

        Logger.Log($"[TTS-kokoro] synthesized {totalSeconds:0.0}s in {sw.ElapsedMilliseconds} ms (sid={sid})");

        // ── Drain ────────────────────────────────────────────────────────────────────────────────
        try
        {
            while (!ct.IsCancellationRequested && !_stopRequested && _buffer!.BufferedBytes > 0)
                await Task.Delay(20, ct).ConfigureAwait(false);
            if (!_stopRequested)
            {
                await Task.Delay(DeviceLatencyMs + 50, ct).ConfigureAwait(false);
                Logger.Log($"[TTS-kokoro] playback complete ({sw.ElapsedMilliseconds} ms total)");
            }
            else
            {
                Logger.Log($"[TTS-kokoro] playback STOPPED by barge-in ({sw.ElapsedMilliseconds} ms in)");
            }
        }
        finally
        {
            _buffer?.ClearBuffer();
            try { player.Stop(); } catch { /* already stopped */ }
        }
    }

    /// <summary>
    /// Barge-in: abort in-flight synthesis (the native callback observes <see cref="_stopRequested"/>
    /// and returns 0), drop queued audio instantly, and stop the device. SpeakAsync returns within
    /// one drain-poll tick (~20ms) — it does NOT need the session token to also be cancelled.
    /// </summary>
    public void StopPlayback()
    {
        _stopRequested = true;
        _buffer?.ClearBuffer();
        try { _player?.Stop(); } catch { /* already stopped */ }
        // Bug 3b: log so a live tap-to-stop is provably reaching the service (the owner's "tap did nothing").
        Logger.Log("[TTS-kokoro] stop requested (player halted, buffer cleared)");
    }

    /// <summary>
    /// Generate-to-WAV seam for the PHONE companion (<see cref="IWavTts"/>): synthesize the whole reply with the
    /// SAME loaded Kokoro engine and return a self-contained WAV, never touching the PC's audio device. The
    /// per-chunk <c>GenerateWithCallback</c> samples are collected (not enqueued to NAudio), then packed to PCM16
    /// → WAV. No engine re-instantiation, no PlaybackStarting, no <see cref="_stopRequested"/> coupling (this is
    /// the phone's own audio, independent of the desk barge-in flag). Zero extra RAM beyond the engine already
    /// loaded for the desk voice.
    /// </summary>
    public async Task<byte[]> GenerateWavAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<byte>();
        text = SpokenFormNormalizer.Normalize(text);

        OfflineTts engine = await EnsureEngineAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        float speed = (float)Math.Clamp(_settings.KokoroSpeed, 0.7, 1.5);
        int sid = Math.Max(0, SpeakerId);
        int sampleRate = engine.SampleRate;

        var all = new List<float>();
        OfflineTtsCallback collect = (IntPtr samplesPtr, int n) =>
        {
            if (ct.IsCancellationRequested) return 0;
            var arr = new float[n];
            Marshal.Copy(samplesPtr, arr, 0, n);
            all.AddRange(arr);
            return 1;
        };

        var sw = Stopwatch.StartNew();
        OfflineTtsGeneratedAudio audio = await Task.Run(
            () => engine.GenerateWithCallback(text, speed, sid, collect), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Prefer the engine's final sample array; fall back to the collected callback samples.
        float[] samples = audio.Samples is { Length: > 0 } s ? s : all.ToArray();
        if (samples.Length == 0)
            return Array.Empty<byte>();

        byte[] wav = WavWriter.Pcm16ToWav(FloatToPcm16(samples), sampleRate, channels: 1);
        double seconds = samples.Length / (double)sampleRate;
        Logger.Log($"[TTS-kokoro] phone WAV: {seconds:0.0}s synthesized in {sw.ElapsedMilliseconds} ms (sid={sid})");
        return wav;
    }

    /// <summary>
    /// Pre-loads the Kokoro engine in the BACKGROUND so the FIRST real speak doesn't pay the ~1.7s engine
    /// cold-load inside the turn (Bug 6 — the live log showed "engine ready" landing inside the first speak).
    /// No-op when the model isn't installed (never triggers a download here). Fire-and-forget; logs the load time.
    /// </summary>
    public async Task PrewarmAsync(CancellationToken ct = default)
    {
        bool alreadyWarm = _engine is not null;
        if (!alreadyWarm)
        {
            if (!IsModelInstalled(GetModelDir())) return;
            var sw = Stopwatch.StartNew();
            await EnsureEngineAsync(ct).ConfigureAwait(false);
            Logger.Log($"[TTS-kokoro] pre-warmed in {sw.ElapsedMilliseconds}ms");
        }
        // Measure the real synthesis speed on THIS CPU so the app can decide whether Kokoro can stream
        // first-audio fast enough, or whether it should fall back to Piper for instant replies (Bug A).
        await MeasureRtfAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// PROBE: synthesize a short fixed sentence SILENTLY (no playback) and record the realtime factor in
    /// <see cref="MeasuredRtf"/> (audio-seconds per wall-second). Runs once after the engine is warm; a no-op
    /// when the model isn't installed. Logs <c>[TTS-kokoro] measured RTF=X.XX (N threads)</c>. Cheap (~one
    /// short utterance) and never plays audio, so it is safe to run at startup.
    /// </summary>
    public async Task MeasureRtfAsync(CancellationToken ct = default)
    {
        if (MeasuredRtf > 0) return; // already probed this session
        if (!IsModelInstalled(GetModelDir())) return;

        OfflineTts engine = await EnsureEngineAsync(ct).ConfigureAwait(false);
        int sampleRate = engine.SampleRate;
        int sid = Math.Max(0, SpeakerId);

        // A fixed, representative sentence (~3–4s of audio). The callback discards samples — no device.
        const string probe = "The quick brown fox jumps over the lazy dog while the sun sets behind the hills.";
        long sampleCount = 0;
        OfflineTtsCallback discard = (IntPtr _, int n) => { sampleCount += n; return ct.IsCancellationRequested ? 0 : 1; };

        var sw = Stopwatch.StartNew();
        OfflineTtsGeneratedAudio audio = await Task.Run(
            () => engine.GenerateWithCallback(probe, 1.0f, sid, discard), ct).ConfigureAwait(false);
        sw.Stop();

        long total = audio.Samples is { Length: > 0 } s ? s.Length : sampleCount;
        double audioSec = total / (double)sampleRate;
        double wallSec = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        MeasuredRtf = audioSec / wallSec;
        Logger.Log($"[TTS-kokoro] measured RTF={MeasuredRtf:0.00} ({EngineThreads} threads)");
    }

    // ── Engine lifecycle ─────────────────────────────────────────────────────────────────────────

    private async Task<OfflineTts> EnsureEngineAsync(CancellationToken ct)
    {
        if (_engine is { } ready) return ready;

        await _engineGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_engine is { } raced) return raced;

            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "tts");
            string dir = Path.Combine(root, ModelName);

            if (!IsModelInstalled(dir))
                await DownloadModelAsync(root, ct, progress: null).ConfigureAwait(false);

            // min(4, ProcessorCount) — match LocalSttService (Bug 6). The old ProcessorCount/2-clamped-to-[2,4]
            // gave only 2 threads on a quad-core, so first synthesis ran at RTF ~0.66 (3.1s in 4689ms); using all
            // up-to-4 cores roughly halves synthesis time on a 4+-core box. ONNX caps the benefit past 4 threads.
            int numThreads = Math.Min(4, Environment.ProcessorCount);
            var config = BuildConfig(dir, numThreads);

            var engine = new OfflineTts(config);
            EngineThreads = numThreads;
            Logger.Log($"[TTS-kokoro] engine ready: {ModelName} ({engine.SampleRate} Hz, {engine.NumSpeakers} speaker(s))");
            _engine = engine;
            return engine;
        }
        finally
        {
            _engineGate.Release();
        }
    }

    /// <summary>
    /// Public entry point for the Settings UI "Download" button: ensures the model is installed, firing an
    /// optional progress callback with (bytesDownloaded, totalBytes) as the download proceeds.
    /// Mirrors <see cref="LocalSttService.EnsureInstalledAsync"/> in shape.
    /// </summary>
    public static async Task EnsureInstalledPublicAsync(
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "tts");
        string dir = Path.Combine(root, ModelName);
        if (IsModelInstalled(dir)) return;
        await DownloadModelAsync(root, ct, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// One-time model install: stream tar.bz2, extract via BZip2 + BCL TarFile, atomically rename into place.
    /// Torn downloads can never leave a half-installed model. Mirrors <see cref="LocalTtsService"/> exactly.
    /// </summary>
    private static async Task DownloadModelAsync(string root, CancellationToken ct,
        Action<long, long>? progress = null)
    {
        Directory.CreateDirectory(root);
        string tmpArchive = Path.Combine(root, $".{ModelName}.download");
        string tmpExtract = Path.Combine(root, $".{ModelName}.extract");
        string final = Path.Combine(root, ModelName);

        Logger.Log($"[TTS-kokoro] downloading Kokoro model (one-time, ~99 MB int8)...");
        var sw = Stopwatch.StartNew();
        try
        {
            using (HttpResponseMessage resp = await Http.GetAsync(
                ModelDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? -1L;
                await using FileStream f = File.Create(tmpArchive);
                await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                if (progress is not null)
                {
                    var buf = new byte[81_920];
                    long downloaded = 0;
                    int read;
                    while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        await f.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                        downloaded += read;
                        progress(downloaded, total);
                    }
                }
                else
                {
                    await src.CopyToAsync(f, ct).ConfigureAwait(false);
                }
            }

            // Verify BEFORE extraction so a corrupted/tampered archive is deleted and never unpacked.
            await LocalSttService.VerifyChecksumAsync(tmpArchive, ModelArchiveSha256, "Kokoro TTS model archive", ct)
                .ConfigureAwait(false);

            if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, recursive: true);
            Directory.CreateDirectory(tmpExtract);
            await using (FileStream archive = File.OpenRead(tmpArchive))
            await using (var bz2 = new BZip2InputStream(archive))
            {
                await TarFile.ExtractToDirectoryAsync(bz2, tmpExtract, overwriteFiles: true, ct)
                    .ConfigureAwait(false);
            }

            // The archive contains a single top-level "<name>/" folder — promote atomically.
            string extractedDir = Directory.EnumerateDirectories(tmpExtract).FirstOrDefault()
                ?? throw new InvalidDataException("Kokoro archive contained no model folder");
            if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
            Directory.Move(extractedDir, final);
            Logger.Log($"[TTS-kokoro] model installed in {sw.Elapsed.TotalSeconds:0.0}s → {final}");
        }
        finally
        {
            try { if (File.Exists(tmpArchive)) File.Delete(tmpArchive); } catch { /* best effort */ }
            try { if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, recursive: true); } catch { /* best effort */ }
        }
    }

    // ── IDisposable ───────────────────────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _player?.Dispose();
        _player = null;
        _buffer = null;
        _engine?.Dispose();
        _engine = null;
        _engineGate.Dispose();
    }
}
