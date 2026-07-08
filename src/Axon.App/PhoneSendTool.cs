using System.Text;
using System.Text.Json;
using Axon.Core;
using Axon.Perception;

namespace Axon;

/// <summary>
/// <c>send_to_phone</c> (F4) — sends a short text snippet or web link to the connected phone's receive
/// tray over the existing encrypted RTC/LAN session (a new frame kind on the SAME DataChannel boards and
/// voice already ride; see RtcSessionBridge/RemoteSessionService). Distinct from <c>notify_phone</c>
/// (a push NOTIFICATION that reaches a closed phone): this lands in the LIVE session's tray for the user
/// to tap-to-open/copy — the natural home for "grab this link on my phone".
///
/// <para>Voice: "send this to my phone" resolves 'this' to the CURRENT CLIPBOARD (no text/url arg) — the
/// FastPath entry for that phrasing calls this tool with empty args and the fallback below reads the
/// clipboard. An explicit 'url' is re-validated through <see cref="BoardActionRouter.SanitizeOpenUrl"/> —
/// the SAME http(s)-only gate the board 'open' route uses — before it ever reaches the phone.</para>
/// </summary>
public sealed class PhoneSendTool : ITool
{
    public const string ToolName = "send_to_phone";

    // (kind, value) → true if a connected phone accepted the item; false ⇒ no phone connected right now.
    private readonly Func<string, string, bool> _send;
    private readonly PerceptionReads _reads;

    public PhoneSendTool(Func<string, string, bool> send, PerceptionReads reads)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _reads = reads ?? throw new ArgumentNullException(nameof(reads));

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Send a short text snippet or web link to the user's connected phone, where it shows up in a " +
                "receive tray to tap-to-open (links) or tap-to-copy (text). Use for \"send this to my phone\", " +
                "\"text me that link\", \"put this on my phone\". Pass 'text' or 'url' with what to send; if " +
                "you omit both (e.g. the user just said \"send this to my phone\"), the CURRENT CLIPBOARD is " +
                "sent automatically. Different from notify_phone: this lands in the phone's live tray for " +
                "later use, it does not push a notification.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "text": { "type": "string", "description": "A short text snippet to send to the phone." },
                    "url": { "type": "string", "description": "A web link to send to the phone (http/https only)." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            // No fs/net/money of its own (it rides the already-open phone session) — the user's ask IS the
            // authorization, so no confirm. touchesUntrustedContent: the clipboard fallback reads UNTRUSTED
            // content, though it is only ever relayed opaque (never echoed back into the model's context).
            // MutatesState=true: this tool sends data OFF the PC to a paired device — it holds no fs/net/money
            // scope of its own, so it stays non-confirm when the user asks for it directly, but it must never
            // become an unattended, timer-driven board source (BoardHost.IsToolReadOnly rejects a MutatesState
            // tool there) — a live board must never silently ship the clipboard to a phone on a refresh tick.
            Scope: CapabilityScope.ReadOnly(touchesUntrustedContent: true) with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? text = ReadString(input, "text");
        string? url = ReadString(input, "url");

        string kind;
        string value;

        if (!string.IsNullOrWhiteSpace(url))
        {
            string? sanitized = BoardActionRouter.SanitizeOpenUrl(url);
            if (sanitized is null)
                return Task.FromResult(ToolResult.Error(toolUseId,
                    "That doesn't look like a web link I can send (only http/https links are supported)."));
            kind = "url";
            value = sanitized;
        }
        else if (!string.IsNullOrWhiteSpace(text))
        {
            kind = "text";
            value = text.Trim();
        }
        else
        {
            // "send this to my phone" — 'this' is the current clipboard (the FastPath-anchored path).
            string clip;
            try { clip = _reads.ReadClipboard(); }
            catch (Exception ex) { return Task.FromResult(ToolResult.Error(toolUseId, $"send_to_phone failed to read the clipboard: {ex.Message}")); }
            if (string.IsNullOrWhiteSpace(clip))
                return Task.FromResult(ToolResult.Error(toolUseId,
                    "There's nothing to send — copy something first, or tell me what to send."));
            string trimmed = clip.Trim();
            string? sanitizedClip = BoardActionRouter.SanitizeOpenUrl(trimmed);
            kind = sanitizedClip is not null ? "url" : "text";
            value = sanitizedClip ?? trimmed;
        }

        int cap = kind == "url" ? PhoneShareLimits.MaxUrlBytes : PhoneShareLimits.MaxTextBytes;
        value = TruncateToByteCap(value, cap);

        bool delivered = _send(kind, value);
        if (!delivered)
            return Task.FromResult(ToolResult.Ok(toolUseId, "Your phone isn't connected right now."));

        return Task.FromResult(ToolResult.Ok(toolUseId,
            kind == "url" ? "Sent the link to your phone." : "Sent it to your phone."));
    }

    /// <summary>Truncates <paramref name="s"/> so its UTF-8 encoding stays within <paramref name="maxBytes"/>,
    /// never splitting a multi-byte character. A no-op when already within the cap.</summary>
    private static string TruncateToByteCap(string s, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(s) <= maxBytes) return s;
        int lo = 0, hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Encoding.UTF8.GetByteCount(s, 0, mid) <= maxBytes) lo = mid; else hi = mid - 1;
        }
        return s[..lo];
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
