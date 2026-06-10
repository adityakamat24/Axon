using System.Diagnostics;
using System.Text.Json;
using System.Runtime.Versioning;
using Axon.Actions;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline coverage of the nine read-only perception tools (Axon.Actions) over the real
/// <see cref="PerceptionReads"/> (Axon.Perception) — AXON_PRD.md §7.2. No network, no live APIs.
///
/// <para>The filesystem tools (<c>list_files</c>/<c>search_files</c>/<c>read_file</c>/<c>file_metadata</c>)
/// declare an <see cref="CapabilityScope.FsRead"/> rooted at the user profile, so the temp tree these
/// tests seed lives <em>inside</em> the user profile: that keeps the scope honest (a path the §12
/// enforcer would accept) while the tests invoke each tool directly. Assertions are written to stay
/// robust on a headless/CI desktop (no assumption that a clipboard, battery, or any particular window
/// exists).</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PerceptionToolTests : IDisposable
{
    private readonly PerceptionReads _reads = new();
    private readonly string _tempRoot;
    private readonly string _subDir;
    private readonly string _oldFile;
    private readonly string _newPdf;
    private readonly string _newTxt;
    private readonly DateTime _cutoffUtc;

    public PerceptionToolTests()
    {
        // Seed the tree UNDER the user profile so the tools' real UserProfile-rooted FsRead scope contains
        // it (the enforcer would pass), per the component spec.
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _tempRoot = Path.Combine(profile, ".axon-perctest-" + Guid.NewGuid().ToString("N"));
        _subDir = Path.Combine(_tempRoot, "sub");
        Directory.CreateDirectory(_subDir);

        // An "old" file, then a clear time gap, then "new" files. modifiedSince filters off the old one.
        _oldFile = Path.Combine(_tempRoot, "old-report.txt");
        File.WriteAllText(_oldFile, "old content");
        var oldStamp = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(_oldFile, oldStamp);

        _cutoffUtc = DateTime.UtcNow.AddDays(-1);

        _newTxt = Path.Combine(_tempRoot, "notes.txt");
        File.WriteAllText(_newTxt, "hello perception world");

        _newPdf = Path.Combine(_tempRoot, "invoice-2026.pdf");
        File.WriteAllText(_newPdf, "%PDF-1.7 fake pdf body");

        // A nested file so search_files (recursive) has something to find beneath a subdirectory.
        File.WriteAllText(Path.Combine(_subDir, "nested-invoice.pdf"), "nested");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static JsonElement Input(object obj) =>
        JsonSerializer.SerializeToElement(obj);

    private static JsonDocument Parse(ToolResult r) => JsonDocument.Parse(r.Content);

    // ── list_files ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListFiles_ReturnsSeededEntries_WithSizesAndTimestamps()
    {
        var tool = new ListFilesTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t1", Input(new { path = _tempRoot }));

        Assert.False(r.IsError);
        Assert.False(r.ContentIsUntrusted);

        using JsonDocument doc = Parse(r);
        JsonElement entries = doc.RootElement.GetProperty("entries");
        var names = entries.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();

        Assert.Contains("notes.txt", names);
        Assert.Contains("invoice-2026.pdf", names);
        Assert.Contains("sub", names); // the subdirectory entry

        // notes.txt carries a real, positive size and a modified timestamp.
        JsonElement notes = entries.EnumerateArray().First(e => e.GetProperty("name").GetString() == "notes.txt");
        Assert.True(notes.GetProperty("sizeBytes").GetInt64() > 0);
        Assert.False(notes.GetProperty("isDirectory").GetBoolean());
        Assert.True(notes.GetProperty("modifiedUtc").GetDateTime() > DateTime.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task ListFiles_HonorsModifiedSince_FiltersOutOldFile()
    {
        var tool = new ListFilesTool(_reads);
        ToolResult r = await tool.ExecuteAsync(
            "t2", Input(new { path = _tempRoot, modifiedSinceUtc = _cutoffUtc.ToString("o") }));

        using JsonDocument doc = Parse(r);
        var names = doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString()).ToList();

        Assert.Contains("notes.txt", names);          // recently written
        Assert.DoesNotContain("old-report.txt", names); // 10 days old, filtered out
    }

    [Fact]
    public async Task ListFiles_HonorsGlob_OnlyMatchingExtension()
    {
        var tool = new ListFilesTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t3", Input(new { path = _tempRoot, glob = "*.pdf" }));

        using JsonDocument doc = Parse(r);
        var names = doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString()).ToList();

        Assert.Contains("invoice-2026.pdf", names);
        Assert.DoesNotContain("notes.txt", names);
        Assert.DoesNotContain("old-report.txt", names);
    }

    // ── search_files ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task SearchFiles_FindsBySubstring_Recursively()
    {
        var tool = new SearchFilesTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t4", Input(new { root = _tempRoot, query = "invoice" }));

        Assert.False(r.IsError);
        using JsonDocument doc = Parse(r);
        var names = doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString()).ToList();

        Assert.Contains("invoice-2026.pdf", names);   // top-level
        Assert.Contains("nested-invoice.pdf", names);  // nested under sub/
        Assert.DoesNotContain("notes.txt", names);     // no 'invoice' in the name
    }

    [Fact]
    public async Task SearchFiles_NoMatch_ReturnsEmptyEntries()
    {
        var tool = new SearchFilesTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t5", Input(new { root = _tempRoot, query = "zzz-no-such-file" }));

        using JsonDocument doc = Parse(r);
        Assert.Empty(doc.RootElement.GetProperty("entries").EnumerateArray());
    }

    // ── file_metadata ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task FileMetadata_ReportsExistsAndSize_ForRealFile()
    {
        var tool = new FileMetadataTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t6", Input(new { path = _newTxt }));

        Assert.False(r.IsError);
        using JsonDocument doc = Parse(r);
        Assert.True(doc.RootElement.GetProperty("exists").GetBoolean());
        Assert.Equal(new FileInfo(_newTxt).Length, doc.RootElement.GetProperty("sizeBytes").GetInt64());
        Assert.False(doc.RootElement.GetProperty("isDirectory").GetBoolean());
    }

    [Fact]
    public async Task FileMetadata_ReportsNotExists_ForMissingPath()
    {
        var tool = new FileMetadataTool(_reads);
        string missing = Path.Combine(_tempRoot, "does-not-exist.bin");
        ToolResult r = await tool.ExecuteAsync("t7", Input(new { path = missing }));

        using JsonDocument doc = Parse(r);
        Assert.False(doc.RootElement.GetProperty("exists").GetBoolean());
    }

    // ── read_file (UNTRUSTED) ──────────────────────────────────────────────────────

    [Fact]
    public async Task ReadFile_ReturnsContent_AndIsMarkedUntrusted()
    {
        var tool = new ReadFileTool(_reads);

        // The tool's own descriptor advertises untrusted content for read_file.
        Assert.True(tool.Descriptor.Scope.TouchesUntrustedContent);

        ToolResult r = await tool.ExecuteAsync("t8", Input(new { path = _newTxt }));

        Assert.False(r.IsError);
        Assert.True(r.ContentIsUntrusted); // the result is flagged untrusted (§12 layer 5)

        using JsonDocument doc = Parse(r);
        Assert.True(doc.RootElement.GetProperty("exists").GetBoolean());
        Assert.Equal("hello perception world", doc.RootElement.GetProperty("text").GetString());
        Assert.False(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ReadFile_HonorsMaxBytes_AndReportsTruncation()
    {
        var tool = new ReadFileTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t9", Input(new { path = _newTxt, maxBytes = 5 }));

        using JsonDocument doc = Parse(r);
        Assert.Equal("hello", doc.RootElement.GetProperty("text").GetString());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    // ── list_processes ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListProcesses_IncludesCurrentProcess()
    {
        var tool = new ListProcessesTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t10", Input(new { }));

        Assert.False(r.IsError);
        Assert.False(r.ContentIsUntrusted);

        using JsonDocument doc = Parse(r);
        int myPid = Process.GetCurrentProcess().Id;
        var pids = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("pid").GetInt32()).ToHashSet();
        Assert.Contains(myPid, pids);
    }

    [Fact]
    public async Task ListProcesses_NameFilter_NarrowsResults()
    {
        var tool = new ListProcessesTool(_reads);
        string myName = Process.GetCurrentProcess().ProcessName;

        ToolResult r = await tool.ExecuteAsync("t11", Input(new { nameFilter = myName }));
        using JsonDocument doc = Parse(r);

        var names = doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("name").GetString()!).ToList();
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.Contains(myName, n, StringComparison.OrdinalIgnoreCase));
    }

    // ── list_installed_apps ───────────────────────────────────────────────────────

    [Fact]
    public async Task ListInstalledApps_ReturnsAList_WithoutThrowing()
    {
        var tool = new ListInstalledAppsTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t12", Input(new { }));

        Assert.False(r.IsError);
        using JsonDocument doc = Parse(r);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        // On any real Windows box there is at least one app with a DisplayName; don't hard-require it
        // (a stripped CI image could be sparse), only that every entry is well-formed.
        Assert.All(doc.RootElement.EnumerateArray(),
            e => Assert.False(string.IsNullOrWhiteSpace(e.GetProperty("name").GetString())));
    }

    // ── enumerate_windows ───────────────────────────────────────────────────────────

    [Fact]
    public async Task EnumerateWindows_ReturnsList_WithoutThrowing()
    {
        var tool = new EnumerateWindowsTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t13", Input(new { }));

        Assert.False(r.IsError);
        using JsonDocument doc = Parse(r);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        // >= 0 windows: a headless session may have none. Just confirm shape of any present entries.
        Assert.All(doc.RootElement.EnumerateArray(), e =>
        {
            Assert.True(e.TryGetProperty("hwnd", out _));
            Assert.True(e.TryGetProperty("title", out _));
            Assert.True(e.TryGetProperty("pid", out _));
        });
    }

    // ── read_clipboard (UNTRUSTED, STA) ─────────────────────────────────────────────

    [Fact]
    public async Task ReadClipboard_RunsWithoutThrowing_AndIsMarkedUntrusted()
    {
        var tool = new ReadClipboardTool(_reads);
        Assert.True(tool.Descriptor.Scope.TouchesUntrustedContent);

        // Best-effort: place known text on the clipboard from an STA thread. On a headless/locked-down
        // desktop SetText can fail; the test must still pass purely on "no throw + untrusted flag".
        string sentinel = "axon-clip-" + Guid.NewGuid().ToString("N");
        bool clipboardSet = TrySetClipboardTextSta(sentinel);

        ToolResult r = await tool.ExecuteAsync("t14", Input(new { }));

        Assert.False(r.IsError);
        Assert.True(r.ContentIsUntrusted); // clipboard is untrusted content (§12 layer 5)

        using JsonDocument doc = Parse(r);
        Assert.True(doc.RootElement.TryGetProperty("text", out JsonElement text));
        Assert.Equal(JsonValueKind.String, text.ValueKind);

        // Only assert the round-trip when we could actually set the clipboard in this session.
        if (clipboardSet)
            Assert.Equal(sentinel, text.GetString());
    }

    private static bool TrySetClipboardTextSta(string value)
    {
        bool ok = false;
        var t = new Thread(() =>
        {
            try
            {
                System.Windows.Forms.Clipboard.SetText(value);
                ok = true;
            }
            catch { ok = false; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        if (!t.Join(TimeSpan.FromSeconds(5)))
            return false;
        return ok;
    }

    // ── fuzzy search + Store-app discovery (be smart, first-try) ─────────────────────────────────────

    [Fact]
    public void SearchFiles_MatchesAcrossSpacesAndPunctuation()
    {
        // A folder named with a hyphen; the user/ASR says it with a space.
        string dir = Path.Combine(_tempRoot, "AMS-598");
        Directory.CreateDirectory(dir);

        Assert.Contains(_reads.SearchFiles(_tempRoot, "AMS 598").Entries, e => e.Name == "AMS-598" && e.IsDirectory);
        Assert.Contains(_reads.SearchFiles(_tempRoot, "ams598").Entries, e => e.Name == "AMS-598");
        Assert.Contains(_reads.SearchFiles(_tempRoot, "598").Entries, e => e.Name == "AMS-598");
        // A genuinely different query still misses.
        Assert.DoesNotContain(_reads.SearchFiles(_tempRoot, "zzqx-nope").Entries, e => e.Name == "AMS-598");
    }

    [Fact]
    public void ListInstalledApps_MergesStoreApps_AndFiltersByName()
    {
        const string sampleJson =
            """[{"Name":"Notion","AppID":"Notion.Notion_xyz!Notion"},{"Name":"Windows Camera","AppID":"Microsoft.WindowsCamera_8we!App"}]""";
        var reads = new PerceptionReads(new StartAppsCatalog(() => sampleJson));

        // The Store app (not in the Uninstall registry) is discoverable via a normalized name filter.
        var notion = reads.ListInstalledApps(nameFilter: "notion");
        Assert.Contains(notion, a => a.Name == "Notion");
        Assert.DoesNotContain(notion, a => a.Name == "Windows Camera"); // filter actually narrows

        Assert.Contains(reads.ListInstalledApps(nameFilter: "camera"), a => a.Name == "Windows Camera");

        // Cap is honored regardless of how many real apps the machine has.
        Assert.True(reads.ListInstalledApps(maxResults: 1).Count <= 1);
    }

    // ── read roots: the file tools confine to the SUPPLIED roots (D: access fix) ─────────────────────

    [Fact]
    public void FileReadTools_ConfineToSuppliedRoots_IncludingDDrive()
    {
        // The fix for "it can't access the D drive": the read tools are confined to the roots the host passes
        // (the SAME set the write tools use), not a hardcoded user profile. Each filesystem read tool must
        // therefore declare D:\ in its FsRead when D:\ is granted.
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] roots = { profile, "D:\\" };

        ITool[] fileTools =
        {
            new ListFilesTool(_reads, roots),
            new SearchFilesTool(_reads, roots),
            new ReadFileTool(_reads, roots),
            new FileMetadataTool(_reads, roots),
        };

        foreach (ITool tool in fileTools)
        {
            Assert.Contains("D:\\", tool.Descriptor.Scope.FsRead);
            Assert.Contains(profile, tool.Descriptor.Scope.FsRead);
        }
    }

    [Fact]
    public void FileReadTools_DefaultToUserProfile_WhenNoRootsSupplied()
    {
        // Back-compat: no roots → the user profile alone (the prior behavior), so existing callers are unchanged.
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tool = new ReadFileTool(_reads);
        Assert.Equal(new[] { profile }, tool.Descriptor.Scope.FsRead);
    }

    // ── listing cap: bound entries + report the true total (latency/context fix) ─────────────────────

    [Fact]
    public void ListFiles_CapsEntries_ReportsTruncationAndTotal()
    {
        // A folder with more files than the cap: only `cap` entries come back with detail, Truncated is set,
        // and TotalMatched reflects how many actually matched — so a 500-file folder can't flood the context.
        string dir = Path.Combine(_tempRoot, "many");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 5; i++)
            File.WriteAllText(Path.Combine(dir, $"f{i}.txt"), "x");

        FileListing listing = _reads.ListFiles(dir, cap: 3);

        Assert.Equal(3, listing.Entries.Count);
        Assert.True(listing.Truncated);
        Assert.Equal(3, listing.Cap);
        Assert.Equal(5, listing.TotalMatched); // counted past the cap so the model can say "3 of 5"
    }

    [Fact]
    public void ListFiles_UnderCap_NotTruncated_TotalEqualsReturned()
    {
        string dir = Path.Combine(_tempRoot, "few");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "x");
        File.WriteAllText(Path.Combine(dir, "b.txt"), "x");

        FileListing listing = _reads.ListFiles(dir, cap: 200);

        Assert.Equal(2, listing.Entries.Count);
        Assert.False(listing.Truncated);
        Assert.Equal(2, listing.TotalMatched);
    }

    // ── read_pdf: on-device text extraction (token-free) ─────────────────────────────────────────────

    /// <summary>
    /// Writes a minimal, well-formed single-page PDF showing <paramref name="text"/> with a CORRECT xref table
    /// + startxref (PdfPig requires startxref). All-ASCII, so char offsets == byte offsets (File.WriteAllText
    /// emits UTF-8 with no BOM); xref entry lines are the exact 20 bytes the format mandates.
    /// </summary>
    private static string WriteMinimalPdf(string path, string text)
    {
        string content = $"BT /F1 24 Tf 72 720 Td ({text}) Tj ET";
        string[] objs =
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Length " + content.Length + " >>\nstream\n" + content + "\nendstream",
        };

        var sb = new System.Text.StringBuilder();
        sb.Append("%PDF-1.4\n");
        var offsets = new int[objs.Length + 1]; // 1-based; [0] unused (free object)
        for (int i = 0; i < objs.Length; i++)
        {
            offsets[i + 1] = sb.Length;
            sb.Append(i + 1).Append(" 0 obj\n").Append(objs[i]).Append("\nendobj\n");
        }

        int xrefOffset = sb.Length;
        sb.Append("xref\n0 ").Append(objs.Length + 1).Append('\n');
        sb.Append("0000000000 65535 f \n"); // object 0 is the free-list head
        for (int i = 1; i <= objs.Length; i++)
            sb.Append(offsets[i].ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(objs.Length + 1).Append(" /Root 1 0 R >>\n");
        sb.Append("startxref\n").Append(xrefOffset).Append("\n%%EOF");

        File.WriteAllText(path, sb.ToString());
        return path;
    }

    [Fact]
    public async Task ReadPdf_DigitalPdf_ExtractsTextLayer_NoOcr()
    {
        string pdfPath = Path.Combine(_tempRoot, "hello.pdf");
        // A full sentence — well above the thin-layer threshold + density floor, so the OCR heuristic does NOT
        // fire on this born-digital page (PagesOcred stays 0 regardless of whether an OCR pack is installed).
        WriteMinimalPdf(pdfPath, "Hello Axon this is a born-digital PDF with real selectable text content.");

        PdfPreview preview = await _reads.ReadPdfAsync(pdfPath);

        Assert.True(preview.Exists);
        Assert.False(preview.Encrypted);
        Assert.Equal(1, preview.PageCount);
        Assert.Equal(0, preview.PagesOcred); // a born-digital, text-rich PDF uses the text layer, never OCR
        Assert.Contains("Hello", preview.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selectable", preview.Text, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(preview.Note)); // always tells the user how the text was obtained
    }

    [Fact]
    public async Task ReadPdf_ThinTextLayer_AttemptsOcr_WithoutCrashing()
    {
        // A page whose only text-layer content is one char (e.g. a scanned page with a stray mark) is below the
        // thin threshold, so OCR is attempted. On a CI box with no OCR language pack OCR yields nothing and
        // PagesOcred stays 0 — but the call must succeed and surface a note (we don't assert OCR *output*).
        string pdfPath = Path.Combine(_tempRoot, "thin.pdf");
        WriteMinimalPdf(pdfPath, "x");

        PdfPreview preview = await _reads.ReadPdfAsync(pdfPath);

        Assert.True(preview.Exists);
        Assert.Equal(1, preview.PageCount);
        Assert.False(string.IsNullOrWhiteSpace(preview.Note));
        // If no OCR pack is installed, that is surfaced (so the model can tell the user) rather than silently empty.
        if (preview.OcrUnavailable)
            Assert.Contains("language pack", preview.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadPdf_ForceOcr_StillReturnsTextLayerWhenOcrUnavailable()
    {
        // forceOcr must never LOSE content: with no OCR pack it falls back to the (longer) text layer.
        string pdfPath = Path.Combine(_tempRoot, "force.pdf");
        WriteMinimalPdf(pdfPath, "Hello Axon this is a born-digital PDF with real selectable text content.");

        PdfPreview preview = await _reads.ReadPdfAsync(pdfPath, forceOcr: true);

        Assert.True(preview.Exists);
        Assert.Contains("Hello", preview.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadPdf_MissingFile_ReportsNotExists()
    {
        PdfPreview preview = await _reads.ReadPdfAsync(Path.Combine(_tempRoot, "nope.pdf"));

        Assert.False(preview.Exists);
        Assert.Equal(string.Empty, preview.Text);
        Assert.Equal(0, preview.PageCount);
    }

    [Fact]
    public async Task ReadPdfTool_OnNonPdf_ReturnsError_NotCrash()
    {
        // Feed the tool a real, non-PDF file: PdfPig can't parse it, and the tool must surface a clean error.
        var tool = new ReadPdfTool(_reads);
        ToolResult r = await tool.ExecuteAsync("pdf-1", Input(new { path = _newTxt }), CancellationToken.None);

        Assert.True(r.IsError);
        Assert.Contains("read_pdf", r.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadPdfTool_Descriptor_IsUntrusted_ReadOnly_AndScoped()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var tool = new ReadPdfTool(_reads, new[] { profile, "D:\\" });

        Assert.Equal("read_pdf", tool.Descriptor.Name);
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.True(tool.Descriptor.Scope.TouchesUntrustedContent);
        Assert.Contains("D:\\", tool.Descriptor.Scope.FsRead);
        Assert.Contains(profile, tool.Descriptor.Scope.FsRead);
    }

    // ── get_system_stats ────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetSystemStats_ReportsDrives_AndMemoryInRange()
    {
        var tool = new GetSystemStatsTool(_reads);
        ToolResult r = await tool.ExecuteAsync("t15", Input(new { }));

        Assert.False(r.IsError);
        using JsonDocument doc = Parse(r);

        // Drive probing is deliberately fault-tolerant (SnapshotFixedDrives skips a locked/virtual/
        // not-ready drive, and a transient probe failure yields a SHORTER or even empty list rather
        // than an error) — so this asserts the CONTRACT of whatever was reported, not that this
        // machine always reports a drive. The >=1 form was environment-flaky (failed intermittently
        // on real hardware under parallel test load, 3x on 2026-06-09).
        JsonElement drives = doc.RootElement.GetProperty("drives");
        foreach (JsonElement d in drives.EnumerateArray())
            Assert.True(d.GetProperty("freeGB").GetDouble() >= 0,
                $"freeGB negative: {d.GetProperty("freeGB").GetDouble()}");

        // memoryUsedPercent in (0, 100].
        double mem = doc.RootElement.GetProperty("memoryUsedPercent").GetDouble();
        Assert.True(mem > 0 && mem <= 100, $"memoryUsedPercent out of range: {mem}");

        // battery is either null (desktop) or a sane percentage.
        JsonElement battery = doc.RootElement.GetProperty("batteryPercent");
        if (battery.ValueKind == JsonValueKind.Number)
        {
            double b = battery.GetDouble();
            Assert.True(b >= 0 && b <= 100, $"batteryPercent out of range: {b}");
        }
    }

    // ── get_datetime ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetDateTime_ReportsCurrentLocalTime_NoGate()
    {
        var tool = new GetDateTimeTool();

        // Benign: read-only, no money, no confirmation, no FS/net.
        Assert.Equal(ToolTier.ReadOnlyPerception, tool.Descriptor.Tier);
        Assert.False(tool.Descriptor.Scope.IsDangerous);
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);

        ToolResult r = await tool.ExecuteAsync("t16", Input(new { }));
        Assert.False(r.IsError);
        using JsonDocument doc = Parse(r);

        // Carries the fields the model needs to answer + compute, and the date matches "today" locally.
        Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd"), doc.RootElement.GetProperty("date").GetString());
        Assert.Equal(DateTime.Now.DayOfWeek.ToString(), doc.RootElement.GetProperty("dayOfWeek").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("localTime").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("iso").GetString()));
    }

    // ── factory ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Factory_CreatesAllElevenTools_WithReadOnlyPerceptionTier()
    {
        IReadOnlyList<ITool> tools = PerceptionToolFactory.CreateAll(_reads);

        Assert.Equal(11, tools.Count);
        Assert.All(tools, t => Assert.Equal(ToolTier.ReadOnlyPerception, t.Descriptor.Tier));

        // None of these read-only tools spends money, writes, or requires confirmation.
        Assert.All(tools, t =>
        {
            Assert.False(t.Descriptor.Scope.SpendsMoney);
            Assert.False(t.Descriptor.Scope.RequiresConfirmation);
            Assert.Empty(t.Descriptor.Scope.FsWrite);
            Assert.Empty(t.Descriptor.Scope.NetHosts);
        });

        var names = tools.Select(t => t.Descriptor.Name).ToArray();
        Assert.Equal(
            new[]
            {
                "list_files", "search_files", "read_file", "read_pdf", "file_metadata", "list_processes",
                "list_installed_apps", "enumerate_windows", "read_clipboard", "get_system_stats", "get_datetime",
            },
            names);

        // read_file, read_pdf, and read_clipboard surface untrusted content (file/PDF/clipboard bodies).
        var untrusted = tools.Where(t => t.Descriptor.Scope.TouchesUntrustedContent)
            .Select(t => t.Descriptor.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "read_clipboard", "read_file", "read_pdf" }, untrusted);
    }
}
