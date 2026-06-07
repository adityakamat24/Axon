namespace Axon.Core;

/// <summary>
/// Risk classification of a generated script (AXON_PRD.md — code-as-action). Deliberately only two levels: a
/// shell is Turing-complete, so a static scan can NOT prove a script safe — there is NO "auto-run" tier. The
/// analyzer is a UX aid that produces the confirmation summary, NOT a security gate; the real boundary is the
/// user approving each script (shown in full) plus the audit log.
/// </summary>
public enum CodeRiskLevel
{
    /// <summary>Show the user the full script + summary and require explicit approval before running (the default for everything).</summary>
    Confirm,

    /// <summary>An advisory accidental-catastrophe guard (Format/disk-wipe/exec-policy/Defender-off/…). Refused outright. NOT a security boundary — a shell trivially evades a blocklist; everything non-refused still Confirms.</summary>
    Refuse,
}

/// <summary>
/// A conservative, fail-loud assessment of what a generated script MIGHT do — used to build the approval prompt.
/// <see cref="Effects"/> is a SUPERSET of detected risk markers ("may delete files", …), phrased "may", never
/// asserting absence. <see cref="Unanalyzable"/> is true when the script uses constructs the heuristic can't reason
/// about (dynamic/encoded code, .NET calls, call operators) — the summary then warns the user to read it carefully.
/// </summary>
public sealed record CodeRiskAssessment(
    CodeRiskLevel Level,
    IReadOnlyList<string> Effects,
    string Summary,
    bool Unanalyzable);

/// <summary>The outcome of running a script: exit code (124 on timeout), captured stdout/stderr (size-capped), and whether it timed out.</summary>
public sealed record CodeRunResult(int ExitCode, string Stdout, string Stderr, bool TimedOut);

/// <summary>
/// Runs a script in the user's LIVE session (their normal privileges — NOT the restricted-token sandbox, NOT
/// elevated). The §12 boundary for this is the human approval + audit that the CALLER performs BEFORE invoking
/// this; the executor itself just runs the (already-approved) script with bounded time/output and tree-kill.
/// </summary>
public interface ICodeExecutor
{
    Task<CodeRunResult> RunAsync(string script, CancellationToken ct = default);
}
