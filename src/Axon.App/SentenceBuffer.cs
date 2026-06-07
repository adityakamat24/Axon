using System.Text;

namespace Axon;

/// <summary>
/// Accumulates streamed reply-text deltas and emits COMPLETE, speakable sentences as soon as each one forms, so
/// the streaming-TTS path can start synthesizing sentence 1 while the model is still generating the rest.
///
/// <para>Heuristic, deliberately conservative: a sentence is emitted at a <c>. ! ?</c> (or a newline) that is
/// followed by whitespace/end, but ONLY once the pending text is at least <see cref="MinSentenceChars"/> long —
/// so abbreviations ("Mr."), initials, and decimals ("3.14", where the dot is not followed by whitespace) don't
/// trigger a premature flush. Whatever is left at end-of-stream is returned by <see cref="Flush"/>. Pure +
/// allocation-light so it is fully unit-testable with no audio/network.</para>
/// </summary>
public sealed class SentenceBuffer
{
    /// <summary>Don't emit a "sentence" shorter than this — guards against abbreviations/initials splitting early.</summary>
    public const int MinSentenceChars = 12;

    private readonly StringBuilder _pending = new();

    /// <summary>Appends a delta and returns any complete sentences that are now ready to speak (in order).</summary>
    public IReadOnlyList<string> Append(string? delta)
    {
        var ready = new List<string>();
        if (string.IsNullOrEmpty(delta))
            return ready;

        foreach (char c in delta)
        {
            if (c == '\n')
            {
                // A hard newline ends a line/sentence; if too short to emit, keep it as a space so words don't run together.
                if (!TryEmit(ready)) _pending.Append(' ');
                continue;
            }

            // A sentence ends at whitespace that FOLLOWS . ! ? — checking the next char is whitespace is what keeps
            // "3.14" (dot followed by a digit) and "Mr. " (too short to emit) from splitting. The separating
            // whitespace is dropped when we emit; otherwise it's kept.
            if (char.IsWhiteSpace(c) && _pending.Length > 0 && IsSentenceEnd(_pending[^1]) && TryEmit(ready))
                continue;

            _pending.Append(c);
        }
        return ready;
    }

    /// <summary>Returns any remaining buffered text (the last sentence, often without trailing punctuation), or null if empty. Clears the buffer.</summary>
    public string? Flush()
    {
        string rest = _pending.ToString().Trim();
        _pending.Clear();
        return rest.Length > 0 ? rest : null;
    }

    /// <summary>Emits the pending text as a sentence IF it's long enough; returns true (and clears) when it emitted.</summary>
    private bool TryEmit(List<string> ready)
    {
        string s = _pending.ToString().Trim();
        if (s.Length >= MinSentenceChars)
        {
            ready.Add(s);
            _pending.Clear();
            return true;
        }
        return false;
    }

    private static bool IsSentenceEnd(char c) => c is '.' or '!' or '?';
}
