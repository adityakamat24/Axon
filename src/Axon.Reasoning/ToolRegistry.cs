using Axon.Core;

namespace Axon.Reasoning;

/// <summary>
/// The set of tools exposed to the model (AXON_PRD.md §12 invariant in code).
///
/// <para>This registry is the enforcement point for two safety properties at <em>registration</em>
/// time, before a tool can ever be advertised to the model or invoked:</para>
///
/// <list type="number">
///   <item><b>Least-privilege consistency.</b> Every tool is run through
///   <see cref="ICapabilityEnforcer.EnsureScopeConsistent"/>, which rejects a tool whose declared
///   <see cref="CapabilityScope"/> claims more authority than its <see cref="ToolTier"/> permits
///   (e.g. a <see cref="ToolTier.ReadOnlyPerception"/> tool that smuggles in money / network / write
///   scope). Such a tool throws <see cref="ScopeViolationException"/> and never enters the registry.</item>
///
///   <item><b>Dangerous-tool gating.</b> A tool whose scope <see cref="CapabilityScope.IsDangerous"/>
///   (spends money or writes files) cannot register while <see cref="ISafetyReadiness"/> reports
///   dangerous tools disabled. In Milestone 1 that gate is closed, so a dangerous tool's
///   <see cref="Register"/> throws <see cref="InvalidOperationException"/> carrying the readiness'
///   block reason — the §12 invariant enforced in code, not merely by build order.</item>
/// </list>
///
/// <para>Tools are stored in <em>stable registration order</em>. <see cref="Descriptors"/> returns
/// them in that order so the cached tools+system prompt prefix sent to the model stays byte-stable
/// across turns (a reordered tool list would invalidate the prompt cache). Names are unique; a
/// duplicate registration is rejected.</para>
///
/// <para>The registry is not thread-safe for concurrent registration; registration is expected to
/// happen once during composition. Lookups after composition are read-only over immutable state.</para>
/// </summary>
public sealed class ToolRegistry : IToolRegistry
{
    private readonly ICapabilityEnforcer _enforcer;
    private readonly ISafetyReadiness _readiness;

    // Registration order is load-bearing (prompt-cache stability), so back the registry with an
    // ordered list of descriptors plus a name→tool index for O(1) exact-name lookup and duplicate
    // detection. Names are compared ordinally and case-sensitively: tool names are an exact API
    // contract surfaced to the model, not a user-facing identifier to be fuzzy-matched.
    private readonly List<ToolDescriptor> _ordered = new();
    private readonly Dictionary<string, ITool> _byName = new(StringComparer.Ordinal);

    public ToolRegistry(ICapabilityEnforcer enforcer, ISafetyReadiness readiness)
    {
        _enforcer = enforcer ?? throw new ArgumentNullException(nameof(enforcer));
        _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
    }

    /// <inheritdoc />
    public IReadOnlyList<ToolDescriptor> Descriptors => _ordered;

    /// <inheritdoc />
    public void Register(ITool tool)
    {
        ToolDescriptor descriptor = Validate(tool);

        // Names are unique. Reject the duplicate rather than silently shadowing the first tool,
        // which would make tool dispatch ambiguous. (Editing an existing tool uses Replace, not Register.)
        if (_byName.ContainsKey(descriptor.Name))
        {
            throw new InvalidOperationException(
                $"A tool named '{descriptor.Name}' is already registered; tool names must be unique.");
        }

        // Commit. Append preserves stable registration order for Descriptors.
        _byName.Add(descriptor.Name, tool);
        _ordered.Add(descriptor);
    }

    /// <inheritdoc />
    public void Replace(ITool tool)
    {
        ToolDescriptor descriptor = Validate(tool);

        // Swap IN PLACE at the existing index so registration order — and therefore the cached tools+system
        // prefix — is unchanged (the registry's core invariant). A skill the user edits keeps its slot.
        int index = _ordered.FindIndex(d => string.Equals(d.Name, descriptor.Name, StringComparison.Ordinal));
        if (index < 0)
        {
            // Not registered yet (e.g. it failed to register at startup) — append, same as Register.
            _byName.Add(descriptor.Name, tool);
            _ordered.Add(descriptor);
            return;
        }

        _ordered[index] = descriptor;
        _byName[descriptor.Name] = tool;
    }

    /// <inheritdoc />
    public void Remove(string name)
    {
        if (string.IsNullOrEmpty(name) || !_byName.Remove(name))
            return; // not registered — nothing to do

        int index = _ordered.FindIndex(d => string.Equals(d.Name, name, StringComparison.Ordinal));
        if (index >= 0)
            _ordered.RemoveAt(index);
    }

    /// <summary>
    /// The shared registration gate: (a) least-privilege — a tool may not declare scope its tier has no
    /// business holding (throws <see cref="ScopeViolationException"/>); (b) §12 — a dangerous tool (spends
    /// money / writes files) cannot enter the registry until <see cref="ISafetyReadiness"/> reports ready
    /// (throws <see cref="InvalidOperationException"/> with the block reason). Returns the validated descriptor.
    /// </summary>
    private ToolDescriptor Validate(ITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        ToolDescriptor descriptor = tool.Descriptor
            ?? throw new ArgumentException("Tool must expose a non-null Descriptor.", nameof(tool));

        _enforcer.EnsureScopeConsistent(descriptor);

        if (descriptor.Scope.IsDangerous && !_readiness.DangerousToolsEnabled)
        {
            throw new InvalidOperationException(
                _readiness.BlockReason
                ?? $"Dangerous tool '{descriptor.Name}' cannot be registered: dangerous tools are not enabled.");
        }

        return descriptor;
    }

    /// <inheritdoc />
    public bool TryGet(string name, out ITool tool)
    {
        if (name is not null && _byName.TryGetValue(name, out ITool? found))
        {
            tool = found;
            return true;
        }

        tool = null!;
        return false;
    }
}
