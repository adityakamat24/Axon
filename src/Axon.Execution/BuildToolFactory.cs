using Axon.Core;

namespace Axon.Execution;

/// <summary>
/// One-line composition helper for the delegated-build tool plane (mirrors <c>CodeToolFactory</c>), so the App
/// composition root wires <c>delegate_build</c> without reaching into ctor details.
/// </summary>
public static class BuildToolFactory
{
    public static IEnumerable<ITool> CreateAll(
        BuildJobManager jobs, IConfirmationGate gate, IAuditLog audit,
        string buildRoot, string model, IReadOnlyList<string>? writeRoots = null, int defaultMaxTurns = 60)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        yield return new DelegatedBuildTool(jobs, gate, audit, buildRoot, model, writeRoots, defaultMaxTurns);
    }
}
