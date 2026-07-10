using Axon.Core;
using Axon.Mcp;

namespace Axon;

/// <summary>
/// Computes LIVE <see cref="CapabilityReadinessInfo"/> per tool name — a side-table, never a field on
/// <see cref="ToolDescriptor"/> (see that record's remarks: perturbing the descriptor would perturb the
/// tools+system prompt-cache key every time a connection state flips). Re-run on every capabilities-board
/// render (<see cref="Compute"/> is cheap: settings reads + a couple of static file-exists / dictionary
/// lookups — no I/O beyond that), so a mid-session Spotify connect, a finished model download, or an MCP
/// server that just crashed or came back is reflected without an app restart.
///
/// <para>Classification is by TOOL NAME PREFIX/EXACT-MATCH against the naming conventions already fixed
/// elsewhere in the codebase (spotify_*, meeting*, set_watcher/list_watchers/cancel_watcher, delegate_build,
/// ui_* for tier-4 UIA actuation, click_element/scroll for tier-5 vision actuation, create_skill,
/// run_powershell, web_search/read_url, mcp_&lt;server&gt;_&lt;tool&gt; for the MCP bridge). Anything that
/// doesn't match a known group is a CORE LOCAL feature (memory, reminders, tasks, clipboard, recall, notes,
/// snippets, dictation, FastPath, perception, ...) and is always <see cref="CapabilityReadiness.Ready"/> — the
/// product's "it just works, no cloud, no key" floor.</para>
/// </summary>
internal static class CapabilityReadinessService
{
    private static readonly IReadOnlyDictionary<string, CapabilityReadinessInfo> Empty =
        new Dictionary<string, CapabilityReadinessInfo>(0);

    /// <summary>
    /// Builds the full per-tool readiness lookup for every descriptor currently in the registry.
    /// </summary>
    /// <param name="tools">The live tool descriptors (e.g. <c>ToolRegistry.Descriptors</c>).</param>
    /// <param name="settings">The live app settings.</param>
    /// <param name="safetyReady">The §12 audit-chain readiness gate (<c>SafetyReadiness.DangerousToolsEnabled</c>)
    /// — dangerous-tool groups (delegated builds, computer-use, skills, code execution) report
    /// <see cref="CapabilityReadiness.SafetyBlocked"/> when this is false, regardless of their own flag.</param>
    /// <param name="mcpServerStates">Every configured MCP server's name + live <see cref="McpConnState"/>
    /// (e.g. from <c>McpHost.Servers</c> + <c>McpHost.GetStatus</c>). Empty when MCP is off or unconfigured.</param>
    /// <param name="localSttModelInstalled">Returns true once the on-device speech model (Parakeet) has been
    /// downloaded — injected so this stays pure/offline-testable rather than reaching into Axon.Perception's
    /// static file-exists check directly.</param>
    public static IReadOnlyDictionary<string, CapabilityReadinessInfo> Compute(
        IReadOnlyList<ToolDescriptor> tools,
        AppSettings settings,
        bool safetyReady,
        IReadOnlyList<(string ServerName, McpConnState State)> mcpServerStates,
        Func<bool> localSttModelInstalled)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(mcpServerStates);
        ArgumentNullException.ThrowIfNull(localSttModelInstalled);

