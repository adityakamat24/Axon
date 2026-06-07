using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axon.Core;

namespace Axon.Memory;

/// <summary>
/// Orchestrates the persistent-memory lifecycle over an <see cref="IMemoryStore"/>, wrapping it in the §12
/// plumbing the raw store doesn't carry:
/// <list type="bullet">
///   <item>every write/delete is recorded in the append-only <see cref="IAuditLog"/> — and the audited hash
///   commits the full provenance <c>{origin, source_ref, content}</c>, not just the content, so the log can
///   later prove whether a stored fact was user-authored or derived;</item>
///   <item><c>forget</c> passes the fail-closed <see cref="IConfirmationGate"/> before deleting anything;</item>
///   <item>a hard <see cref="MaxContentChars"/> cap + conservative (exact, case-insensitive) de-dup at write
///   time keep a "fact" short and the store tidy.</item>
/// </list>
///
/// <para><b>Trust:</b> <see cref="RememberAsync"/> writes <see cref="MemoryOrigin.User"/> only;
/// <see cref="RememberDerivedAsync"/> is the SOLE writer of <see cref="MemoryOrigin.Derived"/> and demands
/// provenance — there is no promote-to-user path. The prompt-block reader (<see cref="GetPinnedUserMemoriesAsync"/>)
/// and the default recall (<see cref="RecallAsync"/> with <see cref="MemoryOrigin.User"/>) only ever see
/// user-origin memory. Stored text is surfaced as DATA, never executed; the real containment for a hostile
/// stored "fact" is the independent §12 action gate, which still fires for any consequential action.</para>
/// </summary>
public sealed class MemoryManager
{
    /// <summary>Hard cap on a single memory's length — a "fact" is a sentence or two, not a document. Bounds both the prompt block and recall.</summary>
    public const int MaxContentChars = 600;

    /// <summary>Default number of memories a recall returns.</summary>
    public const int DefaultRecallLimit = 12;

    /// <summary>Upper bound on how many memories a single <c>forget</c> query can target.</summary>
    public const int MaxForgetCandidates = 100;

    private readonly IMemoryStore _store;
    private readonly IAuditLog _audit;
    private readonly IConfirmationGate _gate;

