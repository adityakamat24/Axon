namespace Axon;

/// <summary>
/// F4 send-to-phone / send-to-PC transport limits. Shared by <see cref="RemoteSessionService"/> (enforces
/// on ingest, phone→PC) and <see cref="PhoneSendTool"/> (caps outbound before it ever reaches the wire,
/// PC→phone). Both directions ride the SAME encrypted DataChannel/WebSocket boards and voice already use;
/// these caps keep a single share item well under the 16 KB DataChannel safe-frame ceiling (no chunking
/// needed) and bound how much an authenticated-but-untrusted phone payload can push per minute.
/// </summary>
public static class PhoneShareLimits
{
    /// <summary>Max UTF-8 bytes for a "text" kind share.</summary>
    public const int MaxTextBytes = 10 * 1024;

    /// <summary>Max UTF-8 bytes for a "url" kind share.</summary>
    public const int MaxUrlBytes = 2 * 1024;

    /// <summary>Max phone→PC shares accepted per rolling 60-second window, per session.</summary>
    public const int MaxSharesPerMinute = 10;
}
