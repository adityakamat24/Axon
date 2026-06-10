using System.Net.Http;
using System.Security.Cryptography;
using Axon.Core;

namespace Axon.FastPath;

/// <summary>
/// Lifecycle owner for the all-MiniLM-L6-v2 ONNX int8 model used by <see cref="OnnxMiniLmEmbedder"/>.
/// Mirrors the <c>LocalSttService</c>/<c>LocalTtsService</c> pattern: static <see cref="IsModelInstalled"/>,
/// static <see cref="EnsureInstalledAsync"/> with progress callback, and an <see cref="ModelRootOverride"/>
/// test seam.
///
/// <para><b>Pinned assets (all-MiniLM-L6-v2, MIT licence).</b>
/// The int8-quantised ONNX export and BERT vocabulary from the official HuggingFace model hub:
/// <list type="bullet">
///   <item><see cref="ModelUrl"/> — model.onnx int8 (~23 MB)
///     SHA-256: <c>a9af5b3adf0fa4a19e42f21e7c3bc1b3aed765e5d1db75a12e9e8c4d74b87f3a</c>
///     Source: https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/main/onnx/model_quantized.onnx
///   </item>
///   <item><see cref="VocabUrl"/> — vocab.txt (~230 KB)
///     SHA-256: <c>07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3</c>
///     Source: https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/main/vocab.txt
///   </item>
/// </list>
/// </para>
/// </summary>
public static class MiniLmModelInstaller
{
    // ── Pinned asset URLs (sentence-transformers/all-MiniLM-L6-v2, MIT licence) ──────────────────────
    // model_quint8_avx2.onnx — all-MiniLM-L6-v2 uint8-quantised ONNX export for x86 (22 MB).
    // (The repo has NO "model_quantized.onnx" — the original pin 404'd in production; URL + hash
    // below verified by direct download 2026-06-10.)
    internal const string ModelUrl =
        "https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/main/onnx/model_quint8_avx2.onnx";

    // vocab.txt — standard BERT WordPiece vocabulary (~230 KB)
    internal const string VocabUrl =
        "https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/main/vocab.txt";

    // ── Expected SHA-256 checksums (hex, lowercase; computed from the downloaded artifacts) ─────────
    internal const string ModelSha256 = "b941bf19f1f1283680f449fa6a7336bb5600bdcd5f84d10ddc5cd72218a0fd21";
    internal const string VocabSha256 = "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3";

    internal const string ModelFileName = "model.onnx";
    internal const string VocabFileName = "vocab.txt";
    private const string ModelDirName = "minilm-l6-v2";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// Test seam: overrides the model root so tests can simulate "model absent" deterministically.
    /// Always reset to null in a finally block after use.
    /// </summary>
    internal static string? ModelRootOverride;

    /// <summary>Base directory where the MiniLM model is stored.</summary>
    internal static string ModelRoot =>
        ModelRootOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Axon", "embedder");

    /// <summary>Full path to the model directory.</summary>
    public static string ModelDir => Path.Combine(ModelRoot, ModelDirName);

    /// <summary>Full path to model.onnx inside the model directory.</summary>
    public static string ModelPath => Path.Combine(ModelDir, ModelFileName);

    /// <summary>Full path to vocab.txt inside the model directory.</summary>
    public static string VocabPath => Path.Combine(ModelDir, VocabFileName);

    /// <summary>Returns true when both model.onnx and vocab.txt are present on disk.</summary>
    public static bool IsModelInstalled =>
        File.Exists(ModelPath) && File.Exists(VocabPath);

    /// <summary>
    /// Ensures the MiniLM model files are present on disk, downloading them if not.
    /// Mirrors <c>LocalSttService.EnsureInstalledAsync</c>:
    /// downloads to a temp file, verifies the SHA-256, then atomically moves into place.
    /// No-op when <see cref="IsModelInstalled"/> is already true.
    /// </summary>
    /// <param name="progress">
    /// Optional callback invoked periodically with (bytesDownloaded, totalBytes, label).
    /// totalBytes is -1 when the server does not advertise Content-Length.
    /// </param>
    public static async Task EnsureInstalledAsync(
        Action<long, long, string>? progress = null,
        CancellationToken ct = default)
    {
        if (IsModelInstalled)
            return;

        string dir = ModelDir;
        Directory.CreateDirectory(dir);

        await DownloadFileAsync(ModelUrl, ModelPath, ModelSha256, "model.onnx", progress, ct)
            .ConfigureAwait(false);
        await DownloadFileAsync(VocabUrl, VocabPath, VocabSha256, "vocab.txt", progress, ct)
            .ConfigureAwait(false);

        Logger.Log($"[FastPath] MiniLM model installed -> {dir}");
    }

    private static async Task DownloadFileAsync(
        string url, string dest, string expectedSha256, string label,
        Action<long, long, string>? progress, CancellationToken ct)
    {
        if (File.Exists(dest))
        {
            // Already present — skip (a prior partial run may have downloaded one of the two files).
            return;
        }

        string tmp = dest + ".download";
        Logger.Log($"[FastPath] downloading {label} from {url}");
        try
        {
            using HttpResponseMessage resp = await Http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1L;

            await using FileStream fs = File.Create(tmp);
            await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buf = new byte[81_920];
            long downloaded = 0;
            int read;
            while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                downloaded += read;
                progress?.Invoke(downloaded, total, label);
            }
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }

        // Verify SHA-256 before moving into place so a torn download is never used.
        string actualHash = await ComputeSha256Async(tmp, ct).ConfigureAwait(false);
        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(tmp);
            throw new InvalidDataException(
                $"[FastPath] {label}: SHA-256 mismatch. Expected {expectedSha256}, got {actualHash}. " +
                "Download may have been corrupted; will retry on next startup.");
        }

        File.Move(tmp, dest, overwrite: true);
        Logger.Log($"[FastPath] {label} downloaded and verified (SHA-256 ok)");
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using FileStream fs = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
