using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Axon.Core;

namespace Axon.Execution;

/// <summary>
/// Runs an (already user-approved) PowerShell script in the user's LIVE session with their NORMAL privileges —
/// not the restricted-token sandbox, never elevated. This is the trusted counterpart to <c>RestrictedTokenSandbox</c>:
/// the §12 boundary is the human approval + audit the caller performs BEFORE calling this; here we only run the
/// script bounded by a timeout, capture size-capped output, kill the whole process tree on timeout/cancel, and
/// keep the script in a freshly-created owner-only directory (closes the world-readable-%TEMP% TOCTOU).
/// </summary>
public sealed class PowerShellExecutor : ICodeExecutor
{
    /// <summary>Windows PowerShell 5.1 — the same host the skill sandbox uses (never pwsh).</summary>
    private static readonly string PowerShellExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");

    public const int DefaultTimeoutMs = 60_000;
    private const int MaxOutputChars = 24_000; // matches the orchestrator's trusted-result ballpark

    private readonly string _workspaceRoot;
    private readonly int _timeoutMs;

    /// <param name="workspaceRoot">Parent dir for per-run script folders (e.g. %AppData%\Axon\codex\runs).</param>
    public PowerShellExecutor(string workspaceRoot, int timeoutMs = DefaultTimeoutMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _workspaceRoot = workspaceRoot;
        _timeoutMs = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;
    }

    public async Task<CodeRunResult> RunAsync(string script, CancellationToken ct = default)
    {
        Directory.CreateDirectory(_workspaceRoot);
        string runDir = Path.Combine(_workspaceRoot, "run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);
        TryRestrictToOwner(runDir);
        string scriptPath = Path.Combine(runDir, "script.ps1");

        try
        {
            // Write WITHOUT a BOM so the bytes match what was hashed/shown; PowerShell 5.1 reads UTF-8 fine.
            await File.WriteAllTextAsync(scriptPath, script ?? "", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct)
                .ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = File.Exists(PowerShellExe) ? PowerShellExe : "powershell.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,   // in-session, inherits the user's token; NOT elevated
                CreateNoWindow = true,
                WorkingDirectory = runDir,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-NoLogo", "-ExecutionPolicy", "Bypass", "-File", scriptPath })
                psi.ArgumentList.Add(a);

            using var proc = new Process { StartInfo = psi };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null && stdout.Length < MaxOutputChars) stdout.Append(e.Data).Append('\n'); };
            proc.ErrorDataReceived  += (_, e) => { if (e.Data is not null && stderr.Length < MaxOutputChars) stderr.Append(e.Data).Append('\n'); };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            bool timedOut = false;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(_timeoutMs);
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Kill the whole tree (runaway or a caller cancel), then let the async readers flush.
                    timedOut = !ct.IsCancellationRequested;
                    TryKillTree(proc);
                    if (ct.IsCancellationRequested)
                        throw;
                }
            }

            // Let BeginOutput/ErrorReadLine drain any buffered final lines after exit/kill.
            try { proc.WaitForExit(2000); } catch { /* already exited / killed */ }

            int exit = timedOut ? 124 : SafeExitCode(proc);
            return new CodeRunResult(exit, Cap(stdout.ToString()), Cap(stderr.ToString()), timedOut);
        }
        finally
        {
            try { Directory.Delete(runDir, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.HasExited ? p.ExitCode : -1; }
        catch { return -1; }
    }

    private static void TryKillTree(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch { /* best-effort */ }
    }

    private static string Cap(string s) =>
        s.Length <= MaxOutputChars ? s : s[..MaxOutputChars] + "\n[output truncated]";

    /// <summary>Best-effort: make the per-run dir readable/writable by the current user ONLY (no inheritance), so another local process can't read or swap the script before PowerShell opens it.</summary>
    private static void TryRestrictToOwner(string dir)
    {
        try
        {
            var di = new DirectoryInfo(dir);
            DirectorySecurity sec = di.GetAccessControl();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var me = WindowsIdentity.GetCurrent().User;
            if (me is not null)
            {
                sec.AddAccessRule(new FileSystemAccessRule(
                    me, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            }
            di.SetAccessControl(sec);
        }
        catch
        {
            // ACL hardening is best-effort; if it fails the script still runs in a per-run dir that's deleted after.
        }
    }
}
