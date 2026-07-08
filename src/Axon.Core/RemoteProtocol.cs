using System.Text.Json;

namespace Axon.Core;

/// <summary>
/// The phone↔PC WebSocket message contract (PURE — serialize/parse only; transport lives in the app).
/// TEXT frames carry one JSON object with a "t" discriminator; BINARY frames are raw 16kHz PCM16 mic audio
/// (no JSON envelope — they flow straight into the ASR coalescer).
///
/// phone → PC: text{text} · voice_start · voice_end · confirm{id,approved} · ping · board_action{json} ·
///             phone_share{kind,text} (F4: share box — a text snippet or link sent TO the PC)
/// PC → phone: state{s} · interim{text} · reply{text} · board{html,title} · audio{b64,mime} ·
///             activity{text} · confirm_req{id,title,detail,tool,args} · busy · error{msg} · pong ·
///             board_data{json} · phone_item{kind,text} (F4: send_to_phone — lands in the receive tray)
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
        string? Auth = null,      // push_sub: device 16-byte secret
        string? Mime = null,      // audio: media type of B64 ("audio/wav" local, "audio/mpeg" ElevenLabs)
        string? Json = null,      // board_action (phone→PC) / board_data (PC→phone): serialised JSON payload
        int? Seq = null,          // voice_chunk / audio_chunk: frame sequence number
        bool? Last = null,        // audio_chunk: true on the final frame of a chunked audio reply
        string? Token = null,     // auth (phone→PC, RTC): the device bearer presented on the first DataChannel frame
        string? Kind = null);     // phone_item / phone_share (F4): "text" or "url"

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
    /// <summary>Reply audio: bytes + media type. Defaults to MP3 for back-compat; local voices pass "audio/wav".</summary>
    public static Msg Audio(byte[] bytes, string mime = "audio/mpeg") =>
        new("audio", B64: Convert.ToBase64String(bytes), Mime: mime);
    /// <summary>A one-line "what Axon is doing right now" status during a turn (the glass-box line the phone lacked).</summary>
    public static Msg Activity(string text) => new("activity", Text: text);
    public static Msg ConfirmReq(string id, string title, string detail, string tool, string args) =>
        new("confirm_req", Id: id, Title: title, Detail: detail, Tool: tool, Args: args);
    public static Msg Busy() => new("busy");
    public static Msg Error(string msg) => new("error", MsgText: msg);
    public static Msg Pong() => new("pong");
    public static Msg PushOk() => new("push_ok"); // confirms the phone's push subscription was stored
    /// <summary>Board data push from PC to phone: {t:'board_data', json:&lt;payload&gt;}.</summary>
    public static Msg BoardData(string json) => new("board_data", Json: json);
    /// <summary>F4 send_to_phone: PC→phone item for the receive tray. kind is "text" or "url".</summary>
    public static Msg PhoneItem(string kind, string value) => new("phone_item", Kind: kind, Text: value);
}
