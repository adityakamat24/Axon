using System.Text.Json;
using Axon.Core;

namespace Axon.Memory;

/// <summary>
/// The <c>remember_fact</c> tool: stores a USER-authored fact in persistent memory so Axon recalls it in later
/// sessions (AXON_PRD.md §14). The user asking to remember something IS the authorization, so it needs no
/// confirmation — but <see cref="MemoryManager.RememberAsync"/> audits the write. It touches only the app's own
/// memory DB (no filesystem/network/money), so its scope is empty ⇒ <see cref="CapabilityScope.IsDangerous"/>
/// is false ⇒ it registers without the dangerous-tools readiness gate. Returns clean text (not untrusted).
/// </summary>
public sealed class RememberFactTool : ITool
{
    public const string ToolName = "remember_fact";

    private readonly MemoryManager _manager;

    public RememberFactTool(MemoryManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Save a durable fact or preference about THE USER so you remember it in future sessions — e.g. " +
                "\"remember I like lo-fi music for focus\", \"my projects live in D:\\dev\", \"call me Sam\". Use " +
                "this when the user tells you to remember something, or states a stable preference/detail worth " +
                "keeping. Set pinned=true for identity-level facts you should always have on hand (their name/how " +
                "to address them, a core preference); leave it false for ordinary notes. Keep each fact short and " +
                "self-contained. Do NOT store secrets/passwords or one-off task details.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "content": {
                      "type": "string",
                      "description": "The fact/preference to remember, phrased as a short standalone statement."
                    },
                    "pinned": {
                      "type": "boolean",
                      "description": "True for an always-on identity-level fact (name, core preference); false (default) for an ordinary note."
                    }
                  },
                  "required": ["content"]
                }
                """).RootElement.Clone(),
            Tier: ToolTier.KnownSkill,
            // No filesystem/network/money, no confirmation (the user's request is the authorization; the write is
            // audited in the manager). Empty scope ⇒ not dangerous ⇒ no readiness gate.
            Scope: new CapabilityScope(
                RequiresConfirmation: false,
                SpendsMoney: false,
                FsRead: Array.Empty<string>(),
                FsWrite: Array.Empty<string>(),
                NetHosts: Array.Empty<string>(),
                TouchesUntrustedContent: false));
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor { get; }

    /// <inheritdoc />
    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? content = ReadString(input, "content");
        if (string.IsNullOrWhiteSpace(content))
            return ToolResult.Error(toolUseId, "remember_fact requires 'content' — the fact to remember.");

        bool pinned = ReadBool(input, "pinned");

        try
        {
            string outcome = await _manager.RememberAsync(content, pinned, ct).ConfigureAwait(false);
            return ToolResult.Ok(toolUseId, outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Error(toolUseId, $"remember_fact failed: {ex.Message}");
        }
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool ReadBool(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.True;
}
