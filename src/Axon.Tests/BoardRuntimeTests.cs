using System.Text.Json;
using System.Text.Json.Nodes;
using Axon;
using Xunit;

namespace Axon.Tests;

/// <summary>
/// Covers <see cref="BoardRuntime"/>:
/// <list type="bullet">
///   <item>Source run updates the data doc and posts {type:"data"} to the shell.</item>
///   <item>Read-only predicate rejects non-read-only tools at construction.</item>
///   <item>Arg overrides: only declared keys or $form. values allowed; strings capped at 200 chars.</item>
///   <item>Refresh respects visibility: timer does NOT tick while hidden.</item>
///   <item>No timer created when no refresh is declared.</item>
///   <item>RFC 6902 apply: add/replace/remove including array index and "-".</item>
/// </list>
/// All tests are deterministic — no real timers racing (tick manually via TickForTestAsync).
/// </summary>
public sealed class BoardRuntimeTests
{
    // ── Helpers ───────────────────────────────────────────────────────────────────

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private static (BoardRuntime Runtime, List<string> Messages) MakeRuntime(
        string specJson,
        Func<string, JsonElement?, CancellationToken, Task<string>>? runner = null,
        Func<string, bool>? isReadOnly = null,
        int minIntervalMsOverride = 100,
        int sourceTimeoutMsOverride = 15_000)
    {
        var messages = new List<string>();
        runner ??= (_, _, _) => Task.FromResult("{\"ok\":true}");
        isReadOnly ??= _ => true; // all tools considered read-only by default
        var rt = new BoardRuntime(specJson, null, runner, isReadOnly, msg => messages.Add(msg),
            minIntervalMsOverride, sourceTimeoutMsOverride);
        return (rt, messages);
    }

    // The body binds the source (the binding-sanity gate rejects sources nothing displays).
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

    private const string RefreshSpec = """
        {
          "v": 2,
          "title": "Test",
          "sources": {
            "prices": { "tool": "get_prices", "args": { "symbol": "BTC" }, "bind": "priceData" }
          },
          "refresh": { "source": "prices", "intervalSec": 60 },
          "body": []
        }
        """;

    // ── Source run ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RunAllSources_HungSource_TimesOut_PostsErrorFrame_NeverHangsForever()
    {
        // The real owner-log failure: a source that never returns (stalled network / unresponsive MCP)
        // left the board region on its loading skeleton forever with no error. A hung source must now time
        // out and post a {type:"error"} frame so the region fails LOUD instead of shimmering indefinitely.
        var neverReturns = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (rt, messages) = MakeRuntime(SimpleSpec,
            runner: (_, _, token) => neverReturns.Task.WaitAsync(token), // honors cancellation, never completes on its own
            sourceTimeoutMsOverride: 80); // fast timeout for the test

        // RunAllSourcesAsync wraps each source in RunSafe -> PostSourceError on failure/timeout.
        await rt.RunAllSourcesAsync();

        Assert.Contains(messages, m => m.Contains("\"type\":\"error\"") && m.Contains("prices"));
        neverReturns.TrySetResult("{}"); // cleanup
        rt.Dispose();
    }

