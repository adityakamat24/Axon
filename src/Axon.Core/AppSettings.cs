using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Axon.Core;

public class AppSettings
{
    // ── Secret fields (DPAPI-encrypted at rest, plaintext in memory) ─────────
    // API keys — loaded from settings file, never hardcoded.
    public string AnthropicApiKey { get; set; } = "";
    public string ElevenLabsApiKey { get; set; } = "";
    public string ElevenLabsVoiceId { get; set; } = "cgSgspJ2msm6clMCkdW9"; // "Jessica" — warm, natural conversational voice (premade, free-tier API usable)
    public string AssemblyAiApiKey { get; set; } = "";

    /// <summary>
    /// OAuth refresh token for the connected Spotify account (AXON_PRD.md §8 tier-2 AppApi). SECRET:
    /// DPAPI-protected at rest exactly like the API keys (Unprotect in Load, Protect in the onDisk
    /// snapshot in Save). Empty until the user completes the one-time PKCE authorize flow.
    /// </summary>
    public string SpotifyRefreshToken { get; set; } = "";

    // Optional Cloudflare proxy URLs (leave empty to call APIs directly)
    public string ClaudeProxyUrl { get; set; } = "";
    public string ElevenLabsProxyUrl { get; set; } = "";
    public string AssemblyAiTokenUrl { get; set; } = "";

    // Push-to-talk hotkey — default: Ctrl+Shift+Space
    public uint HotkeyModifiers { get; set; } = 0x0002 | 0x0004; // MOD_CONTROL | MOD_SHIFT
    public uint HotkeyVirtualKey { get; set; } = 0x20; // VK_SPACE

    // Claude model
    public string ClaudeModel { get; set; } = "claude-sonnet-4-6";

    /// <summary>
    /// Domain words to bias the streaming speech-to-text toward (AssemblyAI <c>keyterms_prompt</c>), so unusual
    /// names are transcribed reliably instead of guessed (e.g. "Axon" was heard as "Hudson"/"Axons"). Defaults to
    /// the assistant's name; the user can add their own name or other frequent terms. Empty ⇒ no biasing.
    /// </summary>
    public string[] SttKeyterms { get; set; } = new[] { "Axon" };

    /// <summary>
    /// The user's Spotify developer-app client id used for the PKCE authorize flow (AXON_PRD.md §8 tier-2).
    /// NOT a secret (a public client id; PKCE uses no client secret) — stored plaintext in settings.json,
    /// deliberately OUTSIDE the DPAPI Protect/Unprotect path so the user can hand-edit it.
    /// </summary>
    public string SpotifyClientId { get; set; } = "";

    // Overlay settings
    public bool ShowCursorOverlay { get; set; } = true;

    // ── User profile (Phase 1: "know you") — used automatically each turn ─────
    /// <summary>What to call the user (for greetings). Empty until set. Settable by voice ("call me Aditya") or Settings.</summary>
    public string UserName { get; set; } = "";
    /// <summary>The user's home city — used automatically for weather/briefings/local queries without asking. Empty until set.</summary>
    public string UserCity { get; set; } = "";

    /// <summary>
    /// Default comma-separated symbols for <c>show_portfolio</c> (workstream C2d) — e.g. "BTC,ETH,SPY". A
    /// per-call 'symbols' arg overrides this without persisting; this field is only the fallback default.
    /// </summary>
    public string PortfolioSymbols { get; set; } = "BTC,ETH,SPY";

    // ── Proactive engine (workstream C3a, revised by W9: "opt-in and context-aware") — OFF by default; the
    // user turns it on (FirstRunWizard checkbox, or the one-time ask-balloon for an existing install) ──
    /// <summary>
    /// Master switch for unsolicited proactive nudges (auto-briefing, etc.). OFF by default as of workstream W9
    /// — proactivity is opt-IN, not opt-out: the FirstRunWizard now shows a real (unchecked) checkbox instead of
    /// stating a fact, and an existing install is ASKED via a one-time balloon that requires an explicit Yes
    /// (see <see cref="Migrate"/> + <c>ProactiveService.TickAsync</c>'s <see cref="ProactiveConsentNoticePending"/>
    /// gate) rather than being silently flipped on. Even when true, a nudge still passes
    /// <see cref="ProactiveContextGate"/> (DND/fullscreen/locked/recent-input) before it may surface — see
    /// <see cref="ProactiveRespectFocusAssist"/> / <see cref="ProactiveRespectFullscreen"/> /
    /// <see cref="ProactiveSuppressWhileLocked"/> / <see cref="ProactiveMinIdleSeconds"/> below.
    /// </summary>
    public bool EnableProactive { get; set; } = false;

    /// <summary>
    /// CONTEXT GATE (workstream W9): when true (default), a proactive nudge is suppressed while Windows Focus
    /// Assist / Do Not Disturb is active (<see cref="ProactiveContextGate"/>, <c>SHQueryUserNotificationState</c>
    /// QUNS_QUIET_TIME). Independent of <see cref="ProactiveRespectFullscreen"/> so a user can relax one check
    /// without losing the other.
    /// </summary>
    public bool ProactiveRespectFocusAssist { get; set; } = true;

    /// <summary>
    /// CONTEXT GATE: when true (default), a proactive nudge is suppressed while a full-screen app, an
    /// exclusive-mode game, Windows presentation mode, or a screensaver/fast-user-switch session is active
    /// (<see cref="ProactiveContextGate"/>, <c>SHQueryUserNotificationState</c>).
    /// </summary>
    public bool ProactiveRespectFullscreen { get; set; } = true;

    /// <summary>
    /// CONTEXT GATE: when true (default), a proactive nudge is suppressed while the Windows session is locked
    /// (<see cref="ProactiveContextGate.IsSessionLocked"/>, kept current by the app shell's
    /// <c>SystemEvents.SessionSwitch</c> handler).
    /// </summary>
    public bool ProactiveSuppressWhileLocked { get; set; } = true;

    /// <summary>
    /// CONTEXT GATE: minimum seconds of NO keyboard/mouse input, system-wide, required before a proactive
    /// nudge may surface — never interrupts genuinely active work. Distinct from the 5-minute "away" threshold
    /// used for the welcome-back status peek (<c>IdleMonitor.Threshold</c>): that detects a LONG absence to
    /// replay what was missed, this only avoids landing mid-keystroke. Default 20s. 0 disables this check.
    /// </summary>
    public int ProactiveMinIdleSeconds { get; set; } = 20;

    /// <summary>
    /// PER-FEATURE OPT-IN (workstream W9): when false (default), the daily briefing and the meeting-recap
    /// auto-show land SILENTLY in the <c>AttentionInbox</c> — no earcon, no TTS, no foreground window — for the
    /// user to open on their own schedule. When true, they restore today's voice + foreground behavior
    /// (<c>CanvasWindow.RenderAsync</c>'s non-silent path), still subject to <see cref="ProactiveContextGate"/>.
    /// A silent surface is NEVER gated by <see cref="ProactiveContextGate"/> (it can't interrupt anything); only
    /// the voice+foreground path is.
    /// </summary>
    public bool EnableProactiveVoiceForeground { get; set; } = false;

    /// <summary>Local "HH:mm" time to auto-surface the daily briefing (empty = off). Defaults to "08:00".</summary>
    public string ProactiveBriefingTime { get; set; } = "08:00";
    /// <summary>Quiet-hours window (local hours) during which proactive nudges are suppressed. Default 22:00–07:00.</summary>
    public int ProactiveQuietStartHour { get; set; } = 22;
    public int ProactiveQuietEndHour { get; set; } = 7;
    /// <summary>
    /// The local date ("yyyy-MM-dd") the daily briefing last FIRED, persisted so an app restart within the 2h
    /// late-window does not re-fire the same day's briefing. Empty until the first briefing fires. Read by
    /// <see cref="Axon.ProactiveService"/> at construction; written right after a successful fire.
    /// </summary>
    public string ProactiveLastBriefingDate { get; set; } = "";

