using System.Net;
using System.Text.RegularExpressions;

namespace Axon;

/// <summary>
/// The "Axon canvas" design system. Production consistency comes from the APP owning the look — not the model
/// writing CSS each turn (which was generic + inconsistent). <see cref="Build"/> wraps the model's CONTENT
/// fragment in a fixed, hand-tuned dark stylesheet + chrome that matches the Dynamic Island's design language
/// (accent #2563EB, text #ECECF0, near-black surfaces, hairline borders, rounded cards, soft shadows). The model
/// supplies only semantic HTML using the documented <c>ax-*</c> classes; this skins it consistently. If the model
/// returns a full document anyway, its &lt;head&gt;/&lt;style&gt; are discarded (only the body content is kept and
/// re-skinned), so the look stays consistent regardless.
/// </summary>
internal static class CanvasTemplate
{
    /// <summary>Wraps a model-produced content fragment in the Axon design-system shell. <paramref name="title"/> renders as the page header.</summary>
    public static string Build(string? title, string? modelHtml)
    {
        string body = ExtractBody(modelHtml ?? string.Empty);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Axon" : title!.Trim());
        return
            "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
            "<meta name=\"color-scheme\" content=\"dark\">" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<title>" + safeTitle + "</title>" + // also the Axon.save/load state namespace
            ChartPreload(body) +
            "<style>" + Css + "</style></head>" +
            "<body><div class=\"ax-shell\">" + BuildShellInner(title, body) + "</div>" +
            "<script>" + AxStateJs + AskBridgeJs + LightboxJs + SelectionJs + TabsJs + UpdateJs + "</script></body></html>";
    }

    /// <summary>
    /// The shell's INNER markup (header + content) — shared by <see cref="Build"/> and by morph updates
    /// (CanvasWindow feeds this into the page's <c>axUpdate</c> for a same-document View Transition).
    /// </summary>
    public static string BuildShellInner(string? title, string? modelHtml)
    {
        string body = ExtractBody(modelHtml ?? string.Empty);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Axon" : title!.Trim());
        return
            "<header class=\"ax-header\"><div class=\"ax-title\">" + safeTitle + "</div></header>" +
            "<main class=\"ax-content\">" + body + "</main>";
    }


    // LIVING CANVAS state API: window.Axon.save/load/clear — a tiny localStorage wrapper NAMESPACED by the
    // page title so a pinned interactive app (habit tracker, counter…) keeps its own data across reopens and
    // app restarts (the WebView2 userDataFolder persists) without colliding with other boards' state.
    private const string AxStateJs = """
        (function () {
          var ns = 'ax:' + (document.title || 'board') + ':';
          window.Axon = {
            save: function (k, v) { try { localStorage.setItem(ns + k, JSON.stringify(v)); } catch (e) { } },
            load: function (k, d) {
              try { var s = localStorage.getItem(ns + k); return s === null ? d : JSON.parse(s); }
              catch (e) { return d; }
            },
            clear: function () {
              try {
                for (var i = localStorage.length - 1; i >= 0; i--) {
                  var key = localStorage.key(i);
                  if (key && key.indexOf(ns) === 0) localStorage.removeItem(key);
                }
              } catch (e) { }
            }
          };
        })();
        """;

    // Click-to-ask: a delegated listener posts any [data-ask] element's instruction back to Axon (the canvas
    // gates receipt — board-only). Length-capped here too; preventDefault so an <a data-ask> doesn't also
    // navigate. A tapped chip gets a brief "sent ✓" pulse so the click visibly registered.
    private const string AskBridgeJs = """
        document.addEventListener('click', function (e) {
          var el = e.target && e.target.closest ? e.target.closest('[data-ask]') : null;
          if (!el || !el.getAttribute('data-ask')) return;
          if (window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage(String(el.getAttribute('data-ask')).slice(0, 500));
            if (el.classList && el.classList.contains('ax-action')) {
              var orig = el.textContent;
              el.classList.add('ax-sent');
              el.textContent = '✓ ' + orig;
              setTimeout(function () { el.classList.remove('ax-sent'); el.textContent = orig; }, 1200);
            }
            e.preventDefault();
          }
        });
        """;

    // Tabs: delegated switcher for .ax-tab / .ax-tabpane (data-tab ↔ id) — multi-view boards with zero LLM cost.
    private const string TabsJs = """
        document.addEventListener('click', function (e) {
          var tab = e.target && e.target.closest ? e.target.closest('.ax-tab') : null;
          if (!tab) return;
          var name = tab.getAttribute('data-tab');
          if (!name) return;
          var scope = tab.closest('.ax-shell') || document;
          scope.querySelectorAll('.ax-tab').forEach(function (t) { t.classList.toggle('active', t === tab); });
          scope.querySelectorAll('.ax-tabpane').forEach(function (p) { p.classList.toggle('active', p.id === name); });
          e.preventDefault();
        });
        """;

