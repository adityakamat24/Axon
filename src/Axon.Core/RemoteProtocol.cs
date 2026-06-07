using System.Text.Json;

namespace Axon.Core;

/// <summary>
/// The phone↔PC WebSocket message contract (PURE — serialize/parse only; transport lives in the app).
/// TEXT frames carry one JSON object with a "t" discriminator; BINARY frames are raw 16kHz PCM16 mic audio
/// (no JSON envelope — they flow straight into the ASR coalescer).
///
/// phone → PC: text{text} · voice_start · voice_end · confirm{id,approved} · ping
/// PC → phone: state{s} · interim{text} · reply{text} · board{html,title} · audio{b64} ·
///             confirm_req{id,title,detail,tool,args} · busy · error{msg} · pong
/// </summary>
public static class RemoteProtocol
{
    public sealed record Msg(
        string T,
        string? Text = null,
        string? Html = null,
        string? Title = null,
        string? B64 = null,
        string? Id = null,
        bool? Approved = null,
        string? Detail = null,
        string? Tool = null,
        string? Args = null,
        string? S = null,
        string? MsgText = null,
        string? Endpoint = null,  // push_sub: the browser's push endpoint
        string? P256dh = null,    // push_sub: device ECDH public key
        string? Auth = null);     // push_sub: device 16-byte secret

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(Msg m) => JsonSerializer.Serialize(m, Options);

    /// <summary>Parses a frame; returns null for malformed/unknown input (never throws — hostile-input safe).</summary>
    public static Msg? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            Msg? m = JsonSerializer.Deserialize<Msg>(json, Options);
            return string.IsNullOrWhiteSpace(m?.T) ? null : m;
        }
        catch { return null; }
    }

    // ── canonical constructors (so both ends agree on shape) ──
    public static Msg State(string s) => new("state", S: s);
    public static Msg Interim(string text) => new("interim", Text: text);
    public static Msg Reply(string text) => new("reply", Text: text);
    public static Msg Board(string title, string html) => new("board", Html: html, Title: title);
    public static Msg Audio(byte[] mp3) => new("audio", B64: Convert.ToBase64String(mp3));
    public static Msg ConfirmReq(string id, string title, string detail, string tool, string args) =>
        new("confirm_req", Id: id, Title: title, Detail: detail, Tool: tool, Args: args);
    public static Msg Busy() => new("busy");
    public static Msg Error(string msg) => new("error", MsgText: msg);
    public static Msg Pong() => new("pong");
    public static Msg PushOk() => new("push_ok"); // confirms the phone's push subscription was stored
}