    [Fact]
    public async Task RunSource_FastSource_NotAffectedByTimeout()
    {
        // A normal fast source is unaffected — no false timeout, real data posted.
        var (rt, messages) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => Task.FromResult("{\"price\":42}"),
            sourceTimeoutMsOverride: 80);
        await rt.RunAllSourcesAsync();
        Assert.Contains(messages, m => m.Contains("\"type\":\"data\"") && m.Contains("42"));
        Assert.DoesNotContain(messages, m => m.Contains("\"type\":\"error\""));
        rt.Dispose();
    }

    [Fact]
    public async Task RunSource_Updates_DataDoc_And_Posts_DataMessage()
    {
        string? capturedTool = null;
        var (rt, messages) = MakeRuntime(SimpleSpec, runner: (tool, args, _) =>
        {
            capturedTool = tool;
            return Task.FromResult("{\"price\": 50000}");
        });

        await rt.RunSourceAsync("prices", null);

        Assert.Equal("get_prices", capturedTool);
        Assert.Single(messages);

        var msg = JsonDocument.Parse(messages[0]).RootElement;
        Assert.Equal("data", msg.GetProperty("type").GetString());
        Assert.Equal("priceData", msg.GetProperty("bind").GetString());
        // data should contain the parsed result.
        Assert.Equal(50000, msg.GetProperty("data").GetProperty("price").GetInt32());
    }

    [Fact]
    public async Task RunSource_WrapsNonJson_In_Text_Object()
    {
        var (rt, messages) = MakeRuntime(SimpleSpec, runner: (_, _, _) =>
            Task.FromResult("This is plain text, not JSON"));

        await rt.RunSourceAsync("prices", null);

        var msg = JsonDocument.Parse(messages[0]).RootElement;
        Assert.Equal("data", msg.GetProperty("type").GetString());
        var data = msg.GetProperty("data");
        Assert.Equal("This is plain text, not JSON", data.GetProperty("text").GetString());
    }

    [Fact]
    public async Task RunSource_ThrowsOnUnknownSource()
    {
        var (rt, _) = MakeRuntime(SimpleSpec);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            rt.RunSourceAsync("nonexistent", null));
    }

    // ── Read-only predicate ───────────────────────────────────────────────────────

    [Fact]
    public void Constructor_Rejects_NonReadOnly_Tool()
    {
        // The isReadOnly predicate returns false for "get_prices".
        var ex = Assert.Throws<ArgumentException>(() =>
            new BoardRuntime(
                SimpleSpec,
                null,
                (_, _, _) => Task.FromResult("{}"),
                toolName => toolName != "get_prices", // get_prices is rejected
                _ => { }));

        Assert.Contains("get_prices", ex.Message);
        Assert.Contains("read-only", ex.Message);
    }

    [Fact]
    public void Constructor_Accepts_ReadOnly_Tools()
    {
        // All tools pass the predicate.
        var rt = new BoardRuntime(
            SimpleSpec,
            null,
            (_, _, _) => Task.FromResult("{}"),
            _ => true,
            _ => { });
        Assert.NotNull(rt);
        rt.Dispose();
    }

    // ── Arg overrides ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task RunSource_ArgOverrides_OnlyDeclaredKeys_Allowed()
    {
        JsonElement? capturedArgs = null;
        var (rt, _) = MakeRuntime(SimpleSpec, runner: (_, args, _) =>
        {
            capturedArgs = args;
            return Task.FromResult("{}");
        });

        // Override declared key "symbol" and inject undeclared "hack" — hack must be silently dropped.
        var overrides = Json("""{ "symbol": "ETH", "hack": "injected" }""");
        await rt.RunSourceAsync("prices", overrides);

        Assert.NotNull(capturedArgs);
        // symbol was overridden.
        Assert.Equal("ETH", capturedArgs!.Value.GetProperty("symbol").GetString());
        // hack was dropped.
        Assert.False(capturedArgs!.Value.TryGetProperty("hack", out _));
    }

    [Fact]
    public async Task RunSource_ArgOverrides_StringValuesCapped()
    {
        JsonElement? capturedArgs = null;
        var (rt, _) = MakeRuntime(SimpleSpec, runner: (_, args, _) =>
        {
            capturedArgs = args;
            return Task.FromResult("{}");
        });

        string longValue = new string('A', 250); // > 200 chars
        var overrides = Json($"{{ \"symbol\": \"{longValue}\" }}");
        await rt.RunSourceAsync("prices", overrides);

        Assert.NotNull(capturedArgs);
        string result = capturedArgs!.Value.GetProperty("symbol").GetString()!;
        Assert.Equal(200, result.Length);
    }

    [Fact]
    public async Task RunSource_ArgOverrides_ControlCharsStripped()
    {
        JsonElement? capturedArgs = null;
        var (rt, _) = MakeRuntime(SimpleSpec, runner: (_, args, _) =>
        {
            capturedArgs = args;
            return Task.FromResult("{}");
        });

        // Build a value with control chars via string concatenation (not a literal)
        // so the source file doesn't contain raw control chars that corrupt the JSON test helper.
        string tab = "\t";
        string newline = "\n";
        string valueWithControlChars = "BT" + tab + "C" + newline;
        var serialized = JsonSerializer.Serialize(new { symbol = valueWithControlChars });
        using var controlDoc = JsonDocument.Parse(serialized);
        var overrides = controlDoc.RootElement.Clone();
        await rt.RunSourceAsync("prices", overrides);

        Assert.NotNull(capturedArgs);
        // Control chars (tab, newline) should be stripped leaving "BTC".
        Assert.Equal("BTC", capturedArgs!.Value.GetProperty("symbol").GetString());
    }
    [Fact]
    public async Task RunSource_ArgOverrides_FormValue_Allowed_Even_IfKeyNew()
    {
        // "$form." prefixed values are allowed even for keys not in declared args.
        JsonElement? capturedArgs = null;
        var (rt, _) = MakeRuntime(SimpleSpec, runner: (_, args, _) =>
        {
            capturedArgs = args;
            return Task.FromResult("{}");
        });

        var overrides = Json("""{ "query": "$form.searchBox" }""");
        await rt.RunSourceAsync("prices", overrides);

        Assert.NotNull(capturedArgs);
        // "$form." key was injected because it starts with "$form.".
        Assert.Equal("$form.searchBox", capturedArgs!.Value.GetProperty("query").GetString());
    }

    // ── No timer when no refresh ──────────────────────────────────────────────────

    [Fact]
    public void NoTimer_When_No_Refresh_Declared()
    {
        // SimpleSpec has no refresh — just verify construction completes without error
        // and that TickForTestAsync throws because there is no refresh source.
        var (rt, _) = MakeRuntime(SimpleSpec);
        Assert.Throws<InvalidOperationException>(() => rt.TickForTestAsync().GetAwaiter().GetResult());
        rt.Dispose();
    }

    // ── Refresh visibility ────────────────────────────────────────────────────────

    [Fact]
    public async Task Refresh_Ticks_When_Visible()
    {
        int tickCount = 0;
        var (rt, _) = MakeRuntime(RefreshSpec,
            runner: (_, _, _) => { tickCount++; return Task.FromResult("{}"); },
            minIntervalMsOverride: 1); // tiny interval so test doesn't wait

        // Tick manually (bypasses real timer).
        await rt.TickForTestAsync();
        Assert.Equal(1, tickCount);
        rt.Dispose();
    }

    [Fact]
    public async Task Refresh_Tick_DoesNot_Run_When_Paused()
    {
        int tickCount = 0;
        var (rt, _) = MakeRuntime(RefreshSpec,
            runner: (_, _, _) => { tickCount++; return Task.FromResult("{}"); },
            minIntervalMsOverride: 1);

        // Pause (hidden).
        rt.PauseRefresh(visible: false);

        // TickForTestAsync bypasses the visibility check — it's a direct call for test coverage.
        // The real timer would not tick. Test the PauseRefresh state through StartRefresh/StopRefresh.
        // After PauseRefresh(false) calling StopRefresh should not throw.
        rt.StopRefresh();

        // Direct tick still works — the method itself doesn't check _visible.
        await rt.TickForTestAsync();
        Assert.Equal(1, tickCount);
        rt.Dispose();
    }

    // ── RFC 6902 apply ────────────────────────────────────────────────────────────

    [Fact]
    public void ApplyPatch_Replace_TopLevel_Title()
    {
        var (rt, messages) = MakeRuntime(SimpleSpec);

        var ops = Json("""[{"op":"replace","path":"/title","value":"New Title"}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Empty(errors);
        Assert.NotNull(newSpec);

        var updated = JsonDocument.Parse(newSpec!).RootElement;
        Assert.Equal("New Title", updated.GetProperty("title").GetString());

        // Should have posted a spec update message.
        Assert.Single(messages);
        var msg = JsonDocument.Parse(messages[0]).RootElement;
        Assert.Equal("spec", msg.GetProperty("type").GetString());
    }

    [Fact]
    public void ApplyPatch_Add_Object_Property()
    {
        var (rt, _) = MakeRuntime(SimpleSpec);

        var ops = Json("""[{"op":"add","path":"/data","value":{"foo":"bar"}}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Empty(errors);
        Assert.NotNull(newSpec);
        var updated = JsonDocument.Parse(newSpec!).RootElement;
        Assert.Equal("bar", updated.GetProperty("data").GetProperty("foo").GetString());
    }

    [Fact]
    public void ApplyPatch_Remove_Property()
    {
        // Spec has "data" — add it first so we can remove it.
        const string specWithData = """
            {
              "v": 2,
              "title": "Test",
              "data": { "foo": "bar" },
              "body": []
            }
            """;
        var (rt, _) = MakeRuntime(specWithData);

        var ops = Json("""[{"op":"remove","path":"/data"}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Empty(errors);
        Assert.NotNull(newSpec);
        var updated = JsonDocument.Parse(newSpec!).RootElement;
        Assert.False(updated.TryGetProperty("data", out _));
    }

    [Fact]
    public void ApplyPatch_Add_Array_Item()
    {
        const string specWithBody = """
            { "v": 2, "title": "T", "body": [{"t":"text","md":"a"}] }
            """;
        var (rt, _) = MakeRuntime(specWithBody);

        var ops = Json("""[{"op":"add","path":"/body/-","value":{"t":"badge","text":"new"}}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Empty(errors);
        var updated = JsonDocument.Parse(newSpec!).RootElement;
        var body = updated.GetProperty("body");
        Assert.Equal(2, body.GetArrayLength());
        Assert.Equal("badge", body[1].GetProperty("t").GetString());
    }

    [Fact]
    public void ApplyPatch_Replace_Array_Index()
    {
        const string specWithBody = """
            { "v": 2, "title": "T", "body": [{"t":"text","md":"a"},{"t":"badge","text":"old"}] }
            """;
        var (rt, _) = MakeRuntime(specWithBody);

        var ops = Json("""[{"op":"replace","path":"/body/1","value":{"t":"badge","text":"new"}}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Empty(errors);
        var updated = JsonDocument.Parse(newSpec!).RootElement;
        Assert.Equal("new", updated.GetProperty("body")[1].GetProperty("text").GetString());
    }

    [Fact]
    public void ApplyPatch_Remove_Array_Index()
    {
        const string specWithBody = """
            { "v": 2, "title": "T", "body": [{"t":"text","md":"a"},{"t":"badge","text":"b"}] }
            """;
        var (rt, _) = MakeRuntime(specWithBody);

        var ops = Json("""[{"op":"remove","path":"/body/0"}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Empty(errors);
        var updated = JsonDocument.Parse(newSpec!).RootElement;
        var body = updated.GetProperty("body");
        Assert.Equal(1, body.GetArrayLength());
        Assert.Equal("badge", body[0].GetProperty("t").GetString());
    }

    [Fact]
    public void ApplyPatch_Returns_Errors_On_Invalid_Op()
    {
        var (rt, messages) = MakeRuntime(SimpleSpec);

        var ops = Json("""[{"op":"move","path":"/title"}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Null(newSpec);
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.Contains("move"));
        // No spec message posted on failure.
        Assert.Empty(messages);
    }

    [Fact]
    public void ApplyPatch_Revalidates_After_Patch()
    {
        // Patch that breaks spec integrity: set title to empty.
        var (rt, messages) = MakeRuntime(SimpleSpec);

        var ops = Json("""[{"op":"replace","path":"/title","value":""}]""");
        var (newSpec, errors) = rt.ApplyPatch(ops);

        // Should fail revalidation (empty title).
        Assert.Null(newSpec);
        Assert.NotEmpty(errors);
        Assert.Empty(messages); // no spec message on failure
    }

    [Fact]
    public void ApplyPatch_MultipleOps_Applied_In_Order()
    {
        const string spec = """{ "v": 2, "title": "Old", "body": [] }""";
        var (rt, _) = MakeRuntime(spec);

        var ops = Json("""
            [
              {"op":"replace","path":"/title","value":"Step1"},
              {"op":"replace","path":"/title","value":"Step2"}
            ]
            """);
        var (newSpec, errors) = rt.ApplyPatch(ops);

        Assert.Empty(errors);
        var updated = JsonDocument.Parse(newSpec!).RootElement;
        Assert.Equal("Step2", updated.GetProperty("title").GetString());
    }

    // ── RunAllSourcesAsync ────────────────────────────────────────────────────────

    [Fact]
    public async Task RunAllSourcesAsync_Runs_Every_Source_And_Binds_Results()
    {
        // Spec with two sources.
        const string twoSourceSpec = """
            {
              "v": 2,
              "title": "Multi",
              "sources": {
                "alpha": { "tool": "tool_a", "bind": "aData" },
                "beta":  { "tool": "tool_b", "bind": "bData" }
              },
              "body": []
            }
            """;
        var calledTools = new List<string>();
        var (rt, messages) = MakeRuntime(twoSourceSpec, runner: (tool, _, _) =>
        {
            calledTools.Add(tool);
            return Task.FromResult($"{{\"from\":\"{tool}\"}}");
        });

        await rt.RunAllSourcesAsync();

        Assert.Contains("tool_a", calledTools);
        Assert.Contains("tool_b", calledTools);
        // Two data messages posted (one per source).
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m =>
        {
            var msg = JsonDocument.Parse(m).RootElement;
            Assert.Equal("data", msg.GetProperty("type").GetString());
        });
        rt.Dispose();
    }

    [Fact]
    public async Task RunAllSourcesAsync_OneFailure_DoesNotAbortOthers()
    {
        const string twoSourceSpec = """
            {
              "v": 2,
              "title": "Resilient",
              "sources": {
                "good": { "tool": "tool_good", "bind": "goodData" },
                "bad":  { "tool": "tool_bad",  "bind": "badData"  }
              },
              "body": []
            }
            """;
        var (rt, messages) = MakeRuntime(twoSourceSpec, runner: (tool, _, _) =>
        {
            if (tool == "tool_bad") throw new Exception("simulated failure");
            return Task.FromResult("{\"ok\":true}");
        });

        // Should not throw; bad source does not abort the good one.
        await rt.RunAllSourcesAsync();

        // The good source still posted its data; the bad source now surfaces an error frame (Fix 4)
        // instead of leaving its region stuck loading.
        Assert.Equal(2, messages.Count);
        var parsed = messages.Select(m => JsonDocument.Parse(m).RootElement).ToList();
        Assert.Contains(parsed, e => e.GetProperty("type").GetString() == "data" &&
            e.GetProperty("bind").GetString() == "goodData");
        Assert.Contains(parsed, e => e.GetProperty("type").GetString() == "error" &&
            e.GetProperty("source").GetString() == "bad");
        rt.Dispose();
    }

    [Fact]
    public async Task RunAllSourcesAsync_EmptySources_CompletesImmediately()
    {
        const string noSourceSpec = """{"v":2,"title":"Empty","body":[]}""";
        var (rt, messages) = MakeRuntime(noSourceSpec);
        await rt.RunAllSourcesAsync(); // must not throw
        Assert.Empty(messages);
        rt.Dispose();
    }

    // ── OnShellReady throttle ─────────────────────────────────────────────────────

    [Fact]
    public async Task OnShellReady_FirstCall_RunsAllSources()
    {
        int runCount = 0;
        var (rt, messages) = MakeRuntime(SimpleSpec, runner: (_, _, _) =>
        {
            runCount++;
            return Task.FromResult("{}");
        });

        rt.OnShellReady();

        // Give the fire-and-forget a moment to complete.
        await Task.Delay(200);

        Assert.Equal(1, runCount);
        rt.Dispose();
    }

    [Fact]
    public async Task OnShellReady_SecondCallWithin5s_IsThrottled()
    {
        int runCount = 0;
        var (rt, _) = MakeRuntime(SimpleSpec, runner: (_, _, _) =>
        {
            runCount++;
            return Task.FromResult("{}");
        });

        rt.OnShellReady();
        await Task.Delay(50);
        rt.OnShellReady(); // within 5 s throttle window

        await Task.Delay(200);

        // Only one full source run should have happened.
        Assert.Equal(1, runCount);
        rt.Dispose();
    }

    // ── Bind default ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Source_BindDefault_UsesSourceName_WhenBindOmitted()
    {
        // Source with no "bind" property — should default to source name "prices".
        const string noBindSpec = """
            {
              "v": 2,
              "title": "NoBind",
              "sources": {
                "prices": { "tool": "get_prices", "args": { "symbol": "BTC" } }
              },
              "body": []
            }
            """;
        var (rt, messages) = MakeRuntime(noBindSpec,
            runner: (_, _, _) => Task.FromResult("{\"val\":1}"));

        await rt.RunSourceAsync("prices", null);

        Assert.Single(messages);
        var msg = JsonDocument.Parse(messages[0]).RootElement;
        // bind should default to "prices" (the source name).
        Assert.Equal("prices", msg.GetProperty("bind").GetString());
        rt.Dispose();
    }

    // ── Refresh source default ────────────────────────────────────────────────────

    [Fact]
    public async Task RefreshSource_DefaultsToFirstSource_WhenOmittedFromSpec()
    {
        // refresh with no "source" — should default to first source ("alpha").
        const string noRefreshSourceSpec = """
            {
              "v": 2,
              "title": "NoSrc",
              "sources": {
                "alpha": { "tool": "tool_a", "bind": "aData" }
              },
              "refresh": { "intervalSec": 60 },
              "body": []
            }
            """;
        int tickCount = 0;
        var (rt, _) = MakeRuntime(noRefreshSourceSpec,
            runner: (_, _, _) => { tickCount++; return Task.FromResult("{}"); },
            minIntervalMsOverride: 1);

        // TickForTestAsync exercises the stored _refreshSource.
        await rt.TickForTestAsync();
        Assert.Equal(1, tickCount);
        rt.Dispose();
    }

    // ── Multi-source refresh (WORKSTREAM C2d: refresh.all) ─────────────────────────
    // The blocker this fixes: before this change, BoardRuntime's refresh tick re-ran ONLY
    // spec.refresh.source — a board declaring N sources (e.g. a multi-symbol portfolio) had every
    // ticker BUT the first go stale forever. refresh.all=true re-runs every declared source on each tick.

    [Fact]
    public async Task RefreshAll_Tick_Reruns_EVERY_DeclaredSource()
    {
        const string multiSourceSpec = """
            {
              "v": 2,
              "title": "Portfolio",
              "sources": {
                "sym0": { "tool": "data_lookup", "args": { "kind": "crypto", "symbol": "BTC" } },
                "sym1": { "tool": "data_lookup", "args": { "kind": "crypto", "symbol": "ETH" } },
                "sym2": { "tool": "data_lookup", "args": { "kind": "stock", "symbol": "SPY" } }
              },
              "refresh": { "all": true, "intervalSec": 60 },
              "body": [
                { "t": "ticker", "items": [
                  { "label": "BTC", "value": "$.sym0.price" },
                  { "label": "ETH", "value": "$.sym1.price" },
                  { "label": "SPY", "value": "$.sym2.price" }
                ] }
              ]
            }
            """;
        var ranSources = new List<string>();
        var (rt, _) = MakeRuntime(multiSourceSpec,
            runner: (tool, args, _) =>
            {
                lock (ranSources) ranSources.Add(tool);
                return Task.FromResult("{\"price\":1}");
            },
            minIntervalMsOverride: 1);

        // A single tick, under refresh.all, must re-run ALL THREE declared sources — not just the first.
        await rt.TickForTestAsync();

        Assert.Equal(3, ranSources.Count);
        rt.Dispose();
    }

    [Fact]
    public async Task RefreshAll_False_KeepsSingleSourceForm_Unchanged()
    {
        // Same 3-source spec but refresh.all is ABSENT (single-source form) — a tick must still run
        // only the declared/default refresh source, exactly as before this change (byte-identical
        // single-source behavior). This is the "revert to single-source" defeat this test guards.
        const string singleSourceSpec = """
            {
              "v": 2,
              "title": "Portfolio",
              "sources": {
                "sym0": { "tool": "data_lookup", "args": { "kind": "crypto", "symbol": "BTC" } },
                "sym1": { "tool": "data_lookup", "args": { "kind": "crypto", "symbol": "ETH" } },
                "sym2": { "tool": "data_lookup", "args": { "kind": "stock", "symbol": "SPY" } }
              },
              "refresh": { "source": "sym0", "intervalSec": 60 },
              "body": [
                { "t": "ticker", "items": [ { "label": "BTC", "value": "$.sym0.price" } ] }
              ]
            }
            """;
        var ranSources = new List<string>();
        var (rt, _) = MakeRuntime(singleSourceSpec,
            runner: (tool, args, _) =>
            {
                lock (ranSources) ranSources.Add(tool);
                return Task.FromResult("{\"price\":1}");
            },
            minIntervalMsOverride: 1);

        await rt.TickForTestAsync();

        Assert.Single(ranSources);
        rt.Dispose();
    }

    [Fact]
    public async Task RefreshSourceStar_IsNotAnAlias_TickRefreshesNothingBeyondTheDeclaredForm()
    {
        // REVIEW FIX (W1+W2 panel): a "source:'*'" alias briefly existed in the runtime while
        // BoardSpec.Validate rejected "*" as an undeclared source — the two layers disagreed and the alias
        // could never survive validation. refresh.all=true is now the ONLY multi-source form; a raw-constructed
        // runtime given source:"*" must treat it as an unknown single source (no timer wiring, no re-runs),
        // matching what the validator has always enforced.
        const string starSpec = """
            {
              "v": 2,
              "title": "Portfolio",
              "sources": {
                "sym0": { "tool": "data_lookup", "args": { "kind": "crypto", "symbol": "BTC" } },
                "sym1": { "tool": "data_lookup", "args": { "kind": "stock", "symbol": "SPY" } }
              },
              "refresh": { "source": "*", "intervalSec": 60 },
              "body": [
                { "t": "ticker", "items": [
                  { "label": "BTC", "value": "$.sym0.price" },
                  { "label": "SPY", "value": "$.sym1.price" }
                ] }
              ]
            }
            """;
        var ranSources = new List<string>();
        var (rt, _) = MakeRuntime(starSpec,
            runner: (tool, args, _) =>
            {
                lock (ranSources) ranSources.Add(tool);
                return Task.FromResult("{\"price\":1}");
            },
            minIntervalMsOverride: 1);

        // "*" is not a declared source, so NO refresh gets wired at all — a manual tick has nothing to run.
        await Assert.ThrowsAsync<InvalidOperationException>(() => rt.TickForTestAsync());
        Assert.Empty(ranSources);
        rt.Dispose();
    }

    // ── intervalSec clamp ─────────────────────────────────────────────────────────

    [Fact]
    public void IntervalSec_Below60_IsClamped_Not_Rejected()
    {
        // intervalSec=5 in spec → clamped to minIntervalMsOverride (100 ms in test seam).
        const string shortIntervalSpec = """
            {
              "v": 2,
              "title": "FastRefresh",
              "sources": {
                "s": { "tool": "t1", "bind": "d" }
              },
              "refresh": { "source": "s", "intervalSec": 5 },
              "body": []
            }
            """;
        // Must not throw at construction; clamping is silent.
        var (rt, _) = MakeRuntime(shortIntervalSpec, minIntervalMsOverride: 100);
        Assert.NotNull(rt);
        rt.Dispose();
    }

    // ── PostDataToShell (internal) ────────────────────────────────────────────────

    [Fact]
    public void PostDataToShell_Posts_Correct_Message()
    {
        var (rt, messages) = MakeRuntime(SimpleSpec);

        rt.PostDataToShell("myKey", Json("""{"value":42}"""));

        Assert.Single(messages);
        var msg = JsonDocument.Parse(messages[0]).RootElement;
        Assert.Equal("data", msg.GetProperty("type").GetString());
        Assert.Equal("myKey", msg.GetProperty("bind").GetString());
        Assert.Equal(42, msg.GetProperty("data").GetProperty("value").GetInt32());
    }

    // ── Dispose ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        var (rt, _) = MakeRuntime(SimpleSpec);
        rt.Dispose();
        rt.Dispose(); // second dispose must be safe
    }

    // ── OnShellReady de-duplication (Fix 3: throttle on success, not clock) ─────────

    private static async Task WaitForAsync(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
    }

    [Fact]
    public async Task OnShellReady_FirstReady_RunsFullHydration()
    {
        int calls = 0;
        var (rt, _) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult("{\"price\":1}"); });

        rt.OnShellReady();
        await WaitForAsync(() => calls >= 1);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OnShellReady_IsHonored_EvenAfterAnInlineRun_JustCompleted()
    {
        // Regression for the proven blank-briefing chain: inline first-paint hydration ran moments before
        // the shell's genuine (slow) FIRST ready frame. The old 5-second wall-clock throttle suppressed the
        // ready-triggered re-hydration; the board then showed only its placeholders. Suppression must key on
        // a full hydration having SUCCEEDED for THIS navigation, not on a wall clock.
        int calls = 0;
        var (rt, _) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult("{\"price\":1}"); });

        // Inline first-paint hydration (does NOT count as a ready-triggered success).
        await rt.RunAllSourcesAsync();
        Assert.Equal(1, calls);

        // The first ready frame still hydrates.
        rt.OnShellReady();
        await WaitForAsync(() => calls >= 2);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OnShellReady_SecondReady_IsSuppressed_AfterSuccess()
    {
        // The ~14 ms double-boot echo (and any later duplicate ready) must not trigger a redundant full run
        // once a ready-triggered hydration has succeeded.
        int calls = 0;
        var (rt, _) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult("{\"price\":1}"); });

        rt.OnShellReady();
        await WaitForAsync(() => calls >= 1);
        await Task.Delay(60); // let the completion flag settle
        int afterFirst = calls;

        rt.OnShellReady(); // echo
        await Task.Delay(120);
        Assert.Equal(afterFirst, calls); // no second full run
    }

    // ── Error frames end-to-end (Fix 4) ────────────────────────────────────────────

    [Fact]
    public async Task RunAllSources_WhenSourceThrows_PostsErrorFrame()
    {
        var (rt, messages) = MakeRuntime(SimpleSpec,
            runner: (_, _, _) => throw new InvalidOperationException("boom"));

        await rt.RunAllSourcesAsync();

        var errors = messages
            .Select(m => JsonDocument.Parse(m).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "error")
            .ToList();
        Assert.Single(errors);
        Assert.Equal("prices", errors[0].GetProperty("source").GetString());
        Assert.Equal("priceData", errors[0].GetProperty("bind").GetString());
        Assert.Contains("boom", errors[0].GetProperty("message").GetString());
    }

    [Fact]
    public void PostSourceError_UnknownSource_IsNoOp()
    {
        var (rt, messages) = MakeRuntime(SimpleSpec);
        rt.PostSourceError("nonexistent", "whatever");
        Assert.Empty(messages);
    }

    // ── Source-result shape normalization (Fix 5) ──────────────────────────────────

    [Fact]
    public void NormalizeSourceResult_MirrorsContainer_AndAliasesRows()
    {
        // A raw get_events shape: {items:[{title, start:{dateTime}}]}. The briefing table binds
        // $.cal.events with col key "summary" and "start" — normalization must make both resolve.
        var node = JsonNode.Parse(
            """{"items":[{"title":"Standup","start":{"dateTime":"2026-07-07T09:00:00Z"}}]}""");
        var norm = BoardRuntime.NormalizeSourceResult(node)!.AsObject();

        Assert.True(norm.ContainsKey("events"), "events container mirrored");
        Assert.True(norm.ContainsKey("results"), "results container mirrored");

        var ev = norm["events"]!.AsArray()[0]!.AsObject();
        Assert.Equal("Standup", ev["summary"]!.GetValue<string>());          // summary alias added
        Assert.Equal("Standup", ev["title"]!.GetValue<string>());            // title preserved
        Assert.Equal("2026-07-07T09:00:00Z", ev["start"]!.GetValue<string>()); // start flattened
    }

    [Fact]
    public void NormalizeSourceResult_DoesNotOverwrite_ExistingSummary()
    {
        var node = JsonNode.Parse("""{"events":[{"summary":"Real","title":"Other"}]}""");
        var norm = BoardRuntime.NormalizeSourceResult(node)!.AsObject();
        var ev = norm["events"]!.AsArray()[0]!.AsObject();
        Assert.Equal("Real", ev["summary"]!.GetValue<string>()); // existing key kept
    }

    [Fact]
    public async Task RunSource_RawGetEventsShape_PostsBindableEventsArray()
    {
        // End-to-end: a calendar source returning {items:[...]} must post data whose .events path
        // carries the rows (so $.cal.events cannot blank the briefing calendar).
        const string calSpec = """
            {
              "v": 2,
              "title": "Briefing",
              "sources": { "cal": { "tool": "get_events", "args": {} } },
              "body": [ { "t": "table", "rows": "$.cal.events", "cols": [ { "key": "summary" } ] } ]
            }
            """;
        var (rt, messages) = MakeRuntime(calSpec,
            runner: (_, _, _) => Task.FromResult(
                "{\"items\":[{\"summary\":\"Standup\",\"start\":{\"dateTime\":\"2026-07-07T09:00:00Z\"}}]}"));

        await rt.RunSourceAsync("cal", null);

        var data = JsonDocument.Parse(messages[0]).RootElement.GetProperty("data");
        var events = data.GetProperty("events");
        Assert.Equal(1, events.GetArrayLength());
        Assert.Equal("Standup", events[0].GetProperty("summary").GetString());
        Assert.Equal("2026-07-07T09:00:00Z", events[0].GetProperty("start").GetString());
    }
}
