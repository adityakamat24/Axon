namespace Axon.Core;

/// <summary>
/// The single CompanionManager-facing surface of the reasoning plane: run ONE conversational turn (the manual
/// tool_use ⇄ tool_result loop behind it) and return the final spoken reply. Extracting this one-member
/// abstraction lets the voice loop be unit-tested against a trivial scripted reply WITHOUT standing up the full
/// <c>ReasoningOrchestrator</c> + LLM client + §12 safety substrate. The concrete
/// <c>ReasoningOrchestrator</c> implements it; its <c>RunAsync</c> signature is unchanged.
/// </summary>
public interface IReasoningOrchestrator
{
    Task<string> RunAsync(string transcript, IReadOnlyList<ScreenshotResult>? screenshots, CancellationToken ct = default);
}
