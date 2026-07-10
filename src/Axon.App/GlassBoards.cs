using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Axon.Core;
using Axon.Safety;

namespace Axon;

/// <summary>
/// PURE builders for the Glass Box canvas boards.
/// </summary>
internal static class GlassBoards
{
    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
    private static string Q(string s) => (char)34 + s + (char)34;
    private static string Attr(string k, string v) => " " + k + "=" + (char)34 + v + (char)34;

    public static string Build_Activity(IReadOnlyList<AuditRecord> rows, bool chainVerified, int days)
    {
        DateTime cutoff = DateTime.UtcNow.Date.AddDays(-(days - 1));
        var inWindow = rows.Where(r => r.TsUtc.ToLocalTime().Date >= cutoff.ToLocalTime().Date).ToList();
        int approvals = inWindow.Count(r => !IsDestructive(r));
        int denials   = inWindow.Count(r => IsDestructive(r));

        string chainBadge = chainVerified
            ? "<span class=" + Q("ax-badge ax-ok") + ">chain verified</span>"
            : "<span class=" + Q("ax-badge ax-warn") + ">chain unverified</span>";

        var sb = new StringBuilder();
        string stripStyle = "display:flex;gap:0;background:var(--bg-surface);border:1px solid var(--border-subtle);border-radius:var(--radius-md);margin-bottom:20px;overflow:hidden";
        sb.Append("<div class=" + Q("ax-section-strip") + Attr("style", stripStyle) + ">");
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1") + "><div class=" + Q("ax-stat-label") + ">Today</div>");
        sb.AppendFormat("<div class=" + Q("ax-stat") + Attr("style", "font-size:28px") + ">{0}</div>", inWindow.Count);
        sb.Append("<div class=" + Q("ax-meta") + Attr("style", "padding-top:4px") + ">action(s)</div></div>");
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1") + "><div class=" + Q("ax-stat-label") + ">Approvals</div>");
        sb.AppendFormat("<div class=" + Q("ax-stat ax-tone-up") + Attr("style", "font-size:28px") + ">{0}</div></div>", approvals);
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1") + "><div class=" + Q("ax-stat-label") + ">Denials</div>");
        sb.AppendFormat("<div class=" + Q("ax-stat ax-tone-down") + Attr("style", "font-size:28px") + ">{0}</div></div>", denials);
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1;display:flex;flex-direction:column;justify-content:center") + "><div class=" + Q("ax-stat-label") + ">Chain</div>");
        sb.Append(chainBadge).Append("</div></div>");

        var perDay = new int[days];
        foreach (var r in inWindow) { int idx = (DateTime.UtcNow.Date - r.TsUtc.ToLocalTime().Date).Days; if (idx >= 0 && idx < days) perDay[days - 1 - idx]++; }
        int peak = Math.Max(1, perDay.Max());
        sb.Append("<p" + Attr("style", "font-size:12px;color:var(--text-muted);margin:0 0 4px") + "><span class=" + Q("ax-spark") + ">");
        foreach (int c in perDay) sb.Append("<i" + Attr("style", "--v:" + (c * 100 / peak)) + "></i>");
        sb.AppendFormat("</span> <span" + Attr("style", "font-size:11px;color:var(--text-muted)") + ">actions / day &middot; last {0} day(s) &middot; all logged locally</span></p>", days);

        if (inWindow.Count == 0)
        {
            sb.Append("<p" + Attr("style", "color:var(--text-muted);font-size:13px;margin-top:16px") + ">Nothing logged in this window yet.</p>");
            return sb.ToString();
        }

        foreach (var grp in inWindow.GroupBy(r => r.TsUtc.ToLocalTime().Date).OrderByDescending(g => g.Key))
        {
            sb.AppendFormat("<div class=" + Q("ax-section") + Attr("style", "margin-top:20px") + "><div class=" + Q("ax-section-label") + ">{0}</div></div>",
                Enc(grp.Key.ToString("dddd, MMM d", CultureInfo.CurrentCulture)));
            sb.Append("<div class=" + Q("ax-timeline") + ">");
            foreach (var r in grp.OrderByDescending(r => r.TsUtc))
            {
                string time = r.TsUtc.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
                string outcomeBadge = IsDestructive(r)
                    ? "<span class=" + Q("ax-badge ax-err") + Attr("style", "margin-bottom:0;margin-left:auto;align-self:center") + ">denied</span>"
                    : "<span class=" + Q("ax-badge ax-ok") + Attr("style", "margin-bottom:0;margin-left:auto;align-self:center") + ">ok</span>";
                string result2 = string.IsNullOrWhiteSpace(r.Result) ? string.Empty
                    : " <span class=" + Q("ax-meta") + Attr("style", "padding-top:0") + ">&mdash; " + Enc(Trim(r.Result, 80)) + "</span>";
                sb.Append("<div class=" + Q("ax-tl-item") + "><div" + Attr("style", "display:flex;align-items:baseline;gap:8px") + ">");
                sb.AppendFormat("<div class=" + Q("ax-tl-date") + ">{0}</div>", Enc(time));
                sb.AppendFormat("<p" + Attr("style", "margin:0;font-size:13px;font-weight:600;flex:1") + ">{0}{1}</p>", Enc(FriendlyAction(r.Action)), result2);
                sb.Append(outcomeBadge).Append("</div></div>");
            }
            sb.Append("</div>");
        }
        return sb.ToString();
    }

