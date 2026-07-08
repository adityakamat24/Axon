using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// Seeds the first-party STARTER workflow routines so the create_workflow catalog doesn't start as a blank
/// page — a user must otherwise invent every routine from scratch before the feature reads as useful at all.
/// Ships exactly two starters, each built ONLY from always-available, keyless tools:
/// <list type="bullet">
///   <item><b>quick_status</b> — shows the daily briefing board (weather + reminders + top news) and gives a
///   short spoken summary.</item>
///   <item><b>wind_down</b> — an evening wrap-up: tomorrow's calendar if one is connected (degrading gracefully
///   when it isn't), a check/set of the morning briefing time, and a calm sign-off.</item>
/// </list>
///
/// <para>Each starter is registered through <see cref="SkillManager.SeedStarterWorkflowAsync"/> — the SAME
/// <c>Kind="workflow"</c>, keyed-pin, read-only-scope, live-<see cref="WorkflowSkillTool"/> path a user-created
/// routine takes, EXCEPT the interactive approval gate is bypassed (this is owner-reviewed shipped content, not
/// a request made in the moment). Once seeded, a starter is completely ordinary: the user can edit or delete it
/// like anything else they made themselves.</para>
///
/// <para><b>Idempotency is the CALLER's job.</b> This class seeds unconditionally when asked; the caller (the
/// App composition root) must gate the call behind a persisted one-time marker (see
/// <see cref="AppSettings.StarterWorkflowsSeeded"/>) so a starter the user later deletes is never resurrected,
/// and the attempt is made at most once ever. <see cref="SeedAllAsync"/> itself is still safe to call more than
/// once — each starter independently no-ops (via the manager's exact-name dedupe) if it already exists.</para>
/// </summary>
public static class StarterWorkflowSeeder
{
    /// <summary>One starter routine's fixed content — kept as data so tests can enumerate/assert on it directly.</summary>
    public sealed record Starter(string Name, string Description, string Instruction);

    /// <summary>
    /// The exact starter set, in DETERMINISTIC order (name order matters for stable tool-registration order
    /// across sessions — see <see cref="Starters"/> callers). Both routines reference ONLY tools that are
    /// registered unconditionally and cost nothing to call: <c>show_briefing</c> and <c>set_briefing_schedule</c>.
    /// A calendar is used opportunistically by the routine TEXT (matching <c>show_briefing</c>'s own graceful
    /// degrade when no calendar MCP is connected) rather than naming a specific calendar tool, since one may or
    /// may not be connected.
    /// </summary>
    public static readonly IReadOnlyList<Starter> Starters = new[]
    {
        new Starter(
            Name: "quick_status",
            Description:
                "Say \"quick status\" (or \"give me my status\"/\"what's up\") for your weather, today's " +
                "reminders, and the top news headlines in one glance.",
            Instruction:
                "Show the daily briefing board (show_briefing), then briefly summarize aloud what stands out: " +
                "the weather, today's reminders, and the top news headlines."),
        new Starter(
            Name: "wind_down",
            Description:
                "Say \"wind down\" (or \"end my day\"/\"good night\") for an evening wrap-up: tomorrow's " +
                "calendar if one is connected, your morning briefing time, and a calm sign-off.",
            Instruction:
                "1. If a calendar is connected, look up tomorrow's events and mention anything notable; if no " +
                "calendar is connected, skip this step gracefully without pushing the user to connect one unless " +
                "they bring it up themselves.\n" +
                "2. Confirm the user's current morning briefing time, or set a new one if they want to change it " +
                "(set_briefing_schedule).\n" +
                "3. Finish with a short, calm sign-off wishing them a good night."),
    };

    /// <summary>
    /// Seeds every entry in <see cref="Starters"/> via <paramref name="manager"/>, in order. Never throws for an
    /// individual routine's own reject/fail outcome (name collision, already exists) — those are expected,
    /// benign no-ops on every run after the first; only an unexpected exception from the manager/registry
    /// propagates. Returns the number of starters that were ACTUALLY persisted this call (0 on a re-run against
    /// an already-seeded registry).
    /// </summary>
    public static async Task<int> SeedAllAsync(SkillManager manager, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manager);

        int persisted = 0;
        foreach (Starter starter in Starters)
        {
            SkillOutcome outcome = await manager.SeedStarterWorkflowAsync(
                starter.Name, starter.Description, starter.Instruction, ct).ConfigureAwait(false);
            if (outcome.Persisted)
                persisted++;
        }
        return persisted;
    }
}
