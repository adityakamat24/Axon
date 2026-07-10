using System.Text.Json;
using System.Text.Json.Nodes;
using Axon.Core;
using Axon.Storage;

namespace Axon;

/// <summary>
/// The tool plane for workstream F2 — fully-local meeting notes. Registered in a STABLE order:
/// <list type="bullet">
///   <item><c>meeting_start</c> — MutatesState. Begins mic + system-audio capture and shows the live board.
///         Deliberately NOT board-admissible and NOT FastPath: start/stop stay on the deliberate voice/LLM path.</item>
///   <item><c>meeting_stop</c> — MutatesState. Ends capture; the controller persists the transcript and shows
///         the structured recap board.</item>
///   <item><c>meeting_live</c> — READ-ONLY (no MutatesState) — the live board's refresh source, returning the
///         current interleaved transcript + elapsed clock. Board-admissible; it only READS session state.</item>
///   <item><c>meeting_recall</c> (workstream W7) — READ-ONLY search over past saved meetings; also usable as
///         a board source (<see cref="MeetingBriefBoard"/> reads the store directly instead — see its own
///         doc comment for why — but this tool stays board-source-eligible for any future board).</item>
///   <item><c>meetings_purge</c> (workstream W7) — MutatesState. Permanently deletes ALL saved meetings —
///         the most sensitive store finally has a user-reachable delete path (mirrors clipboard_clear /
///         recall_purge: the user asking IS the authorization, no confirm dialog).</item>
/// </list>
/// <c>store</c> is optional so existing callers/tests keep compiling; when null, meeting_recall
/// and meetings_purge are simply not registered (identical to the pre-W7 tool set).
/// All $0/local/offline. Transcription is on-device (Parakeet); nothing leaves the PC.
/// </summary>
public static class MeetingNotesToolFactory
{
    public static IEnumerable<ITool> CreateAll(
        MeetingNotesController controller, Action<ViewPayload?> render, BoardHost? boardHost,
        MeetingStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(render);
        yield return new MeetingStartTool(controller, render, boardHost);
        yield return new MeetingStopTool(controller);
        yield return new MeetingLiveTool(controller);
        if (store is not null)
        {
            yield return new MeetingRecallTool(store);
            yield return new MeetingsPurgeTool(store);
        }
    }
}

/// <summary>Builds the BoardSpec v2 JSON for the live meeting board and the final recap board (ops theme).</summary>
internal static class MeetingBoard
{
    public const string LiveTitle = "Meeting Notes";

    /// <summary>The data object the live board binds to — shared by <see cref="MeetingLiveTool"/> and the seed.</summary>
    public static JsonObject LiveData(MeetingLiveSnapshot? snap)
    {
        bool running = snap is { Running: true };
        TimeSpan elapsed = snap?.Elapsed ?? TimeSpan.Zero;
        var items = new JsonArray();
        if (snap is not null)
        {
            // Keep the payload light: the most recent lines (the board also caps with `max`).
            foreach (var line in snap.Lines.TakeLast(60))
                items.Add(new JsonObject
                {
                    ["title"] = line.Rendered,
                    ["meta"] = MeetingRecapBuilder.FormatClock(line.At),
                });
        }
        return new JsonObject
        {
            ["running"] = running,
            ["status"] = running ? "● Recording" : "Stopped",
            ["elapsedText"] = MeetingRecapBuilder.FormatClock(elapsed),
            ["count"] = snap?.Lines.Count ?? 0,
            ["items"] = items,
        };
    }

