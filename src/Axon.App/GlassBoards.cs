using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Axon.Core;

namespace Axon;

/// <summary>
/// PURE builders for the "Glass Box" canvas boards — Axon's transparency made visible. Each renders an ax-*
/// HTML fragment (the app-owned design system) from data Axon ALREADY persists: the hash-chained audit log
/// ("what did you do"), the spend ledger ("what are you costing me"), and the skill registry ("what can you
/// do / what have you taught yourself"). Built in C# (not by the model) so the boards are consistent and
/// verifiable. No I/O here — strings in, HTML out, fully unit-testable.
/// </summary>
internal static class GlassBoards
{
    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");

    // ── Activity board ───────────────────────────────────────────────────────────

    /// <summary>
    /// The activity timeline: audit rows grouped by day (newest first), with a verification badge and a
    /// per-day actions sparkline. <paramref name="chainVerified"/> is the result of VerifyChainAsync — the
    /// cryptographic guarantee that this log wasn't tampered with.
    /// </summary>
    public static string Build_Activity(IReadOnlyList<AuditRecord> rows, bool chainVerified, int days)
    {
        DateTime cutoff = DateTime.UtcNow.Date.AddDays(-(days - 1));
        var inWindow = rows.Where(r => r.TsUtc.ToLocalTime().Date >= cutoff.ToLocalTime().Date).ToList();

        var sb = new StringBuilder();
        string badge = chainVerified
            ? $"<span class=\"ax-badge\" style=\"color:#4ADE80;background:rgba(22,163,74,.16)\">✓ cryptographically verified</span>"
            : "<span class=\"ax-badge\" style=\"color:#FBBF24;background:rgba(217,119,6,.16)\">⚠ chain could not be verified</span>";
        sb.Append("<div class=\"ax-panel\">").Append(badge)
          .Append($" <span class=\"ax-meta\">{inWindow.Count} action(s) in the last {days} day(s) · every action below is logged on your machine and nowhere else</span>");

        // Per-day sparkline (oldest→newest left→right).
        var perDay = new int[days];
        foreach (var r in inWindow)
        {
            int idx = (DateTime.UtcNow.Date - r.TsUtc.ToLocalTime().Date).Days;
            if (idx >= 0 && idx < days) perDay[days - 1 - idx]++;
        }
        int peak = Math.Max(1, perDay.Max());
        sb.Append("<div style=\"margin-top:12px\"><span class=\"ax-spark\">");
        foreach (int c in perDay) sb.Append($"<i style=\"--v:{c * 100 / peak}\"></i>");
        sb.Append("</span><span class=\"ax-meta\"> actions / day</span></div></div>");

        if (inWindow.Count == 0)
        {
            sb.Append("<div class=\"ax-panel\" style=\"margin-top:16px\"><p class=\"ax-snippet\">Nothing logged in this window yet.</p></div>");
            return sb.ToString();
        }

        foreach (var grp in inWindow.GroupBy(r => r.TsUtc.ToLocalTime().Date).OrderByDescending(g => g.Key))
        {
            sb.Append($"<h2 style=\"margin:24px 0 10px;font-size:15px\">{Enc(grp.Key.ToString("dddd, MMM d", CultureInfo.CurrentCulture))}</h2>");
            sb.Append("<div class=\"ax-timeline\">");
            foreach (var r in grp.OrderByDescending(r => r.TsUtc))
            {
                string time = r.TsUtc.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
                string result = string.IsNullOrWhiteSpace(r.Result) ? "" : $" <span class=\"ax-meta\">— {Enc(Trim(r.Result, 80))}</span>";
                sb.Append("<div class=\"ax-tl-item\"><div class=\"ax-tl-date\">").Append(Enc(time)).Append("</div>")
                  .Append("<p>").Append(Enc(FriendlyAction(r.Action))).Append(result).Append("</p></div>");
            }
            sb.Append("</div>");
        }
        return sb.ToString();
    }

    /// <summary>Maps an internal audit action string to a human, voice-natural line; humanizes the unknown.</summary>
    internal static string FriendlyAction(string action) => action switch
    {
        "write_file" => "Wrote a file",
        "create_file" => "Created a file",
        "create_directory" => "Created a folder",
        "move_file" => "Moved a file",
        "rename_file" => "Renamed a file",
        "copy_file" => "Copied a file",
        "delete_file" => "Deleted a file (to the Recycle Bin)",
        "launch_app" => "Launched an app",
        "close_app" => "Closed an app",
        "close_window" => "Closed a window",
        "run_powershell" => "Ran a PowerShell script (you approved it)",
        "set_clipboard" or "write_clipboard" => "Set the clipboard",
        "click_element" => "Clicked something on screen",
        "type_text" => "Typed on screen",
        "build_completed" => "Finished a background build",
        "skill.create" or "skill_create" => "Wrote itself a new skill",
        "skill.update" or "skill_update" => "Updated one of its skills",
        "skill.delete" or "skill_delete" => "Removed a skill",
        "reminder.set" => "Set a reminder",
        "reminder.cancel" => "Cancelled a reminder",
        "watcher.set" => "Started watching for something",
        "watcher.cancel" => "Stopped a watcher",
        "memory.remember" or "remember_fact" => "Remembered a fact",
        "memory.forget" or "forget_facts" => "Forgot a fact",
        _ => Humanize(action),
    };

