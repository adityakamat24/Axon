using System.Text.Json;

namespace Axon.Core;

/// <summary>
/// Optional refinement of the §12 confirmation gate (W5 — informed confirmations): a tool that can render
/// an EXACT, human-readable account of what THIS invocation will do — richer than the static
/// <see cref="ToolDescriptor.Description"/> every confirmation fell back to before. The orchestrator asks
/// for this AFTER deciding confirmation is required (see <see cref="IConditionalConfirmation"/>) and, when a
/// non-blank string comes back, uses it as <c>ConfirmationRequest.Detail</c> in place of the static
/// description — so "Allow write_file?" becomes "This OVERWRITES the existing file at
/// 'C:\Users\...\notes.txt' — a backup will be kept and can be restored with undo_last_file_write." instead
/// of the generic tool blurb.
///
/// <para>The email-send incident this exists to fix: a confirmation dialog that shows only the tool's
/// static description tells the human neither the exact recipient/content NOR whether the action fires
/// immediately or on a delay — "sends a calendar invite" gave no hint the send happens NOW even though the
/// user asked for Friday. Implementations should name the concrete target (path/recipient/literal text/byte
/// count) AND the timing/reversibility ("This SENDS the email now." / "This overwrites an existing file — a
/// backup will be kept.").</para>
///
/// <para>Purely advisory: a tool that does not implement this interface, or whose call throws or returns
/// null/blank, falls back to the exact static <see cref="ToolDescriptor.Description"/> exactly as before —
/// this can only make a confirmation MORE informative, never less. Implementations must be tolerant of
/// malformed input and must not perform any side effect or irreversible action (the call may run even for
/// an invocation that is ultimately denied) — mirrors the same read-only discipline as
/// <see cref="IConditionalConfirmation.RequiresConfirmationAsync"/>.</para>
/// </summary>
public interface IConfirmationDetailProvider
{
    /// <summary>
    /// Returns the exact human-readable confirmation detail for THIS invocation, or null/blank to fall back
    /// to the static <see cref="ToolDescriptor.Description"/>. Read-only; must not execute the action, touch
    /// external state, or throw for merely malformed input (return null instead).
    /// </summary>
    Task<string?> DescribeConfirmationAsync(JsonElement input, CancellationToken ct = default);
}

/// <summary>
/// Optional refinement of the §12 confirmation gate (W5): lets a tool remember that a human has approved AT
/// LEAST ONE confirmed call of it during this process, so a later per-invocation confirmation decision
/// (<see cref="IConditionalConfirmation.RequiresConfirmationAsync"/>) can relax for genuinely low-risk
/// repeats — e.g. an MCP tool a server hinted read-only skips its dialog only AFTER a human has actually
/// seen and approved its first real call, never on the hint alone (a server-supplied <c>readOnlyHint</c>
/// must not suppress confirmation by itself).
///
/// <para>The orchestrator calls <see cref="MarkApproved"/> ONLY after the confirmation gate resolves
/// APPROVED for this exact tool, on its OWN async flow — mirrors
/// <see cref="ISessionTrustable.GrantSessionTrust"/> — never on a decline, and never for a call that skipped
/// confirmation entirely (nothing to remember). A tool that does not implement this interface is
/// unaffected — its <see cref="IConditionalConfirmation"/> decision (if any) never softens over time.</para>
/// </summary>
public interface IApprovalMemory
{
    /// <summary>
    /// Records that a human approved THIS invocation's confirmation. Expected to be cheap and side-effect
    /// free beyond the memory itself; must be tolerant of malformed/unresolved input (no-op rather than
    /// throw).
    /// </summary>
    void MarkApproved(JsonElement input);
}
