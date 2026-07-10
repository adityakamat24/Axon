namespace Axon.Core;

/// <summary>
/// How ready a capability (or capability GROUP — e.g. "Spotify", "Meetings", one MCP server) is to actually
/// run right now (workstream W10 — "stop over-claiming"). Computed LIVE every time the capabilities board
/// renders (never cached), so a mid-session Spotify connect, a finished model download, or an MCP server that
/// just crashed is reflected without an app restart.
/// </summary>
public enum CapabilityReadiness
{
    /// <summary>Fully usable right now — no setup, no flag, no gate standing in the way.</summary>
    Ready,

    /// <summary>Registered/reachable but needs a one-time user action (connect an account, add a key, download
    /// a model) before it actually works.</summary>
    NeedsSetup,

    /// <summary>Off by a settings flag the user can flip back on.</summary>
    Disabled,

    /// <summary>Registered but currently running in a reduced/partial mode (e.g. a crashed or still-connecting
    /// MCP server) — not a clean "off", not fully working either.</summary>
    Degraded,

    /// <summary>Parked by design — not offered as a normal toggle at all (e.g. vision actuation, pending a
    /// security review). Distinct from <see cref="Disabled"/> so the board never implies a one-click fix that
    /// doesn't exist yet.</summary>
    Unavailable,

    /// <summary>Refused by the §12 audit-chain readiness gate (dangerous tools stay off because the audit log
    /// failed to verify at startup) — nothing the user can click fixes this; it needs investigation.</summary>
    SafetyBlocked,
}

/// <summary>What tapping a capability's remediation chip should do. Purely a ROUTING tag — the chip's actual
/// click handler lives in App.xaml.cs (see CapabilityRemediationToken) and maps each kind onto an existing,
/// zero-LLM action (ConnectSpotify(), OpenSettingsWindow(), a model download, ...).</summary>
public enum CapabilityRemediation
{
    /// <summary>No action makes sense (e.g. <see cref="CapabilityReadiness.Unavailable"/> or
    /// <see cref="CapabilityReadiness.SafetyBlocked"/>) — no chip is rendered.</summary>
    None,

    /// <summary>Open Settings (optionally scrolled/focused near <see cref="CapabilityReadinessInfo.RemediationTarget"/>).</summary>
    OpenSettingsSection,

    /// <summary>Start the one-time Spotify PKCE connect flow.</summary>
    ConnectSpotify,

    /// <summary>Trigger a one-time local model download (e.g. the on-device speech model).</summary>
    DownloadModel,

    /// <summary>Flip a settings flag on (opens Settings so the user can do it themselves with full context).</summary>
    EnableInSettings,

    /// <summary>Add an API key (opens Settings to the relevant key field).</summary>
    AddKey,
}

/// <summary>
/// One capability (or capability group)'s LIVE readiness: an honest one-line reason plus what the user can do
/// about it, if anything. Pure data — computed by <c>CapabilityReadinessService</c> (Axon.App), rendered by
/// <c>CapabilitiesBoard</c> (Axon.App). Deliberately a SIDE-TABLE keyed by tool name (never a field bolted onto
/// <see cref="ToolDescriptor"/>) — a connection-state flip must never perturb the tools+system prompt-cache key.
/// </summary>
public sealed record CapabilityReadinessInfo(
    CapabilityReadiness State,
    string Reason,
    CapabilityRemediation Remediation = CapabilityRemediation.None,
    string RemediationTarget = "")
{
    /// <summary>The common case: no setup needed, nothing to explain.</summary>
    public static readonly CapabilityReadinessInfo Ready = new(CapabilityReadiness.Ready, "Ready.");
}