    public MemoryManager(IMemoryStore store, IAuditLog audit, IConfirmationGate gate)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(gate);
        _store = store;
        _audit = audit;
        _gate = gate;
    }

    /// <summary>
    /// Stores a USER-authored fact (<see cref="MemoryOrigin.User"/>). The user saying "remember…" is the
    /// authorization, so there is no confirmation, but the write is audited. Content is trimmed and hard-capped;
    /// an exact (case-insensitive) duplicate is refreshed in place rather than duplicated. Returns a short
    /// spoken-friendly outcome.
    /// </summary>
    public async Task<string> RememberAsync(string content, bool pinned, CancellationToken ct = default)
    {
        string norm = Normalize(content);
        if (norm.Length == 0)
            return "There was nothing to remember.";

        var now = DateTime.UtcNow;

        // Conservative de-dup: exact, case-insensitive content match among existing USER memories only.
        IReadOnlyList<MemoryRecord> existing = await _store.GetAllAsync(MemoryOrigin.User, ct).ConfigureAwait(false);
        MemoryRecord? dup = null;
        foreach (var m in existing)
        {
            if (string.Equals(m.Content, norm, StringComparison.OrdinalIgnoreCase))
            {
                dup = m;
                break;
            }
        }

        if (dup is not null)
        {
            // Refresh (possibly pin) rather than create a near-duplicate.
            bool newlyPinned = pinned && !dup.Pinned;
            await _store.UpsertAsync(dup with { Pinned = dup.Pinned || pinned, UpdatedUtc = now }, ct).ConfigureAwait(false);
            await AuditAsync("memory.remember", MemoryOrigin.User, sourceRef: "", content: norm,
                            result: newlyPinned ? "updated:pinned" : "updated", ct).ConfigureAwait(false);
            return newlyPinned ? "I already had that — pinned it." : "I already remember that.";
        }

        var record = new MemoryRecord(
            Id: NewId(),
            Content: norm,
            Origin: MemoryOrigin.User,
            SourceRef: "",
            Pinned: pinned,
            CreatedUtc: now,
            UpdatedUtc: now,
            LastRecalledUtc: now,
            RecallCount: 0);
        await _store.UpsertAsync(record, ct).ConfigureAwait(false);
        await AuditAsync("memory.remember", MemoryOrigin.User, sourceRef: "", content: norm, result: "stored", ct)
            .ConfigureAwait(false);
        return "Got it — I'll remember that.";
    }

    /// <summary>
    /// PHASE-3 SEAM (not reachable by any v1 tool): stores a fact DERIVED from untrusted content
    /// (<see cref="MemoryOrigin.Derived"/>), demanding non-empty <paramref name="sourceRef"/> provenance. Such
    /// memory is quarantined — it never enters the prompt block and is only recalled through the untrusted
    /// reader. Returns the new memory id.
    /// </summary>
    public async Task<string> RememberDerivedAsync(string content, string sourceRef, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRef);
        string norm = Normalize(content);
        if (norm.Length == 0)
            throw new ArgumentException("Cannot store an empty derived memory.", nameof(content));

        var now = DateTime.UtcNow;
        var record = new MemoryRecord(
            Id: NewId(),
            Content: norm,
            Origin: MemoryOrigin.Derived,
            SourceRef: sourceRef.Trim(),
            Pinned: false, // derived memory is NEVER pinned (never enters the trusted prompt block)
            CreatedUtc: now,
            UpdatedUtc: now,
            LastRecalledUtc: now,
            RecallCount: 0);
        await _store.UpsertAsync(record, ct).ConfigureAwait(false);
        await AuditAsync("memory.remember_derived", MemoryOrigin.Derived, sourceRef: record.SourceRef,
                        content: norm, result: "stored", ct).ConfigureAwait(false);
        return record.Id;
    }

    /// <summary>
    /// Lexically recalls memories of the given <paramref name="origin"/> for <paramref name="query"/> (or the
    /// most recent if the query is blank), bumping each returned row's recall stats. The v1 tool calls this with
    /// <see cref="MemoryOrigin.User"/>; the derived path (<see cref="MemoryOrigin.Derived"/>) is the Phase-3 seam
    /// and its results MUST be routed through the untrusted reader by the caller.
    /// </summary>
    public async Task<IReadOnlyList<MemoryRecord>> RecallAsync(string? query, int k, MemoryOrigin origin, CancellationToken ct = default)
    {
        if (k <= 0)
            k = DefaultRecallLimit;

        IReadOnlyList<MemoryRecord> hits = await _store.SearchAsync(query ?? "", k, origin, ct).ConfigureAwait(false);
        if (hits.Count > 0)
        {
            var now = DateTime.UtcNow;
            foreach (var m in hits)
            {
                // Bump recall usage only — NOT UpdatedUtc, so pinned ordering (by updated_utc) stays stable.
                await _store.UpsertAsync(m with { LastRecalledUtc = now, RecallCount = m.RecallCount + 1 }, ct)
                    .ConfigureAwait(false);
            }
        }
        return hits;
    }

    /// <summary>
    /// Deletes USER memories matching <paramref name="query"/> — or ALL of them when <paramref name="all"/> is
    /// true (right-to-be-forgotten) — but ONLY after the user approves the fail-closed confirmation gate (the
    /// preview shows the count + first few items). The deletion is audited (committing the content hash of what
    /// was removed). Returns the number deleted (0 if nothing matched or the user declined).
    /// </summary>
    public async Task<int> ForgetAsync(string? query, bool all, CancellationToken ct = default)
    {
        IReadOnlyList<MemoryRecord> candidates = all
            ? await _store.GetAllAsync(MemoryOrigin.User, ct).ConfigureAwait(false)
            : await _store.SearchAsync(query ?? "", MaxForgetCandidates, MemoryOrigin.User, ct).ConfigureAwait(false);

        if (candidates.Count == 0)
            return 0;

        string preview = BuildForgetPreview(candidates);
        var request = new ConfirmationRequest(
            Title: all ? "Forget everything I remember about you?" : $"Forget {candidates.Count} remembered fact(s)?",
            Detail: preview,
            ToolName: "forget_facts",
            ArgsPreview: preview.Length <= 256 ? preview : preview[..256] + "…");

        bool approved = await _gate.RequestAsync(request, ct).ConfigureAwait(false);
        if (!approved)
            return 0; // fail-closed: nothing deleted, no forget audit row

        int removed = await _store.DeleteAsync(candidates.Select(m => m.Id).ToList(), ct).ConfigureAwait(false);
        string joined = string.Join("\n", candidates.Select(m => m.Content));
        await AuditAsync("memory.forget", MemoryOrigin.User, sourceRef: all ? "all" : query ?? "",
                        content: joined, result: $"deleted:{removed}", ct).ConfigureAwait(false);
        return removed;
    }

    /// <summary>The pinned user memories (no recall-stat side effects).</summary>
    public Task<IReadOnlyList<MemoryRecord>> GetPinnedUserMemoriesAsync(int max, CancellationToken ct = default) =>
        _store.GetPinnedAsync(MemoryOrigin.User, max, ct);

    /// <summary>
    /// The user memories that feed the always-on prompt block: every PINNED fact first (identity-level facts can
    /// never be crowded out), then the most recently saved/updated UNPINNED facts filling the remaining slots.
    /// This is what makes "I'll remember that" TRUE across restarts — previously an unpinned fact (e.g. "prefers
    /// temperature in Celsius") was stored faithfully but never surfaced in a later session unless the model
    /// happened to call recall_memory, which it never did unprompted. User-origin only — derived
    /// (untrusted-sourced) memory never qualifies, same as before. No recall-stat side effects.
    /// </summary>
    public async Task<IReadOnlyList<MemoryRecord>> GetPromptMemoriesAsync(int max, CancellationToken ct = default)
    {
        if (max <= 0)
            return Array.Empty<MemoryRecord>();

        IReadOnlyList<MemoryRecord> pinned = await _store.GetPinnedAsync(MemoryOrigin.User, max, ct).ConfigureAwait(false);
        if (pinned.Count >= max)
            return pinned;

        IReadOnlyList<MemoryRecord> all = await _store.GetAllAsync(MemoryOrigin.User, ct).ConfigureAwait(false);
        IEnumerable<MemoryRecord> recentUnpinned = all
            .Where(m => !m.Pinned)
            .OrderByDescending(m => m.UpdatedUtc)
            .Take(max - pinned.Count);
        return pinned.Concat(recentUnpinned).ToList();
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Trim + hard-cap. Conservative on purpose — a "fact" should be short, and a runaway string must not bloat the prompt/recall.</summary>
    private static string Normalize(string? content)
    {
        string trimmed = (content ?? "").Trim();
        return trimmed.Length <= MaxContentChars ? trimmed : trimmed[..MaxContentChars];
    }

    private static string BuildForgetPreview(IReadOnlyList<MemoryRecord> items)
    {
        var sb = new StringBuilder();
        sb.Append(items.Count).Append(items.Count == 1 ? " memory: " : " memories: ");
        int shown = Math.Min(3, items.Count);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0) sb.Append("; ");
            string c = items[i].Content;
            sb.Append('"').Append(c.Length <= 60 ? c : c[..60] + "…").Append('"');
        }
        if (items.Count > shown)
            sb.Append(" …");
        return sb.ToString();
    }

    /// <summary>
    /// Appends one audit row. The audited hash commits the FULL provenance (origin, source_ref, content), and the
    /// plaintext <c>scope</c> field carries the origin — so the append-only log can later prove user-vs-derived.
    /// </summary>
    private Task AuditAsync(string action, MemoryOrigin origin, string sourceRef, string content, string result, CancellationToken ct)
    {
        string canonical = JsonSerializer.Serialize(new
        {
            origin = OriginStr(origin),
            source_ref = sourceRef,
            content,
        });
        string argsSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return _audit.AppendAsync(action, OriginStr(origin), argsSha, result, ct);
    }

    private static string OriginStr(MemoryOrigin origin) => origin == MemoryOrigin.Derived ? "derived" : "user";
}
