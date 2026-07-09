using System.Text.Json;
using System.Text.RegularExpressions;

namespace Axon.FastPath;

// ── Intent catalog ────────────────────────────────────────────────────────────

/// <summary>
/// A single Tier-0 intent entry: a compiled regex, tool binding, arg builder and
/// precondition check. The precondition receives the <see cref="FastPathContext"/> and
/// returns false to fall through to the LLM (instead of erroring).
/// </summary>
internal sealed class IntentEntry
{
    public required string IntentName { get; init; }

    /// <summary>
    /// Tool name to call, or null for locally-answerable intents (time/date).
    /// ONLY tools from the explicit allowlist below are permitted (never destructive ops).
    /// </summary>
    public string? ToolName { get; init; }

    public required Regex Pattern { get; init; }

    /// <summary>Builds the JSON args object from the match + context.</summary>
    public required Func<Match, IClock, FastPathContext, JsonElement?> BuildArgs { get; init; }

    /// <summary>
    /// Precondition: false ⇒ this intent cannot be satisfied right now (fall through to LLM).
    /// </summary>
    public Func<FastPathContext, bool>? Precondition { get; init; }

    public required ReplyStrategy ReplyStrategy { get; init; }

    /// <summary>
    /// For <see cref="ReplyStrategy.Template"/> intents: the spoken reply.
    /// May reference match groups or clock values via Func.
    /// </summary>
    public Func<Match, IClock, string>? TemplateReplyFactory { get; init; }
}

/// <summary>
/// ── ALLOWLIST (explicit) ─────────────────────────────────────────────────────
/// Fast-path ONLY routes to the tools on this list. Anything not listed here falls
/// through to the LLM. This is the primary safety invariant: no destructive, gated,
/// or high-risk operation can ever be fast-pathed.
///
/// Excluded intentionally (non-exhaustive): delete_file, close_app, close_window,
/// empty_recycle_bin, write_file, move_file, copy_file, rename_file, power_state(sleep),
/// any PowerShell/script tool, any tool that spends money, any MCP tool.
/// </summary>
internal static class FastPathAllowlist
{
    private static readonly HashSet<string> _allowed = new(StringComparer.Ordinal)
    {
        // Spotify (reversible, Spotify-only scope)
        "spotify_play",
        "spotify_pause",
        "spotify_resume",
        "spotify_next",
        "spotify_previous",
        "spotify_set_volume",
        // System volume / media (reversible, no FS)
        "set_system_volume",
        "media_key",
        // Screen / lock (reversible or user-requested)
        "take_screenshot",
        "power_state",   // ONLY with action=lock (lock is benign; sleep is excluded by arg guard)
        // App launch (reversible)
        "launch_app",
        // Reminders/timers (benign write, well-gated)
        "set_reminder",
        // Tasks/lists/quick notes (workstream C2a — local, reversible, $0)
        "task_add",
        "task_check",
        "note_add",
        // Read-only UI boards ($0, no side effects beyond rendering)
        "show_briefing",
        "show_capabilities",
        "show_tasks",
        // C2d: file search + portfolio boards ($0, no side effects beyond rendering)
        "show_files",
        "show_portfolio",
        // C2b: clipboard history board ($0, local)
        "show_clipboard",
        // F1: recall timeline board ($0, local, read-only)
        "show_recall",
        // Window snap (C2c): instantly reversible, no confirm, no data mutation — safe to fast-path.
        "snap_window",
        // Send-to-phone (F4): benign, no confirm — rides the already-open, already-authenticated phone
        // session; the honest "not connected" reply is a normal (non-error) tool result.
        "send_to_phone",
        // Locally-answered intents (no tool call at all)
        // null ToolName entries are always allowed
    };

    public static bool IsAllowed(string? toolName) =>
        toolName == null || _allowed.Contains(toolName);
}

/// <summary>
/// Tier-0 intent catalog. Built once at startup. Contains all regex-based intent
/// patterns with their tool bindings and arg builders.
/// </summary>
internal sealed class IntentCatalog
{
    private static readonly JsonElement EmptyObject =
        JsonDocument.Parse("{}").RootElement.Clone();

    public IReadOnlyList<IntentEntry> Entries { get; }

    public IntentCatalog()
    {
        Entries = BuildEntries();
    }

    // ── Regex helpers ─────────────────────────────────────────────────────────

