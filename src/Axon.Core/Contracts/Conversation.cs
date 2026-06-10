using System.Text.Json;

namespace Axon.Core;

/// <summary>
/// The two isolation channels (AXON_PRD.md §12 layer 5 — CaMeL-lite). The privileged
/// channel holds the tools and never ingests raw untrusted content; the untrusted channel
/// holds web/email/file bodies that a tool-less reader distills into structured fields.
/// </summary>
public enum Channel { Privileged, Untrusted }

// A turn is a sequence of typed content blocks (richer than the scaffold's string-only
// history) so the tool-use loop can faithfully echo the full assistant content array back.
public abstract record TurnBlock;
public sealed record TurnText(string Text) : TurnBlock;
public sealed record TurnToolUse(string Id, string Name, JsonElement Input) : TurnBlock;
public sealed record TurnToolResult(string ToolUseId, string Content, bool IsError) : TurnBlock;
public sealed record TurnThinking(string Text, string? Signature) : TurnBlock; // Signature preserved for replay

/// <summary>
/// A base64 image content block carried in a user turn for vision (AXON_PRD.md §8 tier 5 — vision).
/// The model SEES the screen through these: a vision tool (e.g. <c>look_at_screen</c>) returns its
/// text <c>tool_result</c> and ALSO attaches the captured frame as a <see cref="TurnImage"/> into the
/// same follow-up user turn, so the image rides alongside the tool_result the model is answering.
/// </summary>
/// <param name="MediaType">The image media type, e.g. <c>image/jpeg</c> (the wire <c>source.media_type</c>).</param>
/// <param name="Base64Data">The base64-encoded image bytes (the wire <c>source.data</c>).</param>
public sealed record TurnImage(string MediaType, string Base64Data) : TurnBlock;

public sealed record Turn(string Role, IReadOnlyList<TurnBlock> Blocks)  // Role: "user" | "assistant"
{
    public static Turn User(params TurnBlock[] blocks) => new("user", blocks);
    public static Turn Assistant(params TurnBlock[] blocks) => new("assistant", blocks);
}

/// <summary>
/// Dual-context conversation memory. INVARIANT (test-enforced): a raw untrusted body
/// must never appear in <see cref="Privileged"/>.
/// </summary>
public interface IConversationStore
{
    IReadOnlyList<Turn> Privileged { get; }
    IReadOnlyList<Turn> Untrusted { get; }
    void AppendPrivileged(Turn turn);
    void AppendUntrusted(Turn turn);

    /// <summary>
    /// Clears both the in-memory working set and (when persistence is enabled) the persisted rows
    /// for the current and all prior sessions. Called by the privacy/forget surface so a user can
    /// wipe the live conversation with no trace left on disk.
    /// </summary>
    void ClearConversation();
}

/// <summary>
/// The tool-LESS reader (a Haiku call with no tools) that consumes raw untrusted content
/// and returns ONLY the requested structured fields/summary by value — so instructions
/// hidden in the content can never reach a privileged tool.
/// </summary>
public interface IUntrustedReader
{
    Task<string> ExtractStructuredAsync(string rawBody, string whatToExtract, CancellationToken ct = default);
}