    /// <summary>The live board: elapsed + recording status in the header strip, rolling transcript list below.</summary>
    public static string BuildLiveSpec(MeetingLiveSnapshot? snap)
    {
        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = LiveTitle,
            ["mode"] = "board",
            ["sources"] = new JsonObject
            {
                ["m"] = new JsonObject { ["tool"] = MeetingLiveTool.ToolName },
            },
            ["refresh"] = new JsonObject { ["source"] = "m", ["intervalSec"] = 30 },
            ["data"] = new JsonObject { ["m"] = LiveData(snap) },
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["t"] = "section",
                    ["title"] = "Session",
                    ["span"] = 12,
                    ["body"] = new JsonArray
                    {
                        new JsonObject { ["t"] = "stat", ["label"] = "Status", ["value"] = "$.m.status", ["span"] = 6, ["rows"] = 1 },
                        new JsonObject { ["t"] = "stat", ["label"] = "Elapsed", ["value"] = "$.m.elapsedText", ["span"] = 6, ["rows"] = 1 },
                    },
                },
                new JsonObject
                {
                    ["t"] = "section",
                    ["title"] = "Live transcript",
                    ["span"] = 12,
                    ["body"] = new JsonArray
                    {
                        new JsonObject { ["t"] = "list", ["items"] = "$.m.items", ["max"] = 60, ["span"] = 12 },
                    },
                },
            },
        };
        return spec.ToJsonString();
    }

    /// <summary>The recap board: duration/participants, action items, topics, and the full transcript. Static.</summary>
    public static string BuildRecapSpec(MeetingRecap recap, string title)
    {
        var actions = new JsonArray();
        foreach (string a in recap.ActionItems) actions.Add(new JsonObject { ["title"] = a });
        var topics = new JsonArray();
        foreach (string t in recap.Topics) topics.Add(new JsonObject { ["title"] = t });
        var transcript = new JsonArray();
        foreach (var line in recap.Lines.Take(300))
            transcript.Add(new JsonObject { ["title"] = line.Rendered, ["meta"] = MeetingRecapBuilder.FormatClock(line.At) });

        string participants = recap.Participants.Count > 0 ? string.Join(", ", recap.Participants) : "—";

        var data = new JsonObject
        {
            ["r"] = new JsonObject
            {
                ["durationText"] = MeetingRecapBuilder.FormatDuration(recap.Duration),
                ["participants"] = participants,
                ["lineCount"] = recap.LineCount,
                ["actionCount"] = recap.ActionItems.Count,
                ["actions"] = actions,
                ["topics"] = topics,
                ["transcript"] = transcript,
            },
        };

        var body = new JsonArray
        {
            new JsonObject
            {
                ["t"] = "section",
                ["title"] = "Summary",
                ["span"] = 12,
                ["body"] = new JsonArray
                {
                    new JsonObject { ["t"] = "stat", ["label"] = "Duration", ["value"] = "$.r.durationText", ["span"] = 4, ["rows"] = 1 },
                    new JsonObject { ["t"] = "stat", ["label"] = "Lines", ["value"] = "$.r.lineCount", ["span"] = 4, ["rows"] = 1 },
                    new JsonObject { ["t"] = "stat", ["label"] = "Action items", ["value"] = "$.r.actionCount", ["span"] = 4, ["rows"] = 1 },
                    new JsonObject { ["t"] = "kv", ["label"] = "Participants", ["value"] = "$.r.participants", ["span"] = 12 },
                },
            },
            new JsonObject
            {
                ["t"] = "section",
                ["title"] = "Action items",
                ["span"] = 12,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.r.actions", ["max"] = 100, ["span"] = 12 } },
            },
            new JsonObject
            {
                ["t"] = "section",
                ["title"] = "Topics",
                ["span"] = 12,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.r.topics", ["max"] = 100, ["span"] = 12 } },
            },
            new JsonObject
            {
                ["t"] = "section",
                ["title"] = "Transcript",
                ["span"] = 12,
                ["body"] = new JsonArray { new JsonObject { ["t"] = "list", ["items"] = "$.r.transcript", ["max"] = 300, ["span"] = 12 } },
            },
        };

        var spec = new JsonObject
        {
            ["v"] = 2,
            ["title"] = title,
            ["mode"] = "board",
            ["data"] = data,
            ["body"] = body,
        };
        return spec.ToJsonString();
    }
}

/// <summary>
/// <c>meeting_start</c> — begins a fully-local meeting-notes session (mic = "Me" + system audio = "Them") and
/// shows the live board. MutatesState (it starts a capture + will persist a recap); ReadOnlyPerception tier with
/// no fs/net/money — the user asking IS the authorization, so no confirm — same posture as clipboard_clear. NOT
/// board-admissible, NOT FastPath: start stays on the deliberate voice/LLM path. Honest errors when a session is
/// already running or the on-device model is missing.
/// </summary>
public sealed class MeetingStartTool : ITool
{
    public const string ToolName = "meeting_start";
    private readonly MeetingNotesController _controller;
    private readonly Action<ViewPayload?> _render;
    private readonly BoardHost? _boardHost;

