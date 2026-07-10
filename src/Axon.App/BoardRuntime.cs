using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace Axon;

/// <summary>
/// Per-board live state. Manages the data document (from <c>sources</c>) and optional
/// auto-refresh. The tool-runner delegate and postToShell callback are injected — this
/// class has no dependencies on WPF or the LLM client directly.
///
/// <para>Security invariants:</para>
/// <list type="bullet">
///   <item>Only sources declared in the spec can be run.</item>
///   <item>Sources whose tool fails the read-only predicate are rejected at construction.</item>
///   <item>Arg override caps: string values capped at 200 chars; control chars stripped.</item>
///   <item>Refresh interval is clamped to at least 60 s.</item>
///   <item>Refresh pauses while the board is hidden (owner load constraint).</item>
/// </list>
/// </summary>
public sealed class BoardRuntime : IDisposable
{
    private const int ArgValueMaxLen = 200;
    private const int MinIntervalMs = 60_000;
    // A board source that never returns (a stalled network call, an unresponsive MCP server, a slow API)
    // must not strand its region on the loading skeleton forever — the real failure the owner hit ("connecting
    // live data" that never populated, no error, the model gave up). Cap each source run: on timeout it fails
    // like a throw, so the region gets an honest error chip instead of an eternal shimmer. Generous enough for
    // a slow-but-alive source, short enough to fail before a user gives up.
    private const int SourceTimeoutMs = 15_000;

    // ── Dependencies ─────────────────────────────────────────────────────────────

    private readonly Func<string, JsonElement?, CancellationToken, Task<string>> _runner;
    private readonly Func<string, bool> _isReadOnly;
    private readonly Action<string> _postToShell;

    // ── Spec ─────────────────────────────────────────────────────────────────────

    private string _specJson;
    private JsonElement _spec;  // current validated spec element

    // ── Data document ─────────────────────────────────────────────────────────────

    private readonly object _lock = new();
    private JsonObject _data; // live data doc, mutated under _lock

    // ── Source descriptors ───────────────────────────────────────────────────────

    private readonly Dictionary<string, SourceDesc> _sources;

    // ── Refresh ───────────────────────────────────────────────────────────────────

    private DispatcherTimer? _timer;
    private string? _refreshSource;
    // WORKSTREAM C2d: when true, each refresh tick re-runs EVERY declared source (RunAllSourcesAsync)
    // instead of the single _refreshSource. Set from spec.refresh.all=true — the single-source form
    // (_refreshSource) is untouched and still works exactly as before when "all" is absent/false.
    private bool _refreshAll;
    private bool _visible = true;

    // ── OnShellReady de-duplication ────────────────────────────────────────────────

    // Suppression keys on OUTCOME, not a wall clock: a ready-frame-triggered full hydration is run at most
    // once per navigation (this runtime instance IS the navigation — a new board gets a new runtime). The
    // old 5-second wall-clock window wrongly suppressed the genuine (slow) first ready frame whenever inline
    // first-paint hydration had kicked a run moments earlier — the board then showed only its placeholders.
    private bool _shellHydrationDone;     // a ready-triggered full hydration has SUCCEEDED for this navigation
    private bool _shellHydrationInFlight; // a ready-triggered full hydration is currently running (absorbs the
                                          // ~14 ms double-boot echo: two ready frames back-to-back)

    // ── Test seam ────────────────────────────────────────────────────────────────

    /// <summary>Minimum timer interval in ms. Overridable in tests via the internal constructor.</summary>
    internal int MinIntervalMsOverride { get; }

    /// <summary>Per-source run timeout (ms). Instance field so tests can drive the timeout path fast.</summary>
    private readonly int _sourceTimeoutMs;

    // ── Constructor ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a <see cref="BoardRuntime"/> for the given validated spec + initial data.
    /// Throws <see cref="ArgumentException"/> when any source fails the read-only predicate.
    /// </summary>
    /// <param name="specJson">The validated spec JSON (from <see cref="BoardSpec.Validate"/>).</param>
    /// <param name="initialData">Optional initial data object; null becomes {}.</param>
    /// <param name="runner">Tool runner delegate — wired to ExecuteToolGatedAsync by the app.</param>
    /// <param name="isReadOnly">Returns true when a tool name is safe for autonomous board refresh.</param>
    /// <param name="postToShell">Posts JSON messages ({type:"data",...} | {type:"spec",...}) to the JS shell.</param>
    public BoardRuntime(
        string specJson,
        JsonElement? initialData,
        Func<string, JsonElement?, CancellationToken, Task<string>> runner,
        Func<string, bool> isReadOnly,
        Action<string> postToShell)
        : this(specJson, initialData, runner, isReadOnly, postToShell, MinIntervalMs, SourceTimeoutMs)
    { }

