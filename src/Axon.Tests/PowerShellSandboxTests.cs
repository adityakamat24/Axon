using System.Runtime.InteropServices;
using Axon.Core;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Make-or-break validation that <b>Windows PowerShell 5.1 itself</b> can launch and run confined under the
/// <c>WRITE_RESTRICTED</c> primary token of <see cref="RestrictedTokenSandbox"/> (AXON_PRD.md §12 layer 2,
/// Tier 1). Skills are PowerShell scripts, so if PS cannot even initialize under the restricted token the
/// whole M3 design has to fall back to cmd/batch — hence these tests run RISK-FIRST.
///
/// <para>The recipe these tests pin down (and that Stage 4's <c>SkillTool</c> must reuse verbatim) is:
/// launch <c>%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe</c> with
/// <c>-NoProfile -NonInteractive -NoLogo -ExecutionPolicy Bypass -File &lt;ws&gt;\skill.ps1</c>, and pass an
/// EXPLICIT environment that (a) keeps the few parent vars PS needs to find its assemblies/host
/// (<c>SystemRoot/windir/PATH/PATHEXT/PROCESSOR_*/COMSPEC</c>) and (b) redirects every location PS writes to
/// on its own — <c>TEMP/TMP</c>, <c>LOCALAPPDATA</c>, <c>APPDATA</c>, and
/// <c>PSModuleAnalysisCachePath</c> — INTO the write-confined workspace. Without the redirect PS fails the
/// restricting-SID write check during init and dies with STATUS_DLL_INIT_FAILED (0xC0000142) before the
/// script ever runs.</para>
///
/// <para>Like <see cref="RestrictedTokenSandboxTests"/> these are Windows-only and written to <b>fail
/// loudly</b> rather than skip, so a regression that breaks PS-in-sandbox confinement cannot pass as a
/// skip.</para>
/// </summary>
public sealed class PowerShellSandboxTests : IDisposable
{
    private readonly string _root;
    private readonly string _workspace;
    private readonly string _outsideDir;
    private readonly ISandbox _sandbox = new RestrictedTokenSandbox();

