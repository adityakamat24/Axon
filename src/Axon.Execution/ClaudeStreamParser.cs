using System.Text.Json;

namespace Axon.Execution;

/// <summary>
/// PURE, line-at-a-time parser for Claude Code's <c>--output-format stream-json</c> stream (one JSON event per
/// line). It tracks just what a delegated build needs: the session id, a human "what it's doing now" status for
/// the island card, a rough count of file edits, and — from the terminal <c>{"type":"result",…}</c> event — the
/// success flag, the real <c>total_cost_usd</c>, and the agent's final message. Tolerant of partial/non-JSON
/// lines (ignored), so a chunked stdout never throws. Unit-tested against the real event shapes the spike showed.
/// </summary>
public sealed class ClaudeStreamParser
{
    public string? SessionId { get; private set; }
    public string LastStatus { get; private set; } = "starting…";
    public int FilesTouched { get; private set; }
    public bool Completed { get; private set; }
    public bool Success { get; private set; }
    public decimal CostUsd { get; private set; }
    public string ResultText { get; private set; } = "";

    private static readonly HashSet<string> EditTools = new(StringComparer.OrdinalIgnoreCase)
    { "Write", "Edit", "MultiEdit", "NotebookEdit", "create_file", "write_file" };

    /// <summary>Feeds one stdout line. Non-JSON / partial lines are ignored. Returns true if this line changed the visible status.</summary>
    public bool Feed(string? line)
    {
        line = line?.Trim() ?? "";
        if (line.Length == 0 || line[0] != '{')
            return false;

        JsonElement root;
        try { using var doc = JsonDocument.Parse(line); root = doc.RootElement.Clone(); }
        catch (JsonException) { return false; } // a partial/garbled line — wait for the next whole one

        string type = Str(root, "type");
        switch (type)
        {
            case "system":
                SessionId ??= Str(root, "session_id") is { Length: > 0 } s ? s : null;
                return SetStatus("working…");

            case "assistant":
            case "user":
                return UpdateProgress(root);

            case "result":
                Completed = true;
                Success = string.Equals(Str(root, "subtype"), "success", StringComparison.Ordinal) && !Bool(root, "is_error");
                CostUsd = Dec(root, "total_cost_usd");
                ResultText = Str(root, "result");
                return SetStatus(Success ? "done" : "failed");
        }
        return false;
    }

    /// <summary>Pulls a tool name (e.g. "Write", "Bash") or a short text snippet from an assistant/user message for the status line, and counts file edits.</summary>
    private bool UpdateProgress(JsonElement root)
    {
        if (!root.TryGetProperty("message", out JsonElement msg) ||
            !msg.TryGetProperty("content", out JsonElement content) ||
            content.ValueKind != JsonValueKind.Array)
            return false;

        bool changed = false;
        foreach (JsonElement block in content.EnumerateArray())
        {
            string btype = Str(block, "type");
            if (btype == "tool_use")
            {
                string name = Str(block, "name");
                if (EditTools.Contains(name)) FilesTouched++;
                if (name.Length > 0) changed |= SetStatus(FriendlyTool(name));
            }
            else if (btype == "text")
            {
                string t = Str(block, "text").Trim();
                if (t.Length > 0) changed |= SetStatus(Snippet(t));
            }
        }
        return changed;
    }

    private bool SetStatus(string s)
    {
        if (string.Equals(s, LastStatus, StringComparison.Ordinal)) return false;
        LastStatus = s;
        return true;
    }

    private static string FriendlyTool(string name) => name.ToLowerInvariant() switch
    {
        "write" or "create_file" or "write_file" => "writing files…",
        "edit" or "multiedit"                    => "editing files…",
        "read" or "read_file"                    => "reading files…",
        "bash"                                   => "running commands…",
        "glob" or "grep" or "ls"                 => "exploring…",
        "todowrite"                              => "planning…",
        "webfetch" or "websearch"                => "researching…",
        _                                        => "working…",
    };

    private static string Snippet(string t)
    {
        t = t.ReplaceLineEndings(" ").Trim();
        return t.Length <= 48 ? t : t[..48].TrimEnd() + "…";
    }

    // ── tolerant JSON accessors ──
    private static string Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static bool Bool(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;

    private static decimal Dec(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? d : 0m;
}
