using System.Text.Json;
using Axon.Core;
using Axon.Reasoning;

namespace Axon;

/// <summary>
/// Factory and multiplexer for per-board <see cref="BoardRuntime"/> instances.
///
/// <para>Responsibilities:</para>
/// <list type="bullet">
///   <item>Build a properly-wired <see cref="BoardRuntime"/> (real ExecuteToolGatedAsync gate, real
///         isReadOnly predicate from the registry).</item>
///   <item>Provide the <c>postToShell</c> multiplexer: write to the CanvasWindow WebView2 OR a named
///         WidgetWindow WebView2, AND forward to the phone when a remote session is active.</item>
///   <item>Hold the per-board <see cref="BoardContextQueue"/> instances so the TurnContextProvider
///         can drain them.</item>
/// </list>
///
/// <para>One static instance lives on App — all widget/canvas boards share the same factory.</para>
/// </summary>
public sealed class BoardHost
{
    // ── Dependencies ─────────────────────────────────────────────────────────────

    private readonly IToolRegistry _registry;
    private readonly Func<string, JsonElement, CancellationToken, Task<Axon.Reasoning.GatedToolResult>> _gate;

    // ── Multiplexer callbacks (set by App after window construction) ─────────────

    /// <summary>Posts a JSON string to the main canvas WebView2 (may be null when the window is not up).</summary>
    public Action<string>? PostToCanvas { get; set; }

    /// <summary>Posts a JSON string to the named widget WebView2. Null if no widget by that name is live.</summary>
    public Func<string, string, bool>? PostToWidget { get; set; } // (boardId, json) → handled

    /// <summary>Forwards a JSON string to the phone over the active session transport.</summary>
    public Action<string>? PostToPhone { get; set; }

    // ── Context queues ────────────────────────────────────────────────────────────

    private readonly Dictionary<string, BoardContextQueue> _contextQueues =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _queueLock = new();

    // ── Constructor ───────────────────────────────────────────────────────────────

    public BoardHost(
        IToolRegistry registry,
        Func<string, JsonElement, CancellationToken, Task<Axon.Reasoning.GatedToolResult>> gate)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    // ── Factory ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a real, fully-wired <see cref="BoardRuntime"/> for <paramref name="boardId"/> and
    /// registers it in <see cref="BoardRuntimeRegistry"/>. Any previous runtime for the same id is
    /// disposed. Returns the new runtime.
    ///
    /// <para>Throws <see cref="ArgumentException"/> when any source in the spec fails the read-only
    /// predicate (the caller should surface this as a tool error).</para>
    /// </summary>
    public BoardRuntime CreateAndRegister(string boardId, string specJson, JsonElement? initialData)
    {
        var postToShell = BuildMultiplexer(boardId);
        var runtime = new BoardRuntime(
            specJson, initialData,
            runner: (toolName, args, ct) => RunToolAsync(toolName, args, ct),
            isReadOnly: IsToolReadOnly,
            postToShell: postToShell);

        BoardRuntimeRegistry.Set(boardId, runtime);

        // Ensure a context queue exists for this board.
        lock (_queueLock)
        {
            if (!_contextQueues.ContainsKey(boardId))
                _contextQueues[boardId] = new BoardContextQueue();
        }

        return runtime;
    }

    // ── Context queue access ──────────────────────────────────────────────────────

    /// <summary>Adds a context entry to the board's queue (from a "context" action).</summary>
    public void EnqueueContext(string boardId, string text)
    {
        var queue = GetOrCreateQueue(boardId);
        queue.Enqueue(text);
    }

