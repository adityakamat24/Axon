using System.Text.Json;
using Axon;
using Axon.Actions;
using Axon.Core;
using Axon.Perception;
using Xunit;
using Row = Axon.EgressDisclosure.Row;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="EgressDisclosure"/> (W12 — honest privacy/egress copy): the mechanical half (one row
/// per <see cref="ToolDescriptor"/> whose <see cref="CapabilityScope.TouchesUntrustedContent"/> flag is
/// set — the SAME flag the §12 untrusted-content firewall already keys off) and the hand-listed half
/// (voice transcript / memory facts / "any MCP server", none of which is itself a tool).
///
/// <para>The headline correctness property under test: a tool flagged <c>TouchesUntrustedContent</c>
/// ALWAYS produces exactly one disclosure row (nothing flagged is ever silently dropped, even if it has no
/// hand-authored label yet — see the generic fallback), and a tool that is NOT flagged never produces one.
/// A dedicated test also locks in the one deliberate exception (<c>send_to_phone</c>, whose clipboard read
/// never re-enters the model's context) so the disclosure never over-claims egress that does not happen.</para>
/// </summary>
public sealed class EgressDisclosureTests
{
    private static JsonElement Schema => JsonDocument.Parse("""{"type":"object"}""").RootElement;

    private static ToolDescriptor Untrusted(string name, string description = "internal description") =>
        new(name, description, Schema, ToolTier.ReadOnlyPerception,
            CapabilityScope.ReadOnly(touchesUntrustedContent: true));

    private static ToolDescriptor Trusted(string name) =>
        new(name, "internal description", Schema, ToolTier.ReadOnlyPerception, CapabilityScope.ReadOnly());

    // ── Mechanical generation: the flag set drives the row set exactly ──────────────────────────────

    [Fact]
    public void ToolRows_OnlyIncludesTouchesUntrustedContentTools()
    {
        var descriptors = new[]
        {
            Untrusted("read_clipboard"),
            Trusted("list_windows"),
            Untrusted("read_url"),
            Trusted("get_time"),
        };

        var rows = EgressDisclosure.ToolRows(descriptors);

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.ToolName == "read_clipboard");
        Assert.Contains(rows, r => r.ToolName == "read_url");
        Assert.DoesNotContain(rows, r => r.ToolName == "list_windows");
        Assert.DoesNotContain(rows, r => r.ToolName == "get_time");
    }

    [Fact]
    public void ToolRows_EmptyDescriptorList_ReturnsEmpty()
    {
        Assert.Empty(EgressDisclosure.ToolRows(System.Array.Empty<ToolDescriptor>()));
    }

    [Fact]
    public void ToolRows_FlagSetMatchesTheKnownEgressToolNames()
    {
        // The documented set of built-in tool names flagged TouchesUntrustedContent:true at the time W12
        // landed (audited via `grep -n "TouchesUntrustedContent: ?true"` across src/). Every one of them
        // must yield exactly one row — none silently dropped.
        string[] knownEgressToolNames =
        {
            "read_file", "read_pdf", "read_clipboard", "grab_selection",
            "read_url", "web_search", "web_fetch_data", "news_lookup",
            "look_at_screen", "read_screen_text", "read_window_text",
            "meeting_live", "run_powershell", "delegate_build", "recall_memory", "send_to_phone",
        };

        var descriptors = new System.Collections.Generic.List<ToolDescriptor>();
        foreach (string name in knownEgressToolNames)
            descriptors.Add(Untrusted(name));

        var rows = EgressDisclosure.ToolRows(descriptors);

        Assert.Equal(knownEgressToolNames.Length, rows.Count);
        foreach (string name in knownEgressToolNames)
            Assert.Contains(rows, r => r.ToolName == name);
    }

    // ── DescribeTool: single-tool lookup for confirmation payloads ──────────────────────────────────

    [Fact]
    public void DescribeTool_ReturnsNull_ForTrustedTool()
    {
        Assert.Null(EgressDisclosure.DescribeTool(Trusted("list_windows")));
    }

    [Fact]
    public void DescribeTool_KnownTool_UsesHandAuthoredLabel_NotRawDescription()
    {
        Row? row = EgressDisclosure.DescribeTool(Untrusted("read_clipboard", "raw internal description text"));

        Assert.NotNull(row);
        Assert.Equal("Clipboard", row!.Feature);
        Assert.Equal("Anthropic", row.Destination);
        Assert.DoesNotContain("raw internal description text", row.Detail);
    }

    [Fact]
    public void DescribeTool_SendToPhone_DestinationIsNotAnthropic()
    {
        // The one deliberate exception: PhoneSendTool's clipboard fallback is relayed opaque to the paired
        // phone and never echoed back into the model's context (see PhoneSendTool.cs), so disclosing it as
        // "sent to Anthropic" would OVER-claim egress that never happens.
        Row? row = EgressDisclosure.DescribeTool(Untrusted("send_to_phone"));

        Assert.NotNull(row);
        Assert.DoesNotContain("Anthropic", row!.Destination);
        Assert.Contains("phone", row.Destination);
    }

    [Fact]
    public void DescribeTool_UnknownUntrustedTool_FallsBackToGenericRow_NeverDropped()
    {
        Row? row = EgressDisclosure.DescribeTool(Untrusted("some_future_tool", "Does a thing on a remote server."));

        Assert.NotNull(row);
        Assert.Equal("some_future_tool", row!.ToolName);
        Assert.Contains("Anthropic", row.Destination);
        Assert.Contains("Does a thing on a remote server.", row.Detail);
    }

    [Fact]
    public void DescribeTool_UnknownTool_TruncatesAnOverlyLongDescription()
    {
        string longDescription = new string('x', 500);
        Row? row = EgressDisclosure.DescribeTool(Untrusted("some_tool", longDescription));

        Assert.NotNull(row);
        Assert.True(row!.Detail.Length < longDescription.Length);
    }

    // ── Hand-listed always-on rows ───────────────────────────────────────────────────────────────────

    [Fact]
    public void AlwaysOnRows_CoversVoiceMemoryAndMcp_AllNamingAnthropic()
    {
        var rows = EgressDisclosure.AlwaysOnRows;

        Assert.Contains(rows, r => r.Feature.Contains("Voice") && r.Destination == "Anthropic");
        Assert.Contains(rows, r => r.Feature.Contains("Memory") && r.Destination == "Anthropic");
        Assert.Contains(rows, r =>
            r.Feature.Contains("MCP") && r.Destination.Contains("Anthropic") && r.Destination.Contains("server"));
    }

    [Fact]
    public void AllRows_IsAlwaysOnRows_FollowedByToolRows()
    {
        var descriptors = new[] { Untrusted("read_clipboard") };
        var all = EgressDisclosure.AllRows(descriptors);

        Assert.Equal(EgressDisclosure.AlwaysOnRows.Count + 1, all.Count);
        for (int i = 0; i < EgressDisclosure.AlwaysOnRows.Count; i++)
            Assert.Equal(EgressDisclosure.AlwaysOnRows[i], all[i]);
        Assert.Equal("read_clipboard", all[^1].ToolName);
    }

    [Fact]
    public void AsDisplayLines_FormatsEveryRowAsOneReadableLine()
    {
        var lines = EgressDisclosure.AsDisplayLines(EgressDisclosure.AlwaysOnRows);

        Assert.Equal(EgressDisclosure.AlwaysOnRows.Count, lines.Count);
        Assert.All(lines, l => Assert.Contains("→ sent to", l)); // "→ sent to"
    }

    // ── Anchored to REAL tool wiring (not just synthetic descriptors) ───────────────────────────────

    private sealed class RecordingInjector : IInputInjector
    {
        public void MoveTo(int physX, int physY) { }
        public void Click(int physX, int physY) { }
        public void TypeText(string text) { }
        public void PressKey(string keys) { }
        public void Scroll(string direction, int amount) { }
    }

    [Fact]
    public void DescribeTool_RealReadClipboardTool_IsFlaggedAndLabelled()
    {
        var tool = new ReadClipboardTool(new PerceptionReads());

        Row? row = EgressDisclosure.DescribeTool(tool.Descriptor);

        Assert.NotNull(row);
        Assert.Equal("read_clipboard", row!.ToolName);
        Assert.Equal("Clipboard", row.Feature);
    }

    [Fact]
    public void DescribeTool_RealGrabSelectionTool_IsFlaggedAndLabelled()
    {
        var tool = new GrabSelectionTool(new RecordingInjector());

        Row? row = EgressDisclosure.DescribeTool(tool.Descriptor);

        Assert.NotNull(row);
        Assert.Equal("grab_selection", row!.ToolName);
    }

    [Fact]
    public void DescribeTool_RealPhoneSendTool_DestinationExcludesAnthropic()
    {
        var tool = new PhoneSendTool((kind, value) => true, new PerceptionReads());

        Row? row = EgressDisclosure.DescribeTool(tool.Descriptor);

        Assert.NotNull(row);
        Assert.Equal("send_to_phone", row!.ToolName);
        Assert.DoesNotContain("Anthropic", row.Destination);
    }
}
