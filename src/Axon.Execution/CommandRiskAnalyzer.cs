using Axon.Core;

namespace Axon.Execution;

/// <summary>
/// A heuristic, CONSERVATIVE, fail-loud risk reader for a generated PowerShell script. It is explicitly a
/// <b>UX aid, not a security gate</b>: a shell is Turing-complete, so a substring/keyword scan can neither prove a
/// script safe nor reliably block a determined one. Its job is only to (a) flag a tiny set of accidental
/// catastrophes for outright refusal, and (b) build an honest, superset "this may…" summary for the approval
/// prompt — every non-refused script still requires the user to read it and approve. There is NO auto-run tier.
///
/// <para>Failure direction is always toward MORE warning: unknown/dynamic constructs set <see cref="CodeRiskAssessment.Unanalyzable"/>
/// (the prompt then says "read it carefully"), and effect detection over-reports rather than under-reports.</para>
/// </summary>
public static class CommandRiskAnalyzer
{
    /// <summary>Advisory accidental-catastrophe markers — refused outright. NOT a security boundary (a shell evades a blocklist); only stops a literal slip.</summary>
    private static readonly (string Marker, string Why)[] RefuseMarkers =
    {
        ("format-volume",            "formats a disk"),
        ("clear-disk",               "wipes a disk"),
        ("diskpart",                 "runs low-level disk partitioning"),
        ("set-executionpolicy",      "changes PowerShell's execution policy"),
        ("set-mppreference",         "changes Windows Defender settings"),
        ("disablerealtimemonitoring","disables Defender real-time protection"),
        ("remove-mppreference",      "changes Windows Defender settings"),
        ("net user ",                "adds or modifies a Windows user account"),
        ("new-localuser",            "creates a Windows user account"),
        ("add-localgroupmember",     "changes Windows account group membership"),
        ("cipher /w",                "wipes free disk space"),
        ("bcdedit",                  "changes boot configuration"),
    };

    public static CodeRiskAssessment Assess(string script)
    {
        string s = script ?? "";
        string lower = s.ToLowerInvariant();

        // ── Refuse (advisory): a literal catastrophic op, or a write to Axon's own data dir (protect the audit DB). ──
        foreach (var (marker, why) in RefuseMarkers)
            if (lower.Contains(marker))
                return new CodeRiskAssessment(CodeRiskLevel.Refuse, new[] { why },
                    $"Refused — this script {why}, which Axon won't run. Ask the user to do it manually if they really intend to.",
                    Unanalyzable: false);

        if (lower.Contains("\\axon\\") && MentionsAny(lower, "remove-item", "set-content", "out-file", "[io.file]", "[system.io.file]", "del ", "clear-content"))
            return new CodeRiskAssessment(CodeRiskLevel.Refuse, new[] { "modifies Axon's own data directory" },
                "Refused — this script writes to Axon's own data directory (where the tamper-evident audit log lives).",
                Unanalyzable: false);

        // ── Effect detection (conservative superset; phrased "may"). ──
        var effects = new List<string>();
        void Add(string e) { if (!effects.Contains(e)) effects.Add(e); }

        if (MentionsAny(lower, "remove-item", " rm ", " del ", " erase ", "rmdir", "[io.file]::delete", "[io.directory]::delete", "clear-content", "remove-itemproperty"))
            Add("may delete or clear files/folders");
        if (MentionsAny(lower, "set-content", "add-content", "out-file", "[io.file]::write", "writealltext", "new-item", "copy-item", "move-item", "rename-item", "export-", " > ", ">>"))
            Add("may create, overwrite, or move files");
        if (MentionsAny(lower, "invoke-webrequest", "invoke-restmethod", " iwr", " irm", " curl", " wget", "webclient", "[system.net", "[net.", "downloadstring", "downloadfile", "start-bitstransfer", "net.sockets"))
            Add("may access the network (download/upload)");
        if (MentionsAny(lower, "start-process", " saps ", "[diagnostics.process]", "[system.diagnostics.process]", "invoke-item", " ii "))
            Add("may launch another program");
        if (MentionsAny(lower, "hkcu:", "hklm:", "registry::", "new-itemproperty", "set-itemproperty", "reg add", "reg delete", "\\run", "\\runonce"))
            Add("may change the Windows registry");
        if (MentionsAny(lower, "schtasks", "register-scheduledtask", "new-scheduledtask", "\\startup\\", "win32_startupcommand"))
            Add("may set up auto-start (persistence)");
        if (MentionsAny(lower, "stop-service", "start-service", "set-service", "new-service", "stop-process", "stop-computer", "restart-computer", "shutdown"))
            Add("may change services, kill processes, or change power state");
        if (MentionsAny(lower, "-verb runas", "runas", "start-process -verb"))
            Add("may request administrator elevation");
        if (MentionsAny(lower, "set-clipboard", "get-clipboard"))
            Add("may read or change the clipboard");

        // ── Unanalyzable constructs (fail-loud): dynamic/encoded code, .NET, call operators the scan can't follow. ──
        bool unanalyzable = MentionsAny(lower,
            "invoke-expression", "iex ", "iex(", "|iex", "| iex",
            "add-type", "-encodedcommand", " -enc ", "frombase64string",
            "[scriptblock]::create", ".invokescript", ".invokecommand", "$executioncontext",
            "]::",  // any .NET static/type member call (e.g. [IO.File]::Delete) — the scan can't follow it
            "& (", "&(", "& \"", "& '", "&$", "& $", ". (", ".(", "register-objectevent");

        string summary;
        if (unanalyzable)
        {
            summary = "⚠ This script uses dynamic or encoded constructs Axon can't fully analyze — READ THE FULL SCRIPT carefully before approving.";
            if (effects.Count > 0)
                summary += " It also " + JoinEffects(effects) + ".";
        }
        else if (effects.Count > 0)
        {
            summary = "This script " + JoinEffects(effects) + ". Review it before approving.";
        }
        else
        {
            summary = "No risky patterns were AUTO-DETECTED (a heuristic, not a guarantee) — read the script before approving.";
        }

        return new CodeRiskAssessment(CodeRiskLevel.Confirm, effects, summary, unanalyzable);
    }

    private static bool MentionsAny(string haystack, params string[] needles)
    {
        foreach (var n in needles)
            if (haystack.Contains(n, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>Joins effect phrases (each already starts with "may …") into one clause: "may A; may B".</summary>
    private static string JoinEffects(IReadOnlyList<string> effects) => string.Join("; ", effects);
}