    // Morph-on-refresh: same-document board updates wrapped in a View Transition (Chromium 111+) — a refresh,
    // refine, thumbnail-enrichment, or saved-board switch CROSS-FADES in place instead of repainting (and the
    // scroll position survives). Scripts inside the new content are re-executed by clone-replace so a chart
    // board's `new Chart(...)` runs after the swap.
    private const string UpdateJs = """
        window.axUpdate = function (shellInner) {
          function swap() {
            var sh = document.querySelector('.ax-shell');
            if (!sh) return;
            sh.innerHTML = shellInner;
            sh.querySelectorAll('script').forEach(function (s) {
              var n = document.createElement('script');
              if (s.src) n.src = s.src; else n.textContent = s.textContent;
              s.replaceWith(n);
            });
          }
          if (document.startViewTransition) document.startViewTransition(swap); else swap();
        };
        """;

    // Lightbox: clicking an .ax-gallery image (or any .ax-thumb) opens it full-size in a dark in-board overlay;
    // Esc or any click closes. App-owned so every gallery behaves identically.
    private const string LightboxJs = """
        document.addEventListener('click', function (e) {
          var img = e.target;
          if (!img || img.tagName !== 'IMG') return;
          if (!img.closest('.ax-gallery') && !img.classList.contains('ax-thumb')) return;
          if (img.closest('.ax-lightbox')) return;
          var box = document.createElement('div');
          box.className = 'ax-lightbox';
          var big = document.createElement('img');
          big.src = img.src;
          box.appendChild(big);
          if (img.alt) {
            var cap = document.createElement('div');
            cap.className = 'ax-lightbox-cap';
            cap.textContent = img.alt;
            box.appendChild(cap);
          }
          box.addEventListener('click', function () { box.remove(); });
          document.addEventListener('keydown', function esc(ev) {
            if (ev.key === 'Escape') { box.remove(); document.removeEventListener('keydown', esc); }
          });
          document.body.appendChild(box);
          e.preventDefault();
        });
        """;

    // Selection-to-ask: selecting text on the board floats a small "Ask Axon" chip next to it; tapping the chip
    // posts the selection back as an ask (same gated WebMessage path as the action chips — board-only, capped).
    private const string SelectionJs = """
        (function () {
          var chip = null;
          function hide() { if (chip) { chip.remove(); chip = null; } }
          document.addEventListener('mouseup', function () {
            setTimeout(function () {
              hide();
              var sel = window.getSelection();
              if (!sel || sel.isCollapsed) return;
              var text = String(sel.toString()).trim();
              if (text.length < 3) return;
              var rect = sel.getRangeAt(0).getBoundingClientRect();
              chip = document.createElement('button');
              chip.className = 'ax-askchip';
              chip.textContent = 'Ask Axon';
              chip.style.left = Math.max(8, rect.left + window.scrollX) + 'px';
              chip.style.top = (rect.bottom + window.scrollY + 8) + 'px';
              chip.addEventListener('mousedown', function (e) {
                if (window.chrome && window.chrome.webview) {
                  window.chrome.webview.postMessage(
                    '[The user selected this text on the board and wants to know more] ' + text.slice(0, 380));
                }
                e.preventDefault();
                hide();
              });
              document.body.appendChild(chip);
            }, 0);
          });
          document.addEventListener('scroll', hide, true);
          document.addEventListener('selectionchange', function () {
            var s = window.getSelection();
            if (!s || s.isCollapsed) hide();
          });
        })();
        """;

