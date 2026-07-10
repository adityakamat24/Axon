using System;
using System.Collections.Generic;
using System.Linq;
using Axon.Core;

namespace Axon;

/// <summary>
/// Honest, mechanically-generated egress disclosure (W12): enumerates, in one place, what data leaves
/// this PC and where it goes. There is no Axon account or server — but that does NOT mean nothing
/// leaves the machine: your voice, screen text, clipboard, file contents, web pages, and MCP results
/// are sent to the providers you configure (Anthropic, plus any MCP servers you add) under your own
/// keys, as part of getting an answer. This class is the single source of truth for that disclosure so
/// the Settings "Data &amp; privacy" pane, the FirstRunWizard trust card, and any confirmation dialog say
/// the same thing.
///
/// <para><b>Mechanical vs. hand-listed:</b> most per-feature rows are generated FROM
/// <see cref="ToolDescriptor.Scope"/>'s <see cref="CapabilityScope.TouchesUntrustedContent"/> flag — the
/// SAME flag the §12 untrusted-content firewall already uses to route a tool's result through the
/// tool-less reader instead of the privileged conversation (see AXON_PRD.md §12 layer 5). A tool cannot
/// touch untrusted content without also disclosing it here; there is no second place to keep in sync.
/// A handful of things are NOT tools at all (the voice/text transcript itself, recalled long-term memory
/// facts folded into every turn's context, and the generic "any MCP server" story) and are hand-listed
/// in <see cref="AlwaysOnRows"/> instead.</para>
/// </summary>
public static class EgressDisclosure
{
    /// <summary>One disclosure line: what leaves the machine, when, and to where.</summary>
    public sealed record Row(
        string Feature,
        string Detail,
        string Trigger,
        string Destination,
        string? ToolName = null);

    // ── Hand-listed: always-on egress that is not tied to any single tool call ──────────────────────

    /// <summary>
    /// Egress that happens on essentially every turn, regardless of which (if any) tool fires. Hand-listed
    /// because none of these is itself a <see cref="ToolDescriptor"/> — the transcript and memory context
    /// are folded into the conversation before the tool loop even starts, and "any MCP server" is a
    /// category, not a single named tool.
    /// </summary>
    public static IReadOnlyList<Row> AlwaysOnRows { get; } = new List<Row>
    {
        new(
            Feature: "Voice / text conversation",
            Detail: "What you say (or type) to Axon, and its replies, so it can understand you and respond.",
            Trigger: "Every turn",
            Destination: "Anthropic"),
        new(
            Feature: "Memory facts",
            Detail: "Long-term facts you've asked Axon to remember (e.g. \"remember I'm allergic to peanuts\") are folded into the context sent to Anthropic so it can use them.",
            Trigger: "Every turn Axon has a relevant fact",
            Destination: "Anthropic"),
        new(
            Feature: "MCP servers",
            Detail: "Tool calls and their results for any MCP server you connect (GitHub, Notion, Gmail, and so on) round-trip to that server.",
            Trigger: "When you connect a server and its tools are used",
            Destination: "that server's operator, and Anthropic"),
    }.AsReadOnly();

    // ── Mechanical: per-tool rows, generated from CapabilityScope.TouchesUntrustedContent ───────────