    /// <summary>
    /// W5 audit-board fix: classifies a row by its RESULT, not the tool NAME — the prior version keyed off
    /// <c>AuditRecord.Action</c> (which for a gated tool is the tool NAME, e.g. "write_file"), so a real
    /// decline rendered GREEN ("ok") because "write_file" contains none of "deny/reject/error/fail". Every
    /// negative outcome this pipeline actually produces (<c>declined</c>, <c>scope_violation</c>,
    /// <c>spend_cap_reached</c>, <c>unknown_tool</c>, <c>error</c>, plus the new <c>confirm.denied</c> row's
    /// free-form "declined" result — see ReasoningOrchestrator) is caught here; everything else
    /// (<c>ok</c>, <c>dispatched</c>, <c>confirm.granted</c>'s "approved" result) renders as an approval.
    /// </summary>
    private static bool IsDestructive(AuditRecord r)
    {
        // The confirm.granted/confirm.denied rows carry the (possibly server-controlled) TOOL NAME inside
        // their free-form Result ("{tool} approved in {ms}ms"), so a tool named e.g. "server_cancel_order"
        // must NOT be substring-misread as "denied". Classify these by their authoritative Action instead.
        if (string.Equals(r.Action, "confirm.granted", StringComparison.Ordinal)) return false;
        if (string.Equals(r.Action, "confirm.denied", StringComparison.Ordinal)) return true;
        return IsDestructiveResult(r.Result);
    }

    private static bool IsDestructiveResult(string result) =>
        result.Contains("declined", StringComparison.OrdinalIgnoreCase) ||
        result.Contains("denied",   StringComparison.OrdinalIgnoreCase) ||
        result.Contains("deny",     StringComparison.OrdinalIgnoreCase) ||
        result.Contains("reject",   StringComparison.OrdinalIgnoreCase) ||
        result.Contains("cancel",   StringComparison.OrdinalIgnoreCase) ||
        result.Contains("scope_violation",   StringComparison.OrdinalIgnoreCase) ||
        result.Contains("spend_cap_reached", StringComparison.OrdinalIgnoreCase) ||
        result.Contains("unknown_tool",      StringComparison.OrdinalIgnoreCase) ||
        result.Contains("error", StringComparison.OrdinalIgnoreCase) ||
        result.Contains("fail",  StringComparison.OrdinalIgnoreCase);

