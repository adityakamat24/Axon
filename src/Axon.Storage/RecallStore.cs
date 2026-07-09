using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Axon.Storage;

/// <summary>One captured recall event: a moment the user had something on screen.</summary>
public sealed record RecallEventRecord(string Id, string Process, string Title, string Text, DateTime CreatedUtc);

/// <summary>
/// SQLite-backed store for local, text-first "what did I have on screen" recall (workstream F1) over the
/// <c>recall_events</c> table created by <see cref="AxonDatabase"/>. Mirrors <see cref="ClipboardHistoryStore"/>'s
/// posture: every access goes through the serialized <see cref="AxonDatabase.WithConnection{T}"/>, dates
/// round-trip as ISO-8601 UTC strings, and rows are pruned on every write so the table can never grow without
/// bound.
///
/// <para><b>Full-text search.</b> The store adapts to whichever <c>recall_events</c> shape the migration
/// created: an FTS5 virtual table (<see cref="FullTextSearchEnabled"/> = true — the default in this build,
/// Microsoft.Data.Sqlite's bundled e_sqlite3 ships fts5) searched with <c>MATCH</c>, or — if the fts5 module
/// is unavailable — a plain table with a lower-cased <c>search_terms</c> column searched with <c>LIKE</c>.
/// Both return the SAME <see cref="RecallEventRecord"/> shape, newest-first.</para>
///
/// <para><b>Privacy/bounds.</b> Each row's text is capped at <see cref="MaxTextChars"/> (~4 KB) and its title
/// at <see cref="MaxTitleChars"/>; every write prunes rows older than the caller-supplied retention window AND
/// caps the table at <see cref="MaxRows"/> (oldest first). The store never decides WHETHER to capture (that is
/// the caller's job — see <c>Axon.RecallCaptureService</c>, which consults the password-manager denylist and
/// the user's exclusions before ever calling <see cref="AddAsync"/>); it only decides how long to keep what it
/// is given. Text never leaves this local database.</para>
///
/// <para><b>Dedupe.</b> <see cref="AddAsync"/> skips the insert (returns false) when the (process, title, text)
/// triple is IDENTICAL (ordinal) to the most-recently-captured row — a re-sample of an unchanged window, or a
/// double foreground event, never grows the table with duplicate consecutive rows. A property of the STORE, so
/// it survives an app restart.</para>
/// </summary>
public sealed class RecallStore
{
    /// <summary>Hard cap on total rows — oldest are pruned past this (workstream default 20 000).</summary>
    public const int MaxRows = 20_000;

    /// <summary>Default retention window (days) when the caller passes a non-positive value.</summary>
    public const int DefaultRetentionDays = 7;

    /// <summary>Hard cap on one row's captured visible text (~4 KB per snapshot).</summary>
    public const int MaxTextChars = 4_096;

    /// <summary>Hard cap on a window title.</summary>
    public const int MaxTitleChars = 512;

    private readonly AxonDatabase _database;

    /// <summary>
    /// True when <c>recall_events</c> is an FTS5 virtual table (search uses <c>MATCH</c>); false when the build
    /// lacked the fts5 module and the store fell back to a plain table searched with <c>LIKE</c>. Exposed so the
    /// app can log which path is live and tests can assert the build's capability.
    /// </summary>
    public bool FullTextSearchEnabled { get; }

