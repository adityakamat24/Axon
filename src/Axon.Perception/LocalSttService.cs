using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Net.Http;
using Axon.Core;
using ICSharpCode.SharpZipLib.BZip2;
using SherpaOnnx;

namespace Axon.Perception;

// ── WIRING GUIDE ────────────────────────────────────────────────────────────────────────────────
//
// How a wiring author adapts the AssemblyAI event-based flow to LocalSttService's push-to-talk API:
//
//   AssemblyAI (streaming, event-driven)          LocalSttService (buffer-decode, call-driven)
//   ─────────────────────────────────────          ────────────────────────────────────────────
//   ConnectAsync()                            ->   StartUtterance()            (call on key-DOWN)
//   OnAudioChunk -> SendAudioAsync(pcm16)     ->   AcceptAudio(pcm16, count)   (capture callback, non-blocking)
//   InterimTranscriptReceived                 ->   (no equivalent in v1)       keep showing the waveform instead
//   FinalTranscriptReceived / end_of_turn     ->   FinishUtteranceAsync(ct)    call on key-UP, await the result
//   FinalizeAsync (ForceEndpoint)             ->   (absorbed into FinishUtteranceAsync -- no separate flush step)
//   DisposeAsync                              ->   CancelUtterance() or just let GC collect (no socket to close)
//
//   v1 HAS NO INTERIM/PARTIAL RESULTS -- the wiring layer should keep showing the live waveform animation
//   (the existing "Listening" island state) instead of live captions while local STT is active. The full
//   transcript appears only when FinishUtteranceAsync returns (typical ~300-700ms for a 2-5s utterance).
//
//   State machine mapping (CompanionManager._assemblyAI field swap):
//     - Replace the `_sttFactory` with `() => new LocalSttAdapterService(appSettings)` which wraps this
//       service behind the ISttProvider interface (a thin adapter that calls StartUtterance/AcceptAudio/
//       FinishUtteranceAsync and fires FinalTranscriptReceived with the result).
//     - On key-DOWN: call stt.StartUtterance() instead of ConnectAsync(); skip the Begin-handshake TCS.
//     - Capture thread: AcceptAudio(pcm16, pcm16.Length) -- same site as the existing SendAudioAsync call.
//     - On key-UP: `var result = await stt.FinishUtteranceAsync(sessionCts.Token)` -- the return value is
//       the transcript (result.Transcript). No force-endpoint, no settle loop, no transcript TCS needed.
//     - Error path: ModelNotInstalledException -> prompt the user to download the model (IsModelInstalled /
//       EnsureInstalledAsync), then fall back to AssemblyAI if the key is present.
//     - Dispose: LocalSttService is IDisposable, not IAsyncDisposable -- call Dispose() or Unload() to
//       release the ~1GB recognizer RAM.
//
// ── END WIRING GUIDE ────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Free, fully-offline push-to-talk STT: buffers 16kHz mono PCM16 during a hold, then decodes the whole
/// utterance via sherpa-onnx <see cref="OfflineRecognizer"/> (NVIDIA Parakeet TDT 0.6B v2 int8, CC-BY-4.0).
///
/// <para><b>Model.</b>  The ~640 MB int8-quantized bundle downloads ONCE from the official sherpa-onnx
/// GitHub release into <c>%APPDATA%\Axon\stt\&lt;model&gt;</c> (same pattern as
/// <see cref="LocalTtsService"/>). Check <see cref="IsModelInstalled"/> before use; call
/// <see cref="EnsureInstalledAsync"/> with a progress callback to trigger the download. The recognizer is
/// lazy-created on the first decode (~1 GB RAM; one instance reused across utterances) and released by
/// <see cref="Unload"/>. <see cref="Dispose"/> calls <see cref="Unload"/> automatically.</para>
///
/// <para><b>Usage.</b>  Call <see cref="StartUtterance"/> on key-down, feed PCM16 chunks via
/// <see cref="AcceptAudio"/> (safe to call from a capture thread -- never blocks), then call
/// <see cref="FinishUtteranceAsync"/> on key-up to decode and get the result.
/// <see cref="CancelUtterance"/> drops the buffer without decoding.</para>
///
/// <para><b>Attribution (CC-BY-4.0).</b>  See <see cref="AttributionNotice"/>.</para>
/// </summary>
public sealed class LocalSttService : IDisposable
{
    // ── CC-BY-4.0 attribution (required by the license) ─────────────────────────────────────────
    /// <summary>
    /// Attribution notice for the underlying speech model. REQUIRED by the CC BY 4.0 license.
    /// Display this string wherever the model is described in settings UI or an About page.
    ///
    /// Model: NVIDIA Parakeet TDT 0.6B v2 (int8 quantization by k2-fsa/sherpa-onnx)
    /// License: Creative Commons Attribution 4.0 International (CC BY 4.0)
    /// Original work by: NVIDIA
    /// sherpa-onnx packaging by: k2-fsa (https://github.com/k2-fsa/sherpa-onnx)
    /// </summary>
    public const string AttributionNotice =
        "Speech recognition powered by NVIDIA Parakeet TDT 0.6B v2, " +
        "licensed under CC BY 4.0 (https://creativecommons.org/licenses/by/4.0/). " +
        "Int8 model packaged by the k2-fsa/sherpa-onnx project " +
        "(https://github.com/k2-fsa/sherpa-onnx).";

