using System.Collections.Concurrent;
using System.Text.Json;
using Axon.Core;
using Axon.Execution;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers the delegated-build engine (AXON_PRD.md — code-as-action), fully OFFLINE (no real claude.exe, no paid
/// calls): the pure <see cref="ClaudeStreamParser"/> over canned stream-json; <see cref="BuildJobManager"/>'s
/// run→audit→BuildDone with a FAKE launcher; <see cref="BuildActivityService"/>; and
/// <see cref="DelegatedBuildTool"/>'s ONE §12 gate + launch-or-not with a fake gate/launcher. The build runs on the
/// user's Claude Code SUBSCRIPTION (not the metered API), so there is no spend reservation/commit to assert.
/// </summary>
public sealed class DelegatedBuildTests
{
    // ── fakes ──────────────────────────────────────────────────────────────────
    private sealed class FakeLauncher : IBuildLauncher
    {
        private readonly BuildOutcome _result;
        public int Calls;
        public FakeLauncher(BuildOutcome result) => _result = result;
        public Task<BuildOutcome> RunAsync(BuildSpec spec, Action<string>? onProgress, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            onProgress?.Invoke("working…");
            return Task.FromResult(_result with { BuildId = spec.BuildId, Name = spec.Name, WorkspaceDir = spec.WorkspaceDir });
        }
    }

    private sealed class FakeAudit : IAuditLog
    {
        public ConcurrentQueue<string> Actions { get; } = new();
        private long _seq;
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
        { Actions.Enqueue(action); return Task.FromResult(Interlocked.Increment(ref _seq)); }
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(_seq);
    }

    private sealed class FakeGate : IConfirmationGate
    {
        private readonly bool _approve;
        public int Requests;
        public FakeGate(bool approve) => _approve = approve;
        public Task<bool> RequestAsync(ConfirmationRequest r, CancellationToken ct = default) { Interlocked.Increment(ref Requests); _ = ConfirmationNeeded; return Task.FromResult(_approve); }
#pragma warning disable CS0067
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
#pragma warning restore CS0067
    }

    private static BuildOutcome Outcome(bool success, decimal cost) =>
        new("id", "name", "ws", ExitCode: success ? 0 : 1, Success: success, FilesChanged: 3, ActualUsd: cost, StderrTail: "", ResultText: "built it");

    private static string NewBuildRoot(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-build-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
    private static void CleanUp(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } }
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    // ── ClaudeStreamParser ────────────────────────────────────────────────────────

    [Fact]
    public void Parser_TracksSession_Edits_Cost_AndResult()
    {
        var p = new ClaudeStreamParser();
        p.Feed("""{"type":"system","subtype":"init","session_id":"sess-1"}""");
        p.Feed("""{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Write"}]}}""");
        p.Feed("""{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Edit"}]}}""");
        p.Feed("""{"type":"result","subtype":"success","is_error":false,"total_cost_usd":0.0653,"num_turns":2,"result":"Created the app."}""");

        Assert.Equal("sess-1", p.SessionId);
        Assert.Equal(2, p.FilesTouched);
        Assert.True(p.Completed);
        Assert.True(p.Success);
        Assert.Equal(0.0653m, p.CostUsd);
        Assert.Equal("Created the app.", p.ResultText);
    }

    [Fact]
    public void Parser_Failure_AndPartialLines_AreHandled()
    {
        var p = new ClaudeStreamParser();
        Assert.False(p.Feed("{\"type\":\"resu"));   // partial JSON — ignored, no throw
        Assert.False(p.Feed("not json at all"));     // ignored
        p.Feed("""{"type":"result","subtype":"error","is_error":true,"total_cost_usd":0.01}""");
        Assert.True(p.Completed);
        Assert.False(p.Success);
    }

    // ── BuildActivityService ───────────────────────────────────────────────────────

    [Fact]
    public async Task ActivityService_NullWhenIdle()
    {
        var mgr = new BuildJobManager(new FakeLauncher(Outcome(true, 0.1m)), new FakeAudit());
        await using (mgr)
            Assert.Null(await new BuildActivityService(mgr).GetNextActiveAsync());
    }

    // ── BuildJobManager ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Manager_Runs_Audits_AndFiresBuildDone()
    {
        var launcher = new FakeLauncher(Outcome(true, 0.12m));
        var audit = new FakeAudit();
        await using var mgr = new BuildJobManager(launcher, audit);

        var done = new TaskCompletionSource<BuildOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.BuildDone += o => done.TrySetResult(o);
        mgr.Start(new BuildSpec("b1", "thing", "ws", "plan", "claude-sonnet-4-6", MaxTurns: 10));

        BuildOutcome outcome = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.Success);
        Assert.Equal(1, launcher.Calls);
        Assert.Contains("build.completed:ok", audit.Actions);  // subscription usage recorded as informational
        Assert.Empty(mgr.ActiveBuilds());                      // cleared after completion
    }

    [Fact]
    public async Task Manager_Failure_FiresBuildDone_WithError()
    {
        var launcher = new FakeLauncher(Outcome(false, 0m));
        var audit = new FakeAudit();
        await using var mgr = new BuildJobManager(launcher, audit);
        var done = new TaskCompletionSource<BuildOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.BuildDone += o => done.TrySetResult(o);
        mgr.Start(new BuildSpec("b1", "t", "ws", "plan", "m", 10));
        BuildOutcome outcome = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(outcome.Success);
        Assert.Contains("build.completed:error", audit.Actions);
    }

    // ── DelegatedBuildTool ────────────────────────────────────────────────────────

    [Fact]
    public async Task Tool_Approved_Launches_AndAuditsStarted()
    {
        var root = NewBuildRoot(out var dir);
        try
        {
            var launcher = new FakeLauncher(Outcome(true, 0.1m));
            var audit = new FakeAudit();
            await using var mgr = new BuildJobManager(launcher, audit);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mgr.BuildDone += _ => done.TrySetResult();
            var tool = new DelegatedBuildTool(mgr, new FakeGate(approve: true), audit, root, "claude-sonnet-4-6");

            var res = await tool.ExecuteAsync("u1", Json("""{ "capability": "build a calculator", "workspace_name": "calc" }"""));

            Assert.False(res.IsError);
            Assert.Contains("Build started", res.Content);
            Assert.Contains("build.requested", audit.Actions);
            Assert.Contains("build.started", audit.Actions);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); // the background job actually launched
            Assert.Equal(1, launcher.Calls);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Tool_ExistingTargetDir_RunsInPlace_AndIsNotDeleted()
    {
        var root = NewBuildRoot(out var dir);
        string proj = Path.Combine(dir, "myproj");
        Directory.CreateDirectory(proj);
        try
        {
            var launcher = new FakeLauncher(Outcome(true, 0m));
            var audit = new FakeAudit();
            await using var mgr = new BuildJobManager(launcher, audit);
            var done = new TaskCompletionSource<BuildOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            mgr.BuildDone += o => done.TrySetResult(o);
            // writeRoots allows the temp dir → the existing proj under it is permitted.
            var tool = new DelegatedBuildTool(mgr, new FakeGate(approve: true), audit, root, "sonnet", new[] { dir });

            string projFwd = proj.Replace("\\", "/"); // forward slashes → valid JSON; tool GetFullPath-normalizes
            var res = await tool.ExecuteAsync("u1", Json("{ \"capability\": \"polish it\", \"target_dir\": \"" + projFwd + "\" }"));

            Assert.False(res.IsError);
            BuildOutcome outcome = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(Path.GetFullPath(proj), outcome.WorkspaceDir); // ran IN the existing folder, not a fresh GUID one
            Assert.True(Directory.Exists(proj));                        // the user's project is never deleted
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Tool_TargetDir_OutsideAllowedRoots_IsError_NoLaunch()
    {
        var root = NewBuildRoot(out var dir);
        // An existing folder that is NOT under the single allowed root (dir).
        string outside = Path.Combine(Path.GetTempPath(), "axon-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var launcher = new FakeLauncher(Outcome(true, 0m));
            var audit = new FakeAudit();
            await using var mgr = new BuildJobManager(launcher, audit);
            var tool = new DelegatedBuildTool(mgr, new FakeGate(approve: true), audit, root, "sonnet", new[] { dir });

            string outFwd = outside.Replace("\\", "/");
            var res = await tool.ExecuteAsync("u1", Json("{ \"capability\": \"x\", \"target_dir\": \"" + outFwd + "\" }"));

            Assert.True(res.IsError);
            Assert.Contains("allowed folders", res.Content);
            await Task.Delay(120);
            Assert.Equal(0, launcher.Calls);
        }
        finally { CleanUp(dir); try { Directory.Delete(outside, true); } catch { } }
    }

    [Fact]
    public async Task Tool_TargetDir_Missing_IsError()
    {
        var root = NewBuildRoot(out var dir);
        try
        {
            await using var mgr = new BuildJobManager(new FakeLauncher(Outcome(true, 0m)), new FakeAudit());
            var tool = new DelegatedBuildTool(mgr, new FakeGate(approve: true), new FakeAudit(), root, "sonnet", new[] { dir });
            string ghost = Path.Combine(dir, "does-not-exist").Replace("\\", "/");
            var res = await tool.ExecuteAsync("u1", Json("{ \"capability\": \"x\", \"target_dir\": \"" + ghost + "\" }"));
            Assert.True(res.IsError);
            Assert.Contains("couldn't find", res.Content);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Tool_Declined_DoesNotLaunch()
    {
        var root = NewBuildRoot(out var dir);
        try
        {
            var launcher = new FakeLauncher(Outcome(true, 0.1m));
            var audit = new FakeAudit();
            await using var mgr = new BuildJobManager(launcher, audit);
            var tool = new DelegatedBuildTool(mgr, new FakeGate(approve: false), audit, root, "claude-sonnet-4-6");

            var res = await tool.ExecuteAsync("u1", Json("""{ "capability": "build a calculator" }"""));

            Assert.True(res.IsError);
            Assert.Contains("build.declined", audit.Actions);
            Assert.DoesNotContain("build.started", audit.Actions);
            await Task.Delay(150);
            Assert.Equal(0, launcher.Calls);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Tool_DoesNotSpendMoney()
    {
        // The build runs on the subscription, NOT the metered API: the tool must NOT trip the orchestrator's
        // API spend gate, so its scope reports SpendsMoney=false.
        var root = NewBuildRoot(out var dir);
        try
        {
            await using var mgr = new BuildJobManager(new FakeLauncher(Outcome(true, 0m)), new FakeAudit());
            var tool = new DelegatedBuildTool(mgr, new FakeGate(true), new FakeAudit(), root, "claude-sonnet-4-6");
            Assert.False(tool.Descriptor.Scope.SpendsMoney);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task Tool_MissingCapability_IsError()
    {
        var root = NewBuildRoot(out var dir);
        try
        {
            await using var mgr = new BuildJobManager(new FakeLauncher(Outcome(true, 0m)), new FakeAudit());
            var tool = new DelegatedBuildTool(mgr, new FakeGate(true), new FakeAudit(), root, "claude-sonnet-4-6");
            var res = await tool.ExecuteAsync("u1", Json("{}"));
            Assert.True(res.IsError);
            Assert.Contains("capability", res.Content);
        }
        finally { CleanUp(dir); }
    }
}
