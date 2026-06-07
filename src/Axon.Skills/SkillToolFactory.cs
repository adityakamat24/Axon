using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// One-line composition helpers for the skill tool plane (mirrors <c>ActionToolFactory</c> in Axon.Actions),
/// so the App composition root wires up the self-extending-skill subsystem without reaching into ctor
/// details. The skills themselves are NOT built here — persisted skills are re-registered by
/// <see cref="SkillManager.RegisterPersistedSkillsAsync"/> and new ones are created at runtime by the
/// <see cref="CreateSkillTool"/> meta-tool — so the only tool this factory builds is that meta-tool.
/// </summary>
public static class SkillToolFactory
{
    /// <summary>
    /// Builds the <c>create_skill</c> meta-tool over a configured <see cref="SkillManager"/>. The
    /// <paramref name="skillsWorkspaceRoot"/> MUST be the same root the manager was constructed with: it is
    /// the tool's honestly-declared <see cref="CapabilityScope.FsWrite"/> scope (which makes it
    /// readiness-gated). Register the returned tool AFTER
    /// <see cref="SkillManager.RegisterPersistedSkillsAsync"/> so the registration order — and therefore the
    /// cached tools+system prefix — stays stable.
    /// </summary>
    public static CreateSkillTool CreateCreateSkillTool(SkillManager manager, string skillsWorkspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);
        return new CreateSkillTool(manager, skillsWorkspaceRoot);
    }

    /// <summary>
    /// Builds the <c>update_skill</c> meta-tool (the EDIT counterpart of create_skill) over the same
    /// <see cref="SkillManager"/>. Register it RIGHT AFTER <c>create_skill</c> so the tool order — and the
    /// cached tools+system prefix — stays stable. Same <paramref name="skillsWorkspaceRoot"/> contract.
    /// </summary>
    public static UpdateSkillTool CreateUpdateSkillTool(SkillManager manager, string skillsWorkspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);
        return new UpdateSkillTool(manager, skillsWorkspaceRoot);
    }

    /// <summary>
    /// Builds the <c>delete_skill</c> meta-tool (the DELETE verb). Register it after <c>update_skill</c> so the
    /// tool order — and the cached tools+system prefix — stays stable. Same <paramref name="skillsWorkspaceRoot"/>
    /// contract as its siblings (readiness-gated).
    /// </summary>
    public static DeleteSkillTool CreateDeleteSkillTool(SkillManager manager, string skillsWorkspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillsWorkspaceRoot);
        return new DeleteSkillTool(manager, skillsWorkspaceRoot);
    }
}