    // ── Model asset constants ────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Official sherpa-onnx release tag that hosts the ASR model bundles.
    /// Pinned: https://github.com/k2-fsa/sherpa-onnx/releases/tag/asr-models
    /// </summary>
    internal const string ModelName = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8";

    /// <summary>
    /// Pinned download URL for the Parakeet TDT 0.6B v2 int8 offline-transducer bundle.
    /// Asset: sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2 (~640 MB)
    /// Release: https://github.com/k2-fsa/sherpa-onnx/releases/tag/asr-models
    /// </summary>
    internal const string ModelUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" +
        "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2";

    /// <summary>
    /// Pinned SHA-256 of the archive at <see cref="ModelUrl"/> (hex, lowercase; ~640 MB tar.bz2).
    /// PLACEHOLDER — this has not yet been computed against a verified download of the real asset;
    /// FILL IN BEFORE SHIPPING (download the asset once from a trusted network, run it through
    /// certutil/Get-FileHash, and paste the hex digest here). Until this is a real 64-hex-char value,
    /// <see cref="LooksLikePinnedHash"/> returns false and <see cref="VerifyChecksumAsync"/> SKIPS
    /// verification with a logged warning — a legitimate ~640 MB download is never blocked on an unset
    /// pin, but tampering/corruption also isn't caught until the pin is filled in.
    /// </summary>
    internal const string ModelArchiveSha256 = "UNVERIFIED-PLACEHOLDER-FILL-BEFORE-SHIPPING";

    // Files inside the extracted model directory.
    private const string EncoderFile = "encoder.int8.onnx";
    private const string DecoderFile = "decoder.int8.onnx";
    private const string JoinerFile  = "joiner.int8.onnx";
    private const string TokensFile  = "tokens.txt";

    // ── RAM / latency notes from sherpa-onnx docs ────────────────────────────────────────────────
    // RAM:     ~1 GB resident when the recognizer is loaded (int8 quantization).
    // Latency: Parakeet TDT runs ~40-60x realtime on CPU, so a 3s utterance decodes in ~50-75ms.
    //          Total FinishUtteranceAsync latency is typically 300-700ms (thread-pool scheduling +
    //          feature extraction + decode), well within the 1s "feels instant" threshold.

    // ── PCM16 buffer ─────────────────────────────────────────────────────────────────────────────
    // 30-second hard cap: 16000 Hz * 2 bytes/sample * 30s = 960000 bytes.
    // Chunks beyond this limit are silently dropped (the user has spoken for 30s without releasing;
    // the truncated audio decodes fine -- only the tail is lost).
    private const int MaxBufferBytes = 16_000 * 2 * 30; // 30s of 16kHz mono PCM16

    // Floor below which we don't decode at all: 200ms of 16kHz mono PCM16. The native TDT decoder
    // SEH-faults on near-empty input, and nothing under this length is a real utterance.
    private const int MinDecodeBytes = 16_000 * 2 / 5; // 200ms

