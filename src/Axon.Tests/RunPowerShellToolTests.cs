using System.Collections.Concurrent;
using System.Text.Json;
using Axon.Core;
using Axon.Execution;
using Axon.Safety;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="RunPowerShellTool"/> with a fake executor/gate/audit (no real PowerShell). Proves the §12
/// flow: an advisory-Refuse script never runs and never even raises the gate; a Confirm script runs ONLY after
/// the (fail-closed) gate approves, returns its output as UNTRUSTED, audits the run, and persists the script for
/// forensics; a denied script never runs. Also pins the descriptor contract (tier/scope/consistency).
/// </summary>
public sealed class RunPowerShellToolTests
{
    private sealed class FakeExecutor : ICodeExecutor
    {
        public int Calls { get; private set; }
        public string? LastScript { get; private set; }
        public Task<CodeRunResult> RunAsync(string script, CancellationToken ct = default)
        {
            Calls++;
            LastScript = script;
            return Task.FromResult(new CodeRunResult(0, "hello from script", "", TimedOut: false));
        }
    }

    private sealed class RecordingGate : IConfirmationGate
    {
        private readonly bool _approve;
        public int Requests { get; private set; }
        public RecordingGate(bool approve) => _approve = approve;
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
        {
            Requests++;
            return Task.FromResult(_approve);
        }
#pragma warning disable CS0067
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
#pragma warning restore CS0067
    }

    private sealed class RecordingAudit : IAuditLog
    {
        private long _seq;
        public ConcurrentQueue<string> Actions { get; } = new();
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        {
            Actions.Enqueue(action);
            return Task.FromResult(++_seq);
        }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(_seq);
    }

    private static string NewTempDir(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-codex-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
    private static void CleanUp(string dir) { try { Directory.Delete(dir, true); } catch { } }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static RunPowerShellTool NewTool(FakeExecutor exec, RecordingGate gate, RecordingAudit audit, string dir) =>
        new(exec, gate, audit, dir, new[] { @"C:\Users\me" });

    [Fact]
    public async Task Refuse_NeverRuns_NeverGates_Audited()
    {
        string dir = NewTempDir(out string d);
        try
        {
            var exec = new FakeExecutor();
            var gate = new RecordingGate(approve: true);
            var audit = new RecordingAudit();
            var r = await NewTool(exec, gate, audit, dir)
                .ExecuteAsync("t1", Json("""{ "script": "Format-Volume -DriveLetter D" }"""));

            Assert.True(r.IsError);
            Assert.Equal(0, exec.Calls);          // never executed
            Assert.Equal(0, gate.Requests);        // never even asked
            Assert.Contains("code.refused", audit.Actions);
        }
        finally { CleanUp(d); }
    }

    [Fact]
    public async Task Confirm_Approved_Runs_ReturnsUntrusted_Audits_PersistsScript()
    {
        string dir = NewTempDir(out string d);
        try
        {
            var exec = new FakeExecutor();
            var gate = new RecordingGate(approve: true);
            var audit = new RecordingAudit();
            var r = await NewTool(exec, gate, audit, dir)
                .ExecuteAsync("t2", Json("""{ "script": "Get-Process | Select-Object -First 3" }"""));

            Assert.False(r.IsError);
            Assert.True(r.ContentIsUntrusted);     // §12: output distilled by the orchestrator
            Assert.Equal(1, gate.Requests);
            Assert.Equal(1, exec.Calls);
            Assert.Contains("hello from script", r.Content);
            Assert.Contains(audit.Actions, a => a.StartsWith("code.executed", StringComparison.Ordinal));
            Assert.NotEmpty(Directory.GetFiles(dir, "*.ps1")); // forensic copy persisted
        }
        finally { CleanUp(d); }
    }

    [Fact]
    public async Task Confirm_Denied_NeverRuns_FailClosed_Audited()
    {
        string dir = NewTempDir(out string d);
        try
        {
            var exec = new FakeExecutor();
            var gate = new RecordingGate(approve: false);
            var audit = new RecordingAudit();
            var r = await NewTool(exec, gate, audit, dir)
                .ExecuteAsync("t3", Json("""{ "script": "Remove-Item C:\\temp\\x" }"""));

            Assert.True(r.IsError);
            Assert.Equal(1, gate.Requests);
            Assert.Equal(0, exec.Calls);           // denied ⇒ never executed
            Assert.Contains("code.declined", audit.Actions);
        }
        finally { CleanUp(d); }
    }

    [Fact]
    public async Task MissingScript_IsError()
    {
        string dir = NewTempDir(out string d);
        try
        {
            var r = await NewTool(new FakeExecutor(), new RecordingGate(true), new RecordingAudit(), dir)
                .ExecuteAsync("t4", Json("""{ }"""));
            Assert.True(r.IsError);
        }
        finally { CleanUp(d); }
    }

    [Fact]
    public void Descriptor_IsSystemCall_Dangerous_NoStaticConfirm_ScopeConsistent()
    {
        string dir = NewTempDir(out string d);
        try
        {
            var tool = NewTool(new FakeExecutor(), new RecordingGate(true), new RecordingAudit(), dir);
            var desc = tool.Descriptor;
            Assert.Equal("run_powershell", desc.Name);
            Assert.Equal(ToolTier.SystemCall, desc.Tier);
            Assert.False(desc.Scope.RequiresConfirmation);  // the tool raises its OWN rich gate (no double-prompt)
            Assert.True(desc.Scope.IsDangerous);            // FsWrite ⇒ readiness-gated registration
            Assert.True(desc.Scope.TouchesUntrustedContent);

            var enforcer = new CapabilityEnforcer();
            enforcer.EnsureScopeConsistent(desc);                                  // must not throw
            enforcer.EnsureWithinScope(desc, Json("""{ "script": "Get-Date" }""")); // 'script' is not a path field
        }
        finally { CleanUp(d); }
    }
}