    /// <summary>
    /// Drains all pending context entries across ALL boards and returns them as a combined
    /// string for injection into the next turn's context.  Returns null when queues are empty.
    /// </summary>
    public string? DrainAllContext()
    {
        var parts = new List<string>();
        lock (_queueLock)
        {
            foreach (var (boardId, queue) in _contextQueues)
            {
                string? text = queue.Dequeue();
                if (text is not null)
                    parts.Add(text);
            }
        }
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    // ── Read-only predicate ───────────────────────────────────────────────────────

    /// <summary>
    /// Returns true when <paramref name="toolName"/> is safe for autonomous board refresh:
    /// it is side-effect-free (read-only or a safe network GET), requires no confirmation, and is not dangerous.
    ///<para>
    /// Accepted tiers (both must have !RequiresConfirmation && !IsDangerous):
    /// <list type="bullet">
    ///   <item><see cref="ToolTier.ReadOnlyPerception"/> — local-read tools (files, windows, system stats).</item>
    ///   <item><see cref="ToolTier.AppApi"/> — side-effect-free network GETs of external services
    ///   (e.g. data_lookup / web_fetch_data / web_search / read_url). AppApi tools may hold NetHosts scopes
    ///   (the §12 verifier allows that at AppApi tier); the SSRF guard in DataLookupReader / WebReader
    ///   already constrains which hosts are actually reachable.</item>
    /// </list>
    ///</para>
    /// </summary>
    public bool IsToolReadOnly(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        if (!_registry.TryGet(toolName, out _))
            return false;
        var desc = _registry.Descriptors.FirstOrDefault(d =>
            string.Equals(d.Name, toolName, StringComparison.Ordinal));
        if (desc is null) return false;
        // ReadOnlyPerception: local reads (no network scope). AppApi: side-effect-free network GETs
        // (e.g. data_lookup / web_fetch_data) — safe for live board auto-refresh; the SSRF guard constrains hosts.
        // MutatesState bars a read-only-tiered-but-state-persisting tool (set_user_profile / set_briefing_schedule)
        // from being named as a timer-driven board source: those persist AppSettings with no confirmation, so an
        // unattended refresh could rewrite the user's profile/schedule repeatedly. A board source must be a pure read.
        return (desc.Tier == ToolTier.ReadOnlyPerception || desc.Tier == ToolTier.AppApi)
            && !desc.Scope.RequiresConfirmation
            && !desc.Scope.IsDangerous
            && !desc.Scope.MutatesState;
    }

    /// <summary>
    /// Whether a tool may be run by a USER TAP on a board (a checklist row / action button carrying a tool
    /// name). A deliberately different bar from <see cref="IsToolReadOnly"/>: that gate protects against
    /// UNATTENDED repetition (timer-driven sources rewriting state forever), so it bars MutatesState. A tap
    /// is an attended, user-initiated one-shot — the click-equivalent of saying "check off milk" — so
    /// MutatesState is permitted here. What stays barred is anything the model couldn't already do silently
    /// in a normal turn: confirmation-required tools (a tap is NOT a §12 confirmation dialog) and dangerous
    /// scopes (money / file writes), plus any tier outside the app-local read/API tiers.
    /// </summary>
    public bool IsToolClickSafe(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        var desc = _registry.Descriptors.FirstOrDefault(d =>
            string.Equals(d.Name, toolName, StringComparison.Ordinal));
        if (desc is null) return false;
        return (desc.Tier == ToolTier.ReadOnlyPerception || desc.Tier == ToolTier.AppApi)
            && !desc.Scope.RequiresConfirmation
            && !desc.Scope.IsDangerous;
    }

    // ── Private helpers ───────────────────────────────────────────────────────────

    private BoardContextQueue GetOrCreateQueue(string boardId)
    {
        lock (_queueLock)
        {
            if (!_contextQueues.TryGetValue(boardId, out var q))
            {
                q = new BoardContextQueue();
                _contextQueues[boardId] = q;
            }
            return q;
        }
    }

    private Action<string> BuildMultiplexer(string boardId)
    {
        return json =>
        {
            // 1. Push to the appropriate local WebView2 (canvas or widget).
            bool sentToWidget = PostToWidget?.Invoke(boardId, json) ?? false;
            if (!sentToWidget)
                PostToCanvas?.Invoke(json);

            // 2. Forward to phone (best-effort — session may not be active).
            // Wrap as {t:'board_data', json:<payload>} so the phone side can route it
            // into the board iframe.
            try
            {
                string phoneFrame = System.Text.Json.JsonSerializer.Serialize(new
                {
                    t = "board_data",
                    json
                });
                PostToPhone?.Invoke(phoneFrame);
            }
            catch { /* best-effort */ }
        };
    }

    private async Task<string> RunToolAsync(
        string toolName, JsonElement? args, CancellationToken ct)
    {
        var input = args ?? JsonDocument.Parse("{}").RootElement;
        try
        {
            var result = await _gate(toolName, input, ct).ConfigureAwait(false);
            return result.Content;
        }
        catch (Exception ex)
        {
            return $"{{\"error\":\"{ex.Message.Replace("\"", "'")}\"}}";
        }
    }
}