    internal static string FriendlyAction(string action) => action switch
    {
        "write_file"          => "Wrote a file",
        "create_file"         => "Created a file",
        "create_directory"    => "Created a folder",
        "move_file"           => "Moved a file",
        "rename_file"         => "Renamed a file",
        "copy_file"           => "Copied a file",
        "delete_file"         => "Deleted a file (to the Recycle Bin)",
        "launch_app"          => "Launched an app",
        "close_app"           => "Closed an app",
        "close_window"        => "Closed a window",
        "run_powershell"      => "Ran a PowerShell script (you approved it)",
        "set_clipboard" or "write_clipboard" => "Set the clipboard",
        "click_element"       => "Clicked something on screen",
        "type_text"           => "Typed on screen",
        "build_completed"     => "Finished a background build",
        "skill.create"  or "skill_create"  => "Wrote itself a new skill",
        "skill.update"  or "skill_update"  => "Updated one of its skills",
        "skill.delete"  or "skill_delete"  => "Removed a skill",
        "reminder.set"        => "Set a reminder",
        "reminder.cancel"     => "Cancelled a reminder",
        "watcher.set"         => "Started watching for something",
        "watcher.cancel"      => "Stopped a watcher",
        "memory.remember" or "remember_fact" => "Remembered a fact",
        "memory.forget"   or "forget_facts"  => "Forgot a fact",
        "confirm.granted" => "Approved a confirmation",
        "confirm.denied"  => "Denied a confirmation",
        "undo_last_file_write" => "Undid a file write",
        _ => Humanize(action),
    };

