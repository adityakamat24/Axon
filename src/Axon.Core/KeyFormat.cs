namespace Axon.Core;

/// <summary>
/// PURE soft-validation of API key SHAPES — onboarding guidance, never a gate (providers change formats;
/// a warning that's wrong is worse than none, so these only flag the obviously-wrong: empty-ish, whitespace,
/// or a key that clearly belongs to a DIFFERENT provider).
/// </summary>
public static class KeyFormat
{
    public enum Verdict { Empty, LooksRight, LooksWrong }

    public static Verdict Anthropic(string? key)
    {
        string k = (key ?? "").Trim();
        if (k.Length == 0) return Verdict.Empty;
        // Anthropic keys are "sk-ant-…" and long. "sk-…" without "ant" is most likely an OpenAI key.
        if (k.StartsWith("sk-ant-", StringComparison.Ordinal) && k.Length > 20) return Verdict.LooksRight;
        return Verdict.LooksWrong;
    }

    public static Verdict ElevenLabs(string? key)
    {
        string k = (key ?? "").Trim();
        if (k.Length == 0) return Verdict.Empty;
        // ElevenLabs keys are hex-ish tokens (historically 32+, sometimes prefixed sk_). Flag the obvious misfits.
        if (k.StartsWith("sk-ant-", StringComparison.Ordinal)) return Verdict.LooksWrong; // that's the Anthropic one
        if (k.Length >= 30 && !k.Contains(' ')) return Verdict.LooksRight;
        return Verdict.LooksWrong;
    }

    public static Verdict AssemblyAi(string? key)
    {
        string k = (key ?? "").Trim();
        if (k.Length == 0) return Verdict.Empty;
        if (k.StartsWith("sk-ant-", StringComparison.Ordinal)) return Verdict.LooksWrong;
        if (k.Length >= 30 && !k.Contains(' ')) return Verdict.LooksRight;
        return Verdict.LooksWrong;
    }
}
