using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="AssemblyAIService.BuildStreamingUri"/> — the v3 streaming connect URL builder. Proves the
/// base params are present and that <c>keyterms_prompt</c> (the domain-word boost that fixes "Axon" being heard
/// as "Hudson") is appended as a URL-encoded JSON array when terms are given, and omitted (byte-stable URL)
/// otherwise. Pure — no socket, no network.
/// </summary>
public sealed class AssemblyAiStreamingUriTests
{
    [Fact]
    public void NoKeyterms_OmitsParam()
    {
        var uri = AssemblyAIService.BuildStreamingUri(System.Array.Empty<string>());
        Assert.DoesNotContain("keyterms_prompt", uri.ToString());
        Assert.Contains("speech_model=u3-rt-pro", uri.ToString());
        Assert.Contains("encoding=pcm_s16le", uri.ToString());
    }

    [Fact]
    public void WhitespaceOnly_OmitsParam()
    {
        var uri = AssemblyAIService.BuildStreamingUri(new[] { "  ", "" });
        Assert.DoesNotContain("keyterms_prompt", uri.ToString());
    }

    [Fact]
    public void Keyterms_AppendedAsJsonArray()
    {
        var uri = AssemblyAIService.BuildStreamingUri(new[] { "Axon" });
        Assert.Contains("keyterms_prompt=", uri.ToString());
        // The value is the JSON array ["Axon"] (Uri may keep it %-encoded on the wire; decoded it's the array).
        Assert.Contains("[\"Axon\"]", System.Uri.UnescapeDataString(uri.ToString()));
    }

    [Fact]
    public void Keyterms_MultipleTerms_AllEncoded()
    {
        var uri = AssemblyAIService.BuildStreamingUri(new[] { "Axon", "Aditya" });
        string s = uri.ToString();
        Assert.Contains("keyterms_prompt=", s);
        Assert.Contains("Axon", System.Uri.UnescapeDataString(s));
        Assert.Contains("Aditya", System.Uri.UnescapeDataString(s));
    }
}
