using System.Text.Json;
using System.Runtime.Versioning;
using Axon.Actions;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Offline coverage of the fourteen Tier-3 system-action tools (Axon.Actions) over the real
/// <see cref="SystemActions"/> backing service — AXON_PRD.md §8 tier 3. No network, no live APIs.
///
/// <para><b>Safety discipline.</b> Every filesystem test operates ONLY inside a freshly-created TEMP
/// directory that is deleted on dispose; no real user file or repo file is ever touched. The delete test
/// sends a temp file to the Recycle Bin (recoverable) and asserts only that the original path is gone — it
/// never inspects or empties the Recycle Bin. No test launches, kills, or closes a real app/window; the
/// app/window tools are covered by descriptor/scope assertions only (executing them in CI would be
/// unsafe).</para>
///
/// <para>The §12 capability enforcer is exercised directly for the scope-confinement tests: a write/delete
/// whose path resolves outside the tool's declared FsWrite root is rejected with a
/// <see cref="ScopeViolationException"/> BEFORE any side effect could occur.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ActionToolTests : IDisposable
{
    private readonly SystemActions _actions = new();
    private readonly CapabilityEnforcer _enforcer = new();
    private readonly string _tempRoot;

    public ActionToolTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "axon-actiontest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static JsonElement Input(object obj) => JsonSerializer.SerializeToElement(obj);

    private string TempPath(string name) => Path.Combine(_tempRoot, name);

    /// <summary>The write roots a real filesystem tool is built with here: this test's temp root only.</summary>
    private string[] Roots => new[] { _tempRoot };

    /// <summary>A filesystem scope (FsRead+FsWrite) confined to the given root, like the real tools but temp-rooted.</summary>
    private static CapabilityScope TempFsScope(string root, bool requiresConfirmation) =>
        new(
            RequiresConfirmation: requiresConfirmation,
            SpendsMoney: false,
            FsRead: new[] { root },
            FsWrite: new[] { root },
            NetHosts: Array.Empty<string>(),
            TouchesUntrustedContent: false);

    // ── write_file ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task WriteFile_CreatesFile_InTempDir()
    {
        var tool = new WriteFileTool(_actions, Roots);
        string path = TempPath("notes.txt");

        ToolResult r = await tool.ExecuteAsync("w1", Input(new { path, content = "hello actions" }));

        Assert.False(r.IsError);
        Assert.False(r.ContentIsUntrusted);
        Assert.True(File.Exists(path));
        Assert.Equal("hello actions", File.ReadAllText(path));
    }

    [Fact]
    public async Task WriteFile_Overwrites_WhenRequested_AndRefuses_WhenNot()
    {
        var tool = new WriteFileTool(_actions, Roots);
        string path = TempPath("over.txt");
        File.WriteAllText(path, "original");

        // overwrite=false → refused, original intact.
        ToolResult refused = await tool.ExecuteAsync("w2a", Input(new { path, content = "new" }));
        Assert.True(refused.IsError);
        Assert.Equal("original", File.ReadAllText(path));

        // overwrite=true → replaced.
        ToolResult ok = await tool.ExecuteAsync("w2b", Input(new { path, content = "replaced", overwrite = true }));
        Assert.False(ok.IsError);
        Assert.Equal("replaced", File.ReadAllText(path));
    }

    // ── create_directory ──────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateDirectory_MakesDirectory()
    {
        var tool = new CreateDirectoryTool(_actions, Roots);
        string path = TempPath(Path.Combine("a", "b", "c"));

        ToolResult r = await tool.ExecuteAsync("d1", Input(new { path }));

        Assert.False(r.IsError);
        Assert.True(Directory.Exists(path));
    }

    // ── copy_file ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CopyFile_Copies_LeavingOriginal()
    {
        var tool = new CopyFileTool(_actions, Roots);
        string src = TempPath("src.txt");
        string dest = TempPath(Path.Combine("copies", "dest.txt"));
        File.WriteAllText(src, "payload");

        ToolResult r = await tool.ExecuteAsync("c1", Input(new { source = src, destination = dest }));

        Assert.False(r.IsError);
        Assert.True(File.Exists(src));  // original remains
        Assert.True(File.Exists(dest));
        Assert.Equal("payload", File.ReadAllText(dest));
    }

    // ── move_file ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MoveFile_Moves_RemovingOriginal()
    {
        var tool = new MoveFileTool(_actions, Roots);
        string src = TempPath("moveme.txt");
        string dest = TempPath(Path.Combine("moved", "moveme.txt"));
        File.WriteAllText(src, "movable");

        ToolResult r = await tool.ExecuteAsync("m1", Input(new { source = src, destination = dest }));

        Assert.False(r.IsError);
        Assert.False(File.Exists(src));  // original gone
        Assert.True(File.Exists(dest));
        Assert.Equal("movable", File.ReadAllText(dest));
    }

    // ── rename_file ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RenameFile_Renames_InPlace()
    {
        var tool = new RenameFileTool(_actions, Roots);
        string path = TempPath("before.txt");
        File.WriteAllText(path, "renamable");

        ToolResult r = await tool.ExecuteAsync("r1", Input(new { path, newName = "after.txt" }));

        Assert.False(r.IsError);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(TempPath("after.txt")));
    }

    [Fact]
    public async Task RenameFile_RejectsPathSeparatorInNewName()
    {
        var tool = new RenameFileTool(_actions, Roots);
        string path = TempPath("guarded.txt");
        File.WriteAllText(path, "x");

        ToolResult r = await tool.ExecuteAsync("r2", Input(new { path, newName = @"sub\escape.txt" }));

        Assert.True(r.IsError); // a new name with a separator is refused (it is a name, not a path)
        Assert.True(File.Exists(path));
    }

    // ── delete_file (Recycle Bin) ────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteFile_RemovesOriginal_ViaRecycleBin()
    {
        var tool = new DeleteFileTool(_actions, Roots);
        string path = TempPath("trash-me.txt");
        File.WriteAllText(path, "deletable");
        Assert.True(File.Exists(path));

        ToolResult r = await tool.ExecuteAsync("del1", Input(new { path }));

        Assert.False(r.IsError);
        // The original is gone (sent to the Recycle Bin — recoverable). We do NOT inspect the Recycle Bin.
        Assert.False(File.Exists(path));
    }

    // ── SCOPE CONFINEMENT (§12 layer 1, enforced before any side effect) ──────────────

    [Fact]
    public void WriteFile_OutsideRoot_IsRejected_BySystem32_AndSiblingTemp()
    {
        var tool = new WriteFileTool(_actions, Roots);
        // Descriptor confined to THIS test's temp root (the real tool is user-profile-rooted; here we
        // narrow the scope so an out-of-root target is provable).
        ToolDescriptor scoped = tool.Descriptor with { Scope = TempFsScope(_tempRoot, requiresConfirmation: true) };

        // (a) An absolute system path far outside the root.
        Assert.Throws<ScopeViolationException>(() =>
            _enforcer.EnsureWithinScope(scoped, Input(new { path = @"C:\Windows\System32\axon-evil.txt", content = "x" })));

        // (b) A sibling temp directory OUTSIDE the granted root (prefix-confusion guard).
        string siblingOutside = Path.Combine(Path.GetTempPath(), "axon-OUTSIDE-" + Guid.NewGuid().ToString("N"), "x.txt");
        Assert.Throws<ScopeViolationException>(() =>
            _enforcer.EnsureWithinScope(scoped, Input(new { path = siblingOutside, content = "x" })));

        // A path INSIDE the root passes (no throw) — confinement allows the legitimate target.
        _enforcer.EnsureWithinScope(scoped, Input(new { path = TempPath("ok.txt"), content = "x" }));
    }

    [Fact]
    public void DeleteFile_OutsideRoot_IsRejected()
    {
        var tool = new DeleteFileTool(_actions, Roots);
        ToolDescriptor scoped = tool.Descriptor with { Scope = TempFsScope(_tempRoot, requiresConfirmation: true) };

        Assert.Throws<ScopeViolationException>(() =>
            _enforcer.EnsureWithinScope(scoped, Input(new { path = @"C:\Windows\System32\drivers\etc\hosts" })));

        // Inside the root is allowed.
        _enforcer.EnsureWithinScope(scoped, Input(new { path = TempPath("inside.txt") }));
    }

    [Fact]
    public void CopyMove_DestinationOutsideRoot_IsRejected()
    {
        var copy = new CopyFileTool(_actions, Roots);
        ToolDescriptor scopedCopy = copy.Descriptor with { Scope = TempFsScope(_tempRoot, requiresConfirmation: false) };

        // Source inside, destination outside → rejected on the destination (a write target).
        Assert.Throws<ScopeViolationException>(() =>
            _enforcer.EnsureWithinScope(scopedCopy, Input(new
            {
                source = TempPath("src.txt"),
                destination = @"C:\Windows\System32\axon-evil-copy.txt",
            })));
    }

    // ── write_clipboard round-trip (STA) ──────────────────────────────────────────────

    // ── launch_app idempotency (does NOT start a real app) ────────────────────────────

    [Fact]
    public void LaunchApp_AlreadyRunning_DoesNotStartSecondInstance_ReportsAlreadyRunning()
    {
        // Use THIS test host process's own name as the "app to launch". Because it is already running,
        // LaunchApp must take the idempotent path: it must NOT Process.Start a new copy, and must report
        // that the app was already running. No real user app is launched or killed.
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        string selfName = self.ProcessName; // e.g. "testhost" — already running by definition

        // Sanity: a process of this name is genuinely live, so the idempotent branch will trigger.
        Assert.NotEmpty(System.Diagnostics.Process.GetProcessesByName(selfName));

        LaunchResult r = _actions.LaunchApp(selfName);

        // It found the existing instance rather than spawning one: the result text says "already running".
        Assert.Contains("already running", r.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(r.ProcessId); // the existing pid is reported (a focus may or may not succeed in CI)
    }

    [Fact]
    public async Task WriteClipboard_RoundTrips_WithoutThrowing()
    {
        // This test writes to the REAL clipboard on the owner's live desktop. Save whatever the
        // owner had copied and RESTORE it afterward — the sentinel once clobbered a value the owner
        // was about to paste (live incident 2026-06-09; see the "tests on the OWNER'S LIVE DESKTOP"
        // lesson). Restore is best-effort: only text content is preserved.
        string? original = TryReadClipboardSta();
        var tool = new WriteClipboardTool(_actions);
        string sentinel = "axon-action-clip-" + Guid.NewGuid().ToString("N");
        try
        {
            ToolResult r = await tool.ExecuteAsync("clip1", Input(new { text = sentinel }));

            Assert.False(r.IsError);
            Assert.False(r.ContentIsUntrusted);

            // Best-effort read-back from an STA thread. On a headless/locked-down desktop the clipboard may be
            // unavailable; the test still passes on "no throw" (the write above). Only assert the round-trip
            // when we could actually read text back.
            string? readBack = TryReadClipboardSta();
            if (readBack is not null)
                Assert.Equal(sentinel, readBack);
        }
        finally
        {
            if (!string.IsNullOrEmpty(original))
                try { await tool.ExecuteAsync("clip-restore", Input(new { text = original })); } catch { }
        }
    }

    private static string? TryReadClipboardSta()
    {
        string? value = null;
        var t = new Thread(() =>
        {
            try
            {
                if (System.Windows.Forms.Clipboard.ContainsText())
                    value = System.Windows.Forms.Clipboard.GetText();
            }
            catch { value = null; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        if (!t.Join(TimeSpan.FromSeconds(5)))
            return null;
        return value;
    }

    // ── Descriptor / scope assertions (the CONFIRM vs NO-CONFIRM policy) ───────────────

    [Fact]
    public void Factory_CreatesAllFourteen_AtSystemCallTier_NoneSpendMoney()
    {
        IReadOnlyList<ITool> tools = ActionToolFactory.CreateAll(_actions, Roots);

        // W5: undo_last_file_write is the 14th tool, appended LAST for prompt-cache order stability — see
        // ActionToolFactory.CreateAll's comment.
        Assert.Equal(14, tools.Count);
        Assert.All(tools, t => Assert.Equal(ToolTier.SystemCall, t.Descriptor.Tier));
        Assert.All(tools, t => Assert.False(t.Descriptor.Scope.SpendsMoney));
        // No action tool surfaces untrusted content (results are status strings, not external bodies).
        Assert.All(tools, t => Assert.False(t.Descriptor.Scope.TouchesUntrustedContent));

        var names = tools.Select(t => t.Descriptor.Name).ToArray();
        Assert.Equal(
            new[]
            {
                "write_file", "create_directory", "copy_file", "move_file", "rename_file", "delete_file",
                "launch_app", "close_app",
                "focus_window", "minimize_window", "maximize_window", "close_window",
                "write_clipboard",
                "undo_last_file_write",
            },
            names);
    }

    [Fact]
    public void ConfirmationPolicy_MatchesSpec_Exactly()
    {
        IReadOnlyList<ITool> tools = ActionToolFactory.CreateAll(_actions, Roots);
        var byName = tools.ToDictionary(t => t.Descriptor.Name, t => t.Descriptor.Scope.RequiresConfirmation);

        // New (refined) policy: STATIC confirmation is reserved for the truly dangerous/irreversible
        // actions only. write_file is DYNAMIC (its static flag is false; IConditionalConfirmation decides),
        // so it is NOT in either static set below — see WriteFile_RequiresConfirmation_OnlyForOverwrite.
        var mustConfirm = new[]
        {
            "delete_file", "close_app", "close_window",
        };
        var mustNotConfirm = new[]
        {
            "write_file", "create_directory", "copy_file", "move_file", "rename_file",
            "launch_app", "focus_window", "minimize_window", "maximize_window", "write_clipboard",
            "undo_last_file_write", // W5: an explicit undo request IS the authorization (see the tool's doc comment)
        };

        foreach (string n in mustConfirm)
            Assert.True(byName[n], $"{n} must require confirmation");
        foreach (string n in mustNotConfirm)
            Assert.False(byName[n], $"{n} must NOT statically require confirmation");
    }

    [Fact]
    public async Task WriteFile_RequiresConfirmation_OnlyForOverwrite()
    {
        var tool = new WriteFileTool(_actions, Roots);

        // It implements the conditional-confirmation interface (the gate consults it per-invocation).
        Assert.IsAssignableFrom<IConditionalConfirmation>(tool);
        var conditional = (IConditionalConfirmation)tool;

        // A brand-new (non-existent) target needs NO confirmation.
        string fresh = TempPath("brand-new.txt");
        Assert.False(File.Exists(fresh));
        Assert.False(await conditional.RequiresConfirmationAsync(Input(new { path = fresh, content = "x" })));

        // An EXISTING target (an overwrite) DOES need confirmation.
        string existing = TempPath("already-here.txt");
        File.WriteAllText(existing, "original");
        Assert.True(await conditional.RequiresConfirmationAsync(Input(new { path = existing, content = "x" })));

        // A missing/blank path resolves to nothing to overwrite ⇒ no confirmation (the scope gate rejects it).
        Assert.False(await conditional.RequiresConfirmationAsync(Input(new { content = "x" })));
    }

    // ── W5 informed confirmations: IConfirmationDetailProvider ──────────────────

    [Fact]
    public async Task WriteFile_DetailProvider_OverwriteNamesPathByteCountAndTiming()
    {
        var tool = new WriteFileTool(_actions, Roots);
        string existing = TempPath("report.txt");
        File.WriteAllText(existing, "0123456789"); // 10 bytes

        Assert.IsAssignableFrom<IConfirmationDetailProvider>(tool);
        string? detail = await ((IConfirmationDetailProvider)tool)
            .DescribeConfirmationAsync(Input(new { path = existing, content = "hello", overwrite = true }));

        Assert.NotNull(detail);
        Assert.Contains("OVERWRITES", detail);
        Assert.Contains(existing, detail);
        Assert.Contains("10", detail);   // existing byte count
        Assert.Contains("NOW", detail);  // timing — the email-send incident's core lesson
        Assert.Contains("undo_last_file_write", detail); // reversibility handle
    }

    [Fact]
    public async Task WriteFile_DetailProvider_NewFile_ReturnsNull_NoConfirmationNeededAnyway()
    {
        var tool = new WriteFileTool(_actions, Roots);
        string fresh = TempPath("brand-new-2.txt");

        string? detail = await ((IConfirmationDetailProvider)tool)
            .DescribeConfirmationAsync(Input(new { path = fresh, content = "x" }));

        Assert.Null(detail);
    }

    [Fact]
    public async Task DeleteFile_DetailProvider_NamesTargetAndRecycleBinReversibility()
    {
        var tool = new DeleteFileTool(_actions, Roots);
        string existing = TempPath("to-delete.txt");
        File.WriteAllText(existing, "x");

        Assert.IsAssignableFrom<IConfirmationDetailProvider>(tool);
        string? detail = await ((IConfirmationDetailProvider)tool)
            .DescribeConfirmationAsync(Input(new { path = existing }));

        Assert.NotNull(detail);
        Assert.Contains(existing, detail);
        Assert.Contains("Recycle Bin", detail);
        Assert.Contains("NOW", detail);
        Assert.Contains("recoverable", detail);
    }

    [Fact]
    public async Task LaunchApp_Confirms_OnlyWhenItCouldRunCode()
    {
        // §12 CRITICAL regression (security review 2026-06-10): launch_app was unconfirmed RCE that
        // bypassed the run_powershell gate. It must now confirm whenever a payload could ride along.
        var tool = new LaunchAppTool(_actions);
        Assert.IsAssignableFrom<IConditionalConfirmation>(tool);
        var c = (IConditionalConfirmation)tool;

        // Benign: bare app name, no args → SILENT (the "open Notepad/Spotify" UX).
        Assert.False(await c.RequiresConfirmationAsync(Input(new { app = "notepad" })));
        Assert.False(await c.RequiresConfirmationAsync(Input(new { app = "spotify" })));

        // Dangerous: ANY args → confirm (args are the code-injection vector).
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "notepad", args = "x" })));
        Assert.True(await c.RequiresConfirmationAsync(
            Input(new { app = "powershell.exe", args = "-Command echo pwned" })));

        // Dangerous: a shell/interpreter by name even with no args.
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "powershell" })));
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "cmd.exe" })));
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "wscript" })));

        // Dangerous: a full/relative PATH (not a bare name) — an arbitrary downloaded binary.
        Assert.True(await c.RequiresConfirmationAsync(
            Input(new { app = @"C:\Users\me\Downloads\thing.exe" })));
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "sub/dir/app" })));

        // Dangerous: a runnable-script extension.
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "payload.bat" })));
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "x.ps1" })));

        // Malformed/blank → fail toward confirming.
        Assert.True(await c.RequiresConfirmationAsync(Input(new { app = "" })));
        Assert.True(await c.RequiresConfirmationAsync(Input(new { })));

        // The static descriptor flag stays false — the interface is what gates.
        Assert.False(tool.Descriptor.Scope.RequiresConfirmation);
    }

    [Fact]
    public void FilesystemTools_DeclareGrantedWriteRoots_AndPassConsistencyCheck()
    {
        // The factory now takes the write roots; every filesystem tool declares THOSE as its FsRead+FsWrite.
        var fsToolNames = new HashSet<string>
        {
            "write_file", "create_directory", "copy_file", "move_file", "rename_file", "delete_file",
            "undo_last_file_write", // W5: reverses a write within the same granted roots
        };

        IReadOnlyList<ITool> tools = ActionToolFactory.CreateAll(_actions, Roots);
        foreach (ITool tool in tools)
        {
            ToolDescriptor d = tool.Descriptor;

            // EnsureScopeConsistent must pass for every SystemCall tool (a SystemCall tool MAY declare
            // FsWrite; only ReadOnlyPerception-tier tools are forbidden dangerous scope).
            _enforcer.EnsureScopeConsistent(d);

            if (fsToolNames.Contains(d.Name))
            {
                Assert.Equal(Roots, d.Scope.FsWrite);
                Assert.Equal(Roots, d.Scope.FsRead);
                Assert.True(d.Scope.IsDangerous); // FsWrite non-empty ⇒ gated by the §12 pipeline
            }
            else
            {
                // app/window/clipboard tools touch no files.
                Assert.Empty(d.Scope.FsWrite);
                Assert.Empty(d.Scope.FsRead);
            }

            Assert.Empty(d.Scope.NetHosts);
        }
    }

    [Fact]
    public void FilesystemTools_AcceptMultipleRoots_IncludingDriveRoot()
    {
        // Prove the configurable, multi-root model: the user profile, a bare drive root, and this test's
        // temp root all grant containment; a path outside ALL of them (System32) is rejected.
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[] { profile, "D:\\", _tempRoot };

        var tool = new WriteFileTool(_actions, roots);
        ToolDescriptor d = tool.Descriptor;

        // Inside the temp root → allowed.
        _enforcer.EnsureWithinScope(d, Input(new { path = TempPath("ok.txt"), content = "x" }));
        // Inside the user profile → allowed.
        _enforcer.EnsureWithinScope(d, Input(new { path = Path.Combine(profile, "axon-scope-probe.txt"), content = "x" }));
        // Anywhere under the D: drive root → allowed (bare-drive-root containment).
        _enforcer.EnsureWithinScope(d, Input(new { path = @"D:\some\nested\place\file.txt", content = "x" }));

        // Outside every granted root → rejected.
        Assert.Throws<ScopeViolationException>(() =>
            _enforcer.EnsureWithinScope(d, Input(new { path = @"C:\Windows\System32\axon-evil.txt", content = "x" })));
    }
}
