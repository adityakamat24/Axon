using System.Globalization;
using System.Text.Json;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon;

/// <summary>One saved canvas board: a stable name → the model's ax-* fragment (and optional BoardSpec v2 JSON), re-renderable instantly (zero LLM).</summary>
public sealed record BoardRecord(string Name, string Title, string Html, DateTime UpdatedUtc, string? SpecJson = null);

/// <summary>
/// SQLite persistence for PINNED BOARDS over the <c>boards</c> table (mirrors the reminder-store shape:
/// serialized <see cref="AxonDatabase.WithConnection{T}"/> access, ISO-8601 dates, upsert on name). Every
/// <c>show_view</c> auto-saves under the reserved name <see cref="LastBoard"/>; an explicit <c>pin</c> saves a
/// named board. <c>show_board</c> re-renders saved HTML through the normal canvas path — display-only
/// persistence, no privileged effects.
/// </summary>
public sealed class SqliteBoardStore
{
    /// <summary>The reserved auto-save slot — always the most recent board ("bring back the board").</summary>
    public const string LastBoard = "last";

    private readonly AxonDatabase _database;

    public SqliteBoardStore(AxonDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        MigrateSpecColumn();
    }

    /// <summary>
    /// Idempotent migration: adds the nullable <c>spec_json</c> column to the boards table when it
    /// is absent (follows the same PRAGMA table_info probe pattern as AxonDatabase.EnsureColumn).
    /// </summary>
    private void MigrateSpecColumn()
    {
        _database.WithConnection(conn =>
        {
            // Check whether the column already exists.
            bool exists = false;
            using (var probe = conn.CreateCommand())
            {
                probe.CommandText = "PRAGMA table_info(boards);";
                using var rows = probe.ExecuteReader();
                while (rows.Read())
                {
                    if (string.Equals(rows.GetString(1), "spec_json", StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
            }

            if (!exists)
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = "ALTER TABLE boards ADD COLUMN spec_json TEXT;";
                alter.ExecuteNonQuery();
            }
        });
    }

    /// <summary>Saves/replaces a board under <paramref name="name"/> (lowercased, trimmed).</summary>
    public void Save(string name, string title, string html, string? specJson = null)
    {
        string key = Normalize(name);
        if (key.Length == 0 || string.IsNullOrWhiteSpace(html))
            return;

        _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO boards (name, title, html, spec_json, updated_utc)
                VALUES ($name, $title, $html, $spec, $updated)
                ON CONFLICT(name) DO UPDATE SET
                    title       = excluded.title,
                    html        = excluded.html,
                    spec_json   = excluded.spec_json,
                    updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$name", key);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$html", html);
            cmd.Parameters.AddWithValue("$spec", (object?)specJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        });
    }