    private readonly object _bufferLock = new();
    private byte[]? _buffer;     // null = no utterance in progress; non-null = buffering
    private int _bufferCount;    // bytes written so far in the current utterance
    private bool _capWarned;     // true once the 30s overflow warning has been logged

    // ── Recognizer (lazy, one instance) ─────────────────────────────────────────────────────────
    private readonly SemaphoreSlim _recognizerGate = new(1, 1);
    private OfflineRecognizer? _recognizer;

    // Serializes the ACTUAL native decode (CreateStream/AcceptWaveform/Decode) across every caller of the
    // shared recognizer — push-to-talk (FinishUtteranceAsync), the phone/meeting-notes path (DecodeAsync), and
    // any future caller. _recognizerGate above only guards LAZY CREATION (released before the native Decode
    // runs), so without this a ~20s-cadence meeting-notes chunk decode could overlap a concurrent PTT or phone
    // decode on the SAME OfflineRecognizer instance — sherpa-onnx's native recognizer is not documented safe
    // for concurrent Decode calls. A decode is ~50-75ms, so queuing behind this is negligible.
    private readonly AsyncSerialGate _decodeGate = new();

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// Test seam: when set, overrides the model root so tests can deterministically simulate
    /// "model absent" (point at an empty temp dir) regardless of what is installed on the dev
    /// machine. Never set in production. Reset to null in a finally block after use.
    /// </summary>
    internal static string? ModelRootOverride;

