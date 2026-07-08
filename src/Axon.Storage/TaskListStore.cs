using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Axon.Storage;

/// <summary>
/// One task/grocery/habit/custom list (AXON_PRD.md workstream C2a — tasks, lists, quick notes).
/// <see cref="Name"/> is unique case-insensitively (COLLATE NOCASE in the schema) — "grocery" and "Grocery"
/// resolve to the same list.
/// </summary>
public sealed record TaskListRecord(string Id, string Name, string Kind, DateTime CreatedUtc);

/// <summary>One item on a <see cref="TaskListRecord"/>.</summary>
public sealed record TaskItemRecord(
    string Id, string ListId, string Text, bool Checked, DateTime? CheckedUtc, int Sort, DateTime CreatedUtc);

/// <summary>A quick, freeform note ("note this: …") — no list, just a timestamped scratchpad entry.</summary>
public sealed record NoteRecord(string Id, string Text, DateTime CreatedUtc);

/// <summary>The compact item shape a board/voice reply needs — no list/sort plumbing.</summary>
public sealed record TaskItemView(string Id, string Text, bool Checked);

/// <summary>One list's current state, ready to bind onto a board or read aloud.</summary>
public sealed record TaskListOverview(string Name, string Kind, IReadOnlyList<TaskItemView> Items, int Remaining);

/// <summary>Outcome of a fuzzy-exact text match against a list's items (check/uncheck/remove).</summary>
public enum TaskMatchOutcome
{
    /// <summary>No item's text matched (exactly or as a substring).</summary>
    NotFound,
    /// <summary>More than one item matched — the caller must ask the user which one.</summary>
    Ambiguous,
    /// <summary>The named list does not exist.</summary>
    ListNotFound,
    /// <summary>Exactly one item matched and the mutation was applied.</summary>
    Ok,
}

/// <summary>
/// Result of a fuzzy-exact match/mutation. <see cref="Candidates"/> is populated only for
/// <see cref="TaskMatchOutcome.Ambiguous"/> (the matching item texts, so the caller can ask "which one?").
/// </summary>
public sealed record TaskMatchResult(
    TaskMatchOutcome Outcome, string ListName, string? ItemText = null, IReadOnlyList<string>? Candidates = null);

/// <summary>
/// Result of an exact-id toggle (<see cref="TaskListStore.ToggleByIdAsync"/>): the matched item's text/list
/// plus the NEW checked state, so the caller can say "Checked off X" vs "Unchecked X" truthfully.
/// </summary>
public sealed record TaskToggleResult(
    TaskMatchOutcome Outcome, string ListName, string? ItemText = null, bool NowChecked = false);

/// <summary>
/// SQLite-backed store for tasks/lists/quick-notes over the <c>task_lists</c>/<c>task_items</c>/
/// <c>quick_notes</c> tables created by <see cref="AxonDatabase"/>. Mirrors <c>SqliteReminderStore</c>: every
/// access goes through the serialized <see cref="AxonDatabase.WithConnection{T}"/>, dates round-trip as
/// ISO-8601 UTC strings, and every row is USER-AUTHORED (typed/spoken by the user), so it is trusted DATA —
/// the same class as reminders — with no untrusted-content handling needed.
///
/// <para><b>List resolution</b> is always case-insensitive (COLLATE NOCASE): "Grocery" and "grocery" are the
/// same list. A list named in a mutator that does not yet exist is CREATED on first write (<see
/// cref="AddItemAsync"/>); a list named in a lookup-only path (check/uncheck/remove/overview) that does not
/// exist returns <see cref="TaskMatchOutcome.ListNotFound"/> / an empty overview instead of being silently
/// created — there is nothing to check off in a list that was never written to.</para>
///
/// <para><b>Bounded storage:</b> each list is capped at <see cref="MaxItemsPerList"/> items and the notes
/// scratchpad at <see cref="MaxNotes"/> — the oldest rows are pruned (by <c>created_utc</c>) once a write
/// would exceed the cap, so a runaway voice loop can never grow the database without bound.</para>
/// </summary>
public sealed class TaskListStore
{
    /// <summary>The default list <c>task_add</c>/<c>task_check</c>/etc. use when the caller omits 'list'.</summary>
    public const string DefaultListName = "tasks";

