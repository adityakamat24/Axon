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

    // Design-v3 design system. anti-slop: near-black surfaces, structured elevation, violet-only as punctuation,
    // Segoe UI Variable type stack, expo-out motion, ONE glass layer max.
    private const string Css = """
        :root{
          /* design-v3 surface tokens */
          --bg-base:#0B0B10; --bg-surface:#111118; --bg-elevated:#17171F; --bg-overlay:#1E1E28;
          /* Aurora (applied on body::before) */
          --aurora-violet:rgba(124,92,255,.12); --aurora-cyan:rgba(0,210,200,.06); --aurora-blur:120px;
          /* Text levels */
          --text-primary:#E8E8F0; --text-secondary:#9090A8; --text-muted:#52526A;
          /* Violet scale */
          --violet-500:#7C5CFF; --violet-400:#9B80FF; --violet-300:#B8A3FF;
          --violet-glow:rgba(124,92,255,.20);
          /* Semantic + -bg pairs */
          --up:#34D399; --up-bg:rgba(52,211,153,.10);
          --down:#F87171; --down-bg:rgba(248,113,113,.10);
          --warn:#FBBF24; --warn-bg:rgba(251,191,36,.10);
          --info:#60A5FA; --info-bg:rgba(96,165,250,.10);
          /* Hairlines */
          --border-subtle:rgba(255,255,255,.06); --border-mid:rgba(255,255,255,.10);
          --border-strong:rgba(255,255,255,.18); --border-violet:rgba(124,92,255,.35);
          /* Glass recipe (ONE layer max) */
          --glass-bg:rgba(255,255,255,.04); --glass-border:rgba(255,255,255,.08); --glass-blur:16px;
          --glass-shadow:0 8px 32px rgba(0,0,0,.40),inset 0 1px 0 rgba(255,255,255,.06);
          /* Shadows */
          --shadow-sm:0 1px 3px rgba(0,0,0,.30); --shadow-md:0 4px 16px rgba(0,0,0,.40);
          --shadow-lg:0 12px 40px rgba(0,0,0,.50); --shadow-violet:0 0 24px rgba(124,92,255,.18);
          /* Typography */
          --font-display:'Segoe UI Variable Display','Segoe UI Variable','Segoe UI',system-ui,sans-serif;
          --font-text:'Segoe UI Variable Text','Segoe UI Variable','Segoe UI',system-ui,sans-serif;
          --font-mono:'Cascadia Code','Cascadia Mono','Consolas',monospace;
          /* Spacing scale: 4/8/12/16/24/32/48/64 */
          --sp1:4px; --sp2:8px; --sp3:12px; --sp4:16px; --sp5:24px; --sp6:32px; --sp7:48px; --sp8:64px;
          /* Radii */
          --radius-sm:6px; --radius-md:10px; --radius:14px; --radius-xl:20px;
          /* Motion — expo-out curves per design-v3 */
          --ease-enter:cubic-bezier(.19,1,.22,1); --ease-exit:cubic-bezier(.55,0,1,.45);
          --ease-move:cubic-bezier(.645,.045,.355,1); --ease-micro:cubic-bezier(.25,.46,.45,.94);
          --dur-micro:100ms; --dur-fast:150ms; --dur-std:200ms; --dur-slow:300ms;
          --dur-number:600ms; --dur-refresh:400ms; --dur-ambient:12s; --stagger-card:40ms;
          /* Legacy compat aliases (old boards use --bg, --surface, --text, --muted, --faint, --c1..c6) */
          --bg:var(--bg-base); --surface:var(--bg-surface); --surface-hover:var(--bg-elevated);
          --border:var(--border-subtle); --text:var(--text-primary); --muted:var(--text-secondary);
          --faint:var(--text-muted); --accent-text:var(--violet-400); --accent-soft:rgba(124,92,255,.14);
          --radius-legacy:var(--radius);
          --ok:var(--up); --ok-bg:var(--up-bg); --ok-border:rgba(52,211,153,.25);
          --err:var(--down); --err-bg:var(--down-bg); --err-border:rgba(248,113,113,.25);
          --warn-border:rgba(251,191,36,.25); --info-border:rgba(96,165,250,.25);
          --c1:var(--violet-500); --c2:#22D3EE; --c3:var(--warn); --c4:var(--down);
          --c5:var(--up); --c6:var(--info);
          --gap:16px;
        }
        *{box-sizing:border-box}
        html,body{margin:0;height:100%}
        /* Aurora: ::before so backdrop-filter is unaffected by the ambient gradient */
        body{position:relative;color:var(--text-primary);background:var(--bg-base);
          font-family:var(--font-text);font-size:14px;line-height:1.5;
          -webkit-font-smoothing:antialiased;overflow-wrap:anywhere;}
        body::before{content:"";position:fixed;inset:0;pointer-events:none;z-index:0;
          background:
            radial-gradient(ellipse 60% 40% at 20% 10%, var(--aurora-violet), transparent),
            radial-gradient(ellipse 50% 35% at 80% 80%, var(--aurora-cyan), transparent),
            radial-gradient(ellipse 40% 30% at 60% 40%, rgba(124,92,255,.06), transparent);
          animation:ax-aurora var(--dur-ambient) ease-in-out infinite;}
        @keyframes ax-aurora{0%,100%{opacity:1}50%{opacity:.7}}
        ::selection{background:rgba(124,92,255,.22);}
        ::view-transition-old(root),::view-transition-new(root){animation-duration:.35s;}
        /* ── Shell & header ─────────────────────────────────────────────────────────── */
        .ax-shell{position:relative;z-index:1;max-width:1200px;margin:0 auto;padding:30px 34px 44px;}
        .ax-header{margin:0 0 var(--sp5);position:sticky;top:0;z-index:5;padding-top:6px;
          background:linear-gradient(180deg,var(--bg-base) 72%,transparent);}
        /* Violet dot + title — design-v3 24px title */
        .ax-title{font-size:24px;font-weight:700;letter-spacing:-.02em;
          font-family:var(--font-display);
          display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden;
          animation:ax-in var(--dur-std) var(--ease-enter) backwards;}
        .ax-title::before{content:"";display:inline-block;width:8px;height:8px;border-radius:50%;
          background:var(--violet-500);margin-right:10px;vertical-align:middle;flex-shrink:0;}
        .ax-header::after{content:"";display:block;width:46px;height:3px;border-radius:3px;margin-top:13px;
          background:linear-gradient(90deg,var(--violet-500),rgba(124,92,255,0));
          transform-origin:left;animation:ax-rule .55s var(--ease-enter) .12s backwards;}
        /* ── Grid ────────────────────────────────────────────────────────────────────── */
        .ax-grid{display:grid;gap:var(--gap);grid-template-columns:repeat(auto-fill,minmax(240px,1fr));}
        .ax-grid:has(> :first-child:last-child){grid-template-columns:minmax(240px,640px);justify-content:center;}
        .ax-grid:has(> :first-child:nth-last-child(2)){grid-template-columns:repeat(2,minmax(240px,480px));justify-content:center;}
        /* ── Bento 12-col grid ───────────────────────────────────────────────────────── */
        .ax-bento{display:grid;grid-template-columns:repeat(12,1fr);gap:var(--gap);}
        /* Cells stretch to their grid area; panels/cards inside must fill the cell so a
           rows:2 chart panel doesn't float in dead space beside a taller neighbour. */
        .ax-bento>div>.ax-panel,.ax-bento>div>.ax-card{height:100%;box-sizing:border-box;}
        /* Narrow collapse — container queries preferred; media query fallback */
        @media (max-width:720px){
          .ax-bento>*[style*="span 7"],.ax-bento>*[style*="span 8"],.ax-bento>*[style*="span 9"],
          .ax-bento>*[style*="span 10"],.ax-bento>*[style*="span 11"],.ax-bento>*[style*="span 12"]{
            grid-column:span 12!important;}
          .ax-bento>*[style*="span 4"],.ax-bento>*[style*="span 5"],.ax-bento>*[style*="span 6"]{
            grid-column:span 6!important;}}
        @media (max-width:480px){.ax-bento>*{grid-column:span 12!important;}}
        /* ── Density modifiers (compact/spacious) ────────────────────────────────────── */
        body.ax-density-compact .ax-bento{--gap:10px;}
        body.ax-density-spacious .ax-bento{--gap:20px;}
        /* ── Section label — floating caps, NOT a card ───────────────────────────────── */
        .ax-section{width:100%;margin-bottom:var(--sp3);}
        .ax-section-label{font-size:11px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;
          color:var(--text-muted);margin-bottom:8px;padding-left:2px;}
        /* ── Lead/hero layout ────────────────────────────────────────────────────────── */
        .ax-card.ax-lead{grid-column:1/-1;flex-direction:row;gap:22px;padding:0;overflow:hidden;
          background:linear-gradient(135deg,rgba(124,92,255,.10) 0%,rgba(255,255,255,.015) 60%),
                      linear-gradient(180deg,rgba(255,255,255,.04),rgba(255,255,255,.015));
          box-shadow:0 0 80px rgba(124,92,255,.12) inset,var(--shadow-md);}
        .ax-lead .ax-thumb{width:52%;margin:0;aspect-ratio:auto;align-self:stretch;border-radius:0;flex:none;}
        .ax-lead-body{display:flex;flex-direction:column;padding:22px 22px 22px 0;flex:1;min-width:0;}
        .ax-lead .ax-headline{font-size:21px;-webkit-line-clamp:3;}
        .ax-lead .ax-snippet{-webkit-line-clamp:4;font-size:13.5px;}
        @media (max-width:760px){.ax-card.ax-lead{flex-direction:column;padding:0 0 18px;}
          .ax-lead .ax-thumb{width:100%;aspect-ratio:16/9;}
          .ax-lead-body{padding:14px 18px 0;}}
        /* ── Cards — bg-surface + --border-subtle + top-light inset (design-v3) ─────── */
        .ax-card{
          background:var(--bg-surface);
          border:1px solid var(--border-subtle);
          box-shadow:var(--shadow-md),inset 0 1px 0 rgba(255,255,255,.05);
          border-radius:var(--radius);
          padding:18px 18px 20px;display:flex;flex-direction:column;
          transition:border-color var(--dur-fast) ease,box-shadow var(--dur-fast) ease,
                      transform var(--dur-fast) ease;}
        .ax-card:hover{transform:translateY(-2px);
          border-color:var(--border-mid);
          box-shadow:var(--shadow-lg),inset 0 1px 0 rgba(255,255,255,.08);}
        /* ── Entrance animation — 200ms expo-out translateY(4px) stagger capped 6 ────── */
        @keyframes ax-in{from{opacity:0;transform:translateY(4px)}to{opacity:1;transform:none}}
        @keyframes ax-rule{from{transform:scaleX(0)}to{transform:scaleX(1)}}
        .ax-card{animation:ax-in var(--dur-std) var(--ease-enter) backwards;
          animation-delay:min(calc(var(--i,0) * var(--stagger-card)), calc(5 * var(--stagger-card)));}
        .ax-card:nth-child(2){animation-delay:max(.04s,min(calc(var(--i,1)*40ms),200ms))}
        .ax-card:nth-child(3){animation-delay:max(.08s,min(calc(var(--i,2)*40ms),200ms))}
        .ax-card:nth-child(4){animation-delay:max(.12s,min(calc(var(--i,3)*40ms),200ms))}
        .ax-card:nth-child(5){animation-delay:max(.16s,min(calc(var(--i,4)*40ms),200ms))}
        .ax-card:nth-child(6){animation-delay:max(.20s,min(calc(var(--i,5)*40ms),200ms))}
        .ax-card:nth-child(n+7){animation-delay:max(.20s,min(calc(var(--i,6)*40ms),200ms))}
        .ax-table,.ax-panel{animation:ax-in var(--dur-std) var(--ease-enter) 80ms backwards;}
        @media (prefers-reduced-motion:reduce){*,*::before,*::after{animation:none!important;transition:none!important}}
        /* ── Card image ──────────────────────────────────────────────────────────────── */
        .ax-thumb{display:block;width:calc(100% + 36px);margin:-18px -18px 14px;aspect-ratio:16/10;
          object-fit:cover;border-radius:var(--radius) var(--radius) 0 0;background:var(--bg-elevated);}
        /* ── Stat — 32px figure, 11px caps label, tabular-nums ───────────────────────── */
        .ax-stat{font-size:32px;font-weight:600;letter-spacing:-.02em;
          font-family:var(--font-display);font-variation-settings:'wght' 600,'opsz' 36;
          font-variant-numeric:tabular-nums;line-height:1.1;margin:2px 0 4px;}
        .ax-stat-label{color:var(--text-muted);font-size:11px;font-weight:700;letter-spacing:.08em;
          text-transform:uppercase;}
        .ax-stat-row{display:flex;align-items:baseline;gap:8px;flex-wrap:wrap;}
        .ax-stat-bar{height:5px;border-radius:3px;background:rgba(255,255,255,.08);margin-top:var(--sp3);overflow:hidden;}
        .ax-stat-bar>div{height:100%;border-radius:3px;
          background:linear-gradient(90deg,var(--violet-500),rgba(124,92,255,.6));}
        /* Delta coloring — violet as punctuation, not fill */
        .ax-delta-up{color:var(--up);font-size:12px;font-variant-numeric:tabular-nums;}
        .ax-delta-down{color:var(--down);font-size:12px;font-variant-numeric:tabular-nums;}
        /* Value-refresh pulse: 400ms opacity number-only */
        @keyframes ax-num-pulse{0%,100%{opacity:1}40%{opacity:.4}}
        [data-ax-bind].ax-refreshing{animation:ax-num-pulse var(--dur-refresh) var(--ease-micro);}
        /* ── Progress / rating ───────────────────────────────────────────────────────── */
        .ax-rating-bar::after{
          background:
            linear-gradient(90deg,
              var(--up) calc((var(--v,0) - 65) * 999%),
              var(--warn) calc(max(0%,(var(--v,0) - 35) * 100%) - 35%),
              var(--down) 0%);
        }
        /* ── Sparklines ──────────────────────────────────────────────────────────────── */
        .ax-spark{display:inline-flex;align-items:flex-end;gap:2px;height:20px;vertical-align:middle;margin:0 6px;}
        .ax-spark>i{width:5px;border-radius:1.5px;background:var(--violet-500);opacity:.65;
          height:calc(max(var(--v,0)*1%,8%));}
        .ax-spark>i:last-child{opacity:1;background:var(--violet-500);}
        /* ── Badges — violet LIVE pill; semantic tones for state ─────────────────────── */
        .ax-badge{display:inline-block;align-self:flex-start;font-size:10.5px;font-weight:700;
          letter-spacing:.06em;text-transform:uppercase;color:var(--violet-400);
          background:rgba(124,92,255,.12);border:1px solid var(--border-violet);
          padding:3px 9px;border-radius:999px;margin-bottom:11px;}
        .ax-badge.ax-ok,.ax-badge-ok{color:var(--up);background:var(--up-bg);border-color:rgba(52,211,153,.25);}
        .ax-badge.ax-warn,.ax-badge-warn{color:var(--warn);background:var(--warn-bg);border-color:rgba(251,191,36,.25);}
        .ax-badge.ax-err,.ax-badge-err{color:var(--down);background:var(--down-bg);border-color:rgba(248,113,113,.25);}
        .ax-badge.ax-info,.ax-badge-info{color:var(--info);background:var(--info-bg);border-color:rgba(96,165,250,.25);}
        .ax-badge.ax-green{color:var(--up);background:var(--up-bg);border-color:rgba(52,211,153,.25);}
        .ax-badge.ax-red{color:var(--down);background:var(--down-bg);border-color:rgba(248,113,113,.25);}
        .ax-badge.ax-yellow{color:var(--warn);background:var(--warn-bg);border-color:rgba(251,191,36,.25);}
        /* ── Action chips ────────────────────────────────────────────────────────────── */
        .ax-action{display:inline-block;font:600 12px var(--font-text);color:var(--violet-400);
          background:rgba(124,92,255,.12);border:1px solid var(--border-violet);border-radius:999px;
          padding:6px 14px;margin:10px 8px 0 0;cursor:pointer;
          transition:background var(--dur-fast) ease,border-color var(--dur-fast) ease;}
        .ax-action:hover{background:rgba(124,92,255,.24);border-color:rgba(124,92,255,.55);color:#fff;}
        .ax-card:active,.ax-action:active{transform:scale(.985);}
        :focus-visible{outline:2px solid var(--violet-500);outline-offset:2px;border-radius:8px;}
        .ax-action.ax-sent{background:rgba(52,211,153,.18);border-color:rgba(52,211,153,.25);color:var(--up);}
        /* ── KV / spec sheet ─────────────────────────────────────────────────────────── */
        .ax-fields{display:grid;grid-template-columns:38% 62%;font-size:13px;margin-block:var(--sp3);}
        .ax-fields>dt{color:var(--text-muted);font-size:11px;font-weight:700;letter-spacing:.06em;
          text-transform:uppercase;padding:9px 12px 9px 0;border-bottom:1px solid var(--border-subtle);
          align-content:center;}
        .ax-fields>dd{margin:0;padding:9px 0;border-bottom:1px solid var(--border-subtle);}
        .ax-fields>dt:last-of-type,.ax-fields>dd:last-of-type{border-bottom:none;}
        /* ── Rating bar ──────────────────────────────────────────────────────────────── */
        .ax-rating{display:flex;align-items:center;gap:10px;margin:6px 0;}
        .ax-rating-pill{font-size:14px;font-weight:700;color:var(--violet-500);background:rgba(124,92,255,.12);
          border-radius:8px;padding:3px 9px;font-variant-numeric:tabular-nums;flex:none;}
        .ax-rating-bar{flex:1;height:6px;border-radius:3px;background:rgba(255,255,255,.08);overflow:hidden;}
        .ax-rating-bar::after{content:"";display:block;height:100%;width:calc(var(--v,0)*1%);border-radius:3px;}
        /* ── Steps ───────────────────────────────────────────────────────────────────── */
        .ax-steps{display:flex;gap:4px;counter-reset:axstep;margin:10px 0;flex-wrap:wrap;}
        .ax-steps>span{counter-increment:axstep;display:flex;align-items:center;gap:7px;font-size:12px;
          color:var(--text-secondary);padding:6px 12px;background:var(--bg-surface);
          border:1px solid var(--border-subtle);border-radius:999px;}
        .ax-steps>span::before{content:counter(axstep);font-size:10.5px;font-weight:700;width:17px;height:17px;
          border-radius:50%;display:grid;place-items:center;background:rgba(255,255,255,.08);color:var(--text-muted);}
        .ax-steps>span.done{color:var(--text-primary);border-color:var(--border-violet);}
        .ax-steps>span.done::before{content:"✓";background:var(--violet-500);color:#fff;}
        /* ── Citations + sources ─────────────────────────────────────────────────────── */
        .ax-cite{font-size:10px;font-weight:700;color:var(--violet-400);background:rgba(124,92,255,.12);
          border-radius:5px;padding:1px 5px;margin-left:3px;vertical-align:super;text-decoration:none;}
        .ax-sources{display:flex;flex-wrap:wrap;gap:8px;margin-top:22px;padding-top:16px;
          border-top:1px solid var(--border-subtle);}
        .ax-sources>a{display:flex;align-items:center;gap:8px;font-size:11.5px;color:var(--text-secondary);
          background:var(--bg-surface);border:1px solid var(--border-subtle);border-radius:999px;
          padding:5px 12px 5px 8px;text-decoration:none;opacity:.7;
          transition:opacity var(--dur-fast) ease,border-color var(--dur-fast) ease;}
        .ax-sources>a:hover{color:var(--text-primary);border-color:var(--border-mid);opacity:1;text-decoration:none;}
        .ax-sources img{width:16px;height:16px;border-radius:4px;}
        /* ── Reading mode ────────────────────────────────────────────────────────────── */
        .ax-article{max-width:68ch;margin:0 auto;font-size:15px;line-height:1.68;}
        .ax-article h2{font-size:19px;margin:28px 0 10px;}
        .ax-article h3{font-size:15.5px;margin:22px 0 8px;}
        .ax-article p{margin:0 0 14px;color:#D9D9E0;}
        /* ── Tabs ────────────────────────────────────────────────────────────────────── */
        .ax-tabs{display:flex;gap:6px;margin:0 0 18px;border-bottom:1px solid var(--border-subtle);padding-bottom:0;}
        .ax-tab{font:600 13px var(--font-text);color:var(--text-secondary);background:none;border:none;
          padding:9px 14px;cursor:pointer;border-bottom:2px solid transparent;margin-bottom:-1px;
          transition:color var(--dur-fast) ease;}
        .ax-tab:hover{color:var(--text-primary);}
        .ax-tab.active{color:var(--violet-500);border-bottom-color:var(--violet-500);}
        .ax-tabpane{display:none;}
        .ax-tabpane.active{display:block;animation:ax-in var(--dur-std) ease backwards;}
        /* ── Living canvas controls ──────────────────────────────────────────────────── */
        .ax-input,.ax-textarea,.ax-select{width:100%;background:var(--bg-base);color:var(--text-primary);
          border:1px solid var(--border-mid);border-radius:var(--radius-md);padding:10px 12px;font:inherit;
          outline:none;transition:border-color var(--dur-fast) ease;}
        .ax-input:focus,.ax-textarea:focus,.ax-select:focus{border-color:var(--violet-500);}
        .ax-textarea{min-height:84px;resize:vertical;}
        .ax-field-row{display:flex;flex-direction:column;gap:6px;margin:0 0 14px;}
        .ax-field-row>label{font-size:11px;font-weight:700;letter-spacing:.05em;text-transform:uppercase;
          color:var(--text-muted);}
        .ax-btn{background:var(--violet-500);color:#fff;border:none;border-radius:var(--radius-md);padding:10px 18px;
          font:600 13.5px var(--font-text);cursor:pointer;transition:background var(--dur-fast) ease;}
        .ax-btn:hover{background:var(--violet-400);}
        .ax-btn:active{transform:scale(.97);}
        .ax-btn-ghost{background:var(--bg-surface);color:var(--text-primary);border:1px solid var(--border-mid);}
        .ax-btn-ghost:hover{background:var(--bg-elevated);}
        .ax-slider{-webkit-appearance:none;width:100%;height:6px;border-radius:3px;
          background:rgba(255,255,255,.10);outline:none;}
        .ax-slider::-webkit-slider-thumb{-webkit-appearance:none;width:18px;height:18px;border-radius:50%;
          background:var(--violet-500);border:3px solid var(--bg-base);cursor:pointer;box-shadow:var(--shadow-sm);}
        .ax-result{font-size:34px;font-weight:700;letter-spacing:-.02em;color:var(--violet-500);
          font-variant-numeric:tabular-nums;margin:10px 0;}
        .ax-keypad{display:grid;grid-template-columns:repeat(auto-fit,minmax(64px,1fr));gap:8px;}
        .ax-keypad>button{aspect-ratio:1.6;font-size:16px;}
        /* ── Gallery ─────────────────────────────────────────────────────────────────── */
        .ax-gallery{column-count:3;column-gap:14px;}
        @media (max-width:900px){.ax-gallery{column-count:2;}}
        .ax-gallery figure{margin:0 0 14px;break-inside:avoid;animation:ax-in .5s var(--ease-enter) backwards;}
        .ax-gallery img{display:block;width:100%;border-radius:var(--radius-md);border:1px solid var(--border-subtle);
          cursor:zoom-in;transition:transform var(--dur-fast) ease,border-color var(--dur-fast) ease;
          background:var(--bg-elevated);}
        .ax-gallery img:hover{transform:scale(1.015);border-color:var(--border-mid);}
        .ax-gallery figcaption{color:var(--text-secondary);font-size:11.5px;margin-top:6px;line-height:1.4;}
        .ax-lightbox{position:fixed;inset:0;z-index:99;background:rgba(8,8,12,.92);display:flex;
          flex-direction:column;align-items:center;justify-content:center;cursor:zoom-out;
          animation:ax-in var(--dur-fast) ease backwards;}
        .ax-lightbox img{max-width:92vw;max-height:84vh;border-radius:var(--radius-md);box-shadow:var(--shadow-lg);}
        .ax-lightbox-cap{color:var(--text-primary);font-size:13px;margin-top:14px;max-width:80vw;text-align:center;}
        /* ── Selection chip ──────────────────────────────────────────────────────────── */
        .ax-askchip{position:absolute;z-index:98;font:600 11.5px var(--font-text);
          color:#fff;background:var(--violet-500);border:none;border-radius:999px;padding:6px 13px;
          cursor:pointer;box-shadow:var(--shadow-md);animation:ax-in .18s ease backwards;}
        .ax-askchip:hover{background:var(--violet-400);}
        /* ── Timeline ────────────────────────────────────────────────────────────────── */
        .ax-timeline{position:relative;padding-left:26px;}
        .ax-timeline::before{content:"";position:absolute;left:7px;top:4px;bottom:4px;width:2px;
          background:linear-gradient(180deg,var(--violet-500),rgba(124,92,255,.08));border-radius:1px;}
        .ax-tl-item{position:relative;margin:0 0 22px;animation:ax-in .5s var(--ease-enter) backwards;}
        .ax-tl-item::before{content:"";position:absolute;left:-24px;top:5px;width:9px;height:9px;
          border-radius:50%;background:var(--violet-500);border:2px solid var(--bg-base);
          box-shadow:0 0 6px rgba(124,92,255,.5);}
        .ax-tl-date{color:var(--violet-500);font-size:11px;font-weight:700;letter-spacing:.06em;
          text-transform:uppercase;margin-bottom:3px;}
        .ax-tl-item h3{margin:0 0 4px;font-size:14.5px;}
        .ax-tl-item p{margin:0;color:var(--text-secondary);font-size:13px;}
        /* ── Kanban ───────────────────────────────────────────────────────────────────── */
        .ax-kanban{display:flex;gap:14px;overflow-x:auto;padding-bottom:8px;align-items:flex-start;}
        .ax-kanban-col{flex:0 0 250px;background:var(--bg-elevated);border:1px solid var(--border-subtle);
          border-radius:var(--radius);padding:12px;}
        .ax-kanban-col h3{margin:2px 4px 10px;font-size:11.5px;font-weight:700;letter-spacing:.06em;
          text-transform:uppercase;color:var(--text-muted);}
        .ax-kanban-card{background:var(--bg-surface);border:1px solid var(--border-subtle);
          border-radius:var(--radius-md);padding:10px 12px;margin-bottom:8px;font-size:13px;
          animation:ax-in var(--dur-std) ease backwards;}
        /* ── Diff ────────────────────────────────────────────────────────────────────── */
        .ax-diff{display:grid;grid-template-columns:1fr 1fr;gap:14px;}
        .ax-diff-old,.ax-diff-new{border-radius:var(--radius);padding:16px;border:1px solid;}
        .ax-diff-old{background:rgba(248,113,113,.07);border-color:rgba(248,113,113,.25);}
        .ax-diff-new{background:rgba(52,211,153,.08);border-color:rgba(52,211,153,.28);}
        .ax-diff-old>h3,.ax-diff-new>h3{margin:0 0 10px;font-size:11.5px;font-weight:700;
          letter-spacing:.06em;text-transform:uppercase;}
        .ax-diff-old>h3{color:var(--down);} .ax-diff-new>h3{color:var(--up);}
        /* ── Source strip ────────────────────────────────────────────────────────────── */
        .ax-source{display:flex;align-items:center;gap:8px;margin-bottom:12px;}
        .ax-source img{width:18px;height:18px;border-radius:4px;flex:none;background:#fff1;}
        .ax-source-name{font-size:12px;color:var(--text-secondary);font-weight:600;}
        /* ── Headlines + snippets ────────────────────────────────────────────────────── */
        .ax-headline{font-size:16px;font-weight:600;line-height:1.32;margin:0 0 9px;
          display:-webkit-box;-webkit-line-clamp:3;-webkit-box-orient:vertical;overflow:hidden;}
        .ax-headline a{color:var(--text-primary);text-decoration:none;transition:color var(--dur-fast) ease;}
        .ax-card:hover .ax-headline a,.ax-headline a:hover{color:#fff;}
        .ax-snippet{color:var(--text-secondary);font-size:13px;line-height:1.5;margin:0;
          display:-webkit-box;-webkit-line-clamp:3;-webkit-box-orient:vertical;overflow:hidden;}
        .ax-meta{color:var(--text-muted);font-size:11.5px;margin-top:auto;padding-top:12px;}
        a{color:var(--violet-500);text-decoration:none;} a:hover{text-decoration:underline;}
        /* ── Table — 13px tabular-nums ───────────────────────────────────────────────── */
        .ax-table{width:100%;border-collapse:collapse;font-size:13px;font-variant-numeric:tabular-nums;
          border:1px solid var(--border-subtle);border-radius:var(--radius);overflow:hidden;}
        .ax-table th,.ax-table td{text-align:left;padding:10px 14px;border-bottom:1px solid var(--border-subtle);}
        .ax-table thead th{position:sticky;top:0;background:var(--bg-elevated);color:var(--text-muted);font-weight:700;
          font-size:11px;letter-spacing:1.2px;text-transform:uppercase;}
        .ax-table tbody tr:last-child td{border-bottom:none;}
        .ax-table tbody tr:nth-child(odd){background:rgba(255,255,255,.015);}
        .ax-table tbody tr:hover{background:rgba(255,255,255,.03);}
        .ax-table .num,.ax-table .ax-num{text-align:right;font-variant-numeric:tabular-nums;
          font-family:var(--font-mono);font-size:13px;}
        /* ── Panel ───────────────────────────────────────────────────────────────────── */
        .ax-panel{background:var(--bg-surface);border:1px solid var(--border-subtle);
          border-radius:var(--radius);padding:20px;margin-block:var(--sp3);}
        canvas{max-width:100%;}
        h1,h2,h3{letter-spacing:-.01em;}
        /* ── Skeleton shimmer ────────────────────────────────────────────────────────── */
        @keyframes ax-shimmer{from{background-position:-200% 0}to{background-position:200% 0}}
        .ax-loading{
          background:linear-gradient(90deg,rgba(255,255,255,.04) 25%,rgba(255,255,255,.09) 50%,rgba(255,255,255,.04) 75%);
          background-size:200% 100%;
          animation:ax-shimmer 1.6s linear infinite;
          border-radius:8px;pointer-events:none;}
        .ax-chart-skel{min-height:120px;}
        @keyframes ax-dot-pulse{0%,100%{opacity:.35}50%{opacity:1}}
        .ax-live-dot-pulse{animation:ax-dot-pulse 1.6s ease-in-out infinite;}
        /* ── LIVE pill — violet punctuation ──────────────────────────────────────────── */
        @keyframes ax-live-blink{0%,100%{opacity:.45}50%{opacity:1}}
        .ax-live-pill{display:inline-flex;align-items:center;gap:5px;
          font-size:10px;font-weight:700;letter-spacing:.09em;text-transform:uppercase;
          color:rgba(124,92,255,.85);background:rgba(124,92,255,.10);
          border:1px solid var(--border-violet);border-radius:999px;
          padding:3px 9px;margin-left:10px;vertical-align:middle;flex-shrink:0;}
        .ax-live-dot{width:6px;height:6px;border-radius:50%;background:var(--up);flex-shrink:0;
          animation:ax-live-blink 2s ease-in-out infinite;}
        /* ── Empty value affordance ───────────────────────────────────────────────────── */
        .ax-empty{color:var(--text-muted);font-variant-numeric:tabular-nums;}
        /* ── Widget mode ─────────────────────────────────────────────────────────────── */
        body.ax-mode-widget .ax-shell{padding:12px 12px 16px;}
        body.ax-mode-widget .ax-header{margin-bottom:var(--sp3);}
        body.ax-mode-widget .ax-title{font-size:14px;font-weight:700;}
        body.ax-mode-widget .ax-title::before{width:6px;height:6px;margin-right:6px;}
        body.ax-mode-widget .ax-stat{font-size:clamp(18px,3vw,28px);}
        body.ax-mode-widget .ax-grid{grid-template-columns:1fr!important;}
        body.ax-mode-widget .ax-bento{grid-template-columns:1fr!important;}
        body.ax-mode-widget .ax-table{font-size:12px;}
        body.ax-mode-widget .ax-table th,.ax-mode-widget .ax-table td{padding:6px 10px;}
        body.ax-mode-widget .ax-card.ax-lead{display:none;}
        body.ax-mode-widget .ax-badge{font-size:10px;}
        body.ax-mode-widget .ax-card{padding:12px 12px 14px;border-radius:var(--radius-md);}
        /* ── Scrollbar ───────────────────────────────────────────────────────────────── */
        ::-webkit-scrollbar{width:11px;height:11px;}
        ::-webkit-scrollbar-thumb{background:#2A2A36;border-radius:8px;border:3px solid var(--bg-base);}
        ::-webkit-scrollbar-thumb:hover{background:#3A3A48;}
        ::-webkit-scrollbar-track{background:transparent;}
        """;
}
