namespace Axon.Core;

/// <summary>
/// PURE brains of Dictate Anywhere: which TONE the focused app implies, whether a transcript is worth an
/// LLM cleanup pass at all, and the cleanup prompt itself. The session/injection plumbing lives in the app;
/// everything here is deterministic and unit-tested.
/// </summary>
public static class DictationLogic
{
    /// <summary>Maps the focused process name to a register the cleanup should write in.</summary>
    public static string ToneFor(string? processName)
    {
        string p = (processName ?? "").ToLowerInvariant();
        if (p.Contains("slack") || p.Contains("discord") || p.Contains("telegram") || p.Contains("whatsapp") || p.Contains("signal"))
            return "casual";
        if (p.Contains("outlook") || p.Contains("thunderbird") || p.Contains("olk"))
            return "professional";
        if (p.Contains("code") || p.Contains("devenv") || p.Contains("rider") || p.Contains("terminal") ||
            p.Contains("powershell") || p.Contains("cmd") || p.Contains("conhost") || p.Contains("windowsterminal"))
            return "verbatim";
        return "neutral";
    }

    /// <summary>
    /// Whether the transcript merits a cleanup round-trip. Very short utterances ("yes", "ship it",
    /// an email address) are injected RAW — instant, free, and cleanup could only mangle them.
    /// </summary>
    public static bool ShouldClean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 4;
    }

    /// <summary>The one-shot cleanup prompt (no tools; the model returns ONLY the polished text).</summary>
    public static string BuildCleanPrompt(string raw, string tone)
    {
        string register = tone switch
        {
            "casual" => "Casual chat register: relaxed, contractions fine, no stiff formality.",
            "professional" => "Professional register: clear, courteous, well-formed sentences.",
            "verbatim" => "Technical context: preserve wording, casing, and identifiers EXACTLY; only remove " +
                          "filler words and fix obvious dictation artifacts. Never reword technical terms.",
            _ => "Neutral register: natural written prose.",
        };
        return
            "You are a dictation cleanup engine. The user SPOKE the following; produce the text they meant to " +
            "WRITE.\n" +
            "Rules: remove filler (um, uh, like, you know); resolve self-corrections (\"on Monday — no wait, " +
            "Tuesday\" → \"on Tuesday\"); add punctuation, capitalization and paragraph breaks; NEVER add new " +
            "content, never answer questions in the text, never translate unless the speaker asked; keep their " +
            "meaning and voice. " + register + "\n" +
            "Output ONLY the cleaned text — no preamble, no quotes, no commentary.\n\n" +
            "Spoken transcript:\n" + raw;
    }
}
