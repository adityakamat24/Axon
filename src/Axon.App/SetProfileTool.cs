using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// The <c>set_user_profile</c> tool (Phase 1 "know you"): saves who the user is — their NAME (what to call
/// them) and/or their home CITY — into <see cref="AppSettings"/> so Axon uses it automatically on every future
/// turn (the profile is injected into the per-turn context by <c>App.ComposeTurnContext</c>). Persists across
/// sessions. The user telling you this ("call me Aditya", "I live in Mumbai") IS the authorization — no confirm.
/// </summary>
public sealed class SetProfileTool : ITool
{
    public const string ToolName = "set_user_profile";
    private readonly AppSettings _settings;

    public SetProfileTool(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Save who the user is so you use it automatically without asking again: their NAME (what to call " +
                "them) and/or their home CITY (used for weather, briefings, and local queries). Call this whenever " +
                "the user tells you their name or where they live — e.g. \"call me Aditya\", \"I'm Aditya\", " +
                "\"I live in Mumbai\", \"I'm in London\", \"set my city to Tokyo\". Pass 'name' and/or 'city' " +
                "(either or both). Persists across sessions. To CLEAR a field, pass an empty string for it.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "What to call the user (e.g. 'Aditya')." },
                    "city": { "type": "string", "description": "The user's home city (e.g. 'Mumbai')." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            // MutatesState: persists AppSettings. Read-only-tiered (no fs/net/money) so a direct user ask
            // still needs no confirm, but this flag bars it from being named as an unattended board source
            // (BoardHost.IsToolReadOnly) — a timer-driven spec must not silently rewrite the user's profile.
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? name = ReadString(input, "name");
        string? city = ReadString(input, "city");
        if (name is null && city is null)
            return Task.FromResult(ToolResult.Error(toolUseId, "set_user_profile needs 'name' and/or 'city'."));

        var changed = new List<string>(2);
        if (name is not null)
        {
            _settings.UserName = name.Trim();
            changed.Add(string.IsNullOrEmpty(_settings.UserName) ? "cleared your name" : $"you're {_settings.UserName}");
        }
        if (city is not null)
        {
            _settings.UserCity = city.Trim();
            changed.Add(string.IsNullOrEmpty(_settings.UserCity) ? "cleared your city" : $"you're in {_settings.UserCity}");
        }

        try { _settings.Save(); }
        catch (Exception ex) { Logger.Log($"[Profile] save failed: {ex.Message}"); }

        return Task.FromResult(ToolResult.Ok(toolUseId, "Got it — I'll remember " + string.Join(" and ", changed) + "."));
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