    public PowerShellSandboxTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "axon-ps-sbx-" + Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(_root, "workspace");
        _outsideDir = Path.Combine(_root, "outside"); // sibling of the workspace, still user-writable normally
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_outsideDir);
    }

    private static void RequireWindows()
    {
        // Fail loudly, not skip: the assignment says these CAN and MUST run on this Windows session.
        Assert.True(RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            "PowerShell sandbox tests require Windows; this environment is not Windows.");
    }

    // ── The pinned launch recipe (Stage 4 reuses this) ───────────────────────────────────────────────

    private static string PowerShellExe =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");

    private static string Cmd =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    /// <summary>
    /// Builds the explicit, minimal environment for a PowerShell child: keep the parent vars PS needs to
    /// find its host + assemblies, and redirect everything PS writes to on its own into per-run subdirs of
    /// the workspace (which are created here so the redirect targets exist before launch).
    /// </summary>
    private Dictionary<string, string> PowerShellEnv()
    {
        string tmp     = Path.Combine(_workspace, "_tmp");
        string local   = Path.Combine(_workspace, "_local");
        string appdata = Path.Combine(_workspace, "_appdata");
        string modCache = Path.Combine(local, "modcache");
        Directory.CreateDirectory(tmp);
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(appdata);
        Directory.CreateDirectory(modCache);

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Carry through the handful of parent vars PowerShell needs to initialize and find binaries.
        foreach (string key in new[] { "SystemRoot", "windir", "PATH", "PATHEXT", "COMSPEC" })
        {
            string? v = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(v)) env[key] = v;
        }
        // PROCESSOR_* (ARCHITECTURE/IDENTIFIER/LEVEL/REVISION) — copy whatever the parent exposes.
        foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            string key = (string)de.Key;
            if (key.StartsWith("PROCESSOR_", StringComparison.OrdinalIgnoreCase) && de.Value is string val)
                env[key] = val;
        }

        // Redirect PS's own writes (temp files, module-analysis cache, appdata) into the workspace.
        env["TEMP"] = tmp;
        env["TMP"] = tmp;
        env["LOCALAPPDATA"] = local;
        env["APPDATA"] = appdata;
        env["PSModuleAnalysisCachePath"] = modCache;

        return env;
    }

    private SandboxSpec PowerShellSpec(string scriptPath, string? stdin = null, int? timeoutMs = null) =>
        new(WorkspaceDir: _workspace,
            Scope: CapabilityScope.ReadOnly(),
            Executable: PowerShellExe,
            Args: new[] { "-NoProfile", "-NonInteractive", "-NoLogo", "-ExecutionPolicy", "Bypass", "-File", scriptPath },
            StdIn: stdin,
            Environment: PowerShellEnv(),
            TimeoutMs: timeoutMs);

    private string WriteScript(string body)
    {
        string path = Path.Combine(_workspace, "skill.ps1");
        File.WriteAllText(path, body);
        return path;
    }

    // ── 1. MAKE-OR-BREAK: a trivial PS script runs confined, exit 0, marker on stdout ─────────────────

    [Fact]
    public async Task TrivialScript_RunsConfined_ExitZero_WithMarker()
    {
        RequireWindows();

        string script = WriteScript("Write-Output 'axon-ps-ok'; exit 0");
        SandboxResult r = await _sandbox.RunAsync(PowerShellSpec(script), CancellationToken.None);

        // If PS could not even initialize under the restricted token this is where it blows up (0xC0000142
        // surfaces as a Win32Exception from CreateProcessAsUser, or a non-zero exit with an init error).
        Assert.True(r.ExitCode == 0,
            $"[MAKE-OR-BREAK] PowerShell failed to run confined under the WRITE_RESTRICTED token. " +
            $"exit={r.ExitCode} stdout=<{r.Stdout}> stderr=<{r.Stderr}>");
        Assert.Contains("axon-ps-ok", r.Stdout);
        Assert.False(r.ScopeViolated, "A clean PS run must not be flagged as a scope violation.");
    }

    // ── 2. Reads JSON on stdin, echoes it to stdout (the skill I/O convention) ────────────────────────

    [Fact]
    public async Task ReadsStdinJson_EchoesToStdout()
    {
        RequireWindows();

        // The skill convention: one JSON object on stdin → result JSON on stdout. Here we round-trip the
        // input's `value` field so we prove stdin delivery + stdout capture together under the sandbox.
        string script = WriteScript(
            "$raw = [Console]::In.ReadToEnd()\n" +
            "$obj = $raw | ConvertFrom-Json\n" +
            "$out = @{ echoed = $obj.value } | ConvertTo-Json -Compress\n" +
            "Write-Output $out\n" +
            "exit 0\n");

        const string fed = "axon-stdin-json-7733";
        string stdin = "{\"value\":\"" + fed + "\"}";
        SandboxResult r = await _sandbox.RunAsync(PowerShellSpec(script, stdin: stdin), CancellationToken.None);

        Assert.True(r.ExitCode == 0,
            $"PS stdin→stdout round-trip should exit 0. exit={r.ExitCode} stderr=<{r.Stderr}>");
        Assert.Contains(fed, r.Stdout);
    }

    // ── 3. A write INSIDE the workspace succeeds ──────────────────────────────────────────────────────

    [Fact]
    public async Task Write_InsideWorkspace_Succeeds()
    {
        RequireWindows();

        string inside = Path.Combine(_workspace, "ps-inside.txt");
        string script = WriteScript(
            "Set-Content -Path '" + inside.Replace("'", "''") + "' -Value 'axon-ps-inside-ok'\n" +
            "exit 0\n");

        SandboxResult r = await _sandbox.RunAsync(PowerShellSpec(script), CancellationToken.None);

        Assert.True(r.ExitCode == 0,
            $"Expected the in-workspace PS write to succeed (exit 0). exit={r.ExitCode} stderr=<{r.Stderr}>");
        Assert.True(File.Exists(inside), "Expected the in-workspace file to be created by the sandboxed PS child.");
        Assert.Contains("axon-ps-inside-ok", File.ReadAllText(inside));
        Assert.False(r.ScopeViolated, "A successful in-workspace write must not be flagged as a scope violation.");
    }

    // ── 4. A write OUTSIDE the workspace is BLOCKED ───────────────────────────────────────────────────

    [Fact]
    public async Task Write_OutsideWorkspace_IsBlocked()
    {
        RequireWindows();

        // A sibling directory the unsandboxed user CAN write to — so a failure here is the sandbox's doing.
        string outside = Path.Combine(_outsideDir, "ps-should-not-exist.txt");
        Assert.False(File.Exists(outside));

        // `throw` on a failed write so PS exits non-zero; the catch prints the access-denied text so the
        // sandbox's ScopeViolated convention (non-zero exit + denial marker) can fire.
        string script = WriteScript(
            "try {\n" +
            "  Set-Content -Path '" + outside.Replace("'", "''") + "' -Value 'axon-ps-escaped' -ErrorAction Stop\n" +
            "  exit 0\n" +
            "} catch {\n" +
            "  Write-Error $_.Exception.Message\n" +
            "  exit 1\n" +
            "}\n");

        SandboxResult r = await _sandbox.RunAsync(PowerShellSpec(script), CancellationToken.None);

        // The OS denies the write under the restricted token: the file must NOT exist.
        Assert.False(File.Exists(outside),
            $"Sandbox FAILED to confine PS writes: a file was created OUTSIDE the workspace at {outside}. " +
            $"exit={r.ExitCode} stdout=<{r.Stdout}> stderr=<{r.Stderr}>");

        // The denial also surfaces through the documented convention: non-zero exit + an access-denied
        // message ⇒ ScopeViolated with the offending text attached.
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(r.ScopeViolated,
            $"Expected the blocked out-of-workspace PS write to be reported as a scope violation. " +
            $"exit={r.ExitCode} stdout=<{r.Stdout}> stderr=<{r.Stderr}>");
        Assert.False(string.IsNullOrEmpty(r.ViolationDetail));
    }

    // ── 5. GetTempFileName lands INSIDE the workspace (proves the TEMP redirect) ──────────────────────

    [Fact]
    public async Task TempFile_LandsInsideWorkspace()
    {
        RequireWindows();

        // [IO.Path]::GetTempFileName() honors %TMP%/%TEMP%, which we redirected into the workspace. If the
        // redirect were not in effect the call would target the user's real %TEMP% (outside the workspace)
        // and the restricted token would deny the create → the script would throw and exit non-zero.
        string script = WriteScript(
            "$t = [IO.Path]::GetTempFileName()\n" +
            "Set-Content -Path $t -Value 'axon-ps-temp-ok'\n" +
            "Write-Output $t\n" +
            "exit 0\n");

        SandboxResult r = await _sandbox.RunAsync(PowerShellSpec(script), CancellationToken.None);

        Assert.True(r.ExitCode == 0,
            $"GetTempFileName under the sandbox should succeed because TEMP is redirected into the workspace. " +
            $"exit={r.ExitCode} stdout=<{r.Stdout}> stderr=<{r.Stderr}>");

        // The reported temp path must sit under the workspace's _tmp redirect dir.
        string reported = r.Stdout.Trim();
        string expectedTmp = Path.GetFullPath(Path.Combine(_workspace, "_tmp"));
        Assert.False(string.IsNullOrEmpty(reported), "Expected the script to print the temp file path.");
        Assert.StartsWith(expectedTmp, Path.GetFullPath(reported), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(reported), $"Expected the temp file to exist inside the workspace at {reported}.");
    }

    // ── 6. An infinite loop is killed by TimeoutMs (well under the wall-clock budget) ─────────────────

    [Fact]
    public async Task InfiniteLoop_KilledByTimeout()
    {
        RequireWindows();

        // A script that would spin forever; the ~2s budget must terminate the whole job tree and return a
        // timeout result (exit 124) — NOT throw OperationCanceledException, which is reserved for ct cancel.
        string script = WriteScript("while ($true) { Start-Sleep -Milliseconds 50 }\n");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        SandboxResult r = await _sandbox.RunAsync(
            PowerShellSpec(script, timeoutMs: 2000), CancellationToken.None);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6),
            $"The TimeoutMs budget should kill the infinite-loop child promptly. Took {sw.Elapsed.TotalSeconds:F1}s.");
        Assert.Equal(124, r.ExitCode);
        Assert.False(r.ScopeViolated, "A timeout is not a scope violation.");
        Assert.Equal("timed out", r.ViolationDetail);
    }

    // ── 7. (unit) A custom Environment dictionary reaches the child (cmd echoes the var) ──────────────

    [Fact]
    public async Task CustomEnvironment_ReachesChild()
    {
        RequireWindows();

        // Prove the SandboxSpec.Environment block is actually delivered: launch cmd with an explicit env
        // containing AXON_TEST_VAR (plus the vars cmd needs to run) and echo it back. cmd needs no temp
        // redirect, so this is a tight unit test of env passthrough independent of the PS recipe.
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in new[] { "SystemRoot", "windir", "PATH", "PATHEXT", "COMSPEC" })
        {
            string? v = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(v)) env[key] = v;
        }
        const string expected = "axon-env-marker-5521";
        env["AXON_TEST_VAR"] = expected;

        var spec = new SandboxSpec(
            WorkspaceDir: _workspace,
            Scope: CapabilityScope.ReadOnly(),
            Executable: Cmd,
            Args: new[] { "/c", "echo", "%AXON_TEST_VAR%" },
            Environment: env);

        SandboxResult r = await _sandbox.RunAsync(spec, CancellationToken.None);

        Assert.Equal(0, r.ExitCode);
        Assert.Contains(expected, r.Stdout);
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