    private static Regex R(string pattern) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static JsonElement Obj(object payload)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(payload,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    // ── Catalog ───────────────────────────────────────────────────────────────

    private List<IntentEntry> BuildEntries() => new()
    {
        // ── Spotify play ─────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "spotify_play",
            ToolName    = "spotify_play",
            // "play X", "play some X", "play X on spotify", "play artist X", "put on X", "start playing X"
            Pattern     = R(@"^(?:play(?:ing)?(?:\s+some)?(?:\s+music)?|put\s+on|start\s+playing)\s+(?:some\s+)?(?<query>.+?)(?:\s+on\s+spotify)?$"),
            BuildArgs   = (m, _, _) =>
            {
                string query = m.Groups["query"].Value.Trim();
                if (string.IsNullOrWhiteSpace(query)) return null;
                return Obj(new { query, kind = "track" });
            },
            Precondition    = ctx => ctx.SpotifyConfigured,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (m, _) =>
                $"Playing {m.Groups["query"].Value.Trim()} on Spotify.",
        },

        // ── Spotify play artist ───────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "spotify_play_artist",
            ToolName    = "spotify_play",
            Pattern     = R(@"^(?:play|put\s+on)\s+(?:some\s+)?(?<query>.+?)\s+(?:music|songs?|tracks?)(?:\s+on\s+spotify)?$"),
            BuildArgs   = (m, _, _) =>
            {
                string query = m.Groups["query"].Value.Trim();
                if (string.IsNullOrWhiteSpace(query)) return null;
                return Obj(new { query, kind = "artist" });
            },
            Precondition    = ctx => ctx.SpotifyConfigured,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (m, _) =>
                $"Playing {m.Groups["query"].Value.Trim()} on Spotify.",
        },

        // ── Spotify pause ─────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "spotify_pause",
            ToolName    = "spotify_pause",
            Pattern     = R(@"^(?:pause(?:\s+spotify)?|stop\s+(?:the\s+)?(?:music|spotify|song|track|playback))$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            Precondition    = ctx => ctx.SpotifyConfigured,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Paused.",
        },

        // ── Spotify resume ────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "spotify_resume",
            ToolName    = "spotify_resume",
            Pattern     = R(@"^(?:resume|unpause|keep\s+playing|continue(?:\s+(?:the\s+)?(?:music|playback))?)$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            Precondition    = ctx => ctx.SpotifyConfigured,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Resumed.",
        },

        // ── Spotify next ──────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "spotify_next",
            ToolName    = "spotify_next",
            Pattern     = R(@"^(?:next(?:\s+(?:song|track|one))?|skip(?:\s+(?:this|song|track))?)$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            Precondition    = ctx => ctx.SpotifyConfigured,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Skipped.",
        },

        // ── Spotify previous ──────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "spotify_previous",
            ToolName    = "spotify_previous",
            Pattern     = R(@"^(?:previous(?:\s+(?:song|track|one))?|go\s+back(?:\s+(?:a\s+(?:song|track)))?|back(?:\s+(?:a\s+(?:song|track)))?)$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            Precondition    = ctx => ctx.SpotifyConfigured,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Going back.",
        },

