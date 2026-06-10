using System.Collections.Generic;
using System.Linq;

namespace Axon.Mcp;

// ── McpCatalog ──────────────────────────────────────────────────────────────────
//
// A hand-curated, built-in list of known-good MCP servers the user browses INSIDE
// Settings → MCP → "Add from catalog". Picking one PRE-FILLS the add flow; one click
// plus the existing consent dialog completes it — no JSON hunting, no manual editing.
//
// EVERY entry below was VERIFIED against a canonical first-party source as of the date
// in its trailing comment (June 2026). Endpoints/packages I could not verify were dropped
// (recorded in the task report). When a vendor moved an endpoint (Atlassian /sse → /v1/mcp/authv2,
// Asana v1 → v2/mcp) the CURRENT one is used and the retired one noted.
//
// This is intentionally a plain C# list so it is trivial to extend: add an McpCatalogEntry,
// add the verification URL in a comment, and the well-formedness test enforces the invariants
// (unique names, valid transport combos, non-empty blurbs, a docs link).

/// <summary>How a catalog server is authenticated, which drives the add flow's UX.</summary>
public enum McpAuthKind
{
    /// <summary>No credentials needed — connect and go (the keyless "try MCP in 30 seconds" path).</summary>
    None,

    /// <summary>
    /// Remote OAuth 2.1 with dynamic client registration: Axon opens the system browser, the user
    /// signs in, a loopback listener collects the code. No app registration by the user.
    /// </summary>
    OAuth,

    /// <summary>
    /// Remote OAuth where the PROVIDER does NOT support dynamic client registration, so the user must
    /// bring their OWN OAuth client id (+ optional secret) from the provider's developer console
    /// (e.g. Google Workspace, Asana V2). Surfaced with an honest credentials note.
    /// </summary>
    OAuthClientId,

    /// <summary>
    /// An API key / token the user pastes into a labelled field that lands in a header (remote) or an
    /// env var (stdio). No browser flow.
    /// </summary>
    ApiKey,
}

/// <summary>
/// One curated catalog server. Transport is prefilled as EITHER a remote (Url + Headers) OR a stdio
/// launch (Command + Args + Env). The add flow turns this into an <see cref="McpServerEntry"/> and runs
/// the same consent dialog as a hand-pasted snippet.
/// </summary>
public sealed record McpCatalogEntry
{
    /// <summary>Stable, file-safe server name written to mcp.json (letters/digits/-/_/. only, ≤64 chars).</summary>
    public required string Name { get; init; }

    /// <summary>Human title shown in the catalog card (may contain spaces/caps).</summary>
    public required string Title { get; init; }

    /// <summary>One-line "what Axon gains" blurb. Never empty.</summary>
    public required string Blurb { get; init; }

    /// <summary>A docs/landing URL the user can open to learn more. Never empty.</summary>
    public required string DocsUrl { get; init; }

    public required McpAuthKind AuthKind { get; init; }

    // ── Transport: remote (Url set) OR stdio (Command set). Exactly one. ──
    public string? Url { get; init; }
    public IReadOnlyList<string> Args { get; init; } = System.Array.Empty<string>();
    public string? Command { get; init; }

    /// <summary>
    /// For ApiKey remote servers: the header name the key goes into (e.g. "Authorization").
    /// For ApiKey stdio servers whose key goes into a HEADER (rare): the header name.
    /// When <see cref="ApiKeyEnvVar"/> is set for a stdio entry, this field is ignored.
    /// </summary>
    public string? ApiKeyField { get; init; }

    /// <summary>The label shown above the API-key input (e.g. "Stripe restricted API key").</summary>
    public string? ApiKeyLabel { get; init; }

    /// <summary>
    /// For ApiKey remote servers whose header value is templated (e.g. "Bearer {key}"); {key} is replaced
    /// with the pasted value. Null ⇒ the raw key is the header/env value.
    /// </summary>
    public string? ApiKeyTemplate { get; init; }

    /// <summary>
    /// For ApiKey stdio entries: the environment-variable name into which the prompted secret is placed
    /// (e.g. "RESEND_API_KEY", "BRAVE_API_KEY"). When set, the key lands in the server entry's Env map
    /// instead of a header, and <see cref="ApiKeyField"/> / <see cref="ApiKeyTemplate"/> are ignored.
    /// </summary>
    public string? ApiKeyEnvVar { get; init; }

    /// <summary>
    /// For HTTP entries that need a user-supplied base address (e.g. Home Assistant): the prompt label
    /// shown in the add-time dialog (e.g. "Your Home Assistant address (e.g. http://homeassistant.local:8123)").
    /// When set, the user is asked for a URL before the entry is added.
    /// </summary>
    public string? UrlPrompt { get; init; }

    /// <summary>
    /// URL template used when <see cref="UrlPrompt"/> is set. The literal <c>{host}</c> token is replaced
    /// with the user-supplied value after stripping a trailing slash (e.g. "http://homeassistant.local:8123").
    /// Example: <c>"{host}/api/mcp/"</c> → <c>"http://homeassistant.local:8123/api/mcp/"</c>.
    /// When null and <see cref="UrlPrompt"/> is set, the user-supplied value is used verbatim.
    /// </summary>
    public string? UrlTemplate { get; init; }

    /// <summary>
    /// For ApiKey remote servers where the API key must be embedded in the URL itself (query-param style,
    /// e.g. Tavily). The literal <c>{key}</c> token is replaced with the pasted API key to produce the
    /// final request URL. When set, <see cref="ApiKeyField"/> / <see cref="ApiKeyTemplate"/> are ignored
    /// and no Authorization header is added.
    /// Example: <c>"https://mcp.tavily.com/mcp/?tavilyApiKey={key}"</c>.
    /// </summary>
    public string? ApiKeyUrlTemplate { get; init; }

