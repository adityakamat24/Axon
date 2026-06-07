using Axon.Core;

namespace Axon.Reminders;

/// <summary>
/// One-line composition helper for the reminder tool plane (mirrors <c>MemoryToolFactory</c>), so the App
/// composition root wires the tools without reaching into ctor details. Returns them in a STABLE order
/// (set → list → cancel) so the cached tools+system prefix stays deterministic across runs.
/// </summary>
public static class ReminderToolFactory
{
    public static IEnumerable<ITool> CreateAll(ReminderManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        yield return new SetReminderTool(manager);
        yield return new ListRemindersTool(manager);
        yield return new CancelReminderTool(manager);
    }
}
