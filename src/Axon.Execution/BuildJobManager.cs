using System.Security.Cryptography;
using System.Text;
using Axon.Core;

namespace Axon.Execution;

/// <summary>
/// Owns the lifecycle of delegated-build jobs (AXON_PRD.md — code-as-action). <see cref="Start"/> launches a
/// build in the BACKGROUND (the tool has already approved it via §12 + reserved budget + audited
/// <c>build.started</c>) and returns immediately, so the voice loop is never blocked for minutes. As the
/// <see cref="IBuildLauncher"/> streams progress, the job's live <see cref="BuildActivity"/> updates (the island
/// card reads it). On completion the manager commits the ACTUAL cost to the daily <see cref="ISpendLimiter"/>
/// (falling back to the reserved estimate so spend is never under-counted), appends <c>build.completed</c> to the
/// audit log, and raises <see cref="BuildDone"/> for the spoken announcement. Mirrors <c>ReminderService</c>'s
/// resilience: a launcher fault never kills the manager. Disposing cancels + tree-kills every running build.
/// </summary>
public sealed class BuildJobManager : IAsyncDisposable
{
    private readonly IBuildLauncher _launcher;
    private readonly IAuditLog _audit;
    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>Raised once when a build finishes (success or failure). NOT raised for builds cancelled by app shutdown.</summary>
    public event Action<BuildOutcome>? BuildDone;

    public BuildJobManager(IBuildLauncher launcher, IAuditLog audit)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(audit);
        _launcher = launcher;
        _audit = audit;
    }

    /// <summary>Launches <paramref name="spec"/> as a non-blocking background job.</summary>
    public void Start(BuildSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var job = new Job(spec, new BuildActivity(spec.BuildId, spec.Name, DateTime.UtcNow, "starting…", Done: false), jobCts);
        lock (_gate) _jobs[spec.BuildId] = job;
        job.Task = Task.Run(() => RunAsync(spec, jobCts), CancellationToken.None);
    }

    /// <summary>A snapshot of the currently-running builds (for the island activity card).</summary>
    public IReadOnlyList<BuildActivity> ActiveBuilds()
    {
        lock (_gate) return _jobs.Values.Select(j => j.Activity).ToArray();
    }

    private async Task RunAsync(BuildSpec spec, CancellationTokenSource jobCts)
    {
        BuildOutcome outcome;
        bool cancelled = false;
        try
        {
            outcome = await _launcher.RunAsync(spec, status => UpdateStatus(spec.BuildId, status), jobCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            outcome = new BuildOutcome(spec.BuildId, spec.Name, spec.WorkspaceDir, 130, Success: false, 0, 0m, "", "build cancelled");
        }
        catch (Exception ex)
        {
            Logger.Error($"[Build] launcher faulted for '{spec.Name}': {ex.Message}");
            outcome = new BuildOutcome(spec.BuildId, spec.Name, spec.WorkspaceDir, -1, Success: false, 0, 0m, ex.Message, "build error");
        }

        // The build ran on the user's Claude Code SUBSCRIPTION (not the metered API), so there is nothing to
        // commit to the spend ledger — the reported cost is recorded in the audit as INFORMATIONAL only.
        try
        {
            await _audit.AppendAsync(
                outcome.Success ? "build.completed:ok" : "build.completed:error",
                spec.WorkspaceDir, Sha256Hex(spec.Plan),
                $"exit={outcome.ExitCode} files={outcome.FilesChanged} subscription-usage~${outcome.ActualUsd.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)} {Trunc(outcome.StderrTail, 200)}")
                .ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.Error($"[Build] audit append failed: {ex.Message}"); }

        lock (_gate) _jobs.Remove(spec.BuildId);
        jobCts.Dispose();

        // Don't announce a build that was cancelled BY app shutdown (the user is leaving).
        if (!cancelled || !_shutdown.IsCancellationRequested)
            BuildDone?.Invoke(outcome);
    }

    private void UpdateStatus(string buildId, string status)
    {
        lock (_gate)
            if (_jobs.TryGetValue(buildId, out var j))
                j.Activity = j.Activity with { LastStatus = status };
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel(); // tree-kills every running launcher via the linked job tokens
        Task[] running;
        lock (_gate) running = _jobs.Values.Select(j => j.Task).Where(t => t is not null).ToArray()!;
        try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch { /* best-effort drain on quit */ }
        _shutdown.Dispose();
    }

    private static string Sha256Hex(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s ?? ""))).ToLowerInvariant();

    private static string Trunc(string s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n]);

    private sealed class Job(BuildSpec spec, BuildActivity activity, CancellationTokenSource cts)
    {
        public BuildSpec Spec { get; } = spec;
        public BuildActivity Activity { get; set; } = activity;
        public CancellationTokenSource Cts { get; } = cts;
        public Task? Task { get; set; }
    }
}
