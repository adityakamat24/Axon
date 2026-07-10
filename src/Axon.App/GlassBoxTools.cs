using System.Text.Json;
using Axon.Core;
using Axon.Safety;
using Axon.Skills;

namespace Axon;

/// <summary>
/// The "Glass Box" tools — benign read-only surfaces that render Axon's own transparency onto the canvas:
/// what it has DONE (the hash-chained audit log, verified), what it has SPENT, and what it CAN do (the skill
/// library). Each gathers locally-persisted data, builds an ax-* board in C# via <see cref="GlassBoards"/>,
/// and renders it through the same <c>Action&lt;ViewPayload?&gt;</c> bridge as show_view. No money/FS/net of
/// their own (ReadOnlyPerception, no §12 gate) — they only DISPLAY data the user already owns.
/// </summary>
public sealed class ShowActivityTool : ITool
{
    public const string ToolName = "show_activity";
    private readonly SqliteAuditLog _audit;
    private readonly Action<ViewPayload?> _render;

    public ShowActivityTool(SqliteAuditLog audit, Action<ViewPayload?> render)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(render);
        _audit = audit;
        _render = render;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show the user EVERYTHING Axon has done recently, on screen — a verified timeline read from the " +
                "tamper-evident audit log on this machine. Use for \"what have you done\", \"show your activity\", " +
                "\"what did you do today/this week\". Optional 'days' (default 3).",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{"days":{"type":"integer","description":"How many days back to show (default 3)."}}}
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        int days = ReadInt(input, "days") is { } d and >= 1 and <= 30 ? d : 3;
        IReadOnlyList<AuditRecord> rows = await _audit.ListAsync(limit: 500, ct: ct).ConfigureAwait(false);
        bool verified = await _audit.VerifyChainAsync(ct).ConfigureAwait(false);
        _render(new ViewPayload($"What Axon's done · last {days} day(s)",
            GlassBoards.Build_Activity(rows, verified, days)));
        return ToolResult.Ok(toolUseId,
            $"Put a verified activity timeline on screen ({rows.Count} recent action(s); chain {(verified ? "verified intact" : "FAILED verification")}). " +
            "Tell the user it's on screen and cryptographically verified — nothing is hidden.");
    }

    private static int? ReadInt(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;
}

/// <summary>The <c>show_spending</c> tool — today's tracked spend vs the daily cap + build subscription usage.</summary>
public sealed class ShowSpendingTool : ITool
{
    public const string ToolName = "show_spending";
    // Concrete SpendLimiter (not ISpendLimiter): the per-feature/per-model ledger reads
    // (QueryLedgerAsync) are W4 additions on the concrete type only.
    private readonly SpendLimiter _spend;
    private readonly SqliteAuditLog _audit;
    private readonly Action<ViewPayload?> _render;

    public ShowSpendingTool(SpendLimiter spend, SqliteAuditLog audit, Action<ViewPayload?> render)
    {
        ArgumentNullException.ThrowIfNull(spend);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(render);
        _spend = spend;
        _audit = audit;
        _render = render;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show what Axon is costing the user, on screen — today's tracked spend vs the daily cap, plus " +
                "background-build usage. Use for \"what are you costing me\", \"how much have you spent\", " +
                "\"show my spending\".",
            InputSchema: JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        decimal today = await _spend.SpentTodayAsync(ct).ConfigureAwait(false);
        IReadOnlyList<AuditRecord> rows = await _audit.ListAsync(limit: 500, ct: ct).ConfigureAwait(false);
        DateTime todayUtc = DateTime.UtcNow.Date;
        var ledgerToday = await _spend.QueryLedgerAsync(todayUtc, ct: ct).ConfigureAwait(false);
        var ledger7Day = await _spend.QueryLedgerAsync(todayUtc.AddDays(-6), ct: ct).ConfigureAwait(false);
        _render(new ViewPayload("What Axon costs you",
            GlassBoards.Build_Spending(today, _spend.DailyCapUsd, rows, ledgerToday, ledger7Day)));
        return ToolResult.Ok(toolUseId,
            $"Put the spend board on screen — ${today:0.00} tracked today against the ${_spend.DailyCapUsd:0.00} cap. " +
            "Summarize it in one short line.");
    }
}

/// <summary>The <c>show_skills</c> tool — the live skill library (what Axon has taught itself).</summary>
public sealed class ShowSkillsTool : ITool
{
    public const string ToolName = "show_skills";
    private readonly SqliteSkillRegistry _skills;
    private readonly Action<ViewPayload?> _render;

    public ShowSkillsTool(SqliteSkillRegistry skills, Action<ViewPayload?> render)
    {
        ArgumentNullException.ThrowIfNull(skills);
        ArgumentNullException.ThrowIfNull(render);
        _skills = skills;
        _render = render;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show the user the skills Axon has taught itself, on screen — each with its exact permissions. " +
                "Use for \"what can you do now\", \"what skills do you have\", \"what have you taught yourself\".",
            InputSchema: JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        IReadOnlyList<SkillRecord> skills = await _skills.GetAllAsync(ct).ConfigureAwait(false);
        _render(new ViewPayload("Skills Axon has learned", GlassBoards.Build_Skills(skills)));
        return ToolResult.Ok(toolUseId, skills.Count == 0
            ? "Put the skills board on screen — no custom skills yet. Offer to learn one."
            : $"Put the skills board on screen — {skills.Count} custom skill(s), each with its permissions. Summarize briefly.");
    }
}
