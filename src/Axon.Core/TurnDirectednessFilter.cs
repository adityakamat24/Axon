namespace Axon.Core;

/// <summary>
/// PURE, local ($0) gate that decides whether a HANDS-FREE utterance — one captured by a WAKE-word fire or a
/// post-reply FOLLOW-UP window, where nothing physical (a held hotkey) proved the user meant to talk to Axon — is
/// actually addressed to the assistant, or is just ambient chatter the open mic happened to catch: a backchannel
/// to someone else in the room ("yeah", "mm-hmm"), a hesitation ("uh", "hmm"), laughter, a lone discourse marker.
/// Those, if processed, make Axon answer the room AND chain ANOTHER follow-up — the runaway "it keeps replying
/// until I go silent" loop the owner hit (the live log caught a follow-up acting on "Yes." then "Hmm.").
///
/// <para>Deliberately CONSERVATIVE so it never eats a real command: an utterance is flagged ambient ONLY when
/// EVERY token is a known acknowledgment / hesitation / laughter / discourse-marker filler. Any real content — a
/// verb, an object, a question word, a number — means at least one non-filler token, so it passes straight
/// through ("set a timer", "what's the weather", "stop", "turn the lights off" are never gated). The one
/// genuinely ambiguous case — a bare "yes"/"no"/"sure" — is let through when Axon's own last reply ended in a
/// question (it invited exactly that one-word answer), so confirming a spoken follow-up still works. This is a
/// directedness heuristic, NOT a content filter: it gates on FORM (all-filler) + light context, never on topic.</para>
/// </summary>
public static class TurnDirectednessFilter
{
    // Tokens that, alone or only among themselves, never constitute a command to an assistant: acknowledgments,
    // negations, hesitations/hedges, laughter, greetings/closings, bare politeness, and discourse markers.
    // Curated, not exhaustive — the all-tokens-are-filler rule keeps it safe (one content word ⇒ the turn passes).
    // Deliberately EXCLUDES question words (what/why/how/who/when/where) and command verbs (stop/cancel/repeat/…)
    // so a genuine bare "what?" or "stop" is never gated.
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        // affirm / negate
        "yes","yeah","yep","yup","ya","yah","yup","aye","no","nope","nah","naw","mhm","mmhmm","uhhuh",
        // hesitation / hedge
        "uh","um","umm","uhh","uhm","er","erm","hmm","hm","hmmm","mm","mmm","huh","eh","oh","ah","ahh","aah",
        "ooh","oof","ugh","meh","wait",
        // discourse markers / fillers
        "ok","okay","okey","kay","k","alright","aight","right","sure","well","so","like","anyway","anyways",
        "actually","basically","literally","honestly",
        // light acknowledgment / agreement
        "cool","nice","great","awesome","wow","sweet","yay","yikes","dang","damn","gotcha","gotit","totally",
        "exactly","indeed","definitely","absolutely","true","fair","word","facts","real","same","bet","fine",
        // laughter
        "haha","hahaha","hahahaha","heh","hehe","hehehe","lol","lmao","lmfao","rofl","ha","hah",
        // greetings / closings / address fillers
        "hi","hey","hello","yo","hiya","sup","bye","goodbye","cya","seeya","later","peace",
        // bare politeness / reaction
        "thanks","thank","thx","ty","please","pls","sorry","oops","whoops","nevermind","nvm",
        // names/people-fillers that show up as lone backchannel (kept tight)
        "dude","bro","man","bruh","girl","guys",
    };

    /// <summary>
    /// True when <paramref name="transcript"/> looks like ambient chatter rather than something said TO Axon —
    /// i.e. every word is filler (and, when it's a bare yes/no, the last reply did NOT invite a one-word answer).
    /// Empty/whitespace counts as ambient. Apply ONLY to wake/follow-up turns; a held-hotkey turn is explicit
    /// intent and must never be gated.
    /// </summary>
    /// <param name="replyInvitedShortAnswer">Axon's immediately-preceding reply ended in '?', so a one-word
    /// yes/no/sure is a legitimate answer to it — let those through even though they're filler tokens.</param>
    public static bool IsAmbientChatter(string? transcript, bool replyInvitedShortAnswer = false)
    {
        if (string.IsNullOrWhiteSpace(transcript))
            return true;

        IReadOnlyList<string> words = Tokenize(transcript);
        if (words.Count == 0)
            return true; // punctuation/symbols only — nothing said

        foreach (string w in words)
            if (!IsFiller(w))
                return false; // a real content word ⇒ addressed to Axon

        // Every token is filler. Normally that's ambient — UNLESS Axon just asked something a short
        // affirmation/negation answers (then it's a genuine reply to the question Axon posed).
        if (replyInvitedShortAnswer && words.Count <= 3)
            return false;

        return true;
    }

    // ── Layer 2: SEMANTIC directedness for full-sentence hands-free utterances ─────────────────────────
    // The all-filler gate above can't catch the owner's "I keep talking to the PERSON in the room and Axon
    // answers me" case: resumed human conversation is full sentences with content words. These heuristics
    // fast-pass the shapes that are overwhelmingly FOR the assistant in a post-reply window (questions,
    // commands, continuations, answers to Axon's own question); everything else is AMBIGUOUS and goes to a
    // tiny LLM check (~$0.0002) that decides "assistant or other person".

    /// <summary>Verdict of the fast lexical pass over a hands-free follow-up utterance.</summary>
    public enum HandsFreeDirectedness
    {
        /// <summary>Shaped like speech TO the assistant — process it, no LLM check needed.</summary>
        ForAxon,
        /// <summary>A full sentence that could be for anyone — ask the cheap LLM classifier.</summary>
        NeedsCheck,
    }

    // Interrogative heads: an utterance leading with one of these reads as a question to the assistant.
    private static readonly HashSet<string> QuestionHeads = new(StringComparer.OrdinalIgnoreCase)
    {
        "what","what's","whats","how","how's","why","when","where","who","who's","which","whose",
        "can","could","would","will","is","are","am","was","were","do","does","did","should","shall",
        "tell","explain","summarize","define",
    };

    // Imperative heads: the assistant-command verbs a follow-up typically starts with.
    private static readonly HashSet<string> CommandVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open","close","play","pause","stop","resume","skip","next","previous","set","show","search",
        "find","turn","make","send","read","check","repeat","cancel","add","remove","delete","remind",
        "start","launch","mute","unmute","lower","raise","increase","decrease","switch","go","give",
        "list","write","create","save","try","undo","redo","translate","convert","change","rename",
    };

    // Leading discourse markers skipped before judging the head ("ok so what about…" → judge "what").
    private static readonly HashSet<string> LeadingFiller = new(StringComparer.OrdinalIgnoreCase)
    {
        "ok","okay","so","well","now","hey","um","uh","please","just","actually","alright","oh","no","yes","yeah",
    };

    /// <summary>
    /// Fast lexical pass for a FOLLOW-UP-WINDOW utterance that already passed the all-filler gate: returns
    /// <see cref="HandsFreeDirectedness.ForAxon"/> when the shape is clearly assistant-directed (named, a
    /// short question/command/continuation, or an answer to the question Axon just asked), else
    /// <see cref="HandsFreeDirectedness.NeedsCheck"/> so the caller runs the cheap semantic classifier.
    /// Deliberately ungated cases stay ungated: a held hotkey / wake-word turn never calls this.
    /// </summary>
    public static HandsFreeDirectedness QuickDirectedness(string transcript, bool replyInvitedShortAnswer = false)
    {
        IReadOnlyList<string> words = Tokenize(transcript);
        if (words.Count == 0)
            return HandsFreeDirectedness.ForAxon; // nothing judgeable — layer 1 owns empties

        // Addressed by name — explicit, always for Axon.
        foreach (string w in words)
            if (string.Equals(w, "axon", StringComparison.OrdinalIgnoreCase))
                return HandsFreeDirectedness.ForAxon;

        // Axon just asked a question — a reasonably short utterance is the answer to it.
        if (replyInvitedShortAnswer && words.Count <= 12)
            return HandsFreeDirectedness.ForAxon;

        // Short question ("and tomorrow?", "what about celsius?") — the canonical follow-up shape.
        if (transcript.TrimEnd().EndsWith('?') && words.Count <= 6)
            return HandsFreeDirectedness.ForAxon;

        // Short continuation riffing on the reply ("and tomorrow", "also in paris", "then close it").
        if (words[0] is "and" or "also" or "then" or "plus" && words.Count <= 6)
            return HandsFreeDirectedness.ForAxon;

        // Question/command head (after skipping leading discourse markers), kept short = device-directed.
        int idx = 0;
        while (idx < words.Count - 1 && LeadingFiller.Contains(words[idx]))
            idx++;
        string head = words[idx];
        if ((QuestionHeads.Contains(head) || CommandVerbs.Contains(head)) && words.Count - idx <= 10)
            return HandsFreeDirectedness.ForAxon;

        // A full sentence with none of the assistant shapes — could be the room. Let the classifier decide.
        return HandsFreeDirectedness.NeedsCheck;
    }

    private static bool IsFiller(string word) => Filler.Contains(word) || IsLaughter(word);

    /// <summary>Repeated-syllable laughter the curated set can't enumerate: "hahaha", "hehehe", "looool", "ahaha".</summary>
    private static bool IsLaughter(string word)
    {
        if (word.Length < 3) return false;
        // all of {h,a,e,o,l} and contains at least one 'h' or is l+o+l-ish — covers haha/hehe/ahaha/loool/ahha.
        bool onlyLaughChars = true;
        bool hasH = false, hasL = false;
        foreach (char c in word)
        {
            if (c == 'h') hasH = true;
            else if (c == 'l') hasL = true;
            else if (c is not ('a' or 'e' or 'o')) { onlyLaughChars = false; break; }
        }
        return onlyLaughChars && (hasH || (hasL && word.Contains('o')));
    }

    /// <summary>Lowercased maximal [a-z0-9'] runs (apostrophes kept so "what's"/"i'm" stay whole).</summary>
    private static List<string> Tokenize(string s)
    {
        var words = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            char c = char.ToLowerInvariant(s[i]);
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                int start = i;
                while (i < s.Length)
                {
                    char d = char.ToLowerInvariant(s[i]);
                    bool wordChar = (d >= 'a' && d <= 'z') || (d >= '0' && d <= '9') || d == '\'';
                    if (!wordChar) break;
                    i++;
                }
                words.Add(s.Substring(start, i - start).ToLowerInvariant().Trim('\''));
            }
            else i++;
        }
        words.RemoveAll(string.IsNullOrEmpty);
        return words;
    }
}
