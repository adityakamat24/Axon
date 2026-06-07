using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="MiniMarkdown.Parse"/> — the inline-markdown flattener behind the island's spoken-reply
/// display: **bold**/*italic*/`code` become styled spans, and #/&gt;/bullet block markers are cleaned to prose.
/// </summary>
public sealed class MiniMarkdownTests
{
    private static string Plain(IEnumerable<MarkdownSpan> spans) => string.Concat(spans.Select(s => s.Text));

    [Fact]
    public void Bold_BecomesABoldSpan_WithMarkersRemoved()
    {
        var spans = MiniMarkdown.Parse("Volume is **20%** now");
        Assert.Equal("Volume is 20% now", Plain(spans));
        Assert.Contains(spans, s => s.Text == "20%" && s.Bold);
        Assert.DoesNotContain(spans, s => s.Text.Contains('*'));
    }

    [Fact]
    public void Italic_BecomesAnItalicSpan()
    {
        var spans = MiniMarkdown.Parse("that is *really* important");
        Assert.Contains(spans, s => s.Text == "really" && s.Italic && !s.Bold);
        Assert.Equal("that is really important", Plain(spans));
    }

    [Fact]
    public void InlineCode_BackticksStripped_TextKept()
    {
        var spans = MiniMarkdown.Parse("run `Get-Process` now");
        Assert.Equal("run Get-Process now", Plain(spans));
        Assert.DoesNotContain(spans, s => s.Text.Contains('`'));
    }

    [Fact]
    public void Underscores_AreLeftLiteral_NotItalic()
    {
        // file_name must NOT be mangled into italics.
        var spans = MiniMarkdown.Parse("open my_file_name.txt");
        Assert.Equal("open my_file_name.txt", Plain(spans));
        Assert.All(spans, s => Assert.False(s.Italic));
    }

    [Fact]
    public void HeadingAndBulletMarkers_AreCleaned()
    {
        var spans = MiniMarkdown.Parse("# Title\n- first\n- second");
        string text = Plain(spans);
        Assert.Contains("Title", text);
        Assert.DoesNotContain("#", text);
        Assert.Contains("• first", text);
        Assert.Contains("• second", text);
    }

    [Fact]
    public void PlainText_IsASingleUnstyledSpan()
    {
        var spans = MiniMarkdown.Parse("just a normal reply");
        Assert.Single(spans);
        Assert.False(spans[0].Bold);
        Assert.False(spans[0].Italic);
        Assert.Equal("just a normal reply", spans[0].Text);
    }

    [Fact]
    public void EmptyOrNull_ReturnsNoSpans()
    {
        Assert.Empty(MiniMarkdown.Parse(null));
        Assert.Empty(MiniMarkdown.Parse(""));
    }
}
