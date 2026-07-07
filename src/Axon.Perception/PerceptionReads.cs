using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Axon.Perception;

// ── Read DTOs (plain, serializable) ──────────────────────────────────────────

/// <summary>One filesystem entry returned by <see cref="PerceptionReads.ListFiles"/> / <see cref="PerceptionReads.SearchFiles"/>.</summary>
public sealed record FileEntry(string Name, string FullPath, long SizeBytes, DateTime ModifiedUtc, bool IsDirectory);

/// <summary>
/// A capped listing result. <see cref="Truncated"/> is true when more entries matched than the cap returned;
/// <see cref="TotalMatched"/> is how many entries matched in total (counted past the cap up to a ceiling, so the
/// model can say "showing 200 of 537" instead of dumping every entry). Only <see cref="Entries"/> (≤ Cap) carry
/// full detail — keeping a huge folder from flooding the context window every turn.
/// </summary>
public sealed record FileListing(IReadOnlyList<FileEntry> Entries, bool Truncated, int Cap, int TotalMatched);

/// <summary>Metadata for a single path. <see cref="Exists"/> false means nothing was found there.</summary>
public sealed record FileMetadataResult(
    bool Exists, long SizeBytes, DateTime? CreatedUtc, DateTime? ModifiedUtc, string Attributes, bool IsDirectory);

/// <summary>A bounded text preview of a file's bytes (UTF-8, lossy). UNTRUSTED content.</summary>
public sealed record FilePreview(string Text, long FileSizeBytes, int BytesRead, bool Truncated, bool Exists);

/// <summary>
/// On-device PDF extraction result. <see cref="Text"/> is the concatenated per-page text (text layer where
/// present, OCR where a page had none), bounded by the char/page caps. <see cref="PagesOcred"/> tells the
/// caller how many pages needed OCR (0 = a clean digital PDF). UNTRUSTED content — a scanned PDF can carry
/// attacker text rendered as an image, so it flows through the same §12 untrusted-reader chokepoint as a file
/// body. The raw PDF bytes never reach the model — only this extracted text does.
/// </summary>
public sealed record PdfPreview(
    string Text, int PageCount, int PagesReturned, int PagesOcred, bool Truncated, bool Exists, bool Encrypted,
    bool OcrUnavailable, string Note);

/// <summary>A running process snapshot. <see cref="StartUtc"/> is null when start time is inaccessible.</summary>
public sealed record ProcessEntry(int Pid, string Name, double WorkingSetMB, DateTime? StartUtc);

/// <summary>An installed application read from the Uninstall registry keys.</summary>
public sealed record InstalledApp(string Name, string? Version, string? Publisher);

/// <summary>A top-level window enumerated via EnumWindows.</summary>
public sealed record WindowEntry(long Hwnd, string Title, int Pid);

/// <summary>One mounted, ready drive's space figures.</summary>
public sealed record DriveStat(string Name, double FreeGB, double TotalGB);

/// <summary>A system-wide snapshot: drives, memory pressure, and (when present) battery charge.</summary>
public sealed record SystemStats(IReadOnlyList<DriveStat> Drives, double MemoryUsedPercent, double? BatteryPercent);

