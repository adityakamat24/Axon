namespace Axon;

/// <summary>
/// PURE §12-load-bearing decision for the canvas click-to-ask bridge: should a web message received from the
/// WebView2 be accepted as a user-initiated ask? Two independent conditions must BOTH hold (belt and braces —
/// either alone would suffice, neither is trusted alone):
/// <list type="bullet">
/// <item><b>boardIsShown</b> — the canvas's navigation-lifecycle flag: true only between rendering OUR board
/// (NavigateToString) and the next navigation to an external http(s) page. A hostile article page the user
/// clicked into must never be able to inject turns, so leaving the board closes the bridge.</item>
/// <item><b>source</b> — the reporting document's URI. Our NavigateToString boards report about:blank (or
/// empty/data: depending on runtime build); anything http(s) is an external page and is rejected outright.</item>
/// </list>
/// Plus a sanity length cap (the board script also caps at 500). Pure so the gate is unit-testable.
/// </summary>
internal static class CanvasGate
{
    internal const int MaxAskLength = 500;

    internal static bool ShouldAccept(bool boardIsShown, string? source, string? message)
    {
        if (!boardIsShown)
            return false;
        if (string.IsNullOrWhiteSpace(message) || message!.Length > MaxAskLength)
            return false;

        // The source must NOT be a web origin. NavigateToString content reports about:blank / empty / data:
        // depending on the runtime build — accept those shapes only.
        if (string.IsNullOrEmpty(source))
            return true;
        return source == "about:blank" ||
               source!.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
    }
}