    /// <summary>The saved board, or null. Name matching is case-insensitive via normalization.</summary>
    public BoardRecord? Get(string name)
    {
        string key = Normalize(name);
        if (key.Length == 0)
            return null;

        return _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, title, html, updated_utc, spec_json FROM boards WHERE name = $name;";
            cmd.Parameters.AddWithValue("$name", key);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return (BoardRecord?)null;
            string? specJson = reader.IsDBNull(4) ? null : reader.GetString(4);
            return new BoardRecord(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind).ToUniversalTime(),
                specJson);
        });
    }

    /// <summary>All saved boards, most recently updated first.</summary>
    public IReadOnlyList<BoardRecord> List()
    {
        return _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, title, html, updated_utc, spec_json FROM boards ORDER BY updated_utc DESC;";
            using var reader = cmd.ExecuteReader();
            var list = new List<BoardRecord>();
            while (reader.Read())
            {
                string? specJson = reader.IsDBNull(4) ? null : reader.GetString(4);
                list.Add(new BoardRecord(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind).ToUniversalTime(),
                    specJson));
            }
            return (IReadOnlyList<BoardRecord>)list;
        });
    }

    /// <summary>
    /// W1 Command Center cross-store search: saved boards whose name or title matches <paramref name="query"/>
    /// (case-insensitive substring), most-recently-updated first, bounded at <paramref name="limit"/>. With no
    /// query returns the most-recently-updated boards. Additive read; mirrors <see cref="List"/>'s projection.
    /// </summary>
    public IReadOnlyList<BoardRecord> Search(string? query, int limit = 20)
    {
        if (limit <= 0) limit = 20;
        return _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText =
                    "SELECT name, title, html, updated_utc, spec_json FROM boards ORDER BY updated_utc DESC LIMIT $limit;";
            }
            else
            {
                cmd.CommandText =
                    "SELECT name, title, html, updated_utc, spec_json FROM boards " +
                    "WHERE name LIKE $like ESCAPE '\\' OR title LIKE $like ESCAPE '\\' " +
                    "ORDER BY updated_utc DESC LIMIT $limit;";
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(query.Trim()) + "%");
            }
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            var list = new List<BoardRecord>();
            while (reader.Read())
            {
                string? specJson = reader.IsDBNull(4) ? null : reader.GetString(4);
                list.Add(new BoardRecord(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind).ToUniversalTime(),
                    specJson));
            }
            return (IReadOnlyList<BoardRecord>)list;
        });
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>Deletes a saved board; true when a row was removed.</summary>
    public bool Delete(string name)
    {
        string key = Normalize(name);
        if (key.Length == 0)
            return false;

        return _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM boards WHERE name = $name;";
            cmd.Parameters.AddWithValue("$name", key);
            return cmd.ExecuteNonQuery() > 0;
        });
    }

    /// <summary>Board names are short stable handles: lowercased, trimmed, capped.</summary>
    public static string Normalize(string? name)
    {
        string n = (name ?? "").Trim().ToLowerInvariant();
        return n.Length <= 60 ? n : n[..60];
    }
}