    /// <summary>
    /// True for an existing install that never made an explicit proactive choice — queues a ONE-TIME
    /// "want a morning brief?" island/tray ASK on the next launch (App.xaml.cs), requiring an explicit Yes
    /// before <see cref="EnableProactive"/> is ever turned on (workstream W9 — revised from the original
    /// workstream C3a notice, which stated a fact about an on-by-default flip rather than asking; see
    /// <see cref="Migrate"/>'s v2→v5 sequence for how an old install's silent flip is undone and re-queued as
    /// this ask). Cleared to false the moment the ask is shown/answered, either way — so it shows exactly once.
    /// Never set for a fresh install (the FirstRunWizard's own checkbox covers that case directly, no ask needed).
    /// </summary>
    public bool ProactiveConsentNoticePending { get; set; } = false;

    /// <summary>
    /// Hard daily budget on UNSOLICITED proactive surfaces (any category) — "2-5 bad pushes/week kills the
    /// channel". <see cref="ProactiveSurfaceCountDate"/> is the local date ("yyyy-MM-dd") the counter below
    /// belongs to; <see cref="ProactiveSurfaceCountToday"/> resets to 0 whenever that date rolls over. Small and
    /// bounded (one date + one int — never grows). Advanced by <see cref="Axon.ProactiveService"/>; enforced by
    /// <see cref="ProactivePolicy.Decide"/>.
    /// </summary>
    public string ProactiveSurfaceCountDate { get; set; } = "";
    public int ProactiveSurfaceCountToday { get; set; } = 0;

    /// <summary>
    /// Per-category "mute this type for a week" — a small JSON object mapping category name to a muted-UNTIL
    /// UTC instant, e.g. <c>{"Briefing":"2026-07-14T00:00:00Z"}</c>. Bounded to a handful of known categories
    /// and self-pruning of expired entries (see <c>ProactiveService.MuteCategory</c>) — never grows unbounded.
    /// Set via the <c>set_proactive_mute</c> tool; consulted by <see cref="Axon.ProactiveService"/> before every
    /// <see cref="ProactivePolicy.Decide"/> call.
    /// </summary>
    public string ProactiveMutedCategoriesJson { get; set; } = "";

    /// <summary>
    /// Minutes of lead time before a calendar event start that the "meeting in N min" proactive nudge
    /// (workstream W7, <c>ProactiveService.MaybeMeetingSoonAsync</c>) fires, once per event. Default 15.
    /// </summary>
    public int ProactiveMeetingLeadMinutes { get; set; } = 15;

    // ── Screen awareness (Phase 3 "ground") ──────────────────────────────────
    /// <summary>Inject a cheap "[On screen: &lt;app&gt; — &lt;title&gt;]" line each turn so "summarize this / click that"
    /// work with less friction. App+title only (never content); password managers are excluded. Default on.</summary>
    public bool EnableScreenContext { get; set; } = true;

    // ── Viewer look ──────────────────────────────────────────────────────────
    /// <summary>
    /// The user's global board-look preference: <c>"ops"</c> (restrained slate mission-control),
    /// <c>"hud"</c> (legacy cinematic violet/cyan glow), or <c>"terminal"</c> (phosphor-green CRT — the
    /// product default). A board may still force its own theme via <c>spec.theme</c>; this is only the
    /// fallback for a board that does not. See <see cref="Migrate"/> for how an old install's
    /// <see cref="LegacyUseCinematicHudTheme"/> bool folds forward into this field.
    /// </summary>
    public string BoardTheme { get; set; } = "terminal";

