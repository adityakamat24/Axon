using Axon.Reasoning;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ReasoningOrchestrator.LooksLikeUnfulfilledPromise"/> — the "finish the job" guard that
/// stops the loop from accepting a narrate-intent-and-quit reply ("let me build you a board:") as the final
/// answer. A promise triggers a nudge to actually act; a real answer or a deliberate hand-back does not.
/// </summary>
public sealed class FinishTheJobTests
{
    [Theory]
    // Unfulfilled promises — the exact failure class from the onboarding log.
    [InlineData("Now I have everything. The PDF was attached — let me build you a comprehensive board:", true)]
    [InlineData("Sure, I'll now pull that up for you.", true)]
    [InlineData("Give me a second while I gather your files.", true)]
    [InlineData("Here are your three tasks:", true)]                 // trailing colon, content never came
    [InlineData("Let me grab the document and summarize it.", true)]
    [InlineData("One moment.", true)]
    // Real answers / deliberate hand-backs — NOT promises.
    [InlineData("Your daily briefing is on screen — weather, tasks, and news.", false)]
    [InlineData("I found 10 unread emails; the three work-related ones are highlighted.", false)]
    [InlineData("I couldn't find that file. Let me know if you want me to search a different folder.", false)]
    [InlineData("Would you like me to draft a reply?", false)]
    [InlineData("Done.", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void DetectsUnfulfilledPromises_ButNotRealAnswersOrHandBacks(string reply, bool expected)
        => Assert.Equal(expected, ReasoningOrchestrator.LooksLikeUnfulfilledPromise(reply));
}