    public MeetingStartTool(MeetingNotesController controller, Action<ViewPayload?> render, BoardHost? boardHost)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(render);
        _controller = controller;
        _render = render;
        _boardHost = boardHost;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Start taking MEETING NOTES: capture the microphone AND the PC's system audio (the other people " +
                "on the call), transcribe both ON-DEVICE (free, offline), and show a live notes board. Use for " +
                "\"take meeting notes\", \"start taking notes for this meeting\", \"transcribe this call\". No args. " +
                "Nothing leaves the PC. Runs until the user says stop (or 3 hours). After it starts, tell the user " +
                "out loud: \"Taking meeting notes — say stop meeting notes when done.\"",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        MeetingStartOutcome outcome = await _controller.StartAsync(ct).ConfigureAwait(false);
        switch (outcome)
        {
            case MeetingStartOutcome.AlreadyRunning:
                return ToolResult.Error(toolUseId, "A meeting is already being recorded. Say \"stop meeting notes\" to end it first.");
            case MeetingStartOutcome.ModelMissing:
                return ToolResult.Error(toolUseId,
                    "Meeting notes need the on-device speech model, which isn't installed yet. Install the local " +
                    "speech model (Settings) and try again — nothing is sent to the cloud.");
            case MeetingStartOutcome.CaptureFailed:
                return ToolResult.Error(toolUseId, "Couldn't open the microphone to record — check that a mic is connected and permitted, then try again.");
        }

        // Show the live board (source = meeting_live, refreshing).
        string specJson = MeetingBoard.BuildLiveSpec(_controller.Snapshot());
        await ShowViewTool.RenderSpecAsync(toolUseId, specJson, MeetingBoard.LiveTitle, pinTrimmed: null, _render, _boardHost, ct)
            .ConfigureAwait(false);

        return ToolResult.Ok(toolUseId,
            "Recording meeting notes now — microphone plus system audio, all transcribed on-device. The live " +
            "notes board is on screen. Tell the user out loud: \"Taking meeting notes — say stop meeting notes " +
            "when done.\"");
    }
}

/// <summary>
/// <c>meeting_stop</c> — ends the running meeting-notes session. The controller builds + persists the local recap
/// and shows the recap board. MutatesState; no confirm (the ask is the authorization). Honest error if nothing is
/// being recorded.
/// </summary>
public sealed class MeetingStopTool : ITool
{
    public const string ToolName = "meeting_stop";
    private readonly MeetingNotesController _controller;

    public MeetingStopTool(MeetingNotesController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Stop the in-progress MEETING NOTES session and produce a local recap (duration, participants, " +
                "topics, action items) plus the full saved transcript. Use for \"stop meeting notes\", \"stop " +
                "taking notes\", \"end the meeting notes\". No args.",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        MeetingRecap? recap = await _controller.StopAsync(ct).ConfigureAwait(false);
        if (recap is null)
            return ToolResult.Error(toolUseId, "There's no meeting being recorded right now.");

        if (recap.LineCount == 0)
            return ToolResult.Ok(toolUseId,
                "Stopped the meeting notes. No speech was captured, so there's nothing to summarize. " +
                "Let the user know nothing was heard.");

        string actions = recap.ActionItems.Count == 0
            ? "no action items detected"
            : $"{recap.ActionItems.Count} action item{(recap.ActionItems.Count == 1 ? "" : "s")}";

        return ToolResult.Ok(toolUseId,
            $"Stopped. Recap on screen and transcript saved locally. Length {MeetingRecapBuilder.FormatDuration(recap.Duration)}, " +
            $"{recap.LineCount} lines, {actions}. Read the user the top highlights and any action items aloud.");
    }
}

/// <summary>
/// <c>meeting_live</c> — the live board's refresh source. READ-ONLY (no MutatesState) so it is board-admissible;
/// it only reads the current session's interleaved transcript + elapsed clock (never mutates anything). Returns
/// the same <see cref="MeetingBoard.LiveData"/> shape the board binds to; a stopped/absent session yields an
/// empty "Stopped" snapshot so a lingering board renders cleanly.
///
/// <para><c>TouchesUntrustedContent = true</c> (workstream W7 fix): the live transcript is OTHER PEOPLE'S
/// speech (system audio, "Them" lines) captured verbatim — content the model did not generate and the user did
/// not type, exactly the class of content §12 requires to route through the untrusted-content reader rather
/// than re-entering the privileged context raw. Board rendering is unaffected: board sources always run
/// through <see cref="Axon.Reasoning.ReasoningOrchestrator.ExecuteBoardSourceAsync"/>'s RAW path regardless of
/// this flag (<see cref="BoardHost.IsToolReadOnly"/> gates on Tier/Scope.RequiresConfirmation/IsDangerous/
/// MutatesState only) — this only changes behavior when the MODEL calls meeting_live directly as a normal tool.</para>
/// </summary>
public sealed class MeetingLiveTool : ITool
{
    public const string ToolName = "meeting_live";
    private readonly MeetingNotesController _controller;

    public MeetingLiveTool(MeetingNotesController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Read the live state of the in-progress meeting-notes session (interleaved transcript so far + " +
                "elapsed time). Primarily the live meeting board's refresh source; $0, local, read-only.",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly(touchesUntrustedContent: true));
    }

