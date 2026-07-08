using System.Text.Json;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Actions;

/// <summary>One saved text snippet.</summary>
public sealed record SnippetRecord(string Name, string Text, DateTime CreatedUtc);

/// <summary>
/// SQLite-backed store for the <c>snippets</c> table (AxonDatabase's C2c migration block). <c>name</c> is
/// the primary key with NOCASE collation, so save/lookup is case-insensitive and a re-save overwrites the
/// existing row rather than duplicating it.
/// </summary>
public sealed class SnippetStore
{
    private readonly AxonDatabase _database;

    public SnippetStore(AxonDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    /// <summary>Upserts a snippet by (case-insensitive) name.</summary>
    public void Save(string name, string text)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Snippet name must be non-empty.", nameof(name));

        _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO snippets (name, text, created_utc)
                VALUES ($name, $text, $created)
                ON CONFLICT(name) DO UPDATE SET text = excluded.text;
                """;
            cmd.Parameters.AddWithValue("$name", name.Trim());
            cmd.Parameters.AddWithValue("$text", text ?? string.Empty);
            cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    /// <summary>Case-insensitive lookup by name.</summary>
    public bool TryGet(string name, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        string? found = _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT text FROM snippets WHERE name = $name COLLATE NOCASE LIMIT 1;";
            cmd.Parameters.AddWithValue("$name", name.Trim());
            return cmd.ExecuteScalar() as string;
        });

        if (found is null) return false;
        text = found;
        return true;
    }

    /// <summary>All saved snippets, most-recently-created first.</summary>
    public IReadOnlyList<SnippetRecord> List()
    {
        return _database.WithConnection(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, text, created_utc FROM snippets ORDER BY created_utc DESC;";
            using var reader = cmd.ExecuteReader();
            var list = new List<SnippetRecord>();
            while (reader.Read())
            {
                DateTime created = DateTime.TryParse(reader.GetString(2),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dt) ? dt : default;
                list.Add(new SnippetRecord(reader.GetString(0), reader.GetString(1), created));
            }
            return (IReadOnlyList<SnippetRecord>)list;
        });
    }
}

/// <summary>"snippet_save" — saves/overwrites a named text snippet. Read-only-tiered but persists state
/// (mirrors <c>set_user_profile</c>): the user's direct ask IS the authorization, so no confirm; MutatesState
/// bars it from unattended board-source use (<c>BoardHost.IsToolReadOnly</c>).</summary>
public sealed class SnippetSaveTool : ITool
{
    public const string ToolName = "snippet_save";
    private readonly SnippetStore _store;

    public SnippetSaveTool(SnippetStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Save a reusable text snippet under a short name (e.g. 'email sig', 'standup update') so it can " +
                "be inserted later by name. Saving again under the same name overwrites it. $0, no confirmation.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Short handle for the snippet, e.g. 'email sig'." },
                    "text": { "type": "string", "description": "The snippet's full text." }
                  },
                  "required": ["name", "text"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? name = SysJson.Str(input, "name");
        string? text = SysJson.Str(input, "text");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(text))
            return Task.FromResult(ToolResult.Error(toolUseId, "snippet_save needs 'name' and 'text'."));

        try
        {
            _store.Save(name!, text!);
            return Task.FromResult(ToolResult.Ok(toolUseId, $"Saved the snippet '{name}'."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"snippet_save failed: {ex.Message}"));
        }
    }
}

/// <summary>"snippet_list" — lists saved snippet names (read-only, no confirm).</summary>
public sealed class SnippetListTool : ITool
{
    public const string ToolName = "snippet_list";
    private readonly SnippetStore _store;

    public SnippetListTool(SnippetStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description: "List the names of all saved text snippets (see snippet_save / snippet_insert). $0, read-only.",
            InputSchema: JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        try
        {
            var names = _store.List().Select(s => s.Name).ToArray();
            return Task.FromResult(ToolResult.Ok(toolUseId, JsonSerializer.Serialize(new { snippets = names })));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"snippet_list failed: {ex.Message}"));
        }
    }
}

/// <summary>
/// "snippet_insert" — types a saved snippet's text at the current keyboard focus. Reuses the EXACT SAME
/// <see cref="IInputInjector.TypeText"/> path <c>type_text</c> (<c>VisionActionTools.cs</c>) uses, and — by
/// design — the SAME confirmation posture: irreversible keyboard input always statically confirms (the
/// dialog shows the resolved text before anything is typed). This is a deliberate choice, not an
/// oversight: creating a second, unguarded typing surface for snippets would defeat the §12 confirm gate
/// that <c>type_text</c> exists to enforce, so a voice-triggered "insert my &lt;name&gt;" ALWAYS confirms —
/// it cannot be Tier-0 fast-pathed (see the FastPath coverage notes in <c>IntentCatalog.cs</c>/notes to the
/// integrator).
/// </summary>
public sealed class SnippetInsertTool : ITool
{
    public const string ToolName = "snippet_insert";
    private readonly SnippetStore _store;
    private readonly IInputInjector _injector;

    public SnippetInsertTool(SnippetStore store, IInputInjector injector)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Type a previously saved snippet (see snippet_save) at the current keyboard focus — e.g. " +
                "\"insert my email sig\". Focus the target field first. The resolved text is shown to the user " +
                "to confirm before anything is typed (same as type_text).",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "The snippet's saved name, e.g. 'email sig'." }
                  },
                  "required": ["name"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.Vision, // mirrors type_text's tier/scope exactly — same typing surface, same gate
            Scope: ActionToolJson.BareScope(requiresConfirmation: true));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? name = SysJson.Str(input, "name");
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(ToolResult.Error(toolUseId, "snippet_insert needs 'name'."));

        if (!_store.TryGet(name!, out string text))
            return Task.FromResult(ToolResult.Error(toolUseId, $"No snippet named '{name}'."));

        try
        {
            _injector.TypeText(text);
            return Task.FromResult(ToolResult.Ok(toolUseId,
                ActionToolJson.Json(new { action = "snippet_insert", name, length = text.Length })));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error(toolUseId, $"snippet_insert failed: {ex.Message}"));
        }
    }
}
