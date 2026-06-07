using Axon.Core;
using Axon.Execution;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="CommandRiskAnalyzer"/> — the conservative, fail-loud risk reader for run_powershell. It is a
/// UX aid, NOT a security gate, so the invariants tested are: a tiny advisory set is Refused; EVERYTHING else is
/// Confirm (there is NO auto-run/Safe tier — so even <c>Get-Process</c> confirms); dynamic/encoded/.NET constructs
/// set Unanalyzable and lead the summary with the "⚠ can't analyze" warning; effects are a conservative superset
/// phrased "may"; and a benign script still confirms with a "review it" summary (never asserts safety).
/// </summary>
public sealed class CommandRiskAnalyzerTests
{
    [Theory]
    [InlineData("Format-Volume -DriveLetter D")]
    [InlineData("Set-ExecutionPolicy Bypass -Scope Process")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring $true")]
    [InlineData("net user hacker P@ss /add")]
    [InlineData("New-LocalUser evil")]
    [InlineData("diskpart /s script.txt")]
    [InlineData("Clear-Disk -Number 1")]
    [InlineData("bcdedit /set safeboot minimal")]
    public void Refuses_AccidentalCatastrophes(string script)
    {
        var a = CommandRiskAnalyzer.Assess(script);
        Assert.Equal(CodeRiskLevel.Refuse, a.Level);
    }

    [Fact]
    public void Refuses_WritesToAxonOwnDirectory()
    {
        var a = CommandRiskAnalyzer.Assess(@"Remove-Item ""$env:AppData\Axon\axon.db""");
        Assert.Equal(CodeRiskLevel.Refuse, a.Level);
    }

    [Theory]
    [InlineData("Get-Process")]                 // there is NO Safe tier — even a pure read confirms
    [InlineData("Get-Date")]
    [InlineData("Write-Output 'hello'")]
    [InlineData("Remove-Item C:\\temp\\x.txt")]
    [InlineData("Start-Process notepad.exe")]
    [InlineData("Invoke-WebRequest https://example.com -OutFile x")]
    [InlineData("Set-ItemProperty HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Run -Name X -Value Y")]
    public void Confirms_EverythingElse(string script)
    {
        var a = CommandRiskAnalyzer.Assess(script);
        Assert.Equal(CodeRiskLevel.Confirm, a.Level);
    }

    [Fact]
    public void BenignScript_Confirms_WithReviewSummary_NeverAssertsSafe()
    {
        var a = CommandRiskAnalyzer.Assess("Get-Date");
        Assert.Equal(CodeRiskLevel.Confirm, a.Level);
        Assert.False(a.Unanalyzable);
        Assert.Empty(a.Effects);
        // tells the user to READ it, and never claims the script is safe
        Assert.Contains("read the script", a.Summary, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("safe", a.Summary, System.StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("iex $payload")]
    [InlineData("Invoke-Expression $cmd")]
    [InlineData("Add-Type -TypeDefinition $src")]
    [InlineData("powershell -EncodedCommand ZQBjAGgAbwA=")]
    [InlineData("[System.IO.File]::Delete('x')")]
    [InlineData("& ('Rem'+'ove-Item') x")]
    [InlineData("[ScriptBlock]::Create($s).Invoke()")]
    public void FlagsUnanalyzable_AndWarnsLoudly(string script)
    {
        var a = CommandRiskAnalyzer.Assess(script);
        Assert.True(a.Unanalyzable, $"expected Unanalyzable for: {script}");
        Assert.StartsWith("⚠", a.Summary);
    }

    [Fact]
    public void DetectsDeleteEffect()
    {
        var a = CommandRiskAnalyzer.Assess("Remove-Item C:\\temp\\old -Recurse");
        Assert.Contains(a.Effects, e => e.Contains("delete", System.StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("This script may", a.Summary);
    }

    [Fact]
    public void DetectsNetworkEffect()
    {
        var a = CommandRiskAnalyzer.Assess("Invoke-RestMethod https://api.example.com/data");
        Assert.Contains(a.Effects, e => e.Contains("network", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectsRegistryAndPersistence()
    {
        var a = CommandRiskAnalyzer.Assess("New-ItemProperty 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Run' -Name x -Value y");
        Assert.Contains(a.Effects, e => e.Contains("registry", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectsLaunchEffect()
    {
        var a = CommandRiskAnalyzer.Assess("Start-Process calc.exe");
        Assert.Contains(a.Effects, e => e.Contains("launch", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NullOrEmpty_IsHandled()
    {
        Assert.Equal(CodeRiskLevel.Confirm, CommandRiskAnalyzer.Assess("").Level);
        Assert.Equal(CodeRiskLevel.Confirm, CommandRiskAnalyzer.Assess(null!).Level);
    }
}
