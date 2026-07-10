using Axon.Core;
using Axon.Reasoning;
using Axon.Reminders;
using Axon.Storage;

namespace Axon;

/// <summary>
/// One cross-store search result (workstream W1 — the Command Center's unified "find anything" surface).
/// </summary>
/// <param name="Kind">The store it came from ("Recall", "Memory", "Board", "Conversation", …) — the group tag.</param>
/// <param name="Title">A short heading (window title, board title, memory label, …).</param>
/// <param name="Snippet">The matched/summary text (already trimmed + capped for display).</param>
/// <param name="TimestampUtc">When the item was created/updated — the merge-ordering key (newest first).</param>
/// <param name="RevealRef">An opaque store-specific handle used to "reveal" the item (board name, row id, …); may be null.</param>
public sealed record SearchHit(string Kind, string Title, string Snippet, DateTime TimestampUtc, string? RevealRef);

/// <summary>
/// Fans a single query out across every local store, merges the hits into ONE time-ordered, kind-tagged list,
/// and bounds the result per-source AND overall so a pathological store can never flood the list. Each source is
/// isolated: a failing/throwing store is logged and contributes nothing rather than breaking the whole search
/// (a store being null — a disabled feature — is simply omitted at build time).
///
/// <para>The service depends only on the small <see cref="Source"/> delegate, so it is trivially unit-testable
/// with fake sources; <see cref="CreateDefault"/> wires the real concrete stores (each optional).</para>
/// </summary>
public sealed class UnifiedSearchService
{
    /// <summary>
    /// One searchable store: a <paramref name="Kind"/> tag, a <paramref name="PerSourceLimit"/> bound, and a
    /// query function returning that store's hits. The function should honor the passed limit; the service
    /// re-applies the bound after the fact so a source that ignores it still can't flood the merged list.
    /// </summary>
    public sealed record Source(
        string Kind,
        int PerSourceLimit,
        Func<string?, int, CancellationToken, Task<IReadOnlyList<SearchHit>>> Query);

    /// <summary>Default per-source hit cap.</summary>
    public const int DefaultPerSourceLimit = 15;

    /// <summary>Default overall cap on the merged result.</summary>
    public const int DefaultTotalCap = 200;

    private readonly IReadOnlyList<Source> _sources;
    private readonly int _totalCap;