    /// <summary>
    /// Legacy pre-tri-state viewer-theme toggle (schema v2 and earlier: "UseCinematicHudTheme" bool). Kept
    /// ONLY so an old settings.json's choice round-trips into <see cref="Migrate"/>, which folds it into
    /// <see cref="BoardTheme"/> (true→"hud", false→"ops") and nulls this back out. Never read after
    /// migration — <see cref="BoardTheme"/> is the single source of truth going forward. Omitted from newly
    /// written files once null so a migrated install's settings.json stops carrying the retired key.
    /// </summary>
    [JsonPropertyName("UseCinematicHudTheme")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyUseCinematicHudTheme { get; set; }

    // ── Axon §12 settings ────────────────────────────────────────────────────
    public string Language { get; set; } = "en";
    public string RouterModel { get; set; } = "claude-haiku-4-5";

    /// <summary>
    /// The hard-turn escalation target. Budget-first: Sonnet recovers flailing turns at a fraction
    /// of Opus cost, and EVERY escalated round rewrites the full system-prompt cache at the
    /// escalation model's prices (observed live: round-2 escalation to Opus cost ~$1.50 per
    /// dashboard ask, $14+ in one test morning). Opus remains an explicit opt-in.
    /// </summary>
    public string ReasoningModel { get; set; } = "claude-sonnet-4-6";

    /// <summary>
    /// When true, a HARD turn (one still running tools after several rounds — the model flailing) escalates
    /// from the cheap <see cref="RouterModel"/> to the stronger <see cref="ReasoningModel"/> for the rest of that
    /// turn, so it can actually finish instead of giving up. Routine tool chains (lookup → render → reply)
    /// never escalate. ON by default; turn OFF to keep every turn on the router model (cheapest).
    /// </summary>
    public bool EnableModelEscalation { get; set; } = true;

    /// <summary>
    /// FAST PATH (AXON_PRD.md §8 tier-0/1 — the no-LLM router): before the reasoning loop runs, a transcript that
    /// EXACTLY matches a known command (play/pause/next/volume/open app/lock/screenshot/time/date/reminder/timer)
    /// is executed straight through the SAME §12 gate pipeline with ZERO LLM calls and answered with a canned
    /// reply — Siri-instant + $0 for the top commands. ON by default. Anything ambiguous, gated-by-confirmation,
    /// or precondition-unmet (e.g. Spotify not connected) falls through to the normal LLM path. Turn OFF to send
    /// every turn through the model.
    /// </summary>
    public bool EnableFastPath { get; set; } = true;

    /// <summary>
    /// EXPERIMENTAL: stream the spoken reply into TTS sentence-by-sentence (ElevenLabs WebSocket) so speech starts
    /// on sentence 1 instead of after the whole reply. OFF by default — it touches the core voice loop and the
    /// audio can't be unit-tested, so it ships opt-in with the proven HTTP path as the default + automatic
    /// fallback. Turn ON to try the lower-latency path; if anything sounds wrong, turn it OFF.
    /// </summary>
    public bool EnableStreamingTts { get; set; } = false;
    public decimal MaxSpendUsd { get; set; } = 5.00m;

    /// <summary>
    /// Optional per-model USD/MTok price overrides for real cost accounting (W4), layered on top of
    /// Axon.Safety.ModelPriceTable's hardcoded defaults — update here when a model's list price changes
    /// without needing a rebuild. Shape: {"model-id":{"input":X,"output":Y,"cacheRead":Z,"cacheWrite":W}}
    /// (USD per million tokens; any field may be omitted, defaults to 0). NOT a secret — plain JSON text,
    /// outside the DPAPI Protect/Unprotect path. Malformed JSON is ignored (falls back to defaults),
    /// never throws — see Axon.Safety.ModelPriceTable.ParseOverridesJson.
    /// </summary>
    public string SpendPriceOverridesJson { get; set; } = "";

    /// <summary>Override path for the audit DB. Empty ⇒ default %APPDATA%\Axon\axon.db.</summary>
    public string AuditDbPath { get; set; } = "";
    public bool EnableVerboseTranscriptLogging { get; set; } = false;

    /// <summary>
    /// Directories Axon may create/modify/delete within (the filesystem tools' read/write confinement
    /// roots). Empty ⇒ the host default of the user-profile folder plus the D:\ drive. Non-secret:
    /// stored as plaintext in settings.json (no DPAPI), so a user can hand-edit it to grant or restrict
    /// the agent's filesystem reach.
    /// </summary>
    public string[] ActionWriteRoots { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Whether tier-5 VISION actuation (grounded click/type/scroll via Computer Use + SendInput) is enabled.
    /// OFF by default: live testing showed grounded clicking is unreliable + slow and each grounding is a paid
    /// Computer-Use call, so it is parked until the reliable tier-4 (UI Automation) path lands. The read-only
    /// look_at_screen ("see my screen") stays enabled regardless of this flag.
    /// </summary>
    public bool EnableVisionActuation { get; set; } = false;

    /// <summary>
    /// EXPERIMENTAL — COMPUTER USE (tier-4 UIA actuation): enables the five ui_click / ui_set_text /
    /// ui_toggle / ui_select / ui_invoke_menu tools that let Axon control Win32/WPF/WinForms UI elements
    /// via Windows UI Automation. Each action requires explicit per-action confirmation (§12 gate) and is
    /// hash-chained into the audit log. $0 — no vision calls.
    ///
    /// <para>OFF by default: this surface expands Axon's ability to mutate running application state and
    /// must pass an adversarial security review (roadmap #18, computer-use-v1.md §Gate before ship) before
    /// it is recommended for general use. Only enable it after you have reviewed the spec at
    /// tasks/specs/computer-use-v1.md and accept the posture. Degrades gracefully to not-registered when
    /// false — never crashes the app.</para>
    ///
    /// <para>IN scope: Windows Settings, Win32/WPF/WinForms dialogs, in-app menus, form fields, basic
    /// utilities (Notepad / Calculator). OUT of scope: canvas-rendered UIs, Chromium/Electron without
    /// accessibility flag, elevated/UAC windows, browser DOM.</para>
    /// </summary>
    public bool EnableComputerUse { get; set; } = false;

    /// <summary>
    /// Master kill-switch for the self-extending SKILLS subsystem (AXON_PRD.md §10 — the create_skill
    /// meta-tool + persisted SkillTool reuse). ON by default: the signature differentiator should be live out
    /// of the box. When OFF, no skill is synthesized, registered, or run regardless of the audit-chain gate —
    /// a clean way for a user to disable self-written-code execution entirely (mirrors EnableVisionActuation).
    /// </summary>
    public bool EnableSkills { get; set; } = true;

    /// <summary>
    /// Master kill-switch for the WEB read tools (AXON_PRD.md — world knowledge): <c>web_search</c> +
    /// <c>read_url</c>. ON by default so Axon can answer current/world-knowledge questions out of the box. When
    /// OFF, no web tool is registered and Axon makes no outbound web requests — a clean way to disable network
    /// egress entirely (mirrors <see cref="EnableSkills"/> / <see cref="EnableVisionActuation"/>). Web results are
    /// always routed through the §12 untrusted-content reader regardless of this flag.
    /// </summary>
    public bool EnableWeb { get; set; } = true;

    // ── Demo boards (W12 — honest-by-default demotion) ───────────────────────
    // Per-board toggles for the built-in "one-call live board" recipes (show_news / show_market /
    // show_weather / show_files / show_portfolio). These are UI/gimmick demos layered on top of the
    // real data_lookup / web tools, not core functionality, so each ships as an individually switchable
    // board rather than an all-or-nothing flag. ADDITIVE: no tool is deleted, existing installs keep
    // every field at its class default (news/market/weather/files ON, portfolio OFF) with no migration
    // step needed. See EgressDisclosure.cs / App.xaml.cs (merge_notes) for how a disabled board answers
    // "turned off in Settings" instead of a confusing "unknown tool" error.
    /// <summary>show_news: the live news board (video channel + headline feed). ON by default.</summary>
    public bool DemoBoardNewsEnabled { get; set; } = true;
    /// <summary>show_market: the live single-symbol market board (ticker + candlestick). ON by default.</summary>
    public bool DemoBoardMarketEnabled { get; set; } = true;
    /// <summary>show_weather: the live weather board (current + hourly chart). ON by default.</summary>
    public bool DemoBoardWeatherEnabled { get; set; } = true;
    /// <summary>show_files: the live "your files" board over search_files. ON by default.</summary>
    public bool DemoBoardFilesEnabled { get; set; } = true;
    /// <summary>
    /// show_portfolio: the multi-symbol watchlist board. OFF by default — it is the most demo-flavored of
    /// the five (a fabricated watchlist rather than a direct answer to something the user asked), so it
    /// is the one board that does not ship on by default; turn it on in Settings once you have symbols
    /// you actually want tracked.
    /// </summary>
    public bool DemoBoardPortfolioEnabled { get; set; } = false;

    /// <summary>
    /// Master kill-switch for CODE EXECUTION — the <c>run_powershell</c> tool that runs a generated script in the
    /// user's LIVE session (AXON_PRD.md — code-as-action). OFF by default (opt-in), matching
    /// <see cref="EnableVisionActuation"/>'s posture for a high-blast-radius capability: this is un-sandboxed and
    /// its only real safety boundary is that the user approves each script (shown in full) and every run is
    /// audited. Even when true it ALSO requires the audit chain to verify clean at startup (the same readiness
    /// gate as skills). Leave OFF unless you want Axon to run arbitrary PowerShell with your approval.
    /// </summary>
    public bool EnableCodeExecution { get; set; } = false;

    /// <summary>
    /// Master kill-switch for DELEGATED BUILDS — the <c>delegate_build</c> tool that hands a "build me X" task to
    /// an autonomous, CONFINED Claude Code session (a background coding agent). OFF by default (opt-in), the
    /// highest-blast-radius capability: it spawns a coding agent that writes files + runs commands UNATTENDED
    /// within a scoped workspace after ONE up-front §12 approval. Even when true it ALSO requires the audit chain
    /// to verify clean at startup (same readiness gate as code execution + skills) AND Claude Code to be installed.
    /// </summary>
    public bool EnableDelegatedBuilds { get; set; } = false;

    /// <summary>Root folder delegated builds run inside (each build gets its own GUID subfolder). Empty ⇒ %APPDATA%\Axon\builds.</summary>
    public string DelegatedBuildRoot { get; set; } = "";

    /// <summary>
    /// Work bound for a delegated build: the maximum agent turns Claude Code may take (passed as <c>--max-turns</c>).
    /// This is the ONLY cost lever for builds — they run on the user's Claude Code SUBSCRIPTION, not the metered
    /// API, so there is no per-build USD cap to reserve against the daily spend gate. 60 covers a substantial
    /// multi-file build while still bounding a runaway loop.
    /// </summary>
    public int DelegatedBuildMaxTurns { get; set; } = 60;

    /// <summary>
    /// The model a delegated build runs on, passed to <c>claude -p --model</c>. This is a Claude Code CLI alias
    /// ("sonnet"/"opus"/"haiku"), NOT an API model ID — the CLI resolves it to its current model. Defaults to
    /// Sonnet (balanced for multi-file builds on the subscription); set "opus" for harder builds.
    /// </summary>
    public string DelegatedBuildModel { get; set; } = "sonnet";

    /// <summary>
    /// EARCONS — the tiny instant sound vocabulary (listen-start blip, transcript ack, reply done, error thud,
    /// build chime). Pure synthesized tones played on a dedicated quiet output; zero API cost. ON by default —
    /// the instant feedback is a core part of the companion feel; turn off for a silent island.
    /// </summary>
    public bool EnableEarcons { get; set; } = true;

    /// <summary>
    /// MOTE — the expressive mascot in the Dynamic Island: a soft creature that leads the pill (eyes + body
    /// language reflecting the agent state) while the existing panels show the content (waveform / reply / now-
    /// playing). ON by default. Turn OFF to get exactly the prior icon-led island (instantly reversible — the pill
    /// is byte-identical with the Mote hidden). Renders via SkiaSharp; no API cost.
    /// </summary>
    public bool EnableMote { get; set; } = true;

    /// <summary>
    /// LOCAL TTS BACKUP — a free, fully-offline neural voice (sherpa-onnx + a Piper VITS model) that takes
    /// over whenever ElevenLabs can't speak (out of credits / network down), so Axon is never mute. The voice
    /// model (~64 MB) downloads ONCE into %APPDATA%\Axon\tts on first use; synthesis runs on-CPU with zero
    /// API cost. ON by default. After an out-of-credits error, ElevenLabs is backed off for a few minutes and
    /// the backup speaks immediately (no per-turn timeout dance).
    /// </summary>
    public bool EnableLocalTtsFallback { get; set; } = true;

    /// <summary>
    /// The local backup voice, by sherpa-onnx model name — resolved against the official sherpa-onnx
    /// "tts-models" GitHub release. Any vits-piper-* asset there works; swap voices by name, e.g.
    /// "vits-piper-en_US-lessac-medium" (male) or a multi-speaker pack with <see cref="LocalTtsSpeakerId"/>.
    /// </summary>
    public string LocalTtsModel { get; set; } = "vits-piper-en_US-amy-medium";

    /// <summary>Speaker id within a multi-speaker local voice model (single-speaker models use 0).</summary>
    public int LocalTtsSpeakerId { get; set; } = 0;

    /// <summary>Speaking-rate multiplier for the local backup voice (1.0 = the model's natural pace).</summary>
    public double LocalTtsSpeed { get; set; } = 1.0;

    /// <summary>
    /// KOKORO TTS — speaker id within the Kokoro multi-speaker model (0–10). Default 0 = let
    /// <see cref="KokoroTtsService"/> apply its own default (af_sarah, sid 3).
    /// Full table: 0=af, 1=af_bella, 2=af_nicole, 3=af_sarah, 4=af_sky,
    /// 5=am_adam, 6=am_michael, 7=bf_emma, 8=bf_isabella, 9=bm_george, 10=bm_lewis.
    /// </summary>
    public int KokoroSpeakerId { get; set; } = 0;

    /// <summary>Speaking-rate multiplier for the Kokoro voice (1.0 = natural pace). Range 0.7–1.5.</summary>
    public double KokoroSpeed { get; set; } = 1.0;

    // ── Phase 2.3: Free-by-default voice provider selection ──────────────────

    /// <summary>
    /// STT provider selection. "windows" uses the free, no-download Windows built-in speech recognizer
    /// (no API key, no model install, instant startup — the lightweight DEFAULT). "local" uses the
    /// on-device Parakeet model (free, offline, higher accuracy, but a ~640 MB one-time download).
    /// "assemblyai" uses the AssemblyAI streaming service (requires a key, higher accuracy for noisy
    /// environments, streaming partials).
    ///
    /// Default: "windows" (free, no key, no download).
    /// "local" only auto-downloads the Parakeet model when <see cref="VoiceModelsDownloadConsented"/> is
    /// true (set by the first-run wizard's Download button, or turned on explicitly in Settings) —
    /// switching this to "local" no longer silently triggers a ~640 MB pull on its own.
    /// </summary>
    public string SttProvider { get; set; } = "windows";

    /// <summary>
    /// When true (default) dictation with an interim-capable provider (Windows built-in speech / AssemblyAI)
    /// injects each settled utterance at the cursor AS IT SETTLES, with live partials, instead of one paste at
    /// release. "local" (Parakeet) has no partials and always uses the single-paste batch path.
    /// </summary>
    public bool DictationStreaming { get; set; } = true;

    /// <summary>
    /// PRIMARY reply voice. "windows" speaks with the free, no-download Windows built-in voice — the
    /// lightweight DEFAULT (no model to fetch, instant startup). "local" speaks with the on-device
    /// Piper/Kokoro voice (per <see cref="LocalVoice"/>) — higher quality but each engine is its own
    /// one-time download (~64–99 MB). Neither ever attempts ElevenLabs first — zero network latency, zero
    /// credits, no doomed 401 round-trip when the ElevenLabs quota is dry (owner request 2026-06-09:
    /// don't try ElevenLabs first, keep it fast). "elevenlabs" keeps the premium voice as primary
    /// (requires a key) with the local/Windows voice as the quota/offline fallback.
    ///
    /// Default: "windows" (free, no key, no download).
    /// </summary>
    public string TtsProvider { get; set; } = "windows";

    /// <summary>
    /// Local TTS voice selection. Three values:
    /// <list type="bullet">
    ///   <item><b>"auto"</b> (DEFAULT, recommended) — Axon measures the Kokoro realtime factor on THIS CPU at
    ///   startup and uses Kokoro when it can stream first-audio fast (RTF ≥ 1.3), otherwise falls back to
    ///   Piper for instant replies. On a slow CPU Kokoro int8 can run SLOWER than realtime (live: RTF ≈ 0.7),
    ///   which delays first audio by several seconds; Piper runs ~13–20× realtime so the whole reply is ready
    ///   in well under a second.</item>
    ///   <item><b>"kokoro"</b> — force the Kokoro ONNX model (free, ~99 MB int8, 11 voices, highest quality).</item>
    ///   <item><b>"piper"</b> — force the Piper VITS model (~64 MB, single voice, fastest, slightly lower quality).</item>
    /// </list>
    /// Controls which LOCAL voice is used when TtsProvider="local", or as the offline/quota fallback engine
    /// under TtsProvider="windows" (the default) or "elevenlabs". "kokoro"/"piper" are explicit FORCES that
    /// skip the RTF probe.
    ///
    /// Default: "auto".
    /// </summary>
    public string LocalVoice { get; set; } = "auto";

    /// <summary>
    /// Consent gate for the LARGE local voice-model downloads (Parakeet STT ~640 MB, Kokoro TTS ~99 MB,
    /// Piper TTS ~64 MB) — keeping Axon lightweight by default. The free Windows built-in voice (the
    /// DEFAULT <see cref="SttProvider"/>/<see cref="TtsProvider"/>) needs none of these. False until the
    /// user explicitly agrees to a download: the first-run wizard's "Download voice models" button sets
    /// this true (its "Skip" leaves it false), or Settings can flip it directly. Selecting
    /// SttProvider="local"/TtsProvider="local"/LocalVoice="kokoro" alone does NOT imply consent — the
    /// auto-download paths check this flag first and otherwise surface a prompt instead of silently
    /// pulling hundreds of MB.
    /// </summary>
    public bool VoiceModelsDownloadConsented { get; set; } = false;

    /// <summary>
    /// WAKE WORD — always-on LOCAL listening for "hey axon" (sherpa-onnx keyword spotting; audio never leaves
    /// the machine and the paid ASR starts only after a wake fires). OFF by default — keeping the mic open is a
    /// privacy-posture change the user opts into (Windows shows the mic indicator while it listens). Requires
    /// the model files under %APPDATA%\Axon\models\kws; absent ⇒ the feature degrades to unavailable.
    /// </summary>
    public bool EnableWakeWord { get; set; } = false;

    /// <summary>
    /// FOLLOW-UP WINDOW — after a spoken reply finishes, the mic re-opens for a few seconds so a follow-up
    /// question chains hands-free ("…and tomorrow?"), closing silently on silence. ON by default: it is
    /// clearly indicated (listen earcon + island Listening) and a silent window costs ~$0.0003 of ASR.
    /// </summary>
    public bool EnableFollowUpWindow { get; set; } = true;

    /// <summary>The canvas window's remembered bounds ("L,T,W,H,Max" invariant) — restored on next show. Empty ⇒ default.</summary>
    public string CanvasBounds { get; set; } = "";

    /// <summary>
    /// Per-widget remembered bounds: JSON object keyed by lower-cased pin name, values "L,T,W,H,Max".
    /// Parsed / formatted by WidgetBoundsLogic. Empty ⇒ default position for each widget.
    /// </summary>
    public string WidgetBoundsJson { get; set; } = "{}";

    /// <summary>
    /// MCP HOST — connect to any Model Context Protocol server listed in %APPDATA%\Axon\mcp.json and let the model
    /// call its tools (AXON_PRD.md §3, "any MCP server works"). ON by default: enabled servers connect in the
    /// BACKGROUND at startup (never blocking), each server's tools are shown for explicit consent on first connect
    /// (and on a rug-pull description change), and only approved tools register. Every MCP tool result is UNTRUSTED
    /// (distilled by the §12 reader) and every non-readOnly tool rides the existing confirmation gate. Turn OFF to
    /// make Axon ignore mcp.json entirely (no MCP tools, no child processes).
    /// </summary>
    public bool EnableMcp { get; set; } = true;

    /// <summary>
    /// TOKEN CONTROL for MCP (AXON_PRD.md §3.4): when true, MCP tool definitions are sent with
    /// <c>defer_loading:true</c> and the server-side tool-search tool is prepended, so a large external tool
    /// catalog does not bloat every request (workstream W6: 243 tool schemas — 98 native + 145 MCP — were
    /// riding every request with this off) — the model loads only the 3-5 tools it needs.
    ///
    /// <para>Defaults to TRUE as of workstream W6. This default flip is INERT for every EXISTING install: Save()
    /// always serializes every property (<c>DefaultIgnoreCondition.Never</c>), so any settings.json ever written
    /// by an earlier build already carries this field explicitly (almost always <c>false</c>, the old default) —
    /// LoadWithStatus() reads that explicit value back, and the new C# default only takes effect for a genuinely
    /// fresh install (no settings.json yet). No Migrate() change is needed: there is no on-disk signal
    /// distinguishing "explicitly chosen false" from "inherited the old default false", so the safest and
    /// simplest behavior — leaving every existing install exactly as it was — is also the only behavior an
    /// explicit-JSON-value read can produce here.</para>
    ///
    /// <para>Known residual gap (unrelated to the flip's safety above): the orchestrator's MANUAL tool loop's
    /// streaming accumulator (ReasoningOrchestrator.StreamAndAccumulateAsync) still does not reassemble the
    /// <c>server_tool_use</c> / <c>tool_search_tool_result</c> content blocks the API emits when the model
    /// actually invokes tool search — narrow blast radius (it only fires once a fresh install both configures
    /// MCP servers AND accumulates enough deferred tools that the model chooses to search), but a fresh
    /// install matching that combination can still hit a multi-round follow-up 400 until that reassembly ships.</para>
    /// </summary>
    public bool McpDeferTools { get; set; } = true;

    /// <summary>
    /// EPISODIC MEMORY — Axon keeps a COMPACT, local-only per-turn digest (what you asked, which tools ran, a
    /// trimmed reply, any board shown) so "what did we do Tuesday?" / "that site you showed me earlier" work.
    /// Not the raw transcript; never leaves the machine; pruned to a bounded recent history. ON by default (the
    /// audit log already records more); turn off to keep no episodic record.
    /// </summary>
    public bool EnableEpisodicMemory { get; set; } = true;

    /// <summary>
    /// WATCHERS — the ambient local-trigger scheduler ("tell me when the render finishes in my exports folder",
    /// "tell me when BTC drops below 60k"): the set_watcher/list_watchers/cancel_watcher tools plus the
    /// background WatcherService that polls conditions with cheap local reads and reacts (at most one §12-gated
    /// LLM turn per trip). ON by default. Additive (W10): previously there was NO flag at all — watcher tools
    /// always registered and the scheduler always started regardless of any setting; this is the missing "off"
    /// switch CapabilityReadinessService/CapabilitiesBoard now report against honestly.
    /// </summary>
    public bool EnableWatchers { get; set; } = true;

    /// <summary>
    /// SEMANTIC INTENTS (Tier-1 FastPath) — upgrades the FastPath router from regex-only (Tier-0) to also
    /// cover paraphrases and phrasing variants via a local all-MiniLM-L6-v2 ONNX embedding model (~23 MB).
    /// ON by default, but SILENTLY DORMANT until the model is installed (startup is never blocked). Once the
    /// model is present it is loaded lazily in the background and wired as the Tier-1 matcher; the same
    /// embedding instance also powers semantic ranking in fact memory, episodic recall, and skill dedupe.
    /// The model is downloaded automatically in the background prewarm task.
    /// Turn OFF to keep Tier-0 regex-only behaviour and skip the model entirely.
    /// </summary>
    public bool EnableSemanticIntents { get; set; } = true;

    /// <summary>
    /// EMPATHIC VOICE — Axon reads HOW you sound (energy + speaking rate, computed fully on-device from signals
    /// it already has; $0, nothing new leaves the machine) and adapts: terser and faster when you're rushed,
    /// warmer and unhurried when you're flat. Conservative by design — no clear signal means no change at all.
    /// </summary>
    public bool EnableEmpathicVoice { get; set; } = true;

    /// <summary>
    /// Cached Kokoro TTS realtime factor (audio-seconds per wall-second) from the last successful RTF probe.
    /// Default 0 = never measured (a fresh measurement runs at startup). When &gt; 0, the auto-voice block uses
    /// this value INSTEAD of loading and probing Kokoro again — eliminating the ~180 MB transient load every
    /// launch. A user can force a re-probe by setting this to 0 in settings.json. Note: if the Kokoro model
    /// directory changes or is upgraded the cached value may be stale, but the impact is low (the threshold
    /// decision is conservative: RTF must be ≥ 1.3 to keep Kokoro, so a slightly-stale value is unlikely to
    /// change the outcome).
    /// </summary>
    public double KokoroMeasuredRtf { get; set; } = 0.0;

    /// <summary>
    /// Minutes of voice inactivity after which the STT recognizer is automatically unloaded from RAM
    /// (~1 GB for the Parakeet model). Default 20. Set to 0 to never unload automatically.
    ///
    /// <para>Trade-off: unloading frees ~1 GB when Axon sits unused, but the next utterance pays a ~2–3 s
    /// cold-reload hidden behind the user's speech (the service lazy-reloads transparently). The reload
    /// begins as soon as the user starts speaking so the delay is typically imperceptible.</para>
    /// </summary>
    public int SttIdleUnloadMinutes { get; set; } = 20;

    /// <summary>
    /// AUTO-UPDATE feed: a GitHub repo URL (e.g. "https://github.com/owner/axon") whose Releases carry Velopack
    /// packages. Empty (default) = updates fully off. Only consulted when running a Velopack-installed build.
    /// </summary>
    public string UpdateFeedUrl { get; set; } = "";

    /// <summary>
    /// TYPE-FOR-ME: the keyboard tools (type_text / press_key / act-on-selection) — needs no vision and no
    /// paid grounding; every injection is confirmed with the exact text shown. Separate from the parked
    /// EnableVisionActuation (grounded clicking). Default on.
    /// </summary>
    public bool EnableTextInput { get; set; } = true;

    /// <summary>DICTATE ANYWHERE: hold the dictation hotkey, speak, release — cleaned text lands in the focused app.</summary>
    public bool EnableDictation { get; set; } = true;

    /// <summary>
    /// CLIPBOARD HISTORY (workstream C2b) — a local, event-driven capture of copied TEXT (not images, this
    /// pass) so "what did I copy" / a searchable clipboard board just work, like every launcher users love.
    /// Keeps the last <see cref="ClipboardRetentionDays"/> days (max 500 entries) on THIS PC; text never
    /// leaves the device. A foreground app in the password-manager denylist is never captured. ON by default.
    /// </summary>
    public bool EnableClipboardHistory { get; set; } = true;

    /// <summary>Rolling retention window (days) for clipboard history — entries older than this (or beyond
    /// the 500-entry cap) are pruned automatically on every capture. Default 7.</summary>
    public int ClipboardRetentionDays { get; set; } = 7;

    // ── RECALL (workstream F1) — a local, text-first "find that thing I saw" timeline ─────────
    /// <summary>
    /// RECALL: keep a local, searchable TEXT history of what you had on screen (foreground app + window title,
    /// plus periodically the visible text) so "find that article about X I read yesterday" just works. Privacy
    /// IS the product: NO screenshots, on THIS PC only, bounded + purgeable, never leaves the device. OFF BY
    /// DEFAULT — the user opts in. A foreground app in the password-manager denylist (single-sourced from
    /// <see cref="ScreenContext.IsDenylisted"/>), any app the user lists in <see cref="RecallExcludedApps"/>,
    /// and Axon's own windows are NEVER captured.
    /// </summary>
    public bool EnableRecall { get; set; } = false;

    /// <summary>Rolling retention window (days) for recall — rows older than this (or beyond the 20 000-row cap)
    /// are pruned automatically on every capture. Default 7.</summary>
    public int RecallRetentionDays { get; set; } = 7;

    /// <summary>
    /// Comma-separated process names (lower-case, no extension) that recall must NEVER capture, in addition to
    /// the always-excluded password managers and Axon itself. Pre-filled from the password-manager denylist so
    /// the exclusions are visible and editable; capture enforcement single-sources
    /// <see cref="ScreenContext.IsDenylisted"/> as well, so trimming this list can never re-enable capture of a
    /// password manager. The user can add their own private apps (e.g. a banking or messaging app).
    /// </summary>
    public string RecallExcludedApps { get; set; } =
        "keepass,keepassxc,1password,1password7,bitwarden,lastpass,dashlane,keeper,protonpass,enpass,nordpass,roboform";

    /// <summary>
    /// MEETING NOTES (workstream F2) — rolling retention window (days) for locally-recorded meeting notes
    /// (transcript + recap). Entries older than this (or beyond the 200-meeting cap) are pruned automatically
    /// on every save. The transcript is transcribed on-device (Parakeet) and never leaves this PC. Default 30.
    /// </summary>
    public int MeetingRetentionDays { get; set; } = 30;

    /// <summary>
    /// Hard upper bound (hours) on a single meeting-notes session — capture auto-stops and notifies past this
    /// so a forgotten session can never record unbounded. Default 3.
    /// </summary>
    public int MeetingMaxHours { get; set; } = 3;

    /// <summary>
    /// One-time migration flag: set to <see langword="true"/> after the startup legacy-board purge runs
    /// (deleting all <see cref="Axon.BoardRecord"/> rows whose <c>SpecJson</c> is null/empty — the old
    /// hand-written-HTML boards the user no longer wants to see).  Never reset once set.
    /// </summary>
    public bool BoardsLegacyPurgeDone { get; set; } = false;

    /// <summary>
    /// One-time seed flag: set to <see langword="true"/> after Axon has ATTEMPTED to seed the first-party
    /// starter workflow routines ("quick_status", "wind_down" — see <c>StarterWorkflowSeeder</c>) at least
    /// once, regardless of whether either one actually persisted. Never reset once set, so a starter a user
    /// deletes is never resurrected on a later startup, and the seed attempt never repeats.
    /// </summary>
    public bool StarterWorkflowsSeeded { get; set; } = false;

    /// <summary>Dictation hotkey modifiers (default MOD_CONTROL|MOD_ALT = Ctrl+Alt).</summary>
    public uint DictationHotkeyModifiers { get; set; } = 0x0002 | 0x0001;

    /// <summary>Dictation hotkey key (default VK_SPACE — i.e. Ctrl+Alt+Space; PTT stays Ctrl+Shift+Space).</summary>
    public uint DictationHotkeyVirtualKey { get; set; } = 0x20;

    /// <summary>Computer-use kill-switch hotkey modifiers (default MOD_CONTROL|MOD_ALT = Ctrl+Alt).
    /// A momentary press aborts a running UIA actuation sequence (security review cond. 9).</summary>
    public uint ComputerUseKillHotkeyModifiers { get; set; } = 0x0002 | 0x0001;

    /// <summary>Computer-use kill-switch key (default VK_ESCAPE — i.e. Ctrl+Alt+Esc).</summary>
    public uint ComputerUseKillHotkeyVirtualKey { get; set; } = 0x1B;

    /// <summary>W1: enable the global Command Center hotkey (default Ctrl+Shift+A). A registration conflict fails soft.</summary>
    public bool EnableCommandCenterHotkey { get; set; } = true;
    /// <summary>Command Center hotkey modifiers (default MOD_CONTROL|MOD_SHIFT).</summary>
    public uint CommandCenterHotkeyModifiers { get; set; } = 0x0002 | 0x0004;
    /// <summary>Command Center hotkey key (default VK_A = 0x41 -> Ctrl+Shift+A).</summary>
    public uint CommandCenterHotkeyVirtualKey { get; set; } = 0x41;

    /// <summary>PHONE COMPANION: serve the paired-phone PWA + turn API on the LAN. OFF by default — opening a
    /// port is an explicit choice (the tray's "Pair your phone…" flow turns it on).</summary>
    public bool EnableRemote { get; set; } = false;

    /// <summary>Phone companion HTTP port (text chat + the one-time cert download work here, pre-trust).</summary>
    public int RemotePort { get; set; } = 8377;

    /// <summary>Phone companion HTTPS port (self-signed LAN cert) — unlocks phone voice + notifications.</summary>
    public int RemoteHttpsPort { get; set; } = 8378;

    /// <summary>Paired devices JSON (name + token HASH only) — DPAPI-protected at rest like the API keys.</summary>
    public string RemotePairedDevices { get; set; } = "";

    /// <summary>Web Push VAPID PUBLIC key (base64url) — non-secret; ships to the phone's subscribe() call.</summary>
    public string VapidPublicKey { get; set; } = "";

    /// <summary>Web Push VAPID PRIVATE key — SECRET, DPAPI-protected. Generated once; never rotate (it would
    /// invalidate every phone's push subscription).</summary>
    public string VapidPrivateKey { get; set; } = "";

    /// <summary>Per-device push subscriptions JSON (endpoint + keys) — DPAPI-protected (endpoints are sensitive).</summary>
    public string RemotePushSubscriptions { get; set; } = "";

    // ── Phase A: WebRTC DataChannel remote transport ─────────────────────────

    /// <summary>
    /// WebRTC signaling relay WebSocket URL (e.g. "wss://relay.example.com").
    /// Empty (default) = WebRTC transport disabled; the app falls back to LAN-only mode.
    /// When set, the signaling client is started at startup and degrades silently on failure.
    /// </summary>
    public string RemoteSignalingUrl { get; set; } = "";

    /// <summary>
    /// Master kill-switch for the remote access feature (both LAN WebSocket + WebRTC DataChannel).
    /// ON by default — the companion server and signaling client are INERT until a URL/port is
    /// configured; this switch lets a user fully disable all remote-access code without clearing config.
    /// </summary>
    public bool EnableRemoteAccess { get; set; } = true;

    /// <summary>
    /// The pairing code for the WebRTC transport, persisted across restarts.
    /// Generated on first use (128-bit random, base32-encoded).  Display via RtcPairing.FormatCode.
    /// Non-secret relative to the derived keys — the relay never sees it — but kept in settings for
    /// persistence; the owner must consent to share it (QR/manual).
    /// </summary>
    public string RemotePairingCode { get; set; } = "";

    /// <summary>
    /// Optional TURN server(s) for the WebRTC transport.  JSON array of objects:
    /// [{"urls":"turn:server:port","username":"user","credential":"pass"}]
    /// Default empty — pure STUN (stun.l.google.com + stun.cloudflare.com) is used.
    /// </summary>
    public string RemoteRtcTurnServers { get; set; } = "";

    /// <summary>
    /// The public HTTPS URL where the phone PWA shell is hosted (e.g. "https://axon.pages.dev").
    /// When set AND <see cref="RemoteSignalingUrl"/> is also set, the pairing QR encodes:
    ///   https://&lt;hostedShell&gt;/#c=&lt;rtcCode&gt;&amp;s=&lt;wss-relay&gt;
    /// so scanning opens a real-HTTPS app (no cert workaround) that connects via WebRTC.
    /// Empty (default) → the QR stays the existing LAN flow (http://lan-ip/?code=...).
    /// Both URLs must be set for the WebRTC path; if either is absent the LAN QR is used unchanged.
    /// </summary>
    public string RemoteHostedShellUrl { get; set; } = "";

    /// <summary>
    /// CONVERSATION PERSISTENCE — write-through SQLite backing for the live conversation so a
    /// restart resumes where the session left off (the model literally gets the recent turns back,
    /// not just the episodic summary). $0, local-only SQLite.
    ///
    /// <para>When true: every turn is persisted to the <c>conversation</c> table in axon.db; on the
    /// NEXT startup the previous session's tail is rehydrated into the in-memory working set up to
    /// the existing 24-turn / 48k-char cap; the table is pruned to 5000 rows / 30 days on startup.
    /// The dual-channel invariant is preserved on rehydrate: untrusted turns are replayed only into
    /// the untrusted channel and never silently enter the privileged channel.</para>
    ///
    /// <para>When false: exact today's in-memory-only behavior — the backing tests for the rolling
    /// window, tool-pair invariant, and char-budget remain byte-identical.</para>
    /// </summary>
    public bool EnableConversationPersistence { get; set; } = true;

    // ── Persistence ────────────────────────────────────────────────────────

    /// <summary>
    /// Settings-file schema version. Defaults to 0 (NOT <see cref="CurrentSchemaVersion"/>) so an on-disk
    /// file written before this field existed — where the property is simply absent from the JSON — round-
    /// trips as 0, the same as an explicitly-old file, and is recognized as needing migration. <see cref="Save"/>
    /// always stamps the ON-DISK copy with <see cref="CurrentSchemaVersion"/>; <see cref="LoadWithStatus()"/>
    /// runs <see cref="Migrate"/> and bumps this to current whenever the loaded value is older.
    /// </summary>
    public int SchemaVersion { get; set; }

    /// <summary>
    /// The current settings schema version. Bump this and add a case to <see cref="Migrate"/> whenever a
    /// future change needs to adapt data written by an older version (e.g. a field is renamed/repurposed).
    /// </summary>
    internal const int CurrentSchemaVersion = 5;

    /// <summary>
    /// Schema migration hook: runs in <see cref="LoadWithStatus()"/> whenever an on-disk file's
    /// <see cref="SchemaVersion"/> is older than <see cref="CurrentSchemaVersion"/>, giving each future
    /// version bump ONE place to adapt old data forward. Mutates <paramref name="settings"/> in place;
    /// the caller bumps <see cref="SchemaVersion"/> to current afterward.
    /// </summary>
    private static void Migrate(AppSettings settings, int fromVersion)
    {
        switch (fromVersion)
        {
            case 0:
            case 1:
                // v2 (workstream C3a): proactive briefings flip ON by default — but ONLY for an install that
                // never made an explicit choice (a briefing time was never set) and has not already been
                // flipped once (the marker guards against a crash-mid-flow re-triggering it after the notice
                // already fired). A user who already set a time — even to something in the past — keeps their
                // config untouched. ProactiveConsentNoticePending queues the one-time "I can give you a
                // morning brief" notice App.xaml.cs shows on the very next launch.
                // "Never made an explicit choice" = the briefing time is empty OR still the literal default
                // "08:00" (a MISSING field in an old JSON deserializes to that class default, indistinguishable
                // from an untouched fresh one — both mean the user never set a time). A deliberately-chosen
                // non-default time is left untouched. v5 below reverts the flip to OFF (opt-in) but keeps the ask.
                if ((string.IsNullOrEmpty(settings.ProactiveBriefingTime) || settings.ProactiveBriefingTime == "08:00")
                    && !settings.ProactiveConsentNoticePending)
                {
                    settings.EnableProactive = true;
                    settings.ProactiveBriefingTime = "08:00";
                    settings.ProactiveConsentNoticePending = true;
                }
                break;
            default:
                break; // nothing to migrate yet
        }

        // v3 (W8): the viewer theme preference was a hud/ops bool (UseCinematicHudTheme); it is now the
        // tri-state BoardTheme string ("ops"|"hud"|"terminal", default "terminal"). Runs for EVERY
        // fromVersion below current (not gated to a switch case) because the bool has existed since schema
        // 2 — an existing install's explicit choice must survive the bump regardless of which older version
        // it last saved at. A file with no legacy value (truly absent — predates the bool, or already
        // migrated) leaves BoardTheme at its class default ("terminal"), exactly matching a fresh install.
        if (settings.LegacyUseCinematicHudTheme is bool wasHud)
        {
            settings.BoardTheme = wasHud ? "hud" : "ops";
            settings.LegacyUseCinematicHudTheme = null;
        }

        // v4 (W11 §12 hardening): fresh installs now default ActionWriteRoots to the user's personal folders
        // (Desktop/Documents/Downloads/Pictures/Music/Videos — App.xaml.cs roots block) instead of the whole
        // user profile + D:\. An EXISTING install must keep working exactly as before: if it never set
        // explicit roots (empty array — the old implicit "profile + D:\" default was in effect), write that
        // OLD effective default in NOW, so App.xaml.cs's new-default fallback (which only fires when
        // ActionWriteRoots is STILL empty) never narrows an existing install's granted roots without them
        // choosing to. Runs unconditionally (Migrate only runs for a file that ALREADY EXISTS on disk).
        if (settings.ActionWriteRoots.Length == 0)
        {
            settings.ActionWriteRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "D:\\",
            };
        }

        // v5 (W9): proactive becomes OPT-IN, not opt-out — the v2 block above (still present, unmodified, for
        // any file arriving from schema 0/1) silently flipped EnableProactive ON for an install that had never
        // configured a briefing time; that silent flip is exactly the surprise this workstream removes. Runs
        // unconditionally (like v3/v4 above) so it also catches an install that went through v2 in a PRIOR
        // upgrade and simply never touched Settings since. Detection is necessarily heuristic — a settings.json
        // load cannot distinguish "the v2 auto-flip did this" from "the user manually chose the exact default
        // time" — so this intentionally only reverts the EXACT untouched-default fingerprint the v2 flip (or a
        // truly fresh v0/v1 install) leaves behind: EnableProactive=true AND ProactiveBriefingTime still the
        // literal default "08:00". ANY deliberate choice — a different time, OR an explicit off (which the
        // Settings window / set_briefing_schedule "off" path both clear the time to "" for, per
        // SettingsWindow.xaml.cs OnSave) — never matches this and is left completely untouched. An install this
        // reverts is re-queued for the (now Yes/No, opt-in) one-time ask balloon rather than left silently off
        // forever, so discoverability is preserved without ever assuming consent.
        if (settings.EnableProactive && settings.ProactiveBriefingTime == "08:00")
        {
            settings.EnableProactive = false;
            settings.ProactiveConsentNoticePending = true;
        }
    }

    /// <summary>Prefix marking a base64-encoded, DPAPI-protected (CurrentUser) secret value.</summary>
    internal const string DpapiPrefix = "dpapi:";

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Axon",
        "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>The on-disk settings.json path (so the UI/log can show the user where their config lives).</summary>
    public static string SettingsFilePath => SettingsPath;

    public static AppSettings Load() => LoadWithStatus(SettingsPath).Settings;

    /// <summary>Loads settings from an explicit path. Used by Load() and tests. Backward-compatible (discards status).</summary>
    internal static AppSettings Load(string path) => LoadWithStatus(path).Settings;

    /// <summary>Loads from the default path, also reporting whether the file was corrupt + where it was backed up.</summary>
    public static LoadResult LoadWithStatus() => LoadWithStatus(SettingsPath);

    /// <summary>
    /// Loads settings from <paramref name="path"/>, distinguishing three outcomes so the app can RECOVER from a
    /// corrupt file instead of silently wiping the user's config:
    /// <list type="bullet">
    ///   <item>file missing / unreadable ⇒ defaults, <c>WasCorrupt=false</c> (a first run, not corruption);</item>
    ///   <item>present but UNPARSEABLE JSON ⇒ the bad file is backed up to <c>settings.corrupt-&lt;stamp&gt;.json</c>
    ///   and defaults are returned with <c>WasCorrupt=true</c> + the backup path;</item>
    ///   <item>valid ⇒ the deserialized settings (secrets decrypted), <c>WasCorrupt=false</c>.</item>
    /// </list>
    /// Only a <see cref="JsonException"/> (or a null deserialize) counts as corruption — a DPAPI
    /// <see cref="Unprotect"/> failure already fails closed to "" INSIDE Unprotect and must NEVER trigger a
    /// backup (that would destroy a valid file when run under a different Windows user).
    /// </summary>
    internal static LoadResult LoadWithStatus(string path)
    {
        string json;
        try
        {
            if (!File.Exists(path))
                return new LoadResult(new AppSettings(), WasCorrupt: false, BackupPath: null); // first run
            json = File.ReadAllText(path);
        }
        catch
        {
            // Could not even read the file (IO/permissions) — not corruption; fall back to defaults quietly.
            return new LoadResult(new AppSettings(), WasCorrupt: false, BackupPath: null);
        }

        AppSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
        }
        catch (JsonException)
        {
            settings = null; // malformed JSON
        }

        if (settings is null)
        {
            string? backup = TryBackupCorrupt(path);
            return new LoadResult(new AppSettings(), WasCorrupt: true, BackupPath: backup);
        }

        // Schema migration: an on-disk file older than CurrentSchemaVersion (including one written before
        // SchemaVersion existed, which parses as 0) is adapted forward through the single Migrate hook,
        // then stamped current so a re-Save doesn't re-run the same migration next time.
        if (settings.SchemaVersion < CurrentSchemaVersion)
        {
            Migrate(settings, settings.SchemaVersion);
            settings.SchemaVersion = CurrentSchemaVersion;
        }

        // Detect hand-edited PLAINTEXT secrets (non-empty, NOT dpapi:-prefixed) BEFORE we decrypt, so the app
        // can re-encrypt them at rest. Critically, a dpapi: blob that fails to decrypt is NOT plaintext, so it
        // does not set this flag — that's what stops a startup re-Save from wiping a foreign-user's recoverable
        // ciphertext with empty values.
        bool needsReencrypt =
            IsPlaintextSecret(settings.AnthropicApiKey) || IsPlaintextSecret(settings.ElevenLabsApiKey) ||
            IsPlaintextSecret(settings.AssemblyAiApiKey) || IsPlaintextSecret(settings.SpotifyRefreshToken) ||
            // RemoteRtcTurnServers can carry a TURN "credential" (password) inline in its JSON array — treat a
            // hand-edited plaintext value the same as the other four secret fields (re-encrypt at rest).
            IsPlaintextSecret(settings.RemoteRtcTurnServers);

        // Transparently decrypt any dpapi:-prefixed secret; plaintext is accepted as-is. Unprotect fails CLOSED
        // (returns "") on a foreign-user/corrupt ciphertext — it does NOT throw, so it never counts as corruption.
        settings.AnthropicApiKey = Unprotect(settings.AnthropicApiKey);
        settings.ElevenLabsApiKey = Unprotect(settings.ElevenLabsApiKey);
        settings.AssemblyAiApiKey = Unprotect(settings.AssemblyAiApiKey);
        settings.SpotifyRefreshToken = Unprotect(settings.SpotifyRefreshToken);
        settings.RemotePairedDevices = Unprotect(settings.RemotePairedDevices);
        settings.VapidPrivateKey = Unprotect(settings.VapidPrivateKey);
        settings.RemotePushSubscriptions = Unprotect(settings.RemotePushSubscriptions);
        settings.RemoteRtcTurnServers = Unprotect(settings.RemoteRtcTurnServers);
        return new LoadResult(settings, WasCorrupt: false, BackupPath: null, NeedsReencrypt: needsReencrypt);
    }

