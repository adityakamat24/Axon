namespace Axon.Core;

/// <summary>
/// In-memory-ONLY trust ladder for the computer-use confirm dialog (C3c). When the user approves a
/// UIA action with the dialog's "Allow &lt;verb&gt; in &lt;app&gt; for the rest of this session" checkbox
/// checked, the (processName, verb) pair is recorded here; the UIA tools' <c>RequiresConfirmationAsync</c>
/// consults it FIRST and skips the dialog on a hit.
///
/// <para><b>By design, this NEVER touches disk.</b> A restart forgets every grant — this is a convenience
/// for the CURRENT run only, never a standing authorization. See <c>tasks/lessons.md</c> / the §12 review:
/// a persisted trust store would be a much bigger blast radius (surviving reboots, shared across profiles)
/// than the narrow "stop nagging me for the rest of THIS session" the checkbox promises.</para>
///
/// <para><b>Scope: per (process, verb), never global.</b> Approving <c>ui_click</c> in <c>notepad</c> never
/// authorizes <c>ui_click</c> in a different process, nor <c>ui_set_text</c> in the SAME process — each
/// pairing is trusted independently, exactly as narrow as what the dialog said it would grant.</para>
///
/// <para><b>Process-global by nature</b> (mirrors <see cref="ComputerUseKillSwitch"/>): the confirm dialog
/// and the UIA tools are both singletons in the running app, so a shared <see cref="Instance"/> is exposed —
/// but this is an ordinary instance class (not static-only) so tests can use a fresh, isolated one instead
/// of mutating shared process state.</para>
/// </summary>
public sealed class SessionTrust
{
    /// <summary>The process-wide trust ladder the confirm dialog writes to and the UIA tools read from.</summary>
    public static SessionTrust Instance { get; } = new();

    // Retention bound: a real session realistically accumulates a handful of distinct (process, verb)
    // pairs (the user has to explicitly check a box for each one), but this is still an accumulating store
    // that lives for the whole app run — cap it so an unbounded sequence of distinct grants (e.g. a script
    // that names a new fake process on every call) can't grow this without limit. Hitting the cap just means
    // the confirm dialog starts showing again for further-distinct pairs — a UX inconvenience, never a
    // safety hole (fail toward MORE confirmation, never less).
    private const int MaxTrustedPairs = 200;

    private readonly object _lock = new();
    private readonly HashSet<(string Process, string Verb)> _trusted = new();

    /// <summary>Records that <paramref name="processName"/> is trusted to run <paramref name="verb"/>
    /// (a tool name, e.g. "ui_click") without a confirm dialog for the rest of this session. Blank
    /// inputs are ignored (fail toward NOT trusting rather than recording a wildcard entry). Silently
    /// drops the grant once <see cref="MaxTrustedPairs"/> distinct pairs are already held (retention
    /// bound — see the field remarks); it never evicts an EXISTING grant to make room, so an established
    /// trust never quietly disappears mid-session.</summary>
    public void Trust(string? processName, string? verb)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(verb))
            return;
        var key = (Normalize(processName), Normalize(verb));
        lock (_lock)
        {
            if (_trusted.Count >= MaxTrustedPairs && !_trusted.Contains(key))
                return;
            _trusted.Add(key);
        }
    }

    /// <summary>True if this exact (process, verb) pairing was previously trusted this session.</summary>
    public bool IsTrusted(string? processName, string? verb)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(verb))
            return false;
        lock (_lock)
            return _trusted.Contains((Normalize(processName), Normalize(verb)));
    }

    /// <summary>Revokes every grant. Called when the computer-use kill switch trips — an abort revokes
    /// standing trust too, not just the in-flight action, so a runaway sequence can't keep sailing through
    /// on a trust grant that predates it going wrong.</summary>
    public void Clear()
    {
        lock (_lock)
            _trusted.Clear();
    }

    private static string Normalize(string s) => s.Trim().ToLowerInvariant();
}
