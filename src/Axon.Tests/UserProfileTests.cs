using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>Tests the Phase 1 "know you" profile line builder (the per-turn "[About the user: …]" injection).</summary>
public sealed class UserProfileTests
{
    [Fact]
    public void BuildContextLine_BothEmpty_ReturnsNull()
    {
        Assert.Null(UserProfile.BuildContextLine("", ""));
        Assert.Null(UserProfile.BuildContextLine(null, null));
        Assert.Null(UserProfile.BuildContextLine("   ", "\t "));
    }

    [Fact]
    public void BuildContextLine_CityOnly_TellsModelToUseItForWeather()
    {
        string? line = UserProfile.BuildContextLine("", "Mumbai");
        Assert.NotNull(line);
        Assert.Contains("Mumbai", line);
        Assert.Contains("weather", line);            // instructs auto-use for weather/local
        Assert.DoesNotContain("call them", line);    // no name → no name clause
    }

    [Fact]
    public void BuildContextLine_NameOnly()
    {
        string? line = UserProfile.BuildContextLine("Aditya", "");
        Assert.NotNull(line);
        Assert.Contains("call them Aditya", line);
        Assert.DoesNotContain("weather", line);
    }

    [Fact]
    public void BuildContextLine_Both_AreCombined()
    {
        string? line = UserProfile.BuildContextLine("Aditya", "Mumbai");
        Assert.NotNull(line);
        Assert.StartsWith("[About the user:", line);
        Assert.Contains("Aditya", line);
        Assert.Contains("Mumbai", line);
    }

    [Fact]
    public void BuildContextLine_TrimsWhitespace()
    {
        string? line = UserProfile.BuildContextLine("  Aditya  ", "  Mumbai  ");
        Assert.Contains("call them Aditya;", line);   // trimmed, no surrounding spaces
        Assert.DoesNotContain("  Aditya", line);
        Assert.DoesNotContain("Mumbai  ", line);
    }
}
