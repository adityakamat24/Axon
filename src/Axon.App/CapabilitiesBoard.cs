using System.Net;
using System.Text;
using Axon.Core;

namespace Axon;

/// <summary>
/// PURE builder for the self-documenting capabilities board — "what can you do?" answered from the LIVE tool
/// registry, so it always reflects what is actually enabled on THIS machine (no doc drift, no marketing).
/// Tools are grouped into human themes (not internal tiers), each with a friendly line and a "say this"
/// example chip (data-ask → tapping one runs it). Unknown/new tools fall into their theme by name heuristics
/// and humanized fallback text — the board never goes stale when tools are added.
/// </summary>
internal static class CapabilitiesBoard
{
    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");

    // Theme → (icon, blurb, example utterance). Order = display order.
    private static readonly (string Key, string Title, string Example)[] Themes =
    {
        ("voice",   "Talk & ask anything",      "What's the weather looking like?"),
        ("see",     "See your screen",          "What am I looking at?"),
        ("web",     "Search & read the web",    "Pull up today's AI news on screen"),
        ("show",    "Show things beautifully",  "Make me a tip calculator"),
        ("files",   "Work your files & apps",   "Tidy my Downloads folder into subfolders"),
        ("music",   "Control your music",       "Play my focus playlist"),
        ("time",    "Remember & remind",        "Remind me at 6 to stretch"),
        ("watch",   "Watch for things",         "Tell me when the render finishes in my exports folder"),
        ("memory",  "Know you & your history",  "What did we do yesterday?"),
        ("build",   "Build software for you",   "Build me a pomodoro timer app"),
        ("skills",  "Teach itself new tools",   "Teach yourself to convert HEIC photos to JPG"),
        ("trust",   "Show its glass box",       "What have you done today?"),
    };

    /// <summary>Maps a registered tool name onto a theme key (name heuristics; default = files/apps).</summary>
    internal static string ThemeOf(string toolName)
    {
        string n = toolName.ToLowerInvariant();
        if (n.Contains("screen") || n.Contains("look")) return "see";
        if (n.Contains("web") || n.Contains("url") || n.Contains("search")) return "web";
        if (n.Contains("view") || n.Contains("board") || n.Contains("option") || n.Contains("canvas")) return "show";
        if (n.Contains("spotify") || n.Contains("play")) return "music";
        if (n.Contains("remind") || n.Contains("timer") || n.Contains("brief")) return "time";
        if (n.Contains("watch")) return "watch";
        if (n.Contains("memor") || n.Contains("remember") || n.Contains("recall") || n.Contains("forget")) return "memory";
        if (n.Contains("build") || n.Contains("delegate")) return "build";
        if (n.Contains("skill")) return "skills";
        if (n.Contains("activity") || n.Contains("spending") || n.Contains("audit") || n.Contains("capabilit")) return "trust";
        return "files";
    }

    /// <summary>Builds the board from the live registry's descriptors + which optional subsystems are off.</summary>
    public static string Build(IReadOnlyList<ToolDescriptor> tools, IReadOnlyList<string> disabledNotes)
    {
        var byTheme = tools.GroupBy(t => ThemeOf(t.Name)).ToDictionary(g => g.Key, g => g.Count());

        var sb = new StringBuilder();
        sb.Append("<div class=\"ax-panel\"><p class=\"ax-snippet\">Everything below is live on this machine right now — ")
          .Append($"{tools.Count} abilities, all behind the same rules: destructive things ask first, every action is logged ")
          .Append("locally, and your keys never leave this PC. <b>Tap any chip to try it.</b></p></div>");

        sb.Append("<div class=\"ax-grid\" style=\"margin-top:16px\">");
        foreach (var (key, title, example) in Themes)
        {
            if (!byTheme.TryGetValue(key, out int count) || count == 0)
                continue; // theme has no live tools on this machine — don't advertise it
            sb.Append("<article class=\"ax-card\">")
              .Append($"<h2 class=\"ax-headline\">{Enc(title)}</h2>")
              .Append($"<p class=\"ax-meta\">{count} tool{(count == 1 ? "" : "s")}</p>")
              .Append($"<div class=\"ax-actions\" style=\"margin-top:10px\"><span class=\"ax-action\" data-ask=\"{Enc(example)}\">")
              .Append($"“{Enc(example)}”</span></div>")
              .Append("</article>");
        }
        sb.Append("</div>");

        if (disabledNotes.Count > 0)
        {
            sb.Append("<div class=\"ax-panel\" style=\"margin-top:16px\"><p class=\"ax-snippet\">Not enabled right now: ")
              .Append(Enc(string.Join(" · ", disabledNotes)))
              .Append("</p></div>");
        }
        return sb.ToString();
    }
}

/// <summary>The <c>show_capabilities</c> tool — "what can you do / help" → the live capabilities board.</summary>
public sealed class ShowCapabilitiesTool : ITool
{
    public const string ToolName = "show_capabilities";
    private readonly Func<IReadOnlyList<ToolDescriptor>> _descriptors;
    private readonly Func<IReadOnlyList<string>> _disabledNotes;
    private readonly Action<ViewPayload?> _render;

    public ShowCapabilitiesTool(
        Func<IReadOnlyList<ToolDescriptor>> descriptors,
        Func<IReadOnlyList<string>> disabledNotes,
        Action<ViewPayload?> render)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(disabledNotes);
        ArgumentNullException.ThrowIfNull(render);
        _descriptors = descriptors;
        _disabledNotes = disabledNotes;
        _render = render;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show the user everything Axon can do on THIS machine — a live capabilities board generated from " +
                "the actual tool registry. Use for \"what can you do\", \"help\", \"what do you know how to do\".",
            InputSchema: System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, System.Text.Json.JsonElement input, CancellationToken ct = default)
    {
        var tools = _descriptors();
        _render(new ViewPayload("What Axon can do", CapabilitiesBoard.Build(tools, _disabledNotes())));
        return Task.FromResult(ToolResult.Ok(toolUseId,
            $"Put the live capabilities board on screen ({tools.Count} abilities, grouped by theme, with tappable " +
            "example phrases). Give a warm 2-sentence overview and invite them to tap a chip or just ask."));
    }
}