    public UnifiedSearchService(IEnumerable<Source> sources, int totalCap = DefaultTotalCap)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.Where(s => s is not null).ToArray();
        _totalCap = totalCap > 0 ? totalCap : DefaultTotalCap;
    }

    /// <summary>
    /// Runs <paramref name="query"/> against every source concurrently, applies each source's per-source bound,
    /// then merges everything into one list ordered newest-first and capped at the overall cap. Never throws.
    /// </summary>
    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string? query, CancellationToken ct = default)
    {
        if (_sources.Count == 0) return Array.Empty<SearchHit>();

        IReadOnlyList<SearchHit>[] perSource = await Task.WhenAll(_sources.Select(async source =>
        {
            try
            {
                IReadOnlyList<SearchHit> hits = await source.Query(query, source.PerSourceLimit, ct).ConfigureAwait(false)
                                                ?? Array.Empty<SearchHit>();
                // Re-apply the per-source bound defensively (a source may ignore the limit it was handed).
                int cap = source.PerSourceLimit > 0 ? source.PerSourceLimit : DefaultPerSourceLimit;
                return hits.Count <= cap ? hits : hits.Take(cap).ToArray();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Logger.Log($"[Search] source '{source.Kind}' failed: {ex.Message}");
                return Array.Empty<SearchHit>();
            }
        })).ConfigureAwait(false);

        return perSource
            .SelectMany(h => h)
            .OrderByDescending(h => h.TimestampUtc)
            .Take(_totalCap)
            .ToList();
    }

    // ── Real wiring ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds the production service over the concrete local stores. Every store is OPTIONAL (a disabled
    /// feature is null and simply not searched). Each adapter maps a store record → a <see cref="SearchHit"/>;
    /// synchronous store reads are pushed off the caller's thread so the fan-out stays non-blocking.
    /// </summary>
    public static UnifiedSearchService CreateDefault(
        RecallStore? recall = null,
        SqliteSessionStore? episodes = null,
        ClipboardHistoryStore? clipboard = null,
        MeetingStore? meetings = null,
        IMemoryStore? memory = null,
        ISkillRegistry? skills = null,
        TaskListStore? tasks = null,
        SqliteReminderStore? reminders = null,
        SqliteWatcherStore? watchers = null,
        SqliteBoardStore? boards = null,
        SqliteConversationStore? conversation = null,
        int perSourceLimit = DefaultPerSourceLimit)
    {
        var sources = new List<Source>();

        // Each `is { } local` capture gives the lambda a NON-null local (the outer null-check doesn't flow into
        // a lambda body), so a disabled/absent store is simply not searched and there are no null-deref warnings.

        if (recall is { } recallStore)
            sources.Add(new Source("Recall", perSourceLimit, async (q, lim, ct) =>
                (await recallStore.SearchAsync(q, null, lim, ct).ConfigureAwait(false))
                    .Select(r => new SearchHit("Recall",
                        r.Title.Length > 0 ? r.Title : r.Process, Snip(r.Text), r.CreatedUtc, r.Id))
                    .ToList()));

        if (episodes is { } episodeStore)
            sources.Add(new Source("History", perSourceLimit, (q, lim, ct) => Task.Run<IReadOnlyList<SearchHit>>(() =>
                episodeStore.Search(q, null, null, lim)
                    .Select(d => new SearchHit("History",
                        Snip(d.UserText, 80), Snip(d.ReplySummary), d.TsUtc, d.Id))
                    .ToList(), ct)));

        if (clipboard is { } clipboardStore)
            sources.Add(new Source("Clipboard", perSourceLimit, async (q, lim, ct) =>
                (await clipboardStore.SearchAsync(q, lim, ct).ConfigureAwait(false))
                    .Select(c => new SearchHit("Clipboard",
                        c.SourceProcess.Length > 0 ? c.SourceProcess : "clipboard", Snip(c.Text), c.CreatedUtc, c.Id))
                    .ToList()));

        if (meetings is { } meetingStore)
            sources.Add(new Source("Meeting", perSourceLimit, async (q, lim, ct) =>
                (await meetingStore.SearchAsync(q, lim, ct).ConfigureAwait(false))
                    .Select(m => new SearchHit("Meeting", m.Title, Snip(m.Recap), m.CreatedUtc, m.Id))
                    .ToList()));

        if (memory is { } memoryStore)
            sources.Add(new Source("Memory", perSourceLimit, async (q, lim, ct) =>
                (await memoryStore.SearchAsync(q ?? "", lim, null, ct).ConfigureAwait(false))
                    .Select(m => new SearchHit("Memory",
                        m.Pinned ? "Pinned memory" : "Memory", Snip(m.Content), m.UpdatedUtc, m.Id))
                    .ToList()));

        if (skills is { } skillRegistry)
            sources.Add(new Source("Skill", perSourceLimit, async (q, lim, ct) =>
                (await skillRegistry.SearchAsync(q ?? "", lim, ct).ConfigureAwait(false))
                    .Select(s => new SearchHit("Skill", s.Name, Snip(s.Description), s.LastVerified, s.Id))
                    .ToList()));

        if (tasks is { } taskStore)
            sources.Add(new Source("Note", perSourceLimit, async (q, lim, ct) =>
                (await taskStore.SearchNotesAsync(q, lim, ct).ConfigureAwait(false))
                    .Select(n => new SearchHit("Note", "Note", Snip(n.Text), n.CreatedUtc, n.Id))
                    .ToList()));

        if (reminders is { } reminderStore)
            sources.Add(new Source("Reminder", perSourceLimit, async (q, lim, ct) =>
                (await reminderStore.SearchAsync(q, lim, ct).ConfigureAwait(false))
                    .Select(r => new SearchHit("Reminder",
                        r.Fired ? "Reminder (fired)" : "Reminder",
                        Snip(r.Text) + $"  ·  due {r.DueUtc.ToLocalTime():g}", r.CreatedUtc, r.Id))
                    .ToList()));

        if (watchers is { } watcherStore)
            sources.Add(new Source("Watcher", perSourceLimit, async (q, lim, ct) =>
                (await watcherStore.SearchAsync(q, lim, ct).ConfigureAwait(false))
                    .Select(w => new SearchHit("Watcher",
                        w.Fired ? "Watcher (tripped)" : "Watcher",
                        Snip(w.Describe.Length > 0 ? w.Describe : $"{w.Kind}: {w.Arg1}"), w.CreatedUtc, w.Id))
                    .ToList()));

        if (boards is { } boardStore)
            sources.Add(new Source("Board", perSourceLimit, (q, lim, ct) => Task.Run<IReadOnlyList<SearchHit>>(() =>
                boardStore.Search(q, lim)
                    .Select(b => new SearchHit("Board", b.Title, $"board “{b.Name}”", b.UpdatedUtc, b.Name))
                    .ToList(), ct)));

        if (conversation is { } conversationStore)
            sources.Add(new Source("Conversation", perSourceLimit, (q, lim, ct) => Task.Run<IReadOnlyList<SearchHit>>(() =>
                conversationStore.Search(q, lim)
                    .Select(e => new SearchHit("Conversation",
                        string.Equals(e.Role, "user", StringComparison.OrdinalIgnoreCase) ? "You" : "Axon",
                        Snip(e.Text), e.CreatedUtc, null))
                    .ToList(), ct)));

        return new UnifiedSearchService(sources);
    }

    /// <summary>Trim + collapse interior whitespace + cap for a compact one-line snippet.</summary>
    private static string Snip(string? s, int max = 200)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new System.Text.StringBuilder(Math.Min(s.Length, max + 1));
        bool lastSpace = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) { if (!lastSpace) sb.Append(' '); lastSpace = true; }
            else { sb.Append(c); lastSpace = false; }
            if (sb.Length >= max) { sb.Append('…'); break; }
        }
        return sb.ToString().Trim();
    }
}
