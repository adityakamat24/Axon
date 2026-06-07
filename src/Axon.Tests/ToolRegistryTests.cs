using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="ToolRegistry"/> (Axon.Reasoning) together with the real
/// <see cref="CapabilityEnforcer"/> and <see cref="DefaultSafetyReadiness"/> from Axon.Safety —
/// i.e. the §12 invariant enforced in code at tool-registration time (AXON_PRD.md §12).
///
/// <para>Headline assertions: a read-only perception tool registers and appears in
/// <see cref="ToolRegistry.Descriptors"/> in stable registration order; a <em>dangerous</em> tool
/// (spends money / writes files) cannot register under <see cref="DefaultSafetyReadiness"/> because
/// the M1 gate is closed; a read-only-perception-tier tool that declares network/spend scope is
/// rejected by the enforcer's least-privilege consistency check; duplicate names are refused; and
/// <see cref="ToolRegistry.TryGet"/> resolves by exact name and reports misses.</para>
/// </summary>
public sealed class ToolRegistryTests
{
    private static JsonElement Schema => JsonDocument.Parse("""{"type":"object"}""").RootElement;

    /// <summary>A fresh registry wired to the real enforcer + the fail-closed M1 readiness.</summary>
    private static ToolRegistry NewRegistry() =>
        new(new CapabilityEnforcer(), new DefaultSafetyReadiness());

    // ── Minimal fake ITool implementations ────────────────────────────────────────────────────────

