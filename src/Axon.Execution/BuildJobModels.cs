namespace Axon.Execution;

/// <summary>
/// One delegated-build job: a "build me X" task handed to an autonomous, CONFINED Claude Code session
/// (AXON_PRD.md — code-as-action, the tier above one-off run_powershell + reusable skills). All fields are
/// fixed at launch time; the workspace is a GUID-scoped folder the agent is confined to.
/// </summary>
public sealed record BuildSpec(
    string BuildId,
    string Name,
    string WorkspaceDir,
    string Plan,        // the prompt handed to Claude Code
    string Model,
    int MaxTurns);      // the work/cost bound (the build runs on the SUBSCRIPTION, not the metered API, so there is no USD reservation)

/// <summary>A live snapshot of a running build, for the island's "Building…" activity card.</summary>
public sealed record BuildActivity(string BuildId, string Name, DateTime StartedUtc, string LastStatus, bool Done);

/// <summary>The result of a finished build: exit/success, the agent's final message, real cost, and a stderr tail.</summary>
public sealed record BuildOutcome(
    string BuildId,
    string Name,
    string WorkspaceDir,
    int ExitCode,
    bool Success,
    int FilesChanged,
    decimal ActualUsd,
    string StderrTail,
    string ResultText);

/// <summary>
/// The seam that actually RUNS a build (launches the confined agent, streams progress, returns the outcome).
/// The production implementation shells out to headless <c>claude -p</c>; a future Claude-Agent-SDK launcher can
/// swap in behind this interface without touching the tool, the island, or the §12 wiring. Implementations MUST
/// NOT throw out of <see cref="RunAsync"/> — a spawn/parse/auth failure is reported as
/// <see cref="BuildOutcome"/> with <c>Success = false</c> so the manager can announce it cleanly.
/// </summary>
public interface IBuildLauncher
{
    Task<BuildOutcome> RunAsync(BuildSpec spec, Action<string>? onProgress, CancellationToken ct = default);
}
