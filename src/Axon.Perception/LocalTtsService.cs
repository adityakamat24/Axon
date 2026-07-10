using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Net.Http;
using Axon.Core;
using ICSharpCode.SharpZipLib.BZip2;
using NAudio.Wave;
using SherpaOnnx;

namespace Axon.Perception;

/// <summary>
/// The FREE, fully-offline backup voice: sherpa-onnx OfflineTts with a Piper VITS model, played through the
/// same NAudio path as the ElevenLabs voice. Used whenever ElevenLabs can't speak (out of credits / network
/// down) so Axon is never mute — no API key, no quota, no per-character cost, audio never leaves the machine.
///
/// <para><b>Model lifecycle.</b> The voice model (~64 MB tar.bz2) downloads ONCE from the official sherpa-onnx
/// "tts-models" GitHub release into <c>%APPDATA%\Axon\tts\&lt;model&gt;</c> on first use (same auto-install
/// pattern as the wake-word model), extracting via SharpZipLib's BZip2 + the BCL tar reader into a temp dir
/// that is atomically renamed — a torn download can never leave a half-installed model behind. The engine
/// loads lazily and is reused across turns.</para>
///
/// <para><b>Synthesis.</b> Piper-medium runs ~10× realtime on CPU, so the whole reply is generated in one
/// <see cref="OfflineTts.Generate"/> call on a worker thread (a 15s reply ≈ 1.5s of synthesis), converted
/// float→PCM16, and streamed to a <see cref="WaveOutEvent"/> with the same lead-silence anti-clip cushion as
/// the ElevenLabs path. <see cref="PlaybackStarting"/> fires when audio actually begins, so the follow-up
/// window / done-earcon plumbing behaves identically to the primary voice. Barge-in cancels via the token.</para>
/// </summary>
public class LocalTtsService : ITtsProvider, IWavTts
{
    private const int LeadSilenceMs = 240;   // anti-clip warm-up cushion (matches the ElevenLabs path)
    private const int DeviceLatencyMs = 200; // WaveOutEvent.DesiredLatency