    public ToolDescriptor Descriptor { get; }

    public Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        JsonObject data = MeetingBoard.LiveData(_controller.Snapshot());
        return Task.FromResult(ToolResult.Ok(toolUseId, data.ToJsonString()));
    }
}

/// <summary>
/// <c>meeting_recall</c> (workstream W7) — READ-ONLY search over PAST saved meetings (<see cref="MeetingStore"/>),
/// by title/transcript/recap text, or the most recent N with no query. Returns JSON
/// <c>{items:[{title,sub,meta,text}...], text:"…spoken summary…"}</c> — the same items/text convention
/// <see cref="RecallSearchTool"/> uses, via the shared <see cref="MeetingRecallView"/> formatter (also used by
/// <see cref="MeetingBriefBoard"/>'s "PAST MEETINGS" section, so both surfaces read identically). Board-admissible
/// (no confirm, no MutatesState) for any future board that wants a live "past meetings" panel.
/// </summary>
public sealed class MeetingRecallTool : ITool
{
    public const string ToolName = "meeting_recall";
    private readonly MeetingStore _store;

    public MeetingRecallTool(MeetingStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Search PAST meeting notes (previously recorded meeting-notes sessions) by title or content, or " +
                "list the most recent ones — title, when, duration, and recap highlights. Use for \"what did we " +
                "discuss last time with...\", \"find my notes from the meeting about X\", \"when was my last " +
                "meeting about Y\", \"pull up past meetings on Z\". Args: 'query' (optional search words), " +
                "'limit' (optional, default 8). $0, local, read-only, board-admissible.",
            InputSchema: JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Words to match in the meeting title/transcript/recap." },
                    "limit": { "type": "number", "description": "Max meetings to return (default 8)." }
                  }
                }
                """).RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly());
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        string? query = ReadString(input, "query");
        int limit = ReadInt(input, "limit") ?? 8;
        IReadOnlyList<MeetingRecord> records = await _store.SearchAsync(query, limit <= 0 ? 8 : limit, ct).ConfigureAwait(false);

        var root = new JsonObject
        {
            ["items"] = MeetingRecallView.Items(records),
            ["text"] = BuildSpokenSummary(records, query),
        };
        return ToolResult.Ok(toolUseId, root.ToJsonString());
    }

    private static string BuildSpokenSummary(IReadOnlyList<MeetingRecord> records, string? query)
    {
        if (records.Count == 0)
            return string.IsNullOrWhiteSpace(query)
                ? "You have no saved meeting notes yet."
                : $"No saved meetings match \"{query.Trim()}\".";
        var top = records.Take(3).Select(m => m.Title);
        return $"{records.Count} meeting{(records.Count == 1 ? "" : "s")}: {string.Join("; ", top)}";
    }

    private static string? ReadString(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? ReadInt(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;
}

/// <summary>
/// <c>meetings_purge</c> (workstream W7) — permanently deletes EVERY saved meeting (transcripts + recaps) on
/// this PC. The most sensitive local store (other people's captured speech) previously had NO user-reachable
/// delete path — <see cref="MeetingStore.PurgeAllAsync"/> existed but nothing called it. Mirrors
/// <c>clipboard_clear</c> / <c>recall_purge</c> exactly: the user asking IS the authorization (no confirm
/// dialog), local data only, so <c>MutatesState=true</c> at <see cref="ToolTier.ReadOnlyPerception"/> with no
/// fs/net/money scope.
/// </summary>
public sealed class MeetingsPurgeTool : ITool
{
    public const string ToolName = "meetings_purge";
    private readonly MeetingStore _store;

    public MeetingsPurgeTool(MeetingStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;

        Descriptor = new ToolDescriptor(
            Name: ToolName,
            Description:
                "Permanently delete ALL saved meeting notes (transcripts + recaps) on this PC. Use for \"delete " +
                "my meeting notes\", \"forget all my meeting recordings\", \"wipe meeting history\". No args. " +
                "Cannot be undone.",
            InputSchema: JsonDocument.Parse("""{ "type": "object", "properties": {} }""").RootElement.Clone(),
            Tier: ToolTier.ReadOnlyPerception,
            Scope: CapabilityScope.ReadOnly() with { MutatesState = true });
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> ExecuteAsync(string toolUseId, JsonElement input, CancellationToken ct = default)
    {
        int removed = await _store.PurgeAllAsync(ct).ConfigureAwait(false);
        return ToolResult.Ok(toolUseId, removed == 0
            ? "You have no saved meeting notes to delete."
            : $"Deleted all saved meeting notes ({removed} {(removed == 1 ? "meeting" : "meetings")}).");
    }
}
