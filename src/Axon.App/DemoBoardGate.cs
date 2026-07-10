using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Axon.Core;

namespace Axon;

/// <summary>
/// W12 — demo-board demotion. The five "one-call live board" recipes (show_news / show_market /
/// show_weather / show_files / show_portfolio, see AppSettings' DemoBoard*Enabled toggles) are gimmick
/// demos layered on top of real data, individually switchable in Settings. When one is switched off, the
/// tool name stays REGISTERED (via <see cref="RegisterGated"/> wrapping it in <see cref="DisabledBoardTool"/>)
/// instead of disappearing from the registry — the FastPath router has hardcoded intents that call these
/// tool names directly by name (see Axon.FastPath.IntentCatalog), completely bypassing the model, so an
/// unregistered name would surface the orchestrator's generic "unknown tool 'show_x'" gate error (the same
/// class of confusing "nothing is loading" failure the board-source timeout fix addressed) instead of a
/// clear, actionable message. See merge_notes for the App.xaml.cs registration sites this wraps.
/// </summary>
public static class DemoBoardGate
{
    /// <summary>
    /// Registers <paramref name="realTool"/> as-is when <paramref name="enabled"/> is true; otherwise
    /// registers a same-named <see cref="DisabledBoardTool"/> stub in its place so the tool is always
    /// resolvable by name, just inert and self-explanatory when off.
    /// </summary>
    public static void RegisterGated(IToolRegistry registry, bool enabled, ITool realTool, string boardLabel)
    {
        registry.Register(enabled ? realTool : new DisabledBoardTool(realTool.Descriptor, boardLabel));
    }
}

/// <summary>
/// A same-named, harmless stand-in for a demo board tool the user has switched off in Settings. Keeps the
/// original <see cref="ToolDescriptor.Name"/>, <see cref="ToolTier"/>, and input schema (so it still looks
/// like a normal, callable tool to both the model's tool list and FastPath's tool-budget bookkeeping) but
/// replaces the scope with a fully inert <see cref="CapabilityScope.ReadOnly()"/> — no fs/net/money, no
/// confirmation, no untrusted content — since it never does anything but explain that it's off.
/// </summary>
public sealed class DisabledBoardTool : ITool
{
    private readonly string _message;

    public ToolDescriptor Descriptor { get; }

    public DisabledBoardTool(ToolDescriptor originalDescriptor, string boardLabel)
    {
        Descriptor = originalDescriptor with { Scope = CapabilityScope.ReadOnly() };
        _message =
            $"The {boardLabel} board is turned off in Settings ▸ Data & privacy ▸ Demo boards. " +
            "Turn it on there if you want to use it.";
    }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
        Task.FromResult(ToolResult.Error(toolUseId, _message));
}