    /// <summary>A secret value that is present but NOT yet DPAPI-protected (hand-edited plaintext) — should be re-encrypted at rest.</summary>
    private static bool IsPlaintextSecret(string? stored) =>
        !string.IsNullOrEmpty(stored) && !stored.StartsWith(DpapiPrefix, StringComparison.Ordinal);

    /// <summary>Best-effort move of a corrupt settings file to a timestamped backup; never throws out of Load.</summary>
    private static string? TryBackupCorrupt(string path)
    {
        try
        {
            string backup = CorruptBackup.BackupPathFor(path, DateTime.UtcNow);
            try
            {
                File.Move(path, backup);
            }
            catch
            {
                // Move failed (cross-volume / locked) — copy then delete; if THAT fails, leave the file in place.
                File.Copy(path, backup, overwrite: true);
                try { File.Delete(path); } catch { /* leave the original; we still have the backup copy */ }
            }
            return backup;
        }
        catch
        {
            return null; // recovery is best-effort
        }
    }

    /// <summary>Persists settings; returns false if the write failed (disk full, read-only, locked, permissions).</summary>
    public bool Save() => Save(SettingsPath);

    /// <summary>Saves settings to an explicit path. Returns false on failure (logged). Used by Save() and tests.</summary>
    internal bool Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // Snapshot via MemberwiseClone so EVERY property — including any added later — persists, then
            // DPAPI-protect ONLY the secret fields on the clone; in-memory `this` stays plaintext.
            // (The previous hand-copied field list silently DROPPED newer settings on every save — the
            // recurring "wake word turned itself off" bug. Clone-then-protect can never drift.)
            var onDisk = (AppSettings)MemberwiseClone();
            onDisk.SchemaVersion = CurrentSchemaVersion;
            onDisk.AnthropicApiKey = Protect(AnthropicApiKey);
            onDisk.ElevenLabsApiKey = Protect(ElevenLabsApiKey);
            onDisk.AssemblyAiApiKey = Protect(AssemblyAiApiKey);
            onDisk.SpotifyRefreshToken = Protect(SpotifyRefreshToken);
            onDisk.RemotePairedDevices = Protect(RemotePairedDevices);
            onDisk.VapidPrivateKey = Protect(VapidPrivateKey);
            onDisk.RemotePushSubscriptions = Protect(RemotePushSubscriptions);
            onDisk.RemoteRtcTurnServers = Protect(RemoteRtcTurnServers);

