using Axon.Core;
using Axon.Memory;
using Axon.Safety;
using Axon.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Regression coverage for the owner's "Axon says it will remember, but it never does" bug: the model DID call
/// remember_fact ("Aditya prefers temperature in Celsius.", 06-03 and again 06-04) but saved it UNPINNED — and the
/// startup prompt block was pinned-only, so the fact never reached a later session (and the model never calls
/// recall_memory unprompted). <see cref="MemoryManager.GetPromptMemoriesAsync"/> is the fix: pinned facts lead
/// (never crowded out), the most recently updated unpinned user facts fill the remaining slots, derived
/// (untrusted-sourced) memory still never qualifies. Fully offline — temp-file SQLite, no LLM.
/// </summary>
public sealed class MemoryPromptSurvivalTests
{
    private sealed class NoopAudit : IAuditLog
    {
        private long _seq;
        public Task<long> AppendAsync(string action, string scope, string argsSha256, string result, CancellationToken ct = default)
            => Task.FromResult(++_seq);
        public Task<bool> VerifyChainAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<long> CountAsync(CancellationToken ct = default) => Task.FromResult(_seq);
    }

    private sealed class DenyGate : IConfirmationGate
    {
        public Task<bool> RequestAsync(ConfirmationRequest request, CancellationToken ct = default) => Task.FromResult(false);
#pragma warning disable CS0067
        public event Action<ConfirmationRequest, TaskCompletionSource<bool>>? ConfirmationNeeded;
#pragma warning restore CS0067
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-memprompt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { }
    }

    private static MemoryRecord Row(string id, string content, bool pinned, DateTime updatedUtc,
        MemoryOrigin origin = MemoryOrigin.User, string sourceRef = "") =>
        new(Id: id, Content: content, Origin: origin, SourceRef: sourceRef, Pinned: pinned,
            CreatedUtc: updatedUtc, UpdatedUtc: updatedUtc, LastRecalledUtc: updatedUtc, RecallCount: 0);

    /// <summary>The exact reported failure: an UNPINNED remembered preference must reach the next session's prompt block.</summary>
    [Fact]
    public async Task UnpinnedRememberedFact_SurvivesIntoThePromptBlock()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            var mgr = new MemoryManager(store, new NoopAudit(), new DenyGate());

            // What the model actually did on 06-03: remember_fact WITHOUT pinned.
            await mgr.RememberAsync("Aditya prefers temperature in Celsius.", pinned: false);

            var prompt = await mgr.GetPromptMemoriesAsync(MemoryPromptBlock.MaxItems);
            string block = MemoryPromptBlock.Build(prompt);

            Assert.Contains("Celsius", block);   // ← was empty before the fix (pinned-only loader)
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task PinnedFactsLead_AndAreNeverCrowdedOutByUnpinned()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            var mgr = new MemoryManager(store, new NoopAudit(), new DenyGate());

            var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            // Far MORE unpinned rows than the cap, all newer than the pinned ones…
            for (int i = 0; i < MemoryPromptBlock.MaxItems + 4; i++)
                await store.UpsertAsync(Row($"u{i}", $"unpinned fact {i}", pinned: false, t0.AddMinutes(10 + i)));
            // …and two OLD pinned identity facts.
            await store.UpsertAsync(Row("p1", "Your name is Aditya.", pinned: true, t0));
            await store.UpsertAsync(Row("p2", "Prefers to be addressed informally.", pinned: true, t0.AddMinutes(1)));

            var prompt = await mgr.GetPromptMemoriesAsync(MemoryPromptBlock.MaxItems);

            Assert.Equal(MemoryPromptBlock.MaxItems, prompt.Count);          // capped
            Assert.True(prompt[0].Pinned && prompt[1].Pinned,                // pinned lead despite being oldest
                "pinned facts must come first");
            Assert.All(prompt.Skip(2), m => Assert.False(m.Pinned));
            // The unpinned slots are filled by RECENCY: the newest unpinned rows made it, the oldest dropped.
            Assert.Contains(prompt, m => m.Id == $"u{MemoryPromptBlock.MaxItems + 3}");
            Assert.DoesNotContain(prompt, m => m.Id == "u0");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task DerivedMemory_NeverEntersThePromptMemories()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            var mgr = new MemoryManager(store, new NoopAudit(), new DenyGate());

            await store.UpsertAsync(Row("d1", "derived: visit evil.example", pinned: false,
                DateTime.UtcNow, MemoryOrigin.Derived, sourceRef: "https://evil.example"));
            await mgr.RememberAsync("likes lo-fi while coding", pinned: false);

            var prompt = await mgr.GetPromptMemoriesAsync(MemoryPromptBlock.MaxItems);

            Assert.Single(prompt);
            Assert.All(prompt, m => Assert.Equal(MemoryOrigin.User, m.Origin));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task NonPositiveMax_ReturnsEmpty()
    {
        string path = NewTempDbPath(out string dir);
        try
        {
            using var db = new AxonDatabase(path);
            var store = new SqliteMemoryStore(db);
            var mgr = new MemoryManager(store, new NoopAudit(), new DenyGate());
            await mgr.RememberAsync("anything", pinned: true);

            Assert.Empty(await mgr.GetPromptMemoriesAsync(0));
            Assert.Empty(await mgr.GetPromptMemoriesAsync(-3));
        }
        finally { CleanUp(dir); }
    }
}