    /// <summary>
    /// Hand-authored labels for the built-in tools known to touch untrusted content, keyed by
    /// <see cref="ToolDescriptor.Name"/>. This is presentation polish ONLY (a friendlier feature name +
    /// plain-English detail than the raw tool description) — a tool NOT in this map still gets a row from
    /// <see cref="ToolRows(System.Collections.Generic.IEnumerable{Axon.Core.ToolDescriptor})"/> via the
    /// generic fallback below, so nothing is silently omitted from disclosure when a new untrusted-content
    /// tool ships without a matching entry here.
    ///
    /// <para><c>send_to_phone</c> is the deliberate exception: its clipboard read never re-enters the
    /// model's context (see PhoneSendTool's own comment — "relayed opaque, never echoed back"), so its
    /// destination is the user's own paired phone, NOT Anthropic. Mechanically flagging it the same as
    /// every other untrusted-content tool would be dishonest in the other direction (over-claiming egress
    /// to Anthropic that does not happen), which is why it gets an explicit override here rather than
    /// falling through to the generic "Anthropic" default.</para>
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string Feature, string Detail, string Destination)> KnownToolEgress =
        new Dictionary<string, (string, string, string)>
        {
            ["read_file"] = ("File reading",
                "The contents of a file you ask Axon to read or summarize.", "Anthropic"),
            ["read_pdf"] = ("PDF reading",
                "Text extracted from a PDF you ask Axon to read (including on-device OCR of scanned pages).", "Anthropic"),
            ["read_clipboard"] = ("Clipboard",
                "The text currently on your clipboard, when you ask Axon to read or use it.", "Anthropic"),
            ["grab_selection"] = ("Selected text",
                "Text you have highlighted in another app, when you ask Axon to transform it.", "Anthropic"),
            ["read_url"] = ("Web browsing",
                "The content of a web page you ask Axon to fetch or read.", "Anthropic"),
            ["web_search"] = ("Web search",
                "Your search query and the resulting search snippets.", "Anthropic"),
            ["web_fetch_data"] = ("Web page data",
                "Raw content fetched from a web page to build a live board.", "Anthropic"),
            ["news_lookup"] = ("News content",
                "Article text and summaries fetched to build a news board.", "Anthropic"),
            ["look_at_screen"] = ("Screen capture",
                "A screenshot of your active monitor, plus its OCR'd text.", "Anthropic"),
            ["read_screen_text"] = ("Screen text",
                "Text Axon reads off your screen via UI Automation.", "Anthropic"),
            ["read_window_text"] = ("Window text",
                "The text content of a specific window you ask about.", "Anthropic"),
            ["meeting_live"] = ("Meeting audio",
                "A live transcript of your mic and system audio while you're capturing a meeting.", "Anthropic"),
            ["run_powershell"] = ("PowerShell output",
                "The output of a script Axon runs after your approval (it may include fetched web/file content).", "Anthropic"),
            ["delegate_build"] = ("Background build",
                "Code and command output from a delegated Claude Code build session.", "Anthropic"),
            ["recall_memory"] = ("Memory recall",
                "Long-term facts and episodic history Axon retrieves to answer you.", "Anthropic"),
            ["send_to_phone"] = ("Phone handoff",
                "The clipboard content, when you ask Axon to send it to your phone.", "your paired phone only (stays on your devices)"),
        };

    /// <summary>Longest a fallback tool's own <see cref="ToolDescriptor.Description"/> is shown before truncation.</summary>
    private const int MaxFallbackDetailChars = 160;

    /// <summary>
    /// The disclosure row for ONE tool, or null if it does not touch untrusted content (nothing to
    /// disclose). Suitable for annotating a single confirmation payload inline — e.g. a §12 confirmation
    /// dialog can append "<c>this sends {Detail} to {Destination}</c>" right next to the action it's about
    /// to gate, without pulling in the whole Settings-pane row list.
    /// </summary>
    public static Row? DescribeTool(ToolDescriptor descriptor)
    {
        if (descriptor is null || !descriptor.Scope.TouchesUntrustedContent)
            return null;

        if (KnownToolEgress.TryGetValue(descriptor.Name, out var known))
        {
            return new Row(known.Feature, known.Detail, "When you use this feature", known.Destination, descriptor.Name);
        }

        // Generic, mechanically-safe fallback for any untrusted-content tool we have not hand-labelled yet
        // (a brand-new built-in tool, or one bridged in from a connected MCP server). Errs toward MORE
        // disclosure rather than less: we don't know whether this tool also talks to a third party of its
        // own, so we say so rather than implicitly promising "Anthropic only".
        string detail = descriptor.Description ?? "";
        if (detail.Length > MaxFallbackDetailChars)
            detail = detail[..MaxFallbackDetailChars].TrimEnd() + "…";

        return new Row(
            Feature: $"Other tool ({descriptor.Name})",
            Detail: string.IsNullOrWhiteSpace(detail) ? "This tool's result." : detail,
            Trigger: "When you use this feature",
            Destination: "Anthropic (and, if this tool calls an external service, that service too)",
            ToolName: descriptor.Name);
    }

    /// <summary>
    /// One row per registered tool that touches untrusted content — the mechanical half of the disclosure.
    /// Order follows <paramref name="descriptors"/> (which, for a live <see cref="IToolRegistry"/>, is the
    /// stable registration order), so the Settings pane lists them in a predictable, non-shuffling order.
    /// </summary>
    public static IReadOnlyList<Row> ToolRows(IEnumerable<ToolDescriptor> descriptors) =>
        (descriptors ?? Enumerable.Empty<ToolDescriptor>())
            .Select(DescribeTool)
            .Where(row => row is not null)
            .Select(row => row!)
            .ToList();

    /// <summary>Convenience overload reading straight from a live registry.</summary>
    public static IReadOnlyList<Row> ToolRows(IToolRegistry registry) =>
        ToolRows(registry?.Descriptors ?? Array.Empty<ToolDescriptor>());

    /// <summary>
    /// The FULL disclosure: <see cref="AlwaysOnRows"/> followed by <see cref="ToolRows(IEnumerable{ToolDescriptor})"/>.
    /// This is what a Settings "Data &amp; privacy" pane should bind to.
    /// </summary>
    public static IReadOnlyList<Row> AllRows(IEnumerable<ToolDescriptor> descriptors) =>
        AlwaysOnRows.Concat(ToolRows(descriptors)).ToList();

    /// <summary>Convenience overload reading straight from a live registry.</summary>
    public static IReadOnlyList<Row> AllRows(IToolRegistry registry) =>
        AllRows(registry?.Descriptors ?? Array.Empty<ToolDescriptor>());

    /// <summary>One human-readable line for a row (e.g. for a plain-text confirmation payload or log line).</summary>
    public static string FormatLine(Row row) =>
        $"{row.Feature}: {row.Detail} → sent to {row.Destination} ({row.Trigger}).";

    /// <summary><see cref="FormatLine"/> applied to every row, in order.</summary>
    public static IReadOnlyList<string> AsDisplayLines(IEnumerable<Row> rows) =>
        (rows ?? Enumerable.Empty<Row>()).Select(FormatLine).ToList();
}
