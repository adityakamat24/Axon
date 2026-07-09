using Axon;
using Axon.Core;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="App.BuildDisabledNotes"/> — the pure builder behind the private instance method
/// <c>App.DisabledNotes()</c> (extracted so the honest "what's off" list is unit-testable without constructing
/// the whole WPF <see cref="App"/>). Workstream C3a adds computer-use, proactive (when off), and delegated
/// builds to the pre-existing web/skills/PowerShell/wake-word/safe-mode notes.
/// </summary>
public sealed class DisabledNotesTests
{
    private static AppSettings AllEnabled() => new()
    {
        EnableWeb = true,
        EnableSkills = true,
        EnableCodeExecution = true,
        EnableWakeWord = true,
        EnableComputerUse = true,
        EnableProactive = true,
        EnableDelegatedBuilds = true,
    };

    [Fact]
    public void EverythingEnabled_AndSafetyReady_NoNotes()
    {
        var notes = App.BuildDisabledNotes(AllEnabled(), safetyReady: true);
        Assert.Empty(notes);
    }

    [Fact]
    public void ComputerUseOff_NotesIt()
    {
        var s = AllEnabled();
        s.EnableComputerUse = false;
        var notes = App.BuildDisabledNotes(s, safetyReady: true);
        Assert.Contains(notes, n => n.Contains("computer-use", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProactiveOff_NotesIt()
    {
        var s = AllEnabled();
        s.EnableProactive = false;
        var notes = App.BuildDisabledNotes(s, safetyReady: true);
        Assert.Contains(notes, n => n.Contains("proactive", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProactiveOn_DoesNotNoteIt()
    {
        var notes = App.BuildDisabledNotes(AllEnabled(), safetyReady: true);
        Assert.DoesNotContain(notes, n => n.Contains("proactive", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DelegatedBuildsOff_NotesIt()
    {
        var s = AllEnabled();
        s.EnableDelegatedBuilds = false;
        var notes = App.BuildDisabledNotes(s, safetyReady: true);
        Assert.Contains(notes, n => n.Contains("delegated builds", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SafetyNotReady_NotesSafeMode()
    {
        var notes = App.BuildDisabledNotes(AllEnabled(), safetyReady: false);
        Assert.Contains(notes, n => n.Contains("SAFE MODE"));
    }

    [Fact]
    public void PreExistingNotes_StillPresent()
    {
        var s = AllEnabled();
        s.EnableWeb = false;
        s.EnableSkills = false;
        s.EnableCodeExecution = false;
        s.EnableWakeWord = false;
        var notes = App.BuildDisabledNotes(s, safetyReady: true);

        Assert.Contains(notes, n => n.Contains("web search"));
        Assert.Contains(notes, n => n.Contains("self-taught skills"));
        Assert.Contains(notes, n => n.Contains("PowerShell"));
        Assert.Contains(notes, n => n.Contains("wake word"));
    }

    [Fact]
    public void NeverMentionsVisionActuation_ParkedByDesignNotAToggle()
    {
        var notes = App.BuildDisabledNotes(AllEnabled(), safetyReady: true);
        Assert.DoesNotContain(notes, n => n.Contains("vision", StringComparison.OrdinalIgnoreCase));
    }
}
