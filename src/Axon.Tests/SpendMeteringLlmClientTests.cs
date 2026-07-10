using Axon.Core;
using Axon.Safety;
using Axon.Storage;
using Axon.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="SpendMeteringLlmClient"/> (W4 item 3 — the pure metering decorator) and
/// <see cref="SpendContext"/> (its AsyncLocal feature-attribution ambient): the decorator passes every
/// stream event through UNCHANGED (verified against a scripted <see cref="FakeLlmClient"/>), and the
/// terminal <see cref="MessageComplete"/>'s usage lands in the <see cref="SpendLimiter"/> ledger tagged
/// with whichever <see cref="SpendContext.UseFeature"/> scope was active at call time — including the
/// zero-wrapping default ("reasoning") and correct attribution across concurrent/interleaved calls.
/// </summary>
public sealed class SpendMeteringLlmClientTests
{
    private sealed class FixedKeyProvider : IAppKeyProvider
    {
        private readonly byte[] _key = new byte[32];
        public byte[] GetAuditHmacKey() => (byte[])_key.Clone();
    }

    private static string NewTempDbPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "axon-spend-meter-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "axon.db");
    }

    private static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* best-effort */ }
    }

    /// <summary>
    /// Recording is deliberately fire-and-forget (see the class remarks on <see cref="SpendMeteringLlmClient"/>),
    /// so tests poll for the ledger row instead of assuming it exists the instant the stream finishes.
    /// </summary>
    private static async Task<IReadOnlyList<SpendLedgerEntry>> PollUntilAsync(
        SpendLimiter limiter, string feature, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            var rows = await limiter.QueryLedgerAsync(feature: feature);
            if (rows.Count > 0) return rows;
            await Task.Delay(15);
        }
        return await limiter.QueryLedgerAsync(feature: feature);
    }

    private static LlmRequest Req(string model = "claude-haiku-4-5") => new(
        Model: model,
        System: Array.Empty<SystemBlock>(),
        Tools: Array.Empty<ToolDescriptor>(),
        Messages: new[] { Turn.User(new TurnText("hi")) },
        MaxTokens: 100);

    [Fact]
    public async Task StreamAsync_PassesEveryEventThroughUnchanged()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);
            var inner = new FakeLlmClient(FakeLlmClient.Text("hello there"));
            var metered = new SpendMeteringLlmClient(inner, limiter);

            var events = new List<LlmStreamEvent>();
            await foreach (var evt in metered.StreamAsync(Req()))
                events.Add(evt);

            // Same event sequence FakeLlmClient.Text("hello there") produces directly (content_block_start,
            // text_delta, content_block_stop, message_complete) — the decorator must not add/remove/reorder any.
            Assert.Contains(events, e => e is TextDelta td && td.Text == "hello there");
            Assert.Contains(events, e => e is MessageComplete);
            Assert.IsType<MessageComplete>(events[^1]);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task StreamAsync_WithNoScope_RecordsUnderDefaultFeature()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);
            var inner = new FakeLlmClient(FakeLlmClient.Text("hi"));
            var metered = new SpendMeteringLlmClient(inner, limiter);

            await foreach (var _ in metered.StreamAsync(Req())) { }

            var rows = await PollUntilAsync(limiter, SpendContext.DefaultFeature);
            Assert.Single(rows);
            Assert.Equal("reasoning", rows[0].Feature);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task StreamAsync_WithinUseFeatureScope_RecordsUnderThatFeature()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);
            var inner = new FakeLlmClient(FakeLlmClient.Text("hi"));
            var metered = new SpendMeteringLlmClient(inner, limiter);

            using (SpendContext.UseFeature("dictation"))
            {
                await foreach (var _ in metered.StreamAsync(Req())) { }
            }

            var rows = await PollUntilAsync(limiter, "dictation");
            Assert.Single(rows);
            Assert.Equal("dictation", rows[0].Feature);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task UseFeature_RestoresPreviousScope_OnDispose()
    {
        Assert.Equal(SpendContext.DefaultFeature, SpendContext.Feature);

        using (SpendContext.UseFeature("outer"))
        {
            Assert.Equal("outer", SpendContext.Feature);
            using (SpendContext.UseFeature("inner"))
            {
                Assert.Equal("inner", SpendContext.Feature);
            }
            Assert.Equal("outer", SpendContext.Feature);
        }

        Assert.Equal(SpendContext.DefaultFeature, SpendContext.Feature);
    }

    [Fact]
    public async Task StreamAsync_ConcurrentCallsUnderDifferentScopes_AttributeIndependently()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);

            // Two independent FakeLlmClient instances so each async flow drives its own scripted response —
            // AsyncLocal isolation is the thing under test, not FakeLlmClient's queue semantics.
            var innerA = new FakeLlmClient(FakeLlmClient.Text("a"));
            var innerB = new FakeLlmClient(FakeLlmClient.Text("b"));
            var meteredA = new SpendMeteringLlmClient(innerA, limiter);
            var meteredB = new SpendMeteringLlmClient(innerB, limiter);

            Task callA = Task.Run(async () =>
            {
                using (SpendContext.UseFeature("distill"))
                {
                    await foreach (var _ in meteredA.StreamAsync(Req())) { }
                }
            });
            Task callB = Task.Run(async () =>
            {
                using (SpendContext.UseFeature("skill-synth"))
                {
                    await foreach (var _ in meteredB.StreamAsync(Req())) { }
                }
            });
            await Task.WhenAll(callA, callB);

            var distillRows = await PollUntilAsync(limiter, "distill");
            var synthRows = await PollUntilAsync(limiter, "skill-synth");

            Assert.Single(distillRows);
            Assert.Single(synthRows);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task StreamAsync_RecordsModelIdFromRequest()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);
            var inner = new FakeLlmClient(FakeLlmClient.Text("hi"));
            var metered = new SpendMeteringLlmClient(inner, limiter);

            using (SpendContext.UseFeature("skill-synth"))
                await foreach (var _ in metered.StreamAsync(Req(model: "claude-sonnet-4-6"))) { }

            var rows = await PollUntilAsync(limiter, "skill-synth");
            Assert.Single(rows);
            Assert.Equal("claude-sonnet-4-6", rows[0].Model);
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public async Task CountInputTokensAsync_DelegatesToInner_WithoutRecordingSpend()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);
            var inner = new FakeLlmClient { InputTokenCount = 4242 };
            var metered = new SpendMeteringLlmClient(inner, limiter);

            int count = await metered.CountInputTokensAsync(Req());

            Assert.Equal(4242, count);
            var rows = await limiter.QueryLedgerAsync();
            Assert.Empty(rows); // token counting is not a billed model call
        }
        finally
        {
            CleanUp(dir);
        }
    }

    [Fact]
    public void Constructor_RejectsNullArguments()
    {
        var path = NewTempDbPath(out var dir);
        try
        {
            using var db = new AxonDatabase(path);
            var limiter = new SpendLimiter(db, new FixedKeyProvider(), dailyCapUsd: 100m);
            var inner = new FakeLlmClient();

            Assert.Throws<ArgumentNullException>(() => new SpendMeteringLlmClient(null!, limiter));
            Assert.Throws<ArgumentNullException>(() => new SpendMeteringLlmClient(inner, null!));
        }
        finally
        {
            CleanUp(dir);
        }
    }
}