    // Chart.js is bundled into the build output (Assets\chart.umd.min.js) so chart boards render OFFLINE,
    // and it must live in <head> — the model's `new Chart(...)` script sits inside the body and would
    // otherwise run before the library loads. Lazy-read once; missing asset falls back to the CDN tag.
    private static readonly Lazy<string> ChartJs = new(() =>
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "chart.umd.min.js");
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch { return ""; }
    });

    /// <summary>The head block that preloads Chart.js for fragments that draw on a &lt;canvas&gt;; empty otherwise.</summary>
    private static string ChartPreload(string body)
    {
        if (!body.Contains("<canvas", StringComparison.OrdinalIgnoreCase))
            return "";
        return ChartJs.Value.Length > 0
            ? "<script>" + ChartJs.Value + "</script>"
            : "<script src=\"https://cdn.jsdelivr.net/npm/chart.js\"></script>"; // asset missing — online fallback
    }

    // ── Internal accessors for CanvasTemplateSpec (minimal surface; spec boards reuse these) ──

    /// <summary>The design-system CSS — shared by spec boards so the look is identical.</summary>
    internal static string GetCss() => Css;

    /// <summary>All the shared JS behaviours (state, ask-bridge, tabs, morph, lightbox, selection).</summary>
    internal static string GetJs() => AxStateJs + AskBridgeJs + LightboxJs + SelectionJs + TabsJs + UpdateJs;

    /// <summary>If the model returned a full document, keep only the inner &lt;body&gt; (drop its head/style so OUR design wins); else use the fragment as-is.</summary>
    private static string ExtractBody(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        Match m = Regex.Match(html, "<body[^>]*>(.*?)</body>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value : html;
    }

    // The design system. Mirrors the island: dark glass, categorical color palette, premium typography.
    // Directive 1-8 compliant: color system, chart defaults, depth+glass, type, spacing, widget mode, motion, header.
    private const string Css = """
        :root{
          /* Core surface + text */
          --bg:#0E0E13; --surface:#16161E; --surface-hover:#1C1C28;
          --border:rgba(255,255,255,.08); --border-strong:rgba(255,255,255,.13);
          --text:#ECECF0; --muted:#8C8C97; --faint:#5E5E69;
          --accent:#2563EB; --accent-text:#9DB8FF; --accent-soft:rgba(37,99,235,.16);
          --radius:16px; --gap:14px;
          /* Categorical palette (Directive 1) */
          --c1:#7C5CFF; --c2:#22D3EE; --c3:#F59E0B; --c4:#FB7185; --c5:#34D399; --c6:#60A5FA;
          /* Semantic tones */
          --ok:#34D399; --warn:#F59E0B; --err:#FB7185; --info:#60A5FA;
          --ok-bg:rgba(52,211,153,.14); --ok-border:rgba(52,211,153,.25);
          --warn-bg:rgba(245,158,11,.14); --warn-border:rgba(245,158,11,.25);
          --err-bg:rgba(251,113,133,.14); --err-border:rgba(251,113,133,.25);
          --info-bg:rgba(96,165,250,.14); --info-border:rgba(96,165,250,.25);
          /* Spacing scale: 4/8/12/16/24 */
          --sp1:4px; --sp2:8px; --sp3:12px; --sp4:16px; --sp5:24px;
        }
        *{box-sizing:border-box}
        html,body{margin:0;height:100%}
        body{color:var(--text);
          background:
            radial-gradient(ellipse 80% 60% at 8% 8%, rgba(124,92,255,.07) 0%, transparent 60%),
            radial-gradient(ellipse 70% 55% at 92% 92%, rgba(34,211,238,.06) 0%, transparent 60%),
            radial-gradient(1200px 600px at 50% -10%, #15151F, var(--bg)) fixed var(--bg);
          font-family:'Segoe UI',system-ui,-apple-system,'Helvetica Neue',sans-serif;
          font-size:14px;line-height:1.5;-webkit-font-smoothing:antialiased;overflow-wrap:anywhere;}
        ::selection{background:rgba(124,92,255,.22);}
        ::view-transition-old(root),::view-transition-new(root){animation-duration:.35s;}
        /* ── Shell & header (Directive 8) ──────────────────────────────────────────── */
        .ax-shell{max-width:1200px;margin:0 auto;padding:30px 34px 44px;}
        .ax-header{margin:0 0 var(--sp5);position:sticky;top:0;z-index:5;padding-top:6px;
          background:linear-gradient(180deg,var(--bg) 72%,transparent);}
        /* Colored dot before title */
        .ax-title{font-size:27px;font-weight:700;letter-spacing:-.02em;
          display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden;
          animation:ax-in .45s cubic-bezier(.2,.7,.3,1) backwards;}
        .ax-title::before{content:"";display:inline-block;width:8px;height:8px;border-radius:50%;
          background:var(--c1);margin-right:10px;vertical-align:middle;flex-shrink:0;}
        .ax-header::after{content:"";display:block;width:46px;height:3px;border-radius:3px;margin-top:13px;
          background:linear-gradient(90deg,var(--c1),rgba(124,92,255,0));
          transform-origin:left;animation:ax-rule .55s cubic-bezier(.2,.7,.3,1) .12s backwards;}
        /* ── Grid (Directive 5) ─────────────────────────────────────────────────────── */
        .ax-grid{display:grid;gap:var(--gap);grid-template-columns:repeat(auto-fill,minmax(240px,1fr));}
        .ax-grid:has(> :first-child:last-child){grid-template-columns:minmax(240px,640px);justify-content:center;}
        .ax-grid:has(> :first-child:nth-last-child(2)){grid-template-columns:repeat(2,minmax(240px,480px));justify-content:center;}
        /* ── Lead/hero (Directive 3) ────────────────────────────────────────────────── */
        .ax-card.ax-lead{grid-column:1/-1;flex-direction:row;gap:22px;padding:0;overflow:hidden;
          background:linear-gradient(135deg,rgba(124,92,255,.10) 0%,rgba(255,255,255,.015) 60%),
                      linear-gradient(180deg,rgba(255,255,255,.045),rgba(255,255,255,.015));
          box-shadow:0 0 80px rgba(124,92,255,.12) inset,0 8px 32px rgba(0,0,0,.4);}
        .ax-lead .ax-thumb{width:52%;margin:0;aspect-ratio:auto;align-self:stretch;border-radius:0;flex:none;}
        .ax-lead-body{display:flex;flex-direction:column;padding:22px 22px 22px 0;flex:1;min-width:0;}
        .ax-lead .ax-headline{font-size:21px;-webkit-line-clamp:3;}
        .ax-lead .ax-snippet{-webkit-line-clamp:4;font-size:13.5px;}
        @media (max-width:760px){.ax-card.ax-lead{flex-direction:column;padding:0 0 18px;}
          .ax-lead .ax-thumb{width:100%;aspect-ratio:16/9;}
          .ax-lead-body{padding:14px 18px 0;}}
        /* ── Cards — depth + glass (Directive 3) ────────────────────────────────────── */
        .ax-card{
          background:linear-gradient(180deg,rgba(255,255,255,.045),rgba(255,255,255,.015));
          border:1px solid rgba(255,255,255,.08);
          box-shadow:0 8px 24px rgba(0,0,0,.35),inset 0 1px 0 rgba(255,255,255,.06);
          border-radius:var(--radius);
          padding:18px 18px 20px;display:flex;flex-direction:column;
          transition:transform .18s ease,border-color .18s ease,box-shadow .18s ease;}
        .ax-card:hover{transform:translateY(-2px);
          border-color:rgba(124,92,255,.35);
          box-shadow:0 16px 40px rgba(0,0,0,.45),inset 0 1px 0 rgba(255,255,255,.08);}
        /* ── Entrance animation (Directive 7) ───────────────────────────────────────── */
        /* Stagger via --i custom property emitted by axboard.js renderer.
           fill-mode BACKWARDS (not both): from-state holds during delay, but after the animation ends
           normal styles win — hover translateY lift is not pinned dead by a forwards fill. */
        @keyframes ax-in{from{opacity:0;transform:translateY(8px)}to{opacity:1;transform:none}}
        @keyframes ax-rule{from{transform:scaleX(0)}to{transform:scaleX(1)}}
        .ax-card{animation:ax-in 240ms cubic-bezier(.2,.7,.3,1) backwards;
          animation-delay:calc(var(--i,0) * 40ms);}
        /* nth-child fallback stagger for legacy HTML boards not using axboard.js --i property */
        .ax-card:nth-child(2){animation-delay:max(.06s,calc(var(--i,1)*40ms))}
        .ax-card:nth-child(3){animation-delay:max(.12s,calc(var(--i,2)*40ms))}
        .ax-card:nth-child(4){animation-delay:max(.18s,calc(var(--i,3)*40ms))}
        .ax-card:nth-child(5){animation-delay:max(.24s,calc(var(--i,4)*40ms))}
        .ax-card:nth-child(6){animation-delay:max(.30s,calc(var(--i,5)*40ms))}
        .ax-card:nth-child(7){animation-delay:max(.36s,calc(var(--i,6)*40ms))}
        .ax-card:nth-child(8){animation-delay:max(.42s,calc(var(--i,7)*40ms))}
        .ax-card:nth-child(n+9){animation-delay:max(.48s,calc(var(--i,8)*40ms))}
        .ax-table,.ax-panel{animation:ax-in 240ms cubic-bezier(.2,.7,.3,1) 80ms backwards;}
        @media (prefers-reduced-motion:reduce){*,*::before,*::after{animation:none!important;transition:none!important}}
        /* ── Card image ─────────────────────────────────────────────────────────────── */
        .ax-thumb{display:block;width:calc(100% + 36px);margin:-18px -18px 14px;aspect-ratio:16/10;
          object-fit:cover;border-radius:var(--radius) var(--radius) 0 0;background:#1C1C28;}
        /* ── Stat (Directive 4) ─────────────────────────────────────────────────────── */
        .ax-stat{font-size:clamp(26px,4vw,40px);font-weight:650;letter-spacing:-.5px;
          font-variant-numeric:tabular-nums;line-height:1.1;margin:2px 0 4px;}
        .ax-stat-label{color:var(--muted);font-size:11px;font-weight:600;letter-spacing:1.2px;
          text-transform:uppercase;}
        /* Stat row: value + delta aligned on baseline */
        .ax-stat-row{display:flex;align-items:baseline;gap:8px;flex-wrap:wrap;}
        .ax-stat-bar{height:5px;border-radius:3px;background:rgba(255,255,255,.08);margin-top:var(--sp3);overflow:hidden;}
        .ax-stat-bar>div{height:100%;border-radius:3px;
          background:linear-gradient(90deg,var(--c1),rgba(124,92,255,.6));}
        /* Delta coloring (Directive 1) */
        .ax-delta-up{color:var(--ok);font-size:12px;}
        .ax-delta-down{color:var(--err);font-size:12px;}
        /* ── Progress / rating — hue by value (Directive 1) ─────────────────────────── */
        /* Low (0-35) → --err, mid (35-65) → --warn, high (65-100) → --ok */
        .ax-rating-bar::after{
          background:
            linear-gradient(90deg,
              var(--ok) calc((var(--v,0) - 65) * 999%),
              var(--warn) calc(max(0%,(var(--v,0) - 35) * 100%) - 35%),
              var(--err) 0%);
        }
        /* ── Sparklines colored --c1 (Directive 1) ──────────────────────────────────── */
        .ax-spark{display:inline-flex;align-items:flex-end;gap:2px;height:20px;vertical-align:middle;margin:0 6px;}
        .ax-spark>i{width:5px;border-radius:1.5px;background:var(--c1);opacity:.65;
          height:calc(max(var(--v,0)*1%,8%));}
        .ax-spark>i:last-child{opacity:1;background:var(--c1);}
        /* ── Badges — semantic tones (Directive 1) ──────────────────────────────────── */
        .ax-badge{display:inline-block;align-self:flex-start;font-size:10.5px;font-weight:700;
          letter-spacing:.06em;text-transform:uppercase;color:var(--accent-text);background:var(--accent-soft);
          border:1px solid rgba(37,99,235,.25);padding:3px 9px;border-radius:999px;margin-bottom:11px;}
        .ax-badge.ax-ok,.ax-badge-ok{color:var(--ok);background:var(--ok-bg);border-color:var(--ok-border);}
        .ax-badge.ax-warn,.ax-badge-warn{color:var(--warn);background:var(--warn-bg);border-color:var(--warn-border);}
        .ax-badge.ax-err,.ax-badge-err{color:var(--err);background:var(--err-bg);border-color:var(--err-border);}
        .ax-badge.ax-info,.ax-badge-info{color:var(--info);background:var(--info-bg);border-color:var(--info-border);}
        /* Legacy tone aliases kept for backwards compat */
        .ax-badge.ax-green{color:var(--ok);background:var(--ok-bg);border-color:var(--ok-border);}
        .ax-badge.ax-red{color:var(--err);background:var(--err-bg);border-color:var(--err-border);}
        .ax-badge.ax-yellow{color:var(--warn);background:var(--warn-bg);border-color:var(--warn-border);}
        /* ── Action chips ───────────────────────────────────────────────────────────── */
        .ax-action{display:inline-block;font:600 12px 'Segoe UI',system-ui,sans-serif;color:var(--c1);
          background:rgba(124,92,255,.14);border:1px solid rgba(124,92,255,.28);border-radius:999px;
          padding:6px 14px;margin:10px 8px 0 0;cursor:pointer;
          transition:background .15s ease,border-color .15s ease;}
        .ax-action:hover{background:rgba(124,92,255,.28);border-color:rgba(124,92,255,.55);color:#fff;}
        .ax-card:active,.ax-action:active{transform:scale(.985);}
        :focus-visible{outline:2px solid var(--c1);outline-offset:2px;border-radius:8px;}
        .ax-action.ax-sent{background:rgba(52,211,153,.20);border-color:var(--ok-border);color:var(--ok);}
        /* ── KV / spec sheet — two-column grid 38%/62% (Directive 5) ───────────────── */
        .ax-fields{display:grid;grid-template-columns:38% 62%;font-size:13px;margin-block:var(--sp3);}
        /* Key: dim uppercase caps — mirrors stat labels for visual consistency */
        .ax-fields>dt{color:var(--muted);font-size:11px;font-weight:700;letter-spacing:.06em;
          text-transform:uppercase;padding:9px 12px 9px 0;border-bottom:1px solid var(--border);
          align-content:center;}
        /* Value: standard text, hairline bottom separator per row */
        .ax-fields>dd{margin:0;padding:9px 0;border-bottom:1px solid var(--border);}
        /* Last row: no bottom border (clean close) */
        .ax-fields>dt:last-of-type,.ax-fields>dd:last-of-type{border-bottom:none;}
        /* ── Rating bar ─────────────────────────────────────────────────────────────── */
        .ax-rating{display:flex;align-items:center;gap:10px;margin:6px 0;}
        .ax-rating-pill{font-size:14px;font-weight:700;color:var(--c1);background:rgba(124,92,255,.14);
          border-radius:8px;padding:3px 9px;font-variant-numeric:tabular-nums;flex:none;}
        .ax-rating-bar{flex:1;height:6px;border-radius:3px;background:rgba(255,255,255,.08);overflow:hidden;}
        .ax-rating-bar::after{content:"";display:block;height:100%;width:calc(var(--v,0)*1%);border-radius:3px;}
        /* ── Steps ──────────────────────────────────────────────────────────────────── */
        .ax-steps{display:flex;gap:4px;counter-reset:axstep;margin:10px 0;flex-wrap:wrap;}
        .ax-steps>span{counter-increment:axstep;display:flex;align-items:center;gap:7px;font-size:12px;
          color:var(--muted);padding:6px 12px;background:var(--surface);border:1px solid var(--border);border-radius:999px;}
        .ax-steps>span::before{content:counter(axstep);font-size:10.5px;font-weight:700;width:17px;height:17px;
          border-radius:50%;display:grid;place-items:center;background:rgba(255,255,255,.08);color:var(--muted);}
        .ax-steps>span.done{color:var(--text);border-color:rgba(124,92,255,.35);}
        .ax-steps>span.done::before{content:"✓";background:var(--c1);color:#fff;}
        /* ── Citations + sources (Directive 8) ─────────────────────────────────────── */
        .ax-cite{font-size:10px;font-weight:700;color:var(--c1);background:rgba(124,92,255,.14);
          border-radius:5px;padding:1px 5px;margin-left:3px;vertical-align:super;text-decoration:none;}
        .ax-sources{display:flex;flex-wrap:wrap;gap:8px;margin-top:22px;padding-top:16px;
          border-top:1px solid var(--border);}
        .ax-sources>a{display:flex;align-items:center;gap:8px;font-size:11.5px;color:var(--muted);
          background:var(--surface);border:1px solid var(--border);border-radius:999px;padding:5px 12px 5px 8px;
          text-decoration:none;opacity:.7;transition:opacity .15s ease,border-color .15s ease;}
        .ax-sources>a:hover{color:var(--text);border-color:var(--border-strong);opacity:1;text-decoration:none;}
        .ax-sources img{width:16px;height:16px;border-radius:4px;}
        /* ── Reading mode ───────────────────────────────────────────────────────────── */
        .ax-article{max-width:68ch;margin:0 auto;font-size:15px;line-height:1.68;}
        .ax-article h2{font-size:19px;margin:28px 0 10px;}
        .ax-article h3{font-size:15.5px;margin:22px 0 8px;}
        .ax-article p{margin:0 0 14px;color:#D9D9E0;}
        /* ── Tabs — active colored (Directive 1) ────────────────────────────────────── */
        .ax-tabs{display:flex;gap:6px;margin:0 0 18px;border-bottom:1px solid var(--border);padding-bottom:0;}
        .ax-tab{font:600 13px 'Segoe UI',system-ui,sans-serif;color:var(--muted);background:none;border:none;
          padding:9px 14px;cursor:pointer;border-bottom:2px solid transparent;margin-bottom:-1px;
          transition:color .15s ease;}
        .ax-tab:hover{color:var(--text);}
        .ax-tab.active{color:var(--c1);border-bottom-color:var(--c1);}
        .ax-tabpane{display:none;}
        .ax-tabpane.active{display:block;animation:ax-in .3s ease backwards;}
        /* ── Living canvas controls ─────────────────────────────────────────────────── */
        .ax-input,.ax-textarea,.ax-select{width:100%;background:#0B0B0E;color:var(--text);
          border:1px solid var(--border-strong);border-radius:10px;padding:10px 12px;font:inherit;
          outline:none;transition:border-color .15s ease;}
        .ax-input:focus,.ax-textarea:focus,.ax-select:focus{border-color:var(--c1);}
        .ax-textarea{min-height:84px;resize:vertical;}
        .ax-field-row{display:flex;flex-direction:column;gap:6px;margin:0 0 14px;}
        .ax-field-row>label{font-size:11px;font-weight:700;letter-spacing:.05em;text-transform:uppercase;
          color:var(--muted);}
        .ax-btn{background:var(--c1);color:#fff;border:none;border-radius:10px;padding:10px 18px;
          font:600 13.5px 'Segoe UI',system-ui,sans-serif;cursor:pointer;transition:background .15s ease;}
        .ax-btn:hover{background:#9070FF;}
        .ax-btn:active{transform:scale(.97);}
        .ax-btn-ghost{background:var(--surface);color:var(--text);border:1px solid var(--border-strong);}
        .ax-btn-ghost:hover{background:#222230;}
        .ax-slider{-webkit-appearance:none;width:100%;height:6px;border-radius:3px;
          background:rgba(255,255,255,.10);outline:none;}
        .ax-slider::-webkit-slider-thumb{-webkit-appearance:none;width:18px;height:18px;border-radius:50%;
          background:var(--c1);border:3px solid #0B0B0E;cursor:pointer;box-shadow:0 1px 6px rgba(0,0,0,.5);}
        .ax-result{font-size:34px;font-weight:700;letter-spacing:-.02em;color:var(--c1);
          font-variant-numeric:tabular-nums;margin:10px 0;}
        .ax-keypad{display:grid;grid-template-columns:repeat(auto-fit,minmax(64px,1fr));gap:8px;}
        .ax-keypad>button{aspect-ratio:1.6;font-size:16px;}
        /* ── Gallery ────────────────────────────────────────────────────────────────── */
        .ax-gallery{column-count:3;column-gap:14px;}
        @media (max-width:900px){.ax-gallery{column-count:2;}}
        .ax-gallery figure{margin:0 0 14px;break-inside:avoid;animation:ax-in .5s cubic-bezier(.2,.7,.3,1) backwards;}
        .ax-gallery img{display:block;width:100%;border-radius:12px;border:1px solid var(--border);
          cursor:zoom-in;transition:transform .15s ease,border-color .15s ease;background:#1C1C28;}
        .ax-gallery img:hover{transform:scale(1.015);border-color:var(--border-strong);}
        .ax-gallery figcaption{color:var(--muted);font-size:11.5px;margin-top:6px;line-height:1.4;}
        .ax-lightbox{position:fixed;inset:0;z-index:99;background:rgba(8,8,12,.92);display:flex;
          flex-direction:column;align-items:center;justify-content:center;cursor:zoom-out;
          animation:ax-in .2s ease backwards;}
        .ax-lightbox img{max-width:92vw;max-height:84vh;border-radius:12px;box-shadow:0 24px 80px rgba(0,0,0,.6);}
        .ax-lightbox-cap{color:var(--text);font-size:13px;margin-top:14px;max-width:80vw;text-align:center;}
        /* ── Selection chip ─────────────────────────────────────────────────────────── */
        .ax-askchip{position:absolute;z-index:98;font:600 11.5px 'Segoe UI',system-ui,sans-serif;
          color:#fff;background:var(--c1);border:none;border-radius:999px;padding:6px 13px;
          cursor:pointer;box-shadow:0 6px 20px rgba(0,0,0,.45);animation:ax-in .18s ease backwards;}
        .ax-askchip:hover{background:#9070FF;}
        /* ── Timeline — accent rule + colored dots (Directive 1) ────────────────────── */
        .ax-timeline{position:relative;padding-left:26px;}
        .ax-timeline::before{content:"";position:absolute;left:7px;top:4px;bottom:4px;width:2px;
          background:linear-gradient(180deg,var(--c1),rgba(124,92,255,.08));border-radius:1px;}
        .ax-tl-item{position:relative;margin:0 0 22px;animation:ax-in .5s cubic-bezier(.2,.7,.3,1) backwards;}
        .ax-tl-item::before{content:"";position:absolute;left:-24px;top:5px;width:9px;height:9px;
          border-radius:50%;background:var(--c1);border:2px solid var(--bg);
          box-shadow:0 0 6px rgba(124,92,255,.5);}
        .ax-tl-date{color:var(--c1);font-size:11px;font-weight:700;letter-spacing:.06em;
          text-transform:uppercase;margin-bottom:3px;}
        .ax-tl-item h3{margin:0 0 4px;font-size:14.5px;}
        .ax-tl-item p{margin:0;color:var(--muted);font-size:13px;}
        /* ── Kanban ─────────────────────────────────────────────────────────────────── */
        .ax-kanban{display:flex;gap:14px;overflow-x:auto;padding-bottom:8px;align-items:flex-start;}
        .ax-kanban-col{flex:0 0 250px;background:#11111A;border:1px solid var(--border);
          border-radius:var(--radius);padding:12px;}
        .ax-kanban-col h3{margin:2px 4px 10px;font-size:11.5px;font-weight:700;letter-spacing:.06em;
          text-transform:uppercase;color:var(--muted);}
        .ax-kanban-card{background:var(--surface);border:1px solid var(--border);border-radius:10px;
          padding:10px 12px;margin-bottom:8px;font-size:13px;animation:ax-in .4s ease backwards;}
        /* ── Diff ───────────────────────────────────────────────────────────────────── */
        .ax-diff{display:grid;grid-template-columns:1fr 1fr;gap:14px;}
        .ax-diff-old,.ax-diff-new{border-radius:var(--radius);padding:16px;border:1px solid;}
        .ax-diff-old{background:rgba(251,113,133,.07);border-color:rgba(251,113,133,.25);}
        .ax-diff-new{background:rgba(52,211,153,.08);border-color:rgba(52,211,153,.28);}
        .ax-diff-old>h3,.ax-diff-new>h3{margin:0 0 10px;font-size:11.5px;font-weight:700;
          letter-spacing:.06em;text-transform:uppercase;}
        .ax-diff-old>h3{color:var(--err);} .ax-diff-new>h3{color:var(--ok);}
        /* ── Source strip ───────────────────────────────────────────────────────────── */
        .ax-source{display:flex;align-items:center;gap:8px;margin-bottom:12px;}
        .ax-source img{width:18px;height:18px;border-radius:4px;flex:none;background:#fff1;}
        .ax-source-name{font-size:12px;color:var(--muted);font-weight:600;}
        /* ── Headlines + snippets ───────────────────────────────────────────────────── */
        .ax-headline{font-size:16px;font-weight:600;line-height:1.32;margin:0 0 9px;
          display:-webkit-box;-webkit-line-clamp:3;-webkit-box-orient:vertical;overflow:hidden;}
        .ax-headline a{color:var(--text);text-decoration:none;transition:color .15s ease;}
        .ax-card:hover .ax-headline a,.ax-headline a:hover{color:#fff;}
        .ax-snippet{color:var(--muted);font-size:13px;line-height:1.5;margin:0;
          display:-webkit-box;-webkit-line-clamp:3;-webkit-box-orient:vertical;overflow:hidden;}
        .ax-meta{color:var(--faint);font-size:11.5px;margin-top:auto;padding-top:12px;}
        a{color:var(--c1);text-decoration:none;} a:hover{text-decoration:underline;}
        /* ── Table (Directive 4) ────────────────────────────────────────────────────── */
        .ax-table{width:100%;border-collapse:collapse;font-size:13.5px;
          border:1px solid var(--border);border-radius:var(--radius);overflow:hidden;}
        .ax-table th,.ax-table td{text-align:left;padding:10px 14px;border-bottom:1px solid var(--border);}
        .ax-table thead th{position:sticky;top:0;background:#13131B;color:var(--muted);font-weight:600;
          font-size:11px;letter-spacing:1.2px;text-transform:uppercase;}
        .ax-table tbody tr:last-child td{border-bottom:none;}
        /* Zebra: odd rows get a very subtle white tint (1.5%) */
        .ax-table tbody tr:nth-child(odd){background:rgba(255,255,255,.015);}
        /* Row hover lifts slightly more */
        .ax-table tbody tr:hover{background:rgba(255,255,255,.035);}
        .ax-table .num,.ax-table .ax-num{text-align:right;font-variant-numeric:tabular-nums;}
        /* ── Panel ──────────────────────────────────────────────────────────────────── */
        .ax-panel{background:var(--surface);border:1px solid var(--border);border-radius:var(--radius);
          padding:20px;margin-block:var(--sp3);}
        canvas{max-width:100%;}
        h1,h2,h3{letter-spacing:-.01em;}
        /* ── Skeleton shimmer (Directive 7) ─────────────────────────────────────────── */
        @keyframes ax-shimmer{from{background-position:-200% 0}to{background-position:200% 0}}
        .ax-loading{
          background:linear-gradient(90deg,rgba(255,255,255,.04) 25%,rgba(255,255,255,.09) 50%,rgba(255,255,255,.04) 75%);
          background-size:200% 100%;
          animation:ax-shimmer 1.6s linear infinite;
          border-radius:8px;pointer-events:none;}
        /* Chart skeleton panel (Task 2) */
        .ax-chart-skel{min-height:120px;}
        /* Pulsing dot inside chart skeleton microcopy */
        @keyframes ax-dot-pulse{0%,100%{opacity:.35}50%{opacity:1}}
        .ax-live-dot-pulse{animation:ax-dot-pulse 1.6s ease-in-out infinite;}
        /* ── LIVE pill (Task 3) ──────────────────────────────────────────────────────── */
        /* Displayed inside .ax-header when spec declares a refresh interval */
        @keyframes ax-live-blink{0%,100%{opacity:.45}50%{opacity:1}}
        .ax-live-pill{display:inline-flex;align-items:center;gap:5px;
          font-size:10px;font-weight:700;letter-spacing:.09em;text-transform:uppercase;
          color:rgba(124,92,255,.85);background:rgba(124,92,255,.10);
          border:1px solid rgba(124,92,255,.22);border-radius:999px;
          padding:3px 9px;margin-left:10px;vertical-align:middle;flex-shrink:0;}
        .ax-live-dot{width:6px;height:6px;border-radius:50%;background:#34D399;flex-shrink:0;
          animation:ax-live-blink 2s ease-in-out infinite;}
        /* ── Empty value affordance (Task 4) ────────────────────────────────────────── */
        .ax-empty{color:var(--faint);font-variant-numeric:tabular-nums;}
        /* ── Widget mode (Directive 6) ───────────────────────────────────────────────── */
        body.ax-mode-widget .ax-shell{padding:12px 12px 16px;}
        body.ax-mode-widget .ax-header{margin-bottom:var(--sp3);}
        body.ax-mode-widget .ax-title{font-size:14px;font-weight:700;}
        body.ax-mode-widget .ax-title::before{width:6px;height:6px;margin-right:6px;}
        body.ax-mode-widget .ax-stat{font-size:clamp(18px,3vw,28px);}
        body.ax-mode-widget .ax-grid{grid-template-columns:1fr!important;}
        body.ax-mode-widget .ax-table{font-size:12px;}
        body.ax-mode-widget .ax-table th,.ax-mode-widget .ax-table td{padding:6px 10px;}
        body.ax-mode-widget .ax-card.ax-lead{display:none;}
        body.ax-mode-widget .ax-badge{font-size:10px;}
        body.ax-mode-widget .ax-card{padding:12px 12px 14px;border-radius:12px;}
        /* ── Scrollbar ──────────────────────────────────────────────────────────────── */
        ::-webkit-scrollbar{width:11px;height:11px;}
        ::-webkit-scrollbar-thumb{background:#2A2A36;border-radius:8px;border:3px solid var(--bg);}
        ::-webkit-scrollbar-thumb:hover{background:#3A3A48;}
        ::-webkit-scrollbar-track{background:transparent;}
        """;
}
