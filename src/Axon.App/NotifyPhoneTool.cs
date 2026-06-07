using System.Text.Json;
using Axon.Core;

namespace Axon;

/// <summary>
/// <c>notify_phone</c> — lets the model push a notification to the user's paired phone ON DEMAND
/// ("ping my phone", "send that to my phone", "remind me on my phone"). Distinct from the PROACTIVE pushes
/// (reminders/build/scheduled), which fire automatically. Benign: it only sends to the user's OWN paired,
/// notification-enabled device. Reports honestly when no phone is set up.
/// </summary>
public sealed class NotifyPhoneTool : ITool
{
    public const string ToolName = "notify_phone";
    private readonly Func<string, string, Task<int>> _send; // (title, body) → count delivered

    public NotifyPhoneTool(Func<string, string, Task<int>> send)
    {
        ArgumentNullException.ThrowIfNull(send);
        _send = send;
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Send a push notification to the user's paired phone right now. Use when they say \"ping my " +
                "phone\", \"send that to my phone\", \"notify me on my phone\". 'message' is the notification " +
                "text; optional 'title' (default \"Axon\"). Requires a phone paired with notifications enabled.",
            InputSchema: JsonDocument.Parse("""
                {"type":"object","properties":{
                  "message":{"type":"string","description":"The notification body to send to the phone."},
                  "title":{"type":"string","description":"Optional short title (default \"Axon\")."}
                },"required":["message"]}
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? message = ReadString(input, "message");
        if (string.IsNullOrWhiteSpace(message))
            return ToolResult.Error(toolUseId, "notify_phone needs 'message'.");
        string title = ReadString(input, "title") is { Length: > 0 } t ? t : "Axon";

        int n = await _send(title, message).ConfigureAwait(false);
        return ToolResult.Ok(toolUseId, n > 0
            ? $"Pushed it to the user's phone ({n} device(s))."
            : "No phone is set up for notifications yet. Tell the user to pair a phone and tap the bell to " +
              "enable notifications (it needs the HTTPS/Tailscale setup).");
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
