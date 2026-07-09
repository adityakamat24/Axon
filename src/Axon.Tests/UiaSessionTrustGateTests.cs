using System.Runtime.Versioning;
using System.Text.Json;
using Axon.Actions;
using Axon.Core;
using Axon.Perception;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers C3c item 1 at the <c>UiaToolCore</c> seam directly (internal, exposed to this assembly via
/// InternalsVisibleTo — see Axon.Actions.csproj): <c>RequiresConfirmationAsync</c> (via
/// <c>UiaToolCore.PrepareAsync</c>) consults <see cref="SessionTrust"/> FIRST and skips the dialog on a
/// hit, EXCEPT the taint override always wins (a tainted turn re-confirms even a trusted pairing); the
/// audit trail fires unconditionally either way, honestly labelled by provenance; and
/// <c>SessionTrustKey</c>/<c>GrantSessionTrust</c> round-trip through the SAME cache entry so a granted
/// pairing matches exactly what the checkbox's label showed.
///
/// <para>Every test constructs its OWN fresh <see cref="SessionTrust"/> (never
/// <see cref="SessionTrust.Instance"/>) and pins the process name via a fake resolver — never depends on
/// whatever window happens to be foreground on the CI box.</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UiaSessionTrustGateTests
{
    private static readonly JsonElement SampleInput =
        JsonDocument.Parse("""{"targetDescription":"the Save button"}""").RootElement.Clone();

    private sealed class CapturingAudit : IAuditLog
    {
        public List<(string Action, string Scope, string ArgsSha, string Result)> Rows { get; } = new();
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        {
            Rows.Add((action, scope, argsSha256, result));
            return Task.FromResult((long)Rows.Count);
        }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult((long)Rows.Count);
    }

    private static UiaToolCore NewCore(
        SessionTrust trust, IAuditLog audit, string toolName = "ui_click", string? processName = "notepad") =>
        new(
            new UiaActuatorService(), audit, showTarget: null, toolName, hwndScope: new IntPtr(0x1),
            doAction: (_, _, _, _) => Task.FromResult(new UiaActionResult(true, "clicked [verified]", "posthash1234", 0)),
            sessionTrust: trust,
            processNameResolver: _ => processName);

    private static UiaAddress Addr() => new(null, "Save", "Button", null, null);

    public UiaSessionTrustGateTests()
    {
        // Every test starts on a clean, untainted turn regardless of test execution order.
        TurnContext.SetReadUntrusted(false);
    }

    // ── (a) trust hit skips the dialog, ONLY when untainted ────────────────────────────────────────────

    [Fact]
    public async Task PrepareAsync_ReturnsFalse_WhenSessionTrustHit_AndUntainted()
    {
        var trust = new SessionTrust();
        trust.Trust("notepad", "ui_click");
        var core = NewCore(trust, new CapturingAudit());

        bool requiresConfirmation = await core.PrepareAsync(Addr(), SampleInput);

        Assert.False(requiresConfirmation, "a trusted (process, verb) pair must skip the dialog");
    }

    [Fact]
    public async Task PrepareAsync_ReturnsTrue_WhenNotTrusted()
    {
        var trust = new SessionTrust(); // nothing trusted
        var core = NewCore(trust, new CapturingAudit());

        bool requiresConfirmation = await core.PrepareAsync(Addr(), SampleInput);

        Assert.True(requiresConfirmation, "fail toward confirming when nothing was ever trusted");
    }

    /// <summary>
    /// RED-THEN-GREEN proof for the taint override: this pairing IS trusted, so WITHOUT the
    /// <c>!TurnContext.ReadUntrustedThisTurn</c> guard in <c>UiaToolCore.PrepareAsync</c> this test fails
    /// (the trust hit alone would return false). With the guard, the taint wins and it passes.
    /// </summary>
    [Fact]
    public async Task PrepareAsync_ReturnsTrue_EvenWhenTrusted_IfTurnIsTainted()
    {
        var trust = new SessionTrust();
        trust.Trust("notepad", "ui_click");
        var core = NewCore(trust, new CapturingAudit());

        TurnContext.SetReadUntrusted(true);
        try
        {
            bool requiresConfirmation = await core.PrepareAsync(Addr(), SampleInput);
            Assert.True(requiresConfirmation, "the taint override must ALWAYS beat a session-trust hit");
        }
        finally { TurnContext.SetReadUntrusted(false); }
    }

    [Fact]
    public async Task PrepareAsync_Trust_IsScoped_ToExactVerb_NotADifferentOne()
    {
        var trust = new SessionTrust();
        trust.Trust("notepad", "ui_set_text"); // trusted for a DIFFERENT verb
        var core = NewCore(trust, new CapturingAudit(), toolName: "ui_click");

        bool requiresConfirmation = await core.PrepareAsync(Addr(), SampleInput);

        Assert.True(requiresConfirmation, "trust must never leak across verbs");
    }

    // ── (b) audit fires unconditionally, honestly labelled ──────────────────────────────────────────────

    [Fact]
    public async Task RunAsync_WritesAudit_ForATrustSkippedExecution()
    {
        var trust = new SessionTrust();
        trust.Trust("notepad", "ui_click");
        var audit = new CapturingAudit();
        var core = NewCore(trust, audit);

        bool requiresConfirmation = await core.PrepareAsync(Addr(), SampleInput);
        Assert.False(requiresConfirmation); // trust-skipped — no dialog shown

        // The tool still EXECUTES (the orchestrator runs ExecuteAsync whenever RequiresConfirmationAsync
        // returns false, exactly as it does for any IConditionalConfirmation tool) and audits unconditionally.
        await core.RunAsync("tu1", SampleInput, "the Save button", Addr());

        Assert.Contains(audit.Rows, r => r.Result == "dispatched" && r.ArgsSha.Contains("approved=session-trust"));
        Assert.Contains(audit.Rows, r => r.Result.StartsWith("ok"));
        Assert.Equal(2, audit.Rows.Count); // dispatched + outcome — same shape as a normal confirmed run
    }

    [Fact]
    public async Task RunAsync_AuditLabel_IsUser_ForANormallyConfirmedExecution()
    {
        var trust = new SessionTrust(); // nothing trusted — a real dialog would show
        var audit = new CapturingAudit();
        var core = NewCore(trust, audit);

        bool requiresConfirmation = await core.PrepareAsync(Addr(), SampleInput);
        Assert.True(requiresConfirmation);

        await core.RunAsync("tu1", SampleInput, "the Save button", Addr());

        Assert.Contains(audit.Rows, r => r.Result == "dispatched" && r.ArgsSha.Contains("approved=user"));
        Assert.DoesNotContain(audit.Rows, r => r.ArgsSha.Contains("session-trust"));
    }

    // ── (c) SessionTrustKey / GrantSessionTrust round-trip the SAME cache entry ─────────────────────────

    [Fact]
    public async Task TryGetTrustKey_ReturnsThePairing_AfterPrepare_WhenDialogWouldShow()
    {
        var trust = new SessionTrust();
        var core = NewCore(trust, new CapturingAudit(), toolName: "ui_click", processName: "chrome");

        await core.PrepareAsync(Addr(), SampleInput); // dialog-eligible (nothing trusted yet)

        var key = core.TryGetTrustKey(SampleInput);
        Assert.NotNull(key);
        Assert.Equal("chrome", key!.Value.ProcessName);
        Assert.Equal("ui_click", key.Value.Verb);
    }

    [Fact]
    public async Task TryGetTrustKey_ReturnsNull_WhenNoProcessNameResolved()
    {
        var trust = new SessionTrust();
        var core = NewCore(trust, new CapturingAudit(), processName: null); // unresolved hwnd

        await core.PrepareAsync(Addr(), SampleInput);

        Assert.Null(core.TryGetTrustKey(SampleInput));
    }

    [Fact]
    public async Task GrantSessionTrust_CommitsTheGrant_ThatSubsequentPrepareThenSkips()
    {
        var trust = new SessionTrust();
        var core = NewCore(trust, new CapturingAudit(), toolName: "ui_click", processName: "notepad");

        // First call: nothing trusted yet — dialog-eligible.
        bool first = await core.PrepareAsync(Addr(), SampleInput);
        Assert.True(first);

        // Simulate the orchestrator's post-approval commit (what happens when the checkbox was checked).
        core.GrantSessionTrust(SampleInput);
        Assert.True(trust.IsTrusted("notepad", "ui_click"));

        // A LATER invocation (fresh input/cache key) now skips, on the strength of the committed grant.
        using var laterDoc = JsonDocument.Parse("""{"targetDescription":"the Save button again"}""");
        bool second = await core.PrepareAsync(Addr(), laterDoc.RootElement);
        Assert.False(second, "the committed grant must be honored on the very next invocation");
    }

    [Fact]
    public void GrantSessionTrust_NoCachedEntry_IsANoop()
    {
        var trust = new SessionTrust();
        var core = NewCore(trust, new CapturingAudit());

        // Never called PrepareAsync — nothing cached. Must not throw, must not grant anything.
        core.GrantSessionTrust(SampleInput);

        Assert.False(trust.IsTrusted("notepad", "ui_click"));
    }
}
