using System.Diagnostics;
using System.Text;

namespace Axon.Execution;

/// <summary>
/// The production <see cref="IBuildLauncher"/>: runs headless <c>claude -p</c> as a child process CONFINED to the
/// build workspace, streams <c>--output-format stream-json</c> through <see cref="ClaudeStreamParser"/>, and
/// returns the <see cref="BuildOutcome"/>. Mirrors <c>PowerShellExecutor</c>'s process model (redirected I/O,
/// linked-CTS wall-clock timeout, kill-the-whole-tree on timeout/cancel).
///
/// <para><b>Confinement (validated by the spike).</b> cwd = the GUID workspace + <c>--add-dir &lt;ws&gt;</c> +
/// <c>--permission-mode acceptEdits</c> ⇒ the agent auto-applies file edits WITHIN the workspace, no per-action
/// prompts, and cannot silently rewrite protected paths. TEMP/TMP are redirected into the workspace so the
/// child's scratch stays inside — but APPDATA/HOME/USERPROFILE are deliberately LEFT ALONE so Claude Code still
/// finds its own credentials (the spike confirmed auth breaks if those are redirected). The plan prompt is fed
/// via STDIN (not a command-line arg) so arbitrary model-written text can never break argument quoting.</para>
///
/// <para>Never throws out of <see cref="RunAsync"/>: a spawn/ENOENT/auth failure becomes a
/// <see cref="BuildOutcome"/> with <c>Success=false</c> so the manager can announce it cleanly.</para>
/// </summary>
public sealed class ClaudeCodeLauncher : IBuildLauncher
{
    public const int DefaultTimeoutMs = 20 * 60_000; // a build is minutes, not seconds; a hard wall-clock backstop
    private const int MaxStderrChars = 4_000;

    private readonly string _claudeCommand; // "claude" (resolved on PATH by cmd) or a full path to the launcher
    private readonly int _timeoutMs;

    public ClaudeCodeLauncher(string claudeCommand = "claude", int timeoutMs = DefaultTimeoutMs)
    {
        _claudeCommand = string.IsNullOrWhiteSpace(claudeCommand) ? "claude" : claudeCommand;
        _timeoutMs = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;
    }

    public async Task<BuildOutcome> RunAsync(BuildSpec spec, Action<string>? onProgress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var parser = new ClaudeStreamParser();
        var stderr = new StringBuilder();

        try
        {
            // Claude Code is an npm shim (claude.cmd) — launch via cmd.exe so PATH/the .cmd resolves; the plan
            // goes via STDIN so its arbitrary text can't break command-line quoting. Only simple, safe args here.
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = spec.WorkspaceDir,
            };
            foreach (var a in new[]
            {
                "/c", _claudeCommand, "-p",
                "--permission-mode", "acceptEdits",
                "--add-dir", spec.WorkspaceDir,
                "--max-turns", spec.MaxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--model", spec.Model,
                "--output-format", "stream-json",
                "--verbose",
            })
                psi.ArgumentList.Add(a);

            // Redirect ONLY scratch (TEMP/TMP) into the workspace; leave APPDATA/HOME so auth still resolves.
            string scratch = Path.Combine(spec.WorkspaceDir, ".scratch");
            try { Directory.CreateDirectory(scratch); } catch { /* best-effort */ }
            psi.Environment["TEMP"] = scratch;
            psi.Environment["TMP"] = scratch;
            // Use the user's Claude Code SUBSCRIPTION (their logged-in `claude` session), NOT an API key. Clear
            // ANTHROPIC_API_KEY/BASE_URL from the child env so even an inherited system key can't force the build
            // onto the metered API — the build is covered by the subscription.
            psi.Environment.Remove("ANTHROPIC_API_KEY");
            psi.Environment.Remove("ANTHROPIC_AUTH_TOKEN");
            psi.Environment.Remove("ANTHROPIC_BASE_URL");

            using var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                if (parser.Feed(e.Data)) onProgress?.Invoke(parser.LastStatus);
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null && stderr.Length < MaxStderrChars) stderr.Append(e.Data).Append('\n');
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // Feed the plan via stdin, then close it so `claude -p` stops waiting for input.
            try { await proc.StandardInput.WriteAsync(spec.Plan).ConfigureAwait(false); }
            catch { /* the child may have exited already */ }
            finally { try { proc.StandardInput.Close(); } catch { } }

            bool timedOut = false;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(_timeoutMs);
                try { await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    timedOut = !ct.IsCancellationRequested;
                    TryKillTree(proc);
                    if (ct.IsCancellationRequested) throw; // a real caller/quit cancel propagates
                }
            }
            try { proc.WaitForExit(2000); } catch { }

            int exit = timedOut ? 124 : SafeExit(proc);
            bool success = parser.Completed ? parser.Success : (exit == 0);
            string result = parser.ResultText.Length > 0
                ? parser.ResultText
                : (timedOut ? "(build hit the time limit)" : success ? "build finished" : "build failed");

            return new BuildOutcome(
                spec.BuildId, spec.Name, spec.WorkspaceDir,
                ExitCode: exit, Success: success, FilesChanged: parser.FilesTouched,
                ActualUsd: parser.CostUsd, StderrTail: Tail(stderr.ToString()), ResultText: result);
        }
        catch (OperationCanceledException)
        {
            throw; // caller/quit cancel — let the manager treat it as cancelled
        }
        catch (Exception ex)
        {
            // ENOENT (claude missing) / pipe / auth-launch failure → a clean failed outcome, never a throw.
            return new BuildOutcome(
                spec.BuildId, spec.Name, spec.WorkspaceDir,
                ExitCode: -1, Success: false, FilesChanged: parser.FilesTouched,
                ActualUsd: parser.CostUsd, StderrTail: Tail(stderr + "\n" + ex.Message),
                ResultText: "couldn't start Claude Code — is it installed and signed in?");
        }
    }

    private static int SafeExit(Process p) { try { return p.HasExited ? p.ExitCode : -1; } catch { return -1; } }
    private static void TryKillTree(Process p) { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } }
    private static string Tail(string s) => s.Length <= MaxStderrChars ? s : s[^MaxStderrChars..];
}
