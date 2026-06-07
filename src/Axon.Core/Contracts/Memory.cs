namespace Axon.Core;

/// <summary>
/// Where a stored memory came from — the trust label that partitions the persistent memory store
/// (AXON_PRD.md §14, §12 layer 5). It is set at WRITE time and is never a tool parameter.
/// </summary>
public enum MemoryOrigin
{
    /// <summary>
    /// Authored via the user-facing <c>remember_fact</c> path (the user said "remember…"). TRUSTED:
    /// eligible for the always-on "what you know about the user" prompt block and the default recall.
    /// (Note: "user" means "written via remember_fact", NOT "provably the human's literal words" — the
    /// model could launder content into a remember call; the §12 action gate, not this label, is the
    /// containment, and stored text is only ever surfaced as DATA, never executed.)
    /// </summary>
    User = 0,

    /// <summary>
    /// Derived from UNTRUSTED content (a web page, a PDF, screen OCR — Phase 3+). QUARANTINED: never
    /// enters the trusted prompt block, carries provenance in <see cref="MemoryRecord.SourceRef"/>, and
    /// is only ever recalled through the untrusted-content reader. The only writer is
    /// <c>MemoryManager.RememberDerivedAsync</c>; there is no promote-to-user path.
    /// </summary>
    Derived = 1,
}

/// <summary>
/// One persistent, cross-session memory (AXON_PRD.md §14 — longer-term user preferences/facts). Lives in
/// the <c>memories</c> table on the shared <see cref="Axon.Storage"/> database. Unlike the rolling
/// in-RAM conversation window, these survive restarts and let Axon feel like it knows the user.
/// </summary>
public sealed record MemoryRecord(
    string Id,
    string Content,
    MemoryOrigin Origin,
    string SourceRef,
    bool Pinned,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    DateTime LastRecalledUtc,
    int RecallCount);

/// <summary>
/// The persistent memory store. Mirrors <see cref="ISkillRegistry"/>'s shape over the shared database;
/// retrieval is lexical (no embeddings) exactly like the skill registry's v1. The <see cref="MemoryOrigin"/>
/// filter is the enforcement seam that keeps untrusted-derived memory out of the trusted surfaces: the
/// prompt-block reader queries <see cref="GetPinnedAsync"/> with <see cref="MemoryOrigin.User"/> only.
/// </summary>
public interface IMemoryStore
{
    /// <summary>Inserts a new memory or updates the existing row with the same <see cref="MemoryRecord.Id"/> in place.</summary>
    Task UpsertAsync(MemoryRecord memory, CancellationToken ct = default);

    /// <summary>The memory with this id, or null if none.</summary>
    Task<MemoryRecord?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Top-<paramref name="k"/> memories matching <paramref name="query"/> by lexical term-overlap. When
    /// <paramref name="originFilter"/> is non-null, ONLY rows of that origin are considered — the partition
    /// that keeps derived (untrusted) memory out of a user-origin recall.
    /// </summary>
    Task<IReadOnlyList<MemoryRecord>> SearchAsync(string query, int k, MemoryOrigin? originFilter, CancellationToken ct = default);

    /// <summary>The pinned memories of a given origin, most-recently-updated first, capped at <paramref name="max"/>. Feeds the prompt block (always called with <see cref="MemoryOrigin.User"/>).</summary>
    Task<IReadOnlyList<MemoryRecord>> GetPinnedAsync(MemoryOrigin origin, int max, CancellationToken ct = default);

    /// <summary>Every memory (optionally filtered to one origin), most-recently-updated first.</summary>
    Task<IReadOnlyList<MemoryRecord>> GetAllAsync(MemoryOrigin? originFilter, CancellationToken ct = default);

    /// <summary>Permanently deletes the memories with these ids; returns how many rows were removed.</summary>
    Task<int> DeleteAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);
}