    /// <summary>
    /// For stdio servers that do their OWN browser OAuth in the child process (e.g. the community Google
    /// Workspace server): the env-var name the user's Google Cloud "Desktop app" OAuth CLIENT ID lands in
    /// (e.g. "GOOGLE_OAUTH_CLIENT_ID"). When set together with <see cref="OAuthClientSecretEnvVar"/>, the add
    /// flow prompts for a (non-secret) Client ID and a secret Client secret and writes BOTH into the server
    /// entry's Env map. The McpServerEntry AuthKind stays None — the SERVER performs the browser flow itself,
    /// so Axon must NOT wire the SDK's OAuth path.
    /// </summary>
    public string? OAuthClientIdEnvVar { get; init; }

    /// <summary>
    /// Companion to <see cref="OAuthClientIdEnvVar"/>: the env-var name the user's OAuth CLIENT SECRET lands in
    /// (e.g. "GOOGLE_OAUTH_CLIENT_SECRET"). Treated as a secret in the add flow's prompt.
    /// </summary>
    public string? OAuthClientSecretEnvVar { get; init; }

    /// <summary>
    /// Always-applied environment variables merged into a stdio server's Env map regardless of user input
    /// (e.g. OAUTHLIB_INSECURE_TRANSPORT=1 to enable the community Workspace server's localhost OAuth callback).
    /// Never contains secrets. Defaults to empty.
    /// </summary>
    public IReadOnlyDictionary<string, string> StaticEnv { get; init; } =
        new Dictionary<string, string>(System.StringComparer.Ordinal);

    /// <summary>
    /// An honest, plain-language note about what the user must do for auth (shown in the card). Used for
    /// the "community / bring your own Google OAuth credentials" disclosures.
    /// </summary>
    public string? AuthNote { get; init; }

    /// <summary>
    /// A short tag shown as a badge ("official", "community", "demo/test"). Drives honest provenance labels.
    /// </summary>
    public required string Provenance { get; init; }

    /// <summary>
    /// True for the remote transports (Url set, ApiKeyUrlTemplate set, or UrlTemplate set for user-supplied
    /// base-URL entries); false for stdio (Command set).
    /// </summary>
    public bool IsRemote => !string.IsNullOrWhiteSpace(Url)
        || !string.IsNullOrWhiteSpace(ApiKeyUrlTemplate)
        || !string.IsNullOrWhiteSpace(UrlTemplate);
}

/// <summary>The built-in catalog. All entries verified against first-party sources (see file header + per-entry comments).</summary>
public static class McpCatalog
{
    /// <summary>The full curated list, in display order (no-auth utilities first so a keyless user can start immediately).</summary>
    public static IReadOnlyList<McpCatalogEntry> Entries { get; } = Build();