    private static string Humanize(string action)
    {
        string s = action.Replace('.', ' ').Replace('_', ' ').Trim();
        return s.Length == 0 ? "Did something" : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];
    }

    /// <summary>Back-compat overload (no metered-ledger breakdown) — kept for existing callers/tests.</summary>
    public static string Build_Spending(decimal today, decimal cap, IReadOnlyList<AuditRecord> rows) =>
        Build_Spending(today, cap, rows, Array.Empty<SpendLedgerEntry>(), Array.Empty<SpendLedgerEntry>());

    /// <param name="today">Today's UTC-day total from <see cref="Axon.Safety.SpendLimiter.SpentTodayAsync"/>.</param>
    /// <param name="cap">The daily cap in USD.</param>
    /// <param name="rows">Recent audit rows (for the existing action-count breakdown + background-build subscription usage).</param>
    /// <param name="ledgerToday">
    /// W4 real cost accounting: metered <c>spend_ledger</c> rows for TODAY (UTC) from
    /// <see cref="Axon.Safety.SpendLimiter.QueryLedgerAsync"/> — feeds the per-feature/per-model breakdown.
    /// Empty ⇒ that section is omitted (e.g. before any model call has been metered).
    /// </param>
    /// <param name="ledger7Day">Same shape, for the trailing 7 days (UTC, inclusive of today) — feeds the 7-day total line.</param>
    public static string Build_Spending(
        decimal today, decimal cap, IReadOnlyList<AuditRecord> rows,
        IReadOnlyList<SpendLedgerEntry> ledgerToday, IReadOnlyList<SpendLedgerEntry> ledger7Day)
    {
        int pct = cap > 0 ? (int)Math.Clamp(today / cap * 100m, 0, 100) : 0;
        decimal buildUsd  = rows.Where(r => r.Action == "build_completed").Sum(ParseSubscriptionUsage);
        decimal remaining = Math.Max(0m, cap - today);
        bool nearCap = cap > 0 && pct >= 80;
        string spendToneClass = nearCap ? "ax-stat ax-tone-down" : (pct >= 50 ? "ax-stat ax-tone-up" : "ax-stat");

        var sb = new StringBuilder();
        string stripStyle = "display:flex;gap:0;background:var(--bg-surface);border:1px solid var(--border-subtle);border-radius:var(--radius-md);margin-bottom:20px;overflow:hidden";
        sb.Append("<div class=" + Q("ax-section-strip") + Attr("style", stripStyle) + ">");
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1") + "><div class=" + Q("ax-stat-label") + ">Spent today</div>");
        sb.AppendFormat("<div class=" + Q(spendToneClass) + ">${0}</div></div>", today.ToString("0.00", CultureInfo.InvariantCulture));
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1") + "><div class=" + Q("ax-stat-label") + ">Daily cap</div>");
        sb.AppendFormat("<div class=" + Q("ax-stat") + ">${0}</div></div>", cap.ToString("0.00", CultureInfo.InvariantCulture));
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1") + "><div class=" + Q("ax-stat-label") + ">Cap remaining</div>");
        sb.AppendFormat("<div class=" + Q("ax-stat ax-tone-up") + ">${0}</div></div>", remaining.ToString("0.00", CultureInfo.InvariantCulture));
        sb.Append("<div class=" + Q("ax-stat-cell") + Attr("style", "flex:1") + "><div class=" + Q("ax-stat-label") + ">Background builds</div>");
        sb.AppendFormat("<div class=" + Q("ax-stat") + ">${0}</div>", buildUsd.ToString("0.00", CultureInfo.InvariantCulture));
        sb.Append("<div class=" + Q("ax-meta") + Attr("style", "padding-top:4px") + ">subscription, not metered</div></div></div>");

        sb.AppendFormat("<div" + Attr("style", "margin-bottom:16px") + "><div class=" + Q("ax-rating") + Attr("style", "margin:8px 0 4px") + "><span class=" + Q("ax-rating-bar") + Attr("style", "--v:{0}") + "></span></div><p" + Attr("style", "font-size:11px;color:var(--text-muted);margin:0") + ">{0}% of daily cap used</p></div>", pct);

        if (nearCap)
        {
            sb.Append("<div" + Attr("style", "margin-bottom:16px") + "><span class=" + Q("ax-badge ax-warn") + ">Near cap</span>");
            sb.AppendFormat(" <span" + Attr("style", "font-size:12px;color:var(--text-secondary)") + ">You have ${0} remaining today.</span></div>", remaining.ToString("0.00", CultureInfo.InvariantCulture));
        }

        var toolSpend = rows.Where(r => r.Action != "build_completed").GroupBy(r => r.Action)
            .Select(g => (action: g.Key, count: g.Count()))
            .OrderByDescending(x => x.count).Take(15).ToList();
        if (toolSpend.Count > 0)
        {
            sb.Append("<div class=" + Q("ax-section") + "><div class=" + Q("ax-section-label") + ">Action breakdown</div></div>");
            sb.Append("<table class=" + Q("ax-table") + Attr("style", "margin-bottom:16px") + "><thead><tr><th>Action</th><th class=" + Q("num") + ">Count</th></tr></thead><tbody>");
            foreach (var (action, count) in toolSpend)
                sb.AppendFormat("<tr><td>{0}</td><td class=" + Q("num") + ">{1}</td></tr>", Enc(FriendlyAction(action)), count);
            sb.Append("</tbody></table>");
        }

        // W4 real cost accounting: per-feature / per-model USD breakdown from the metered spend_ledger, plus
        // a 7-day rollup. Omitted entirely when the caller passes no ledger rows (back-compat overload, or a
        // fresh install with nothing metered yet) so the board degrades gracefully instead of showing zeros.
        if (ledgerToday.Count > 0)
        {
            sb.Append("<div class=" + Q("ax-section") + "><div class=" + Q("ax-section-label") + ">Metered spend today &middot; by feature</div></div>");
            sb.Append("<table class=" + Q("ax-table") + Attr("style", "margin-bottom:16px") + "><thead><tr><th>Feature</th><th class=" + Q("num") + ">Calls</th><th class=" + Q("num") + ">USD</th></tr></thead><tbody>");
            foreach (var g in ledgerToday.GroupBy(r => r.Feature).OrderByDescending(g => g.Sum(r => r.Usd)))
                sb.AppendFormat("<tr><td>{0}</td><td class=" + Q("num") + ">{1}</td><td class=" + Q("num") + ">${2}</td></tr>",
                    Enc(g.Key), g.Count(), g.Sum(r => r.Usd).ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append("</tbody></table>");

            sb.Append("<div class=" + Q("ax-section") + "><div class=" + Q("ax-section-label") + ">Metered spend today &middot; by model</div></div>");
            sb.Append("<table class=" + Q("ax-table") + Attr("style", "margin-bottom:16px") + "><thead><tr><th>Model</th><th class=" + Q("num") + ">Calls</th><th class=" + Q("num") + ">USD</th></tr></thead><tbody>");
            foreach (var g in ledgerToday.GroupBy(r => r.Model).OrderByDescending(g => g.Sum(r => r.Usd)))
                sb.AppendFormat("<tr><td>{0}</td><td class=" + Q("num") + ">{1}</td><td class=" + Q("num") + ">${2}</td></tr>",
                    Enc(g.Key), g.Count(), g.Sum(r => r.Usd).ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append("</tbody></table>");
        }

        if (ledger7Day.Count > 0)
        {
            decimal total7 = ledger7Day.Sum(r => r.Usd);
            sb.Append("<div class=" + Q("ax-section") + "><div class=" + Q("ax-section-label") + ">Last 7 days (metered)</div></div>");
            sb.AppendFormat("<p" + Attr("style", "font-size:12px;color:var(--text-secondary);margin:0 0 16px") + ">${0} total across {1} metered call(s).</p>",
                total7.ToString("0.00", CultureInfo.InvariantCulture), ledger7Day.Count);
        }

        sb.Append("<p" + Attr("style", "font-size:12px;color:var(--text-muted);margin:0") + ">This is the spend Axon tracks against your cap -- skill creation and any money-spending action. All logged locally.</p>");
        return sb.ToString();
    }

    private static readonly Regex SubUsage = new Regex(@"subscription-usage~\$?([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static decimal ParseSubscriptionUsage(AuditRecord r) { Match m = SubUsage.Match(r.Result ?? string.Empty); return m.Success && decimal.TryParse(m.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal v) ? v : 0m; }

    public static string Build_Skills(IReadOnlyList<SkillRecord> skills)
    {
        if (skills.Count == 0)
            return "<p" + Attr("style", "color:var(--text-muted);font-size:13px") + ">No custom skills yet. Ask me to learn one.</p>";
        var sb = new StringBuilder();
        sb.Append("<div class=" + Q("ax-section") + "><div class=" + Q("ax-section-label") + ">Custom skills</div></div>");
        sb.Append("<div" + Attr("style", "border:1px solid var(--border-subtle);border-radius:var(--radius-md);overflow:hidden") + ">");
        bool first = true;
        foreach (var s in skills.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!first) sb.Append("<div" + Attr("style", "border-top:1px solid var(--border-subtle)") + "></div>");
            first = false;
            string tierBadge = s.Scope.SpendsMoney
                ? "<span class=" + Q("ax-badge ax-warn") + Attr("style", "margin-bottom:0") + ">spends money</span>"
                : "<span class=" + Q("ax-badge") + Attr("style", "margin-bottom:0") + ">skill v" + s.Version + "</span>";
            sb.Append("<div" + Attr("style", "display:flex;align-items:center;gap:12px;padding:12px 16px") + ">");
            sb.Append("<div" + Attr("style", "flex:1;min-width:0") + ">");
            sb.AppendFormat("<div" + Attr("style", "font-size:13px;font-weight:600;font-family:var(--font-mono);color:var(--text-primary)") + ">{0}</div>", Enc(s.Name));
            sb.AppendFormat("<div" + Attr("style", "font-size:12px;color:var(--text-secondary);margin-top:2px") + ">{0}</div>", Enc(s.Description));
            var perms = new List<string>();
            foreach ((string label, string value) in ScopeFields(s.Scope)) perms.Add(Enc(label) + ": " + Enc(value));
            sb.AppendFormat("<div" + Attr("style", "font-size:11px;color:var(--text-muted);margin-top:4px") + ">{0}</div>", string.Join(" &middot; ", perms));
            sb.Append("</div>").Append(tierBadge).Append("</div>");
        }
        sb.Append("</div>");
        return sb.ToString();
    }

    internal static IEnumerable<(string Label, string Value)> ScopeFields(CapabilityScope scope)
    {
        yield return ("Money",   scope.SpendsMoney        ? "May spend money"               : "Spends nothing");
        yield return ("Writes",  scope.FsWrite.Count > 0  ? string.Join(", ", scope.FsWrite) : "No files");
        yield return ("Reads",   scope.FsRead.Count > 0   ? string.Join(", ", scope.FsRead)  : "No files");
        yield return ("Network", scope.NetHosts.Count > 0 ? string.Join(", ", scope.NetHosts): "None");
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "...";
}