    /// <summary>Internal constructor with test seams for the minimum refresh interval and the per-source timeout.</summary>
    internal BoardRuntime(
        string specJson,
        JsonElement? initialData,
        Func<string, JsonElement?, CancellationToken, Task<string>> runner,
        Func<string, bool> isReadOnly,
        Action<string> postToShell,
        int minIntervalMsOverride,
        int sourceTimeoutMsOverride = SourceTimeoutMs)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(isReadOnly);
        ArgumentNullException.ThrowIfNull(postToShell);
        if (string.IsNullOrWhiteSpace(specJson))
            throw new ArgumentException("specJson must not be empty", nameof(specJson));

        _runner = runner;
        _isReadOnly = isReadOnly;
        _postToShell = postToShell;
        MinIntervalMsOverride = minIntervalMsOverride;
        _sourceTimeoutMs = sourceTimeoutMsOverride;

        _specJson = specJson;
        _spec = JsonDocument.Parse(specJson).RootElement.Clone();

        // Build initial data doc.
        if (initialData is { } d && d.ValueKind == JsonValueKind.Object)
        {
            _data = JsonNode.Parse(d.GetRawText())!.AsObject();
        }
        else if (_spec.TryGetProperty("data", out var dataEl) &&
                 dataEl.ValueKind == JsonValueKind.Object)
        {
            _data = JsonNode.Parse(dataEl.GetRawText())!.AsObject();
        }
        else
        {
            _data = new JsonObject();
        }

        // Build source map and validate read-only constraint.
        // Default: bind = source name (spec.sources.<name>.bind is optional per F3).
        _sources = new Dictionary<string, SourceDesc>(StringComparer.Ordinal);
        if (_spec.TryGetProperty("sources", out var sourcesEl) &&
            sourcesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in sourcesEl.EnumerateObject())
            {
                string tool = prop.Value.TryGetProperty("tool", out var tEl)
                    ? tEl.GetString() ?? "" : "";
                // F3: bind defaults to source name when missing or empty.
                string bind = prop.Value.TryGetProperty("bind", out var bEl)
                    ? bEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(bind))
                    bind = prop.Name;
                JsonElement? args = prop.Value.TryGetProperty("args", out var aEl)
                    ? aEl.Clone() : null;

                if (!isReadOnly(tool))
                    throw new ArgumentException(
                        $"source '{prop.Name}' uses tool '{tool}' which is not a no-confirmation read-only tool; " +
                        "boards may only run read-only sources automatically.");