    private static IReadOnlyList<McpCatalogEntry> Build()
    {
        var list = new List<McpCatalogEntry>
        {
            // ── No-auth local utilities (try MCP in 30 seconds; need only Node on PATH) ──

            // Verified: https://www.npmjs.com/package/@modelcontextprotocol/server-everything (HTTP 200, v2026.1.26) — 2026-06-09
            // Reference repo: https://github.com/modelcontextprotocol/servers
            new()
            {
                Name = "everything",
                Title = "Everything (demo / test)",
                Blurb = "A reference server with sample tools, prompts, and resources — the fastest way to see MCP work end to end.",
                DocsUrl = "https://github.com/modelcontextprotocol/servers/tree/main/src/everything",
                AuthKind = McpAuthKind.None,
                Command = "npx",
                Args = new[] { "-y", "@modelcontextprotocol/server-everything" },
                Provenance = "demo/test",
            },

            // Verified: https://registry.npmjs.org/@modelcontextprotocol/server-sequential-thinking/latest (HTTP 200; the
            // README's "sequentialthinking" is the FOLDER name — the npm package keeps the hyphen) — 2026-06-09
            new()
            {
                Name = "sequential-thinking",
                Title = "Sequential Thinking",
                Blurb = "Lets Axon break a hard problem into explicit, revisable reasoning steps. No account needed.",
                DocsUrl = "https://github.com/modelcontextprotocol/servers/tree/main/src/sequentialthinking",
                AuthKind = McpAuthKind.None,
                Command = "npx",
                Args = new[] { "-y", "@modelcontextprotocol/server-sequential-thinking" },
                Provenance = "official",
            },

            // Verified: https://registry.npmjs.org/@modelcontextprotocol/server-memory/latest (HTTP 200, v2026.1.26) — 2026-06-09
            new()
            {
                Name = "memory",
                Title = "Memory (knowledge graph)",
                Blurb = "A local knowledge graph Axon can write facts to and recall later. Stored on this PC, no account needed.",
                DocsUrl = "https://github.com/modelcontextprotocol/servers/tree/main/src/memory",
                AuthKind = McpAuthKind.None,
                Command = "npx",
                Args = new[] { "-y", "@modelcontextprotocol/server-memory" },
                Provenance = "official",
            },

            // ── Remote OAuth (dynamic client registration; browser sign-in, no app setup) ──

            // NOTE (live-verified failure, 2026-06-09): GitHub's hosted MCP endpoint does NOT support OAuth
            // dynamic client registration, so a third-party host like Axon cannot run the browser sign-in
            // flow against it (SDK: "Authorization server does not support dynamic client registration").
            // The working, first-party-documented path is a personal access token — the "github" ApiKey
            // entry below. Do not re-add an OAuth GitHub entry unless GitHub ships DCR support.

            // Verified: https://developers.notion.com/docs/mcp + https://www.notion.com/blog/notions-hosted-mcp-server-an-inside-look
            // (hosted at https://mcp.notion.com/mcp, Streamable HTTP, OAuth) — 2026-06-09
            new()
            {
                Name = "notion",
                Title = "Notion",
                Blurb = "Search, read, and update your Notion pages and databases. Signs you in through Notion in your browser.",
                DocsUrl = "https://developers.notion.com/docs/mcp",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://mcp.notion.com/mcp",
                Provenance = "official",
            },

            // Verified: https://linear.app/docs/mcp ("OAuth 2.1 with dynamic client registration at https://mcp.linear.app/mcp") — 2026-06-09
            new()
            {
                Name = "linear",
                Title = "Linear",
                Blurb = "Create and triage Linear issues, check your cycle, and update project status. Browser sign-in.",
                DocsUrl = "https://linear.app/docs/mcp",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://mcp.linear.app/mcp",
                Provenance = "official",
            },

            // Verified: https://mcp.sentry.dev (docs.sentry.io/product/sentry-mcp 301→mcp.sentry.dev; endpoint /mcp,
            // OAuth) + https://github.com/getsentry/sentry-mcp — 2026-06-09
            new()
            {
                Name = "sentry",
                Title = "Sentry",
                Blurb = "Pull up your latest errors and issues and ask Axon what's breaking. Browser sign-in.",
                DocsUrl = "https://mcp.sentry.dev",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://mcp.sentry.dev/mcp",
                Provenance = "official",
            },

            // Verified: https://developers.cloudflare.com/agents/model-context-protocol/mcp-servers-for-cloudflare/
            // (bindings server https://bindings.mcp.cloudflare.com/mcp, OAuth) — 2026-06-09
            new()
            {
                Name = "cloudflare-bindings",
                Title = "Cloudflare (Workers bindings)",
                Blurb = "Manage your Cloudflare Workers, KV, R2, and D1 resources. Browser sign-in via Cloudflare.",
                DocsUrl = "https://developers.cloudflare.com/agents/model-context-protocol/mcp-servers-for-cloudflare/",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://bindings.mcp.cloudflare.com/mcp",
                Provenance = "official",
            },

            // Verified: live probe — POST initialize to https://docs.mcp.cloudflare.com/mcp returned HTTP 200 with NO auth
            // header (public docs search); listed on the Cloudflare MCP servers page — 2026-06-09
            new()
            {
                Name = "cloudflare-docs",
                Title = "Cloudflare Docs (no sign-in)",
                Blurb = "Search Cloudflare's documentation for up-to-date reference answers. Public, no account needed.",
                DocsUrl = "https://developers.cloudflare.com/agents/model-context-protocol/mcp-servers-for-cloudflare/",
                AuthKind = McpAuthKind.None,
                Url = "https://docs.mcp.cloudflare.com/mcp",
                Provenance = "official",
            },

            // Verified: https://support.atlassian.com/.../getting-started-with-the-atlassian-remote-mcp-server/
            // (CURRENT endpoint https://mcp.atlassian.com/v1/mcp/authv2 — the old /v1/sse retires 2026-06-30; OAuth 2.1 + DCR) — 2026-06-09
            new()
            {
                Name = "atlassian",
                Title = "Atlassian (Jira & Confluence)",
                Blurb = "Work with Jira issues and Confluence pages by voice. Browser sign-in via Atlassian.",
                DocsUrl = "https://support.atlassian.com/rovo/docs/getting-started-with-the-atlassian-remote-mcp-server/",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://mcp.atlassian.com/v1/mcp/authv2",
                Provenance = "official",
            },

            // Verified: https://mcp.paypal.com/http production endpoint (Streamable HTTP) per https://docs.paypal.ai/developer/tools/ai/mcp-quickstart
            // (OAuth via PayPal client credentials) — 2026-06-09
            new()
            {
                Name = "paypal",
                Title = "PayPal",
                Blurb = "Create invoices, check orders, and manage payments through PayPal. Browser sign-in.",
                DocsUrl = "https://docs.paypal.ai/developer/tools/ai/mcp-quickstart",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://mcp.paypal.com/http",
                Provenance = "official",
            },

            // Verified: https://developer.squareup.com/docs/mcp (remote https://mcp.squareup.com/sse, OAuth; still SSE in beta) — 2026-06-09
            new()
            {
                Name = "square",
                Title = "Square",
                Blurb = "Reach the Square platform — customers, orders, items, and payments. Browser sign-in. (Beta)",
                DocsUrl = "https://developer.squareup.com/docs/mcp",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://mcp.squareup.com/sse",
                Provenance = "official",
            },

            // ── Remote OAuth requiring the user's OWN client id (no dynamic registration) ──

            // Verified: https://developer.squareup... no; this is Asana — https://developers.asana.com/docs/using-asanas-mcp-server
            // (V2 https://mcp.asana.com/v2/mcp, Streamable HTTP, OAuth; "Dynamic client registration is NOT supported" — user
            // pre-registers an MCP app in the Asana developer console; V1 /sse shuts down 2026-05-11) — 2026-06-09
            new()
            {
                Name = "asana",
                Title = "Asana",
                Blurb = "Manage your Asana tasks, projects, and portfolios by voice.",
                DocsUrl = "https://developers.asana.com/docs/using-asanas-mcp-server",
                AuthKind = McpAuthKind.OAuthClientId,
                Url = "https://mcp.asana.com/v2/mcp",
                AuthNote = "Asana does not auto-register apps. Create an MCP app in the Asana developer console and paste its client ID below; Axon opens Asana in your browser to finish sign-in.",
                Provenance = "official",
            },

            // GROUND TRUTH — WHY GOOGLE'S OWN HOSTED SERVERS WERE REMOVED (live-probed 2026-06-09, GET each endpoint):
            //   gmailmcp/mcp     -> 404 (no endpoint)   gmailmcp/mcp/v1     -> 405 (endpoint EXISTS)
            //   calendarmcp/mcp  -> 405 (endpoint EXISTS) calendarmcp/mcp/v1 -> 405 (endpoint EXISTS)
            // Both of Google's hosted "/mcp/v1" Developer-Preview endpoints declare a ROOT resource ("/mcp",
            // no v1) in their RFC 9728 protected-resource metadata. ModelContextProtocol.Core 1.4.0's strict
            // confused-deputy check then rejects every connection ("Resource URI in metadata (.../mcp) does not
            // match the expected URI (.../mcp/v1)"; Gmail additionally 404s at the bare /mcp). There is NO URL
            // where the endpoint exists AND the metadata self-matches — an ecosystem bug we cannot fix from our
            // side. The old `google-gmail` and `google-calendar` catalog entries (and their two URL-guard tests)
            // were therefore REMOVED. The reliable Google path is the community Workspace server BELOW, which
            // runs locally, uses the user's OWN Google Cloud OAuth client, and calls the normal Google APIs.

            // ── Community Google Workspace server (the reliable Google path; replaces Google's broken hosted servers) ──
            //
            // Server:  taylorwilsdon/google_workspace_mcp  (PyPI: workspace-mcp; runs via uvx)
            //   repo   https://github.com/taylorwilsdon/google_workspace_mcp
            //   pypi   https://pypi.org/project/workspace-mcp/  → latest stable 1.21.1 (verified via
            //          https://pypi.org/pypi/workspace-mcp/json, info.version == "1.21.1", 2026-06-09)
            //   PIN    the version (an abandoned same-name PyPI package exists); "--tool-tier core" ≈ 30 tools.
            // Auth:    the user's OWN Google Cloud "Desktop app" OAuth client via env vars confirmed from the
            //          README (https://github.com/taylorwilsdon/google_workspace_mcp, 2026-06-09):
            //            GOOGLE_OAUTH_CLIENT_ID, GOOGLE_OAUTH_CLIENT_SECRET, and the static
            //            OAUTHLIB_INSECURE_TRANSPORT=1 (enables the http://localhost OAuth callback).
            //          The SERVER performs its own browser OAuth and caches the token (encrypted) under
            //          %USERPROFILE%\.google_workspace_mcp\credentials\ — so the McpServerEntry AuthKind stays
            //          None and Axon does NOT wire the SDK OAuth path; the creds reach the child via Env.
            new()
            {
                Name = "google-workspace",
                Title = "Google (Gmail + Calendar + Drive)",
                Blurb = "Gmail, Calendar, Drive, Docs and Sheets by voice, using your own Google sign-in. The reliable Google path (Google's own hosted servers are preview-only and currently broken).",
                DocsUrl = "https://github.com/taylorwilsdon/google_workspace_mcp",
                AuthKind = McpAuthKind.None,   // the SERVER does its own browser OAuth; creds go via Env, not the SDK path
                Command = "uvx",
                Args = new[] { "workspace-mcp==1.21.1", "--tool-tier", "core" },
                OAuthClientIdEnvVar = "GOOGLE_OAUTH_CLIENT_ID",
                OAuthClientSecretEnvVar = "GOOGLE_OAUTH_CLIENT_SECRET",
                StaticEnv = new Dictionary<string, string>(System.StringComparer.Ordinal)
                {
                    ["OAUTHLIB_INSECURE_TRANSPORT"] = "1",
                },
                AuthNote = "In Google Cloud Console: enable the Gmail API + Google Calendar API + Google Drive API; configure the OAuth consent screen (External, add yourself as a Test user); create an OAuth client of type DESKTOP APP; paste its Client ID and Client secret here. First use opens your browser to approve. Needs the 'uv' runtime (the catalog will prompt to install it).",
                Provenance = "community",
            },

            // ── API-key servers (paste a token; no browser flow) ──

            // Verified: https://docs.stripe.com/mcp (remote https://mcp.stripe.com, Authorization: Bearer <key>; OAuth also
            // supported but the keyed path is the simplest for a single user — Stripe recommends a RESTRICTED key) — 2026-06-09
            new()
            {
                Name = "stripe",
                Title = "Stripe",
                Blurb = "Look up customers, payments, and invoices in your Stripe account.",
                DocsUrl = "https://docs.stripe.com/mcp",
                AuthKind = McpAuthKind.ApiKey,
                Url = "https://mcp.stripe.com",
                ApiKeyField = "Authorization",
                ApiKeyTemplate = "Bearer {key}",
                ApiKeyLabel = "Stripe restricted API key (rk_...)",
                AuthNote = "Use a restricted API key (Stripe Dashboard → Developers → API keys), never your secret key.",
                Provenance = "official",
            },

            // Verified: https://github.com/github/github-mcp-server — the REMOTE endpoint accepts a GitHub Personal Access
            // Token via "Authorization: Bearer <PAT>". This is THE GitHub entry: browser OAuth is impossible from a
            // third-party host (GitHub's authorization server has no dynamic client registration — live-verified failure
            // 2026-06-09), and there is NO official @github npm wrapper (that path is Docker/Go-binary only).
            new()
            {
                Name = "github",
                Title = "GitHub",
                Blurb = "Read and manage your repos, issues, and pull requests by voice. Uses a personal access token (GitHub does not allow browser sign-in from third-party apps).",
                DocsUrl = "https://github.com/github/github-mcp-server",
                AuthKind = McpAuthKind.ApiKey,
                Url = "https://api.githubcopilot.com/mcp/",
                ApiKeyField = "Authorization",
                ApiKeyTemplate = "Bearer {key}",
                ApiKeyLabel = "GitHub personal access token (ghp_...)",
                AuthNote = "Create a fine-scoped token at github.com/settings/tokens. Used as a bearer header against GitHub's hosted MCP server.",
                Provenance = "official",
            },

            // ── EXTRAORDINARY tier: browser automation, spreadsheets, email, smart home, search ──

            // Verified: https://playwright.dev/docs/getting-started-mcp (HTTP 200; official Microsoft MCP server;
            // @playwright/mcp@latest; --isolated flag runs a fresh browser profile per session) — 2026-06-09
            new()
            {
                Name = "playwright",
                Title = "Browser Control (Playwright)",
                Blurb = "Drive a real browser by voice: open sites, fill forms, click through multi-step flows. Every action needs your approval.",
                DocsUrl = "https://playwright.dev/docs/getting-started-mcp",
                AuthKind = McpAuthKind.None,
                Command = "npx",
                Args = new[] { "-y", "@playwright/mcp@latest", "--isolated" },
                AuthNote = "Microsoft's official browser-automation server. First run downloads browser binaries (a few hundred MB). Runs an isolated profile; Axon confirms every page action.",
                Provenance = "official",
            },

            // Verified: https://github.com/haris-musa/excel-mcp-server (uvx excel-mcp-server stdio; PyPI package;
            // no API key required; operates on workbook file paths) — 2026-06-09
            new()
            {
                Name = "excel",
                Title = "Excel Spreadsheets",
                Blurb = "Read and edit .xlsx spreadsheets by voice: cells, formulas, charts, pivot tables. No Microsoft Excel needed.",
                DocsUrl = "https://github.com/haris-musa/excel-mcp-server",
                AuthKind = McpAuthKind.None,
                Command = "uvx",
                Args = new[] { "excel-mcp-server", "stdio" },
                AuthNote = "Operates on workbook file paths you speak or paste. Writes ask for confirmation.",
                Provenance = "community",
            },

            // Verified: https://github.com/resend/mcp-send-email (npx resend-mcp; RESEND_API_KEY env var;
            // free tier 3,000 emails/month; official Resend package) — 2026-06-09
            new()
            {
                Name = "resend",
                Title = "Send Email (Resend)",
                Blurb = "Send real email by voice: no Google sign-in needed. Free tier: 3,000 emails a month.",
                DocsUrl = "https://github.com/resend/mcp-send-email",
                AuthKind = McpAuthKind.ApiKey,
                Command = "npx",
                Args = new[] { "-y", "resend-mcp" },
                ApiKeyEnvVar = "RESEND_API_KEY",
                ApiKeyLabel = "Resend API key (re_...)",
                AuthNote = "Get a free key at resend.com. Sending from your own domain requires one-time domain verification there. Every send asks for confirmation.",
                Provenance = "official",
            },

            // Verified: https://www.home-assistant.io/integrations/mcp_server/ (HTTP transport at {ha-base}/api/mcp/;
            // long-lived access token in Authorization header; requires HA 2025.2+ with MCP Server integration enabled;
            // user supplies their own HA address — UrlTemplate substituted at add-time) — 2026-06-09
            new()
            {
                Name = "home-assistant",
                Title = "Home Assistant (Smart Home)",
                Blurb = "Lights, locks, thermostats and scenes by voice through your Home Assistant.",
                DocsUrl = "https://www.home-assistant.io/integrations/mcp_server/",
                AuthKind = McpAuthKind.ApiKey,
                // No static Url: resolved at add-time via UrlPrompt + UrlTemplate.
                UrlPrompt = "Your Home Assistant address (e.g. http://homeassistant.local:8123)",
                UrlTemplate = "{host}/api/mcp/",
                ApiKeyField = "Authorization",
                ApiKeyTemplate = "Bearer {key}",
                ApiKeyLabel = "Long-lived access token (HA profile -> Security)",
                AuthNote = "Requires a running Home Assistant (2025.2+) with the MCP Server integration enabled. Device actions ask for confirmation.",
                Provenance = "official",
            },

            // Verified: https://github.com/tavily-ai/tavily-mcp (HTTP; key-in-URL pattern via query param;
            // free tier 1,000 searches/month; official Tavily server) — 2026-06-09
            // The URL embeds the key directly as a query parameter: https://mcp.tavily.com/mcp/?tavilyApiKey=<key>
            // ApiKeyUrlTemplate substitutes {key} at add-time to produce the final URL.
            new()
            {
                Name = "tavily",
                Title = "Tavily Web Search",
                Blurb = "Sharper web search plus page extraction and site crawling. Free tier: 1,000 searches a month.",
                DocsUrl = "https://github.com/tavily-ai/tavily-mcp",
                AuthKind = McpAuthKind.ApiKey,
                // Key embedded in URL as query param — ApiKeyUrlTemplate resolves at add-time.
                ApiKeyUrlTemplate = "https://mcp.tavily.com/mcp/?tavilyApiKey={key}",
                ApiKeyLabel = "Tavily API key (tvly-...)",
                AuthNote = "Get a free key at tavily.com.",
                Provenance = "official",
            },

            // Verified: https://github.com/elevenlabs/elevenlabs-mcp (uvx elevenlabs-mcp; ELEVENLABS_API_KEY env var;
            // official ElevenLabs package) — 2026-06-09
            new()
            {
                Name = "elevenlabs",
                Title = "ElevenLabs Voice Tools",
                Blurb = "Generate speech in any voice, transcribe audio, design sound effects.",
                DocsUrl = "https://github.com/elevenlabs/elevenlabs-mcp",
                AuthKind = McpAuthKind.ApiKey,
                Command = "uvx",
                Args = new[] { "elevenlabs-mcp" },
                ApiKeyEnvVar = "ELEVENLABS_API_KEY",
                ApiKeyLabel = "ElevenLabs API key",
                AuthNote = "Voice cloning and agent tools ask for confirmation: cloned voices are an impersonation risk.",
                Provenance = "official",
            },

            // ── STRONG tier ──

            // Verified: https://github.com/upstash/context7 (npx @upstash/context7-mcp; keyless;
            // version-specific library docs; official Upstash package) — 2026-06-09
            new()
            {
                Name = "context7",
                Title = "Library Docs (Context7)",
                Blurb = "Up-to-date, version-specific documentation for thousands of programming libraries.",
                DocsUrl = "https://github.com/upstash/context7",
                AuthKind = McpAuthKind.None,
                Command = "npx",
                Args = new[] { "-y", "@upstash/context7-mcp" },
                Provenance = "official",
            },

            // Verified: https://github.com/brave/brave-search-mcp-server (npx @brave/brave-search-mcp-server --transport stdio;
            // BRAVE_API_KEY env var; official Brave package; --transport stdio required for stdio mode) — 2026-06-09
            new()
            {
                Name = "brave-search",
                Title = "Brave Search",
                Blurb = "Privacy-friendly web, news, image and local search.",
                DocsUrl = "https://github.com/brave/brave-search-mcp-server",
                AuthKind = McpAuthKind.ApiKey,
                Command = "npx",
                Args = new[] { "-y", "@brave/brave-search-mcp-server", "--transport", "stdio" },
                ApiKeyEnvVar = "BRAVE_API_KEY",
                ApiKeyLabel = "Brave Search API key",
                Provenance = "official",
            },

            // Verified: https://github.com/exa-labs/exa-mcp-server (npx exa-mcp-server; EXA_API_KEY env var;
            // free tier 1,000 requests/month; official Exa package) — 2026-06-09
            new()
            {
                Name = "exa",
                Title = "Exa Search",
                Blurb = "Research-grade web search built for AI: strong on multi-step questions. Free tier: 1,000 requests a month.",
                DocsUrl = "https://github.com/exa-labs/exa-mcp-server",
                AuthKind = McpAuthKind.ApiKey,
                Command = "npx",
                Args = new[] { "-y", "exa-mcp-server" },
                ApiKeyEnvVar = "EXA_API_KEY",
                ApiKeyLabel = "Exa API key",
                Provenance = "official",
            },

            // Verified: https://github.com/neondatabase-labs/mcp-server-neon (remote https://mcp.neon.tech/mcp;
            // OAuth 2.1 with DCR confirmed via GitHub README; browser sign-in; no key needed;
            // docs: https://neon.com/docs/ai/neon-mcp-server — HTTP 200 verified 2026-06-09) — 2026-06-09
            new()
            {
                Name = "neon",
                Title = "Neon Postgres",
                Blurb = "Query and manage your Neon Postgres databases. Signs you in through Neon in your browser.",
                DocsUrl = "https://neon.com/docs/ai/neon-mcp-server",
                AuthKind = McpAuthKind.OAuth,
                Url = "https://mcp.neon.tech/mcp",
                Provenance = "official",
            },

            // Verified: https://github.com/cablate/mcp-google-map (npx @cablate/mcp-google-map --stdio;
            // GOOGLE_MAPS_API_KEY env var; community server — official Google Maps MCP was archived;
            // README confirms --stdio flag and GOOGLE_MAPS_API_KEY env var) — 2026-06-09
            new()
            {
                Name = "google-maps",
                Title = "Google Maps",
                Blurb = "Places, directions, travel times and trip planning by voice.",
                DocsUrl = "https://github.com/cablate/mcp-google-map",
                AuthKind = McpAuthKind.ApiKey,
                Command = "npx",
                Args = new[] { "-y", "@cablate/mcp-google-map", "--stdio" },
                ApiKeyEnvVar = "GOOGLE_MAPS_API_KEY",
                ApiKeyLabel = "Google Maps API key",
                AuthNote = "Needs a Google Maps API key ($200/month free credit). Community server: the official one was archived.",
                Provenance = "community",
            },

            // Verified: https://replicate.com/docs/reference/mcp (remote mcp.replicate.com uses web-based key
            // provisioning, not standard DCR OAuth; local npx path with REPLICATE_API_TOKEN env var is the
            // implementable path for Axon — confirmed via docs 2026-06-09)
            new()
            {
                Name = "replicate",
                Title = "Image Generation (Replicate)",
                Blurb = "Generate images, video and audio with thousands of AI models.",
                DocsUrl = "https://replicate.com/docs/reference/mcp",
                AuthKind = McpAuthKind.ApiKey,
                Command = "npx",
                Args = new[] { "-y", "replicate-mcp" },
                ApiKeyEnvVar = "REPLICATE_API_TOKEN",
                ApiKeyLabel = "Replicate API token (r8_...)",
                Provenance = "official",
            },

            // ── MCP Apps (SEP-1865) — servers that ship an interactive HTML UI ──
            //
            // These are the ONLY two published, zero-key, npx-runnable servers (as of 2026-06-10) whose
            // tools/list response carries _meta.ui.resourceUri pointing at a text/html;profile=mcp-app
            // resource — the exact contract Axon's McpAppsBridge (V4 host, SEP-1865) reads.  Both are
            // first-party Anthropic packages maintained by the core MCP team.  Probe-validated locally:
            //   server-map v1.7.4          tool "show-map"        ui://cesium-map/mcp-app.html  (324549 chars)
            //   server-system-monitor v1.7.4  tool "get-system-info"  ui://system-monitor/mcp-app.html (527113 chars)

            // Verified: https://www.npmjs.com/package/@modelcontextprotocol/server-map (v1.7.4, MIT, published
            // 2026-06-05 by ochafik-ant@anthropic.com). Probe: initialize + tools/list + resources/read all
            // passed; show-map _meta.ui.resourceUri = "ui://cesium-map/mcp-app.html"; 324 KB HTML confirmed.
            new()
            {
                Name = "map",
                Title = "Interactive Map (CesiumJS 3D Globe)",
                Blurb = "Geocode a place by voice, then see it on a live 3D globe you can rotate and zoom — the first demo of Axon's MCP Apps canvas. No API key needed.",
                DocsUrl = "https://github.com/modelcontextprotocol/ext-apps/tree/main/examples/map-server",
                AuthKind = McpAuthKind.None,
                Command = "npx",
                Args = new[] { "-y", "@modelcontextprotocol/server-map", "--stdio" },
                AuthNote = "Official Anthropic example server (MCP Apps / SEP-1865). Ships an interactive HTML app — Axon renders it on the canvas after the tool runs. No account or API key required.",
                Provenance = "official",
            },

            // Verified: https://www.npmjs.com/package/@modelcontextprotocol/server-system-monitor (v1.7.4, MIT,
            // published 2026-06-05 by ochafik-ant@anthropic.com). Probe: initialize + tools/list + resources/read
            // all passed; get-system-info _meta.ui.resourceUri = "ui://system-monitor/mcp-app.html"; 527 KB HTML
            // confirmed (Chart.js stacked-area CPU chart + memory gauge, refreshes every 2 s).
            new()
            {
                Name = "system-monitor",
                Title = "System Monitor Dashboard (MCP Apps)",
                Blurb = "Ask Axon to check your PC's CPU and memory, then watch a live dashboard pop up on the canvas — per-core stacked area chart + memory gauge, refreshing every 2 seconds. No API key needed.",
                DocsUrl = "https://github.com/modelcontextprotocol/ext-apps/tree/main/examples/system-monitor-server",
                AuthKind = McpAuthKind.None,
                Command = "npx",
                Args = new[] { "-y", "@modelcontextprotocol/server-system-monitor", "--stdio" },
                AuthNote = "Official Anthropic example server (MCP Apps / SEP-1865). Ships an interactive HTML app — Axon renders it on the canvas. No account or API key required.",
                Provenance = "official",
            },

            // ──────────────────────────────────────────────────────────────────────────────────────────────
            // INTENTIONALLY SKIPPED entries — do not add these without resolving the stated blockers first:
            //
            //   twilio             — 1,400-tool flood + per-action cost; defer until defer_loading/pagination supported
            //   vercel             — DCR unverified (authorization server metadata not confirmed to advertise DCR)
            //   slack              — no DCR; requires bringing your own Slack OAuth app
            //   microsoft-365      — no DCR; requires bringing your own Azure AD app registration
            //   zapier             — metered two-layer auth (Zapier + each connected app); UX too complex
            //   composio           — metered two-layer auth; same concerns as Zapier
            //   pipedream          — metered two-layer auth; same concerns as Zapier
            //   docker-gateway     — heavy dependency (Docker Desktop must be running) + tool flood
            //   word-mcp           — archived / unmaintained repository
            //   whatsapp           — no legitimate MCP server path (WhatsApp Business API requires business approval)
            //   discord            — no official MCP server; community servers are unofficial
            //   telegram           — no official MCP server; community servers are unofficial
            // ──────────────────────────────────────────────────────────────────────────────────────────────
        };

        return list;
    }

