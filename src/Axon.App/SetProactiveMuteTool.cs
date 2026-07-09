using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// The <c>set_proactive_mute</c> tool (workstream C3a "alive by default, politely" — never Copilot-pushy):
/// mutes ONE category of unsolicited proactive surface (e.g. "briefing") for N days — the "mute this type for
/// a week" lever the daily briefing mentions in its spoken line the first time it ever fires. Persists a
/// per-category muted-until timestamp (<see cref="AppSettings.ProactiveMutedCategoriesJson"/>, via
/// <see cref="ProactiveService.MuteCategory"/>), which <see cref="ProactiveService"/> consults before every
/// <see cref="ProactivePolicy.Decide"/> call. The user asking IS the authorization — no confirm.
/// </summary>
/// <remarks>
/// NOT YET REGISTERED in the live tool catalog: App.xaml.cs's tool-registration block (where
/// <c>SetBriefingScheduleTool</c> is registered, alongside the other <c>Show*Tool</c>/<c>Set*Tool</c> entries)
/// is outside this workstream's owned file regions. Wire it in with:
/// <c>registry.Register(new SetProactiveMuteTool(_settings));</c> near the existing
/// <c>registry.Register(new SetBriefingScheduleTool(_settings));</c> line.
/// </remarks>
public sealed class SetProactiveMuteTool : ITool
{
    public const string ToolName = "set_proactive_mute";
    private readonly AppSettings _settings;
    private readonly Func<DateTime> _nowUtc;

    public SetProactiveMuteTool(AppSettings settings, Func<DateTime>? nowUtc = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _nowUtc = nowUtc ?? (() => DateTime.UtcNow);

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Mute ONE category of Axon's unsolicited proactive nudges (e.g. the morning briefing) for a " +
                "number of days — use for \"mute briefings for a week\", \"stop bugging me about that for a " +
                "few days\", \"quiet the briefing until next month\". Args: 'kind' = the category name (e.g. " +
                "\"briefing\"), 'days' = how many days to mute it (default 7, minimum 1). $0.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "kind": { "type": "string", "description": "The proactive category to mute, e.g. \"briefing\"." },
                    "days": { "type": "integer", "description": "How many days to mute it for (default 7)." }
                  },
                  "required": ["kind"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            // MutatesState: persists AppSettings (the muted-category map) — bars it from being an unattended
            // board source (BoardHost.IsToolReadOnly), matching SetBriefingScheduleTool's own settings-writer tier.
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string kind = (ReadString(input, "kind") ?? "").Trim();
        if (kind.Length == 0)
            return Task.FromResult(ToolResult.Error(toolUseId, "Give a category to mute, e.g. \"briefing\"."));

        int days = ReadInt(input, "days") ?? 7;
        if (days < 1) days = 1;

        _settings.ProactiveMutedCategoriesJson =
            ProactiveService.MuteCategory(_settings.ProactiveMutedCategoriesJson, kind, days, _nowUtc());
        Save();

        return Task.FromResult(ToolResult.Ok(toolUseId,
            $"Done — muted \"{kind}\" for {days} day{(days == 1 ? "" : "s")}."));
    }

    private void Save()
    {
        try { _settings.Save(); }
        catch (Exception ex) { Logger.Log($"[Proactive] mute save failed: {ex.Message}"); }
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Reads an integer arg, tolerating both a JSON number and a numeric string (the model sends either).</summary>
    private static int? ReadInt(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int m)) return m;
        return null;
    }
}