        if (tools.Count == 0) return Empty;
        var map = new Dictionary<string, CapabilityReadinessInfo>(tools.Count, StringComparer.Ordinal);
        foreach (var t in tools)
            map[t.Name] = ReadinessForTool(t.Name, settings, safetyReady, mcpServerStates, localSttModelInstalled);
        return map;
    }

    /// <summary>PURE per-tool dispatch — classify by name, then delegate to the owning group's readiness rule.</summary>
    internal static CapabilityReadinessInfo ReadinessForTool(
        string toolName,
        AppSettings settings,
        bool safetyReady,
        IReadOnlyList<(string ServerName, McpConnState State)> mcpServerStates,
        Func<bool> localSttModelInstalled)
    {
        if (toolName.StartsWith("spotify_", StringComparison.Ordinal))
            return SpotifyReadiness(settings);

        if (toolName.StartsWith("meeting", StringComparison.Ordinal)) // meeting_start/stop/live/recall/brief, meetings_purge
            return MeetingsReadiness(settings, localSttModelInstalled);

        if (toolName is "set_watcher" or "list_watchers" or "cancel_watcher")
            return WatchersReadiness(settings);

        if (toolName == "delegate_build")
            return GatedFeatureReadiness(settings.EnableDelegatedBuilds, safetyReady, "Delegated builds",
                "hands \"build me X\" to an autonomous, confined coding agent — high blast radius, opt-in.");

        if (toolName is "click_element" or "scroll") // tier-5 VISION actuation (type_text/press_key are shared with the always-on TYPE-FOR-ME group below)
            return VisionActuationReadiness(settings, safetyReady);

        if (toolName.StartsWith("ui_", StringComparison.Ordinal)) // tier-4 UIA actuation (ui_click/ui_set_text/ui_toggle/ui_select/ui_invoke_menu)
            return GatedFeatureReadiness(settings.EnableComputerUse, safetyReady, "Computer use",
                "clicks/types/toggles real app controls via Windows UI Automation — pending a security review, opt-in.");

        if (toolName == "create_skill")
            return GatedFeatureReadiness(settings.EnableSkills, safetyReady, "Self-extending skills",
                "writes and persists new tools on the fly.");

        if (toolName == "run_powershell")
            return GatedFeatureReadiness(settings.EnableCodeExecution, safetyReady, "Run PowerShell",
                "runs a generated script in your live session — high blast radius, opt-in.");

        if (toolName is "web_search" or "read_url")
            return settings.EnableWeb
                ? CapabilityReadinessInfo.Ready
                : new CapabilityReadinessInfo(CapabilityReadiness.Disabled, "web search is off in Settings.",
                    CapabilityRemediation.EnableInSettings, "Web search");

        if (toolName.StartsWith("mcp_", StringComparison.Ordinal))
            return McpToolReadiness(toolName, mcpServerStates);

        return CapabilityReadinessInfo.Ready; // core local feature — no cloud, no key, always on
    }

    // ── Spotify ──────────────────────────────────────────────────────────────────────────────────────
    // The 7 spotify_* tools register unconditionally (no settings gate today) — readiness is entirely about
    // whether the account is actually CONNECTED (a refresh token on file), never about tool registration.
    internal static CapabilityReadinessInfo SpotifyReadiness(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.SpotifyRefreshToken)
            ? new CapabilityReadinessInfo(CapabilityReadiness.NeedsSetup,
                "Spotify isn't connected yet.", CapabilityRemediation.ConnectSpotify, "Spotify")
            : CapabilityReadinessInfo.Ready;

    // ── Meetings (STT-dependent) ─────────────────────────────────────────────────────────────────────
    // Windows built-in speech needs no download and no key, so it counts as available outright (task-verified).
    internal static CapabilityReadinessInfo MeetingsReadiness(AppSettings settings, Func<bool> localSttModelInstalled)
    {
        string provider = (settings.SttProvider ?? "local").Trim().ToLowerInvariant();
        return provider switch
        {
            "windows" => CapabilityReadinessInfo.Ready,
            "assemblyai" => string.IsNullOrWhiteSpace(settings.AssemblyAiApiKey)
                ? new CapabilityReadinessInfo(CapabilityReadiness.NeedsSetup,
                    "meeting transcription needs an AssemblyAI key.", CapabilityRemediation.AddKey, "AssemblyAI")
                : CapabilityReadinessInfo.Ready,
            _ => localSttModelInstalled() // "local" (default) — on-device Parakeet model
                ? CapabilityReadinessInfo.Ready
                : new CapabilityReadinessInfo(CapabilityReadiness.NeedsSetup,
                    "the on-device speech model hasn't downloaded yet (~640 MB, one-time).",
                    CapabilityRemediation.DownloadModel, "local-stt"),
        };
    }

    // ── Watchers ─────────────────────────────────────────────────────────────────────────────────────
    internal static CapabilityReadinessInfo WatchersReadiness(AppSettings settings) =>
        settings.EnableWatchers
            ? CapabilityReadinessInfo.Ready
            : new CapabilityReadinessInfo(CapabilityReadiness.Disabled,
                "watchers are off in Settings.", CapabilityRemediation.EnableInSettings, "Watchers");

    // ── Vision actuation (tier-5) — parked by design, not a normal user-facing toggle ──────────────────
    internal static CapabilityReadinessInfo VisionActuationReadiness(AppSettings settings, bool safetyReady)
    {
        if (!settings.EnableVisionActuation)
            return new CapabilityReadinessInfo(CapabilityReadiness.Unavailable,
                "grounded screen click/type is parked pending a reliability pass — look_at_screen (read-only) stays on.");
        if (!safetyReady)
            return new CapabilityReadinessInfo(CapabilityReadiness.SafetyBlocked,
                "vision actuation is refused — the audit chain failed verification at startup (SAFE MODE).");
        return CapabilityReadinessInfo.Ready;
    }

    // ── Shared shape for settings-flag + §12-chainOk gated groups (delegated builds / computer-use / skills / code exec) ──
    private static CapabilityReadinessInfo GatedFeatureReadiness(
        bool enabledFlag, bool safetyReady, string label, string offReason)
    {
        if (!enabledFlag)
            return new CapabilityReadinessInfo(CapabilityReadiness.Disabled,
                $"{label} is off in Settings — {offReason}", CapabilityRemediation.EnableInSettings, label);
        if (!safetyReady)
            return new CapabilityReadinessInfo(CapabilityReadiness.SafetyBlocked,
                $"{label} is refused — the audit chain failed verification at startup (SAFE MODE).");
        return CapabilityReadinessInfo.Ready;
    }

    // ── MCP bridge ───────────────────────────────────────────────────────────────────────────────────
    // Tool names follow McpToolBridge's fixed convention: "mcp_<sanitized-server>_<sanitized-tool>". We
    // reverse-match by longest sanitized-server-name prefix rather than reaching into Axon.Mcp internals
    // (McpToolBridge.Sanitize is internal to that assembly) — good enough for a live, best-effort board read;
    // an unmatched mcp_ tool degrades honestly rather than ever claiming a false Ready.
    internal static CapabilityReadinessInfo McpToolReadiness(
        string toolName, IReadOnlyList<(string ServerName, McpConnState State)> servers)
    {
        string? bestServer = null;
        McpConnState bestState = McpConnState.Unknown;
        int bestPrefixLen = -1;
        foreach (var (name, state) in servers)
        {
            string prefix = "mcp_" + SanitizeForPrefixMatch(name) + "_";
            if (prefix.Length > bestPrefixLen && toolName.StartsWith(prefix, StringComparison.Ordinal))
            {
                bestServer = name;
                bestState = state;
                bestPrefixLen = prefix.Length;
            }
        }

        if (bestServer is null)
            return new CapabilityReadinessInfo(CapabilityReadiness.Degraded,
                "this MCP tool's owning server isn't in the current config.",
                CapabilityRemediation.OpenSettingsSection, "MCP");

        return bestState switch
        {
            McpConnState.Connected => CapabilityReadinessInfo.Ready,
            McpConnState.NeedsSignIn => new CapabilityReadinessInfo(CapabilityReadiness.NeedsSetup,
                $"'{bestServer}' needs sign-in.", CapabilityRemediation.OpenSettingsSection, "MCP"),
            McpConnState.NotConnected => new CapabilityReadinessInfo(CapabilityReadiness.NeedsSetup,
                $"'{bestServer}' hasn't connected yet.", CapabilityRemediation.OpenSettingsSection, "MCP"),
            McpConnState.Crashed => new CapabilityReadinessInfo(CapabilityReadiness.Degraded,
                $"'{bestServer}' crashed — reconnect from Settings.", CapabilityRemediation.OpenSettingsSection, "MCP"),
            McpConnState.Disabled => new CapabilityReadinessInfo(CapabilityReadiness.Disabled,
                $"'{bestServer}' is disabled.", CapabilityRemediation.EnableInSettings, "MCP"),
            _ => new CapabilityReadinessInfo(CapabilityReadiness.Degraded,
                $"'{bestServer}' status is unknown.", CapabilityRemediation.OpenSettingsSection, "MCP"),
        };
    }

    /// <summary>Minimal mirror of McpToolBridge.Sanitize (non-alnum → '_', collapsed, letter-led) — only needs
    /// to be good enough for prefix matching against tool names this same convention already produced.</summary>
    private static string SanitizeForPrefixMatch(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        bool lastUnderscore = false;
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c)) { sb.Append(c); lastUnderscore = false; }
            else if (!lastUnderscore) { sb.Append('_'); lastUnderscore = true; }
        }
        if (sb.Length == 0) sb.Append('a');
        if (!char.IsLetter(sb[0])) sb.Insert(0, 'a');
        return sb.ToString();
    }
}