    /// <summary>
    /// Pinned SHA-256 allowlist for the KNOWN voice-model names (hex, lowercase). <see cref="_settings"/>'s
    /// <c>LocalTtsModel</c> is a free-text field (any vits-piper-* release asset works), so only the shipped
    /// DEFAULT can be pinned ahead of time — a user-typed non-default name has no pin to check against and
    /// SKIPS verification with a logged warning (see <see cref="DownloadModelAsync"/>) rather than blocking a
    /// legitimate custom-model download. PLACEHOLDER — the default's hash has not yet been computed against a
    /// verified download; FILL IN BEFORE SHIPPING (mirrors <see cref="LocalSttService.ModelArchiveSha256"/>'s
    /// placeholder convention — <see cref="LocalSttService.LooksLikePinnedHash"/> gates it the same way).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> PinnedModelSha256 =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["vits-piper-en_US-amy-medium"] = "UNVERIFIED-PLACEHOLDER-FILL-BEFORE-SHIPPING",
        };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _engineGate = new(1, 1); // one download/init at a time
    private OfflineTts? _engine;                            // loaded once, reused for every reply
    private IWavePlayer? _player;
    private BufferedWaveProvider? _buffer;

    public event Action? PlaybackStarting;

    public LocalTtsService(AppSettings settings) => _settings = settings;

    /// <summary>The official sherpa-onnx release asset for a model name (PURE — unit-tested).</summary>
    internal static string ModelUrlFor(string modelName) =>
        $"https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/{modelName}.tar.bz2";

    /// <summary>Converts [-1,1] float samples to 16-bit little-endian PCM, clamped (PURE — unit-tested).</summary>
    internal static byte[] FloatToPcm16(float[] samples)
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

    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // Same spoken-form safety net as the primary voice ("GB" → "gigabytes", "%" → "percent", …).
        text = SpokenFormNormalizer.Normalize(text);

        OfflineTts engine = await EnsureEngineAsync(ct).ConfigureAwait(false);

        // CPU-bound VITS inference off the caller's context. Piper-medium ≈ 10× realtime.
        var sw = Stopwatch.StartNew();
        float speed = (float)Math.Clamp(_settings.LocalTtsSpeed, 0.7, 1.5);
        int sid = Math.Max(0, _settings.LocalTtsSpeakerId);
        OfflineTtsGeneratedAudio audio = await Task.Run(() => engine.Generate(text, speed, sid), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        float[] samples = audio.Samples;
        int rate = audio.SampleRate;
        if (samples is null || samples.Length == 0)
            throw new Exception("local TTS produced no audio (model/text mismatch?)");
        double seconds = samples.Length / (double)rate;
        Logger.Log($"[TTS-local] synthesized {seconds:0.0}s in {sw.ElapsedMilliseconds} ms ({_settings.LocalTtsModel})");

        byte[] pcm = FloatToPcm16(samples);
        var fmt = new WaveFormat(rate, 16, 1);

        _player?.Dispose();
        _player = null;
        _buffer = new BufferedWaveProvider(fmt)
        {
            // The whole clip is enqueued at once — size the buffer to hold it all, with headroom.
            BufferDuration = TimeSpan.FromSeconds(seconds + (LeadSilenceMs / 1000.0) + 5),
            DiscardOnBufferOverflow = false,
            ReadFully = true, // never starve the device (pads silence); completion is the drain poll below
        };

        int silenceBytes = (rate * 2 * LeadSilenceMs / 1000) & ~1; // whole-sample anti-clip cushion
        _buffer.AddSamples(new byte[silenceBytes], 0, silenceBytes);
        _buffer.AddSamples(pcm, 0, pcm.Length);

        var player = new WaveOutEvent { DesiredLatency = DeviceLatencyMs, NumberOfBuffers = 3 };
        _player = player;
        player.Init(_buffer);
        using var reg = ct.Register(() => { try { player.Stop(); } catch { /* already stopped */ } });

        PlaybackStarting?.Invoke(); // audio genuinely starts now — gates Speaking/follow-up like the primary voice
        player.Play();

        try
        {
            while (!ct.IsCancellationRequested && _buffer.BufferedBytes > 0)
                await Task.Delay(20, ct).ConfigureAwait(false);
            await Task.Delay(DeviceLatencyMs + 50, ct).ConfigureAwait(false); // flush in-flight device buffers
            Logger.Log($"[TTS-local] playback complete ({sw.ElapsedMilliseconds} ms total)");
        }
        finally
        {
            _buffer?.ClearBuffer();
            try { player.Stop(); } catch { /* already stopped */ }
        }
    }

    /// <summary>Barge-in: drop queued audio instantly and stop the device.</summary>
    public void StopPlayback()
    {
        _buffer?.ClearBuffer();
        try { _player?.Stop(); } catch { /* already stopped */ }
    }

    /// <summary>
    /// Generate-to-WAV seam for the PHONE companion (<see cref="IWavTts"/>): synthesize the reply with the SAME
    /// loaded Piper engine but return a self-contained WAV instead of playing it on the PC. No NAudio device, no
    /// PlaybackStarting, no engine re-instantiation — so the phone gets the free local voice with zero extra RAM
    /// and the desk stays silent. Mirrors <see cref="SpeakAsync"/>'s synthesis exactly (normalize → Generate →
    /// float→PCM16) minus the device path.
    /// </summary>
    public async Task<byte[]> GenerateWavAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<byte>();
        text = SpokenFormNormalizer.Normalize(text);

        OfflineTts engine = await EnsureEngineAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        float speed = (float)Math.Clamp(_settings.LocalTtsSpeed, 0.7, 1.5);
        int sid = Math.Max(0, _settings.LocalTtsSpeakerId);
        OfflineTtsGeneratedAudio audio = await Task.Run(() => engine.Generate(text, speed, sid), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        float[] samples = audio.Samples;
        int rate = audio.SampleRate;
        if (samples is null || samples.Length == 0)
            return Array.Empty<byte>();

        byte[] wav = WavWriter.Pcm16ToWav(FloatToPcm16(samples), rate, channels: 1);
        double seconds = samples.Length / (double)rate;
        Logger.Log($"[TTS-local] phone WAV: {seconds:0.0}s synthesized in {sw.ElapsedMilliseconds} ms ({_settings.LocalTtsModel})");
        return wav;
    }

    /// <summary>Loads the engine once; downloads + installs the voice model on the very first use.</summary>
    private async Task<OfflineTts> EnsureEngineAsync(CancellationToken ct)
    {
        if (_engine is { } ready) return ready;

        await _engineGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_engine is { } raced) return raced;

            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "tts");
            string name = _settings.LocalTtsModel;
            string dir = Path.Combine(root, name);

            if (!File.Exists(Path.Combine(dir, "tokens.txt")))
                await DownloadModelAsync(root, name, ct).ConfigureAwait(false);

            string? onnx = Directory.EnumerateFiles(dir, "*.onnx").FirstOrDefault();
            if (onnx is null)
                throw new FileNotFoundException($"voice model '{name}' has no .onnx file under {dir}");
            string dataDir = Path.Combine(dir, "espeak-ng-data");

            var config = new OfflineTtsConfig();
            config.Model.Vits.Model = onnx;
            config.Model.Vits.Tokens = Path.Combine(dir, "tokens.txt");
            if (Directory.Exists(dataDir))
                config.Model.Vits.DataDir = dataDir; // Piper models phonemize via espeak-ng-data
            config.Model.Vits.NoiseScale = 0.667f;
            config.Model.Vits.NoiseScaleW = 0.8f;
            config.Model.Vits.LengthScale = 1.0f;
            config.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
            config.Model.Provider = "cpu";
            config.Model.Debug = 0;

            var engine = new OfflineTts(config);
            Logger.Log($"[TTS-local] engine ready: {name} ({engine.SampleRate} Hz, {engine.NumSpeakers} speaker(s))");
            _engine = engine;
            return engine;
        }
        finally
        {
            _engineGate.Release();
        }
    }

    /// <summary>
    /// Pre-loads the Piper engine in the BACKGROUND so the FIRST real speak doesn't pay the ~2.3s engine
    /// cold-load INSIDE the turn (Bug 6 — the live log showed "engine ready" landing mid-reply when Piper
    /// was the active local voice). No-op when already warm OR when the model isn't installed yet (never
    /// triggers a download here — that stays lazy on the first real speak). Fire-and-forget; logs load time.
    /// </summary>
    public async Task PrewarmAsync(CancellationToken ct = default)
    {
        if (_engine is not null) return;            // already warm
        if (!IsModelInstalled()) return;            // don't pull a model download onto the background warmer
        var sw = Stopwatch.StartNew();
        await EnsureEngineAsync(ct).ConfigureAwait(false);
        Logger.Log($"[TTS-local] Piper pre-warmed in {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>True when the configured Piper voice model is already downloaded (tokens.txt present).</summary>
    private bool IsModelInstalled()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "tts", _settings.LocalTtsModel);
        return File.Exists(Path.Combine(dir, "tokens.txt"));
    }

    /// <summary>
    /// One-time model install: stream the release tar.bz2 to a temp file, extract (BZip2 → tar) into a temp
    /// dir, then atomically rename into place — a torn download/extraction never half-installs.
    /// </summary>
    private static async Task DownloadModelAsync(string root, string name, CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        string url = ModelUrlFor(name);
        string tmpArchive = Path.Combine(root, $".{name}.download");
        string tmpExtract = Path.Combine(root, $".{name}.extract");
        string final = Path.Combine(root, name);

        Logger.Log($"[TTS-local] downloading voice model {name} (one-time, ~tens of MB)…");
        var sw = Stopwatch.StartNew();
        try
        {
            using (HttpResponseMessage resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using FileStream f = File.Create(tmpArchive);
                await resp.Content.CopyToAsync(f, ct).ConfigureAwait(false);
            }

            // Verify BEFORE extraction when this is a KNOWN model name; a free-text (user-typed) name has no
            // pin to check against, so it skips with a logged warning rather than blocking a custom download.
            if (PinnedModelSha256.TryGetValue(name, out string? expectedHash))
                await LocalSttService.VerifyChecksumAsync(tmpArchive, expectedHash, $"voice model '{name}'", ct)
                    .ConfigureAwait(false);
            else
                Logger.Log($"[TTS-local] WARNING: '{name}' is not a pinned voice model (custom/free-text name) — skipping checksum verification");

            if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, recursive: true);
            Directory.CreateDirectory(tmpExtract);
            await using (FileStream archive = File.OpenRead(tmpArchive))
            await using (var bz2 = new BZip2InputStream(archive))
            {
                // The BCL tar reader handles the (forward-only) decompressed stream directly.
                await TarFile.ExtractToDirectoryAsync(bz2, tmpExtract, overwriteFiles: true, ct).ConfigureAwait(false);
            }

            // The archive contains a single top-level "<name>/" folder — promote it into place atomically.
            string extractedDir = Directory.EnumerateDirectories(tmpExtract).FirstOrDefault()
                ?? throw new InvalidDataException($"archive for '{name}' contained no model folder");
            if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
            Directory.Move(extractedDir, final);
            Logger.Log($"[TTS-local] voice model installed in {sw.Elapsed.TotalSeconds:0.0}s → {final}");
        }
        finally
        {
            try { if (File.Exists(tmpArchive)) File.Delete(tmpArchive); } catch { /* best effort */ }
            try { if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, recursive: true); } catch { /* best effort */ }
        }
    }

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
