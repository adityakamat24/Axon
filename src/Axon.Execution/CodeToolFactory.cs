using Axon.Core;

namespace Axon.Execution;

/// <summary>One-line composition helper for the code-as-action tool plane (mirrors the other factories).</summary>
public static class CodeToolFactory
{
    public static IReadOnlyList<ITool> CreateAll(
        ICodeExecutor executor, IConfirmationGate gate, IAuditLog audit, string forensicDir, IReadOnlyList<string> writeRoots)
    {
        ArgumentNullException.ThrowIfNull(executor);
        return new ITool[] { new RunPowerShellTool(executor, gate, audit, forensicDir, writeRoots) };
    }
}
