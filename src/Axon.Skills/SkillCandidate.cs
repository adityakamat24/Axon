using Axon.Core;

namespace Axon.Skills;

/// <summary>
/// A parsed, NOT-yet-approved skill proposal produced by <see cref="SkillSynthesizer"/> from a single
/// model turn (AXON_PRD.md §10.2). It carries everything the lifecycle needs to show the human the exact
/// code + permissions, sandbox-test it, and (only on approval) turn it into a persisted
/// <see cref="SkillRecord"/> + live <c>SkillTool</c>.
///
/// <para>A candidate is purely descriptive — constructing one runs NO code and grants NO authority. The
/// declared <see cref="Scope"/> is the model's <em>request</em> for least privilege; it is shown to the
/// user verbatim and is later enforced physically by the sandbox regardless of what was declared.</para>
/// </summary>
/// <param name="Name">The skill handle the model calls by, validated to match <see cref="SkillSynthesizer.NamePattern"/> (snake_case).</param>
/// <param name="Description">A one-line, human-readable summary shown at the approval gate.</param>
/// <param name="InputSchemaJson">The skill's input contract as a JSON Schema object (also the tool's input schema). Avoids reserved path field-names.</param>
/// <param name="Code">The Windows PowerShell 5.1 script body following the stdin-JSON → stdout-JSON → exit-0 convention.</param>
/// <param name="Scope">The minimum <see cref="CapabilityScope"/> the skill claims it needs.</param>
/// <param name="ExampleInputJson">A concrete example input (a single JSON object) used to sandbox-test the skill before registration.</param>
/// <param name="IoSignature">A short, human-readable I/O signature (e.g. <c>{n:number} -&gt; {doubled:number}</c>).</param>
public sealed record SkillCandidate(
    string Name,
    string Description,
    string InputSchemaJson,
    string Code,
    CapabilityScope Scope,
    string ExampleInputJson,
    string IoSignature);
