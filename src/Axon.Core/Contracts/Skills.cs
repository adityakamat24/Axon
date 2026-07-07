namespace Axon.Core;

/// <summary>
/// A stored, approved skill (AXON_PRD.md §10.2). Pinned by <see cref="ContentHash"/> so an
/// approved skill cannot silently mutate; carries a description <see cref="EmbeddingModelId"/>
/// + dimension so a model change is detectable and forces re-embedding.
/// </summary>
public sealed record SkillRecord(
    string Id,
    string Name,
    string Description,
    string IoSignature,
    CapabilityScope Scope,
    string CodeBody,
    int Version,
    string ContentHash,
    DateTime LastVerified,
    string EmbeddingModelId,
    int EmbeddingDim,
    // Discriminates the two skill kinds sharing this store: "powershell" (a sandboxed code skill; CodeBody is a
    // PowerShell script) or "workflow" (a saved natural-language ROUTINE that orchestrates existing tools;
    // CodeBody is the routine text, run with no sandbox). Defaulted so every existing construction stays valid.
    string Kind = SkillKinds.PowerShell);

/// <summary>The two <see cref="SkillRecord.Kind"/> values.</summary>
public static class SkillKinds
{
    public const string PowerShell = "powershell";
    public const string Workflow = "workflow";
}

/// <summary>
/// The persistent capability store (AXON_PRD.md §10). M1 ships only this interface + an
/// empty in-memory implementation; synthesis → approval → sandboxed test → registration →
/// semantic retrieval is the NEXT milestone, gated behind the §12 substrate.
/// </summary>
public interface ISkillRegistry
{
    Task<IReadOnlyList<SkillRecord>> SearchAsync(string query, int k, CancellationToken ct = default);
    Task UpsertAsync(SkillRecord skill, CancellationToken ct = default);
    Task<SkillRecord?> GetAsync(string id, CancellationToken ct = default);
}