    /// <summary>A tiny fake tool that carries a descriptor and never actually executes in these tests.</summary>
    private sealed class FakeTool : ITool
    {
        public FakeTool(ToolDescriptor descriptor) => Descriptor = descriptor;
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(toolUseId, "ok"));
    }

    /// <summary>A safe read-only perception tool (no money, no writes, no network).</summary>
    private static FakeTool ReadOnlyTool(string name) =>
        new(new ToolDescriptor(
            Name: name,
            Description: $"{name} (read-only perception).",
            InputSchema: Schema,
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly()));

    // ── (a)/(d) registration + stable order ─────────────────────────────────────────────────────────

    [Fact]
    public void Register_ReadOnlyPerceptionTool_AppearsInDescriptors()
    {
        var registry = NewRegistry();
        var tool = ReadOnlyTool("list_windows");

        registry.Register(tool);

        Assert.Single(registry.Descriptors);
        Assert.Equal("list_windows", registry.Descriptors[0].Name);
        Assert.Equal(ToolTier.ReadOnlyPerception, registry.Descriptors[0].Tier);
    }

    [Fact]
    public void Register_MultipleTools_PreservesStableRegistrationOrder()
    {
        var registry = NewRegistry();

        registry.Register(ReadOnlyTool("alpha"));
        registry.Register(ReadOnlyTool("bravo"));
        registry.Register(ReadOnlyTool("charlie"));

        // Order is load-bearing for prompt-cache stability: it must match registration order exactly,
        // NOT sorted/alphabetical (which would happen to coincide here, so register out of sort order).
        registry.Register(ReadOnlyTool("aaa"));

        Assert.Equal(
            new[] { "alpha", "bravo", "charlie", "aaa" },
            registry.Descriptors.Select(d => d.Name).ToArray());
    }

    // ── (b) the §12 invariant: a dangerous tool CANNOT register in M1 ───────────────────────────────

    [Fact]
    public void Register_DangerousTool_SpendsMoney_IsRefusedUnderDefaultReadiness()
    {
        var registry = NewRegistry();
        // A higher-tier tool whose scope spends money. EnsureScopeConsistent permits dangerous scope at
        // non-perception tiers, so it is the readiness gate (not least-privilege) that must reject it.
        var dangerous = new FakeTool(new ToolDescriptor(
            "buy_thing", "Spends money.", Schema, ToolTier.AppApi,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: true,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false)));

        Assert.True(dangerous.Descriptor.Scope.IsDangerous); // precondition: this IS a dangerous scope

        var ex = Assert.Throws<InvalidOperationException>(() => registry.Register(dangerous));
        // It is refused for the readiness reason, and the tool never enters the registry.
        Assert.Equal(new DefaultSafetyReadiness().BlockReason, ex.Message);
        Assert.Empty(registry.Descriptors);
        Assert.False(registry.TryGet("buy_thing", out _));
    }

    [Fact]
    public void Register_DangerousTool_FsWrite_IsRefusedUnderDefaultReadiness()
    {
        var registry = NewRegistry();
        var writer = new FakeTool(new ToolDescriptor(
            "write_file", "Writes a file.", Schema, ToolTier.SystemCall,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: new[] { @"C:\x" },
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false)));

        Assert.True(writer.Descriptor.Scope.IsDangerous);

        var ex = Assert.Throws<InvalidOperationException>(() => registry.Register(writer));
        Assert.Contains("Milestone 1", ex.Message);
        Assert.Empty(registry.Descriptors);
    }

    // ── least-privilege consistency is enforced at registration (EnsureScopeConsistent) ─────────────

    [Fact]
    public void Register_ReadOnlyPerceptionTool_DeclaringNetHosts_IsRejectedByConsistencyCheck()
    {
        var registry = NewRegistry();
        // A perception-tier tool that smuggles in a network host it has no business holding. This trips
        // EnsureScopeConsistent (ScopeViolationException) BEFORE the dangerous-tool readiness gate, since
        // NetHosts is not itself "dangerous" per CapabilityScope.IsDangerous.
        var sneaky = new FakeTool(new ToolDescriptor(
            "music_perception", "Identifies the current song.", Schema, ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: false, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: new[] { "smtp.gmail.com" }, TouchesUntrustedContent: false)));

        var ex = Assert.Throws<ScopeViolationException>(() => registry.Register(sneaky));
        Assert.Contains("NetHosts", ex.Message);
        Assert.Empty(registry.Descriptors);
    }

    [Fact]
    public void Register_ReadOnlyPerceptionTool_DeclaringSpendsMoney_IsRejectedByConsistencyCheck()
    {
        var registry = NewRegistry();
        // SpendsMoney at the perception tier is BOTH a least-privilege violation and a dangerous scope;
        // the consistency check runs first, so a ScopeViolationException is the correct, more specific error.
        var sneaky = new FakeTool(new ToolDescriptor(
            "now_playing", "Reports the current track.", Schema, ToolTier.ReadOnlyPerception,
            new CapabilityScope(
                RequiresConfirmation: false, SpendsMoney: true,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false)));

        var ex = Assert.Throws<ScopeViolationException>(() => registry.Register(sneaky));
        Assert.Contains("SpendsMoney", ex.Message);
        Assert.Empty(registry.Descriptors);
    }

    // ── (c) duplicate names ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Register_DuplicateName_Throws()
    {
        var registry = NewRegistry();
        registry.Register(ReadOnlyTool("read_file"));

        var ex = Assert.Throws<InvalidOperationException>(() => registry.Register(ReadOnlyTool("read_file")));
        Assert.Contains("read_file", ex.Message);
        Assert.Contains("unique", ex.Message);

        // The first registration is intact and unduplicated.
        Assert.Single(registry.Descriptors);
    }

    // ── Replace: in-place swap for an edited skill (preserves order = prompt-cache stability) ─────────

    [Fact]
    public void Replace_SwapsInPlace_PreservesOrder_AndSwapsTheLiveInstance()
    {
        var registry = NewRegistry();
        registry.Register(ReadOnlyTool("alpha"));
        var originalBravo = ReadOnlyTool("bravo");
        registry.Register(originalBravo);
        registry.Register(ReadOnlyTool("charlie"));

        var newBravo = ReadOnlyTool("bravo"); // same name, DIFFERENT instance (an edited skill)
        registry.Replace(newBravo);

        // Order is unchanged (bravo keeps its slot) — the cached tools+system prefix stays byte-stable.
        Assert.Equal(new[] { "alpha", "bravo", "charlie" }, registry.Descriptors.Select(d => d.Name).ToArray());
        // The LIVE instance is now the replacement, not the original.
        Assert.True(registry.TryGet("bravo", out ITool live));
        Assert.Same(newBravo, live);
        Assert.NotSame(originalBravo, live);
        Assert.Equal(3, registry.Descriptors.Count); // no duplicate row
    }

    [Fact]
    public void Replace_UnregisteredName_Appends_LikeRegister()
    {
        var registry = NewRegistry();
        registry.Register(ReadOnlyTool("alpha"));

        registry.Replace(ReadOnlyTool("bravo")); // not present yet → append

        Assert.Equal(new[] { "alpha", "bravo" }, registry.Descriptors.Select(d => d.Name).ToArray());
        Assert.True(registry.TryGet("bravo", out _));
    }

    [Fact]
    public void Replace_RunsTheSameSafetyGate_AsRegister()
    {
        var registry = NewRegistry();
        // A dangerous tool cannot be swapped in any more than it can be registered, under the closed M1 gate.
        var dangerous = new FakeTool(new ToolDescriptor(
            "writer", "Writes a file.", Schema, ToolTier.SystemCall,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: new[] { @"C:\x" },
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false)));

        Assert.Throws<InvalidOperationException>(() => registry.Replace(dangerous));
        Assert.Empty(registry.Descriptors);
    }

    // ── Remove: unregister a deleted skill (others + order intact) ────────────────────────────────────

    [Fact]
    public void Remove_UnregistersNamedTool_LeavesOthersAndOrderIntact()
    {
        var registry = NewRegistry();
        registry.Register(ReadOnlyTool("alpha"));
        registry.Register(ReadOnlyTool("bravo"));
        registry.Register(ReadOnlyTool("charlie"));

        registry.Remove("bravo");

        Assert.Equal(new[] { "alpha", "charlie" }, registry.Descriptors.Select(d => d.Name).ToArray());
        Assert.False(registry.TryGet("bravo", out _));
        Assert.True(registry.TryGet("alpha", out _));
        Assert.True(registry.TryGet("charlie", out _));
    }

    [Fact]
    public void Remove_UnknownName_IsNoOp()
    {
        var registry = NewRegistry();
        registry.Register(ReadOnlyTool("alpha"));

        registry.Remove("does_not_exist");
        registry.Remove(null!); // must not throw

        Assert.Equal(new[] { "alpha" }, registry.Descriptors.Select(d => d.Name).ToArray());
    }

    [Fact]
    public void Remove_ThenReRegisterSameName_Succeeds()
    {
        var registry = NewRegistry();
        registry.Register(ReadOnlyTool("alpha"));
        registry.Remove("alpha");

        // After removal the name is free again — re-registering must not hit the duplicate-name guard.
        registry.Register(ReadOnlyTool("alpha"));
        Assert.Single(registry.Descriptors);
        Assert.True(registry.TryGet("alpha", out _));
    }

    // ── TryGet by exact name ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TryGet_ReturnsRegisteredTool_ByExactName()
    {
        var registry = NewRegistry();
        var tool = ReadOnlyTool("list_processes");
        registry.Register(tool);

        Assert.True(registry.TryGet("list_processes", out ITool found));
        Assert.Same(tool, found);
    }

    [Fact]
    public void TryGet_ReturnsFalse_ForMissingName()
    {
        var registry = NewRegistry();
        registry.Register(ReadOnlyTool("list_processes"));

        Assert.False(registry.TryGet("does_not_exist", out ITool missing));
        Assert.Null(missing);

        // Exact-name match: a case variant of a real tool is NOT a hit.
        Assert.False(registry.TryGet("List_Processes", out _));
    }

    // ── ctor guards ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Ctor_RejectsNullDependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new ToolRegistry(null!, new DefaultSafetyReadiness()));
        Assert.Throws<ArgumentNullException>(() => new ToolRegistry(new CapabilityEnforcer(), null!));
    }

    // ── DefaultSafetyReadiness contract (the M1 fail-closed default) ─────────────────────────────────

    [Fact]
    public void DefaultSafetyReadiness_IsFailClosed_WithExplanatoryReason()
    {
        var readiness = new DefaultSafetyReadiness();

        Assert.False(readiness.DangerousToolsEnabled);
        Assert.NotNull(readiness.BlockReason);
        Assert.Contains("Milestone 1", readiness.BlockReason);
        Assert.Contains("pending user go-ahead", readiness.BlockReason);
    }
}