    /// <summary>The seeded shopping-list name.</summary>
    public const string GroceryListName = "grocery";

    /// <summary>Hard cap on items per list — oldest rows are pruned past this.</summary>
    public const int MaxItemsPerList = 500;

    /// <summary>Hard cap on the quick-notes scratchpad — oldest notes are pruned past this.</summary>
    public const int MaxNotes = 1000;

    /// <summary>Hard cap on a single item/note's text — a task/note is a short phrase, not a document.</summary>
    public const int MaxTextChars = 300;

    private readonly AxonDatabase _database;

    public TaskListStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    // ── Lists ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Looks up a list by name (case-insensitive), creating it if absent. New lists default to kind
    /// "grocery" when named "grocery"/"shopping", "todo" when named the default list, otherwise "custom".
    /// </summary>
    public Task<TaskListRecord> ResolveOrCreateListAsync(string? name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        TaskListRecord record = _database.WithConnection(conn => ResolveOrCreateList(conn, name));
        return Task.FromResult(record);
    }

    /// <summary>Core of <see cref="ResolveOrCreateListAsync"/>, callable from inside an existing connection callback.</summary>
    private static TaskListRecord ResolveOrCreateList(SqliteConnection conn, string? name)
    {
        string requested = string.IsNullOrWhiteSpace(name) ? DefaultListName : name.Trim();

        TaskListRecord? existing = FindListByName(conn, requested);
        if (existing is not null) return existing;

        string id = Guid.NewGuid().ToString("N");
        string kind = InferKind(requested);
        string createdUtc = DateString(DateTime.UtcNow);

        using var insert = conn.CreateCommand();
        insert.CommandText = """
            INSERT INTO task_lists (id, name, kind, created_utc) VALUES ($id, $name, $kind, $created);
            """;
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$name", requested);
        insert.Parameters.AddWithValue("$kind", kind);
        insert.Parameters.AddWithValue("$created", createdUtc);
        insert.ExecuteNonQuery();

        return new TaskListRecord(id, requested, kind, ParseDate(createdUtc));
    }

