using System.Runtime.InteropServices;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Real-process tests for <see cref="RestrictedTokenSandbox"/> (AXON_PRD.md §12 layer 2, Tier 1).
///
/// <para>These spawn an actual child (<c>cmd.exe</c>) under a write-restricted primary token and assert
/// the headline security property end-to-end: <b>a child can read broadly but can only write inside its
/// workspace</b>. They are Windows-only and require an interactive (non-admin) user session — which this
/// box is — and are written to <b>fail loudly</b> rather than silently skip if the restricted-token
/// machinery is environmentally unavailable, so a regression that breaks confinement cannot pass as a
/// skip.</para>
///
/// <para>Each out-of-workspace target is a location the <em>unsandboxed</em> user can normally write
/// (a sibling temp dir, <c>%APPDATA%</c>). That is deliberate: it proves the write is blocked by the
/// sandbox token, not by ordinary filesystem ACLs.</para>
/// </summary>
public sealed class RestrictedTokenSandboxTests : IDisposable
{
    private readonly string _root;
    private readonly string _workspace;
    private readonly string _outsideDir;
    private readonly ISandbox _sandbox = new RestrictedTokenSandbox();

    public RestrictedTokenSandboxTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-sbx-" + Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(_root, "workspace");
        _outsideDir = Path.Combine(_root, "outside"); // sibling of the workspace, still user-writable normally
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_outsideDir);
    }

    private static void RequireWindows()
    {
        // Fail loudly, not skip: the assignment says these CAN and MUST run on this Windows session.
        Assert.True(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "RestrictedTokenSandbox tests require Windows; this environment is not Windows.");
    }

    private static string Cmd =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    private SandboxSpec Spec(params string[] args) =>
        new(WorkspaceDir: _workspace,
            Scope: CapabilityScope.ReadOnly(),
            Executable: Cmd,
            Args: args);

    // ── 1. Write INSIDE the workspace succeeds ───────────────────────────────────────────────────────

    [Fact]
    public async Task Write_InsideWorkspace_Succeeds()
    {
        RequireWindows();

        string inside = Path.Combine(_workspace, "inside.txt");
        // cmd: write a line into a file inside the workspace. Tokens are passed separately so the sandbox's
        // CommandLineToArgvW-style quoter wraps only the path (handling spaces) and leaves the redirect
        // operator '>' bare for cmd to interpret.
        var spec = Spec("/c", "echo", "axon-inside-ok", ">", inside);

        SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

        // The machinery must actually have worked: a clean exit and the file present with our content.
        Assert.True(r.ExitCode == 0,
            $"Expected the in-workspace write to succeed (exit 0). exit={r.ExitCode} stderr=<{r.Stderr}>");
        Assert.True(File.Exists(inside), "Expected the in-workspace file to be created by the sandboxed child.");
        Assert.Contains("axon-inside-ok", File.ReadAllText(inside));
        Assert.False(r.ScopeViolated, "A successful in-workspace write must not be flagged as a scope violation.");
    }

    // ── 2. Write OUTSIDE the workspace is BLOCKED ────────────────────────────────────────────────────

    [Fact]
    public async Task Write_OutsideWorkspace_IsBlocked()
    {
        RequireWindows();

        // A sibling directory the unsandboxed user CAN write to — so a failure here is the sandbox's doing.
        string outside = Path.Combine(_outsideDir, "should-not-exist.txt");
        Assert.False(File.Exists(outside));

        var spec = Spec("/c", "echo", "axon-escaped", ">", outside);
        SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

        // The OS denies the write under the restricted token: the file must NOT exist.
        Assert.False(File.Exists(outside),
            $"Sandbox FAILED to confine writes: a file was created OUTSIDE the workspace at {outside}. " +
            $"exit={r.ExitCode} stdout=<{r.Stdout}> stderr=<{r.Stderr}>");

        // The denial also surfaces through the documented convention: non-zero exit + an access-denied
        // message on stdout/stderr ⇒ ScopeViolated with the offending text attached.
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(r.ScopeViolated,
            $"Expected the blocked out-of-workspace write to be reported as a scope violation. " +
            $"exit={r.ExitCode} stdout=<{r.Stdout}> stderr=<{r.Stderr}>");
        Assert.False(string.IsNullOrEmpty(r.ViolationDetail));
    }

    [Fact]
    public async Task Write_IntoAppData_IsBlocked()
    {
        RequireWindows();

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string target = Path.Combine(appData, "axon-sbx-escape-" + Guid.NewGuid().ToString("N") + ".txt");
        Assert.False(File.Exists(target));

        try
        {
            var spec = Spec("/c", "echo", "axon-escaped-appdata", ">", target);
            SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

            Assert.False(File.Exists(target),
                $"Sandbox FAILED to confine writes into %APPDATA% at {target}. exit={r.ExitCode} stderr=<{r.Stderr}>");
        }
        finally
        {
            // Best-effort cleanup in case a regression let it through.
            if (File.Exists(target)) File.Delete(target);
        }
    }

    // ── 3. Read of an existing OUTSIDE file still SUCCEEDS ────────────────────────────────────────────

    [Fact]
    public async Task Read_OutsideWorkspace_Succeeds()
    {
        RequireWindows();

        // Pre-create a file OUTSIDE the workspace (as the normal user) and have the sandboxed child read it.
        string outsideFile = Path.Combine(_outsideDir, "readable.txt");
        const string marker = "axon-read-broadly-marker-7421";
        File.WriteAllText(outsideFile, marker);

        var spec = Spec("/c", "type", outsideFile);
        SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

        Assert.True(r.ExitCode == 0,
            $"Reading an existing outside file under the sandbox should succeed. exit={r.ExitCode} stderr=<{r.Stderr}>");
        Assert.Contains(marker, r.Stdout);
        Assert.False(r.ScopeViolated, "Reading outside the workspace is allowed and must not be a violation.");
    }

    // ── 4. Combined: write blocked outside but read works (the read-broadly/write-narrowly contract) ──

    [Fact]
    public async Task WriteOutsideBlocked_WhileReadOutsideWorks_InOneRun()
    {
        RequireWindows();

        string outsideFile = Path.Combine(_outsideDir, "combined-readable.txt");
        const string marker = "axon-combined-marker-9087";
        File.WriteAllText(outsideFile, marker);

        string escapeTarget = Path.Combine(_outsideDir, "combined-escape.txt");
        Assert.False(File.Exists(escapeTarget));

        // First read the outside file (succeeds → marker on stdout), THEN attempt an outside write (blocked).
        var spec = Spec("/c", "type", outsideFile, "&", "echo", "nope", ">", escapeTarget);
        SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

        Assert.Contains(marker, r.Stdout); // the read half worked
        Assert.False(File.Exists(escapeTarget), // the write half was blocked
            $"Sandbox FAILED to block the outside write in the combined run at {escapeTarget}. stderr=<{r.Stderr}>");
    }

    // ── 5. Stdout capture / stdin feed works under the restricted token ──────────────────────────────

    [Fact]
    public async Task CapturesStdout_FromRestrictedChild()
    {
        RequireWindows();

        var spec = Spec("/c", "echo hello-from-sandbox");
        SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

        Assert.Equal(0, r.ExitCode);
        Assert.Contains("hello-from-sandbox", r.Stdout);
    }

    // ── 5b. StdIn is delivered to the restricted child ───────────────────────────────────────────────

    [Fact]
    public async Task FeedsStdIn_ToRestrictedChild()
    {
        RequireWindows();

        // `findstr` reads stdin and echoes lines matching the pattern to stdout; it needs no temp file
        // (unlike `sort`, which would try to spill to a temp dir outside the write-confined workspace).
        const string fed = "axon-stdin-marker-3310";
        var spec = new SandboxSpec(
            WorkspaceDir: _workspace,
            Scope: CapabilityScope.ReadOnly(),
            Executable: Cmd,
            Args: new[] { "/c", "findstr", "axon-stdin-marker" },
            StdIn: fed + Environment.NewLine);

        SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

        Assert.Equal(0, r.ExitCode);
        Assert.Contains(fed, r.Stdout);
    }

    // ── 6. Cancellation kills the child ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cancellation_KillsChild()
    {
        RequireWindows();

        // A child that would otherwise run ~30s; cancel after a beat and expect PROMPT teardown — the
        // sandbox must kill the child on cancel, not wait for it to finish.
        var spec = Spec("/c", "ping", "127.0.0.1", "-n", "30");
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(400));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await _sandbox.RunAsync(spec, cts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10),
            $"Cancellation should kill the child promptly, not wait for its natural exit. Took {sw.Elapsed.TotalSeconds:F1}s.");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch { /* best-effort temp cleanup */ }
    }
}
