using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="BoardProtocol.Classify"/>: the pure static helper that classifies
/// web-message strings so both CanvasWindow and WidgetWindow use identical routing logic.
///
/// <para>Security invariant tested: a JSON object with "type" but no "route" is ALWAYS a
/// protocol frame and is NEVER exposed as a user-input Ask — even if the type is unrecognised.
/// This blocks the {type:"ready"} boot frame from becoming a fake user turn (§12 guard).</para>
/// </summary>
public sealed class BoardProtocolTests
{
    // ── Protocol frames ───────────────────────────────────────────────────────────

    [Fact]
    public void ReadyFrame_IsProtocol_TypeReady()
    {
        var kind = BoardProtocol.Classify("{\"type\":\"ready\"}", out string? t);
        Assert.Equal(BoardProtocol.Kind.Protocol, kind);
        Assert.Equal("ready", t);
    }

    [Fact]
    public void DataFrame_IsProtocol()
    {
        // {type:"data",...} has no "route" → protocol.
        var kind = BoardProtocol.Classify("{\"type\":\"data\",\"bind\":\"x\",\"data\":{}}", out string? t);
        Assert.Equal(BoardProtocol.Kind.Protocol, kind);
        Assert.Equal("data", t);
    }

    [Fact]
    public void UnknownTypedFrame_IsProtocol_NeverAsk()
    {
        // Any JSON object with "type" but no "route" → protocol (never becomes user input).
        var kind = BoardProtocol.Classify("{\"type\":\"heartbeat\"}", out string? t);
        Assert.Equal(BoardProtocol.Kind.Protocol, kind);
        Assert.Equal("heartbeat", t);
    }

    // ── Action frames ─────────────────────────────────────────────────────────────

    [Fact]
    public void ActionMessage_IsAction_HasRoute()
    {
        // BoardActionRouter-style messages have BOTH "type" and "route".
        var kind = BoardProtocol.Classify(
            "{\"type\":\"action\",\"route\":\"message\",\"text\":\"hello\"}",
            out string? t);
        Assert.Equal(BoardProtocol.Kind.Action, kind);
        Assert.Null(t); // protocolType not set for actions
    }

    [Fact]
    public void ActionMessage_ToolRoute_IsAction()
    {
        var kind = BoardProtocol.Classify(
            "{\"type\":\"action\",\"route\":\"tool\",\"source\":\"prices\"}",
            out _);
        Assert.Equal(BoardProtocol.Kind.Action, kind);
    }

    // ── Plain-text asks ───────────────────────────────────────────────────────────

    [Fact]
    public void PlainText_IsAsk()
    {
        var kind = BoardProtocol.Classify("Tell me more", out string? t);
        Assert.Equal(BoardProtocol.Kind.Ask, kind);
        Assert.Null(t);
    }

    [Fact]
    public void ChipTap_Text_IsAsk()
    {
        var kind = BoardProtocol.Classify("What's the S&P 500 doing today?", out _);
        Assert.Equal(BoardProtocol.Kind.Ask, kind);
    }

    [Fact]
    public void InvalidJson_IsAsk()
    {
        var kind = BoardProtocol.Classify("{not json}", out _);
        Assert.Equal(BoardProtocol.Kind.Ask, kind);
    }

    [Fact]
    public void JsonArray_IsAsk()
    {
        // Not an object.
        var kind = BoardProtocol.Classify("[1,2,3]", out _);
        Assert.Equal(BoardProtocol.Kind.Ask, kind);
    }

    [Fact]
    public void JsonObject_WithoutType_IsAsk()
    {
        // JSON object but no "type" property → falls through to ask.
        var kind = BoardProtocol.Classify("{\"foo\":\"bar\"}", out _);
        Assert.Equal(BoardProtocol.Kind.Ask, kind);
    }

    // ── Case / whitespace robustness ──────────────────────────────────────────────

    [Fact]
    public void ProtocolType_IsLowerCased_InOutput()
    {
        // type value is lowercased on output for consistent comparison in callers.
        var kind = BoardProtocol.Classify("{\"type\":\"Ready\"}", out string? t);
        Assert.Equal(BoardProtocol.Kind.Protocol, kind);
        Assert.Equal("ready", t); // lower-cased
    }
}
