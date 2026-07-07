using Xunit;

namespace Axon.Tests;

/// <summary>
/// Pure-logic tests for the validation helpers backing the new SettingsWindow sections (A6): the remote-access
/// URL/JSON shape checks, and (by reusing the existing tool parser) the daily-briefing time field. These pin the
/// accept/reject boundary the Save handler relies on — a regression here would silently let garbage into
/// settings.json or block a legitimate value.
/// </summary>
public sealed class SettingsWindowValidationTests
{
    // ── LooksLikeUrl ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://axon.pages.dev")]
    [InlineData("http://example.com/path")]
    [InlineData("wss://relay.example.com")]
    [InlineData("ws://relay.example.com:8080")]
    public void LooksLikeUrl_AcceptsKnownSchemes(string url)
    {
        Assert.True(Axon.SettingsWindow.LooksLikeUrl(url));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("relay.example.com")]              // no scheme
    [InlineData("ftp://relay.example.com")]         // wrong scheme
    [InlineData("")]
    [InlineData("   ")]
    public void LooksLikeUrl_RejectsGarbage(string url)
    {
        Assert.False(Axon.SettingsWindow.LooksLikeUrl(url));
    }

    // ── IsValidJsonArray ──────────────────────────────────────────────────────

    [Fact]
    public void IsValidJsonArray_AcceptsTurnServerArray()
    {
        Assert.True(Axon.SettingsWindow.IsValidJsonArray(
            "[{\"urls\":\"turn:host:3478\",\"username\":\"u\",\"credential\":\"p\"}]"));
    }

    [Fact]
    public void IsValidJsonArray_AcceptsEmptyArray()
    {
        Assert.True(Axon.SettingsWindow.IsValidJsonArray("[]"));
    }

    [Theory]
    [InlineData("{\"not\":\"an array\"}")]  // valid JSON, but an object not an array
    [InlineData("not json at all")]
    [InlineData("[{unterminated")]
    public void IsValidJsonArray_RejectsGarbage(string json)
    {
        Assert.False(Axon.SettingsWindow.IsValidJsonArray(json));
    }

    // ── TryParseClock (the briefing-time parser SettingsWindow reuses from SetBriefingScheduleTool) ────

    [Theory]
    [InlineData("8")]
    [InlineData("7:30am")]
    [InlineData("08:00")]
    [InlineData("11:45pm")]
    public void TryParseClock_AcceptsValidTimes(string s)
    {
        Assert.True(Axon.SetBriefingScheduleTool.TryParseClock(s, out _));
    }

    [Theory]
    [InlineData("not a time")]
    [InlineData("25:00")]
    [InlineData("")]
    [InlineData("8:99")]
    public void TryParseClock_RejectsGarbage(string s)
    {
        Assert.False(Axon.SetBriefingScheduleTool.TryParseClock(s, out _));
    }
}
