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
    /// <summary>
    /// Wraps a model-produced content fragment in the Axon design-system shell. <paramref name="title"/> renders
    /// as the page header.
    ///
    /// <para>§12 CSP hardening: the model-authored fragment (script tags included) used to be injected directly
    /// into the TOP-LEVEL WebView2 document, where <c>window.chrome.webview</c> lives unguarded — any script in
    /// an untrusted board could message the real host bridge directly, under no CSP at all. It now renders
    /// inside a <c>sandbox="allow-scripts"</c> iframe (deliberately WITHOUT <c>allow-same-origin</c> ⇒ an opaque
    /// origin with no <c>window.chrome</c> access) under a <c>default-src 'none'</c> CSP — the exact mechanism
    /// <c>CanvasTemplateSpec.BuildAppMode</c> already uses for app-mode boards (identical CSP string). The
    /// existing click-to-ask / onclick-neutralization / lightbox / selection / tabs behaviors keep working: they
    /// run INSIDE the iframe (see <see cref="IframeBridgeJs"/> / <see cref="IframeSelectionJs"/>) and post to
    /// <c>window.parent</c> instead of touching <c>window.chrome.webview</c> directly; <see cref="HostForwarderJs"/>
    /// is the ONLY top-level script that still calls the real bridge, and only for a length-capped string it
    /// received via <c>postMessage</c> FROM this page's own iframe (source-checked against the iframe's live,
    /// freshly-looked-up <c>contentWindow</c> — so it stays correct across a later morph too).</para>
    /// </summary>
    public static string Build(string? title, string? modelHtml)
    {
        string body = ExtractBody(modelHtml ?? string.Empty);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Axon" : title!.Trim());
        return
            "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
            "<meta name=\"color-scheme\" content=\"dark\">" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<title>" + safeTitle + "</title>" + // also the Axon.save/load state namespace
            "<style>" + Css + "</style></head>" +
            // Default the legacy (non-spec) canvas to the product 'ops' theme; a spec board
            // stamps ops|hud from spec.theme in CanvasTemplateSpec.
            "<body class=\"ax-theme-ops\"><div class=\"ax-shell\">" + BuildShellInnerSandboxed(title, body) + "</div>" +
            "<script>" + UpdateJs + HostForwarderJs + "</script></body></html>";
    }

    /// <summary>
    /// UNSANDBOXED shell inner markup (header + raw content) — kept for API/behavioral back-compat where a
    /// caller needs the literal fragment (e.g. the phone-relay's "identity, no wrapping" contract for a full
    /// spec document). NOT used by <see cref="Build"/> anymore for the legacy fragment path — see
    /// <see cref="BuildShellInnerSandboxed"/>.
    /// </summary>
    public static string BuildShellInner(string? title, string? modelHtml)
    {
        string body = ExtractBody(modelHtml ?? string.Empty);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Axon" : title!.Trim());
        return
            "<header class=\"ax-header\"><div class=\"ax-title\">" + safeTitle + "</div></header>" +
            "<main class=\"ax-content\">" + body + "</main>";
    }

    /// <summary>
    /// SANDBOXED counterpart to <see cref="BuildShellInner"/>: same header + <c>.ax-content</c> shape, but the
    /// fragment renders inside the §12-hardened iframe (see <see cref="Build"/>'s remarks) instead of being
    /// injected raw into the document. <paramref name="modelHtml"/> may be raw model output OR an
    /// already-<see cref="ExtractBody"/>-ed fragment (idempotent, mirroring <see cref="BuildShellInner"/>).
    ///
    /// <para><b>Morph-path note (W11 merge notes):</b> <c>CanvasWindow.xaml.cs</c>'s legacy-morph branch calls
    /// the UNSANDBOXED <see cref="BuildShellInner"/> directly into a LIVE page's <c>axUpdate</c> — that call
    /// site is outside this file's owned region. Swapping it to call this method instead closes the same CSP
    /// hole on every in-place refresh, not just the first navigate.</para>
    /// </summary>
    public static string BuildShellInnerSandboxed(string? title, string? modelHtml)
    {
        string body = ExtractBody(modelHtml ?? string.Empty);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Axon" : title!.Trim());
        return
            "<header class=\"ax-header\"><div class=\"ax-title\">" + safeTitle + "</div></header>" +
            "<main class=\"ax-content\">" + BuildSandboxedFrame(safeTitle, body) + "</main>";
    }

    /// <summary>Builds the sandboxed iframe (CSP-locked <c>srcdoc</c> document) that hosts the model fragment.</summary>
    private static string BuildSandboxedFrame(string safeTitle, string body)
    {
        string iframeDoc =
            "<!doctype html><html><head><meta charset=\"utf-8\">" + IframeCsp + ChartPreload(body) +
            "<style>" + Css + "</style></head>" +
            "<body class=\"ax-theme-ops\">" + body +
            "<script>" + AxStateJs + IframeBridgeJs + LightboxJs + IframeSelectionJs + TabsJs + "</script>" +
            "</body></html>";
        string srcdoc = WebUtility.HtmlEncode(iframeDoc);
        return
            "<iframe id=\"ax-legacy-frame\" title=\"" + safeTitle + "\" sandbox=\"allow-scripts\" " +
            "style=\"width:100%;min-height:160px;border:0;display:block\" srcdoc=\"" + srcdoc + "\"></iframe>";
    }

    /// <summary>
    /// The CSP applied INSIDE the legacy sandboxed iframe — identical posture to
    /// <c>CanvasTemplateSpec.BuildAppMode</c>'s app-mode CSP: no network fetch of any kind, only inline
    /// script/style, and images from data: URIs or https:. §12 note: this is defense-in-depth ON TOP OF the
    /// sandbox attribute (no allow-same-origin, so no window.chrome access) — the sandbox attribute is what
    /// actually stops the fragment reaching the real host bridge; the CSP additionally stops it exfiltrating
    /// via fetch/XHR/WebSocket/beacon or loading third-party script.
    /// </summary>
    private const string IframeCsp =
        "<meta http-equiv=\"Content-Security-Policy\" content=\"" +
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: https:;\">";

    /// <summary>
    /// Ask-bridge + auto-resize reporting that runs INSIDE the sandboxed legacy iframe. Same click-to-ask /
    /// onclick-neutralization behavior as <see cref="AskBridgeJs"/>, but relays through
    /// <c>window.parent.postMessage</c> instead of <c>window.chrome.webview.postMessage</c> — a sandboxed
    /// cross-origin iframe has no <c>window.chrome</c>; only the host page (via <see cref="HostForwarderJs"/>)
    /// can reach the real WebView2 bridge. Also reports this document's content height on load/resize so the
    /// host can size the (otherwise 0-height) iframe to fit — legacy boards are ordinary scrolling pages, not
    /// fixed-size app-mode widgets.
    /// </summary>
    private const string IframeBridgeJs = """
        document.addEventListener('click', function (e) {
          var el = e.target && e.target.closest ? e.target.closest('[data-ask]') : null;
          if (!el || !el.getAttribute('data-ask')) return;
          window.parent.postMessage({ axAsk: String(el.getAttribute('data-ask')).slice(0, 500) }, '*');
          if (el.classList && el.classList.contains('ax-action')) {
            var orig = el.textContent;
            el.classList.add('ax-sent');
            el.textContent = '✓ ' + orig;
            setTimeout(function () { el.classList.remove('ax-sent'); el.textContent = orig; }, 1200);
          }
          e.preventDefault();
        });
        document.addEventListener('click', function (e) {
          var el = e.target && e.target.closest ? e.target.closest('[onclick]') : null;
          if (!el) return;
          var oc = el.getAttribute('onclick') || '';
          var m = oc.match(/^\s*([A-Za-z_$][\w$]*)\s*\(\s*['"]([^'"]*)['"]/);
          if (!m || typeof window[m[1]] === 'function') return;
          try { el.onclick = null; el.removeAttribute('onclick'); } catch (err) {}
          var txt = (m[2] || (el.textContent || '').trim()).slice(0, 200);
          if (txt) window.parent.postMessage({ axAsk: ('open ' + txt).slice(0, 500) }, '*');
        }, true);
        (function () {
          function report() {
            try { window.parent.postMessage({ axSize: document.documentElement.scrollHeight }, '*'); }
            catch (e) {}
          }
          document.addEventListener('DOMContentLoaded', report);
          window.addEventListener('load', report);
          setTimeout(report, 50);
          setTimeout(report, 400);
          if (window.ResizeObserver) { new ResizeObserver(report).observe(document.documentElement); }
          else { setInterval(report, 1000); }
        })();
        """;

    /// <summary>
    /// Selection-to-ask that runs INSIDE the sandboxed legacy iframe — same behavior as <see cref="SelectionJs"/>
    /// (floating "Ask Axon" chip on a text selection), but relays through <c>window.parent.postMessage</c>
    /// instead of calling <c>window.chrome.webview.postMessage</c> directly (unreachable from a sandboxed
    /// cross-origin iframe). See <see cref="HostForwarderJs"/> for the receiving end.
    /// </summary>
    private const string IframeSelectionJs = """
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
                window.parent.postMessage({ axAsk:
                  '[The user selected this text on the board and wants to know more] ' + text.slice(0, 380) }, '*');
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

    /// <summary>
    /// Top-level forwarder script — the ONLY code in the shell allowed to touch <c>window.chrome.webview</c>.
    /// Listens for <c>message</c> events, checked against the LIVE legacy iframe's <c>contentWindow</c> (looked
    /// up FRESH per-message, not cached, so it stays correct across a morph that replaces the iframe element —
    /// see <see cref="BuildShellInnerSandboxed"/>'s remarks), and either relays a length-capped ask string to
    /// the real bridge or sizes the iframe to the fragment's reported content height.
    /// </summary>
    private const string HostForwarderJs = """
        (function () {
          window.addEventListener('message', function (e) {
            var frame = document.getElementById('ax-legacy-frame');
            if (!frame || e.source !== frame.contentWindow || !e.data || typeof e.data !== 'object') return;
            if (typeof e.data.axAsk === 'string' && window.chrome && window.chrome.webview) {
              window.chrome.webview.postMessage(e.data.axAsk.slice(0, 500));
            }
            if (typeof e.data.axSize === 'number' && e.data.axSize > 0) {
              frame.style.height = Math.ceil(e.data.axSize) + 'px';
            }
          });
        })();
        """;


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
        // Model-authored boards sometimes use inline onclick="openFolder('X')" calling functions the sandbox
        // never defines — the click throws ReferenceError and does NOTHING ("I click and nothing loads",
        // live 13:33). In the CAPTURE phase (before the inline handler runs at the target) neutralize such a
        // handler and route its argument (or the element's text) to Axon as an ask, so the click DOES
        // something. A defined function (a real interactive widget/game) is left completely untouched.
        document.addEventListener('click', function (e) {
          var el = e.target && e.target.closest ? e.target.closest('[onclick]') : null;
          if (!el) return;
          var oc = el.getAttribute('onclick') || '';
          var m = oc.match(/^\s*([A-Za-z_$][\w$]*)\s*\(\s*['"]([^'"]*)['"]/);
          if (!m || typeof window[m[1]] === 'function') return; // real function → let its own handler run
          try { el.onclick = null; el.removeAttribute('onclick'); } catch (err) {}
          var txt = (m[2] || (el.textContent || '').trim()).slice(0, 200);
          if (txt && window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage(('open ' + txt).slice(0, 500));
          }
        }, true);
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
    // scroll position survives). Scripts in the incoming fragment are NOT re-executed: clone-replace
    // re-running them threw on every same-board swap (top-level const/let redeclaration — observed
    // live as "Identifier 'data' has already been declared"), and chart fragments are rejected at
    // the tool gate now, so nothing legitimate needs script execution on morph.
    private const string UpdateJs = """
        window.axUpdate = function (shellInner) {
          function swap() {
            var sh = document.querySelector('.ax-shell');
            if (!sh) return;
            sh.innerHTML = shellInner;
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
            radial-gradient(ellipse 60% 40% at 20% 10%, rgba(124,92,255,.06), transparent),
            radial-gradient(ellipse 50% 35% at 80% 80%, rgba(0,210,200,.03), transparent),
            radial-gradient(ellipse 40% 30% at 60% 40%, rgba(124,92,255,.03), transparent);
          animation:ax-aurora var(--dur-ambient) ease-in-out infinite;}
        @keyframes ax-aurora{0%,100%{opacity:1}50%{opacity:.7}}
        ::selection{background:rgba(124,92,255,.22);}
        ::view-transition-old(root),::view-transition-new(root){animation-duration:.35s;}
        /* ── Shell & header ─────────────────────────────────────────────────────────── */
        .ax-shell{position:relative;z-index:1;max-width:1200px;margin:0 auto;padding:30px 34px 44px;}
        /* Header: ≤48px total, sticky, 1px --border-subtle divider below */
        .ax-header{margin:0 0 var(--sp5);position:sticky;top:0;z-index:5;
          background:linear-gradient(180deg,var(--bg-base) 72%,transparent);
          border-bottom:1px solid var(--border-subtle);padding-bottom:10px;padding-top:4px;}
        /* Header row: title + LIVE pill + updated caption on same flex line */
        .ax-header-row{display:flex;align-items:center;gap:10px;min-height:0;}
        /* Title: 18px/700 — no leading dot (removed ::before) */
        .ax-title{font-size:18px;font-weight:700;letter-spacing:-.01em;
          font-family:var(--font-display);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;
          animation:ax-in var(--dur-std) var(--ease-enter) backwards;}
        /* Updated caption: 11px muted, inline with title */
        .ax-updated-cap{font-size:11px;color:var(--text-muted);font-weight:400;flex-shrink:0;white-space:nowrap;}
        /* ── Grid ────────────────────────────────────────────────────────────────────── */
        .ax-grid{display:grid;gap:var(--gap);grid-template-columns:repeat(auto-fill,minmax(240px,1fr));}
        .ax-grid:has(> :first-child:last-child){grid-template-columns:minmax(240px,640px);justify-content:center;}
        .ax-grid:has(> :first-child:nth-last-child(2)){grid-template-columns:repeat(2,minmax(240px,480px));justify-content:center;}
        /* ── Bento 12-col grid ───────────────────────────────────────────────────────── */
        .ax-bento{display:grid;grid-template-columns:repeat(12,1fr);gap:var(--gap);}
        /* Cells stretch to their grid area; panels/cards inside must fill the cell so a
           rows:2 chart panel doesn't float in dead space beside a taller neighbour. */
        .ax-bento>div>.ax-panel,.ax-bento>div>.ax-card,.ax-bento>div>.ax-chart-panel{height:100%;box-sizing:border-box;}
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
        .ax-section-label{font-size:10px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;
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
        /* ── Stat CELL — design-v3 anti-slop: total height ≤96px, no hover-lift ──────── */
        /* stat-cell replaces the old .ax-card wrapper for stat components */
        .ax-stat-cell{
          background:var(--bg-surface);
          border:1px solid var(--border-subtle);
          border-radius:var(--radius-md);
          padding:14px 16px;
          display:flex;flex-direction:column;
          /* NO shadow, NO gradient, NO hover-lift — stats are not buttons */
          animation:ax-in var(--dur-std) var(--ease-enter) backwards;
          animation-delay:min(calc(var(--i,0) * var(--stagger-card)), calc(5 * var(--stagger-card)));}
        .ax-bento>div>.ax-stat-cell{height:100%;box-sizing:border-box;}
        /* Hero stat (rows>=2 cells): the figure scales up and the content centers vertically
           so the cell reads as a deliberate focal block, not a small stat lost in dead space. */
        .ax-stat-hero{justify-content:center;padding:20px 24px;}
        .ax-stat-hero .ax-stat{font-size:clamp(40px,5vw,56px);letter-spacing:-.03em;}
        .ax-stat-hero .ax-stat-label{font-size:11px;margin-bottom:6px;}
        /* Stat figure: clamp 24-32px, font-variation wght 600, tabular-nums */
        .ax-stat{font-size:clamp(24px,3vw,32px);font-weight:600;letter-spacing:-.02em;
          font-family:var(--font-display);font-variation-settings:'wght' 600,'opsz' 36;
          font-variant-numeric:tabular-nums;line-height:1.1;margin:2px 0 2px;}
        .ax-stat-label{color:var(--text-muted);font-size:10px;font-weight:600;letter-spacing:.08em;
          text-transform:uppercase;margin-bottom:2px;}
        .ax-stat-row{display:flex;align-items:baseline;gap:0;flex-wrap:nowrap;}
        /* Unit — inline 13px suffix of the figure: "7,368.32 USD", 4px gap */
        .ax-stat-unit{font-size:13px;color:var(--text-secondary);margin-left:4px;
          font-variant-numeric:tabular-nums;flex-shrink:0;}
        /* Auto-tone: finance figures color the NUMBER itself */
        .ax-stat.ax-tone-up{color:var(--up);}
        .ax-stat.ax-tone-down{color:var(--down);}
        /* Delta chip — right-aligned on the figure line, 11px pill (deltas ONLY) */
        .ax-stat-chip{display:inline-block;font-size:11px;font-weight:600;font-variant-numeric:tabular-nums;
          padding:1px 6px;border-radius:4px;margin-left:auto;flex-shrink:0;white-space:nowrap;
          background:rgba(255,255,255,.06);color:var(--text-secondary);}
        .ax-stat-chip.ax-delta-up{color:var(--up);background:var(--up-bg);}
        .ax-stat-chip.ax-delta-down{color:var(--down);background:var(--down-bg);}
        .ax-stat-bar{height:5px;border-radius:3px;background:rgba(255,255,255,.08);margin-top:var(--sp3);overflow:hidden;}
        .ax-stat-bar>div{height:100%;border-radius:3px;
          background:linear-gradient(90deg,var(--violet-500),rgba(124,92,255,.6));}
        /* Delta coloring — also used standalone */
        .ax-delta-up{color:var(--up);font-size:12px;font-variant-numeric:tabular-nums;}
        .ax-delta-down{color:var(--down);font-size:12px;font-variant-numeric:tabular-nums;}
        /* Legacy compat: old boards using ax-card for stats keep visuals via ax-card */
        .ax-stat-legacy{background:var(--bg-surface);border:1px solid var(--border-subtle);
          border-radius:var(--radius-md);padding:14px 16px;}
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
        /* ── Badges — chips not buttons: 10px caps, tone-bg+text, radius 6px ───────────── */
        /* width:fit-content + justify-self:start: a badge alone in a grid cell keeps its
           natural chip size instead of stretching into a full-width pill bar */
        .ax-badge{display:inline-block;align-self:flex-start;width:fit-content;justify-self:start;
          font-size:10px;font-weight:700;
          letter-spacing:.08em;text-transform:uppercase;color:var(--violet-400);
          background:rgba(124,92,255,.12);border:1px solid var(--border-violet);
          padding:2px 8px;border-radius:6px;margin-bottom:8px;}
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
        /* ── Progress — design-v3: 6px track, gradient fill, label+value row, ≤44px ── */
        .ax-progress-wrap{max-height:44px;}
        .ax-progress-label-row{display:flex;justify-content:space-between;align-items:center;
          margin-bottom:6px;}
        .ax-progress-label{font-size:10px;font-weight:600;letter-spacing:.08em;text-transform:uppercase;
          color:var(--text-muted);}
        .ax-progress-value{font-size:11px;font-family:var(--font-mono);color:var(--text-muted);
          font-variant-numeric:tabular-nums;}
        .ax-progress-fill{height:100%;border-radius:3px;transition:width var(--dur-std) ease;}
        /* ── Rating bar (legacy) ─────────────────────────────────────────────────────── */
        .ax-rating{display:flex;align-items:center;gap:10px;margin:2px 0;}
        .ax-rating-pill{font-size:14px;font-weight:700;color:var(--violet-500);background:rgba(124,92,255,.12);
          border-radius:8px;padding:3px 9px;font-variant-numeric:tabular-nums;flex:none;}
        .ax-rating-bar{flex:1;height:6px;border-radius:3px;background:var(--bg-elevated,rgba(255,255,255,.08));overflow:hidden;position:relative;}
        .ax-rating-bar::after{content:"";display:block;height:100%;width:calc(var(--v,0)*1%);border-radius:3px;
          background:linear-gradient(90deg,var(--violet-500,#7C5CFF),#22D3EE);}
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
        /* ── Reading mode / article — design-v3 ─────────────────────────────────────── */
        .ax-article{max-width:68ch;margin:0 auto;font-size:14px;line-height:1.65;color:var(--text-secondary);}
        .ax-article h2{font-size:16px;font-weight:700;color:var(--text-primary);margin:20px 0 8px;}
        .ax-article h3{font-size:13px;font-weight:600;text-transform:uppercase;letter-spacing:.06em;
          color:var(--text-muted);margin:16px 0 6px;}
        .ax-article p{margin:0 0 12px;color:var(--text-secondary);}
        .ax-article strong{color:var(--text-primary);}
        .ax-article code{font-family:var(--font-mono);font-size:12px;background:var(--bg-elevated);
          padding:1px 5px;border-radius:4px;color:var(--violet-300);}
        .ax-article a{color:var(--violet-300);text-decoration:none;}
        .ax-article a:hover{text-decoration:underline;}
        .ax-article ul{padding-left:18px;margin:0 0 12px;}
        .ax-article ul li::marker{color:var(--text-muted);}
        /* Legacy article sizes kept for non-v3 builds */
        .ax-article:not(.ax-article-v3){font-size:15px;line-height:1.68;}
        .ax-article:not(.ax-article-v3) h2{font-size:19px;margin:28px 0 10px;}
        .ax-article:not(.ax-article-v3) h3{font-size:15.5px;margin:22px 0 8px;text-transform:none;letter-spacing:0;}
        /* ── Tabs — design-v3: underline style, 12px/600 caps, 150ms fade pane ────── */
        .ax-tabs{display:flex;gap:0;margin:0 0 18px;border-bottom:1px solid var(--border-subtle);padding-bottom:0;}
        .ax-tab{font-size:12px;font-weight:600;text-transform:uppercase;letter-spacing:.06em;
          font-family:var(--font-text);color:var(--text-muted);background:none;border:none;
          padding:8px 12px;cursor:pointer;border-bottom:2px solid transparent;margin-bottom:-1px;
          transition:color var(--dur-fast) ease;}
        .ax-tab:hover{color:var(--text-secondary);}
        .ax-tab.active{color:var(--text-primary);border-bottom-color:var(--violet-500);}
        .ax-tabpane{display:none;}
        .ax-tabpane.active{display:block;animation:ax-in var(--dur-fast,150ms) var(--ease-micro) backwards;}
        /* ── Living canvas controls — design-v3 ──────────────────────────────────────── */
        .ax-input,.ax-textarea,.ax-select{width:100%;background:var(--bg-base);color:var(--text-primary);
          border:1px solid var(--border-mid);border-radius:var(--radius-md);padding:10px 12px;font:inherit;
          outline:none;transition:border-color var(--dur-fast) ease;}
        .ax-input:focus,.ax-textarea:focus,.ax-select:focus{border-color:var(--violet-500);}
        /* v3 input: bg-elevated, radius 8, padding 8px 12px, placeholder muted, focus ring */
        .ax-input-v3{background:var(--bg-elevated);border:1px solid var(--border-subtle);
          border-radius:8px;padding:8px 12px;font-size:13px;font-family:var(--font-text);color:var(--text-primary);}
        .ax-input-v3::placeholder{color:var(--text-muted);}
        .ax-input-v3:focus{border-color:var(--violet-300);
          box-shadow:0 0 0 3px rgba(124,92,255,.15);outline:none;}
        .ax-textarea{min-height:84px;resize:vertical;}
        .ax-field-row{display:flex;flex-direction:column;gap:6px;margin:0 0 14px;}
        .ax-field-row>label{font-size:11px;font-weight:700;letter-spacing:.05em;text-transform:uppercase;
          color:var(--text-muted);}
        /* Button — design-v3: primary violet-500 bg, 13px/600, radius 8, padding 8px 14px */
        .ax-btn{background:var(--violet-500);color:#fff;border:none;border-radius:8px;padding:8px 14px;
          font:600 13px var(--font-text);cursor:pointer;transition:background 120ms var(--ease-micro);}
        .ax-btn:hover{background:var(--violet-400);}
        .ax-btn:active{transform:scale(.97);}
        /* Ghost variant: hairline border, --text-secondary, hover --bg-elevated */
        .ax-btn-ghost{background:transparent;color:var(--text-secondary);
          border:1px solid var(--border-mid);border-radius:8px;}
        .ax-btn-ghost:hover{background:var(--bg-elevated);color:var(--text-primary);}
        .ax-slider{-webkit-appearance:none;width:100%;height:6px;border-radius:3px;
          background:rgba(255,255,255,.10);outline:none;}
        .ax-slider::-webkit-slider-thumb{-webkit-appearance:none;width:18px;height:18px;border-radius:50%;
          background:var(--violet-500);border:3px solid var(--bg-base);cursor:pointer;box-shadow:var(--shadow-sm);}
        .ax-result{font-size:34px;font-weight:700;letter-spacing:-.02em;color:var(--violet-500);
          font-variant-numeric:tabular-nums;margin:10px 0;}
        .ax-keypad{display:grid;grid-template-columns:repeat(auto-fit,minmax(64px,1fr));gap:8px;}
        .ax-keypad>button{aspect-ratio:1.6;font-size:16px;}
        /* ── Gallery — design-v3: grid layout, radius 8/10, hover scale ────────────── */
        /* Single-image: legacy column layout */
        .ax-gallery{column-count:3;column-gap:14px;}
        @media (max-width:900px){.ax-gallery{column-count:2;}}
        .ax-gallery figure{margin:0 0 14px;break-inside:avoid;animation:ax-in .5s var(--ease-enter) backwards;}
        .ax-gallery img{display:block;width:100%;border-radius:var(--radius-md);border:1px solid var(--border-subtle);
          cursor:zoom-in;transition:transform var(--dur-fast) ease,border-color var(--dur-fast) ease;
          background:var(--bg-elevated);}
        .ax-gallery img:hover{transform:scale(1.015);border-color:var(--border-mid);}
        .ax-gallery figcaption{color:var(--text-secondary);font-size:11.5px;margin-top:6px;line-height:1.4;}
        /* Grid gallery (design-v3) */
        .ax-gallery-grid{column-count:unset;display:grid;grid-template-columns:repeat(4,1fr);gap:8px;}
        @media (max-width:560px){.ax-gallery-grid{grid-template-columns:repeat(2,1fr);}}
        .ax-gallery-grid figure{margin:0;break-inside:unset;}
        .ax-gallery-cell-img{border-radius:8px !important;transition:transform 120ms ease,border-color 120ms ease !important;}
        .ax-gallery-cell-img:hover{transform:scale(1.02) !important;}
        /* Single image v3: radius 10, border-subtle */
        .ax-img-v3{border-radius:10px !important;}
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
        /* ── Timeline — design-v3: left rail, tone dots, no boxes ──────────────────── */
        .ax-timeline{position:relative;padding-left:80px;}
        .ax-timeline::before{content:"";position:absolute;left:64px;top:6px;bottom:6px;width:2px;
          background:var(--border-mid,rgba(255,255,255,.10));border-radius:1px;}
        .ax-tl-item{position:relative;margin:0 0 10px;display:flex;align-items:flex-start;gap:0;}
        .ax-tl-dot{position:absolute;left:-16px;top:4px;width:8px;height:8px;border-radius:50%;
          background:var(--violet-500,#7C5CFF);flex-shrink:0;
          box-shadow:0 0 0 2px var(--bg-base,#0B0B10);}
        .ax-tl-date{position:absolute;left:-80px;top:1px;width:64px;font-size:11px;
          font-family:var(--font-mono);color:var(--text-muted);text-align:right;white-space:nowrap;}
        .ax-tl-content{flex:1;min-width:0;}
        .ax-tl-title{font-size:13px;font-weight:600;color:var(--text-primary);line-height:1.3;margin-bottom:2px;}
        .ax-tl-body{font-size:12px;color:var(--text-secondary);line-height:1.5;}
        /* Legacy timeline selectors — kept for backward compat with non-spec HTML */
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
        /* ── List — design-v3: row-separated flat list, no boxed cards ─────────────── */
        .ax-list{display:flex;flex-direction:column;}
        .ax-list-row{display:flex;align-items:center;gap:12px;padding:10px 4px;
          border-bottom:1px solid var(--border-subtle);
          transition:background var(--dur-fast,120ms) var(--ease-micro) ease;
          text-decoration:none;color:inherit;}
        .ax-list-row:last-child{border-bottom:none;}
        .ax-list-row:hover{background:var(--bg-elevated);}
        a.ax-list-row{cursor:pointer;}
        .ax-list-row-action{cursor:pointer;}
        .ax-card-action{cursor:pointer;}
        .ax-list-thumb{width:40px;height:40px;border-radius:8px;object-fit:cover;flex-shrink:0;
          background:var(--bg-elevated);}
        .ax-list-body{flex:1;min-width:0;}
        .ax-list-title{font-size:14px;font-weight:600;color:var(--text-primary);line-height:1.3;
          display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden;}
        .ax-list-sub{font-size:12px;color:var(--text-secondary);
          white-space:nowrap;overflow:hidden;text-overflow:ellipsis;margin-top:2px;}
        .ax-list-meta{font-size:11px;color:var(--text-muted);flex-shrink:0;
          font-variant-numeric:tabular-nums;white-space:nowrap;text-align:right;}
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
        /* ── Chart panel — design-v3: tight padding, ONE shadow, hairline border ──────── */
        /* .ax-chart-panel replaces .ax-panel for chart components */
        .ax-chart-panel{background:var(--bg-surface);border:1px solid var(--border-subtle);
          border-radius:var(--radius);padding:8px 8px 4px;
          box-shadow:var(--shadow-sm);display:flex;flex-direction:column;}
        .ax-bento>div>.ax-chart-panel{height:100%;box-sizing:border-box;}
        /* Title row inside chart panel: 11px caps label left + latest value right */
        .ax-chart-title-row{display:flex;align-items:center;justify-content:space-between;
          padding:0 4px 4px;flex-shrink:0;}
        .ax-chart-label{font-size:11px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;
          color:var(--text-muted);}
        .ax-chart-latest{font-size:13px;font-family:var(--font-mono);font-weight:500;
          color:var(--text-primary);font-variant-numeric:tabular-nums;}
        /* Chart skeleton re-uses chart-panel container */
        .ax-chart-skel{min-height:120px;}
        /* ── Section strip — borderless uniform row: hairline separators, no card boxes ── */
        .ax-section-strip .ax-stat-cell{
          background:none;border:none;border-radius:0;padding:12px 16px;
          border-right:1px solid var(--border-subtle);}
        .ax-section-strip .ax-stat-cell:last-child{border-right:none;}
        /* ── Panel (legacy) ──────────────────────────────────────────────────────────── */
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
          border:1px solid var(--border-violet);border-radius:6px;
          padding:2px 8px;flex-shrink:0;}
        .ax-live-dot{width:6px;height:6px;border-radius:50%;background:var(--up);flex-shrink:0;
          animation:ax-live-blink 2s ease-in-out infinite;}
        /* ── Empty value affordance ───────────────────────────────────────────────────── */
        .ax-empty{color:var(--text-muted);font-variant-numeric:tabular-nums;}
        /* ── Widget mode ─────────────────────────────────────────────────────────────── */
        body.ax-mode-widget .ax-shell{padding:12px 12px 16px;}
        body.ax-mode-widget .ax-header{margin-bottom:var(--sp3);}
        body.ax-mode-widget .ax-title{font-size:13px;font-weight:700;}
        body.ax-mode-widget .ax-stat{font-size:clamp(18px,3vw,24px);}
        body.ax-mode-widget .ax-grid{grid-template-columns:1fr!important;}
        body.ax-mode-widget .ax-bento{grid-template-columns:1fr!important;}
        body.ax-mode-widget .ax-table{font-size:12px;}
        body.ax-mode-widget .ax-table th,.ax-mode-widget .ax-table td{padding:6px 10px;}
        body.ax-mode-widget .ax-card.ax-lead{display:none;}
        body.ax-mode-widget .ax-badge{font-size:10px;}
        body.ax-mode-widget .ax-card{padding:12px 12px 14px;border-radius:var(--radius-md);}
        body.ax-mode-widget .ax-stat-cell{padding:10px 12px;}
        /* ── Media (video / embed / audio) ───────────────────────────────────────────── */
        .ax-media-panel{position:relative;width:100%;aspect-ratio:16/9;background:#000;
          border:1px solid var(--border-subtle);border-radius:var(--radius);overflow:hidden;
          box-shadow:var(--shadow-md);}
        /* In a bento cell, fill the cell's height (set by grid-row span) instead of 16:9. */
        .ax-bento>div>.ax-media-panel{height:100%;aspect-ratio:auto;}
        .ax-media-panel.ax-audio-panel{aspect-ratio:auto;background:var(--bg-surface);padding:14px 16px;
          box-shadow:var(--shadow-sm);}
        .ax-video,.ax-embed{display:block;width:100%;height:100%;border:0;background:#000;}
        .ax-video{object-fit:contain;}
        .ax-audio{width:100%;margin-top:10px;}
        .ax-np-title{font-size:13px;font-weight:600;color:var(--text-primary);
          white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}
        /* Graceful fallback: poster (dimmed) + a pill caption when a stream is dead/unsupported. */
        .ax-media-fallback{position:absolute;inset:0;display:flex;flex-direction:column;
          align-items:center;justify-content:center;gap:10px;background:var(--bg-elevated);}
        .ax-media-fallback img{position:absolute;inset:0;width:100%;height:100%;object-fit:cover;opacity:.5;}
        .ax-media-fallback-cap{position:relative;z-index:1;font-size:12px;color:var(--text-secondary);
          background:rgba(0,0,0,.55);padding:6px 12px;border-radius:999px;}
        /* ── Scrollbar ───────────────────────────────────────────────────────────────── */
        ::-webkit-scrollbar{width:11px;height:11px;}
        ::-webkit-scrollbar-thumb{background:#2A2A36;border-radius:8px;border:3px solid var(--bg-base);}
        ::-webkit-scrollbar-thumb:hover{background:#3A3A48;}
        ::-webkit-scrollbar-track{background:transparent;}
        ::-webkit-scrollbar-thumb{background:linear-gradient(180deg,#1b2b30,#142025);
          border:3px solid var(--bg-base);}
        ::-webkit-scrollbar-thumb:hover{background:linear-gradient(180deg,#22454c,#16303a);}
        /* ═══════════════════════════════════════════════════════════════════════════════
           THEME LAYER — the app owns ONE look at a time via a body.ax-theme-* class.
           'ops' (default, C1): a restrained monochrome mission-control terminal — slate
           surfaces, hairline framing, ONE amber accent, mono microtype, NO glow/aurora/
           scanlines. 'hud': the legacy cinematic cyan look, opt back in with spec.theme.
           Structural component rules (ticker/clock/compare/section-fit/empty-state) live
           here THEME-NEUTRAL (accent via --accent); each theme adds only its decoration.
           --accent is set per theme so a shared rule tints correctly either way.
           ═══════════════════════════════════════════════════════════════════════════════ */
        /* Boot-in keyframe (used by the HUD theme's framed panels). */
        @keyframes ax-hud-in{from{opacity:0;transform:translateY(6px);clip-path:inset(0 0 100% 0)}
          to{opacity:1;transform:none;clip-path:inset(0 0 0 0)}}
        /* ── Section label + fixed-height section scroll (structural) ─────────────────── */
        .ax-section-fit{display:flex;flex-direction:column;overflow:hidden;}
        .ax-section-fit>.ax-section-label{flex:0 0 auto;}
        .ax-section-fit>.ax-panel-head{flex:0 0 auto;}
        .ax-section-fit>.ax-bento{flex:1 1 auto;min-height:0;overflow-y:auto;align-content:start;}
        .ax-section-fit>.ax-panel-body{flex:1 1 auto;min-height:0;overflow-y:auto;}
        .ax-section-fit>.ax-panel-body>.ax-bento{align-content:start;}
        /* ── List skeleton + calm empty state (structural) ───────────────────────────── */
        .ax-list-skel{opacity:.85;}
        .ax-empty-state{padding:26px 16px;text-align:center;color:var(--text-secondary);font-size:13px;
          font-family:var(--font-mono);letter-spacing:.02em;}
        /* ── Ticker — scrolling live marquee (structural) ────────────────────────────── */
        .ax-ticker{overflow:hidden;white-space:nowrap;border:1px solid var(--border-subtle);
          border-radius:var(--radius-md);background:var(--bg-surface);
          padding:9px 0;position:relative;}
        .ax-ticker::before,.ax-ticker::after{content:"";position:absolute;top:0;bottom:0;width:48px;z-index:2;pointer-events:none;}
        .ax-ticker::before{left:0;background:linear-gradient(90deg,var(--bg-base),transparent);}
        .ax-ticker::after{right:0;background:linear-gradient(270deg,var(--bg-base),transparent);}
        .ax-ticker-track{display:inline-flex;align-items:center;animation:ax-ticker-scroll 30s linear infinite;will-change:transform;}
        .ax-ticker:hover .ax-ticker-track{animation-play-state:paused;}
        @keyframes ax-ticker-scroll{from{transform:translateX(0)}to{transform:translateX(-50%)}}
        .ax-ticker-item{display:inline-flex;align-items:baseline;gap:8px;padding:0 26px;
          border-right:1px solid var(--border-subtle);font-variant-numeric:tabular-nums;}
        .ax-ticker-label{font-size:11px;font-weight:700;letter-spacing:.06em;text-transform:uppercase;
          color:var(--accent,#7C5CFF);font-family:var(--font-mono);}
        .ax-ticker-val{font-size:14px;font-weight:600;color:var(--text-primary);font-family:var(--font-mono);}
        .ax-ticker-delta{font-size:12px;font-weight:600;font-family:var(--font-mono);}
        .ax-ticker-delta.ax-delta-up{color:var(--up);} .ax-ticker-delta.ax-delta-down{color:var(--down);}
        @media (prefers-reduced-motion:reduce){.ax-ticker-track{animation:none!important;}}
        /* ── Clock — live ticking time/date (structural) ─────────────────────────────── */
        .ax-clock-wrap{display:flex;flex-direction:column;justify-content:center;height:100%;}
        .ax-clock-label{font-size:10px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;
          color:var(--accent,#7C5CFF);font-family:var(--font-mono);margin-bottom:4px;}
        .ax-clock{font-size:clamp(26px,4vw,40px);font-weight:600;letter-spacing:.02em;color:var(--text-primary);
          font-family:var(--font-mono);font-variant-numeric:tabular-nums;}
        /* ── Compare — head-to-head A vs B (structural) ──────────────────────────────── */
        .ax-compare{border:1px solid var(--border-subtle);border-radius:var(--radius);overflow:hidden;
          background:var(--bg-surface);box-shadow:var(--shadow-md);}
        .ax-compare-head{display:grid;grid-template-columns:1fr auto 1fr;align-items:center;
          padding:16px 18px;border-bottom:1px solid var(--border-subtle);}
        .ax-compare-name{display:flex;align-items:center;gap:10px;font-size:16px;font-weight:700;color:var(--text-primary);}
        .ax-compare-name:last-child{justify-content:flex-end;text-align:right;}
        .ax-compare-name img{width:32px;height:32px;border-radius:7px;object-fit:cover;}
        .ax-compare-vs{font-family:var(--font-mono);font-size:12px;font-weight:700;letter-spacing:.12em;
          color:var(--accent,#7C5CFF);padding:0 16px;}
        .ax-compare-row{display:grid;grid-template-columns:1fr auto 1fr;align-items:center;
          padding:11px 18px;border-bottom:1px solid var(--border-subtle);font-variant-numeric:tabular-nums;}
        .ax-compare-row:last-child{border-bottom:none;}
        .ax-compare-row:nth-child(even){background:rgba(255,255,255,.015);}
        .ax-compare-val{font-size:14px;color:var(--text-secondary);}
        .ax-compare-val:last-child{text-align:right;}
        .ax-compare-val.ax-compare-win{color:var(--up);font-weight:600;}
        .ax-compare-mid{font-size:11px;font-weight:600;letter-spacing:.06em;text-transform:uppercase;
          color:var(--text-muted);font-family:var(--font-mono);padding:0 18px;white-space:nowrap;}
        .ax-compare-check{color:var(--up);font-size:12px;}
        /* ── Framed panel — the DEFINING ops motif: hairline container + inset header ──── */
        .ax-panel-frame{border:1px solid var(--border-subtle);border-radius:var(--radius);
          background:var(--bg-surface);overflow:hidden;width:100%;}
        .ax-panel-head{display:flex;align-items:center;justify-content:space-between;gap:12px;
          padding:9px 14px;border-bottom:1px solid var(--border-subtle);background:rgba(255,255,255,.02);}
        .ax-panel-status{font-size:10px;font-weight:600;letter-spacing:.06em;text-transform:uppercase;
          color:var(--text-muted);font-family:var(--font-mono);font-variant-numeric:tabular-nums;flex-shrink:0;}
        .ax-panel-body{padding:14px;}
        /* ── Checklist — square check rows, optimistic toggle ────────────────────────── */
        .ax-checklist{display:flex;flex-direction:column;}
        .ax-check-row{display:flex;align-items:flex-start;gap:11px;padding:9px 6px;
          border-bottom:1px solid var(--border-subtle);}
        .ax-check-row:last-child{border-bottom:none;}
        .ax-check-action{cursor:pointer;transition:background var(--dur-fast) ease;}
        .ax-check-action:hover{background:var(--bg-elevated);}
        .ax-check-box{flex-shrink:0;width:16px;height:16px;margin-top:1px;border-radius:4px;
          border:1.5px solid var(--border-strong);background:transparent;position:relative;
          transition:background var(--dur-fast) ease,border-color var(--dur-fast) ease;}
        .ax-check-row.ax-checked .ax-check-box{background:var(--accent,#7C5CFF);border-color:var(--accent,#7C5CFF);}
        .ax-check-row.ax-checked .ax-check-box::after{content:"";position:absolute;left:4.5px;top:1px;
          width:4px;height:8px;border:solid #0E0F13;border-width:0 2px 2px 0;transform:rotate(45deg);}
        .ax-check-body{flex:1;min-width:0;}
        .ax-check-label{font-size:14px;color:var(--text-primary);line-height:1.35;}
        .ax-check-row.ax-checked .ax-check-label{color:var(--text-secondary);}
        .ax-check-sub{font-size:12px;color:var(--text-muted);margin-top:2px;line-height:1.4;}
        /* ── Stat ring — pure-CSS conic donut (accent arc on hairline track) ─────────── */
        .ax-stat-ring-cell{align-items:flex-start;}
        .ax-stat-ring{--pct:0;--ring-size:76px;width:var(--ring-size);height:var(--ring-size);margin-top:8px;
          border-radius:50%;display:grid;place-items:center;
          background:conic-gradient(var(--accent,#7C5CFF) calc(var(--pct)*1%),rgba(255,255,255,.08) 0);}
        .ax-ring-hole{width:calc(var(--ring-size) - 15px);height:calc(var(--ring-size) - 15px);
          border-radius:50%;background:var(--bg-surface);display:grid;place-items:center;}
        .ax-ring-pct{font-size:15px;font-weight:600;color:var(--text-primary);font-variant-numeric:tabular-nums;
          font-family:var(--font-display);}
        /* ── List overflow chip — "+N MORE [ TAP TO OPEN ]" ──────────────────────────── */
        .ax-list-more{display:flex;align-items:center;justify-content:center;gap:8px;padding:11px 4px;
          font-size:10.5px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;
          font-family:var(--font-mono);color:var(--accent,#7C5CFF);}
        .ax-list-more.ax-list-row-action{cursor:pointer;transition:background var(--dur-fast) ease;}
        .ax-list-more.ax-list-row-action:hover{background:var(--bg-elevated);}
        /* ── Profile card — avatar + identity + a rail of stat readouts ──────────────── */
        .ax-profile{display:flex;align-items:center;justify-content:space-between;gap:20px;flex-wrap:wrap;
          background:var(--bg-surface);border:1px solid var(--border-subtle);border-radius:var(--radius);
          padding:18px 20px;box-shadow:var(--shadow-md),inset 0 1px 0 rgba(255,255,255,.05);}
        .ax-profile-main{display:flex;align-items:center;gap:14px;min-width:0;}
        .ax-avatar{width:56px;height:56px;border-radius:50%;object-fit:cover;flex-shrink:0;
          background:var(--bg-elevated);border:1px solid var(--border-subtle);}
        .ax-avatar-mono{display:grid;place-items:center;font-size:22px;font-weight:600;
          color:var(--accent,#7C5CFF);font-family:var(--font-display);text-transform:uppercase;}
        .ax-profile-name{font-size:17px;font-weight:600;color:var(--text-primary);line-height:1.2;}
        .ax-profile-sub{font-size:12.5px;color:var(--text-secondary);margin-top:3px;}
        .ax-profile-rail{display:flex;gap:22px;flex-wrap:wrap;align-items:flex-start;}
        .ax-profile-stat{display:flex;flex-direction:column;align-items:flex-start;gap:3px;}
        .ax-profile-stat-val{font-size:18px;font-weight:600;color:var(--text-primary);
          font-variant-numeric:tabular-nums;font-family:var(--font-display);}
        .ax-profile-stat-label{font-size:10px;font-weight:600;letter-spacing:.08em;text-transform:uppercase;
          color:var(--text-muted);}
        .ax-profile .ax-stat-ring{--ring-size:52px;margin-top:0;}
        .ax-profile .ax-ring-pct{font-size:12px;}
        /* ── Footer ticker — slim pinned status strip ────────────────────────────────── */
        .ax-footer{display:flex;align-items:center;gap:16px;margin-top:var(--sp5);padding-top:12px;
          border-top:1px solid var(--border-subtle);}
        .ax-footer-updated,.ax-footer-label{font-size:10px;font-weight:700;letter-spacing:.1em;
          text-transform:uppercase;color:var(--text-muted);font-family:var(--font-mono);
          font-variant-numeric:tabular-nums;flex-shrink:0;}
        .ax-footer .ax-ticker{flex:1;min-width:0;border:none;background:none;padding:0;}
        body.ax-mode-widget .ax-footer{display:none;}
        /* ═══════════════════════════════════════════════════════════════════════════════
           OPS THEME (default) — slate surfaces, hairlines, amber accent, mono microtype.
           Retints the violet punctuation tokens to the single ops accent so one accent
           reads across every component; NO aurora, NO glow, NO scanlines.
           ═══════════════════════════════════════════════════════════════════════════════ */
        body.ax-theme-ops{
          --ops-accent:#D9A441; --ops-label:#9AA3AE;
          --accent:#D9A441;
          /* slate surfaces + crisper hairlines override the base tokens for every component */
          --bg-base:#0E0F13; --bg-surface:#141519; --bg-elevated:#191A20; --bg-overlay:#20222A;
          --border-subtle:rgba(255,255,255,.09); --border-mid:rgba(255,255,255,.14);
          --border-strong:rgba(255,255,255,.24);
          /* single-accent retint of the violet punctuation scale */
          --violet-500:#D9A441; --violet-400:#E4B75E; --violet-300:#EECB85;
          --violet-glow:rgba(217,164,65,.18); --border-violet:rgba(217,164,65,.35);
          --accent-text:#E4B75E; --accent-soft:rgba(217,164,65,.14);
          background:#0E0F13;}
        /* No ambient wash under ops (the aurora is a HUD affectation). */
        body.ax-theme-ops::before{background:none;animation:none;}
        /* Media panels: plain hairline, NOTHING painted over them. */
        body.ax-theme-ops .ax-media-panel,body.ax-theme-ops .ax-bento>div>.ax-media-panel{
          box-shadow:none;border:1px solid var(--border-subtle);}
        /* Section title chip: neutral mono microtype that clears WCAG AA on the panel surface. */
        body.ax-theme-ops .ax-section-label,body.ax-theme-ops .ax-panel-head-title{
          color:var(--ops-label);font-family:var(--font-mono);letter-spacing:.1em;padding-left:0;}
        /* LIVE pill / dot → the ops accent (the base hardcodes violet rgba). */
        body.ax-theme-ops .ax-live-pill{color:var(--ops-accent);background:var(--accent-soft);
          border-color:var(--border-violet);}
        body.ax-theme-ops .ax-live-dot{background:var(--up);}
        /* Solid-accent affordances need dark text on amber for contrast. */
        body.ax-theme-ops .ax-btn{color:#12130F;}
        body.ax-theme-ops .ax-askchip{color:#12130F;}
        body.ax-theme-ops .ax-action:hover{color:#12130F;}
        /* ═══════════════════════════════════════════════════════════════════════════════
           HUD THEME (opt-in via spec.theme:"hud") — the legacy cinematic look, unchanged.
           Every rule scoped under body.ax-theme-hud; combined with the neutral structural
           rules above it reproduces exactly what shipped before the ops default.
           ═══════════════════════════════════════════════════════════════════════════════ */
        body.ax-theme-hud{
          --hud-cyan:#2CE5F6; --hud-cyan-soft:rgba(44,229,246,.55);
          --hud-line:rgba(44,229,246,.22); --hud-glow:rgba(44,229,246,.10);
          --accent:rgba(44,229,246,.55);
          background:#06070B;}
        body.ax-theme-hud::before{background:
            radial-gradient(ellipse 70% 50% at 16% 0%, rgba(44,229,246,.08), transparent 60%),
            radial-gradient(ellipse 62% 46% at 86% 100%, rgba(124,92,255,.09), transparent 60%),
            radial-gradient(ellipse 50% 40% at 50% 45%, rgba(44,229,246,.03), transparent 72%);}
        body.ax-theme-hud::after{content:"";position:fixed;inset:0;pointer-events:none;z-index:0;opacity:.6;
          background-image:
            linear-gradient(rgba(44,229,246,.05) 1px,transparent 1px),
            linear-gradient(90deg,rgba(44,229,246,.05) 1px,transparent 1px);
          background-size:46px 46px,46px 46px;
          -webkit-mask-image:radial-gradient(ellipse 92% 82% at 50% 45%,transparent 52%,#000 100%);
                  mask-image:radial-gradient(ellipse 92% 82% at 50% 45%,transparent 52%,#000 100%);}
        body.ax-theme-hud .ax-header{border-bottom:1px solid var(--hud-line);
          background:linear-gradient(180deg,#06070B 70%,transparent);box-shadow:0 1px 0 var(--hud-glow);}
        body.ax-theme-hud .ax-title{padding-left:15px;position:relative;text-shadow:0 0 18px rgba(44,229,246,.18);}
        body.ax-theme-hud .ax-title::before{content:"";position:absolute;left:0;top:50%;transform:translateY(-50%);
          width:3px;height:64%;border-radius:2px;background:var(--hud-cyan);
          box-shadow:0 0 12px var(--hud-cyan-soft);}
        body.ax-theme-hud .ax-updated-cap{font-family:var(--font-mono);letter-spacing:.04em;}
        body.ax-theme-hud .ax-live-pill{color:var(--hud-cyan);background:rgba(44,229,246,.08);
          border-color:var(--hud-cyan-soft);box-shadow:0 0 16px rgba(44,229,246,.16);letter-spacing:.14em;}
        body.ax-theme-hud .ax-live-dot{background:var(--hud-cyan);box-shadow:0 0 9px var(--hud-cyan);}
        /* Framed panels (media + charts): glowing hairline + depth + 4 corner brackets + boot-in. */
        body.ax-theme-hud .ax-media-panel,body.ax-theme-hud .ax-chart-panel{position:relative;border:1px solid var(--hud-line);
          box-shadow:0 10px 50px rgba(0,0,0,.55),0 0 34px var(--hud-glow),
                     inset 0 1px 0 rgba(255,255,255,.05),inset 0 0 0 1px rgba(0,0,0,.5);
          animation:ax-hud-in .55s var(--ease-enter) backwards;}
        body.ax-theme-hud .ax-media-panel::before,body.ax-theme-hud .ax-chart-panel::before{content:"";position:absolute;inset:-1px;
          pointer-events:none;z-index:3;opacity:.9;filter:drop-shadow(0 0 5px var(--hud-cyan-soft));
          background:
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 0 0/18px 2px no-repeat,
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 0 0/2px 18px no-repeat,
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 100% 0/18px 2px no-repeat,
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 100% 0/2px 18px no-repeat,
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 0 100%/18px 2px no-repeat,
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 0 100%/2px 18px no-repeat,
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 100% 100%/18px 2px no-repeat,
            linear-gradient(var(--hud-cyan),var(--hud-cyan)) 100% 100%/2px 18px no-repeat;}
        body.ax-theme-hud .ax-media-panel:has(.ax-video)::after{content:"";position:absolute;inset:0;pointer-events:none;z-index:2;
          background:repeating-linear-gradient(0deg,transparent 0 2px,rgba(0,0,0,.12) 2px 3px);opacity:.45;}
        /* Section label → HUD mono with a corner tick; the ops frame is neutralized to a floating label. */
        body.ax-theme-hud .ax-panel-frame{border:none;background:none;border-radius:0;overflow:visible;}
        body.ax-theme-hud .ax-panel-head{border:none;background:none;padding:0;margin-bottom:8px;}
        body.ax-theme-hud .ax-panel-body{padding:0;}
        body.ax-theme-hud .ax-panel-status{color:var(--hud-cyan-soft);font-family:var(--font-mono);}
        body.ax-theme-hud .ax-section-label{color:var(--hud-cyan-soft);padding-left:15px;position:relative;font-family:var(--font-mono);}
        body.ax-theme-hud .ax-section-label::before{content:"";position:absolute;left:0;top:0;width:8px;height:8px;
          border-left:2px solid var(--hud-cyan);border-top:2px solid var(--hud-cyan);
          filter:drop-shadow(0 0 3px var(--hud-cyan-soft));}
        /* List rows → left-accent glow on hover; cyan-tinted dividers + mono meta. */
        body.ax-theme-hud .ax-list-row{border-bottom-color:rgba(44,229,246,.09);}
        body.ax-theme-hud .ax-list-row:hover{background:linear-gradient(90deg,rgba(44,229,246,.07),transparent 72%);
          box-shadow:inset 2px 0 0 var(--hud-cyan);}
        body.ax-theme-hud .ax-list-meta{font-family:var(--font-mono);color:var(--hud-cyan-soft);}
        /* Ticker / clock / compare → cyan glow decoration over the neutral structure. */
        body.ax-theme-hud .ax-ticker{border-color:var(--hud-line);
          background:linear-gradient(180deg,rgba(44,229,246,.04),transparent);
          box-shadow:inset 0 0 24px rgba(44,229,246,.05);}
        body.ax-theme-hud .ax-clock{text-shadow:0 0 16px rgba(44,229,246,.18);}
        body.ax-theme-hud .ax-compare{border-color:var(--hud-line);box-shadow:var(--shadow-md),0 0 26px var(--hud-glow);}
        body.ax-theme-hud .ax-compare-head{border-bottom:1px solid var(--hud-line);
          background:linear-gradient(180deg,rgba(44,229,246,.05),transparent);}
        body.ax-theme-hud .ax-compare-vs{color:var(--hud-cyan);}
        /* Cards → cyan edge + glow-on-hover instead of plain grey. */
        body.ax-theme-hud .ax-card{border-color:rgba(44,229,246,.10);}
        body.ax-theme-hud .ax-card:hover{border-color:var(--hud-cyan-soft);box-shadow:var(--shadow-lg),0 0 26px var(--hud-glow);}
        body.ax-theme-hud .ax-chart-label{color:var(--hud-cyan-soft);}
        @media (prefers-reduced-motion:reduce){body.ax-theme-hud .ax-media-panel,body.ax-theme-hud .ax-chart-panel{animation:none!important;}}
        /* ═══════════════════════════════════════════════════════════════════════════════
           TERMINAL THEME (product default) — phosphor-blue CRT terminal: near-black bg, a
           four-step green luminance ramp standing in for hue, chunky double-line panel
           borders with a small accent title tab, a dithered fill on panel bodies, a double-
           ruled ticker/footer bar, and a cheap single-pseudo-element scanline veil.
           Semantic state (up/down/warn/err) is encoded by BRIGHTNESS + PATTERN, not hue:
           down < up < warn < error(inverse block) — see --term-1..4 below.
           Display face: 'Cascadia Mono' (already --font-mono) + letter-spacing + a sparing
           text-shadow glow stands in for a bundled pixel font — VT323/Silkscreen were not
           sourced from an offline-safe route this pass, so no @font-face ships (v1 note).
           ═══════════════════════════════════════════════════════════════════════════════ */
        body.ax-theme-terminal{
          --term-1:#14538f; --term-2:#2f8fd6; --term-3:#3fb0ff; --term-4:#a9dcff;
          --term-glow:rgba(63,176,255,.35); --term-ink:#03101f;
          --accent:var(--term-3);
          --bg-base:#04060c; --bg-surface:#070e18; --bg-elevated:#0a1622; --bg-overlay:#0f1f30;
          --border-subtle:rgba(63,176,255,.18); --border-mid:rgba(63,176,255,.32);
          --border-strong:rgba(63,176,255,.55);
          --violet-500:var(--term-3); --violet-400:var(--term-4); --violet-300:#cbe8ff;
          --violet-glow:var(--term-glow); --border-violet:rgba(63,176,255,.5);
          --accent-text:var(--term-4); --accent-soft:rgba(63,176,255,.14);
          --text-primary:var(--term-3); --text-secondary:var(--term-2); --text-muted:var(--term-1);
          /* Brightness-encoded semantics (no hue available): down dims, up holds the base blue,
             warn steps brighter still; error additionally inverts to a solid block (below). */
          --up:var(--term-3); --up-bg:rgba(63,176,255,.10);
          --down:var(--term-2); --down-bg:rgba(47,143,214,.14);
          --warn:var(--term-4); --warn-bg:rgba(169,220,255,.12);
          --info:var(--term-2); --info-bg:rgba(47,143,214,.12);
          --font-display:var(--font-mono); --font-text:var(--font-mono);
          background:var(--bg-base);}
        /* No violet aurora under terminal; a flat CRT veil replaces it (below). */
        body.ax-theme-terminal::before{background:none;animation:none;}
        /* Cheap CRT scanline veil — ONE pseudo-element, low-opacity horizontal repeating gradient. */
        body.ax-theme-terminal::after{content:"";position:fixed;inset:0;pointer-events:none;z-index:1;
          opacity:.5;mix-blend-mode:multiply;
          background:repeating-linear-gradient(0deg,rgba(0,0,0,.16) 0 1px,transparent 1px 3px);}
        body.ax-theme-terminal .ax-header{border-bottom:2px double var(--border-mid);
          background:linear-gradient(180deg,var(--bg-base) 70%,transparent);}
        body.ax-theme-terminal .ax-title{letter-spacing:.05em;text-transform:uppercase;
          text-shadow:0 0 8px var(--term-glow);}
        body.ax-theme-terminal .ax-updated-cap{color:var(--term-1);}
        body.ax-theme-terminal .ax-live-pill{color:var(--term-4);background:rgba(169,220,255,.08);
          border-color:var(--border-mid);text-shadow:0 0 6px var(--term-glow);}
        body.ax-theme-terminal .ax-live-dot{background:var(--term-4);box-shadow:0 0 6px var(--term-4);}
        /* Media/chart/card panels + framed sections: chunky DOUBLE-line border, flat (no glow shadow). */
        body.ax-theme-terminal .ax-media-panel,body.ax-theme-terminal .ax-chart-panel,
        body.ax-theme-terminal .ax-card,body.ax-theme-terminal .ax-panel-frame,
        body.ax-theme-terminal .ax-panel,body.ax-theme-terminal .ax-compare{
          border:3px double var(--border-strong);border-radius:2px;box-shadow:none;}
        body.ax-theme-terminal .ax-card:hover{border-color:var(--term-3);box-shadow:none;transform:none;}
        /* Panel head: a small bright accent "tab" on the left edge instead of a glow bracket. */
        body.ax-theme-terminal .ax-panel-head{position:relative;border:none;background:none;
          border-bottom:2px double var(--border-mid);padding:9px 14px 9px 17px;}
        body.ax-theme-terminal .ax-panel-head::before{content:"";position:absolute;left:0;top:2px;bottom:2px;
          width:4px;background:var(--term-3);box-shadow:0 0 6px var(--term-glow);}
        body.ax-theme-terminal .ax-panel-body{padding:14px;
          background-image:repeating-linear-gradient(45deg,rgba(63,176,255,.035) 0 2px,transparent 2px 4px);}
        body.ax-theme-terminal .ax-media-panel.ax-audio-panel{
          background-image:repeating-linear-gradient(45deg,rgba(63,176,255,.035) 0 2px,transparent 2px 4px);}
        body.ax-theme-terminal .ax-panel-status,body.ax-theme-terminal .ax-panel-head-title,
        body.ax-theme-terminal .ax-section-label{color:var(--term-2);letter-spacing:.1em;padding-left:0;}
        /* Tappable affordance — bracketed uppercase mono label, brightened + glowing on the overflow chip. */
        body.ax-theme-terminal .ax-list-more{color:var(--term-4);text-shadow:0 0 6px var(--term-glow);}
        body.ax-theme-terminal .ax-list-row-action:hover,body.ax-theme-terminal .ax-card-action:hover,
        body.ax-theme-terminal .ax-check-action:hover{background:rgba(63,176,255,.08);}
        body.ax-theme-terminal .ax-list-row{border-bottom-color:var(--border-subtle);}
        /* Solid-accent affordances need dark ink on bright green for contrast (mirrors the ops override). */
        body.ax-theme-terminal .ax-btn,body.ax-theme-terminal .ax-askchip{color:var(--term-ink);
          text-transform:uppercase;letter-spacing:.05em;}
        body.ax-theme-terminal .ax-action{background:rgba(63,176,255,.12);}
        body.ax-theme-terminal .ax-action:hover{background:rgba(63,176,255,.22);
          border-color:rgba(63,176,255,.55);color:var(--term-ink);}
        /* Ticker / footer — bottom status strip, double top rule like a terminal status bar. */
        body.ax-theme-terminal .ax-ticker{border:2px double var(--border-mid);background:var(--bg-surface);}
        body.ax-theme-terminal .ax-footer{border-top:2px double var(--border-mid);}
        body.ax-theme-terminal .ax-clock{text-shadow:0 0 10px var(--term-glow);}
        body.ax-theme-terminal .ax-chart-label{color:var(--term-2);}
        /* Error: BRIGHTEST + an inverted (reverse-video) block — the loudest signal available monochrome. */
        body.ax-theme-terminal .ax-badge.ax-err,body.ax-theme-terminal .ax-badge-err,
        body.ax-theme-terminal .ax-badge.ax-red{
          background:var(--term-4);color:var(--term-ink);border-color:var(--term-4);}
        body.ax-theme-terminal .ax-error-chip{background:var(--term-4)!important;
          color:var(--term-ink)!important;border:none!important;}
        body.ax-theme-terminal .ax-error-chip-x{color:var(--term-ink)!important;}
        @media (prefers-reduced-motion:reduce){body.ax-theme-terminal::after{opacity:.3;}}
        """;
}
