using System.Text.Json;
using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="BoardRuntime.RunAllSourcesForFirstPaintAsync"/> — the fix for the double-
/// hydration bug: <c>ShowViewTool.RenderSpecAsync</c> used to call the plain
/// <c>RunAllSourcesAsync</c> for first paint without claiming the <c>OnShellReady</c>
/// suppression flags, so the shell's <c>{type:"ready"}</c> frame (arriving ~1.3s later) always
/// re-ran every source a second time. These tests exercise the new first-paint entry point
/// through the SAME public surface as <c>OnShellReady_*</c> in <see cref="BoardRuntimeTests"/>
/// (a source-call counter), proving a ready frame arriving either DURING or AFTER first-paint
/// hydration does not trigger a redundant second run.
/// </summary>
public sealed class BoardRuntimeFirstPaintHydrationTests
{
    private static (BoardRuntime Runtime, List<string> Messages) MakeRuntime(
        string specJson,
        Func<string, JsonElement?, CancellationToken, Task<string>>? runner = null,
        Func<string, bool>? isReadOnly = null,
        int minIntervalMsOverride = 100,
        int sourceTimeoutMsOverride = 15_000)
    {
        var messages = new List<string>();
        runner ??= (_, _, _) => Task.FromResult("{\"ok\":true}");
        isReadOnly ??= _ => true;
        var rt = new BoardRuntime(specJson, null, runner, isReadOnly, msg => messages.Add(msg),
            minIntervalMsOverride, sourceTimeoutMsOverride);
        return (rt, messages);
    }

    private const string SimpleSpec = """
        {
          "v": 2,
          "title": "Test",
          "sources": {
            "prices": { "tool": "get_prices", "args": { "symbol": "BTC" }, "bind": "priceData" }
          },
          "body": [ { "t": "stat", "label": "BTC", "value": "$.priceData.price" } ]
        }
        """;

    private const string EmptySourcesSpec = """
        { "v": 2, "title": "Test", "body": [ { "t": "text", "content": "hi" } ] }
        """;

    private static async Task WaitForAsync(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
    }

    [Fact]
    public async Task FirstPaint_RunsEverySource_LikeRunAllSourcesAsync()
    {
        int calls = 0;
        var (rt, messages) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult("{\"price\":42}"); });

        await rt.RunAllSourcesForFirstPaintAsync();

        Assert.Equal(1, calls);
        Assert.Contains(messages, m => m.Contains("\"type\":\"data\"") && m.Contains("42"));
        rt.Dispose();
    }

    [Fact]
    public async Task FirstPaint_EmptySources_CompletesImmediately_NoThrow()
    {
        var (rt, _) = MakeRuntime(EmptySourcesSpec);
        await rt.RunAllSourcesForFirstPaintAsync(); // must not throw
        rt.Dispose();
    }

    [Fact]
    public async Task FirstPaint_SourceThrows_PostsErrorFrame_LikeRunSafe()
    {
        var (rt, messages) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => throw new InvalidOperationException("boom"));

        await rt.RunAllSourcesForFirstPaintAsync();

        var errors = messages
            .Select(m => JsonDocument.Parse(m).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "error")
            .ToList();
        Assert.Single(errors);
        Assert.Contains("boom", errors[0].GetProperty("message").GetString());
        rt.Dispose();
    }

    [Fact]
    public async Task FirstPaintThenLaterReady_DoesNotDoubleRun_TheProvenBug()
    {
        // The exact bug: ShowViewTool's inline first-paint hydration completes, THEN (~1.3s later
        // in production) the shell posts {type:"ready"}. Before the fix, OnShellReady saw both
        // suppression flags false and re-ran every source a second time.
        int calls = 0;
        var (rt, _) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult("{\"price\":1}"); });

        await rt.RunAllSourcesForFirstPaintAsync();
        Assert.Equal(1, calls);

        rt.OnShellReady();
        await Task.Delay(120); // give a wrongly-triggered second run time to happen
        Assert.Equal(1, calls); // NOT 2 — the ready frame must not re-hydrate

        rt.Dispose();
    }

    [Fact]
    public async Task FirstPaintStillInFlight_ConcurrentOnShellReady_DoesNotStartASecondRun()
    {
        // A ready frame arriving WHILE first paint is still hydrating (the race the fix targets
        // directly — _shellHydrationInFlight is claimed synchronously before the method returns).
        int calls = 0;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (rt, _) = MakeRuntime(SimpleSpec,
            runner: (_, _, token) =>
            {
                Interlocked.Increment(ref calls);
                return gate.Task.WaitAsync(token);
            });

        Task firstPaint = rt.RunAllSourcesForFirstPaintAsync();
        await WaitForAsync(() => calls >= 1); // the source run has started (in flight)

        rt.OnShellReady(); // must see _shellHydrationInFlight and NOT start a second run
        await Task.Delay(80);
        Assert.Equal(1, calls); // still just the one in-flight call, no concurrent second run

        gate.TrySetResult("{\"price\":1}");
        await firstPaint;
        await Task.Delay(50);
        Assert.Equal(1, calls); // completing it didn't retroactively trigger a second run either

        rt.Dispose();
    }
}
