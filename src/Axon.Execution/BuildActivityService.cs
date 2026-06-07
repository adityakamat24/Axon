namespace Axon.Execution;

/// <summary>
/// The island's live-activity source for delegated builds (parallel to <c>ReminderService.GetNextPendingAsync</c>
/// for the timer card). Reads <see cref="BuildJobManager"/>'s in-memory active list (sub-millisecond, no DB) and
/// returns the build to surface on the "Building…" card — the most-recently-started running one — or null.
/// </summary>
public sealed class BuildActivityService
{
    private readonly BuildJobManager _jobs;

    public BuildActivityService(BuildJobManager jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        _jobs = jobs;
    }

    public Task<BuildActivity?> GetNextActiveAsync(CancellationToken ct = default)
    {
        IReadOnlyList<BuildActivity> active = _jobs.ActiveBuilds();
        BuildActivity? pick = active.Count == 0
            ? null
            : active.OrderByDescending(a => a.StartedUtc).First();
        return Task.FromResult(pick);
    }
}
