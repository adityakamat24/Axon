using Axon.Core;

namespace Axon.Memory;

/// <summary>
/// One-line composition helper for the persistent-memory tool plane (mirrors <c>SkillToolFactory</c> /
/// <c>PerceptionToolFactory</c>), so the App composition root wires the memory tools without reaching into
/// ctor details. Returns the tools in a STABLE order (remember → recall → forget) so the cached tools+system
/// prefix stays deterministic across runs.
/// </summary>
public static class MemoryToolFactory
{
    public static IEnumerable<ITool> CreateAll(MemoryManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        yield return new RememberFactTool(manager);
        yield return new RecallMemoryTool(manager);
        yield return new ForgetFactsTool(manager);
    }
}
