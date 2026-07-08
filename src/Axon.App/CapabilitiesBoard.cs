using System.Net;
using System.Text;
using Axon.Core;

namespace Axon;

/// <summary>PURE builder for the capabilities board.</summary>
internal static class CapabilitiesBoard
{
    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
    private static string Q(string s) => (char)34 + s + (char)34;
    private static string Attr(string k, string v) => " " + k + "=" + (char)34 + v + (char)34;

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
        ("computer", "Control your computer",   "Click the Save button for me"),
        ("trust",   "Show its glass box",       "What have you done today?"),
    };

    private static readonly Dictionary<string, string> ThemeDesc = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["voice"]  = "Answer questions, explain things, have a conversation -- all by voice or text.",
        ["see"]    = "Read and interpret what is on your screen so you can ask about it.",
        ["web"]    = "Search the web, read articles, and pull live information.",
        ["show"]   = "Render interactive boards, calculators, and views right here.",
        ["files"]  = "Open, move, rename, and organise files and apps.",
        ["music"]  = "Play, pause, skip, and queue tracks in Spotify.",
        ["time"]   = "Set reminders and timers that fire while Axon runs.",
        ["watch"]  = "Monitor folders or conditions and alert you when things change.",
        ["memory"] = "Recall past conversations, facts you have shared, and boards you have seen.",
        ["build"]  = "Write, test, and deploy software on your machine via background builds.",
        ["skills"] = "Learn brand-new capabilities on demand.",
        ["computer"] = "Click, type, toggle, and choose on-screen controls directly -- gated by a security review and a setting; off by default.",
        ["trust"]  = "Show what Axon has done, what it costs, and exactly what it can do.",
    };

    internal static string ThemeOf(string toolName)
    {
        string n = toolName.ToLowerInvariant();
        // Computer-use actuation (ui_click/ui_set_text/ui_toggle/ui_select/ui_invoke_menu) is checked FIRST and
        // by exact prefix (not a bare "ui" substring, which would false-match unrelated names like "build") so
        // this headline capability gets its own bucket instead of falling into the generic "files" catch-all.
        if (n.StartsWith("ui_", StringComparison.Ordinal)) return "computer";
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

    public static string Build(IReadOnlyList<ToolDescriptor> tools, IReadOnlyList<string> disabledNotes)
    {
        var byTheme = tools.GroupBy(t => ThemeOf(t.Name)).ToDictionary(g => g.Key, g => g.Count());
        var sb = new StringBuilder();
        sb.AppendFormat("<p" + Attr("style", "font-size:12px;color:var(--text-muted);margin:0 0 20px") + ">{0} abilities on this machine right now -- destructive things ask first, every action is logged locally, your keys never leave this PC. <b>Tap any chip to try it.</b></p>", tools.Count);
        bool firstTheme = true;
        foreach (var (key, title, example) in Themes)
        {
            if (!byTheme.TryGetValue(key, out int count) || count == 0) continue;
            if (!firstTheme) sb.Append("<div" + Attr("style", "margin-top:8px") + "></div>");
            firstTheme = false;
            sb.AppendFormat("<div class=" + Q("ax-section") + "><div class=" + Q("ax-section-label") + ">{0}</div></div>", Enc(title));
            string desc = ThemeDesc.TryGetValue(key, out string? d) ? d : string.Empty;
            sb.Append("<div" + Attr("style", "border:1px solid var(--border-subtle);border-radius:var(--radius-md);overflow:hidden;margin-bottom:12px") + ">");
            sb.Append("<div" + Attr("style", "display:flex;align-items:center;gap:12px;padding:12px 16px") + ">");
            sb.Append("<div" + Attr("style", "flex:1;min-width:0") + ">");
            sb.AppendFormat("<div" + Attr("style", "font-size:13px;font-weight:600;color:var(--text-primary)") + ">{0}</div>", Enc(title));
            sb.AppendFormat("<div" + Attr("style", "font-size:12px;color:var(--text-secondary);margin-top:2px") + ">{0}</div>", Enc(desc));
            sb.Append("</div>");
            sb.AppendFormat("<span class=" + Q("ax-badge") + Attr("style", "margin-bottom:0") + ">{0} tool{1}</span>", count, count == 1 ? string.Empty : "s");
            sb.Append("</div>");
            sb.AppendFormat("<div" + Attr("style", "padding:0 16px 12px") + "><span class=" + Q("ax-action") + " data-ask=" + Q("{0}") + ">&ldquo;{0}&rdquo;</span></div>", Enc(example));
            sb.Append("</div>");
        }
        if (disabledNotes.Count > 0)
        {
            sb.Append("<div" + Attr("style", "margin-top:16px;padding:14px 16px;background:var(--bg-surface);border:1px solid var(--border-subtle);border-radius:var(--radius-md)") + ">");
            sb.Append("<div class=" + Q("ax-section-label") + Attr("style", "margin-bottom:6px") + ">Not enabled right now</div>");
            sb.AppendFormat("<p" + Attr("style", "font-size:12px;color:var(--text-secondary);margin:0") + ">{0}</p></div>", Enc(string.Join(" &middot; ", disabledNotes)));
        }
        return sb.ToString();
    }
}

/// <summary>The show_capabilities tool.</summary>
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
                "Show the user everything Axon can do on THIS machine -- a live capabilities board generated from " +
                "the actual tool registry. Use for \"what can you do\", \"help\", \"what do you know how to do\".",
            InputSchema: System.Text.Json.JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, System.Text.Json.JsonElement input, CancellationToken ct = default)
    {
        var tools = _descriptors();
        _render(new ViewPayload("What Axon can do", CapabilitiesBoard.Build(tools, _disabledNotes())));
        return Task.FromResult(ToolResult.Ok(toolUseId,
            string.Format("Put the live capabilities board on screen ({0} abilities, grouped by theme, with tappable example phrases). Give a warm 2-sentence overview and invite them to tap a chip or just ask.", tools.Count)));
    }
}