        // ── Spotify set volume ────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "spotify_set_volume",
            ToolName    = "spotify_set_volume",
            // "set spotify volume to 50", "spotify volume 30 percent", etc.
            Pattern     = R(@"^(?:set\s+)?spotify\s+(?:volume|vol)\s+(?:to\s+)?(?<pct>\d{1,3})(?:\s*%|\s+percent)?$"),
            BuildArgs   = (m, _, _) =>
            {
                if (!int.TryParse(m.Groups["pct"].Value, out int pct) || pct < 0 || pct > 100)
                    return null;
                return Obj(new { percent = pct });
            },
            Precondition    = ctx => ctx.SpotifyConfigured,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (m, _) => $"Spotify volume set to {m.Groups["pct"].Value} percent.",
        },

        // ── System volume — absolute ──────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "system_volume_set",
            ToolName    = "set_system_volume",
            // "set volume to 50", "volume to 30 percent", "set the volume 40"
            Pattern     = R(@"^(?:set\s+(?:the\s+)?)?(?:system\s+)?(?:volume|vol)\s+(?:to\s+)?(?<pct>\d{1,3})(?:\s*%|\s+percent)?$"),
            BuildArgs   = (m, _, _) =>
            {
                if (!int.TryParse(m.Groups["pct"].Value, out int pct) || pct < 0 || pct > 100)
                    return null;
                return Obj(new { level = pct });
            },
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (m, _) => $"Volume set to {m.Groups["pct"].Value} percent.",
        },

        // ── System volume — up ────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "system_volume_up",
            ToolName    = "set_system_volume",
            // "volume up", "turn it up", "louder", "increase volume by 10"
            Pattern     = R(@"^(?:(?:volume|vol)\s+up|turn\s+(?:it|the\s+volume)\s+up|louder|increase\s+(?:the\s+)?(?:volume|vol)(?:\s+by\s+(?<delta>\d{1,3})(?:\s+percent)?)?)$"),
            BuildArgs   = (m, _, _) =>
            {
                int delta = 10; // default step
                if (m.Groups["delta"].Success && int.TryParse(m.Groups["delta"].Value, out int d))
                    delta = Math.Min(d, 100);
                return Obj(new { delta });
            },
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Volume up.",
        },

        // ── System volume — down ──────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "system_volume_down",
            ToolName    = "set_system_volume",
            Pattern     = R(@"^(?:(?:volume|vol)\s+down|turn\s+(?:it|the\s+volume)\s+down|quieter|lower\s+(?:the\s+)?(?:volume|vol)(?:\s+by\s+(?<delta>\d{1,3})(?:\s+percent)?)?)$"),
            BuildArgs   = (m, _, _) =>
            {
                int delta = -10;
                if (m.Groups["delta"].Success && int.TryParse(m.Groups["delta"].Value, out int d))
                    delta = -Math.Min(d, 100);
                return Obj(new { delta });
            },
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Volume down.",
        },

        // ── System volume — mute ──────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "system_mute",
            ToolName    = "set_system_volume",
            Pattern     = R(@"^(?:mute|silence|mute\s+(?:the\s+)?(?:volume|sound|audio))$"),
            BuildArgs   = (_, _, _) => Obj(new { mute = true }),
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Muted.",
        },

        // ── System volume — unmute ────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "system_unmute",
            ToolName    = "set_system_volume",
            Pattern     = R(@"^(?:unmute|unmute\s+(?:the\s+)?(?:volume|sound|audio))$"),
            BuildArgs   = (_, _, _) => Obj(new { mute = false }),
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Unmuted.",
        },

        // ── Media key — play/pause ─────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "media_playpause",
            ToolName    = "media_key",
            // Generic pause/play when Spotify not configured (or not known)
            Pattern     = R(@"^(?:play(?:\/pause)?|pause(?:\/play)?|toggle\s+(?:play(?:back)?|pause))$"),
            BuildArgs   = (_, _, _) => Obj(new { action = "playpause" }),
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Done.",
        },

        // ── Media key — next ──────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "media_next",
            ToolName    = "media_key",
            Pattern     = R(@"^(?:media\s+next|next\s+media|next\s+(?:song|track))$"),
            BuildArgs   = (_, _, _) => Obj(new { action = "next" }),
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Next track.",
        },

        // ── Media key — previous ──────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "media_previous",
            ToolName    = "media_key",
            Pattern     = R(@"^(?:media\s+previous|previous\s+media|previous\s+(?:song|track))$"),
            BuildArgs   = (_, _, _) => Obj(new { action = "previous" }),
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Previous track.",
        },

        // ── Media key — stop ──────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "media_stop",
            ToolName    = "media_key",
            Pattern     = R(@"^stop(?:\s+(?:the\s+)?(?:music|audio|media|playback))?$"),
            BuildArgs   = (_, _, _) => Obj(new { action = "stop" }),
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Stopped.",
        },

        // ── Launch app ────────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "launch_app",
            ToolName    = "launch_app",
            // "open Notepad", "launch Spotify", "start Chrome", "open the calculator"
            Pattern     = R(@"^(?:open|launch|start|run)\s+(?:the\s+)?(?<app>[a-z0-9][a-z0-9 \-_\.]{0,60})$"),
            BuildArgs   = (m, _, _) =>
            {
                string app = m.Groups["app"].Value.Trim();
                if (string.IsNullOrWhiteSpace(app)) return null;
                // REJECT COMPOUND COMMANDS: "open Spotify and play X" / "open Notion then take a note" capture
                // the WHOLE tail as the app name, so launch_app tries to start a process literally named "spotify
                // and play x" (a 2s doomed launch — live bug 17:44:22). A real app name is short; a connective
                // ("and"/"then"/"to" as a word) or >4 words means a multi-step request → fall through to the LLM.
                if (IsCompoundAppName(app)) return null;
                return Obj(new { app });
            },
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (m, _) => $"Opening {m.Groups["app"].Value.Trim()}.",
        },

        // ── Take screenshot ───────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "take_screenshot",
            ToolName    = "take_screenshot",
            Pattern     = R(@"^(?:take\s+a?\s*screenshot|grab\s+(?:the\s+)?screen|screenshot(?:\s+(?:this|screen))?)$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Screenshot taken.",
        },

        // ── Lock PC ───────────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "lock_pc",
            ToolName    = "power_state",
            Pattern     = R(@"^(?:lock\s+(?:the\s+)?(?:pc|computer|workstation|screen)|lock\s+(?:my\s+)?(?:pc|computer|screen))$"),
            BuildArgs   = (_, _, _) => Obj(new { action = "lock" }),
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Locked.",
        },

        // ── What time is it ───────────────────────────────────────────────────
        // NOTE: patterns operate on NORMALISED text (apostrophe → space, lowercase):
        // "what's" → "what s", "what is" → "what is"
        new IntentEntry
        {
            IntentName = "query_time",
            ToolName    = null, // answered locally
            Pattern     = R(@"^(?:what\s+(?:s|is)\s+(?:the\s+)?(?:current\s+)?time(?:\s+(?:right\s+)?now)?|what\s+time\s+is\s+it(?:\s+(?:right\s+)?now)?)$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, clock) =>
            {
                var now = clock.Now;
                return $"It's {now:h:mm tt} on {now:dddd, MMMM d}.";
            },
        },

        // ── What's the date ───────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "query_date",
            ToolName    = null, // answered locally
            // "what's the date" → "what s the date"; "today's date" → "today s date"
            Pattern     = R(@"^(?:what\s+(?:s|is)\s+(?:the\s+)?(?:current\s+)?date(?:\s+(?:today|right\s+now))?|what\s+(?:is\s+)?today(?:\s+s\s+date)?|what\s+day\s+is\s+(?:it|today))$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, clock) =>
            {
                var now = clock.Now;
                return $"Today is {now:dddd, MMMM d, yyyy}.";
            },
        },

        // ── Set reminder ──────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "set_reminder",
            ToolName    = "set_reminder",
            // "remind me to X at/in Y", "set a reminder for X at/in Y"
            Pattern     = R(@"^(?:remind\s+me\s+to\s+(?<text>.+?)|set\s+(?:a\s+)?reminder\s+(?:for\s+)?(?<text2>.+?))\s+(?:at|in|after)\s+(?<when>.+)$"),
            BuildArgs   = (m, clock, _) =>
            {
                string text = (m.Groups["text"].Success
                    ? m.Groups["text"].Value
                    : m.Groups["text2"].Value).Trim();
                string whenRaw = m.Groups["when"].Value.Trim();

                if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(whenRaw))
                    return null;

                var slot = DateTimeSlotExtractor.TryExtract(whenRaw, clock);
                if (!slot.Found) return null;

                if (slot.InSeconds.HasValue)
                    return Obj(new { text, in_seconds = slot.InSeconds.Value });
                if (slot.AtExpression != null)
                    return Obj(new { text, at = slot.AtExpression });

                return null;
            },
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (m, _) =>
            {
                string text = (m.Groups["text"].Success
                    ? m.Groups["text"].Value
                    : m.Groups["text2"].Value).Trim();
                return $"Reminder set for {text}.";
            },
        },

        // ── Set timer ─────────────────────────────────────────────────────────
        new IntentEntry
        {
            IntentName = "set_timer",
            ToolName    = "set_reminder",
            // "set a timer for 5 minutes", "timer for 10 minutes", "5 minute timer"
            Pattern     = R(@"^(?:set\s+(?:a\s+)?timer\s+for\s+(?<when>.+)|timer\s+for\s+(?<when2>.+)|(?<when3>\d+)\s*(?:min(?:ute)?s?|sec(?:ond)?s?|hours?)\s+timer)$"),
            BuildArgs   = (m, clock, _) =>
            {
                string whenRaw = m.Groups["when"].Success  ? m.Groups["when"].Value
                              : m.Groups["when2"].Success ? m.Groups["when2"].Value
                              : m.Groups["when3"].Success ? m.Groups["when3"].Value + " " +
                                    ExtractTimerUnit(m.Groups[0].Value)
                              : string.Empty;

                whenRaw = whenRaw.Trim();
                if (string.IsNullOrWhiteSpace(whenRaw)) return null;

                var slot = DateTimeSlotExtractor.TryExtract(whenRaw, clock);
                if (!slot.Found || !slot.InSeconds.HasValue) return null;

                string text = "Timer";
                return Obj(new { text, in_seconds = slot.InSeconds.Value });
            },
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Timer set.",
        },

        // ── Show briefing ─────────────────────────────────────────────────────
        // Tuned against the owner's ONLY logged real session, where every one of these
        // phrasings (incl. "Show me my briefing.", the product's most common command)
        // missed Tier-1 and paid a full LLM turn. Anchored to the exact observed
        // phrasings (never a broad paraphrase net) so precision stays intact.
        // Deliberately NO city arg here — show_briefing falls back to the profile/
        // default city on its own when none is supplied.
        // Template (NOT UseToolResult): the board tools return an LLM-facing directive
        // ("Briefly summarize it aloud…") that must never be spoken verbatim.
        new IntentEntry
        {
            IntentName = "show_briefing",
            ToolName    = "show_briefing",
            Pattern     = R(@"^(?:show\s+me\s+my\s+briefing|show\s+my\s+briefing|brief\s+me|morning\s+briefing|daily\s+briefing|what\s+s\s+my\s+day\s+look\s+like)$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Here's your briefing.",
        },

        // ── Show capabilities ─────────────────────────────────────────────────
        // "what can you do" / "help" mirror the phrasings show_capabilities' own
        // description already names as its LLM-routing triggers; fast-pathing the
        // exact same set costs nothing extra in ambiguity.
        // Template (NOT UseToolResult): same reason as show_briefing above.
        new IntentEntry
        {
            IntentName = "show_capabilities",
            ToolName    = "show_capabilities",
            Pattern     = R(@"^(?:what\s+can\s+you\s+do(?:\s+for\s+me)?|help|what\s+do\s+you\s+know\s+how\s+to\s+do)$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Here's what I can do.",
        },

        // ── Tasks / lists / quick notes (workstream C2a) ──────────────────────
        // NEW ENTRIES AT THE END OF THE CATALOG (per the area convention: additive-only, deterministic order).
        // Anchored tightly (precision-first): "add insult to injury" has no trailing "... list", so it never
        // matches either add-to-list pattern below and falls through to the LLM, same for any phrasing that
        // merely mentions "list"/"note" in passing.

        // "add <text> to (my|the) (grocery|shopping) list" — placed BEFORE the generic named-list entry so
        // "shopping list" canonicalizes onto the seeded 'grocery' list rather than creating a separate
        // "shopping" list by that literal name.
        new IntentEntry
        {
            IntentName = "task_add_grocery",
            ToolName    = "task_add",
            Pattern     = R(@"^add\s+(?<text>.+?)\s+to\s+(?:my|the)\s+(?:grocery|shopping)\s+list$"),
            BuildArgs   = (m, _, _) =>
            {
                string text = m.Groups["text"].Value.Trim();
                if (string.IsNullOrWhiteSpace(text)) return null;
                return Obj(new { text, list = "grocery" });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Added to grocery.",
        },

        // "add <text> to (my|the) <list> list" — any other named list ("habits", "reading", …); excludes
        // grocery/shopping (handled above) via the negative lookahead so the two entries never race.
        new IntentEntry
        {
            IntentName = "task_add_named_list",
            ToolName    = "task_add",
            Pattern     = R(@"^add\s+(?<text>.+?)\s+to\s+(?:my|the)\s+(?<list>(?!grocery\b|shopping\b)[a-z][a-z0-9]*(?:\s[a-z][a-z0-9]*){0,2})\s+list$"),
            BuildArgs   = (m, _, _) =>
            {
                string text = m.Groups["text"].Value.Trim();
                string list = m.Groups["list"].Value.Trim();
                if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(list)) return null;
                return Obj(new { text, list });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (m, _) => $"Added to {m.Groups["list"].Value.Trim()}.",
        },

        // ── Check off an item ──────────────────────────────────────────────────
        // Defaults to the 'tasks' list (task_check's own default) — no list capture here, matching the
        // area's spec ("(check off|tick|mark off) <text> -> task_check").
        new IntentEntry
        {
            IntentName = "task_check",
            ToolName    = "task_check",
            Pattern     = R(@"^(?:check off|tick|mark off)\s+(?<text>.+)$"),
            BuildArgs   = (m, _, _) =>
            {
                string text = m.Groups["text"].Value.Trim();
                if (string.IsNullOrWhiteSpace(text)) return null;
                return Obj(new { text });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Checked off.",
        },

        // ── Show tasks/grocery board ────────────────────────────────────────────
        // Template (NOT UseToolResult): show_tasks' tool result is an LLM-facing directive ("Briefly
        // summarize it aloud…"), same reasoning as show_briefing/show_capabilities above.
        new IntentEntry
        {
            IntentName = "show_tasks",
            ToolName    = "show_tasks",
            Pattern     = R(@"^show\s+(?:my\s+)?(?<list>tasks|to do list|todo list|grocery list)$"),
            BuildArgs   = (m, _, _) =>
            {
                bool grocery = m.Groups["list"].Value.Contains("grocery", StringComparison.Ordinal);
                return Obj(new { list = grocery ? "grocery" : "tasks" });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (m, _) =>
            {
                bool grocery = m.Groups["list"].Value.Contains("grocery", StringComparison.Ordinal);
                return grocery ? "Here's your grocery list." : "Here's your task list.";
            },
        },

        // ── Quick note ─────────────────────────────────────────────────────────
        // PRECISION GUARD: "note this DOWN …" is excluded (negative lookahead) — "note this down somewhere
        // later" reads as vague meta-chat about noting something (likely referring to on-screen context),
        // not dictating the note's actual content, so it must fall through to the LLM rather than save the
        // literal words "down somewhere later" as the note.
        new IntentEntry
        {
            IntentName = "note_add_this",
            ToolName    = "note_add",
            Pattern     = R(@"^note\s+this\s+(?!down\b)(?<text>.+)$"),
            BuildArgs   = (m, _, _) =>
            {
                string text = m.Groups["text"].Value.Trim();
                if (string.IsNullOrWhiteSpace(text)) return null;
                return Obj(new { text });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Noted.",
        },

        // "take a note <text>"
        new IntentEntry
        {
            IntentName = "take_a_note",
            ToolName    = "note_add",
            Pattern     = R(@"^take\s+a\s+note\s+(?!down\b)(?<text>.+)$"),
            BuildArgs   = (m, _, _) =>
            {
                string text = m.Groups["text"].Value.Trim();
                if (string.IsNullOrWhiteSpace(text)) return null;
                return Obj(new { text });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Noted.",
        },

        // ═══════════════════════════════════════════════════════════════════
        // C2c — instant answers, window snap (added at the END per workstream convention)
        // ═══════════════════════════════════════════════════════════════════

        // ── Arithmetic ("what is 23 times 7 plus 12", "23 plus 45", "15 percent of 240") ──
        // NOTE ON REACHABILITY: UtteranceNormalizer (upstream of every Tier-0 match) strips symbol
        // operators (+ - * / % ^ .) to spaces BEFORE this regex ever runs, so a TYPED "23 * 7 + 12" arrives
        // here as "23 7 12" — unrecoverable. Only WORD-phrased arithmetic (as spoken) is reachable via
        // Tier-0; InstantAnswers.TryEvaluateArithmetic itself still fully supports the symbol grammar for
        // any future non-normalized caller (see its class remarks). Anchored on a leading digit followed
        // immediately by a recognized operator WORD, so "what is love" / "what is 5" (no operator) never
        // match — precision over recall.
        new IntentEntry
        {
            IntentName = "instant_arithmetic",
            ToolName    = null, // answered locally
            // The optional "\s+point\s+\d+" lets a spoken decimal ("3 point 5 plus 2") through before the
            // operator-word requirement, mirroring InstantAnswers' own "point" decimal handling.
            Pattern     = R(@"^(?:what\s+(?:is|s)|calculate|compute|how\s+much\s+is)?\s*(?<expr>\d+(?:\.\d+)?(?:\s+point\s+\d+)?\s*(?:plus|minus|times|multiplied\s+by|divided\s+by|over|mod|modulo|percent|to\s+the\s+power\s+of|raised\s+to)\b.*)$"),
            BuildArgs   = (m, _, _) =>
                InstantAnswers.TryEvaluateArithmetic(m.Groups["expr"].Value.Trim(), out _) ? EmptyObject : null,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (m, _) =>
            {
                InstantAnswers.TryEvaluateArithmetic(m.Groups["expr"].Value.Trim(), out string reply);
                return reply;
            },
        },

        // ── Unit conversion ("convert 5 km to miles", "5km in miles", "72 f to c") ──
        // Anchored on <number><unit-word> <to|into|in> <unit-word>; InstantAnswers.TryConvertUnits does the
        // actual lookup/math and is the real precision guard (unknown/mismatched units → false → fall through).
        new IntentEntry
        {
            IntentName = "instant_unit_convert",
            ToolName    = null,
            Pattern     = R(@"^(?:convert\s+)?(?<phrase>\d+(?:\.\d+)?\s*[a-z]+\s+(?:to|into|in)\s+[a-z]+)$"),
            BuildArgs   = (m, _, _) =>
                InstantAnswers.TryConvertUnits(m.Groups["phrase"].Value.Trim(), out _) ? EmptyObject : null,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (m, _) =>
            {
                InstantAnswers.TryConvertUnits(m.Groups["phrase"].Value.Trim(), out string reply);
                return reply;
            },
        },

        // ── Time in city ("time in tokyo", "what's the time in london", "what time is it in mumbai") ──
        new IntentEntry
        {
            IntentName = "instant_time_in_city",
            ToolName    = null,
            Pattern     = R(@"^(?:what\s+(?:is|s)\s+(?:the\s+)?time\s+in|time\s+in|what\s+time\s+is\s+it\s+in)\s+(?<city>[a-z][a-z\s]{1,40})$"),
            BuildArgs   = (m, _, _) =>
                InstantAnswers.TryTimeInCity(m.Groups["city"].Value.Trim(), out _) ? EmptyObject : null,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (m, _) =>
            {
                InstantAnswers.TryTimeInCity(m.Groups["city"].Value.Trim(), out string reply);
                return reply;
            },
        },

        // ── Window snap, acting on the CURRENT/foreground window ("snap this left", "maximize this
        // window", "center this window") — see Axon.Actions.WindowSnapTool (registered via Replace,
        // superseding the earlier title-required Pack-1 snap_window). No 'app' arg here: FastPath only
        // covers the "this window" shape; naming another app's window by title stays on the LLM path.
        new IntentEntry
        {
            IntentName = "snap_window_this",
            ToolName    = "snap_window",
            Pattern     = R(@"^(?:snap\s+(?:this|it)(?:\s+window)?\s+(?:to\s+the\s+)?(?<dir>left|right|top|bottom)|(?<full>maximize|minimize|center)\s+(?:this|it)(?:\s+window)?)$"),
            BuildArgs   = (m, _, _) =>
            {
                string position = m.Groups["dir"].Success ? m.Groups["dir"].Value : m.Groups["full"].Value;
                return Obj(new { position });
            },
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (m, _) =>
            {
                string position = m.Groups["dir"].Success ? m.Groups["dir"].Value : m.Groups["full"].Value;
                return $"Snapping to {position}.";
            },
        },

        // ═══════════════════════════════════════════════════════════════════
        // C2d — show_files / show_portfolio (added at the END per workstream convention)
        // ═══════════════════════════════════════════════════════════════════

        // "find my <query> files" — PRECISION-FIRST: anchored end-to-end (^...$) on the exact "find my X
        // file(s)" shape. The generic "find X" (no "my"/no trailing "file(s)") deliberately does NOT match —
        // it stays on the LLM path, which can disambiguate a file search from a web/app/contact search.
        new IntentEntry
        {
            IntentName = "show_files_find_my",
            ToolName    = "show_files",
            Pattern     = R(@"^find\s+my\s+(?<query>.+?)\s+files?$"),
            BuildArgs   = (m, _, _) =>
            {
                string query = m.Groups["query"].Value.Trim();
                if (string.IsNullOrWhiteSpace(query)) return null;
                return Obj(new { query });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (m, _) => $"Here's what I found for \"{m.Groups["query"].Value.Trim()}\".",
        },

        // "show files named <query>" — same precision-first anchoring as above, the other phrasing named
        // in the workstream spec.
        new IntentEntry
        {
            IntentName = "show_files_named",
            ToolName    = "show_files",
            Pattern     = R(@"^show\s+files\s+named\s+(?<query>.+)$"),
            BuildArgs   = (m, _, _) =>
            {
                string query = m.Groups["query"].Value.Trim();
                if (string.IsNullOrWhiteSpace(query)) return null;
                return Obj(new { query });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (m, _) => $"Here's what I found for \"{m.Groups["query"].Value.Trim()}\".",
        },

        // "show my portfolio" — no-arg form only (uses the saved default symbols); naming specific symbols
        // by voice ("show my portfolio for BTC and AAPL") stays on the LLM path, which can parse an
        // arbitrary spoken symbol list far more robustly than a fixed regex could.
        new IntentEntry
        {
            IntentName = "show_portfolio",
            ToolName    = "show_portfolio",
            Pattern     = R(@"^show\s+(?:me\s+)?my\s+portfolio$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Here's your portfolio.",
        },

        // ═══════════════════════════════════════════════════════════════════
        // C2b — clipboard history (added at the END per workstream convention)
        // ═══════════════════════════════════════════════════════════════════

        // ── Show clipboard board ("show my clipboard", "show clipboard history") ──
        // Template (NOT UseToolResult): show_clipboard's tool result is an LLM-facing directive, same
        // reasoning as show_tasks/show_briefing above.
        new IntentEntry
        {
            IntentName = "show_clipboard",
            ToolName    = "show_clipboard",
            Pattern     = R(@"^show\s+(?:my\s+)?clipboard(?:\s+history)?$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Here's what you've copied recently.",
        },

        // ── "what did I copy" / "what did I just copy" ──────────────────────────
        // PRECISION GUARD: fully anchored (no trailing text allowed) — "what did I copy it for" / "what did
        // I copy that for" is vague meta-chat referring to something already on screen, not a request to see
        // clipboard history, so it correctly falls through to the LLM instead of matching here.
        new IntentEntry
        {
            IntentName = "what_did_i_copy",
            ToolName    = "show_clipboard",
            Pattern     = R(@"^what\s+did\s+i\s+(?:just\s+)?copy$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Here's what you've copied recently.",
        },

        // ═══════════════════════════════════════════════════════════════════
        // F4 — send-to-phone (added at the END per workstream convention)
        // ═══════════════════════════════════════════════════════════════════

        // ── "send/share/copy this/that to/with my phone" ──────────────────────
        // Anchored tightly (precision-first): must END in exactly "my phone" and the object must be the
        // bare deictic "this"/"that" — no other trailing words survive the $ anchor. This is what makes
        // "send this to my email" (wrong destination), "send this to Sam" (wrong destination), and "send
        // this document to my phone number" (extra trailing word after "phone") all fall through to the
        // LLM instead of matching. Empty args: the tool resolves 'this'/'that' from the CURRENT CLIPBOARD.
        new IntentEntry
        {
            IntentName = "send_to_phone_this",
            ToolName    = "send_to_phone",
            Pattern     = R(@"^(?:send|share|copy)\s+(?:this|that)\s+(?:to|with)\s+my\s+phone$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.UseToolResult,
            TemplateReplyFactory = (_, _) => "Sent it to your phone.",
        },

        // ═══════════════════════════════════════════════════════════════════
        // F1 — Recall timeline (added at the END per workstream convention)
        // ═══════════════════════════════════════════════════════════════════

        // ── "what was I looking at (earlier|yesterday)?" ──────────────────────────
        // Template (NOT UseToolResult): show_recall's tool result is an LLM-facing directive, same reasoning
        // as show_clipboard/show_tasks above. The optional trailing "earlier"/"yesterday" becomes the 'when'
        // filter. Anchored ($) so "what was I looking at when it crashed" (trailing text) falls through to
        // the LLM — that's vague on-screen deixis, not a recall-timeline request.
        new IntentEntry
        {
            IntentName = "show_recall_what_was_i_looking_at",
            ToolName    = "show_recall",
            Pattern     = R(@"^what\s+was\s+i\s+looking\s+at(?<when>\s+earlier|\s+yesterday)?\??$"),
            BuildArgs   = (m, _, _) =>
            {
                string when = m.Groups["when"].Value.Trim();
                return when.Length == 0 ? EmptyObject : Obj(new { when });
            },
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Here's what you had on screen.",
        },

        // ── "show my recall" / "show recall (timeline|history)" ───────────────────
        new IntentEntry
        {
            IntentName = "show_recall",
            ToolName    = "show_recall",
            Pattern     = R(@"^show\s+(?:my\s+)?recall(?:\s+(?:timeline|history))?$"),
            BuildArgs   = (_, _, _) => EmptyObject,
            ReplyStrategy   = ReplyStrategy.Template,
            TemplateReplyFactory = (_, _) => "Here's your recall timeline.",
        },
    };

    // The connective WORDS that turn "open <app>" into a multi-step request ("open Spotify AND play X",
    // "open Notion THEN take a note", "open Chrome TO check mail"). Matched as whole words only, so an app
    // whose name contains the letters (e.g. "Notepad" has no "and") is unaffected.
    private static readonly Regex CompoundConnective =
        new(@"\b(?:and|then|to)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A CONTEXTUAL reference, not an app name: "open the first one", "open that one", "open it", "open the
    // last one" point at something already on screen (a board item / search result), not a program to launch.
    // ("the" is already stripped by the launch pattern, so we match the bare tail.) Trying to start a process
    // literally named "first one" is a doomed ~1.5s launch (live log 12:40:56) — these must go to the LLM,
    // which resolves the reference against the on-screen board.
    // NB: the number-word "one" is normalized to "1" upstream, so "open the first one" arrives as app="first 1".
    // Match BOTH the word and the digit form (and the bare "one"/"1").
    private static readonly Regex ContextualReference =
        new(@"^(?:it|that|this|these|those|them|one|1|(?:that|this|these|those)\s+.+|(?:first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth|last|next|previous|other)(?:\s+(?:one|1))?)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// PURE: true when a captured launch_app name is NOT a bare app name — it is a COMPOUND command (contains
    /// a connective "and"/"then"/"to", or exceeds 3 words: a voice-launched app is 1-3 words like "visual
    /// studio code"), OR a CONTEXTUAL reference ("the first one", "that one", "it"). "open spotify" stays a
    /// match; "open spotify and play X", "open the first one" fall through to the LLM. Unit-testable.
    /// </summary>
    internal static bool IsCompoundAppName(string app)
    {
        if (string.IsNullOrWhiteSpace(app)) return false;
        if (CompoundConnective.IsMatch(app)) return true;
        if (ContextualReference.IsMatch(app.Trim())) return true;
        int words = app.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return words > 3;
    }

    private static string ExtractTimerUnit(string full)
    {
        // Extract the unit part from e.g. "5 minute timer" → "minutes"
        var m = Regex.Match(full, @"\b(min(?:ute)?s?|sec(?:ond)?s?|hours?)\b", RegexOptions.IgnoreCase);
        return m.Success ? m.Value : "minutes";
    }
}