    /// <summary>Finds a catalog entry by its <see cref="McpCatalogEntry.Name"/> (ordinal), or null.</summary>
    public static McpCatalogEntry? FindByName(string name) =>
        Entries.FirstOrDefault(e => string.Equals(e.Name, name, System.StringComparison.Ordinal));

    /// <summary>
    /// Turns a catalog pick into the validated <see cref="McpServerEntry"/> that the add flow merges into mcp.json.
    /// <paramref name="apiKey"/> is required for <see cref="McpAuthKind.ApiKey"/> entries (lands in a header or env var).
    /// <paramref name="oauthClientId"/>/<paramref name="oauthClientSecret"/> are required for <see cref="McpAuthKind.OAuthClientId"/>.
    /// <paramref name="userBaseUrl"/> is required when <see cref="McpCatalogEntry.UrlPrompt"/> is set (substituted into
    /// <see cref="McpCatalogEntry.UrlTemplate"/> replacing <c>{host}</c>).
    /// OAuth (dynamic registration) and None entries need no input. Throws <see cref="McpConfigException"/> on a missing field.
    /// </summary>
    public static McpServerEntry ToServerEntry(
        McpCatalogEntry entry,
        string? apiKey = null,
        string? oauthClientId = null,
        string? oauthClientSecret = null,
        string? userBaseUrl = null)
    {
        System.ArgumentNullException.ThrowIfNull(entry);

        var headers = new Dictionary<string, string>(System.StringComparer.Ordinal);
        var env = new Dictionary<string, string>(System.StringComparer.Ordinal);

        var authKind = entry.AuthKind switch
        {
            McpAuthKind.OAuth => McpServerAuthKind.OAuth,
            McpAuthKind.OAuthClientId => McpServerAuthKind.OAuthClientId,
            _ => McpServerAuthKind.None,
        };

        if (entry.AuthKind == McpAuthKind.ApiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new McpConfigException($"{entry.Title} needs {entry.ApiKeyLabel ?? "an API key"}. Paste it first.");
            string trimmedKey = apiKey.Trim();

            if (!string.IsNullOrWhiteSpace(entry.ApiKeyEnvVar))
            {
                // Stdio env-var path: key lands directly in the env map (no header, no template).
                env[entry.ApiKeyEnvVar] = trimmedKey;
            }
            else if (!string.IsNullOrWhiteSpace(entry.ApiKeyUrlTemplate))
            {
                // Key-in-URL path (e.g. Tavily): the key is embedded in the URL itself — handled below in URL resolution.
                // No header is added here; the URL substitution happens in the resolvedUrl block.
            }
            else
            {
                // Remote header path (or legacy stdio header): apply optional template.
                string value = entry.ApiKeyTemplate is { Length: > 0 } tpl
                    ? tpl.Replace("{key}", trimmedKey, System.StringComparison.Ordinal)
                    : trimmedKey;
                string field = entry.ApiKeyField ?? "Authorization";
                if (entry.IsRemote) headers[field] = value;
                else env[field] = value;
            }
        }
        else if (entry.AuthKind == McpAuthKind.OAuthClientId && string.IsNullOrWhiteSpace(oauthClientId))
        {
            throw new McpConfigException($"{entry.Title} needs your OAuth client ID. Paste it first.");
        }

        // Client-id + secret PAIR into named env vars (stdio servers that run their OWN browser OAuth in the
        // child process, e.g. the community Google Workspace server). AuthKind stays None — the creds reach the
        // child via Env, the SERVER performs the browser flow itself, so the SDK OAuth path must NOT be wired.
        if (!string.IsNullOrWhiteSpace(entry.OAuthClientIdEnvVar))
        {
            if (string.IsNullOrWhiteSpace(oauthClientId))
                throw new McpConfigException($"{entry.Title} needs your OAuth client ID. Paste it first.");
            env[entry.OAuthClientIdEnvVar] = oauthClientId.Trim();

            if (!string.IsNullOrWhiteSpace(entry.OAuthClientSecretEnvVar))
            {
                if (string.IsNullOrWhiteSpace(oauthClientSecret))
                    throw new McpConfigException($"{entry.Title} needs your OAuth client secret. Paste it first.");
                env[entry.OAuthClientSecretEnvVar] = oauthClientSecret.Trim();
            }
        }

        // Always-applied static env (e.g. OAUTHLIB_INSECURE_TRANSPORT=1). Merged regardless of user input.
        foreach (var kv in entry.StaticEnv)
            env[kv.Key] = kv.Value;

        // Resolve the URL. Priority:
        //   1. ApiKeyUrlTemplate: key embedded in URL itself (e.g. Tavily query param).
        //   2. UrlTemplate + UrlPrompt: user-supplied base URL substituted into template.
        //   3. Fixed Url.
        string? resolvedUrl = entry.Url;
        if (!string.IsNullOrWhiteSpace(entry.ApiKeyUrlTemplate))
        {
            // The api key is already validated above (non-null for ApiKey kind).
            string trimmedKey = apiKey!.Trim();
            resolvedUrl = entry.ApiKeyUrlTemplate.Replace("{key}", trimmedKey, System.StringComparison.Ordinal);
        }
        else if (!string.IsNullOrWhiteSpace(entry.UrlPrompt) && !string.IsNullOrWhiteSpace(entry.UrlTemplate))
        {
            if (string.IsNullOrWhiteSpace(userBaseUrl))
                throw new McpConfigException($"{entry.Title} needs a base URL. Enter it first.");
            string host = userBaseUrl.Trim().TrimEnd('/');
            // Validate that it is an absolute http(s) URI.
            if (!System.Uri.TryCreate(host, System.UriKind.Absolute, out var hostUri)
                || (hostUri.Scheme != System.Uri.UriSchemeHttp && hostUri.Scheme != System.Uri.UriSchemeHttps))
                throw new McpConfigException($"{entry.Title}: the address must be an absolute http or https URL (got \"{host}\").");
            resolvedUrl = entry.UrlTemplate.Replace("{host}", host, System.StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(resolvedUrl))
        {
            if (!System.Uri.TryCreate(resolvedUrl, System.UriKind.Absolute, out var url))
                throw new McpConfigException($"{entry.Title} has an invalid URL: {resolvedUrl}");
            return new McpServerEntry(
                Name: entry.Name,
                ServerType: McpServerType.Http,
                Command: null,
                Args: System.Array.Empty<string>(),
                Env: new Dictionary<string, string>(),
                Url: url,
                Headers: headers,
                Enabled: true,
                AuthKind: authKind,
                OAuthClientId: string.IsNullOrWhiteSpace(oauthClientId) ? null : oauthClientId.Trim(),
                OAuthClientSecret: string.IsNullOrWhiteSpace(oauthClientSecret) ? null : oauthClientSecret.Trim());
        }

        // stdio
        if (string.IsNullOrWhiteSpace(entry.Command))
            throw new McpConfigException($"{entry.Title} has neither a URL nor a command — catalog entry is malformed.");
        return new McpServerEntry(
            Name: entry.Name,
            ServerType: McpServerType.Stdio,
            Command: entry.Command,
            Args: entry.Args,
            Env: env,
            Url: null,
            Headers: new Dictionary<string, string>(),
            Enabled: true,
            AuthKind: McpServerAuthKind.None);   // stdio servers don't use the SDK OAuth path
    }
}
