using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>One choice rendered on the island's options card: a short spoken/clickable label + optional detail line.</summary>
public sealed record OptionItem(string Label, string? Detail);

/// <summary>A pending set of choices: the question + the options to show. Null (in the companion event) clears the card.</summary>
public sealed record OptionsPayload(string Prompt, IReadOnlyList<OptionItem> Options);

/// <summary>
/// The <c>present_options</c> tool — the model's disambiguation primitive (the owner's "show me things to pick from").
/// When more than one reasonable candidate exists (several matching songs/files/search results) or the model needs the
/// user to decide between specific alternatives, it calls this with a question + 2–6 options. They render on the
/// Dynamic Island as a numbered, clickable card and the user picks one by VOICE ("the second one") or by TAPPING.
///
/// <para>It is a pure UI bridge: no money, no filesystem, no network (<see cref="CapabilityScope.ReadOnly"/>, tier
/// <see cref="ToolTier.ReadOnlyPerception"/>) — so it registers without the §12 gate. It signals the UI through an
/// injected callback (the same pattern as the vision tools' show-target callback) rather than touching WPF itself.
/// The returned text re-states the numbered options so that, on the NEXT turn, the model can map a spoken answer
/// ("the third one") back to the right choice from the conversation history.</para>
/// </summary>
public sealed class PresentOptionsTool : ITool
{
    public const string ToolName = "present_options";
    private const int MaxOptions = 6;

    private readonly Action<OptionsPayload> _show;

    public PresentOptionsTool(Action<OptionsPayload> show)
    {
        ArgumentNullException.ThrowIfNull(show);
        _show = show;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Show the user a short list of choices to pick from when there are MULTIPLE reasonable candidates or " +
                "you need them to decide between specific alternatives — e.g. several matching songs, files, or " +
                "search results, or a 'did you mean A or B?' branch. The choices appear on screen and the user picks " +
                "one by voice (\"the second one\") or by tapping. Pass 'prompt' = the short question, and 'options' = " +
                "2 to 6 items, each with a 'label' (and optional 'detail'). After calling this, STOP and WAIT for " +
                "their choice — do NOT act further or call other tools this turn. Use this instead of guessing when " +
                "more than one option is reasonable; do NOT use it for a plain yes/no on a single action (that's a " +
                "normal question or a confirmation).",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "prompt": { "type": "string", "description": "The short question shown + spoken (e.g. 'Which one?')." },
                    "options": {
                      "type": "array",
                      "minItems": 2,
                      "maxItems": 6,
                      "items": {
                        "type": "object",
                        "properties": {
                          "label": { "type": "string", "description": "The choice text (kept short — it's shown and read aloud)." },
                          "detail": { "type": "string", "description": "Optional one-line detail (artist, path, length…)." }
                        },
                        "required": ["label"]
                      }
                    }
                  },
                  "required": ["prompt", "options"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string prompt = ReadString(input, "prompt") ?? "Which one?";

        var options = new List<OptionItem>();
        if (input.ValueKind == JsonValueKind.Object &&
            input.TryGetProperty("options", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (options.Count >= MaxOptions) break;
                string? label = ReadString(el, "label");
                if (string.IsNullOrWhiteSpace(label)) continue;
                options.Add(new OptionItem(label!.Trim(), ReadString(el, "detail")?.Trim()));
            }
        }

        if (options.Count < 2)
            return Task.FromResult(ToolResult.Error(toolUseId,
                "present_options needs at least 2 options — give the user a real choice, or just ask/act directly."));

        _show(new OptionsPayload(prompt.Trim(), options));

        // Re-state the choices so the model (this turn AND next turn, from history) can map a spoken pick to one.
        var sb = new StringBuilder();
        sb.Append("Showing the user these options (they will pick one by voice or by tapping — wait for their choice, don't act yet): ");
        for (int i = 0; i < options.Count; i++)
        {
            if (i > 0) sb.Append("; ");
            sb.Append(i + 1).Append(") ").Append(options[i].Label);
            if (!string.IsNullOrWhiteSpace(options[i].Detail))
                sb.Append(" — ").Append(options[i].Detail);
        }
        return Task.FromResult(ToolResult.Ok(toolUseId, sb.ToString()));
    }

    private static string? ReadString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
