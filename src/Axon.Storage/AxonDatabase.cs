using System.IO;
using Microsoft.Data.Sqlite;

namespace Axon.Storage;

/// <summary>
/// SQLite foundation for the Axon §12 safety substrate.
///
/// <para>
/// Owns a single long-lived <see cref="SqliteConnection"/> opened in WAL mode and runs an
/// idempotent migration on construction that creates the two append-only safety tables:
/// </para>
/// <list type="bullet">
///   <item><c>audit</c> — the tamper-evident, hash-chained audit log (one row per privileged action).</item>
///   <item><c>spend</c> — the per-day money cap ledger (USD stored as an invariant-culture decimal string).</item>
///   <item><c>spend_ledger</c> — the per-CALL cost-accounting ledger (W4): one HMAC-sealed row per metered
///         model call (feature/model/token-class breakdown + priced USD), append-only.</item>
///   <item><c>skills</c> — the persistent store of approved, trust-pinned self-written skills (AXON_PRD.md §10).</item>
///   <item><c>memories</c> — the persistent cross-session user-memory store (AXON_PRD.md §14). Unlike the
///         other three this table is mutable-delete (the user can be forgotten); deletions are still
///         recorded in the append-only <c>audit</c> log, so the mutation stays tamper-evident.</item>
///   <item><c>reminders</c> — scheduled reminders/timers (AXON_PRD.md §14). Mutable-delete like memories
///         (a cancel removes the row); a fired reminder is marked, never re-announced. Setting/cancelling
///         is recorded in the <c>audit</c> log.</item>
/// </list>
///
/// <para><b>Concurrency contract.</b></para>
/// All access to the underlying connection MUST go through <see cref="WithConnection{T}"/> /
/// <see cref="WithConnection(Action{SqliteConnection})"/>. Those methods serialize every callback
/// behind a single private monitor lock, so:
/// <list type="bullet">
///   <item>only one command/transaction touches the connection at a time (Microsoft.Data.Sqlite
///         connections are not thread-safe for concurrent use), and</item>
///   <item>audit appends are strictly serializable: a caller can read the chain tail and insert the
///         next row inside one <see cref="WithConnection{T}"/> callback with no interleaving, which is
///         what the hash-chain integrity in <c>IAuditLog</c> relies on.</item>
/// </list>
/// Callbacks should be short and non-reentrant: do not call back into <see cref="WithConnection{T}"/>
/// from inside a callback (the lock is not recursive across logical operations and a nested call would
/// simply re-enter on the same thread — keep each unit of work in one callback). Long-running or
/// blocking work inside a callback stalls every other database consumer, so keep callbacks to the SQL
/// itself.
/// </summary>
public sealed class AxonDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>The on-disk path this database was opened against.</summary>
    public string DatabasePath { get; }

    /// <summary>
    /// Opens (creating if necessary) a SQLite database at <paramref name="databasePath"/>, switches it
    /// to WAL journaling with <c>synchronous=NORMAL</c>, and runs the idempotent safety-table migration.
    /// </summary>
    /// <param name="databasePath">Absolute or relative path to the SQLite database file.</param>
    /// <exception cref="ArgumentException"><paramref name="databasePath"/> is null or whitespace.</exception>
    public AxonDatabase(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path must be a non-empty path.", nameof(databasePath));

        DatabasePath = databasePath;

        // Detected BEFORE Open() (which creates the file under ReadWriteCreate) — auto_vacuum only takes
        // effect on an EMPTY database (or after a full VACUUM), so this is the one moment that can tell a
        // fresh install from an existing one. See ApplyPragmas.
        bool isNewDatabase = !File.Exists(databasePath);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Pooling off: we hold exactly one connection for the lifetime of this instance and
            // serialize access ourselves; pooling would only add surprises around file handles.
            Pooling = false,
        }.ToString();

        _connection = new SqliteConnection(connectionString);
        _connection.Open();

        try
        {
            ApplyPragmas(_connection, isNewDatabase);
            Migrate(_connection);
        }
        catch
        {
            // A malformed/corrupt file fails here (e.g. during the pragma/migration commands, since SQLite
            // defers header validation past Open()). Without this, the connection — and its OS-level file
            // handle/lock — would leak on a thrown-away, never-fully-constructed instance, which would then
            // make OpenWithRecovery's subsequent File.Move of the SAME path fail on Windows ("file in use").
            _connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Corruption-recovery wrapper around the constructor: opens <paramref name="databasePath"/> normally; if
    /// that throws (e.g. "database disk image is malformed" / "file is not a database"), backs up the bad file
    /// (best-effort, plus its -wal/-shm sidecars) to a timestamped <c>.corrupt-&lt;stamp&gt;</c> path and opens
    /// a FRESH database at the original path instead — so a corrupt axon.db degrades to "history reset" rather
    /// than blocking startup entirely. <paramref name="backupPath"/> is set only when recovery actually ran.
    /// Mirrors <c>AppSettings.LoadWithStatus</c>'s corrupt-file recovery posture for the settings file.
    /// </summary>
    public static AxonDatabase OpenWithRecovery(string databasePath, out string? backupPath)
    {
        backupPath = null;
        try
        {
            return new AxonDatabase(databasePath);
        }
        catch (SqliteException ex)
        {
            Axon.Core.Logger.Error(
                $"[AxonDatabase] '{databasePath}' failed to open ({ex.Message}); backing up and recreating.");
        }

        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string backup = databasePath + ".corrupt-" + stamp;
        try
        {
            if (File.Exists(databasePath))
            {
                File.Move(databasePath, backup, overwrite: true);
                backupPath = backup;
            }
        }
        catch (Exception moveEx)
        {
            Axon.Core.Logger.Error($"[AxonDatabase] could not back up corrupt database: {moveEx.Message}");
        }
        // Best-effort: drop WAL/SHM sidecars too, so the fresh open never tries to replay a stale/corrupt WAL
        // against the new (empty) main file.
        foreach (string suffix in new[] { "-wal", "-shm" })
        {
            try
            {
                string sidecar = databasePath + suffix;
                if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            catch { /* best-effort cleanup */ }
        }

        return new AxonDatabase(databasePath); // fresh database at the original path; let this one throw if it also fails
    }

    /// <summary>
    /// Runs <paramref name="work"/> against the shared connection while holding the database lock, and
    /// returns its result. This is the single supported entry point for all reads/writes; it guarantees
    /// no other database operation runs concurrently, making audit appends serializable.
    /// </summary>
    public T WithConnection<T>(Func<SqliteConnection, T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return work(_connection);
        }
    }

    /// <summary>
    /// Void overload of <see cref="WithConnection{T}"/> for callbacks that do not produce a value.
    /// </summary>
    public void WithConnection(Action<SqliteConnection> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            work(_connection);
        }
    }

    private static void ApplyPragmas(SqliteConnection connection, bool isNewDatabase)
    {
        if (isNewDatabase)
        {
            // auto_vacuum only takes effect on an EMPTY database, and it MUST be set BEFORE the first write
            // that fixes the file format — in particular before journal_mode=WAL, which writes the header.
            // Set it here (before Migrate() creates any table) so every NEW install reclaims freed pages
            // incrementally (RunMaintenance below) without ever needing a heavyweight full VACUUM. An EXISTING
            // database is deliberately left alone: retrofitting would require a full VACUUM (rewrites the whole
            // file) — too heavy to force silently on a startup path.
            using var vac = connection.CreateCommand();
            vac.CommandText = "PRAGMA auto_vacuum=INCREMENTAL;";
            vac.ExecuteNonQuery();
        }

        using var cmd = connection.CreateCommand();
        // WAL gives us concurrent readers alongside the single writer and survives process crashes;
        // synchronous=NORMAL is the recommended durability/throughput trade-off under WAL.
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Periodic maintenance: reclaims free pages left by deletes (memories/reminders/watchers/conversation
    /// pruning, clipboard/recall retention trims, …) via <c>PRAGMA incremental_vacuum</c>, then folds the WAL
    /// back into the main file via <c>PRAGMA wal_checkpoint(TRUNCATE)</c> so the WAL doesn't grow unbounded
    /// between natural checkpoints. COMPACTION ONLY: both pragmas operate on free-list bookkeeping and
    /// physical page/file layout — neither touches ROW CONTENT, so the <c>audit</c> table's hash chain
    /// (seq/prev_hash/hmac) is completely untouched and stays exactly as tamper-evident as before. Safe to
    /// call on a schedule (e.g. daily, idle-gated — see the W11 merge notes for the App.xaml.cs timer) and
    /// safe to call repeatedly (a no-op when there is nothing to reclaim, or when this database predates
    /// auto_vacuum and incremental_vacuum is consequently a no-op too). Never throws.
    /// </summary>
    public void RunMaintenance()
    {
        WithConnection(connection =>
        {
            try
            {
                using (var vac = connection.CreateCommand())
                {
                    vac.CommandText = "PRAGMA incremental_vacuum;";
                    vac.ExecuteNonQuery();
                }
                using (var chk = connection.CreateCommand())
                {
                    chk.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    chk.ExecuteNonQuery();
                }
            }
            catch (SqliteException ex)
            {
                // Best-effort: a busy checkpoint (a concurrent reader holding an old snapshot) or a pre-
                // existing database without auto_vacuum enabled must never crash the caller's timer tick.
                Axon.Core.Logger.Log($"[AxonDatabase] maintenance pass skipped: {ex.Message}");
            }
        });
    }

    private static void Migrate(SqliteConnection connection)
    {
        // IF NOT EXISTS makes every statement idempotent, so re-opening an existing database is a no-op.
        // Wrapped in a transaction so a partial migration never leaves only one table present.
        using var transaction = connection.BeginTransaction();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS audit (
                    seq         INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts_utc      TEXT NOT NULL,
                    action      TEXT NOT NULL,
                    scope       TEXT NOT NULL,
                    args_sha256 TEXT NOT NULL,
                    result      TEXT NOT NULL,
                    prev_hash   TEXT NOT NULL,
                    hmac        TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS spend (
                    day  TEXT PRIMARY KEY,
                    usd  TEXT NOT NULL,
                    hmac TEXT NOT NULL
                );

                -- W4: real cost accounting — one append-only row per METERED model call (Axon.Safety.SpendLimiter.
                -- RecordUsageAsync), HMAC-sealed per row like `spend` above. feature is a short tag ('reasoning',
                -- 'dictation', 'distill', 'skill-synth', 'vision-grounding', ...); the four token columns mirror
                -- Axon.Core.LlmUsage; usd is the priced cost (Axon.Safety.ModelPriceTable), invariant-culture text.
                CREATE TABLE IF NOT EXISTS spend_ledger (
                    id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts_utc             TEXT NOT NULL,
                    feature            TEXT NOT NULL,
                    model              TEXT NOT NULL,
                    in_tokens          INTEGER NOT NULL,
                    out_tokens         INTEGER NOT NULL,
                    cache_read_tokens  INTEGER NOT NULL,
                    cache_write_tokens INTEGER NOT NULL,
                    usd                TEXT NOT NULL,
                    hmac               TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_spend_ledger_ts ON spend_ledger(ts_utc);
                CREATE INDEX IF NOT EXISTS idx_spend_ledger_feature ON spend_ledger(feature, ts_utc);

                -- Monotonic high-water mark for the audit chain (tamper-evidence vs TAIL TRUNCATION).
                -- A single row (id=0) records the highest committed seq + that row's hmac, HMAC-sealed under the
                -- app key so it can't be forged offline. The hash-chain alone detects insert/edit/reorder but NOT
                -- deletion of the NEWEST rows (the surviving prefix stays self-consistent); the high-water makes a
                -- chain shorter than (or with a tail that doesn't match) the recorded mark detectable as tampering.
                CREATE TABLE IF NOT EXISTS audit_highwater (
                    id        INTEGER PRIMARY KEY CHECK (id = 0),
                    max_seq   INTEGER NOT NULL,
                    tail_hmac TEXT NOT NULL,
                    hmac      TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS skills (
                    id              TEXT PRIMARY KEY,
                    name            TEXT NOT NULL UNIQUE,
                    description     TEXT NOT NULL,
                    io_signature    TEXT NOT NULL,
                    scope_json      TEXT NOT NULL,
                    code_body       TEXT NOT NULL,
                    version         INTEGER NOT NULL,
                    content_hash    TEXT NOT NULL,
                    last_verified   TEXT NOT NULL,
                    embedding_model TEXT NOT NULL,
                    embedding_dim   INTEGER NOT NULL,
                    search_terms    TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS memories (
                    id                TEXT PRIMARY KEY,
                    content           TEXT NOT NULL,
                    origin            TEXT NOT NULL,   -- 'user' (trusted) | 'derived' (untrusted-sourced, quarantined)
                    source_ref        TEXT NOT NULL,   -- provenance for derived; '' for user
                    pinned            INTEGER NOT NULL,-- 1 = always-on prompt block; 0 = recall-only
                    created_utc       TEXT NOT NULL,
                    updated_utc       TEXT NOT NULL,
                    last_recalled_utc TEXT NOT NULL,
                    recall_count      INTEGER NOT NULL,
                    search_terms      TEXT NOT NULL    -- precomputed lowercased content tokens (lexical recall)
                );

                CREATE INDEX IF NOT EXISTS idx_memories_origin ON memories(origin);

                CREATE TABLE IF NOT EXISTS reminders (
                    id          TEXT PRIMARY KEY,
                    text        TEXT NOT NULL,
                    due_utc     TEXT NOT NULL,   -- ISO-8601 UTC; the scheduler polls due_utc <= now
                    created_utc TEXT NOT NULL,
                    fired       INTEGER NOT NULL -- 1 once announced (never re-fires); cancel deletes the row
                );

                CREATE INDEX IF NOT EXISTS idx_reminders_due ON reminders(fired, due_utc);

                CREATE TABLE IF NOT EXISTS watchers (
                    id          TEXT PRIMARY KEY,
                    kind        TEXT NOT NULL,   -- file_appears | process_starts | process_stops | battery_below
                    arg1        TEXT NOT NULL,   -- folder / process name / threshold percent
                    arg2        TEXT NOT NULL,   -- file pattern ('' when n/a)
                    describe    TEXT NOT NULL,   -- the human line announced when it trips
                    react       TEXT NOT NULL,   -- optional instruction Axon runs as a turn on trip ('' = announce only)
                    fired       INTEGER NOT NULL,-- 1 once tripped (one-shot); cancel deletes the row
                    created_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_watchers_fired ON watchers(fired);

                CREATE TABLE IF NOT EXISTS boards (
                    name        TEXT PRIMARY KEY, -- short stable handle ('portfolio', 'last' = auto-saved most recent)
                    title       TEXT NOT NULL,
                    html        TEXT NOT NULL,    -- the model's ax-* fragment, re-skinned on every show
                    updated_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS sessions (
                    id            TEXT PRIMARY KEY,
                    ts_utc        TEXT NOT NULL,   -- when the turn completed (ISO-8601 UTC)
                    user_text     TEXT NOT NULL,   -- what the user asked (compact, not full transcript)
                    tools_csv     TEXT NOT NULL,   -- distinct tool names used this turn
                    reply_summary TEXT NOT NULL,   -- the spoken reply, trimmed
                    board_title   TEXT NOT NULL,   -- title of a board shown this turn ('' if none)
                    board_summary TEXT NOT NULL,   -- BoardSummary of that board ('' if none) — "that site you showed me"
                    search_terms  TEXT NOT NULL    -- precomputed lowercased tokens (lexical episodic recall)
                );

                CREATE INDEX IF NOT EXISTS idx_sessions_ts ON sessions(ts_utc);

                -- Conversation persistence (AXON_PRD.md §12 layer 5 — live-session replay across restarts).
                -- channel: 'privileged' | 'untrusted' — rehydration MUST restore each row to its original channel.
                -- session_id: new GUID per app start; rehydrate reads the previous session's tail.
                -- content_json: JSON array of block objects (kind + fields); reconstructed to TurnBlock[] on read.
                CREATE TABLE IF NOT EXISTS conversation (
                    id           TEXT PRIMARY KEY,      -- GUID row id (stable reference for conflict-free rewrite)
                    seq          INTEGER NOT NULL,       -- monotonically increasing within a session (ORDER BY seq)
                    channel      TEXT NOT NULL,          -- 'privileged' | 'untrusted'
                    role         TEXT NOT NULL,          -- 'user' | 'assistant'
                    content_json TEXT NOT NULL,          -- JSON array of {kind, ...fields} block objects
                    created_utc  TEXT NOT NULL,          -- ISO-8601 UTC
                    session_id   TEXT NOT NULL           -- GUID identifying the originating app session
                );

                CREATE INDEX IF NOT EXISTS idx_conversation_session_seq ON conversation(session_id, seq);

                -- Tasks/lists/quick-notes (workstream C2a — "the local store that makes Axon useful for
                -- running a life"). All user-authored, trusted DATA — same posture as reminders. name is
                -- case-insensitive-unique so "Grocery"/"grocery" resolve to one list.
                CREATE TABLE IF NOT EXISTS task_lists (
                    id          TEXT PRIMARY KEY,
                    name        TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    kind        TEXT NOT NULL,   -- todo | grocery | habit | custom
                    created_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS task_items (
                    id          TEXT PRIMARY KEY,
                    list_id     TEXT NOT NULL,
                    text        TEXT NOT NULL,
                    checked     INTEGER NOT NULL,
                    checked_utc TEXT,
                    sort        INTEGER NOT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_task_items_list ON task_items(list_id, sort);

                CREATE TABLE IF NOT EXISTS quick_notes (
                    id          TEXT PRIMARY KEY,
                    text        TEXT NOT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_quick_notes_created ON quick_notes(created_utc);

                -- ===================================================================================
                -- C2c: text snippets (instant "insert my <name>" — see Axon.Actions.SnippetTools).
                -- name is the primary key with NOCASE collation, so "Email Sig" and "email sig" collide
                -- (case-insensitive save/lookup); a re-save of the same name overwrites in place.
                -- ===================================================================================
                CREATE TABLE IF NOT EXISTS snippets (
                    name        TEXT PRIMARY KEY COLLATE NOCASE,
                    text        TEXT NOT NULL,
                    created_utc TEXT NOT NULL
                );
                -- ===================================================================================

                -- ===================================================================================
                -- C2b: clipboard history (see Axon.Storage.ClipboardHistoryStore) — a local, bounded,
                -- event-driven capture of copied TEXT. source_process is the foreground app's process
                -- name at capture time ('' when unknown); a capture is NEVER recorded when that process
                -- is in the password-manager denylist (Axon.Core.ScreenContext.IsDenylisted — single-
                -- sourced, never copied). Retention (days) + a hard entry cap are enforced by the store
                -- on every write; text never leaves this local database.
                -- ===================================================================================
                CREATE TABLE IF NOT EXISTS clipboard_history (
                    id             TEXT PRIMARY KEY,
                    text           TEXT NOT NULL,
                    source_process TEXT NOT NULL,
                    created_utc    TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_clipboard_history_created ON clipboard_history(created_utc);
                -- ===================================================================================

                -- ===================================================================================
                -- F2: meeting notes (see Axon.Storage.MeetingStore) — the persisted, retention-bounded
                -- record of a fully-LOCAL meeting-notes session. transcript is the interleaved "Me:/Them:"
                -- lines joined by newlines; recap is the locally-templated structured summary. Both are
                -- derived from the user's OWN captured audio, transcribed on-device (Parakeet) and never
                -- sent anywhere. Retention (days, default 30) + a hard entry cap are enforced by the store
                -- on every write, mirroring clipboard_history — the text never leaves this database.
                -- ===================================================================================
                CREATE TABLE IF NOT EXISTS meetings (
                    id           TEXT PRIMARY KEY,
                    title        TEXT NOT NULL,
                    started_utc  TEXT NOT NULL,
                    ended_utc    TEXT NOT NULL,
                    duration_sec INTEGER NOT NULL,
                    transcript   TEXT NOT NULL,
                    recap        TEXT NOT NULL,
                    created_utc  TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_meetings_created ON meetings(created_utc);
                -- ===================================================================================

                -- ===================================================================================
                -- W1: error inbox (see Axon.Storage.ErrorStore) — a DURABLE, bounded record of surfaced
                -- failures (pipeline stage errors, tool failures, companion feedback) so a self-dismissing
                -- island toast can still be SEEN, retried, and cleared from the Command Center. retry_text is
                -- the original request to re-submit ('' when a failure isn't retryable); dismissed flips to 1
                -- when the user clears a row. Bounded like clipboard_history: per-field char caps + a hard row
                -- cap (oldest pruned) enforced by the store on every write, so it can never grow without bound.
                -- ===================================================================================
                CREATE TABLE IF NOT EXISTS errors (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts_utc     TEXT NOT NULL,
                    source     TEXT NOT NULL,
                    message    TEXT NOT NULL,
                    retry_text TEXT NOT NULL,
                    dismissed  INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_errors_active ON errors(dismissed, id);
                -- ===================================================================================

                -- ===================================================================================
                -- W9: attention inbox (see Axon.AttentionInbox) — the DEFAULT surface for a proactive nudge
                -- (daily briefing / meeting-recap) that used to barge onto the foreground with voice: a small,
                -- bounded, SILENT list the user opens on their own schedule instead. source_ref is an optional
                -- reference the caller can use to re-open the full content ('' when n/a); is_read flips to 1
                -- when the item is opened. Bounded like clipboard_history/errors: per-field char caps + a hard
                -- row cap (oldest pruned) enforced by the store on every write.
                -- ===================================================================================
                CREATE TABLE IF NOT EXISTS attention_inbox (
                    id          TEXT PRIMARY KEY,
                    category    TEXT NOT NULL,
                    title       TEXT NOT NULL,
                    body        TEXT NOT NULL,
                    source_ref  TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    is_read     INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_attention_inbox_created ON attention_inbox(created_utc);
                -- ===================================================================================

                """;
            cmd.ExecuteNonQuery();
        }

        // Columns added AFTER a table first shipped (CREATE TABLE IF NOT EXISTS won't touch an existing table):
        // recurrence + run-as-task on reminders (daily briefings / scheduled tasks).
        EnsureColumn(connection, transaction, "reminders", "recur_daily", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, transaction, "reminders", "run_as_task", "INTEGER NOT NULL DEFAULT 0");
        // Wave-1: richer recurrence rule string (daily, weekly:MON, weekdays, weekends, monthly:15, cron:…).
        // Empty string = no recurrence (one-shot). Legacy rows with recur_daily=1 are back-compat promoted at read time.
        EnsureColumn(connection, transaction, "reminders", "recur", "TEXT NOT NULL DEFAULT ''");

        // Semantic-embedder upgrade: store float32 embedding blobs for memories + sessions so recall can
        // blend cosine similarity with the existing lexical score. NULL = not yet embedded (lazily filled
        // on read for old rows; computed on write for new rows when the embedder is available).
        // 384 dims × 4 bytes = 1536 bytes per row — negligible compared to the text columns.
        EnsureColumn(connection, transaction, "memories",  "embedding_blob", "BLOB");
        EnsureColumn(connection, transaction, "sessions",  "embedding_blob", "BLOB");

        // Workflow skills: a second skill KIND sharing the skills table — "powershell" (a sandboxed code skill,
        // the original) or "workflow" (a saved natural-language routine that orchestrates existing tools, no
        // sandbox). Default keeps every pre-existing row a powershell skill.
        EnsureColumn(connection, transaction, "skills", "kind", "TEXT NOT NULL DEFAULT 'powershell'");

        // C3b: watchers v2 — a data_threshold kind (market/weather price alerts via the existing
        // DataLookupReader), a standing re-arm mode (re-trips after the condition resets + a cooldown, instead
        // of retiring), and a silent notify mode that quietly refreshes a pinned board widget instead of
        // speaking. All additive; a pre-existing row defaults to arg3='' / value=NULL / standing=0 /
        // cooldown_sec=300 / notify='spoken' / widget='' — i.e. exactly today's fire-once, always-spoken
        // behavior, unchanged.
        EnsureColumn(connection, transaction, "watchers", "arg3", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, transaction, "watchers", "value", "REAL");
        EnsureColumn(connection, transaction, "watchers", "standing", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, transaction, "watchers", "cooldown_sec", "INTEGER NOT NULL DEFAULT 300");
        EnsureColumn(connection, transaction, "watchers", "notify", "TEXT NOT NULL DEFAULT 'spoken'");
        EnsureColumn(connection, transaction, "watchers", "widget", "TEXT NOT NULL DEFAULT ''");

        // ===================================================================================
        // F1: Recall — a local, text-first "find that thing I saw" timeline (see Axon.Storage.RecallStore
        // + Axon.RecallCaptureService). A privacy-first, OFF-BY-DEFAULT capture of {utc, process, window
        // title, visible text} on foreground change / periodic same-window sampling. Bounded by retention
        // days AND a hard row cap; text NEVER leaves this local database. Created here — OUTSIDE the big
        // idempotent CREATE block above — because full-text search wants an FTS5 VIRTUAL TABLE, whose
        // creation needs its own try/fallback (a build lacking the fts5 module falls back to a plain,
        // LIKE-searchable table). RecallStore detects which shape exists and adapts.
        // ===================================================================================
        EnsureRecallStorage(connection, transaction);

        // Seed the two starter lists once ('tasks'/'grocery' — INSERT OR IGNORE keyed on the fixed id AND the
        // COLLATE NOCASE unique name, so re-opening an existing database — or one where the user already
        // renamed/removed nothing — is a no-op either way).
        SeedTaskList(connection, transaction, "seed-tasks", TaskListStore.DefaultListName, "todo");
        SeedTaskList(connection, transaction, "seed-grocery", TaskListStore.GroceryListName, "grocery");

        transaction.Commit();
    }

    /// <summary>
    /// Idempotently seeds one starter <c>task_lists</c> row (id, name, kind) with the migration's own
    /// timestamp. INSERT OR IGNORE no-ops once the (PRIMARY KEY id / UNIQUE COLLATE NOCASE name) already
    /// exists, so this is safe to call on every startup.
    /// </summary>
    private static void SeedTaskList(SqliteConnection connection, SqliteTransaction transaction, string id, string name, string kind)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT OR IGNORE INTO task_lists (id, name, kind, created_utc) VALUES ($id, $name, $kind, $created);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Idempotently creates the <c>recall_events</c> table (workstream F1). Prefers an FTS5 virtual table
    /// (title+text indexed, id/process/created_utc UNINDEXED but stored) for fast relevance search; if the
    /// fts5 module is unavailable in this build, falls back to a plain table with a lower-cased
    /// <c>search_terms</c> column queried by LIKE. A failed <c>CREATE VIRTUAL TABLE</c> is a statement-level
    /// error, so the enclosing migration transaction stays usable and the fallback is created on it. No-op when
    /// either shape already exists (re-opening an existing database).
    /// </summary>
    private static void EnsureRecallStorage(SqliteConnection connection, SqliteTransaction transaction)
    {
        using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = "SELECT 1 FROM sqlite_master WHERE name = 'recall_events' LIMIT 1;";
            if (probe.ExecuteScalar() is not null) return; // already present — no-op
        }

        try
        {
            using var fts = connection.CreateCommand();
            fts.Transaction = transaction;
            // unicode61 tokenizer: case/diacritic-folded word matching over title + text.
            fts.CommandText =
                "CREATE VIRTUAL TABLE recall_events USING fts5(" +
                "title, text, id UNINDEXED, process UNINDEXED, created_utc UNINDEXED, " +
                "tokenize = 'unicode61');";
            fts.ExecuteNonQuery();
            return;
        }
        catch (SqliteException)
        {
            // fts5 module unavailable — fall back to a plain, LIKE-searchable table on the SAME transaction.
        }

        using var plain = connection.CreateCommand();
        plain.Transaction = transaction;
        plain.CommandText = """
            CREATE TABLE recall_events (
                id           TEXT PRIMARY KEY,
                process      TEXT NOT NULL,
                title        TEXT NOT NULL,
                text         TEXT NOT NULL,
                created_utc  TEXT NOT NULL,
                search_terms TEXT NOT NULL   -- lower-cased title+text for LIKE fallback
            );

            CREATE INDEX idx_recall_created ON recall_events(created_utc);
            """;
        plain.ExecuteNonQuery();
    }

    /// <summary>
    /// Idempotent additive migration: adds <paramref name="column"/> to <paramref name="table"/> when it isn't
    /// there yet (PRAGMA table_info probe → ALTER TABLE ADD COLUMN). SQLite has no ADD COLUMN IF NOT EXISTS, so
    /// this is the codebase's pattern for evolving a shipped table without rebuilding it.
    /// </summary>
    private static void EnsureColumn(
        SqliteConnection connection, SqliteTransaction transaction, string table, string column, string ddl)
    {
        using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = $"PRAGMA table_info({table});";
            using var rows = probe.ExecuteReader();
            while (rows.Read())
            {
                if (string.Equals(rows.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    return; // already present — re-opening an existing database is a no-op
            }
        }

        using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {ddl};";
        alter.ExecuteNonQuery();
    }

    /// <summary>Closes and disposes the underlying connection. Safe to call more than once.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _connection.Dispose();
        }
    }
}