/// <summary>The <c>show_board</c> tool — re-renders a SAVED board instantly (no data gathering, no cost).</summary>
public sealed class ShowBoardTool : ITool
{
    public const string ToolName = "show_board";
    private readonly SqliteBoardStore _store;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    /// <param name="store">The board store.</param>
    /// <param name="render">Render callback.</param>
    /// <param name="boardHost">
    /// Optional: when supplied, spec boards re-register a live <see cref="BoardRuntime"/> on recall
    /// so their charts hydrate and their refresh timer restarts — same contract as
    /// <see cref="ShowViewTool"/>. May be null in tests or when the canvas is unavailable.
    /// </param>
    public ShowBoardTool(SqliteBoardStore store, Action<ViewPayload?> render, BoardHost? boardHost = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(render);
        _store = store;
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Instantly re-display a SAVED board on screen — no data gathering needed. Use for \"show my " +
                "<name> board\" (a board pinned earlier via show_view's 'pin') and \"bring back the board\"/" +
                "\"show the last board\" (name: \"last\" — the most recent board is always auto-saved there). " +
                "If the user wants FRESH data, gather it and use show_view instead.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "The saved board's name (e.g. 'portfolio'), or 'last' for the most recent board." }
                  },
                  "required": ["name"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? name = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("name", out var v) &&
                       v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(ToolResult.Error(toolUseId, "show_board needs 'name'."));

        BoardRecord? board = _store.Get(name!);
        if (board is null)
        {
            var known = _store.List().Select(b => b.Name).ToArray();
            return Task.FromResult(ToolResult.Error(toolUseId, known.Length == 0
                ? $"No saved board called '{name}'. No boards are saved yet."
                : $"No saved board called '{name}'. Saved boards: {string.Join(", ", known)}."));
        }

        // For spec boards, re-render through BuildSpec so the renderer/shell is always fresh,
        // and re-register a live BoardRuntime so charts hydrate and the refresh timer restarts.
        string renderedHtml = board.Html;
        if (!string.IsNullOrWhiteSpace(board.SpecJson))
        {
            string mode = "board";
            try
            {
                var specEl = System.Text.Json.JsonDocument.Parse(board.SpecJson!).RootElement;
                if (specEl.TryGetProperty("mode", out var mEl) && mEl.ValueKind == System.Text.Json.JsonValueKind.String)
                    mode = mEl.GetString() ?? "board";
            }
            catch { }
            renderedHtml = CanvasTemplateSpec.BuildSpec(board.Title, board.SpecJson!, mode);

            // Register the runtime so the recalled board gets live sources + refresh.
            // Mirrors the ShowViewTool path: ArgumentException = source security violation (log + render without runtime).
            if (_boardHost is not null)
            {
                string boardId = board.Name;
                try
                {
                    _boardHost.CreateAndRegister(boardId, board.SpecJson!, initialData: null);
                }
                catch (ArgumentException ex)
                {
                    Logger.Log($"[ShowBoard] runtime not registered for '{boardId}' — source security violation: {ex.Message}");
                }
                catch (Exception ex)
                {
                    Logger.Log($"[ShowBoard] runtime registration failed for '{boardId}' (board still shown): {ex.Message}");
                }
            }
        }

        bool isWidget = !string.IsNullOrWhiteSpace(board.SpecJson) &&
                        string.Equals(GetSpecMode(board.SpecJson!), "widget", StringComparison.OrdinalIgnoreCase);

        // Widget boards recalled via show_board restore as widgets (IsWidget + Pin = board.Name);
        // board-mode recalled boards always go to the canvas.
        _render(new ViewPayload(board.Title, renderedHtml,
            Pin: isWidget ? board.Name : null,
            SpecJson: board.SpecJson,
            IsWidget: isWidget));
        return Task.FromResult(ToolResult.Ok(toolUseId,
            $"Re-displayed the saved board '{board.Name}' (from {board.UpdatedUtc:yyyy-MM-dd HH:mm} UTC). Note: its " +
            "data is from when it was saved — offer to refresh if the user wants current data."));
    }

    private static string GetSpecMode(string specJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(specJson);
            return doc.RootElement.TryGetProperty("mode", out var m) ? m.GetString() ?? "board" : "board";
        }
        catch { return "board"; }
    }
}

/// <summary>The <c>list_boards</c> tool — what's pinned.</summary>
public sealed class ListBoardsTool : ITool
{
    public const string ToolName = "list_boards";
    private readonly SqliteBoardStore _store;

    public ListBoardsTool(SqliteBoardStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description: "List the saved/pinned boards (name + title + when each was last updated).",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        var boards = _store.List();
        if (boards.Count == 0)
            return Task.FromResult(ToolResult.Ok(toolUseId, "No boards saved yet."));
        string lines = string.Join("\n", boards.Select(b =>
            $"- {b.Name}: \"{b.Title}\" (updated {b.UpdatedUtc:yyyy-MM-dd HH:mm} UTC)"));
        return Task.FromResult(ToolResult.Ok(toolUseId, $"Saved boards:\n{lines}"));
    }
}

/// <summary>The <c>delete_board</c> tool — unpins a saved board.</summary>
public sealed class DeleteBoardTool : ITool
{
    public const string ToolName = "delete_board";
    private readonly SqliteBoardStore _store;

    public DeleteBoardTool(SqliteBoardStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description: "Delete a saved/pinned board by name (\"forget my portfolio board\").",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "The saved board's name to delete." }
                  },
                  "required": ["name"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? name = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("name", out var v) &&
                       v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(ToolResult.Error(toolUseId, "delete_board needs 'name'."));
        return Task.FromResult(_store.Delete(name!)
            ? ToolResult.Ok(toolUseId, $"Deleted the saved board '{SqliteBoardStore.Normalize(name)}'.")
            : ToolResult.Error(toolUseId, $"No saved board called '{name}'."));
    }
}