    /// <summary>Every list, oldest-created first (the seeded 'tasks'/'grocery' lists sort first).</summary>
    public Task<IReadOnlyList<TaskListRecord>> GetAllListsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<TaskListRecord> lists = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, kind, created_utc FROM task_lists ORDER BY created_utc ASC;";
            using var reader = cmd.ExecuteReader();
            var result = new List<TaskListRecord>();
            while (reader.Read())
                result.Add(ReadList(reader));
            return (IReadOnlyList<TaskListRecord>)result;
        });
        return Task.FromResult(lists);
    }

    // ── Items ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Adds an item to the named list (resolved/created case-insensitively; default <see cref="DefaultListName"/>
    /// when <paramref name="listName"/> is null/blank). Prunes the oldest items past <see cref="MaxItemsPerList"/>.
    /// Returns the list it landed in (so the caller can tell the user which list) and the new item's id.
    /// </summary>
    public Task<(TaskListRecord List, string ItemId)> AddItemAsync(string text, string? listName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string norm = NormalizeText(text);
        if (norm.Length == 0)
            throw new ArgumentException("text must not be empty.", nameof(text));

        (TaskListRecord List, string ItemId) result = _database.WithConnection(conn =>
        {
            TaskListRecord list = ResolveOrCreateList(conn, listName);
            using var tx = conn.BeginTransaction();

            int nextSort;
            using (var sortCmd = conn.CreateCommand())
            {
                sortCmd.Transaction = tx;
                sortCmd.CommandText = "SELECT COALESCE(MAX(sort), -1) + 1 FROM task_items WHERE list_id = $listId;";
                sortCmd.Parameters.AddWithValue("$listId", list.Id);
                nextSort = Convert.ToInt32(sortCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            string id = Guid.NewGuid().ToString("N");
            string createdUtc = DateString(DateTime.UtcNow);
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO task_items (id, list_id, text, checked, checked_utc, sort, created_utc)
                    VALUES ($id, $listId, $text, 0, NULL, $sort, $created);
                    """;
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$listId", list.Id);
                insert.Parameters.AddWithValue("$text", norm);
                insert.Parameters.AddWithValue("$sort", nextSort);
                insert.Parameters.AddWithValue("$created", createdUtc);
                insert.ExecuteNonQuery();
            }

            PruneOldest(conn, tx, "task_items", "list_id", list.Id, MaxItemsPerList);

            tx.Commit();
            return (list, id);
        });

        return Task.FromResult(result);
    }

    /// <summary>
    /// Fuzzy-exact matches <paramref name="text"/> against the named list's items and sets their checked state.
    /// Exact (trimmed, case-insensitive) matches are preferred; a substring match is used only when no item
    /// matches exactly. Multiple matches ⇒ <see cref="TaskMatchOutcome.Ambiguous"/> (never guesses).
    /// </summary>
    public Task<TaskMatchResult> SetCheckedAsync(string text, string? listName, bool checkedValue, CancellationToken ct = default)
        => Task.FromResult(MutateByMatch(text, listName, (conn, tx, item) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE task_items SET checked = $checked, checked_utc = $checkedUtc WHERE id = $id;";
            cmd.Parameters.AddWithValue("$checked", checkedValue ? 1 : 0);
            cmd.Parameters.AddWithValue("$checkedUtc", checkedValue ? (object)DateString(DateTime.UtcNow) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.ExecuteNonQuery();
        }));

    /// <summary>
    /// Flips an item's checked state by its EXACT id — the board tap path (a checklist row carries the item
    /// id it rendered; a tap posts it back verbatim, so no fuzzy matching is wanted or safe). Returns Ok with
    /// the item's text, list name and NEW state, or NotFound when the id no longer exists (e.g. the item was
    /// removed by voice after the board rendered — the board reconciles on its next refresh).
    /// </summary>
    public Task<TaskToggleResult> ToggleByIdAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        TaskToggleResult result = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            string itemText;
            string listName;
            bool nowChecked;
            using (var find = conn.CreateCommand())
            {
                find.Transaction = tx;
                find.CommandText = """
                    SELECT i.text, i.checked, l.name FROM task_items i
                    JOIN task_lists l ON l.id = i.list_id
                    WHERE i.id = $id;
                    """;
                find.Parameters.AddWithValue("$id", id);
                using var reader = find.ExecuteReader();
                if (!reader.Read())
                    return new TaskToggleResult(TaskMatchOutcome.NotFound, "");
                itemText = reader.GetString(0);
                nowChecked = reader.GetInt64(1) == 0; // flip
                listName = reader.GetString(2);
            }
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE task_items SET checked = $checked, checked_utc = $checkedUtc WHERE id = $id;";
                upd.Parameters.AddWithValue("$checked", nowChecked ? 1 : 0);
                upd.Parameters.AddWithValue("$checkedUtc", nowChecked ? (object)DateString(DateTime.UtcNow) : DBNull.Value);
                upd.Parameters.AddWithValue("$id", id);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
            return new TaskToggleResult(TaskMatchOutcome.Ok, listName, itemText, nowChecked);
        });
        return Task.FromResult(result);
    }

    /// <summary>Fuzzy-exact matches and permanently deletes the item.</summary>
    public Task<TaskMatchResult> RemoveItemAsync(string text, string? listName, CancellationToken ct = default)
        => Task.FromResult(MutateByMatch(text, listName, (conn, tx, item) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM task_items WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.ExecuteNonQuery();
        }));

    /// <summary>Unchecks every item on the named list (a habit list's daily/weekly reset). Returns the count reset.</summary>
    public Task<int> ResetAllAsync(string listName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int reset = _database.WithConnection(conn =>
        {
            TaskListRecord? list = FindListByName(conn, listName);
            if (list is null) return 0;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE task_items SET checked = 0, checked_utc = NULL WHERE list_id = $listId AND checked = 1;";
            cmd.Parameters.AddWithValue("$listId", list.Id);
            return cmd.ExecuteNonQuery();
        });
        return Task.FromResult(reset);
    }

    /// <summary>
    /// Snapshot of one named list, or every list (oldest-created first) when <paramref name="listName"/> is
    /// null/blank. A named list that does not exist yields an empty result (not an error) — the caller decides
    /// how to phrase "no such list".
    /// </summary>
    public Task<IReadOnlyList<TaskListOverview>> GetOverviewAsync(string? listName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<TaskListOverview> overview = _database.WithConnection(conn =>
        {
            List<TaskListRecord> lists;
            if (string.IsNullOrWhiteSpace(listName))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, name, kind, created_utc FROM task_lists ORDER BY created_utc ASC;";
                using var reader = cmd.ExecuteReader();
                lists = new List<TaskListRecord>();
                while (reader.Read())
                    lists.Add(ReadList(reader));
            }
            else
            {
                TaskListRecord? found = FindListByName(conn, listName);
                lists = found is null ? new List<TaskListRecord>() : new List<TaskListRecord> { found };
            }

            var result = new List<TaskListOverview>(lists.Count);
            foreach (var list in lists)
            {
                using var itemCmd = conn.CreateCommand();
                itemCmd.CommandText =
                    "SELECT id, text, checked FROM task_items WHERE list_id = $listId ORDER BY sort ASC, created_utc ASC;";
                itemCmd.Parameters.AddWithValue("$listId", list.Id);
                using var itemReader = itemCmd.ExecuteReader();
                var items = new List<TaskItemView>();
                int remaining = 0;
                while (itemReader.Read())
                {
                    bool isChecked = itemReader.GetInt32(2) != 0;
                    if (!isChecked) remaining++;
                    items.Add(new TaskItemView(itemReader.GetString(0), itemReader.GetString(1), isChecked));
                }
                result.Add(new TaskListOverview(list.Name, list.Kind, items, remaining));
            }
            return (IReadOnlyList<TaskListOverview>)result;
        });

        return Task.FromResult(overview);
    }

    // ── Quick notes ──────────────────────────────────────────────────────────

    /// <summary>Adds a quick note; prunes the oldest notes past <see cref="MaxNotes"/>. Returns the new note's id.</summary>
    public Task<string> AddNoteAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string norm = NormalizeText(text);
        if (norm.Length == 0)
            throw new ArgumentException("text must not be empty.", nameof(text));

        string id = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();
            string noteId = Guid.NewGuid().ToString("N");
            string createdUtc = DateString(DateTime.UtcNow);

            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO quick_notes (id, text, created_utc) VALUES ($id, $text, $created);";
                insert.Parameters.AddWithValue("$id", noteId);
                insert.Parameters.AddWithValue("$text", norm);
                insert.Parameters.AddWithValue("$created", createdUtc);
                insert.ExecuteNonQuery();
            }

            PruneOldest(conn, tx, "quick_notes", filterColumn: null, filterValue: null, MaxNotes);

            tx.Commit();
            return noteId;
        });

        return Task.FromResult(id);
    }

    /// <summary>
    /// Recent notes, newest first. With no <paramref name="query"/> returns the most recent
    /// <paramref name="limit"/> notes; otherwise a case-insensitive substring search over all notes.
    /// </summary>
    public Task<IReadOnlyList<NoteRecord>> SearchNotesAsync(string? query, int limit = 10, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 10;

        IReadOnlyList<NoteRecord> notes = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText = "SELECT id, text, created_utc FROM quick_notes ORDER BY created_utc DESC LIMIT $limit;";
            }
            else
            {
                cmd.CommandText =
                    "SELECT id, text, created_utc FROM quick_notes WHERE text LIKE $like ESCAPE '\\' " +
                    "ORDER BY created_utc DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(query.Trim()) + "%");
            }
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            var result = new List<NoteRecord>();
            while (reader.Read())
                result.Add(new NoteRecord(reader.GetString(0), reader.GetString(1), ParseDate(reader.GetString(2))));
            return (IReadOnlyList<NoteRecord>)result;
        });

        return Task.FromResult(notes);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    /// <summary>
    /// Shared fuzzy-exact-match-then-mutate flow for check/uncheck/remove: resolves the list (no create),
    /// matches <paramref name="text"/> against its items (exact first, substring fallback), and applies
    /// <paramref name="mutate"/> to the single matched item inside the same transaction the match ran in.
    /// </summary>
    private TaskMatchResult MutateByMatch(
        string text, string? listName, Action<SqliteConnection, SqliteTransaction, TaskItemRecord> mutate)
    {
        string query = NormalizeText(text);
        string effectiveListName = string.IsNullOrWhiteSpace(listName) ? DefaultListName : listName.Trim();

        return _database.WithConnection(conn =>
        {
            TaskListRecord? list = FindListByName(conn, effectiveListName);
            if (list is null)
                return new TaskMatchResult(TaskMatchOutcome.ListNotFound, effectiveListName);

            var items = new List<TaskItemRecord>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT id, list_id, text, checked, checked_utc, sort, created_utc FROM task_items " +
                    "WHERE list_id = $listId ORDER BY sort ASC, created_utc ASC;";
                cmd.Parameters.AddWithValue("$listId", list.Id);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    items.Add(ReadItem(reader));
            }

            var exact = items.Where(i => string.Equals(i.Text.Trim(), query, StringComparison.OrdinalIgnoreCase)).ToList();
            List<TaskItemRecord> candidates = exact.Count > 0
                ? exact
                : items.Where(i =>
                    i.Text.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    query.Contains(i.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

            if (candidates.Count == 0)
                return new TaskMatchResult(TaskMatchOutcome.NotFound, list.Name);
            if (candidates.Count > 1)
                return new TaskMatchResult(TaskMatchOutcome.Ambiguous, list.Name,
                    Candidates: candidates.Select(c => c.Text).ToList());

            TaskItemRecord match = candidates[0];
            using var tx = conn.BeginTransaction();
            mutate(conn, tx, match);
            tx.Commit();
            return new TaskMatchResult(TaskMatchOutcome.Ok, list.Name, match.Text);
        });
    }

    /// <summary>Looks up a list by name, COLLATE NOCASE (matches the schema's unique index) — no creation.</summary>
    private static TaskListRecord? FindListByName(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, kind, created_utc FROM task_lists WHERE name = $name COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", name);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadList(reader) : null;
    }

    /// <summary>
    /// Deletes the oldest rows in <paramref name="table"/> (optionally scoped to a single
    /// <paramref name="filterValue"/> in <paramref name="filterColumn"/>) past <paramref name="cap"/>, oldest
    /// <c>created_utc</c> first. Runs inside the caller's transaction.
    /// </summary>
    private static void PruneOldest(
        SqliteConnection conn, SqliteTransaction tx, string table,
        string? filterColumn, string? filterValue, int cap)
    {
        string scope = filterColumn is null ? "" : $"WHERE {filterColumn} = $scope";
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = $"SELECT COUNT(*) FROM {table} {scope};";
        if (filterColumn is not null) countCmd.Parameters.AddWithValue("$scope", filterValue);
        long count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count <= cap) return;

        int excess = (int)(count - cap);
        using var pruneCmd = conn.CreateCommand();
        pruneCmd.Transaction = tx;
        pruneCmd.CommandText = $"""
            DELETE FROM {table} WHERE id IN (
                SELECT id FROM {table} {scope} ORDER BY created_utc ASC LIMIT $excess
            );
            """;
        if (filterColumn is not null) pruneCmd.Parameters.AddWithValue("$scope", filterValue);
        pruneCmd.Parameters.AddWithValue("$excess", excess);
        pruneCmd.ExecuteNonQuery();
    }

    private static string InferKind(string listName) =>
        string.Equals(listName, GroceryListName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(listName, "shopping", StringComparison.OrdinalIgnoreCase)
            ? "grocery"
            : string.Equals(listName, DefaultListName, StringComparison.OrdinalIgnoreCase)
                ? "todo"
                : "custom";

    private static TaskListRecord ReadList(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Name: reader.GetString(1),
        Kind: reader.GetString(2),
        CreatedUtc: ParseDate(reader.GetString(3)));

    private static TaskItemRecord ReadItem(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        ListId: reader.GetString(1),
        Text: reader.GetString(2),
        Checked: reader.GetInt32(3) != 0,
        CheckedUtc: reader.IsDBNull(4) ? null : ParseDate(reader.GetString(4)),
        Sort: reader.GetInt32(5),
        CreatedUtc: ParseDate(reader.GetString(6)));

    private static string NormalizeText(string? text)
    {
        string trimmed = (text ?? "").Trim();
        return trimmed.Length <= MaxTextChars ? trimmed : trimmed[..MaxTextChars];
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
