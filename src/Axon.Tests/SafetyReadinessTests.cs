using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SafetyReadiness"/> — the real §12 dangerous-tools gate (AXON_PRD.md §12) that
/// the host opens once the safety substrate is proven intact at startup.
///
/// <para>Headline assertions: <see cref="SafetyReadiness"/> faithfully carries the host's
/// enabled/blocked decision (enabled ⇒ no block reason; blocked ⇒ the supplied reason); a
/// <see cref="ToolRegistry"/> wired to an enabled <see cref="SafetyReadiness"/> ACCEPTS a dangerous
/// tool (spends money / writes files) that <see cref="DefaultSafetyReadiness"/> would refuse —
/// proving the gate opens; and, for safety, the gate stays CLOSED when the readiness reports the
/// substrate is NOT intact (e.g. the audit chain failed to verify — tamper), so dangerous tools are
/// still refused.</para>
/// </summary>
public sealed class SafetyReadinessTests
{
    private static JsonElement Schema => JsonDocument.Parse("""{"type":"object"}""").RootElement;

    /// <summary>A tiny fake tool that carries a descriptor and never actually executes in these tests.</summary>
    private sealed class FakeTool : ITool
    {
        public FakeTool(ToolDescriptor descriptor) => Descriptor = descriptor;
        public ToolDescriptor Descriptor { get; }
        public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default) =>
            Task.FromResult(ToolResult.Ok(toolUseId, "ok"));
    }

    /// <summary>A dangerous tool that SPENDS MONEY (non-perception tier so least-privilege permits it).</summary>
    private static FakeTool SpendsMoneyTool(string name) =>
        new(new ToolDescriptor(
            name, "Spends money.", Schema, ToolTier.AppApi,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: true,
                FsRead: Array.Empty<string>(), FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false)));

    /// <summary>A dangerous tool that WRITES FILES (non-perception tier so least-privilege permits it).</summary>
    private static FakeTool FsWriteTool(string name) =>
        new(new ToolDescriptor(
            name, "Writes a file.", Schema, ToolTier.SystemCall,
            new CapabilityScope(
                RequiresConfirmation: true, SpendsMoney: false,
                FsRead: Array.Empty<string>(), FsWrite: new[] { @"C:\x" },
                NetHosts: Array.Empty<string>(), TouchesUntrustedContent: false)));

    // ── contract: the readiness faithfully carries the host's decision ──────────────────────────────

    [Fact]
    public void Enabled_ReportsDangerousToolsEnabled_WithNoBlockReason()
    {
        var readiness = new SafetyReadiness(enabled: true);

        Assert.True(readiness.DangerousToolsEnabled);
        Assert.Null(readiness.BlockReason);
    }

    [Fact]
    public void Disabled_ReportsBlockedWithSuppliedReason()
    {
        var readiness = new SafetyReadiness(enabled: false, blockReason: "x");

        Assert.False(readiness.DangerousToolsEnabled);
        Assert.Equal("x", readiness.BlockReason);
    }

    [Fact]
    public void Disabled_WithoutReason_FallsBackToGenericBlockReason()
    {
        var readiness = new SafetyReadiness(enabled: false);

        Assert.False(readiness.DangerousToolsEnabled);
        Assert.Equal("dangerous tools disabled", readiness.BlockReason);
    }

    [Fact]
    public void Enabled_IgnoresAnySuppliedBlockReason()
    {
        // The gate is open, so there is nothing to explain — the reason is suppressed.
        var readiness = new SafetyReadiness(enabled: true, blockReason: "should be ignored");

        Assert.True(readiness.DangerousToolsEnabled);
        Assert.Null(readiness.BlockReason);
    }

    // ── the gate OPENS: a registry on an enabled readiness ACCEPTS dangerous tools ───────────────────

    [Fact]
    public void Registry_WithEnabledReadiness_Accepts_SpendsMoneyTool_ThatDefaultWouldRefuse()
    {
        var spender = SpendsMoneyTool("buy_thing");
        Assert.True(spender.Descriptor.Scope.IsDangerous); // precondition: this IS a dangerous scope

        // Baseline: under the fail-closed DefaultSafetyReadiness this exact tool is refused.
        var closed = new ToolRegistry(new CapabilityEnforcer(), new DefaultSafetyReadiness());
        Assert.Throws<InvalidOperationException>(() => closed.Register(SpendsMoneyTool("buy_thing")));

        // With the real SafetyReadiness opened, the same dangerous tool registers and is callable.
        var open = new ToolRegistry(new CapabilityEnforcer(), new SafetyReadiness(enabled: true));
        open.Register(spender);

        Assert.Single(open.Descriptors);
        Assert.Equal("buy_thing", open.Descriptors[0].Name);
        Assert.True(open.TryGet("buy_thing", out _));
    }

    [Fact]
    public void Registry_WithEnabledReadiness_Accepts_FsWriteTool_ThatDefaultWouldRefuse()
    {
        var writer = FsWriteTool("write_file");
        Assert.True(writer.Descriptor.Scope.IsDangerous);

        var closed = new ToolRegistry(new CapabilityEnforcer(), new DefaultSafetyReadiness());
        Assert.Throws<InvalidOperationException>(() => closed.Register(FsWriteTool("write_file")));

        var open = new ToolRegistry(new CapabilityEnforcer(), new SafetyReadiness(enabled: true));
        open.Register(writer);

        Assert.Single(open.Descriptors);
        Assert.Equal("write_file", open.Descriptors[0].Name);
        Assert.True(open.TryGet("write_file", out _));
    }

    // ── SAFETY: the gate stays CLOSED when the substrate is not proven intact (tamper) ───────────────

    [Fact]
    public void Disabled_KeepsGateClosed_DangerousToolStillRefused_OnAuditChainFailure()
    {
        // Simulate the host's startup self-check FAILING (e.g. the audit chain did not verify — tamper).
        var tampered = new SafetyReadiness(
            enabled: false,
            blockReason: "audit chain failed verification — dangerous tools refused");

        Assert.False(tampered.DangerousToolsEnabled);

        var registry = new ToolRegistry(new CapabilityEnforcer(), tampered);

        var ex = Assert.Throws<InvalidOperationException>(() => registry.Register(SpendsMoneyTool("buy_thing")));
        Assert.Equal(tampered.BlockReason, ex.Message);
        Assert.Empty(registry.Descriptors);
        Assert.False(registry.TryGet("buy_thing", out _));
    }
}
