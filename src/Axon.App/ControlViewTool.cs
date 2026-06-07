using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>A navigation command for the Axon canvas: open a URL in it, go back to the board, or scroll.</summary>
public sealed record CanvasCommand(string Action, string? Url);

/// <summary>
/// The <c>control_view</c> tool — voice control of the canvas that <c>show_view</c> opened. Together with the
/// per-turn board context (the numbered item list the orchestrator injects), it closes the deixis loop: "open the
/// third one" → the model resolves item 3's URL from the context → <c>control_view(open, url)</c> → the canvas
/// navigates to the real page; "go back" → the board; "scroll down" → the page scrolls. Like the other canvas
/// tools it is a pure UI bridge (it only drives the user's own display surface — no money/FS/privileged effects),
/// so it registers without the §12 gate and signals the UI through an injected callback. The http/https check
/// here is defense-in-depth: the canvas re-validates before navigating.
/// </summary>
public sealed class ControlViewTool : ITool
{
    public const string ToolName = "control_view";
    private static readonly string[] Actions = ["open", "back", "scroll_down", "scroll_up", "save_pdf"];
    private readonly Action<CanvasCommand> _command;

    public ControlViewTool(Action<CanvasCommand> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _command = command;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Drive the on-screen view window by voice. Actions: 'open' = open a URL inside the view (use the " +
                "EXACT url of the board item the user referred to — \"open the third one\" / \"the NVIDIA one\" — " +
                "from the on-screen board context); 'back' = return from an opened page to the board; " +
                "'scroll_down'/'scroll_up' = scroll the view; 'save_pdf' = export what's currently shown to a " +
                "timestamped PDF in the user's Downloads folder (\"save this board as a PDF\"). Only meaningful " +
                "while a view is on screen (show_view). To dismiss the window entirely use close_view.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "action": { "type": "string", "enum": ["open", "back", "scroll_down", "scroll_up", "save_pdf"], "description": "What to do with the view." },
                    "url": { "type": "string", "description": "For 'open' only: the exact http(s) URL to open inside the view — copied verbatim from the board item." }
                  },
                  "required": ["action"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? action = ReadString(input, "action")?.Trim().ToLowerInvariant();
        if (action is null || Array.IndexOf(Actions, action) < 0)
            return Task.FromResult(ToolResult.Error(toolUseId,
                "control_view needs 'action': one of open, back, scroll_down, scroll_up."));

        string? url = ReadString(input, "url");
        if (action == "open")
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return Task.FromResult(ToolResult.Error(toolUseId,
                    "control_view 'open' needs 'url' — an absolute http(s) URL copied exactly from the board item."));
            }
            url = uri.ToString();
        }

        _command(new CanvasCommand(action, action == "open" ? url : null));
        return Task.FromResult(ToolResult.Ok(toolUseId, action switch
        {
            "open"     => "Opened it in the view. Tell the user briefly — they're looking at it.",
            "back"     => "Went back to the board.",
            "save_pdf" => "Saving the view as a timestamped PDF in the user's Downloads folder — tell them that's where it landed.",
            _          => "Scrolled the view.",
        }));
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