                _sources[prop.Name] = new SourceDesc(tool, bind, args);
            }
        }

        // Wire refresh if declared.
        // F3: refresh.source defaults to the first declared source; intervalSec defaults to 300 and is
        // clamped to MinIntervalMs rather than rejected when below the minimum.
        // WORKSTREAM C2d: refresh.all=true re-runs EVERY declared source on each
        // tick instead of just one — e.g. a multi-symbol portfolio board where every ticker needs to move
        // together. Checked BEFORE the single-source default so "all" always wins when present; the
        // single-source form below is otherwise byte-identical to before this change.
        if (_spec.TryGetProperty("refresh", out var refreshEl) &&
            refreshEl.ValueKind == JsonValueKind.Object)
        {
            string? src = refreshEl.TryGetProperty("source", out var rsEl)
                ? rsEl.GetString() : null;
            // refresh.all=true is the ONLY multi-source form. A "*" source alias briefly existed here but
            // BoardSpec.Validate (correctly) rejects "*" as an undeclared source name, so the alias could
            // never reach a validated runtime — removed so the validator and runtime agree on one shape.
            bool all = refreshEl.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;

            int iv = refreshEl.TryGetProperty("intervalSec", out var ivEl)
                ? ivEl.GetInt32() : 300;
            int ms = Math.Max(minIntervalMsOverride, iv * 1000);

            if (all && _sources.Count > 0)
            {
                _refreshAll = true;
                InitTimer(ms);
            }
            else
            {
                // Default refresh.source → first declared source when missing/empty.
                if (string.IsNullOrWhiteSpace(src) && _sources.Count > 0)
                    src = _sources.Keys.First();
                if (!string.IsNullOrWhiteSpace(src) && _sources.ContainsKey(src!))
                {
                    _refreshSource = src;
                    InitTimer(ms);
                }
            }
        }
    }

    // ── Public API ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Runs the named source (with optional arg overrides), updates the data doc at the
    /// source's bind key, and posts {type:"data", bind, data} to the shell.
    /// Logs success and failure to <see cref="Axon.Core.Logger"/>.
    /// </summary>
    /// <param name="name">Name of the declared source.</param>
    /// <param name="argOverrides">
    /// JSON object whose keys may override declared arg values. Only keys already present
    /// in the declared args OR string values starting with "$form." are allowed; others
    /// are silently ignored. String values are capped at 200 chars and control chars stripped.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task RunSourceAsync(string name, JsonElement? argOverrides, CancellationToken ct = default)
    {
        if (!_sources.TryGetValue(name, out var desc))
            throw new ArgumentException($"Source '{name}' is not declared in this board's spec.");

        JsonElement? mergedArgs = MergeArgs(desc.Args, argOverrides);
        string resultJson;
        // Bound the run: link the caller's token with a timeout so a HUNG source (never returns, never throws)
        // becomes an honest failure instead of an eternal loading skeleton. A caller-initiated cancel (board
        // disposed/navigated) stays a quiet cancel; only the timeout is surfaced as a load error.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_sourceTimeoutMs);
        try
        {
            resultJson = await _runner(desc.Tool, mergedArgs, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            Axon.Core.Logger.Log($"[Board] source '{name}' TIMED OUT after {_sourceTimeoutMs / 1000}s");
            throw new TimeoutException($"'{name}' took too long to load.");
        }
        catch (Exception ex)
        {
            Axon.Core.Logger.Log($"[Board] source '{name}' FAILED: {ex.Message}");
            throw;
        }

        // Parse result; wrap non-JSON as {"text":...}.
        JsonNode? resultNode;
        try { resultNode = JsonNode.Parse(resultJson); }
        catch { resultNode = new JsonObject { ["text"] = resultJson }; }

        // Alias-normalize common tool/MCP response shapes (mirror events/items/results containers; alias each
        // row's summary/title/subject; flatten start/end {dateTime|date} → string) so a raw get_events response
        // binds predictably (e.g. $.cal.events) instead of blanking the briefing calendar. Additive + data-driven
        // — existing keys are never overwritten, and board data NEVER goes through the LLM distiller.
        resultNode = NormalizeSourceResult(resultNode);

        lock (_lock)
        {
            _data[desc.Bind] = resultNode?.DeepClone();
        }

        Axon.Core.Logger.Log($"[Board] source '{name}' ok ({resultJson.Length} chars)");

        string msg = JsonSerializer.Serialize(new
        {
            type = "data",
            bind = desc.Bind,
            data = resultNode
        });
        _postToShell(msg);
    }

    /// <summary>
    /// Runs ALL declared sources concurrently. Each source is wrapped in its own try/catch so a single
    /// failure does not abort the other sources; a failing source posts a <c>{type:"error"}</c> frame to
    /// the shell (rendered as a dismissible inline chip) instead of leaving that region stuck loading.
    /// Logging is handled inside <see cref="RunSourceAsync"/> — this method does not double-log.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task RunAllSourcesAsync(CancellationToken ct = default)
    {
        if (_sources.Count == 0)
            return Task.CompletedTask;

        // Wrap each source in a dedicated async local so a throw in one source
        // does not propagate into WhenAll and abort siblings.
        static async Task RunSafe(BoardRuntime self, string name, CancellationToken token)
        {
            try { await self.RunSourceAsync(name, argOverrides: null, token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // Already logged in RunSourceAsync; surface it to the board so the region stops "loading".
                self.PostSourceError(name, ex.Message);
            }
        }

        var tasks = _sources.Keys.Select(name => RunSafe(this, name, ct));
        return Task.WhenAll(tasks);
    }

    /// <summary>
    /// First-paint entry point (called once by <see cref="ShowViewTool.RenderSpecAsync"/>): does the same
    /// work as <see cref="RunAllSourcesAsync"/> (run every declared source) but ALSO claims the
    /// <see cref="OnShellReady"/> suppression state the way a ready-triggered hydration would.
    ///
    /// <para>Fixes the double-hydration bug: <c>ShowViewTool</c> used to call the plain
    /// <see cref="RunAllSourcesAsync"/> for first paint without touching
    /// <see cref="_shellHydrationDone"/>/<see cref="_shellHydrationInFlight"/>, so the shell's
    /// <c>{type:"ready"}</c> frame (arriving ~1.3 s later, after the WebView2 document boots) always saw
    /// both flags false and re-ran every source a second time. <see cref="_shellHydrationInFlight"/> is
    /// claimed SYNCHRONOUSLY before this method returns its task, so a ready frame arriving while first
    /// paint is still hydrating correctly no-ops (just starts the refresh timer) instead of racing a second
    /// full hydration.</para>
    ///
    /// <para>Completion is tracked PER-SOURCE rather than off the aggregate task's fault state (which
    /// <see cref="RunSafe"/> never surfaces — it swallows every source's exception into a posted error
    /// frame) — so <see cref="_shellHydrationDone"/> is set true ONLY once every declared source has
    /// actually finished running. A caller who cancels <paramref name="ct"/> before that leaves it false,
    /// letting the next ready-triggered <see cref="OnShellReady"/> finish the job instead of silently
    /// leaving the board half-hydrated forever.</para>
    /// </summary>
    public Task RunAllSourcesForFirstPaintAsync(CancellationToken ct = default)
    {
        if (_sources.Count == 0)
            return Task.CompletedTask;

        lock (_lock) { _shellHydrationInFlight = true; }

        int total = _sources.Count;
        int completed = 0;

        async Task RunTracked(BoardRuntime self, string name, CancellationToken token)
        {
            try { await self.RunSourceAsync(name, argOverrides: null, token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // Already logged in RunSourceAsync; surface it to the board so the region stops "loading".
                self.PostSourceError(name, ex.Message);
            }
            finally
            {
                lock (self._lock) { completed++; }
            }
        }

        var tasks = _sources.Keys.Select(name => RunTracked(this, name, ct));
        return Task.WhenAll(tasks).ContinueWith(t =>
            {
                lock (_lock)
                {
                    _shellHydrationInFlight = false;
                    if (completed == total) _shellHydrationDone = true;
                }
                if (t.IsFaulted)
                    Axon.Core.Logger.Log(
                        $"[Board] RunAllSourcesForFirstPaintAsync faulted: {t.Exception?.GetBaseException().Message}");
            },
            System.Threading.CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Posts a <c>{type:"error", source, message}</c> frame to the shell so a failed source clears its
    /// loading state and renders a small dismissible inline error chip (all text escaped shell-side —
    /// the message can originate from an external tool's error string).
    /// </summary>
    /// <param name="source">The declared source name that failed (its bind key drives which region clears).</param>
    /// <param name="message">Human-readable failure reason.</param>
    /// <summary>
    /// Posts an error frame for a CLICK-path tool failure (a board action carrying a tool NAME rather than a
    /// declared source, so <see cref="PostSourceError"/>'s declared-source lookup doesn't apply). The shell
    /// clears action-button loading state and shows the dismissible chip; all text is escaped shell-side.
    /// </summary>
    public void PostActionError(string toolName, string message)
    {
        string msg = JsonSerializer.Serialize(new
        {
            type = "error",
            source = string.IsNullOrWhiteSpace(toolName) ? "action" : toolName,
            message = string.IsNullOrWhiteSpace(message) ? "That didn't work." : message
        });
        _postToShell(msg);
    }

    public void PostSourceError(string source, string message)
    {
        if (!_sources.TryGetValue(source, out var desc)) return;
        string msg = JsonSerializer.Serialize(new
        {
            type = "error",
            source,
            bind = desc.Bind,
            message = string.IsNullOrWhiteSpace(message) ? "Source failed to load." : message
        });
        _postToShell(msg);
    }

    /// <summary>
    /// Returns a JSON string snapshot of the current data document (all source bind values).
    /// Thread-safe: takes <c>_lock</c> before reading.  Returns <c>{}</c> when no data yet.
    /// Used by first-paint hydration in <see cref="ShowViewTool"/> to embed live values directly
    /// into the initial HTML so the first painted document is already hydrated.
    /// </summary>
    internal string DataSnapshotJson()
    {
        lock (_lock)
        {
            try { return _data.ToJsonString(); }
            catch { return "{}"; }
        }
    }

    /// <summary>
    /// Called when the board's JS shell posts a {type:"ready"} frame, signalling that the
    /// renderer has fully booted and is ready to receive {type:"data"} messages.
    ///
    /// <para>Suppression keys on OUTCOME, not a wall clock: the first ready frame always kicks a full
    /// hydration (so a genuinely slow first ready is honored, even when inline first-paint hydration ran
    /// moments earlier). Once that run has SUCCEEDED, or while it is still in flight, further ready frames
    /// only ensure the refresh timer is running — this absorbs the observed ~14 ms double-boot echo and
    /// avoids a redundant re-run, without ever swallowing the one ready frame that carries the data.</para>
    /// </summary>
    public void OnShellReady()
    {
        lock (_lock)
        {
            if (_shellHydrationDone || _shellHydrationInFlight)
            {
                StartRefresh();
                return;
            }
            _shellHydrationInFlight = true;
        }

        // Fire-and-forget full hydration; mark done on success so echo/late ready frames are suppressed.
        _ = RunAllSourcesAsync()
            .ContinueWith(t =>
            {
                lock (_lock)
                {
                    _shellHydrationInFlight = false;
                    if (!t.IsFaulted) _shellHydrationDone = true;
                }
                if (t.IsFaulted)
                    Axon.Core.Logger.Log(
                        $"[Board] RunAllSourcesAsync faulted: {t.Exception?.GetBaseException().Message}");
            },
            System.Threading.CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

        StartRefresh();
    }

    /// <summary>
    /// Starts the refresh timer (if a refresh source is declared). Safe to call multiple times.
    /// </summary>
    public void StartRefresh()
    {
        if (_timer is not null && !_timer.IsEnabled)
            _timer.Start();
    }

    /// <summary>Stops the refresh timer.</summary>
    public void StopRefresh()
    {
        _timer?.Stop();
    }

    /// <summary>
    /// Pauses or resumes refresh based on the board's visibility.
    /// The timer ticks ONLY while the board is visible (owner load constraint).
    /// </summary>
    /// <param name="visible">True when the board is on screen.</param>
    public void PauseRefresh(bool visible)
    {
        _visible = visible;
        if (_timer is null) return;
        if (visible)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    /// <summary>
    /// Applies RFC 6902 (add/replace/remove) patch ops against the CURRENT spec JSON,
    /// revalidates (size + sources), and on success posts {type:"spec", spec} to the
    /// shell and returns the new spec JSON. On failure returns null and error messages.
    /// </summary>
    /// <param name="ops">Array of RFC 6902 patch operations.</param>
    /// <returns>(newSpecJson, errors): newSpecJson is non-null on success; errors is populated on failure.</returns>
    public (string? NewSpecJson, IReadOnlyList<string> Errors) ApplyPatch(JsonElement ops)
    {
        if (ops.ValueKind != JsonValueKind.Array)
            return (null, new[] { "ops must be a JSON array of RFC 6902 patch operations" });

        JsonNode? doc;
        try { doc = JsonNode.Parse(_specJson); }
        catch (Exception ex)
        {
            return (null, new[] { $"current spec is not parseable: {ex.Message}" });
        }

        var patchErrors = new List<string>();
        int i = 0;
        foreach (var op in ops.EnumerateArray())
        {
            string opPath = $"ops[{i}]";
            if (op.ValueKind != JsonValueKind.Object) { patchErrors.Add($"{opPath} must be an object"); i++; continue; }
            if (!op.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String)
            { patchErrors.Add($"{opPath}.op must be a string"); i++; continue; }
            if (!op.TryGetProperty("path", out var pathEl) || pathEl.ValueKind != JsonValueKind.String)
            { patchErrors.Add($"{opPath}.path must be a string"); i++; continue; }

            string opName = opEl.GetString()!;
            string rfc6902Path = pathEl.GetString()!;

            switch (opName)
            {
                case "add":
                case "replace":
                    if (!op.TryGetProperty("value", out var valueEl))
                    { patchErrors.Add($"{opPath}.value is required for op:{opName}"); break; }
                    PatchSet(doc, rfc6902Path, valueEl, opName == "add", patchErrors, opPath);
                    break;

                case "remove":
                    PatchRemove(doc, rfc6902Path, patchErrors, opPath);
                    break;

                default:
                    patchErrors.Add($"{opPath}.op '{opName}' is not supported; use add|replace|remove");
                    break;
            }
            i++;
        }

        if (patchErrors.Count > 0)
            return (null, patchErrors);

        string newJson;
        try { newJson = doc!.ToJsonString(); }
        catch (Exception ex)
        {
            return (null, new[] { $"patched spec could not be serialized: {ex.Message}" });
        }

        var validation = BoardSpec.Validate(newJson);
        if (!validation.Ok)
            return (null, validation.Errors);

        // Commit: re-parse into a stored element and update fields.
        _specJson = newJson;
        _spec = JsonDocument.Parse(newJson).RootElement.Clone();

        _postToShell(JsonSerializer.Serialize(new { type = "spec", spec = newJson }));
        return (newJson, Array.Empty<string>());
    }

    /// <summary>
    /// Posts a {type:"data"} message to the shell directly (used by UpdateViewTool for the bind/data path).
    /// </summary>
    internal void PostDataToShell(string bind, JsonElement data)
    {
        string msg = JsonSerializer.Serialize(new
        {
            type = "data",
            bind,
            data
        });
        _postToShell(msg);
    }

    /// <summary>
    /// For tests: manually triggers one refresh tick (runs the refresh source, or — when
    /// <c>refresh.all</c> was declared — ALL sources, synchronously-over-async).
    /// </summary>
    internal Task TickForTestAsync(CancellationToken ct = default)
    {
        if (_refreshAll)
            return RunAllSourcesAsync(ct);
        if (_refreshSource is null)
            throw new InvalidOperationException("No refresh source declared.");
        return RunSourceAsync(_refreshSource, null, ct);
    }

    // ── IDisposable ───────────────────────────────────────────────────────────────

    /// <summary>Stops the refresh timer and releases resources.</summary>
    public void Dispose()
    {
        if (_timer is not null)
        {
            _timer.Stop();
            _timer = null;
        }
    }

    // ── Source-result shape normalization (Fix 5) ──────────────────────────────────

    private static readonly string[] ContainerKeys = { "events", "items", "results" };

    /// <summary>
    /// Additively normalizes a raw source result so common tool/MCP response shapes bind predictably:
    /// mirrors the primary list container across <c>events/items/results</c> (so a table/list binding to
    /// any of those paths resolves the array), aliases each row's <c>summary/title/subject/name</c> without
    /// overwriting an existing key, and flattens a calendar-style <c>start</c>/<c>end</c> object
    /// (<c>{dateTime|date}</c>) to its string. Objects only — bare arrays/scalars pass through unchanged.
    /// Lossless for existing keys; pure/data-driven and NEVER routes data through the LLM distiller.
    /// </summary>
    internal static JsonNode? NormalizeSourceResult(JsonNode? node)
    {
        if (node is not JsonObject obj) return node;

        // Locate the primary list container (first of events/items/results/data that is an array).
        JsonArray? primary = null;
        foreach (string k in ContainerKeys)
            if (obj.TryGetPropertyValue(k, out var v) && v is JsonArray arr) { primary = arr; break; }
        if (primary is null && obj.TryGetPropertyValue("data", out var dv) && dv is JsonArray darr)
            primary = darr;

        if (primary is not null)
        {
            // Normalize each row in place (additive title aliases + start/end flatten).
            foreach (var item in primary)
                NormalizeRow(item as JsonObject);

            // Mirror the (now-normalized) array into any missing canonical container key.
            foreach (string k in ContainerKeys)
                if (!obj.ContainsKey(k))
                    obj[k] = (JsonArray)JsonNode.Parse(primary.ToJsonString())!;
        }

        return obj;
    }

    private static void NormalizeRow(JsonObject? row)
    {
        if (row is null) return;

        // Title aliases — additive (never overwrite an existing key).
        string? titleVal = FirstNonEmptyString(row, "summary", "title", "subject", "name");
        if (titleVal is not null)
        {
            if (!row.ContainsKey("summary")) row["summary"] = titleVal;
            if (!row.ContainsKey("title"))   row["title"]   = titleVal;
        }

        // Flatten calendar-style {dateTime|date} objects to a plain string at start/end.
        FlattenTimeField(row, "start");
        FlattenTimeField(row, "end");
    }

    private static void FlattenTimeField(JsonObject row, string key)
    {
        if (!row.TryGetPropertyValue(key, out var v) || v is not JsonObject tobj) return;
        string? s = TimeStringOf(tobj, "dateTime") ?? TimeStringOf(tobj, "date");
        if (s is not null) row[key] = s;
    }

    private static string? TimeStringOf(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var v) && v is JsonValue jv &&
        jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static string? FirstNonEmptyString(JsonObject row, params string[] keys)
    {
        foreach (string k in keys)
            if (row.TryGetPropertyValue(k, out var v) && v is JsonValue jv &&
                jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s;
        return null;
    }

    // ── Private helpers ───────────────────────────────────────────────────────────

    private void InitTimer(int intervalMs)
    {
        // DispatcherTimer requires a Dispatcher; in tests the thread may not have one,
        // so we guard and fall back gracefully.
        Dispatcher? dispatcher = null;
        try { dispatcher = Dispatcher.CurrentDispatcher; } catch { }

        if (dispatcher is null) return;

        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(intervalMs),
            DispatcherPriority.Background,
            OnTimerTick,
            dispatcher);
        _timer.Stop(); // start is explicit via StartRefresh() / PauseRefresh(true)
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_visible) return;
        if (_refreshAll)
        {
            _ = RunAllSourcesAsync(CancellationToken.None);
            return;
        }
        if (_refreshSource is null) return;
        _ = RunSourceAsync(_refreshSource, null, CancellationToken.None);
    }

    /// <summary>
    /// Merges declared args with overrides. Overrides are accepted only for keys
    /// already present in declared args or when the value is a "$form." substitution
    /// (those are pre-sanitised by the shell). All string values are capped + stripped.
    /// </summary>
    private static JsonElement? MergeArgs(JsonElement? declared, JsonElement? overrides)
    {
        if (declared is null && overrides is null)
            return null;

        // Start from declared args (or empty object).
        var merged = declared.HasValue && declared.Value.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(declared.Value.GetRawText())!.AsObject()
            : new JsonObject();

        if (overrides is { } ov && ov.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in ov.EnumerateObject())
            {
                // Allow: key exists in declared OR value is a "$form." substitution placeholder.
                bool keyExists = merged.ContainsKey(prop.Name);
                bool isFormValue = prop.Value.ValueKind == JsonValueKind.String &&
                                   (prop.Value.GetString() ?? "").StartsWith("$form.", StringComparison.Ordinal);

                if (!keyExists && !isFormValue)
                    continue;

                // Cap string values.
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string v = prop.Value.GetString() ?? "";
                    v = SanitizeStringArg(v);
                    merged[prop.Name] = v;
                }
                else
                {
                    merged[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                }
            }
        }

        return JsonDocument.Parse(merged.ToJsonString()).RootElement.Clone();
    }

    private static string SanitizeStringArg(string v)
    {
        // Strip control characters (U+0000–U+001F, U+007F).
        v = Regex.Replace(v, @"[\x00-\x1F\x7F]", "");
        return v.Length <= ArgValueMaxLen ? v : v[..ArgValueMaxLen];
    }

    // ── RFC 6902 helpers ─────────────────────────────────────────────────────────

    private static void PatchSet(
        JsonNode? root, string pointer, JsonElement value,
        bool isAdd, List<string> errors, string opPath)
    {
        if (string.IsNullOrWhiteSpace(pointer) || pointer == "/")
        {
            errors.Add($"{opPath}: replacing the root document is not supported");
            return;
        }

        var (parent, key, arrayIdx, parseErr) = Resolve(root, pointer, errPrefix: opPath, requireExisting: false);
        if (parseErr is not null) { errors.Add(parseErr); return; }

        JsonNode? newNode;
        try { newNode = JsonNode.Parse(value.GetRawText()); }
        catch (Exception ex) { errors.Add($"{opPath}: value parse error: {ex.Message}"); return; }

        if (parent is JsonObject obj)
        {
            if (!isAdd && !obj.ContainsKey(key!))
            { errors.Add($"{opPath}: path '{pointer}' does not exist (use op:add to create)"); return; }
            obj[key!] = newNode;
        }
        else if (parent is JsonArray arr)
        {
            if (arrayIdx == -1) // "-" appends
                arr.Add(newNode);
            else if (arrayIdx >= 0 && arrayIdx < arr.Count)
                arr[arrayIdx] = newNode;
            else
                errors.Add($"{opPath}: array index {arrayIdx} out of range (length={arr.Count})");
        }
        else
        {
            errors.Add($"{opPath}: could not resolve path '{pointer}'");
        }
    }

    private static void PatchRemove(
        JsonNode? root, string pointer, List<string> errors, string opPath)
    {
        if (string.IsNullOrWhiteSpace(pointer) || pointer == "/")
        {
            errors.Add($"{opPath}: removing the root document is not supported");
            return;
        }

        var (parent, key, arrayIdx, parseErr) = Resolve(root, pointer, errPrefix: opPath, requireExisting: true);
        if (parseErr is not null) { errors.Add(parseErr); return; }

        if (parent is JsonObject obj)
        {
            if (!obj.Remove(key!))
                errors.Add($"{opPath}: path '{pointer}' does not exist");
        }
        else if (parent is JsonArray arr)
        {
            if (arrayIdx >= 0 && arrayIdx < arr.Count)
                arr.RemoveAt(arrayIdx);
            else
                errors.Add($"{opPath}: array index {arrayIdx} out of range (length={arr.Count})");
        }
        else
        {
            errors.Add($"{opPath}: could not resolve path '{pointer}'");
        }
    }

    /// <summary>
    /// Traverses the JSON Pointer up to the SECOND-TO-LAST token, returning the parent
    /// node and the final key. Returns an error string on failure.
    /// </summary>
    private static (JsonNode? Parent, string? Key, int ArrIdx, string? Error)
        Resolve(JsonNode? root, string pointer, string errPrefix, bool requireExisting)
    {
        if (!pointer.StartsWith('/'))
            return (null, null, 0, $"{errPrefix}: JSON Pointer '{pointer}' must start with '/'");

        string[] tokens = pointer[1..].Split('/');

        JsonNode? current = root;
        for (int i = 0; i < tokens.Length - 1; i++)
        {
            string token = Unescape(tokens[i]);
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(token, out current))
                    return (null, null, 0, $"{errPrefix}: path segment '{token}' not found");
            }
            else if (current is JsonArray arr)
            {
                if (!int.TryParse(token, out int idx) || idx < 0 || idx >= arr.Count)
                    return (null, null, 0, $"{errPrefix}: array index '{token}' out of range");
                current = arr[idx];
            }
            else
            {
                return (null, null, 0, $"{errPrefix}: path '{pointer}' traverses a non-container");
            }
        }

        string lastToken = Unescape(tokens[^1]);
        int arrIndex = 0;
        bool isArr = current is JsonArray;
        if (isArr)
        {
            if (lastToken == "-") arrIndex = -1; // append
            else if (!int.TryParse(lastToken, out arrIndex))
                return (null, null, 0, $"{errPrefix}: array index '{lastToken}' is not an integer or '-'");
        }

        return (current, isArr ? null : lastToken, arrIndex, null);
    }

    private static string Unescape(string token) =>
        token.Replace("~1", "/").Replace("~0", "~");

    // ── Inner types ───────────────────────────────────────────────────────────────

    private sealed record SourceDesc(string Tool, string Bind, JsonElement? Args);
}

/// <summary>
/// A global registry of per-board <see cref="BoardRuntime"/> instances, keyed by
/// board id (normalized name). The previous runtime for a board is disposed when
/// a new one is set.
/// </summary>
public static class BoardRuntimeRegistry
{
    private static readonly Dictionary<string, BoardRuntime> _runtimes =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _lock = new();

    /// <summary>Stores a new runtime for <paramref name="boardId"/>, disposing any previous one.</summary>
    public static void Set(string boardId, BoardRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        lock (_lock)
        {
            if (_runtimes.TryGetValue(boardId, out var old))
                old.Dispose();
            _runtimes[boardId] = runtime;
        }
    }

    /// <summary>Gets the runtime for <paramref name="boardId"/>, or null if not found.</summary>
    public static BoardRuntime? Get(string boardId)
    {
        lock (_lock)
        {
            _runtimes.TryGetValue(boardId, out var rt);
            return rt;
        }
    }

    /// <summary>Removes and disposes the runtime for <paramref name="boardId"/>.</summary>
    public static void Remove(string boardId)
    {
        lock (_lock)
        {
            if (_runtimes.TryGetValue(boardId, out var rt))
            {
                rt.Dispose();
                _runtimes.Remove(boardId);
            }
        }
    }
}