/// <summary>
/// Read-only system perception (AXON_PRD.md §7.2). Pure reads — files, processes, installed apps,
/// windows, clipboard, and machine stats — with no side effects, no writes, and no network. Every
/// method is defensively guarded so a single inaccessible item (locked file, protected process,
/// headless desktop) degrades gracefully instead of throwing.
///
/// <para>File bodies (<see cref="ReadFile"/>) and clipboard text (<see cref="ReadClipboard"/>) are
/// UNTRUSTED content: their callers mark <c>ContentIsUntrusted</c> so the reasoning plane never folds
/// them straight into the privileged context (§12 layer 5).</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PerceptionReads
{
    /// <summary>
    /// Default maximum number of filesystem entries returned (with full detail) by a single list/search call.
    /// Kept modest: a serialized entry is ~120-150 chars, so 500 entries was ~40k tokens that then rode every
    /// later turn (a real latency source). 200 bounds that while still covering the common case; the result's
    /// <see cref="FileListing.TotalMatched"/> tells the model how many more exist.
    /// </summary>
    public const int DefaultEntryCap = 200;

    /// <summary>How far PAST the cap we keep counting matches (cheaply, no per-file I/O) to report a total, so
    /// a pathologically huge tree can't stall the cheap count; beyond this the total is reported as the ceiling.</summary>
    private const int CountCeiling = 5000;

    /// <summary>Default maximum number of bytes read for a file text preview (64 KiB).</summary>
    public const int DefaultMaxBytes = 64 * 1024;

    /// <summary>Default character budget for extracted PDF text (256 KiB ≈ ~64k tokens), then truncated.</summary>
    public const int DefaultMaxPdfChars = 256 * 1024;

    /// <summary>Default maximum PDF pages extracted in one call (bounds work on a huge/scanned document).</summary>
    public const int DefaultMaxPdfPages = 30;

    /// <summary>Overall wall-clock budget for one PDF extraction; on overrun it returns what it has, truncated.</summary>
    private const int PdfBudgetMs = 60_000;

    /// <summary>Below this many text-layer chars on a page, the layer is treated as too thin and OCR is tried (scanned/image page with a stray caption, watermark, etc.).</summary>
    private const int MinTextLayerChars = 28;

    /// <summary>Max pages OCR'd in one call (OCR is slow, ~0.3–2s/page) so a big scan can't blow the whole budget on the first pages.</summary>
    private const int MaxOcrPages = 15;

    /// <summary>Catalog of Start-menu apps (incl. UWP/Store) merged into <see cref="ListInstalledApps"/>; null = registry only.</summary>
    private readonly StartAppsCatalog? _startApps;

    /// <param name="startApps">
    /// Optional shared <see cref="StartAppsCatalog"/> so installed-app discovery also sees UWP/Store apps the
    /// Uninstall registry omits. When null, only registry apps are reported (the prior behavior).
    /// </param>
    public PerceptionReads(StartAppsCatalog? startApps = null) => _startApps = startApps;

    // ── Filesystem ────────────────────────────────────────────────────────────

    /// <summary>
    /// Enumerates the immediate (or, when <paramref name="recursive"/>, recursive) contents of
    /// <paramref name="path"/>, optionally filtered by a wildcard <paramref name="glob"/> and a
    /// <paramref name="modifiedSinceUtc"/> floor. The result is capped at <paramref name="cap"/> entries
    /// and reports whether it was truncated.
    /// </summary>
    public FileListing ListFiles(
        string path,
        string? glob = null,
        bool recursive = false,
        DateTime? modifiedSinceUtc = null,
        int cap = DefaultEntryCap)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));
        if (cap <= 0)
            cap = DefaultEntryCap;

        var dir = new DirectoryInfo(path);
        if (!dir.Exists)
            return new FileListing(Array.Empty<FileEntry>(), Truncated: false, cap, TotalMatched: 0);

        string pattern = string.IsNullOrWhiteSpace(glob) ? "*" : glob!;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint, // don't chase symlink/junction loops
        };

        var entries = new List<FileEntry>(Math.Min(cap, 64));
        bool truncated = false;
        int total = 0;

        try
        {
            foreach (FileSystemInfo info in dir.EnumerateFileSystemInfos(pattern, options))
            {
                if (entries.Count < cap)
                {
                    // Under the cap: fully describe (applies the modifiedSince filter + does the per-file I/O).
                    FileEntry? entry = TryDescribe(info, modifiedSinceUtc);
                    if (entry is null)
                        continue; // filtered out (too old) or vanished mid-walk — not a match
                    entries.Add(entry);
                    total++;
                }
                else
                {
                    // Past the cap: count matches CHEAPLY (no per-file Length I/O), bounded, to report a total.
                    if (!MatchesModifiedSince(info, modifiedSinceUtc))
                        continue;
                    truncated = true;
                    total++;
                    if (total >= cap + CountCeiling)
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
            // Enumeration started but the root became inaccessible mid-walk: return what we gathered.
        }

        return new FileListing(entries, truncated, cap, total);
    }

    /// <summary>
    /// Recursively finds files under <paramref name="root"/> whose <em>name</em> contains
    /// <paramref name="query"/> (case-insensitive), optionally filtered by <paramref name="modifiedSinceUtc"/>,
    /// capped at <paramref name="cap"/>.
    /// </summary>
    public FileListing SearchFiles(
        string root,
        string query,
        DateTime? modifiedSinceUtc = null,
        int cap = DefaultEntryCap)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("Root is required.", nameof(root));
        if (query is null)
            throw new ArgumentException("Query is required.", nameof(query));
        if (cap <= 0)
            cap = DefaultEntryCap;

        var dir = new DirectoryInfo(root);
        if (!dir.Exists)
            return new FileListing(Array.Empty<FileEntry>(), Truncated: false, cap, TotalMatched: 0);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        var entries = new List<FileEntry>(Math.Min(cap, 64));
        bool truncated = false;
        int total = 0;
        // Precompute the punctuation/space-insensitive form of the query so "AMS 598" matches "AMS-598"/"AMS598".
        string normalizedQuery = NormalizeName(query);

        try
        {
            foreach (FileSystemInfo info in dir.EnumerateFileSystemInfos("*", options))
            {
                if (!NameMatches(info.Name, query, normalizedQuery))
                    continue;

                if (entries.Count < cap)
                {
                    FileEntry? entry = TryDescribe(info, modifiedSinceUtc);
                    if (entry is null)
                        continue;
                    entries.Add(entry);
                    total++;
                }
                else
                {
                    if (!MatchesModifiedSince(info, modifiedSinceUtc))
                        continue;
                    truncated = true;
                    total++;
                    if (total >= cap + CountCeiling)
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
        }

        return new FileListing(entries, truncated, cap, total);
    }

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> bytes of <paramref name="path"/> and decodes them as
    /// UTF-8 (lossy: invalid sequences become the replacement char). UNTRUSTED content.
    /// </summary>
    public FilePreview ReadFile(string path, int maxBytes = DefaultMaxBytes)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));
        if (maxBytes <= 0)
            maxBytes = DefaultMaxBytes;

        var file = new FileInfo(path);
        if (!file.Exists)
            return new FilePreview(string.Empty, FileSizeBytes: 0, BytesRead: 0, Truncated: false, Exists: false);

        long fileSize = SafeLength(file);
        var buffer = new byte[maxBytes];
        int read;
        using (FileStream stream = file.Open(new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete, // tolerate a file open elsewhere
        }))
        {
            read = ReadAtMost(stream, buffer, maxBytes);
        }

        // Lossy UTF-8 decode so arbitrary/binary bytes never throw.
        var lossy = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        string text = lossy.GetString(buffer, 0, read);
        bool truncated = fileSize > read;
        return new FilePreview(text, fileSize, read, truncated, Exists: true);
    }

    /// <summary>
    /// Extracts a PDF's text ON-DEVICE (so the raw PDF never costs Claude tokens): the embedded text layer per
    /// page via PdfPig (accurate + instant for digital PDFs), falling back to rendering the page and running
    /// Windows OCR (<see cref="Windows.Media.Ocr"/>) for pages that carry no text (scanned/image-only). Bounded
    /// by <paramref name="maxChars"/>, <paramref name="maxPages"/>, and an overall wall-clock budget. Encrypted
    /// or unreadable PDFs degrade gracefully (never throw into the tool loop except a genuine open failure).
    /// Result is UNTRUSTED content.
    /// </summary>
    public async Task<PdfPreview> ReadPdfAsync(
        string path, int maxChars = DefaultMaxPdfChars, int maxPages = DefaultMaxPdfPages,
        bool forceOcr = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));
        if (maxChars <= 0) maxChars = DefaultMaxPdfChars;
        if (maxPages <= 0) maxPages = DefaultMaxPdfPages;

        if (!File.Exists(path))
            return new PdfPreview(string.Empty, 0, 0, 0, Truncated: false, Exists: false, Encrypted: false, OcrUnavailable: false, Note: "File not found.");

        UglyToad.PdfPig.PdfDocument doc;
        try
        {
            doc = UglyToad.PdfPig.PdfDocument.Open(path);
        }
        catch (Exception ex) when (IsEncryptedPdf(ex))
        {
            // Password-protected: we won't brute-force it; report it so the model can ask the user.
            return new PdfPreview(string.Empty, 0, 0, 0, Truncated: false, Exists: true, Encrypted: true, OcrUnavailable: false,
                Note: "This PDF is password-protected; it can't be read without the password.");
        }
        // A non-encrypted open failure (corrupt/not-a-PDF) propagates so the tool returns a clean error.

        // Is an on-device OCR engine actually usable here (Win11 22000+ AND a language pack installed)? Checked once.
        bool ocrEngineAvailable = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && OcrEngineAvailable();

        using (doc)
        {
            int pageCount = doc.NumberOfPages;
            int pagesToRead = Math.Min(pageCount, maxPages);
            bool truncated = pageCount > pagesToRead;
            int pagesReturned = 0;
            int pagesOcred = 0;
            bool wantedOcrButUnavailable = false;
            var sb = new StringBuilder();
            var clock = Stopwatch.StartNew();

            for (int i = 1; i <= pagesToRead; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.ElapsedMilliseconds > PdfBudgetMs)
                {
                    truncated = true;
                    break;
                }

                string text = ExtractPageText(doc, i, out double pageArea);
                // OCR when forced, or when the embedded text layer is too THIN or looks like GARBAGE (a scanned
                // page often has a stray header/watermark/misencoded layer that isn't the real content) — not
                // only when it's completely empty. This is what makes OCR reliably kick in for PDFs that need it.
                bool needsOcr = forceOcr || TextLayerLooksThin(text, pageArea) || TextLayerLooksGarbage(text);
                if (needsOcr)
                {
                    if (!ocrEngineAvailable)
                    {
                        wantedOcrButUnavailable = true;
                    }
                    else if (pagesOcred < MaxOcrPages && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                    {
                        // (ocrEngineAvailable already implies this version; the explicit guard satisfies CA1416.)
                        string ocr = await OcrPdfPageAsync(path, i - 1, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(ocr))
                        {
                            // Prefer OCR when the layer was thin/garbage; under forceOcr keep whichever is longer.
                            text = (forceOcr && ocr.Length < text.Length) ? text : ocr;
                            pagesOcred++;
                        }
                    }
                    else
                    {
                        truncated = true; // hit the OCR-page cap; more scanned pages remain unread
                    }
                }

                if (!string.IsNullOrWhiteSpace(text))
                {
                    sb.Append("\n\n[Page ").Append(i).Append("]\n").Append(text.Trim());
                    pagesReturned++;
                }

                if (sb.Length >= maxChars)
                {
                    truncated = true;
                    break;
                }
            }

            string result = sb.ToString().Trim();
            if (result.Length > maxChars)
            {
                result = result.Substring(0, maxChars);
                truncated = true;
            }

            bool ocrUnavailable = wantedOcrButUnavailable && pagesOcred == 0;
            string note = BuildPdfNote(pagesOcred, ocrUnavailable, truncated);
            return new PdfPreview(result, pageCount, pagesReturned, pagesOcred, truncated, Exists: true, Encrypted: false, ocrUnavailable, note);
        }
    }

    /// <summary>PdfPig text-layer extraction for one (1-based) page, word-joined for proper spacing; "" on any failure. Also reports the page area (points²) for the thin-layer density heuristic.</summary>
    private static string ExtractPageText(UglyToad.PdfPig.PdfDocument doc, int pageNumber, out double pageArea)
    {
        pageArea = 0;
        try
        {
            UglyToad.PdfPig.Content.Page page = doc.GetPage(pageNumber);
            pageArea = page.Width * page.Height;
            return string.Join(" ", page.GetWords().Select(w => w.Text));
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// True when a page's text layer is too THIN to be the real content — below an absolute char floor, or below
    /// a density floor (chars per 10k points²; a real text page is well above ~0.5, a stray label on a full-page
    /// image is far below). Such pages should be OCR'd.
    /// </summary>
    private static bool TextLayerLooksThin(string text, double pageArea)
    {
        string t = text.Trim();
        if (t.Length < MinTextLayerChars)
            return true;
        double density = t.Length / Math.Max(1.0, pageArea / 10_000.0);
        return density < 0.5;
    }

    /// <summary>
    /// True when the extracted text is mostly NON-textual (control/replacement/odd glyphs) — a misencoded or
    /// junk text layer where the real content is in the page image. Conservative: only judges when there's
    /// enough to assess, and CJK/digits count as text (so non-Latin documents aren't misflagged).
    /// </summary>
    private static bool TextLayerLooksGarbage(string text)
    {
        int printable = 0, total = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
                continue;
            total++;
            if (char.IsLetterOrDigit(c) || char.IsPunctuation(c))
                printable++;
        }
        if (total < 8)
            return false; // too little to judge; the thinness check already covers it
        return (double)printable / total < 0.6;
    }

    /// <summary>Whether an on-device OCR engine can be created for the user's languages (false = no language pack installed).</summary>
    [SupportedOSPlatform("windows10.0.22000.0")]
    private static bool OcrEngineAvailable()
    {
        try { return Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages() is not null; }
        catch { return false; }
    }

    /// <summary>Builds the human-readable note so the model can always tell the user how the PDF text was obtained.</summary>
    private static string BuildPdfNote(int pagesOcred, bool ocrUnavailable, bool truncated)
    {
        if (ocrUnavailable)
            return "Some pages look like scanned images but no OCR language pack is installed, so their text " +
                   "couldn't be read. Install a Windows OCR language pack (Settings → Time & language → Language) to enable it.";
        string main = pagesOcred > 0
            ? $"OCR was used on {pagesOcred} page(s) (scanned/image content); the rest came from the text layer."
            : "Text was read directly from the PDF's text layer.";
        return truncated ? main + " Output was truncated — more pages/characters remain." : main;
    }

    /// <summary>True if <paramref name="ex"/> indicates a password-protected PDF (matched by type name so it is
    /// robust across PdfPig versions/namespaces).</summary>
    private static bool IsEncryptedPdf(Exception ex) =>
        ex.GetType().Name.IndexOf("Encrypted", StringComparison.OrdinalIgnoreCase) >= 0 ||
        ex.Message.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// Renders one (0-based) PDF page with the built-in <see cref="Windows.Data.Pdf"/> engine and OCRs it with
    /// <see cref="Windows.Media.Ocr"/> — all on-device, no network, no NuGet. Returns "" when no OCR language
    /// pack is installed or on any failure, so a single bad/scanned page never aborts the whole document.
    /// </summary>
    [SupportedOSPlatform("windows10.0.22000.0")]
    private static async Task<string> OcrPdfPageAsync(string path, int pageIndexZeroBased, CancellationToken ct)
    {
        try
        {
            Windows.Media.Ocr.OcrEngine? engine = Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null)
                return string.Empty; // no OCR language pack for the user's languages

            Windows.Storage.StorageFile file =
                await Windows.Storage.StorageFile.GetFileFromPathAsync(path).AsTask(ct).ConfigureAwait(false);
            // WinRT PdfDocument is ref-counted, not IDisposable — do NOT wrap it in `using`.
            Windows.Data.Pdf.PdfDocument pdf =
                await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file).AsTask(ct).ConfigureAwait(false);
            if (pageIndexZeroBased < 0 || pageIndexZeroBased >= (int)pdf.PageCount)
                return string.Empty;

            using Windows.Data.Pdf.PdfPage page = pdf.GetPage((uint)pageIndexZeroBased);
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            // Render at ~2x page width so small fonts OCR cleanly.
            var renderOptions = new Windows.Data.Pdf.PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, page.Size.Width * 2),
            };
            await page.RenderToStreamAsync(stream, renderOptions).AsTask(ct).ConfigureAwait(false);

            Windows.Graphics.Imaging.BitmapDecoder decoder =
                await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
            // OcrEngine requires a Bgra8 (or Gray8) bitmap — ask the decoder for Bgra8 explicitly.
            using Windows.Graphics.Imaging.SoftwareBitmap bitmap =
                await decoder.GetSoftwareBitmapAsync(
                    Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);

            Windows.Media.Ocr.OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
            return result?.Text ?? string.Empty;
        }
        catch
        {
            return string.Empty; // any render/OCR failure on a page is non-fatal — skip it
        }
    }

    /// <summary>Reports existence, size, timestamps (UTC), and attributes for a single path.</summary>
    public FileMetadataResult FileMetadata(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));

        var file = new FileInfo(path);
        if (file.Exists)
        {
            return new FileMetadataResult(
                Exists: true,
                SizeBytes: SafeLength(file),
                CreatedUtc: ToUtc(() => file.CreationTimeUtc),
                ModifiedUtc: ToUtc(() => file.LastWriteTimeUtc),
                Attributes: SafeAttributes(file),
                IsDirectory: false);
        }

        var dir = new DirectoryInfo(path);
        if (dir.Exists)
        {
            return new FileMetadataResult(
                Exists: true,
                SizeBytes: 0,
                CreatedUtc: ToUtc(() => dir.CreationTimeUtc),
                ModifiedUtc: ToUtc(() => dir.LastWriteTimeUtc),
                Attributes: SafeAttributes(dir),
                IsDirectory: true);
        }

        return new FileMetadataResult(Exists: false, SizeBytes: 0, CreatedUtc: null, ModifiedUtc: null,
            Attributes: string.Empty, IsDirectory: false);
    }

    // ── Processes ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Snapshots running processes, optionally filtered to those whose name contains
    /// <paramref name="nameFilter"/> (case-insensitive). Per-process access failures are swallowed so a
    /// protected/elevated process never aborts the whole enumeration.
    /// </summary>
    public IReadOnlyList<ProcessEntry> ListProcesses(string? nameFilter = null, string? sortBy = null, int limit = 0)
    {
        var result = new List<ProcessEntry>(128);
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception)
        {
            return result;
        }

        foreach (Process p in processes)
        {
            try
            {
                string name = p.ProcessName;
                if (!string.IsNullOrEmpty(nameFilter) &&
                    name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                double wsMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 2);
                DateTime? start = null;
                try { start = p.StartTime.ToUniversalTime(); }
                catch { /* Access denied / process exited: leave start null. */ }

                result.Add(new ProcessEntry(p.Id, name, wsMb, start));
            }
            catch (Exception)
            {
                // Win32Exception (access denied), InvalidOperationException (exited): skip this one.
            }
            finally
            {
                p.Dispose();
            }
        }

        // Optional: sort by memory (working set, desc) and cap — so "top N by RAM" returns a clean
        // list instead of dumping every process (a board table binding 200 rows is useless).
        if (string.Equals(sortBy, "memory", StringComparison.OrdinalIgnoreCase))
            result.Sort((a, b) => b.WorkingSetMB.CompareTo(a.WorkingSetMB));
        if (limit > 0 && result.Count > limit)
            return result.GetRange(0, limit);

        return result;
    }

    // ── Installed apps (read-only registry) ──────────────────────────────────────

    /// <summary>
    /// Reads installed applications from the Uninstall registry keys (HKLM + HKCU, 64- and 32-bit views), MERGES
    /// in the Start-menu/UWP catalog (so Store apps like Camera/Photos/Notion appear — the registry omits them),
    /// dedupes by display name, optionally filters to those whose name matches <paramref name="nameFilter"/>
    /// (punctuation-insensitive), and caps the result at <paramref name="maxResults"/>. Filtering + capping keep
    /// "is X installed?" from dumping hundreds of apps into the model's context (a real latency source). Pure read.
    /// </summary>
    public IReadOnlyList<InstalledApp> ListInstalledApps(string? nameFilter = null, int maxResults = 100)
    {
        if (maxResults <= 0)
            maxResults = 100;
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var byName = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);

        (RegistryHive hive, RegistryView view)[] sources =
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Registry64),
            (RegistryHive.CurrentUser, RegistryView.Registry32),
        };

        foreach ((RegistryHive hive, RegistryView view) in sources)
        {
            try
            {
                using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
                using RegistryKey? root = baseKey.OpenSubKey(uninstall, writable: false);
                if (root is null)
                    continue;

                foreach (string subName in root.GetSubKeyNames())
                {
                    try
                    {
                        using RegistryKey? sub = root.OpenSubKey(subName, writable: false);
                        if (sub is null)
                            continue;

                        var name = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name))
                            continue; // Components without a display name are not user-facing apps.

                        // Skip system updates/patches (mirrors Add/Remove Programs' own filtering).
                        if (sub.GetValue("SystemComponent") is int sc && sc == 1)
                            continue;

                        var version = sub.GetValue("DisplayVersion") as string;
                        var publisher = sub.GetValue("Publisher") as string;

                        if (!byName.ContainsKey(name))
                            byName[name] = new InstalledApp(name.Trim(), Trim(version), Trim(publisher));
                    }
                    catch (Exception)
                    {
                        // Unreadable sub-key: skip it.
                    }
                }
            }
            catch (Exception)
            {
                // Hive/view unavailable on this machine: skip.
            }
        }

        // Merge in Start-menu/UWP apps the Uninstall registry doesn't list (Camera, Photos, Store apps, …).
        if (_startApps is not null)
        {
            foreach (StartApp sa in _startApps.Apps)
                if (!byName.ContainsKey(sa.Name))
                    byName[sa.Name] = new InstalledApp(sa.Name, Version: null, Publisher: "Windows app");
        }

        IEnumerable<InstalledApp> apps = byName.Values;
        if (!string.IsNullOrWhiteSpace(nameFilter))
        {
            string nf = NormalizeName(nameFilter);
            if (nf.Length > 0)
                apps = apps.Where(a =>
                    a.Name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    NormalizeName(a.Name).Contains(nf, StringComparison.Ordinal));
        }

        var result = apps
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
        return result;
    }

    // ── Windows ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Enumerates top-level windows via EnumWindows. When <paramref name="visibleOnly"/> (default) only
    /// visible windows with a non-empty title are returned.
    /// </summary>
    public IReadOnlyList<WindowEntry> EnumerateWindows(bool visibleOnly = true) =>
        Win32Perception.EnumerateWindows(visibleOnly);

    // ── Clipboard (STA) ─────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the current clipboard text, or an empty string when the clipboard is empty, holds
    /// non-text content, or is momentarily locked by another process. UNTRUSTED content.
    ///
    /// <para>Clipboard access requires an STA thread, so the read is marshalled onto a dedicated
    /// single-threaded-apartment thread which is joined before returning.</para>
    /// </summary>
    public string ReadClipboard()
    {
        string text = string.Empty;
        Exception? captured = null;

        var staThread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Forms.Clipboard.ContainsText())
                    text = System.Windows.Forms.Clipboard.GetText() ?? string.Empty;
            }
            catch (Exception ex)
            {
                // The clipboard can be transiently locked (ExternalException) or unavailable on a
                // headless/session-0 desktop. Treat any failure as "no text".
                captured = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        // Bound the join so a wedged clipboard owner can never hang the caller indefinitely.
        if (!staThread.Join(TimeSpan.FromSeconds(5)))
            return string.Empty;

        _ = captured; // Intentionally swallowed: absence of text is a valid, non-error outcome.
        return text;
    }

    // ── System stats ────────────────────────────────────────────────────────────

    /// <summary>
    /// Snapshots per-drive free/total space (ready, fixed/removable drives only), system memory pressure,
    /// and battery charge (null on a desktop / when no battery is present).
    /// </summary>
    public SystemStats GetSystemStats()
    {
        // Hard wall-clock guard: a single pathological fixed drive (e.g. a failing/SMR disk that hangs
        // on IsReady) can never blow the budget. The DriveType.Fixed filter inside SnapshotFixedDrives
        // is the root-cause fix; this bounded Task.Run is the belt-and-suspenders tail-latency cap.
        List<DriveStat> drives;
        try
        {
            var t = Task.Run(SnapshotFixedDrives);
            drives = t.Wait(TimeSpan.FromMilliseconds(250)) ? t.Result : new List<DriveStat>();
        }
        catch (Exception)
        {
            drives = new List<DriveStat>();
        }

        double memoryUsedPercent = ComputeMemoryUsedPercent();
        double? battery = TryGetBatteryPercent();

        return new SystemStats(drives, memoryUsedPercent, battery);
    }

    /// <summary>
    /// Snapshots free/total space for FIXED drives only. DriveType is a cached, non-blocking property,
    /// so checking it FIRST means we never issue device I/O against a removable card reader, an empty
    /// optical drive, or a disconnected network/mapped drive — each of which can block for seconds on
    /// IsReady / AvailableFreeSpace (the actual get_system_stats latency bug).
    /// </summary>
    private static List<DriveStat> SnapshotFixedDrives()
    {
        var drives = new List<DriveStat>(4);
        try
        {
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed)
                        continue;
                    if (!d.IsReady)
                        continue;
                    double freeGb = Math.Round(d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 2);
                    double totalGb = Math.Round(d.TotalSize / (1024.0 * 1024.0 * 1024.0), 2);
                    if (totalGb <= 0)
                        continue;
                    drives.Add(new DriveStat(d.Name, freeGb, totalGb));
                }
                catch (Exception)
                {
                    // Drive went away between GetDrives() and the read, or a probe threw: skip it.
                }
            }
        }
        catch (Exception)
        {
        }

        return drives;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Cheap match test (no per-file Length I/O) used to COUNT matches past the cap: applies only the
    /// modifiedSince floor; a vanished/inaccessible entry counts as no-match. Used for <c>TotalMatched</c>.</summary>
    private static bool MatchesModifiedSince(FileSystemInfo info, DateTime? modifiedSinceUtc)
    {
        if (modifiedSinceUtc is not { } floor)
            return true;
        try { return info.LastWriteTimeUtc >= floor; }
        catch { return false; }
    }

    /// <summary>
    /// True if <paramref name="name"/> matches the search query either as a raw case-insensitive substring OR as
    /// a NORMALIZED substring (both lowercased with spaces/punctuation stripped) — so a spoken "AMS 598" finds
    /// "AMS-598"/"AMS598"/"ams_598". <paramref name="normalizedQuery"/> is precomputed to avoid per-candidate work.
    /// </summary>
    private static bool NameMatches(string name, string rawQuery, string normalizedQuery)
    {
        if (string.IsNullOrEmpty(rawQuery))
            return true;
        if (name.IndexOf(rawQuery, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if (normalizedQuery.Length == 0)
            return false;
        return NormalizeName(name).Contains(normalizedQuery, StringComparison.Ordinal);
    }

    /// <summary>Lowercases and strips every non-alphanumeric char (space, -, _, ., …) for punctuation-insensitive matching.</summary>
    internal static string NormalizeName(string s)
    {
        if (string.IsNullOrEmpty(s))
            return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static FileEntry? TryDescribe(FileSystemInfo info, DateTime? modifiedSinceUtc)
    {
        try
        {
            DateTime modUtc = info.LastWriteTimeUtc;
            if (modifiedSinceUtc is { } floor && modUtc < floor)
                return null;

            bool isDir = (info.Attributes & FileAttributes.Directory) == FileAttributes.Directory;
            long size = !isDir && info is FileInfo fi ? SafeLength(fi) : 0;
            return new FileEntry(info.Name, info.FullName, size, modUtc, isDir);
        }
        catch (Exception)
        {
            return null; // Entry vanished or is inaccessible mid-walk.
        }
    }

    private static long SafeLength(FileInfo file)
    {
        try { return file.Length; }
        catch (Exception) { return 0; }
    }

    private static string SafeAttributes(FileSystemInfo info)
    {
        try { return info.Attributes.ToString(); }
        catch (Exception) { return string.Empty; }
    }

    private static DateTime? ToUtc(Func<DateTime> get)
    {
        try { return get(); }
        catch (Exception) { return null; }
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static int ReadAtMost(Stream stream, byte[] buffer, int max)
    {
        int total = 0;
        while (total < max)
        {
            int n = stream.Read(buffer, total, max - total);
            if (n == 0)
                break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// Computes used-memory percent. Prefers the WinRT-free GlobalMemoryStatusEx P/Invoke (cheap, always
    /// present); never returns 0 or &gt;100 on a healthy box, but is clamped defensively.
    /// </summary>
    private static double ComputeMemoryUsedPercent()
    {
        try
        {
            var status = Win32Perception.MEMORYSTATUSEX.Create();
            if (Win32Perception.GlobalMemoryStatusEx(ref status) && status.ullTotalPhys > 0)
            {
                // dwMemoryLoad is the OS's own used-memory percentage (0..100).
                double load = status.dwMemoryLoad;
                if (load <= 0)
                {
                    double used = status.ullTotalPhys - status.ullAvailPhys;
                    load = used / status.ullTotalPhys * 100.0;
                }
                return Math.Clamp(Math.Round(load, 2), 0.01, 100.0);
            }
        }
        catch (Exception)
        {
        }

        // Fallback: report the current process footprint against (unknown) — keep it in-range, non-zero.
        return 0.01;
    }

    private static double? TryGetBatteryPercent()
    {
        try
        {
            System.Windows.Forms.PowerStatus power = System.Windows.Forms.SystemInformation.PowerStatus;
            if (power.BatteryChargeStatus == System.Windows.Forms.BatteryChargeStatus.NoSystemBattery)
                return null;

            float life = power.BatteryLifePercent; // 1.0 == 100%; 255/Unknown surfaces as >1.
            if (life < 0 || life > 1.0f)
                return null;
            return Math.Round(life * 100.0, 1);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