            File.WriteAllText(path, JsonSerializer.Serialize(onDisk, JsonOpts));
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"[Settings] failed to save to {path}: {ex.Message}");
            return false;
        }
    }

    // ── DPAPI secret transform ───────────────────────────────────────────────

    /// <summary>
    /// DPAPI-protects (CurrentUser) a plaintext secret and returns "dpapi:" + base64.
    /// Empty/whitespace secrets are left as-is so absent keys stay readable in the JSON.
    /// </summary>
    private static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return plaintext;

        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var protectedBytes = ProtectedData.Protect(bytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return DpapiPrefix + Convert.ToBase64String(protectedBytes);
    }

    /// <summary>
    /// Decrypts a "dpapi:"-prefixed value back to plaintext. A value with no prefix is treated
    /// as a hand-edited plaintext secret and returned unchanged (it gets re-encrypted on next Save).
    /// </summary>
    private static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            return stored;

        try
        {
            var protectedBytes = Convert.FromBase64String(stored.Substring(DpapiPrefix.Length));
            var bytes = ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            // Corrupt/foreign-user ciphertext: fail closed to empty rather than leaking the prefix string.
            return "";
        }
    }

    // Convenience: which API to call for Claude
    public string ClaudeApiUrl =>
        !string.IsNullOrWhiteSpace(ClaudeProxyUrl)
            ? ClaudeProxyUrl
            : "https://api.anthropic.com/v1/messages";

    public string ElevenLabsApiUrl(string voiceId) =>
        !string.IsNullOrWhiteSpace(ElevenLabsProxyUrl)
            ? ElevenLabsProxyUrl
            : $"https://api.elevenlabs.io/v1/text-to-speech/{voiceId}";
}

/// <summary>
/// The outcome of <see cref="AppSettings.LoadWithStatus()"/>: the loaded (or default) settings, whether the
/// on-disk file was unparseable (and where it was backed up), and whether a hand-edited PLAINTEXT secret was
/// loaded that should be re-encrypted at rest. <see cref="NeedsReencrypt"/> is the gate the app uses to decide
/// whether to re-Save on startup: it is true ONLY when a non-empty, non-<c>dpapi:</c> secret was present on
/// disk — so a file whose secrets are DPAPI blobs that FAILED to decrypt (a different Windows user / a DPAPI
/// key reset, which fail-close to empty) is NEVER re-saved (that would silently overwrite the recoverable
/// ciphertext with empty values — permanent secret loss).
/// </summary>
public readonly record struct LoadResult(AppSettings Settings, bool WasCorrupt, string? BackupPath, bool NeedsReencrypt = false);