    private static string Humanize(string action)
    {
        string s = action.Replace('.', ' ').Replace('_', ' ').Trim();
        return s.Length == 0 ? "Did something" : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];
    }

    // ── Spending board ─────────────────────────────────────────────────────────

    /// <summary>
    /// The spend board: today's TRACKED money spend vs the daily cap (a fill bar), plus background-build
    /// subscription usage parsed from build_completed audit rows. Honest framing — this is the ledgered spend
    /// (skill synthesis, money-spending tools, builds), not the raw per-token API bill.
    /// </summary>
    public static string Build_Spending(decimal today, decimal cap, IReadOnlyList<AuditRecord> rows)
    {
        int pct = cap > 0 ? (int)Math.Clamp(today / cap * 100m, 0, 100) : 0;
        decimal buildUsd = rows.Where(r => r.Action == "build_completed").Sum(ParseSubscriptionUsage);

        var sb = new StringBuilder();
        sb.Append("<div class=\"ax-grid\">");
        sb.Append("<div class=\"ax-card\"><div class=\"ax-stat-label\">Spent today</div>")
          .Append($"<div class=\"ax-stat\">${today.ToString("0.00", CultureInfo.InvariantCulture)}</div>")
          .Append($"<div class=\"ax-meta\">of your ${cap.ToString("0.00", CultureInfo.InvariantCulture)} daily cap</div>")
          .Append($"<div class=\"ax-rating\" style=\"margin-top:12px\"><span class=\"ax-rating-bar\" style=\"--v:{pct}\"></span></div></div>");
        sb.Append("<div class=\"ax-card\"><div class=\"ax-stat-label\">Background builds</div>")
          .Append($"<div class=\"ax-stat\">${buildUsd.ToString("0.00", CultureInfo.InvariantCulture)}</div>")
          .Append("<div class=\"ax-meta\">on your Claude Code subscription, not metered</div></div>");
        sb.Append("</div>");
        sb.Append("<div class=\"ax-panel\" style=\"margin-top:16px\"><p class=\"ax-snippet\">This is the spend Axon tracks against your cap — skill creation and any money-spending action. It all happens on your machine and is logged.</p></div>");
        return sb.ToString();
    }

    private static readonly Regex SubUsage = new(@"subscription-usage~\$?([0-9]+(?:\.[0-9]+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static decimal ParseSubscriptionUsage(AuditRecord r)
    {
        Match m = SubUsage.Match(r.Result ?? "");
        return m.Success && decimal.TryParse(m.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal v)
            ? v : 0m;
    }

    // ── Skills board ───────────────────────────────────────────────────────────

    /// <summary>The skill library: one card per registered skill with its readable permission scope.</summary>
    public static string Build_Skills(IReadOnlyList<SkillRecord> skills)
    {
        if (skills.Count == 0)
            return "<div class=\"ax-panel\"><p class=\"ax-snippet\">No custom skills yet. Ask me to learn one — " +
                   "“teach yourself to …” — and I'll write a tool, show you its code and exact permissions to " +
                   "approve, sandbox-test it, and keep it.</p></div>";

        var sb = new StringBuilder("<div class=\"ax-grid\">");
        foreach (var s in skills.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("<article class=\"ax-card\">")
              .Append($"<span class=\"ax-badge\">skill · v{s.Version}</span>")
              .Append($"<h2 class=\"ax-headline\">{Enc(s.Name)}</h2>")
              .Append($"<p class=\"ax-snippet\">{Enc(s.Description)}</p>");
            sb.Append("<dl class=\"ax-fields\" style=\"margin-top:12px\">");
            foreach ((string label, string value) in ScopeFields(s.Scope))
                sb.Append($"<dt>{Enc(label)}</dt><dd>{Enc(value)}</dd>");
            sb.Append("</dl>");
            sb.Append($"<div class=\"ax-meta\">verified {Enc(s.LastVerified.ToLocalTime().ToString("MMM d", CultureInfo.CurrentCulture))}</div>");
            sb.Append("</article>");
        }
        sb.Append("</div>");
        return sb.ToString();
    }

    /// <summary>Readable permission rows for a skill's capability scope (mirrors SkillManager.HumanScope).</summary>
    internal static IEnumerable<(string Label, string Value)> ScopeFields(CapabilityScope scope)
    {
        yield return ("Money", scope.SpendsMoney ? "May spend money" : "Spends nothing");
        yield return ("Writes", scope.FsWrite.Count > 0 ? string.Join(", ", scope.FsWrite) : "No files");
        yield return ("Reads", scope.FsRead.Count > 0 ? string.Join(", ", scope.FsRead) : "No files");
        yield return ("Network", scope.NetHosts.Count > 0 ? string.Join(", ", scope.NetHosts) : "None");
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "…";
}
