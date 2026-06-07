using System.Text;

namespace Axon.Reasoning;

/// <summary>Verdict on an LLM-call failure: whether it's worth retrying, and a short spoken-friendly message for the user.</summary>
public sealed record LlmErrorVerdict(bool Transient, string SpokenMessage);

/// <summary>
/// Pure, SDK-agnostic classifier for exceptions thrown by the LLM client. It inspects the exception (and its
/// inner-exception chain) by message/status text rather than coupling to specific SDK exception types, so it
/// keeps working across SDK versions. Used in two places: the orchestrator's retry wrapper consults
/// <see cref="LlmErrorVerdict.Transient"/> (retry transient blips, fail fast on auth/bad-request), and
/// <c>CompanionManager</c> speaks <see cref="LlmErrorVerdict.SpokenMessage"/> instead of one opaque catch-all so
/// the user can tell an expired key from a network hiccup.
/// </summary>
public static class LlmErrorClassifier
{
    public static LlmErrorVerdict Classify(Exception ex)
    {
        string t = Flatten(ex);

        // Auth / forbidden — NOT transient (retrying won't help; the user must fix the key/plan).
        if (Has(t, "401", "unauthorized", "invalid api key", "invalid x-api-key", "authentication_error"))
            return new(false, "Your Anthropic API key looks invalid — check it in settings.");
        if (Has(t, "403", "forbidden", "permission_error"))
            return new(false, "The AI service refused the request — check your API key and plan.");

        // Billing / out of credit — NOT transient, and the user must act (top up). The API returns this as a
        // 400 invalid_request_error, so it MUST be checked before the generic bad-request branch below, or it
        // gets the useless "something was wrong" message. This is Axon's BRAIN (the reasoning API), not the
        // Claude Code subscription that delegate_build uses — so the fix is API credits, not the subscription.
        if (Has(t, "credit balance is too low", "purchase credits", "plans & billing", "billing", "insufficient_quota", "exceeded your current quota"))
            return new(false, "Your Anthropic API credits have run out — add credits in the Anthropic console, then I'll be back.");

        // Bad request — NOT transient.
        if (Has(t, "400", "bad request", "invalid_request"))
            return new(false, "Something was wrong with the request to the AI service.");

        // Rate limited — transient.
        if (Has(t, "429", "rate limit", "rate_limit", "too many requests"))
            return new(true, "I'm being rate-limited — give me a moment and try again.");

        // Server-side / overloaded — transient.
        if (Has(t, "529", "overloaded", "503", "502", "500", "internal server", "service unavailable", "bad gateway", "api_error"))
            return new(true, "The AI service is busy right now — try again in a moment.");

        // Timeout / network — transient.
        if (Has(t, "timeout", "timed out", "task was canceled", "task was cancelled", "a task was canceled",
                   "httprequestexception", "connection", "network", "no such host", "name resolution",
                   "socketexception", "ssl", "the operation was canceled"))
            return new(true, "I couldn't reach the AI service — check your connection and try again.");

        // Unknown — don't retry (avoid hammering on a bug); generic message.
        return new(false, "Sorry, I couldn't respond.");
    }

    private static bool Has(string haystack, params string[] needles)
    {
        foreach (var n in needles)
            if (haystack.Contains(n, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>Lower-cased "Type: message" of the exception and every inner exception, for substring matching.</summary>
    private static string Flatten(Exception ex)
    {
        var sb = new StringBuilder();
        for (Exception? e = ex; e is not null; e = e.InnerException)
            sb.Append(e.GetType().Name).Append(": ").Append(e.Message).Append(' ');
        return sb.ToString().ToLowerInvariant();
    }
}