/// <summary>
/// Encodes/decodes a capability remediation action as the sentinel text carried in a capabilities-board chip's
/// <c>data-ask</c> attribute — the ONLY click-to-ask channel the canvas exposes (see CanvasTemplate.cs). App's
/// <c>AskRequested</c> handler decodes it FIRST, before falling through to a normal (paid) LLM turn, so tapping
/// "Connect Spotify" / "Open Settings" / "Download model" is instant and $0 — never a model call.
/// </summary>
internal static class CapabilityRemediationToken
{
    private const string Prefix = "axon-remediate:";

    /// <summary>Builds the sentinel text for a chip's data-ask attribute.</summary>
    public static string Encode(CapabilityRemediation kind, string target) =>
        Prefix + kind + ":" + (target ?? string.Empty);

    /// <summary>
    /// Tries to decode a data-ask string back into a remediation action. Returns false (leaving
    /// <paramref name="kind"/> = <see cref="CapabilityRemediation.None"/>) for any ordinary ask text, so a
    /// normal chip/typed question always falls through unchanged to the regular LLM turn.
    /// </summary>
    public static bool TryParse(string? askText, out CapabilityRemediation kind, out string target)
    {
        kind = CapabilityRemediation.None;
        target = string.Empty;
        if (string.IsNullOrEmpty(askText) || !askText.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        string rest = askText.Substring(Prefix.Length);
        int sep = rest.IndexOf(':');
        string kindPart = sep >= 0 ? rest[..sep] : rest;
        target = sep >= 0 ? rest[(sep + 1)..] : string.Empty;

        if (!Enum.TryParse(kindPart, ignoreCase: false, out CapabilityRemediation parsed) || parsed == CapabilityRemediation.None)
            return false;
        kind = parsed;
        return true;
    }
}
