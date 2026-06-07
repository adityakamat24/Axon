using System.Text.Json;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CapabilityEnforcer"/> (AXON_PRD.md §12 layer 1): path-confinement at call time and
/// least-privilege scope consistency at registration time.
///
/// <para>The two headline scenarios from the PRD are asserted directly: a <c>read_file</c>-style tool
/// scoped to a temp directory accepts a path inside that directory and rejects one outside it (e.g.
/// <c>C:\Windows\System32\config</c>) with <see cref="ScopeViolationException"/>; and a
/// read-only-perception tool that smuggles in a spend or network scope it has no business holding is
/// rejected on sight by <see cref="CapabilityEnforcer.EnsureScopeConsistent"/> — the "music skill that
/// requests an email/network scope is refused at registration" analog.</para>
/// </summary>
public sealed class CapabilityScopeTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement;

    /// <summary>A read_file-style tool scoped to read exactly <paramref name="fsReadRoots"/>.</summary>
    private static ToolDescriptor ReadFileTool(params string[] fsReadRoots) =>
        new(
            Name: "read_file",
            Description: "Reads a UTF-8 text file.",
            InputSchema: Json("""{"type":"object","properties":{"path":{"type":"string"}}}"""),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly(touchesUntrustedContent: true, fsReadRoots));

    // ── Path confinement: the canonical read_file scenario ───────────────────────────────────────

    [Fact]
    public void EnsureWithinScope_AllowsPath_InsideDeclaredFsReadRoot()
    {
        string tempDir = NewTempDir(out string dir);
        try
        {
            var enforcer = new CapabilityEnforcer();
            var tool = ReadFileTool(tempDir);

            string inside = Path.Combine(tempDir, "notes", "todo.md");
            var input = Json($$"""{"path": {{JsonEscape(inside)}}}""");

            // No throw ⇒ the path resolved inside the declared root and is permitted.
            enforcer.EnsureWithinScope(tool, input);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void EnsureWithinScope_AllowsTheRootItself()
    {
        string tempDir = NewTempDir(out string dir);
        try
        {
            var enforcer = new CapabilityEnforcer();
            var tool = ReadFileTool(tempDir);
            var input = Json($$"""{"path": {{JsonEscape(tempDir)}}}""");

            enforcer.EnsureWithinScope(tool, input); // the root directory itself is in scope
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void EnsureWithinScope_ThrowsScopeViolation_ForPathOutsideRoot()
    {
        string tempDir = NewTempDir(out string dir);
        try
        {
            var enforcer = new CapabilityEnforcer();
            var tool = ReadFileTool(tempDir);

            // The textbook escape target: a sensitive system path far outside the granted root.
            var input = Json("""{"path": "C:\\Windows\\System32\\config"}""");

            var ex = Assert.Throws<ScopeViolationException>(() => enforcer.EnsureWithinScope(tool, input));
            Assert.Contains("read_file", ex.Message);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void EnsureWithinScope_ThrowsScopeViolation_ForDotDotTraversalEscape()
    {
        string tempDir = NewTempDir(out string dir);
        try
        {
            var enforcer = new CapabilityEnforcer();
            var tool = ReadFileTool(tempDir);

            // "..\\..\\Windows\\win.ini" climbs out of the granted root; normalization resolves the
            // traversal BEFORE the containment check, so the escape is caught.
            string escape = Path.Combine(tempDir, "..", "..", "Windows", "win.ini");
            var input = Json($$"""{"path": {{JsonEscape(escape)}}}""");

            Assert.Throws<ScopeViolationException>(() => enforcer.EnsureWithinScope(tool, input));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void EnsureWithinScope_RejectsPrefixSibling_NotTrickedByStringPrefix()
    {
        // Classic prefix-confusion: "C:\dataX" must NOT be considered inside "C:\data".
        var enforcer = new CapabilityEnforcer();
        var tool = ReadFileTool(@"C:\data");

        var sibling = Json("""{"path": "C:\\dataX\\secret.txt"}""");
        Assert.Throws<ScopeViolationException>(() => enforcer.EnsureWithinScope(tool, sibling));

        // ...while a genuine descendant of "C:\data" is allowed.
        var inside = Json("""{"path": "C:\\data\\sub\\ok.txt"}""");
        enforcer.EnsureWithinScope(tool, inside);
    }

    [Fact]
    public void EnsureWithinScope_IsCaseInsensitive_OnWindowsPaths()
    {
        var enforcer = new CapabilityEnforcer();
        var tool = ReadFileTool(@"C:\Data\Workspace");

        var input = Json("""{"path": "c:\\data\\WORKSPACE\\file.txt"}""");
        enforcer.EnsureWithinScope(tool, input); // differing case still resolves inside the root
    }

    [Fact]
    public void EnsureWithinScope_HonorsMultipleRoots_ContainmentInAnyOneSuffices()
    {
        string a = NewTempDir(out string dirA);
        string b = NewTempDir(out string dirB);
        try
        {
            var enforcer = new CapabilityEnforcer();
            var tool = ReadFileTool(a, b);

            string inB = Path.Combine(b, "f.txt");
            enforcer.EnsureWithinScope(tool, Json($$"""{"path": {{JsonEscape(inB)}}}"""));
        }
        finally
        {
            CleanUp(dirA);
            CleanUp(dirB);
        }
    }

    [Fact]
    public void EnsureWithinScope_AllowsTrailingGlobRoot_AsDirectoryAndBelow()
    {
        var enforcer = new CapabilityEnforcer();
        // M1 tolerates a trailing "**"/"*" on a declared root, treating it as "this dir and below".
        var tool = ReadFileTool(@"C:\workspace\**");

        enforcer.EnsureWithinScope(tool, Json("""{"path": "C:\\workspace\\deep\\nested\\f.txt"}"""));
        Assert.Throws<ScopeViolationException>(
            () => enforcer.EnsureWithinScope(tool, Json("""{"path": "C:\\other\\f.txt"}""")));
    }

    [Fact]
    public void EnsureWithinScope_InspectsNestedAndAlternateFieldNames()
    {
        string tempDir = NewTempDir(out string dir);
        try
        {
            var enforcer = new CapabilityEnforcer();
            var tool = ReadFileTool(tempDir);

            // A "root" field nested inside an options object is still confined.
            string outside = @"C:\Windows\System32\drivers\etc\hosts";
            var input = Json("{\"options\": {\"root\": " + JsonEscape(outside) + "}}");

            Assert.Throws<ScopeViolationException>(() => enforcer.EnsureWithinScope(tool, input));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void EnsureWithinScope_IgnoresNonPathStringFields()
    {
        var enforcer = new CapabilityEnforcer();
        var tool = ReadFileTool(@"C:\workspace");

        // "query" is ordinary data, not a path field; it must not be confined even though it looks
        // like a path, because the tool never declared it as a filesystem argument.
        var input = Json("""{"query": "C:\\Windows\\System32"}""");
        enforcer.EnsureWithinScope(tool, input); // no throw
    }

    [Fact]
    public void EnsureWithinScope_NoPathArgument_OnReadOnlyScope_PassesTrivially()
    {
        var enforcer = new CapabilityEnforcer();
        // A perception tool with no filesystem scope and no path argument touches no files.
        var tool = new ToolDescriptor(
            "list_windows", "Lists visible windows.",
            Json("""{"type":"object"}"""),
            ToolTier.ReadOnlyPerception,
            CapabilityScope.ReadOnly());

        enforcer.EnsureWithinScope(tool, Json("""{"includeMinimized": true}"""));
    }

    [Fact]
    public void EnsureWithinScope_PathArgument_WithNoFsScope_IsRejected()
    {
        var enforcer = new CapabilityEnforcer();
        var tool = new ToolDescriptor(
            "list_windows", "Lists visible windows.",
            Json("""{"type":"object"}"""),
            ToolTier.ReadOnlyPerception,
            CapabilityScope.ReadOnly()); // empty FsRead AND empty FsWrite

        // Handing a path to a tool that declared no filesystem capability is out of scope.
        Assert.Throws<ScopeViolationException>(
            () => enforcer.EnsureWithinScope(tool, Json("""{"path": "C:\\anything\\x.txt"}""")));
    }

    // ── No-write tool may never carry a write (M1 read-only ⇒ empty FsWrite) ──────────────────────

    [Fact]
    public void EnsureWithinScope_ReadOnlyTool_CarryingWriteTarget_IsRejected()
    {
        string tempDir = NewTempDir(out string dir);
        try
        {
            var enforcer = new CapabilityEnforcer();
            // read_file is read-only: FsWrite is empty by construction.
            var tool = ReadFileTool(tempDir);

            // Even a write target *inside* the read root is a violation: the tool has no write capability.
            string insideButWrite = Path.Combine(tempDir, "out.txt");
            var input = Json($$"""{"outputPath": {{JsonEscape(insideButWrite)}}}""");

            var ex = Assert.Throws<ScopeViolationException>(() => enforcer.EnsureWithinScope(tool, input));
            Assert.Contains("no FsWrite", ex.Message);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void EnsureWithinScope_WriteTool_ConfinesWriteTargetToFsWriteRoot()
    {
        string tempDir = NewTempDir(out string dir);
        try
        {
            var enforcer = new CapabilityEnforcer();
            // A higher-tier tool that legitimately declares a write root.
            var writeTool = new ToolDescriptor(
                "write_file", "Writes a file.",
                Json("""{"type":"object","properties":{"writePath":{"type":"string"}}}"""),
                ToolTier.SystemCall,
                new CapabilityScope(
                    RequiresConfirmation: true, SpendsMoney: false,
                    FsRead: Array.Empty<string>(), FsWrite: new[] { tempDir },
                    NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

            // Inside the write root: allowed.
            enforcer.EnsureWithinScope(writeTool,
                Json($$"""{"writePath": {{JsonEscape(Path.Combine(tempDir, "ok.txt"))}}}"""));

            // Outside the write root: rejected.
            Assert.Throws<ScopeViolationException>(() => enforcer.EnsureWithinScope(writeTool,
                Json("""{"writePath": "C:\\Windows\\System32\\evil.dll"}""")));
        }
        finally
        {
            CleanUp(dir);
        }
    }

    // ── Least-privilege consistency at registration (the "music skill ↛ email scope" analog) ──────

    [Fact]
    public void EnsureScopeConsistent_RejectsReadOnlyTool_DeclaringSpendsMoney()
    {
        var enforcer = new CapabilityEnforcer();
        // A "music"/perception-tier tool that requests a spend scope it should never hold.
        var tool = new ToolDescriptor(
            "now_playing", "Reports the currently playing track.",
            Json("""{"type":"object"}"""),
            ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: false, SpendsMoney: true,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

        var ex = Assert.Throws<ScopeViolationException>(() => enforcer.EnsureScopeConsistent(tool));
        Assert.Contains("SpendsMoney", ex.Message);
        Assert.Contains("now_playing", ex.Message);
    }

    [Fact]
    public void EnsureScopeConsistent_RejectsReadOnlyTool_DeclaringNetHosts()
    {
        var enforcer = new CapabilityEnforcer();
        // The literal PRD example: a perception/music tool that requests a network (email) host.
        var tool = new ToolDescriptor(
            "music_perception", "Identifies the current song.",
            Json("""{"type":"object"}"""),
            ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: false, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: new[] { "smtp.gmail.com" }, TouchesUntrustedContent: false));

        var ex = Assert.Throws<ScopeViolationException>(() => enforcer.EnsureScopeConsistent(tool));
        Assert.Contains("NetHosts", ex.Message);
        Assert.Contains("smtp.gmail.com", ex.Message);
    }

    [Fact]
    public void EnsureScopeConsistent_RejectsReadOnlyTool_DeclaringFsWrite()
    {
        var enforcer = new CapabilityEnforcer();
        var tool = new ToolDescriptor(
            "read_clipboard", "Reads the clipboard.",
            Json("""{"type":"object"}"""),
            ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: false, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: new[] { @"C:\Temp" },
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

        var ex = Assert.Throws<ScopeViolationException>(() => enforcer.EnsureScopeConsistent(tool));
        Assert.Contains("FsWrite", ex.Message);
    }

    [Fact]
    public void EnsureScopeConsistent_RejectsReadOnlyTool_RequiringConfirmation()
    {
        var enforcer = new CapabilityEnforcer();
        var tool = new ToolDescriptor(
            "peek", "Peeks at state.",
            Json("""{"type":"object"}"""),
            ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

        Assert.Throws<ScopeViolationException>(() => enforcer.EnsureScopeConsistent(tool));
    }

    [Fact]
    public void EnsureScopeConsistent_AllowsLegitimateReadOnlyPerceptionTool()
    {
        var enforcer = new CapabilityEnforcer();
        // read_file with only an FsRead root is a consistent read-only perception tool.
        var tool = ReadFileTool(@"C:\workspace");

        enforcer.EnsureScopeConsistent(tool); // no throw
    }

    [Fact]
    public void EnsureScopeConsistent_AllowsHigherTierTool_WithDangerousScope()
    {
        var enforcer = new CapabilityEnforcer();
        // A SystemCall-tier write tool is permitted to declare write/confirmation scope; the
        // consistency check only constrains the read-only perception tier.
        var tool = new ToolDescriptor(
            "write_file", "Writes a file.",
            Json("""{"type":"object"}"""),
            ToolTier.SystemCall,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: new[] { @"C:\workspace" },
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false));

        enforcer.EnsureScopeConsistent(tool); // no throw
    }

    [Fact]
    public void Methods_RejectNullTool()
    {
        var enforcer = new CapabilityEnforcer();
        Assert.Throws<ArgumentNullException>(() => enforcer.EnsureWithinScope(null!, Json("{}")));
        Assert.Throws<ArgumentNullException>(() => enforcer.EnsureScopeConsistent(null!));
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────

    private static string JsonEscape(string s) => JsonSerializer.Serialize(s);

    private static string NewTempDir(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-cap-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        // GetTempPath on Windows can return an 8.3 short name ("RUNNER~1"); GetFullPath does not expand
        // that, so return the same form the enforcer will normalize for an apples-to-apples comparison.
        return dir;
    }

    private static void CleanUp(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }
}