    public RecallStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        FullTextSearchEnabled = DetectFts(database);
    }

    private static bool DetectFts(AxonDatabase database) => database.WithConnection(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE name = 'recall_events' LIMIT 1;";
        return cmd.ExecuteScalar() is string sql &&
               sql.Contains("fts5", StringComparison.OrdinalIgnoreCase);
    });

    /// <summary>
    /// Records one recall capture. Normalizes/caps the fields, dedupes against the immediately-previous row
    /// ((process, title, text) ordinal — returns false, no-op), inserts, then prunes rows older than
    /// <paramref name="retentionDays"/> (or <see cref="DefaultRetentionDays"/> when non-positive) AND caps the
    /// table at <see cref="MaxRows"/> (oldest first). Returns true when a NEW row was inserted. A capture with
    /// no process and no title and no text is dropped (returns false).
    /// </summary>
    public Task<bool> AddAsync(string? process, string? title, string? text, int retentionDays, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string proc = Cap((process ?? "").Trim(), 128);
        string ttl = NormalizeWhitespace(title, MaxTitleChars);
        string txt = NormalizeWhitespace(text, MaxTextChars);
        if (proc.Length == 0 && ttl.Length == 0 && txt.Length == 0) return Task.FromResult(false);
        int days = retentionDays > 0 ? retentionDays : DefaultRetentionDays;

        bool inserted = _database.WithConnection(conn =>
        {
            using var tx = conn.BeginTransaction();

            using (var last = conn.CreateCommand())
            {
                last.Transaction = tx;
                last.CommandText = "SELECT process, title, text FROM recall_events ORDER BY rowid DESC LIMIT 1;";
                using var r = last.ExecuteReader();
                if (r.Read() &&
                    string.Equals(r.GetString(0), proc, StringComparison.Ordinal) &&
                    string.Equals(r.GetString(1), ttl, StringComparison.Ordinal) &&
                    string.Equals(r.GetString(2), txt, StringComparison.Ordinal))
                {
                    tx.Commit(); // read-only no-op; consecutive duplicate
                    return false;
                }
            }

            string id = Guid.NewGuid().ToString("N");
            string createdUtc = DateString(DateTime.UtcNow);
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = FullTextSearchEnabled
                    ? "INSERT INTO recall_events (title, text, id, process, created_utc) " +
                      "VALUES ($title, $text, $id, $proc, $created);"
                    : "INSERT INTO recall_events (id, process, title, text, created_utc, search_terms) " +
                      "VALUES ($id, $proc, $title, $text, $created, $terms);";
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$proc", proc);
                insert.Parameters.AddWithValue("$title", ttl);
                insert.Parameters.AddWithValue("$text", txt);
                insert.Parameters.AddWithValue("$created", createdUtc);
                if (!FullTextSearchEnabled)
                    insert.Parameters.AddWithValue("$terms", (ttl + " " + txt).ToLowerInvariant());
                insert.ExecuteNonQuery();
            }

            PruneExpired(conn, tx, days);
            PruneOldestBeyondCap(conn, tx, MaxRows);

            tx.Commit();
            return true;
        });

        return Task.FromResult(inserted);
    }

    /// <summary>
    /// Searches title+text, newest-first. With no <paramref name="query"/> returns the most recent rows;
    /// otherwise FTS5 <c>MATCH</c> (prefix, all-terms) when <see cref="FullTextSearchEnabled"/>, else a
    /// tokenized <c>LIKE</c> over the lower-cased search-terms column. <paramref name="sinceUtc"/>, when set,
    /// restricts to rows created at/after it (the "when" filter — today/yesterday/this week).
    /// </summary>
    public Task<IReadOnlyList<RecallEventRecord>> SearchAsync(
        string? query, DateTime? sinceUtc = null, int limit = 30, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) limit = 30;
        string[] tokens = Tokenize(query);
        string? since = sinceUtc is { } s ? DateString(s) : null;

        IReadOnlyList<RecallEventRecord> results = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            var where = new List<string>();

            if (tokens.Length > 0)
            {
                if (FullTextSearchEnabled)
                {
                    where.Add("recall_events MATCH $match");
                    cmd.Parameters.AddWithValue("$match", BuildFtsMatch(tokens));
                }
                else
                {
                    for (int i = 0; i < tokens.Length; i++)
                    {
                        where.Add($"search_terms LIKE $t{i} ESCAPE '\\'");
                        cmd.Parameters.AddWithValue($"$t{i}", "%" + EscapeLike(tokens[i]) + "%");
                    }
                }
            }
            if (since is not null)
            {
                where.Add("created_utc >= $since");
                cmd.Parameters.AddWithValue("$since", since);
            }

            string whereSql = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
            // FTS5 rowids increase with insert order (newest-last), so rowid DESC is newest-first; the plain
            // table orders by the stored timestamp then rowid. Both yield newest-first.
            string orderSql = FullTextSearchEnabled ? " ORDER BY rowid DESC" : " ORDER BY created_utc DESC, rowid DESC";
            cmd.CommandText =
                "SELECT id, process, title, text, created_utc FROM recall_events" + whereSql + orderSql + " LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            var list = new List<RecallEventRecord>();
            while (reader.Read()) list.Add(ReadRow(reader));
            return (IReadOnlyList<RecallEventRecord>)list;
        });

        return Task.FromResult(results);
    }

    /// <summary>Total rows currently stored.</summary>
    public Task<int> CountAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int n = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM recall_events;";
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        });
        return Task.FromResult(n);
    }

    /// <summary>Deletes every row immediately (the "purge all" privacy control). Returns rows removed.</summary>
    public Task<int> PurgeAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int count = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM recall_events;";
            return cmd.ExecuteNonQuery();
        });
        return Task.FromResult(count);
    }

    // ── Internals ────────────────────────────────────────────────────────────

    private static void PruneExpired(SqliteConnection conn, SqliteTransaction tx, int retentionDays)
    {
        string cutoff = DateString(DateTime.UtcNow.AddDays(-retentionDays));
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM recall_events WHERE created_utc < $cutoff;";
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        cmd.ExecuteNonQuery();
    }

    private static void PruneOldestBeyondCap(SqliteConnection conn, SqliteTransaction tx, int cap)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = "SELECT COUNT(*) FROM recall_events;";
        long count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (count <= cap) return;

        int excess = (int)(count - cap);
        using var pruneCmd = conn.CreateCommand();
        pruneCmd.Transaction = tx;
        pruneCmd.CommandText =
            "DELETE FROM recall_events WHERE rowid IN " +
            "(SELECT rowid FROM recall_events ORDER BY rowid ASC LIMIT $excess);";
        pruneCmd.Parameters.AddWithValue("$excess", excess);
        pruneCmd.ExecuteNonQuery();
    }

    private static RecallEventRecord ReadRow(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Process: reader.GetString(1),
        Title: reader.GetString(2),
        Text: reader.GetString(3),
        CreatedUtc: ParseDate(reader.GetString(4)));

    /// <summary>Word tokens (letters/digits) of a query, lower-cased; empty when the query has none.</summary>
    private static string[] Tokenize(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<string>();
        var tokens = new List<string>();
        var sb = new StringBuilder();
        foreach (char c in query)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        // Cap the term count so a pathological query can't build a runaway MATCH/LIKE.
        return tokens.Count <= 12 ? tokens.ToArray() : tokens.GetRange(0, 12).ToArray();
    }

    /// <summary>
    /// Builds a safe FTS5 MATCH expression from already-tokenized terms: each term is double-quoted (so it is a
    /// string literal, never an fts5 operator) with a trailing prefix <c>*</c>, joined by spaces = implicit AND.
    /// </summary>
    private static string BuildFtsMatch(string[] tokens)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < tokens.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append('"').Append(tokens[i].Replace("\"", "\"\"")).Append("\"*");
        }
        return sb.ToString();
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Trim + collapse interior whitespace runs to single spaces + cap. Defensive: callers normalize too.</summary>
    private static string NormalizeWhitespace(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        bool lastSpace = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) { if (!lastSpace) sb.Append(' '); lastSpace = true; }
            else { sb.Append(c); lastSpace = false; }
        }
        string t = sb.ToString().Trim();
        return t.Length <= max ? t : t[..max];
    }

    private static string DateString(DateTime dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
