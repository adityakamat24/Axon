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
    private bool _visible = true;

    // ── OnShellReady throttle ─────────────────────────────────────────────────────

    /// <summary>
    /// Minimum gap between two full-hydration runs triggered by <see cref="OnShellReady"/>.
    /// Absorbs the observed double-boot ready frames (two frames ≤14 ms apart) without
    /// suppressing legitimate re-hydrations after a board swap.
    /// </summary>
    private const long OnShellReadyThrottleMs = 5_000;

    private long _lastShellReadyTick; // Environment.TickCount64 of the last full RunAllSources kick

    // ── Test seam ────────────────────────────────────────────────────────────────

    /// <summary>Minimum timer interval in ms. Overridable in tests via the internal constructor.</summary>
    internal int MinIntervalMsOverride { get; }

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
        : this(specJson, initialData, runner, isReadOnly, postToShell, MinIntervalMs)
    { }

    /// <summary>Internal constructor with a test seam for the minimum refresh interval.</summary>
    internal BoardRuntime(
        string specJson,
        JsonElement? initialData,
        Func<string, JsonElement?, CancellationToken, Task<string>> runner,
        Func<string, bool> isReadOnly,
        Action<string> postToShell,
        int minIntervalMsOverride)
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
        if (_spec.TryGetProperty("refresh", out var refreshEl) &&
            refreshEl.ValueKind == JsonValueKind.Object)
        {
            string? src = refreshEl.TryGetProperty("source", out var rsEl)
                ? rsEl.GetString() : null;
            // Default refresh.source → first declared source when missing/empty.
            if (string.IsNullOrWhiteSpace(src) && _sources.Count > 0)
                src = _sources.Keys.First();
            int iv = refreshEl.TryGetProperty("intervalSec", out var ivEl)
                ? ivEl.GetInt32() : 300;
            if (!string.IsNullOrWhiteSpace(src) && _sources.ContainsKey(src!))
            {
                _refreshSource = src;
                int ms = Math.Max(minIntervalMsOverride, iv * 1000);
                InitTimer(ms);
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
        try
        {
            resultJson = await _runner(desc.Tool, mergedArgs, ct).ConfigureAwait(false);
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
    /// Runs ALL declared sources concurrently. Each source is wrapped in its own try/catch so
    /// a single failure does not abort the other sources.  Logging is handled inside
    /// <see cref="RunSourceAsync"/> — this method does not double-log.
    ///
    /// <para>Side-effect: stamps <c>_lastShellReadyTick</c> with <see cref="Environment.TickCount64"/>
    /// BEFORE the run so a {type:"ready"} frame that arrives just after an inline first-paint run
    /// (e.g. from <see cref="ShowViewTool"/>) hits the throttle guard and skips the redundant full
    /// re-hydration while still calling <see cref="StartRefresh"/>.</para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task RunAllSourcesAsync(CancellationToken ct = default)
    {
        if (_sources.Count == 0)
            return Task.CompletedTask;

        // Stamp the throttle so OnShellReady arriving shortly after an inline run is suppressed.
        lock (_lock)
        {
            _lastShellReadyTick = Environment.TickCount64;
        }

        // Wrap each source in a dedicated async local so a throw in one source
        // does not propagate into WhenAll and abort siblings.
        static async Task RunSafe(BoardRuntime self, string name, CancellationToken token)
        {
            try { await self.RunSourceAsync(name, argOverrides: null, token).ConfigureAwait(false); }
            catch { /* already logged in RunSourceAsync; swallow so sibling sources still run */ }
        }

        var tasks = _sources.Keys.Select(name => RunSafe(this, name, ct));
        return Task.WhenAll(tasks);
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
    /// <para>Throttle: if the last invocation ran within <c>5 s</c> (absorbs the observed
    /// double-boot ready frames ≤14 ms apart), only ensures the refresh timer is running and
    /// returns immediately — no redundant full-source run.  Otherwise fires
    /// <see cref="RunAllSourcesAsync"/> fire-and-forget and starts the refresh timer.</para>
    /// </summary>
    public void OnShellReady()
    {
        lock (_lock)
        {
            long now = Environment.TickCount64;
            bool throttled = (now - _lastShellReadyTick) < OnShellReadyThrottleMs;
            if (!throttled)
                _lastShellReadyTick = now;

            if (throttled)
            {
                StartRefresh();
                return;
            }
        }

        // Fire-and-forget full hydration (mirrors the App.xaml.cs OnlyOnFaulted pattern).
        _ = RunAllSourcesAsync()
            .ContinueWith(t => Axon.Core.Logger.Log(
                $"[Board] RunAllSourcesAsync faulted: {t.Exception?.GetBaseException().Message}"),
                System.Threading.CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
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
    /// For tests: manually triggers one refresh tick (runs the refresh source synchronously-over-async).
    /// </summary>
    internal Task TickForTestAsync(CancellationToken ct = default)
    {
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
        if (!_visible || _refreshSource is null) return;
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
