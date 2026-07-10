using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Axon;

/// <summary>
/// Parse and validate a BoardSpec v2 JSON document. Validation is structural (walk
/// <see cref="JsonElement"/> — no full C# object tree) so the JS renderer gets the
/// raw JSON back verbatim. Errors are model-friendly strings the LLM reads to
/// self-correct (path + reason, e.g. "body[3].action.source 'x' is not declared in sources").
/// </summary>
public static class BoardSpec
{
    private const int MaxSpecBytes = 200 * 1024; // 200 KB
    private const int MaxComponents = 500;
    private const int MaxSources = 8;
    private const int MinIntervalSec = 60;
    private const int MaxStyleBytes = 8 * 1024;  // 8 KB per-board custom CSS cap

    // Component types that carry nested body[] arrays (for recursive counting).
    private static readonly HashSet<string> _nested =
        new(StringComparer.OrdinalIgnoreCase) { "card", "grid", "row", "tabs", "section" };

    // Valid component types — mirrors buildComponent switch cases in axboard.js.
    // Chart-kind aliases (bar|line|area|pie|donut|scatter|candlestick|gauge|heatmap) are accepted
    // as shorthand; the renderer treats them as {t:"chart", kind:X}.
    private static readonly HashSet<string> _validComponentTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Layout / container
            "grid", "card", "row", "tabs",
            // Bento layout types
            "section",
            // Data display
            "stat", "table", "chart", "hero", "text", "list", "kv",
            "badge", "progress", "timeline", "ticker", "clock", "checklist",
            // Media / misc
            "image", "gallery", "video", "embed", "audio", "map", "compare", "vs", "input", "button", "html",
            // Chart-kind aliases (render as chart of that kind)
            "bar", "line", "area", "pie", "donut", "scatter",
            "candlestick", "gauge", "heatmap",
        };

    private const string _validTypesHint =
        "grid|card|stat|table|chart|hero|text|list|kv|badge|progress|timeline|tabs|image|gallery|video|embed|audio|input|button|row|html|section";

    private const string _chartKindsHint =
        "bar|line|area|pie|donut|scatter|candlestick|gauge|heatmap";

    /// <summary>
    /// Parse and validate <paramref name="specJson"/>.
    /// Returns <see cref="ValidationResult.Ok"/> = true and <see cref="ValidationResult.Spec"/>
    /// when the spec is valid; returns <see cref="ValidationResult.Ok"/> = false with
    /// <see cref="ValidationResult.Errors"/> the model can read otherwise.
    /// </summary>
    public static ValidationResult Validate(string specJson)
    {
        var errors = new List<string>();

        // ── size ─────────────────────────────────────────────────────────────────
        if (string.IsNullOrWhiteSpace(specJson))
        {
            errors.Add("spec is empty");
            return new ValidationResult(false, errors, null);
        }

        if (Encoding.UTF8.GetByteCount(specJson) > MaxSpecBytes)
            errors.Add($"spec exceeds the 200 KB size limit");

        // ── parse ────────────────────────────────────────────────────────────────
        JsonDocument doc;
        try { doc = JsonDocument.Parse(specJson); }
        catch (JsonException ex)
        {
            errors.Add($"spec is not valid JSON: {ex.Message}");
            return new ValidationResult(false, errors, null);
        }

        JsonElement root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            errors.Add("spec root must be a JSON object");
            return new ValidationResult(false, errors, null);
        }

        // ── v ────────────────────────────────────────────────────────────────────
        if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt32() != 2)
            errors.Add("spec.v must be 2");

        // ── title ────────────────────────────────────────────────────────────────
        if (!root.TryGetProperty("title", out var titleEl) ||
            titleEl.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(titleEl.GetString()))
            errors.Add("spec.title must be a non-empty string");

        // ── mode ─────────────────────────────────────────────────────────────────
        string mode = "board";
        if (root.TryGetProperty("mode", out var modeEl))
        {
            if (modeEl.ValueKind == JsonValueKind.String)
                mode = modeEl.GetString() ?? "board";
            else
                errors.Add("spec.mode must be a string (\"board\"|\"app\"|\"widget\")");
        }

        if (mode != "board" && mode != "app" && mode != "widget")
            errors.Add($"spec.mode '{mode}' is not valid; use \"board\", \"app\", or \"widget\"");

        // ── theme (optional visual system; defaults to the user's global preference when absent) ──
        // "ops" = the restrained monochrome mission-control look.
        // "hud" = the legacy cinematic violet/cyan HUD (opt back in for a board that wants it).
        // "terminal" = phosphor-green CRT terminal look (product default).
        if (root.TryGetProperty("theme", out var themeEl))
        {
            if (themeEl.ValueKind != JsonValueKind.String)
            {
                errors.Add("spec.theme must be a string (\"ops\"|\"hud\"|\"terminal\")");
            }
            else
            {
                string theme = themeEl.GetString() ?? "";
                if (theme != "ops" && theme != "hud" && theme != "terminal")
                    errors.Add($"spec.theme '{theme}' is not valid; use \"ops\", \"hud\", or \"terminal\"");
            }
        }

        // ── appHtml (mode=app) ────────────────────────────────────────────────────
        bool hasAppHtml = root.TryGetProperty("appHtml", out var appHtmlEl) &&
                          appHtmlEl.ValueKind == JsonValueKind.String &&
                          !string.IsNullOrWhiteSpace(appHtmlEl.GetString());
        if (mode == "app" && !hasAppHtml)
            errors.Add("spec.appHtml is required when mode is \"app\"");
        if (mode != "app" && hasAppHtml)
            errors.Add("spec.appHtml is only allowed when mode is \"app\"");

        // ── style (optional per-board custom CSS, max 8KB) ───────────────────────
        if (root.TryGetProperty("style", out var styleEl))
        {
            if (styleEl.ValueKind != JsonValueKind.String)
            {
                errors.Add("spec.style must be a string (CSS)");
            }
            else
            {
                string? styleVal = styleEl.GetString();
                if (styleVal is not null && Encoding.UTF8.GetByteCount(styleVal) > MaxStyleBytes)
                    errors.Add($"spec.style exceeds the {MaxStyleBytes / 1024} KB size limit");
            }
        }

        // ── sources ───────────────────────────────────────────────────────────────
        var sourcesSet = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("sources", out var sourcesEl))
        {
            if (sourcesEl.ValueKind != JsonValueKind.Object)
            {
                errors.Add("spec.sources must be an object");
            }
            else
            {
                foreach (var prop in sourcesEl.EnumerateObject())
                {
                    sourcesSet.Add(prop.Name);
                    var src = prop.Value;
                    if (src.ValueKind != JsonValueKind.Object)
                    {
                        errors.Add($"sources.{prop.Name} must be an object");
                        continue;
                    }
                    if (!src.TryGetProperty("tool", out var toolEl) ||
                        toolEl.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(toolEl.GetString()))
                        errors.Add($"sources.{prop.Name}.tool must be a non-empty string");

                    // F3: bind is optional (defaults to source name at runtime).
                    // Still reject non-string types — only missing / empty is permitted.
                    if (src.TryGetProperty("bind", out var bindEl) &&
                        bindEl.ValueKind != JsonValueKind.String)
                        errors.Add($"sources.{prop.Name}.bind must be a string (omit to default to source name)");
                }

                if (sourcesSet.Count > MaxSources)
                    errors.Add($"spec.sources has {sourcesSet.Count} sources; maximum is {MaxSources}");
            }
        }

        // ── refresh ───────────────────────────────────────────────────────────────
        if (root.TryGetProperty("refresh", out var refreshEl))
        {
            if (refreshEl.ValueKind != JsonValueKind.Object)
            {
                errors.Add("spec.refresh must be an object");
            }
            else
            {
                // F3: refresh.source is optional when at least one source is declared
                // (defaults to the first source at runtime).  Still reject when it
                // explicitly names a source that does not exist.
                if (refreshEl.TryGetProperty("source", out var rSrcEl))
                {
                    if (rSrcEl.ValueKind != JsonValueKind.String)
                    {
                        errors.Add("spec.refresh.source must be a string");
                    }
                    else
                    {
                        string rSrc = rSrcEl.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(rSrc) && !sourcesSet.Contains(rSrc))
                            errors.Add($"spec.refresh.source '{rSrc}' is not declared in sources");
                        // Empty/omitted → defaults to first source at runtime; no error.
                    }
                }
                // else: source omitted entirely → valid (defaults to first source at runtime).

                // F3: intervalSec is optional (defaults to 300 at runtime); present but < 60 is
                // clamped rather than rejected; non-integer type is still an error.
                if (refreshEl.TryGetProperty("intervalSec", out var ivEl))
                {
                    if (ivEl.ValueKind != JsonValueKind.Number)
                        errors.Add("spec.refresh.intervalSec must be an integer (omit to default to 300)");
                    // Values below MinIntervalSec are clamped at runtime — no validation error.
                }
                // else: intervalSec omitted → valid; BoardRuntime defaults to 300 s.
            }
        }

        // ── body ─────────────────────────────────────────────────────────────────
        if (root.TryGetProperty("body", out var bodyEl))
        {
            if (bodyEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add("spec.body must be an array");
            }
            else
            {
                int total = 0;
                ValidateComponents(bodyEl, "body", sourcesSet, errors, ref total);
                if (total > MaxComponents)
                    errors.Add($"spec.body contains {total} components (recursive); maximum is {MaxComponents}");
            }
        }

        // ── binding sanity (model-variance gate) ─────────────────────────────────
        // Observed live: the model sometimes invents "$PRICE"-style placeholders instead of the
        // "$.source.field" grammar — every value renders as literal text and the board is dead on
        // arrival with zero errors. Catch both shapes here so ONE retry fixes the board.
        if (root.TryGetProperty("body", out var bodyForBindings) &&
            bodyForBindings.ValueKind == JsonValueKind.Array)
        {
            string bodyJson = bodyForBindings.GetRawText();

            // Declared sources but no binding of ANY form in the body means the sources can never
            // reach the screen. Legitimate forms: "$." path strings, a component-level "bind" key
            // (bare data-doc key, e.g. chart bind:"series"), or an action that runs a source by
            // name (route:"tool" + "source").
            bool anyBinding =
                bodyJson.Contains("$.", StringComparison.Ordinal) ||
                bodyJson.Contains("\"bind\"", StringComparison.Ordinal) ||
                bodyJson.Contains("\"source\"", StringComparison.Ordinal);
            if (sourcesSet.Count > 0 && !anyBinding)
                errors.Add(
                    "spec declares sources but no component binds to them — bind values with " +
                    "\"$.SOURCENAME.field\" (e.g. {\"t\":\"stat\",\"value\":\"$.spx.price\"}, " +
                    "{\"t\":\"chart\",\"series\":\"$.spx.series\"}).");

            // "$NAME" pseudo-bindings (uppercase, no dot) are always a mistaken binding attempt,
            // never a legitimate display string.
            foreach (Match m in Regex.Matches(bodyJson, "\"\\$([A-Z][A-Z0-9_]{2,})\""))
                errors.Add(
                    $"\"${m.Groups[1].Value}\" is not a binding — use the \"$.SOURCENAME.field\" " +
                    $"grammar (e.g. \"$.spx.{m.Groups[1].Value.ToLowerInvariant()}\").");
        }

        // ── result ────────────────────────────────────────────────────────────────
        bool ok = errors.Count == 0;
        return new ValidationResult(ok, errors, ok ? specJson : null);
    }

    // ── Component walker (validates without building a C# tree) ─────────────────

    private static void ValidateComponents(
        JsonElement arr, string path,
        HashSet<string> sourcesSet,
        List<string> errors, ref int total)
    {
        if (arr.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"{path} must be an array");
            return;
        }

        int idx = 0;
        foreach (var comp in arr.EnumerateArray())
        {
            total++;
            string cpath = $"{path}[{idx}]";

            if (comp.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{cpath} must be a component object");
                idx++;
                continue;
            }

            if (!comp.TryGetProperty("t", out var tEl) ||
                tEl.ValueKind != JsonValueKind.String)
            {
                errors.Add($"{cpath}.t must be a string (the component type)");
                idx++;
                continue;
            }

            string t = tEl.GetString()!;
            string tLower = t.ToLowerInvariant();

            // Reject unknown component types with an actionable, model-friendly message.
            if (!_validComponentTypes.Contains(t))
            {
                errors.Add(
                    $"{cpath}.t \"{t}\" is not a component type. " +
                    $"Valid: {_validTypesHint}. " +
                    $"For a chart use {{\"t\":\"chart\",\"kind\":\"{t}\",\"series\":\"$.SOURCE.series\"}} " +
                    $"— kinds: {_chartKindsHint}.");
                idx++;
                continue;
            }

            // Validate bento layout fields span (1..12) and rows (1..6) when present as numbers.
            // String values are data bindings (e.g. "rows": "$.rows" on table components) — skip those.
            if (comp.TryGetProperty("span", out var spanEl) && spanEl.ValueKind == JsonValueKind.Number)
            {
                if (!spanEl.TryGetInt32(out int spanVal))
                    errors.Add($"{cpath}.span must be an integer");
                else if (spanVal < 1 || spanVal > 12)
                    errors.Add($"{cpath}.span {spanVal} is out of range; must be 1..12");
            }
            if (comp.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Number)
            {
                if (!rowsEl.TryGetInt32(out int rowsVal))
                    errors.Add($"{cpath}.rows must be an integer");
                else if (rowsVal < 1 || rowsVal > 6)
                    errors.Add($"{cpath}.rows {rowsVal} is out of range; must be 1..6");
            }

            // Media components (video/embed/audio): require a source and validate literal values
            // (https-only src; embed provider+id). Bindings ("$.source.field") are checked at runtime.
            if (tLower is "video" or "audio" or "embed")
                ValidateMedia(comp, cpath, tLower, errors);

            // Validate action if present (button and card can have action).
            if (comp.TryGetProperty("action", out var actionEl))
                ValidateAction(actionEl, $"{cpath}.action", sourcesSet, errors);

            // BUG 1 FIX — Walk children for nesting-capable types using the same items|body|children
            // priority order as childList() in axboard.js so the validator and the renderer agree.
            switch (tLower)
            {
                case "grid":
                case "row":
                {
                    // Priority: items → body → children (mirrors childList() helper in axboard.js)
                    string childKey =
                        comp.TryGetProperty("items",    out var gItems) && gItems.ValueKind == JsonValueKind.Array ? "items" :
                        comp.TryGetProperty("body",     out var gBody)  && gBody.ValueKind  == JsonValueKind.Array ? "body"  :
                        comp.TryGetProperty("children", out var gChld)  && gChld.ValueKind  == JsonValueKind.Array ? "children" : null!;
                    if (childKey is not null && comp.TryGetProperty(childKey, out var childArr))
                        ValidateComponents(childArr, $"{cpath}.{childKey}", sourcesSet, errors, ref total);
                    break;
                }
                case "card":
                {
                    string childKey =
                        comp.TryGetProperty("items",    out var cItems) && cItems.ValueKind == JsonValueKind.Array ? "items" :
                        comp.TryGetProperty("body",     out var cBody)  && cBody.ValueKind  == JsonValueKind.Array ? "body"  :
                        comp.TryGetProperty("children", out var cChld)  && cChld.ValueKind  == JsonValueKind.Array ? "children" : null!;
                    if (childKey is not null && comp.TryGetProperty(childKey, out var childArr))
                        ValidateComponents(childArr, $"{cpath}.{childKey}", sourcesSet, errors, ref total);
                    break;
                }
                case "section":
                {
                    // Section children use same items|body|children alias rule
                    string childKey =
                        comp.TryGetProperty("items",    out var sItems) && sItems.ValueKind == JsonValueKind.Array ? "items" :
                        comp.TryGetProperty("body",     out var sBody)  && sBody.ValueKind  == JsonValueKind.Array ? "body"  :
                        comp.TryGetProperty("children", out var sChld)  && sChld.ValueKind  == JsonValueKind.Array ? "children" : null!;
                    if (childKey is not null && comp.TryGetProperty(childKey, out var childArr))
                        ValidateComponents(childArr, $"{cpath}.{childKey}", sourcesSet, errors, ref total);
                    break;
                }
                case "tabs":
                    if (comp.TryGetProperty("tabs", out var tabsArr) &&
                        tabsArr.ValueKind == JsonValueKind.Array)
                    {
                        int ti = 0;
                        foreach (var tab in tabsArr.EnumerateArray())
                        {
                            // BUG 1 FIX: each tab uses the same items|body|children priority
                            string tabChildKey =
                                tab.TryGetProperty("items",    out var tItems) && tItems.ValueKind == JsonValueKind.Array ? "items" :
                                tab.TryGetProperty("body",     out var tBody)  && tBody.ValueKind  == JsonValueKind.Array ? "body"  :
                                tab.TryGetProperty("children", out var tChld)  && tChld.ValueKind  == JsonValueKind.Array ? "children" : null!;
                            if (tabChildKey is not null && tab.TryGetProperty(tabChildKey, out var tabChildArr))
                                ValidateComponents(tabChildArr, $"{cpath}.tabs[{ti}].{tabChildKey}", sourcesSet, errors, ref total);
                            ti++;
                        }
                    }
                    break;
                case "button":
                    // action already handled above
                    break;
            }

            idx++;
        }
    }

    // Returns a component's string property value, or null if absent / not a string.
    private static string? StrProp(JsonElement comp, string name) =>
        comp.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    // Validate the media components. A literal src must be https (mixed content / private hosts are
    // blocked client-side too); a "$.source.field" binding is resolved + re-checked at runtime.
    // embed accepts only an allowlisted provider (youtube) + a strict id.
    private static void ValidateMedia(JsonElement comp, string cpath, string tLower, List<string> errors)
    {
        if (tLower is "video" or "audio")
        {
            // A media component may carry EITHER a single src/url OR a sources[] fallback chain (tried in
            // order by hls.js — a geo-blocked/dead primary falls through to the next). Each literal value
            // must be https (the board is a secure context, so an http:// source is blocked as mixed
            // content and silently fails); a "$.source.field" binding is resolved + checked at runtime.
            static bool IsOkMediaValue(string? v) =>
                v is not null && (v.StartsWith("$.", StringComparison.Ordinal) ||
                                  v.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

            string? src = StrProp(comp, "src") ?? StrProp(comp, "url");
            bool hasSourcesArray = comp.TryGetProperty("sources", out var srcArr) &&
                                   srcArr.ValueKind == JsonValueKind.Array;

            if (src is null && !hasSourcesArray)
            {
                errors.Add($"{cpath}.src is required for a {tLower} component (an https:// URL, a \"$.source.field\" binding, or a sources[] array)");
            }
            else
            {
                if (src is not null && !IsOkMediaValue(src))
                    errors.Add($"{cpath}.src must be an https:// URL (or a \"$.source.field\" binding); http and other schemes are rejected");
                if (hasSourcesArray)
                {
                    int i = 0;
                    bool anyValid = false;
                    foreach (var el in srcArr.EnumerateArray())
                    {
                        string? v = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
                        if (!IsOkMediaValue(v))
                            errors.Add($"{cpath}.sources[{i}] must be an https:// URL (or a \"$.source.field\" binding); http and other schemes are rejected");
                        else anyValid = true;
                        i++;
                    }
                    if (src is null && !anyValid)
                        errors.Add($"{cpath}.sources is empty — a {tLower} needs at least one https:// URL or \"$.source.field\" binding");
                }
            }
        }
        else if (tLower == "embed")
        {
            string? provider = StrProp(comp, "provider");
            if (provider is not null && !provider.Equals("youtube", StringComparison.OrdinalIgnoreCase))
                errors.Add($"{cpath}.provider '{provider}' is not allowed; only \"youtube\" is supported");

            string? id = StrProp(comp, "id") ?? StrProp(comp, "videoId");
            if (id is null)
                errors.Add($"{cpath}.id is required for an embed (a YouTube video id, or a \"$.source.field\" binding)");
            else if (!id.StartsWith("$.", StringComparison.Ordinal) &&
                     !Regex.IsMatch(id, "^[A-Za-z0-9_-]{6,20}$"))
                errors.Add($"{cpath}.id '{id}' is not a valid id (6-20 chars of A-Z a-z 0-9 _ -, or a \"$.source.field\" binding)");
        }
    }

    private static void ValidateAction(
        JsonElement action, string path,
        HashSet<string> sourcesSet, List<string> errors)
    {
        if (action.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{path} must be an object");
            return;
        }

        if (!action.TryGetProperty("route", out var routeEl) ||
            routeEl.ValueKind != JsonValueKind.String)
        {
            errors.Add($"{path}.route must be a string (tool|message|context|open)");
            return;
        }

        string route = routeEl.GetString()!;
        switch (route)
        {
            case "tool":
                if (!action.TryGetProperty("source", out var srcEl) ||
                    srcEl.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(srcEl.GetString()))
                {
                    errors.Add($"{path}.source must be a non-empty string for route:tool");
                }
                else
                {
                    string src = srcEl.GetString()!;
                    if (!sourcesSet.Contains(src))
                        errors.Add($"{path}.source '{src}' is not declared in sources");
                }
                break;

            case "message":
            case "context":
                if (!action.TryGetProperty("text", out var textEl) ||
                    textEl.ValueKind != JsonValueKind.String)
                    errors.Add($"{path}.text must be a string for route:{route}");
                break;

            case "open":
                if (!action.TryGetProperty("url", out var urlEl) ||
                    urlEl.ValueKind != JsonValueKind.String)
                {
                    errors.Add($"{path}.url must be a string for route:open");
                }
                else
                {
                    string url = urlEl.GetString() ?? "";
                    if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                        !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                        errors.Add($"{path}.url must start with http:// or https://");
                }
                break;

            default:
                errors.Add($"{path}.route '{route}' is not valid; use tool|message|context|open");
                break;
        }
    }
}

/// <summary>The result of <see cref="BoardSpec.Validate"/>.</summary>
/// <param name="Ok">True when the spec is fully valid.</param>
/// <param name="Errors">Model-friendly error strings; empty when <see cref="Ok"/> is true.</param>
/// <param name="Spec">The original spec JSON when <see cref="Ok"/> is true; null otherwise.</param>
public sealed record ValidationResult(bool Ok, IReadOnlyList<string> Errors, string? Spec);