    /// <summary>Base directory where all STT model bundles are stored.</summary>
    internal static string SttRoot =>
        ModelRootOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "stt");

    /// <summary>Full path to the extracted model directory for the default model.</summary>
    internal static string ModelDir => Path.Combine(SttRoot, ModelName);

    public LocalSttService() { }

    // ── State machine ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Begins a new utterance: allocates the PCM16 ring buffer and marks the service as buffering.
    /// Safe to call from the UI thread. If called while an utterance is already in progress, the old
    /// buffer is silently discarded (same semantics as a double-press).
    /// </summary>
    public void StartUtterance()
    {
        lock (_bufferLock)
        {
            _buffer = new byte[MaxBufferBytes];
            _bufferCount = 0;
            _capWarned = false;
        }
        Logger.Log("[STT-local] utterance started -- buffering PCM16");
    }

    /// <summary>
    /// Appends raw 16kHz mono PCM16 audio to the current utterance buffer.
    /// MUST NOT block -- this is called directly from the NAudio capture callback thread.
    /// Chunks that would push the buffer past the 30-second hard cap are silently truncated
    /// (the first 30s is decoded; audio after that is lost with a one-time log warning).
    /// No-op if called outside of a StartUtterance/FinishUtteranceAsync session.
    /// </summary>
    /// <param name="pcm16">PCM16 little-endian bytes at 16kHz mono.</param>
    /// <param name="count">Number of valid bytes in <paramref name="pcm16"/>.</param>
    public void AcceptAudio(byte[] pcm16, int count)
    {
        if (count <= 0) return;
        lock (_bufferLock)
        {
            if (_buffer is null) return; // no utterance in progress

            int space = MaxBufferBytes - _bufferCount;
            if (space <= 0)
            {
                if (!_capWarned)
                {
                    Logger.Log("[STT-local] 30s buffer cap reached -- audio beyond this point will be truncated");
                    _capWarned = true;
                }
                return;
            }

            int take = Math.Min(count, space);
            Buffer.BlockCopy(pcm16, 0, _buffer, _bufferCount, take);
            _bufferCount += take;
        }
    }

    /// <summary>
    /// Stops buffering, decodes the accumulated PCM16 audio on a thread-pool thread, and returns the
    /// transcript. Throws <see cref="ModelNotInstalledException"/> if the model has not been downloaded.
    /// Returns an empty <see cref="LocalSttResult"/> (not an exception) when no audio was captured.
    /// The recognizer is lazy-created on the first call (costs ~1 GB RAM; subsequent calls are fast).
    /// </summary>
    public async Task<LocalSttResult> FinishUtteranceAsync(CancellationToken ct = default)
    {
        byte[] audio;
        int count;
        lock (_bufferLock)
        {
            if (_buffer is null)
            {
                Logger.Log("[STT-local] FinishUtteranceAsync called without a prior StartUtterance -- returning empty");
                return LocalSttResult.Empty;
            }
            audio = _buffer;
            count = _bufferCount;
            _buffer = null;
            _bufferCount = 0;
            _capWarned = false;
        }

        if (count == 0)
        {
            Logger.Log("[STT-local] no audio buffered -- returning empty");
            return LocalSttResult.Empty;
        }

        // An accidental hotkey tap produces a few ms of audio. The native TDT decoder throws an
        // SEHException on near-empty input (verified against the real model), and no real utterance
        // is shorter than this anyway -- return empty without touching (or even loading) the model.
        if (count < MinDecodeBytes)
        {
            Logger.Log($"[STT-local] only {count / 32}ms buffered (< {MinDecodeBytes / 32}ms floor) -- returning empty without decoding");
            return LocalSttResult.Empty;
        }

        OfflineRecognizer recognizer = await EnsureRecognizerAsync(ct).ConfigureAwait(false);

        // Decode off the caller's context (CPU-bound; ~50-75ms for a 3s utterance on a modern CPU).
        var sw = Stopwatch.StartNew();
        LocalSttResult result;
        try
        {
            // Serialize against any OTHER concurrent decode (phone/meeting-notes DecodeAsync) on this SAME
            // shared recognizer — see _decodeGate's doc comment. Held around CreateStream/AcceptWaveform/Decode.
            result = await _decodeGate.RunAsync(() => Task.Run(() =>
            {
                float[] samples = PrepareForDecode(Pcm16ToFloat(audio, count));
                int durationMs = (int)(samples.Length * 1000L / 16_000); // decoded sample-count * ms-per-sample

                using OfflineStream stream = recognizer.CreateStream();
                stream.AcceptWaveform(16_000, samples);
                recognizer.Decode(stream);
                string transcript = stream.Result.Text.Trim();
                return new LocalSttResult(transcript, durationMs, (int)sw.ElapsedMilliseconds);
            }, ct), ct).ConfigureAwait(false);
        }
        catch (System.Runtime.InteropServices.SEHException ex)
        {
            // A native decoder fault must never take down a voice turn: degrade to "heard nothing"
            // and keep the service usable (the recognizer instance stays valid for the next turn).
            Logger.Log($"[STT-local] NATIVE DECODE FAULT (SEHException 0x{ex.ErrorCode:X8}) on {count / 32}ms of audio -- returning empty");
            return LocalSttResult.Empty;
        }

        Logger.Log($"[STT-local] decoded {result.DurationMs}ms audio in {result.DecodeMs}ms -- \"{Trunc(result.Transcript, 80)}\"");
        return result;
    }

    /// <summary>
    /// Decodes a CALLER-OWNED PCM16 buffer through the shared recognizer, WITHOUT touching this service's own
    /// utterance buffer/state. This is the RAM-safe seam for a SECOND audio source (the phone companion): it
    /// reuses the ONE loaded ~1 GB recognizer instance (no per-device recognizer) but takes the audio as a
    /// PARAMETER, so a concurrent desk utterance and a phone utterance can never interleave on a shared buffer.
    /// Same floors/containment as <see cref="FinishUtteranceAsync"/> (200ms min-decode floor; SEH-fault →
    /// empty). <paramref name="pcm16"/> must be 16 kHz mono PCM16 little-endian; <paramref name="count"/> is the
    /// valid byte length.
    /// </summary>
    /// <param name="quiet">
    /// When true, the per-decode log line OMITS the transcript preview (logs duration/decode-time only). The
    /// meeting-notes path (workstream F2) sets this: a meeting is long-form, multi-party, potentially sensitive
    /// content, and the never-log-captured-content rule applies — lengths and timings only. Default false keeps
    /// the existing phone/push-to-talk preview line unchanged.
    /// </param>
    public async Task<LocalSttResult> DecodeAsync(byte[] pcm16, int count, CancellationToken ct = default, bool quiet = false)
    {
        ArgumentNullException.ThrowIfNull(pcm16);
        if (count <= 0)
        {
            Logger.Log("[STT-local] DecodeAsync called with no audio -- returning empty");
            return LocalSttResult.Empty;
        }
        count = Math.Min(count, pcm16.Length);

        // Same near-empty floor as the push-to-talk path: the native TDT decoder SEH-faults on tiny input.
        if (count < MinDecodeBytes)
        {
            Logger.Log($"[STT-local] DecodeAsync: only {count / 32}ms (< {MinDecodeBytes / 32}ms floor) -- returning empty");
            return LocalSttResult.Empty;
        }

        OfflineRecognizer recognizer = await EnsureRecognizerAsync(ct).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        try
        {
            // Serialize against any OTHER concurrent decode (push-to-talk FinishUtteranceAsync, or another
            // DecodeAsync caller) on this SAME shared recognizer — see _decodeGate's doc comment.
            return await _decodeGate.RunAsync(() => Task.Run(() =>
            {
                float[] samples = PrepareForDecode(Pcm16ToFloat(pcm16, count));
                int durationMs = (int)(samples.Length * 1000L / 16_000);
                using OfflineStream stream = recognizer.CreateStream();
                stream.AcceptWaveform(16_000, samples);
                recognizer.Decode(stream);
                string transcript = stream.Result.Text.Trim();
                var r = new LocalSttResult(transcript, durationMs, (int)sw.ElapsedMilliseconds);
                Logger.Log(quiet
                    ? $"[STT-local] decode {r.DurationMs}ms audio in {r.DecodeMs}ms ({transcript.Length} chars)"
                    : $"[STT-local] phone decode {r.DurationMs}ms audio in {r.DecodeMs}ms -- \"{Trunc(transcript, 80)}\"");
                return r;
            }, ct), ct).ConfigureAwait(false);
        }
        catch (System.Runtime.InteropServices.SEHException ex)
        {
            Logger.Log($"[STT-local] phone NATIVE DECODE FAULT (SEHException 0x{ex.ErrorCode:X8}) on {count / 32}ms -- returning empty");
            return LocalSttResult.Empty;
        }
    }

    /// <summary>
    /// Drops the current buffer without decoding. Safe to call from any thread.
    /// Use on barge-in or cancellation to free the buffered audio immediately.
    /// </summary>
    public void CancelUtterance()
    {
        lock (_bufferLock)
        {
            _buffer = null;
            _bufferCount = 0;
            _capWarned = false;
        }
        Logger.Log("[STT-local] utterance cancelled -- buffer dropped");
    }

    // ── Model availability + install ─────────────────────────────────────────────────────────────

    /// <summary>Returns true when the model bundle is present on disk and ready to load.</summary>
    public static bool IsModelInstalled =>
        File.Exists(Path.Combine(ModelDir, TokensFile)) &&
        File.Exists(Path.Combine(ModelDir, EncoderFile));

    /// <summary>
    /// Ensures the model bundle is present on disk, downloading and extracting it if not. Mirrors
    /// the <see cref="LocalTtsService"/> pattern: stream to a temp archive, BZip2-decompress + tar-
    /// extract into a temp directory, then atomically rename into the final location so a torn
    /// download/extract never leaves a half-installed model behind.
    /// </summary>
    /// <param name="progress">
    /// Optional callback invoked periodically with (bytesDownloaded, totalBytes) during the download.
    /// totalBytes is -1 when the server does not advertise a Content-Length.
    /// </param>
    public static async Task EnsureInstalledAsync(
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        if (IsModelInstalled)
            return;

        string root = SttRoot;
        string tmpArchive = Path.Combine(root, $".{ModelName}.download");
        string tmpExtract = Path.Combine(root, $".{ModelName}.extract");
        string final      = Path.Combine(root, ModelName);

        Directory.CreateDirectory(root);
        Logger.Log($"[STT-local] downloading model {ModelName} (~640 MB, one-time)...");
        var sw = Stopwatch.StartNew();
        try
        {
            using (HttpResponseMessage resp = await Http
                .GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? -1L;
                await using FileStream dest = File.Create(tmpArchive);
                await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                var buf = new byte[81_920];
                long downloaded = 0;
                int read;
                while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dest.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    progress?.Invoke(downloaded, total);
                }
            }

            // Verify BEFORE extraction — a corrupted/tampered archive is deleted and never unpacked.
            await VerifyChecksumAsync(tmpArchive, ModelArchiveSha256, "Parakeet STT model archive", ct)
                .ConfigureAwait(false);

            if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, recursive: true);
            Directory.CreateDirectory(tmpExtract);
            await using (FileStream archive = File.OpenRead(tmpArchive))
            await using (var bz2 = new BZip2InputStream(archive))
            {
                await TarFile.ExtractToDirectoryAsync(bz2, tmpExtract, overwriteFiles: true, ct)
                    .ConfigureAwait(false);
            }

            // The archive contains a single top-level "<ModelName>/" folder -- promote atomically.
            string extracted = Directory.EnumerateDirectories(tmpExtract).FirstOrDefault()
                ?? throw new InvalidDataException(
                    $"STT archive for '{ModelName}' contained no model folder");
            if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
            Directory.Move(extracted, final);
            Logger.Log($"[STT-local] model installed in {sw.Elapsed.TotalSeconds:0.0}s -> {final}");
        }
        finally
        {
            try { if (File.Exists(tmpArchive))     File.Delete(tmpArchive); }                       catch { /* best effort */ }
            try { if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, recursive: true); } catch { /* best effort */ }
        }
    }

    // ── Checksum pinning (mirrors Axon.FastPath.MiniLmModelInstaller's pattern) ─────────────────────────

    /// <summary>
    /// Verifies <paramref name="path"/>'s SHA-256 against <paramref name="expectedSha256"/> before the caller
    /// extracts/installs it. When <paramref name="expectedSha256"/> is not a real 64-hex-char pin (still the
    /// placeholder), verification is SKIPPED with a logged warning rather than blocking a legitimate download —
    /// see <see cref="ModelArchiveSha256"/>. On a genuine mismatch, deletes <paramref name="path"/> and throws so
    /// the caller's existing "retry on next startup" behavior kicks in; never leaves a half-verified file in place.
    /// </summary>
    internal static async Task VerifyChecksumAsync(string path, string expectedSha256, string label, CancellationToken ct)
    {
        if (!LooksLikePinnedHash(expectedSha256))
        {
            Logger.Log($"[STT-local] WARNING: no pinned SHA-256 for {label} yet — skipping checksum verification");
            return;
        }
        string actual = await ComputeSha256Async(path, ct).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(path); } catch { /* best effort */ }
            throw new InvalidDataException(
                $"[STT-local] {label}: SHA-256 mismatch. Expected {expectedSha256}, got {actual}. " +
                "Download may have been corrupted or tampered with; deleted — will retry on next startup.");
        }
        Logger.Log($"[STT-local] {label} verified (SHA-256 ok)");
    }

    /// <summary>True when <paramref name="s"/> is a real 64-hex-char SHA-256 digest, not the unset placeholder.</summary>
    internal static bool LooksLikePinnedHash(string s)
    {
        if (string.IsNullOrEmpty(s) || s.Length != 64) return false;
        foreach (char c in s)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    internal static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using FileStream fs = File.OpenRead(path);
        byte[] hash = await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Pre-loads the recognizer in the BACKGROUND so the FIRST real decode doesn't pay the ~2.2s cold-load
    /// inside the turn (Bug 6 — the live log showed "recognizer ready" landing mid-first-decode). No-op when
    /// the model isn't installed (never triggers a download here). Safe to fire-and-forget; logs the load time.
    /// </summary>
    public async Task PrewarmAsync(CancellationToken ct = default)
    {
        if (!IsModelInstalled || _recognizer is not null) return;
        var sw = Stopwatch.StartNew();
        await EnsureRecognizerAsync(ct).ConfigureAwait(false);
        Logger.Log($"[STT-local] pre-warmed in {sw.ElapsedMilliseconds}ms");
    }

    // ── Recognizer lifecycle ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Lazy-creates the <see cref="OfflineRecognizer"/> (one instance, reused across utterances).
    /// Thread-safe via a semaphore. Throws <see cref="ModelNotInstalledException"/> when the model
    /// directory is absent.
    /// </summary>
    private async Task<OfflineRecognizer> EnsureRecognizerAsync(CancellationToken ct)
    {
        if (_recognizer is { } ready) return ready;

        await _recognizerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_recognizer is { } raced) return raced;

            if (!IsModelInstalled)
                throw new ModelNotInstalledException(
                    $"The local STT model '{ModelName}' is not installed. " +
                    $"Call {nameof(EnsureInstalledAsync)} (or check {nameof(IsModelInstalled)}) first.");

            string dir = ModelDir;
            var config = new OfflineRecognizerConfig();

            // Feature extractor: 16kHz, 80-dimensional fbank (standard for Parakeet/NeMo).
            config.FeatConfig.SampleRate = 16_000;
            config.FeatConfig.FeatureDim = 80;

            // NeMo transducer model files.
            config.ModelConfig.Transducer.Encoder = Path.Combine(dir, EncoderFile);
            config.ModelConfig.Transducer.Decoder = Path.Combine(dir, DecoderFile);
            config.ModelConfig.Transducer.Joiner  = Path.Combine(dir, JoinerFile);
            config.ModelConfig.Tokens             = Path.Combine(dir, TokensFile);

            // "nemo_transducer" tells sherpa-onnx to use the NeMo transducer code path (Parakeet/Canary).
            config.ModelConfig.ModelType = "nemo_transducer";

            // Beam search, NOT greedy. Under greedy_search the Parakeet TDT duration head skips long
            // low-energy / pause-gapped regions and the decode collapses to an EMPTY transcript — observed
            // live on 12.6s and 23.5s clips of real speech ("it's not listening to me"). modified_beam_search
            // is markedly more robust on quiet, silence-broken utterances and still runs well under real-time
            // on CPU (a 23s clip decoded in ~1.5s under greedy, so a few seconds under beam on push-to-talk).
            config.DecodingMethod = "modified_beam_search";
            config.MaxActivePaths = 4;

            // Use up to 4 threads; constrain by actual core count so we don't starve the UI.
            config.ModelConfig.NumThreads = Math.Min(4, Environment.ProcessorCount);
            config.ModelConfig.Provider   = "cpu";
            config.ModelConfig.Debug      = 0;

            var recognizer = new OfflineRecognizer(config);
            Logger.Log($"[STT-local] recognizer ready: {ModelName} ({config.ModelConfig.NumThreads} thread(s))");
            _recognizer = recognizer;
            return recognizer;
        }
        finally
        {
            _recognizerGate.Release();
        }
    }

    /// <summary>
    /// True when the recognizer is currently loaded in memory (i.e., <see cref="Unload"/> has NOT been
    /// called since the last decode). False on a newly-constructed service or after <see cref="Unload"/>.
    /// Thread-safe: reads the field under no lock (a stale false-positive on the warm path is harmless;
    /// the lazy-load in <see cref="EnsureRecognizerAsync"/> handles the real guard under the semaphore).
    /// </summary>
    public bool IsWarm => _recognizer is not null;

    /// <summary>
    /// Unloads the recognizer and frees the ~1 GB of resident model RAM. The recognizer is re-created
    /// lazily on the next <see cref="FinishUtteranceAsync"/> or <see cref="PrewarmAsync"/> call — the
    /// service is left in exactly the same state as before the first load (safe to call from any thread).
    /// </summary>
    /// <param name="idleMinutes">
    /// Optional: when provided and &gt; 0, the log message includes the idle duration (e.g. from the
    /// automatic idle-unload timer). Pass 0 or omit to log the generic form.
    /// </param>
    public void Unload(int idleMinutes = 0)
    {
        OfflineRecognizer? old;
        _recognizerGate.Wait();
        try
        {
            old = _recognizer;
            _recognizer = null;
        }
        finally
        {
            _recognizerGate.Release();
        }
        old?.Dispose();
        if (old is not null)
        {
            if (idleMinutes > 0)
                Logger.Log($"[STT-local] recognizer unloaded after {idleMinutes} min idle (frees ~1GB; reloads on next use)");
            else
                Logger.Log("[STT-local] recognizer unloaded -- RAM released");
        }
    }

    public void Dispose()
    {
        Unload();
        _recognizerGate.Dispose();
        _decodeGate.Dispose();
    }

    // ── PCM16 -> float conversion ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Converts <paramref name="count"/> bytes of 16-bit little-endian PCM into normalized [-1, 1] floats.
    /// PURE -- no I/O. Unit-tested in <c>LocalSttServiceTests</c>.
    /// </summary>
    internal static float[] Pcm16ToFloat(byte[] pcm16, int count)
    {
        // count must be even (whole samples); truncate the last odd byte if present.
        int samples = count / 2;
        var floats = new float[samples];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm16[2 * i] | (pcm16[2 * i + 1] << 8));
            floats[i] = s / 32768f;
        }
        return floats;
    }

    /// <summary>
    /// Conditions a captured waveform for the offline TDT decoder, which can collapse to an EMPTY transcript on
    /// long, quiet, silence-padded utterances (observed live on 20s+ clips of real but soft speech). Two cheap
    /// passes that never remove speech: (1) trim LEADING/TRAILING near-silence — a held push-to-talk leaves
    /// seconds of quiet around the words for the decoder to wade through; internal gaps are KEPT — and (2)
    /// amplify a quiet utterance toward full scale (the mic input runs ~-40 dBFS, which starves the acoustic
    /// model). PURE; amplify-only (never attenuates); returns the input unchanged when it can't find speech.
    /// Unit-tested in <c>LocalSttServiceTests</c>.
    /// </summary>
    internal static float[] PrepareForDecode(float[] samples)
    {
        if (samples.Length == 0) return samples;

        // Whole-utterance peak: the trim threshold is RELATIVE to it so a soft talker is never gated out.
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float a = Math.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        if (peak <= 1e-4f) return samples; // essentially silent — nothing to recover

        // Scan 20 ms windows; a window is "voiced" when its RMS clears 10% of the peak (floored above room tone).
        const int sr = 16_000;
        int win = sr * 20 / 1000; // 320 samples
        float thresh = Math.Max(peak * 0.10f, 3e-3f);
        int firstVoiced = -1, lastVoiced = -1;
        for (int start = 0; start < samples.Length; start += win)
        {
            int end = Math.Min(start + win, samples.Length);
            double sum = 0;
            for (int i = start; i < end; i++) sum += (double)samples[i] * samples[i];
            if (Math.Sqrt(sum / (end - start)) >= thresh)
            {
                if (firstVoiced < 0) firstVoiced = start;
                lastVoiced = end;
            }
        }
        if (firstVoiced < 0) return samples; // no voiced window — hand the raw audio to the decoder

        // Keep ~120 ms of padding around the speech span so onsets/offsets are never clipped.
        int pad = sr * 120 / 1000;
        int from = Math.Max(0, firstVoiced - pad);
        int to = Math.Min(samples.Length, lastVoiced + pad);
        int len = to - from;

        var outp = new float[len];
        Array.Copy(samples, from, outp, 0, len);

        // Amplify-only: lift a quiet utterance toward full scale; never attenuate loud audio.
        if (peak < 0.95f)
        {
            float gain = 0.95f / peak;
            for (int i = 0; i < len; i++) outp[i] = Math.Clamp(outp[i] * gain, -1f, 1f);
        }
        return outp;
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}

// ── Result type ──────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The result of one local STT decode pass.
/// </summary>
/// <param name="Transcript">The recognized text (empty string when nothing was heard).</param>
/// <param name="DurationMs">Duration of the decoded audio in milliseconds.</param>
/// <param name="DecodeMs">Wall-clock time the decode took in milliseconds.</param>
public sealed record LocalSttResult(string Transcript, int DurationMs, int DecodeMs)
{
    /// <summary>Sentinel for "nothing to decode" (no audio buffered or no utterance started).</summary>
    public static readonly LocalSttResult Empty = new("", 0, 0);
}

// ── Exception ────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Thrown by <see cref="LocalSttService.FinishUtteranceAsync"/> when the model bundle is not installed.
/// The wiring layer should catch this and either prompt the download (via
/// <see cref="LocalSttService.EnsureInstalledAsync"/>) or fall back to AssemblyAI if a key is present.
/// </summary>
public sealed class ModelNotInstalledException : Exception
{
    public ModelNotInstalledException(string message) : base(message) { }
    public ModelNotInstalledException(string message, Exception inner) : base(message, inner) { }
}
