/**
 * axboard.js — Axon "Living Boards" renderer  (Viewer v2)
 * =========================================================
 * Self-contained, dependency-free (Chart.js is a global `Chart` when present).
 * Dual-environment: browser renders boards; Node exports pure functions for testing.
 *
 * Integration notes (matched from CanvasTemplate.cs):
 *   Container : document.querySelector('.ax-shell')  — same target as window.axUpdate
 *   postMessage: window.chrome.webview.postMessage(jsonString) for action/ready messages
 *                parent.postMessage(jsonString, '*') for phone iframe fallback
 *   Morph      : replaces .ax-shell innerHTML, wrapped in document.startViewTransition when available
 *   axUpdate   : existing CanvasTemplate.cs pattern (BuildShellInner); axboard uses same .ax-shell target
 */

// ─────────────────────────────────────────────────────────────────────────────
// PURE LAYER — Node-testable, no DOM access
// ─────────────────────────────────────────────────────────────────────────────

/**
 * Categorical palette — mirrors CSS --c1..c6 custom properties.
 * Used for auto-cycling chart series colors (Directive 1).
 */
var PALETTE = ['#7C5CFF', '#22D3EE', '#F59E0B', '#FB7185', '#34D399', '#60A5FA'];

/**
 * Returns the palette color at index i (cycles through all 6).
 * @param {number} i  — 0-based
 * @returns {string}
 */
function paletteColor(i) {
  return PALETTE[i % PALETTE.length];
}

/**
 * Number formatter (Directive 4): plain numbers get locale or compact notation.
 * 1234567 → "1.23M", 4321 → "4,321", strings/non-numeric pass through as-is.
 * @param {*} v
 * @returns {string}
 */
function fmtNumber(v) {
  if (v === null || v === undefined) return '';
  // Strings that are NOT purely numeric pass through unchanged
  if (typeof v === 'string') {
    // Only format if the string looks like a plain integer or decimal (no units/symbols)
    if (!/^-?\d+(\.\d+)?$/.test(v.trim())) return v;
  }
  var n = typeof v === 'number' ? v : parseFloat(v);
  if (isNaN(n)) return String(v);
  var abs = Math.abs(n);
  if (abs >= 1e9) return (n / 1e9).toFixed(2).replace(/\.?0+$/, '') + 'B';
  if (abs >= 1e6) return (n / 1e6).toFixed(2).replace(/\.?0+$/, '') + 'M';
  if (abs >= 1e3) return n.toLocaleString();
  return String(v);
}

/**
 * Returns true if a cell value looks like a numeric value (for right-aligning + tabular nums).
 * Numeric: integer, decimal, currency ($1,234), percent (85%), with optional sign.
 * @param {*} v
 * @returns {boolean}
 */
function isNumericCell(v) {
  if (v === null || v === undefined || v === '') return false;
  var s = String(v).trim();
  // Match: optional sign, optional currency symbol, digits with optional commas/periods, optional % or currency suffix
  return /^[+\-]?\$?[\d,]+(\.\d+)?%?$/.test(s) || /^[+\-]?[\d,]+(\.\d+)?\s*[kKmMbB]$/.test(s);
}

/**
 * HTML-escape: neutralises & < > " ' so any user/model string is safe to embed in HTML.
 * @param {*} s
 * @returns {string}
 */
function esc(s) {
  if (s === null || s === undefined) return '';
  return String(s)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

/**
 * Resolve a "$.a.b[0].c" path against a data object.
 * Returns undefined on any miss — never throws.
 * @param {object} data
 * @param {string} path  — must start with "$."
 * @returns {*}
 */
function resolvePath(data, path) {
  if (typeof path !== 'string' || path.slice(0, 2) !== '$.') return undefined;
  var parts = path.slice(2).split('.');
  var cur = data;
  for (var i = 0; i < parts.length; i++) {
    if (cur === null || cur === undefined) return undefined;
    var part = parts[i];
    // handle array index notation like "items[0]"
    var arrMatch = part.match(/^([^\[]+)\[(\d+)\]$/);
    if (arrMatch) {
      cur = cur[arrMatch[1]];
      if (cur === null || cur === undefined) return undefined;
      cur = cur[parseInt(arrMatch[2], 10)];
    } else {
      cur = cur[part];
    }
  }
  return cur;
}

/**
 * Replace {$.path} occurrences in a string with escaped resolved values.
 * Unresolved paths render as empty string.
 * @param {string} str
 * @param {object} data
 * @returns {string}
 */
function interpolate(str, data) {
  if (typeof str !== 'string') return esc(str);
  return str.replace(/\{(\$\.[^}]+)\}/g, function(_, path) {
    var v = resolvePath(data, path);
    return v === undefined ? '' : esc(v);
  });
}

/**
 * Returns true if v is a binding expression (string starting with "$.").
 * @param {*} v
 * @returns {boolean}
 */
function isBinding(v) {
  return typeof v === 'string' && v.slice(0, 2) === '$.';
}

/**
 * Resolve a value: if it's a binding, resolve from data; otherwise return as-is.
 * @param {*} v
 * @param {object} data
 * @returns {*}
 */
function resolveValue(v, data) {
  if (isBinding(v)) return resolvePath(data, v);
  return v;
}

// ── MD-LITE ──────────────────────────────────────────────────────────────────

/**
 * Markdown-lite: escape FIRST, then transform headings/bold/em/code/links/lists/paragraphs.
 * SECURITY: javascript: links are NOT rendered as anchors.
 * Input is escaped before any transformation so injected HTML cannot survive.
 * @param {string} s
 * @returns {string}
 */
function mdLite(s) {
  if (typeof s !== 'string') return '';
  // 1. Escape all HTML first — no raw tags survive
  var e = esc(s);

  // 2. Headings (must be at start of line)
  e = e.replace(/^### (.+)$/gm, '<h3>$1</h3>');
  e = e.replace(/^## (.+)$/gm, '<h2>$1</h2>');
  e = e.replace(/^# (.+)$/gm, '<h1>$1</h1>');

  // 3. Bold **text** and italic *text*
  e = e.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
  e = e.replace(/\*([^*]+)\*/g, '<em>$1</em>');

  // 4. Inline code `code`
  e = e.replace(/`([^`]+)`/g, '<code>$1</code>');

  // 5. Links [text](url) — only http/https allowed; javascript: and others render as plain text
  e = e.replace(/\[([^\]]+)\]\(([^)]+)\)/g, function(_, text, url) {
    var trimmed = url.trim();
    if (/^https?:\/\//i.test(trimmed)) {
      return '<a href="' + esc(trimmed) + '" target="_blank" rel="noopener">' + text + '</a>';
    }
    // Non-http(s) link: render as plain text (XSS/javascript: safety)
    return text;
  });

  // 6. Unordered lists: lines starting with "- "
  e = e.replace(/((?:^- .+\n?)+)/gm, function(block) {
    var items = block.replace(/^- (.+)$/gm, '<li>$1</li>');
    return '<ul>' + items + '</ul>';
  });

  // 7. Blank-line paragraphs (two or more newlines → paragraph break)
  //    Split on double newlines, wrap non-heading/list content in <p>
  var paras = e.split(/\n{2,}/);
  e = paras.map(function(p) {
    p = p.trim();
    if (!p) return '';
    if (/^<(h[123]|ul|ol|li|blockquote)/.test(p)) return p;
    // Single newlines within a paragraph become spaces
    return '<p>' + p.replace(/\n/g, ' ') + '</p>';
  }).filter(Boolean).join('\n');

  return e;
}

// ── HTML-FRAGMENT SANITIZER (the legacy `html` lane) ─────────────────────────

/**
 * Defense-in-depth sanitizer for the raw-HTML component. A global "find on*= anywhere" regex is
 * WRONG: it eats text nodes ("Get online=true") and quoted attribute values, and can unbalance
 * quotes. Correct approach: tokenize element tags with a QUOTE-AWARE regex (a ">" inside a quoted
 * value does not end the tag), then rebuild each tag attribute-by-attribute. Text nodes are never
 * scanned, so literal "online=" in prose survives untouched.
 *
 * Strips: <script> blocks (paired AND orphan — render()'s clone-replace re-executes script tags,
 * so an unclosed <script> must not survive), every on* attribute (event handlers), and
 * javascript:/vbscript:/data:text/html URLs in href/src-like attributes (neutralized to '#').
 * @param {string} raw
 * @returns {string}
 */
function sanitizeHtmlFragment(raw) {
  if (typeof raw !== 'string') return '';
  // 1. Paired script blocks (opening tag through closing tag), content included.
  raw = raw.replace(/<script\b[\s\S]*?<\/script\s*>/gi, '');
  // 2. Orphan open/close script tags (unclosed <script> would otherwise be re-executed by render()).
  raw = raw.replace(/<\/?script\b[^>]*>/gi, '');
  // 3. Rewrite each element tag. Attrs group is quote-aware; trailing group keeps "/>" self-close.
  return raw.replace(
    /<([a-zA-Z][a-zA-Z0-9-]*)((?:[^>"']|"[^"]*"|'[^']*')*?)(\s*\/?)>/g,
    function (whole, name, attrs, tail) {
      return '<' + name + sanitizeAttrs(attrs) + tail + '>';
    }
  );
}

/**
 * Rebuild one tag's attribute chunk: drop on* handlers, neutralize script-scheme URLs.
 * One attribute per match — a quoted VALUE is consumed atomically, so " onload=x " INSIDE a
 * value (e.g. title="stay online=yes") is never mistaken for an attribute. Handles the
 * no-whitespace case browsers accept (src="x"onerror=…) because matching restarts right
 * after the consumed quoted value.
 * @param {string} attrs
 * @returns {string}
 */
function sanitizeAttrs(attrs) {
  var out = '';
  var re = /([a-zA-Z_:][-a-zA-Z0-9_:.]*)(\s*=\s*("[^"]*"|'[^']*'|[^\s"'>]*))?/g;
  var m;
  while ((m = re.exec(attrs)) !== null) {
    if (m[0] === '') { re.lastIndex++; continue; }   // never spin on a zero-length match
    var name = m[1];
    if (/^on/i.test(name)) continue;                  // drop ALL on* attributes (event handlers)
    var eq = m[2];                                    // "=value" part incl. spacing, or undefined
    var val = m[3];
    if (val !== undefined && /^(href|src|xlink:href|formaction|action)$/i.test(name)) {
      var quote = '';
      var inner = val;
      if (val.length >= 2 && (val.charAt(0) === '"' || val.charAt(0) === "'") &&
          val.charAt(val.length - 1) === val.charAt(0)) {
        quote = val.charAt(0);
        inner = val.slice(1, -1);
      }
      // Browsers decode entities into the DOM attribute and strip whitespace/control chars inside
      // a scheme (java\tscript: executes; so does javascript&#58;). Mirror both before testing.
      var probe = inner
        .replace(/&#x([0-9a-f]+);?/gi, function (_, h) { return String.fromCharCode(parseInt(h, 16)); })
        .replace(/&#(\d+);?/g, function (_, d) { return String.fromCharCode(parseInt(d, 10)); })
        .replace(/&colon;/gi, ':')
        .replace(/&(tab|newline);/gi, ' ')
        .replace(/[\s\u0000-\u001F]+/g, '')
        .toLowerCase();
      if (probe.indexOf('javascript:') === 0 || probe.indexOf('vbscript:') === 0 ||
          probe.indexOf('data:text/html') === 0) {
        eq = '=' + quote + '#' + quote;
      }
    }
    out += ' ' + name + (eq !== undefined ? eq : '');
  }
  return out;
}

// ── COMPONENT BUILDERS ───────────────────────────────────────────────────────

var _chartCounter = 0;
var _cardIndex = 0;  // stagger index reset per buildHtml call

/**
 * Build a single component's HTML string.
 * @param {object} comp  — component spec
 * @param {object} data  — current data bindings
 * @returns {string}
 */
function buildComponent(comp, data) {
  if (!comp || typeof comp !== 'object') return '';
  var t = comp.t || comp.type || '';

  switch (t) {

    // ── grid ──────────────────────────────────────────────────────────────────
    case 'grid': {
      var style = '';
      if (comp.cols) {
        // cols can be a number or a CSS grid-template-columns string
        var cols = resolveValue(comp.cols, data);
        if (typeof cols === 'number') {
          style = ' style="grid-template-columns:repeat(' + cols + ',1fr)"';
        } else if (typeof cols === 'string') {
          style = ' style="grid-template-columns:' + esc(cols) + '"';
        }
      }
      var inner = buildComponents(comp.items || comp.children || [], data);
      return '<div class="ax-grid"' + style + '>' + inner + '</div>';
    }


    // ── card ──────────────────────────────────────────────────────────────────
    case 'card': {
      var href = resolveValue(comp.href, data);
      var thumb = resolveValue(comp.thumb, data);
      var badge = resolveValue(comp.badge, data);
      var headline = resolveValue(comp.headline || comp.title, data);
      var snippet = resolveValue(comp.snippet || comp.body, data);
      var meta = resolveValue(comp.meta, data);
      var lead = comp.lead ? ' ax-lead' : '';
      // Stagger index for CSS --i custom property (Directive 7)
      var staggerIdx = _cardIndex++;
      var staggerStyle = ' style="--i:' + staggerIdx + '"';

      var cardInner = '';
      if (thumb) {
        cardInner += '<img class="ax-thumb" src="' + esc(thumb) + '" alt="' + esc(headline || '') + '">';
      }
      if (lead && thumb) {
        cardInner = '<img class="ax-thumb" src="' + esc(thumb) + '" alt="' + esc(headline || '') + '"><div class="ax-lead-body">';
      }
      if (badge) cardInner += '<span class="ax-badge">' + esc(badge) + '</span>';
      if (headline) {
        if (href) {
          cardInner += '<div class="ax-headline"><a href="' + esc(href) + '">' + esc(headline) + '</a></div>';
        } else {
          cardInner += '<div class="ax-headline">' + esc(headline) + '</div>';
        }
      }
      if (snippet) cardInner += '<p class="ax-snippet">' + esc(snippet) + '</p>';
      // Extra children components inside card
      if (comp.children && comp.children.length) {
        cardInner += buildComponents(comp.children, data);
      }
      if (meta) cardInner += '<div class="ax-meta">' + esc(meta) + '</div>';
      if (lead && thumb) cardInner += '</div>';

      var ask = comp.ask ? ' data-ask="' + esc(comp.ask) + '"' : '';
      var wrapper = '<div class="ax-card' + lead + '"' + ask + staggerStyle + '>' + cardInner + '</div>';
      if (href && !comp.ask) {
        // Wrap whole card in <a> when href present and no ask override
        wrapper = '<a class="ax-card' + lead + '" href="' + esc(href) + '" style="text-decoration:none;--i:' + staggerIdx + '">' + cardInner + '</a>';
      }
      return wrapper;
    }

    // ── stat ──────────────────────────────────────────────────────────────────
    case 'stat': {
      var value = resolveValue(comp.value, data);
      var label = resolveValue(comp.label, data);
      var delta = resolveValue(comp.delta, data);
      var sparkNums = resolveValue(comp.spark, data);
      var dataSource = isBinding(comp.value) ? comp.value : null;
      var staggerIdx = _cardIndex++;

      var out = '<div class="ax-card" style="--i:' + staggerIdx + '">';
      if (label) out += '<div class="ax-stat-label">' + esc(label) + '</div>';

      // Apply number formatting to plain numeric values (Directive 4)
      var displayVal = value !== undefined ? fmtNumber(value) : '';
      var dataAttr = dataSource ? ' data-ax-bind="' + esc(dataSource) + '"' : '';
      out += '<div class="ax-stat-row">';
      out += '<div class="ax-stat"' + dataAttr + '>' + esc(displayVal) + '</div>';

      if (delta !== undefined && delta !== null) {
        var dStr = String(delta).trim();
        var dNum = parseFloat(dStr);
        // Detect leading sign or directional arrow to determine tone (Directive 1)
        var isUp = (!isNaN(dNum) && dNum >= 0) || /^[+▲↑]/.test(dStr);
        var isDown = (!isNaN(dNum) && dNum < 0) || /^[-▼↓]/.test(dStr);
        var deltaClass = isUp ? 'ax-delta-up' : (isDown ? 'ax-delta-down' : '');
        var prefix = (!isNaN(dNum) && dNum >= 0 && !/^[+\-]/.test(dStr)) ? '+' : '';
        out += '<div class="ax-stat-delta ' + deltaClass + '">' + prefix + esc(dStr) + '</div>';
      }
      out += '</div>';

      // Sparkline from numbers array (colored --c1 via CSS)
      if (Array.isArray(sparkNums) && sparkNums.length) {
        var max = Math.max.apply(null, sparkNums) || 1;
        out += '<span class="ax-spark">';
        for (var si = 0; si < sparkNums.length; si++) {
          var pct = Math.round((sparkNums[si] / max) * 100);
          out += '<i style="--v:' + pct + '"></i>';
        }
        out += '</span>';
      }

      out += '</div>';
      return out;
    }

    // ── table ─────────────────────────────────────────────────────────────────
    case 'table': {
      var cols = comp.cols || [];
      var rows = resolveValue(comp.rows, data);
      if (!Array.isArray(rows)) rows = [];

      var out = '<table class="ax-table"><thead><tr>';
      for (var ci = 0; ci < cols.length; ci++) {
        var col = cols[ci];
        var colLabel = typeof col === 'string' ? col : (col.label || col.key || '');
        out += '<th>' + esc(colLabel) + '</th>';
      }
      out += '</tr></thead><tbody>';
      for (var ri = 0; ri < rows.length; ri++) {
        var row = rows[ri];
        out += '<tr>';
        for (var ci2 = 0; ci2 < cols.length; ci2++) {
          var col2 = cols[ci2];
          var key = typeof col2 === 'string' ? col2 : (col2.key || col2.label || '');
          var cellVal = (typeof row === 'object' && row !== null) ? row[key] : '';
          if (cellVal === undefined) cellVal = '';
          // Numeric detection: explicit flag OR auto-detect from cell value (Directive 4)
          var explicitNumeric = typeof col2 === 'object' && col2.numeric;
          var autoNumeric = !explicitNumeric && isNumericCell(cellVal);
          var numClass = (explicitNumeric || autoNumeric) ? ' class="ax-num"' : '';
          out += '<td' + numClass + '>' + esc(cellVal) + '</td>';
        }
        out += '</tr>';
      }
      out += '</tbody></table>';
      return out;
    }

    // ── chart ─────────────────────────────────────────────────────────────────
    case 'chart': {
      _chartCounter++;
      var chartId = 'ax-chart-' + _chartCounter;
      var cfg = comp.config || {};

      // Auto-assign palette colors to datasets if not explicitly set (Directive 1)
      if (cfg.data && Array.isArray(cfg.data.datasets)) {
        var chartType = cfg.type || '';
        for (var di = 0; di < cfg.data.datasets.length; di++) {
          var ds = cfg.data.datasets[di];
          var color = paletteColor(di);
          // Only set if not explicitly provided
          if (!ds.borderColor && !ds.backgroundColor) {
            if (chartType === 'line' || chartType === 'radar') {
              ds.borderColor = color;
              // ~18% alpha gradient fill under line charts
              ds.backgroundColor = color.replace('#', '') !== color
                ? color + '2E'  // hex alpha ~18%
                : color;
              ds.fill = true;
            } else if (chartType === 'bar' || chartType === 'horizontalBar') {
              // Soft solid bars
              ds.backgroundColor = color + 'CC';  // ~80% alpha
              ds.borderColor = color;
            } else if (chartType === 'doughnut' || chartType === 'pie') {
              // Multi-segment: assign array of palette colors
              if (Array.isArray(cfg.data.labels)) {
                ds.backgroundColor = cfg.data.labels.map(function(_, li) { return paletteColor(li) + 'CC'; });
                ds.borderColor = cfg.data.labels.map(function(_, li) { return paletteColor(li); });
              } else {
                ds.backgroundColor = color + 'CC';
                ds.borderColor = color;
              }
            } else {
              ds.backgroundColor = color + 'CC';
              ds.borderColor = color;
            }
          }
        }
      }

      // Resolve any binding for data inside chart config
      var chartJson;
      try {
        chartJson = JSON.stringify(cfg);
      } catch (e) {
        chartJson = '{}';
      }
      return '<div class="ax-panel" style="padding:16px"><canvas id="' + esc(chartId) +
        '" data-ax-chart="' + esc(chartJson) + '"></canvas></div>';
    }

    // ── text (markdown) ───────────────────────────────────────────────────────
    case 'text': {
      var content = resolveValue(comp.content || comp.text, data);
      if (typeof content !== 'string') content = content !== undefined ? String(content) : '';
      // interpolate first (safe: interpolate calls esc internally), then mdLite on raw string
      // Actually we must: interpolate raw string FIRST (it calls esc on substituted values),
      // then mdLite on the interpolated text. But mdLite also calls esc on input.
      // So: interpolate the original, THEN mdLite on the result — but mdLite will double-escape
      // the already-escaped interpolated parts. Correct approach: interpolate raw, mdLite raw,
      // then allow mdLite's internal esc to handle it.
      // We pass the RAW content to mdLite (which escapes first), then do path substitution post-escape.
      // Actually the simplest safe approach: interpolate the string (esc-ing bindings),
      // then run mdLite on THAT (which will re-escape & < > in the already-escaped output —
      // this double-escapes binding values).
      // Correct: run mdLite which internally calls esc, but allow {$.path} expansion AFTER mdLite's esc.
      // Since mdLite escapes & to &amp;, {$.path} becomes &#123;$.path&#125; — wrong.
      // SOLUTION: expand {$.path} bindings in raw string first (esc each resolved value),
      // then pass to mdLite which escapes EVERYTHING including the literal & we injected.
      // That means our injected &amp; becomes &amp;amp; — double-escape.
      // CORRECT final approach: perform binding expansion using a special marker, then mdLite,
      // then restore. For simplicity and safety: mdLite the raw text, but pre-replace {$.path}
      // with resolved values INSIDE the mdLite function's own escaping pass is not feasible.
      // SIMPLEST correct: do NOT support {$.path} inside md text components (binding is via comp.content="$.path").
      // If content is a binding string "$.path", resolve it; then mdLite that resolved string.
      // If content has {$.path} inline, handle it differently.
      //
      // For spec compliance: interpolate first, mdLite second — but we need to NOT double-escape.
      // Solution: interpolate inserts RAW already-escaped HTML fragments; mdLite then
      // needs to see those as safe. We use a placeholder trick: not worth it.
      // PRAGMATIC DECISION: run interpolate on the raw string substituting esc'd values,
      // producing a string with some & entities, then feed to a version of mdLite that does NOT
      // re-escape the whole input but only escapes "unescaped" < > characters.
      // FINAL DECISION: feed raw content string to mdLite (which escapes it), then after mdLite,
      // do a second pass replacing encoded {$.path} patterns back with resolved values.
      // mdLite escapes { as &#123; — actually { is NOT in our esc() set, so { passes through fine.
      // esc() only escapes & < > " ' — BRACES ARE NOT ESCAPED. So {$.path} survives esc() intact.
      // Therefore: raw string → mdLite (which calls esc, leaving { intact) → then interpolate
      // but interpolate also calls esc on resolved values... and the text at this point has & entities.
      // The resolved values will be re-escaped again which is fine (double-escaping of binding values is acceptable,
      // values themselves won't have & except for data values which SHOULD be escaped).
      // ACTUAL SIMPLEST CORRECT PATH: interpolate on raw → mdLite → done. mdLite calls esc which
      // escapes & in the interpolated output — that double-escapes &amp; to &amp;amp;.
      // NO: interpolate calls esc on resolved values: so "hello" from data becomes "hello" (fine).
      // The interpolated string contains literal &amp; from esc(). Then mdLite calls esc() on that,
      // turning &amp; into &amp;amp;. Double escape bug.
      //
      // TRULY CORRECT: DON'T call esc inside interpolate for use with mdLite.
      // For mdLite: resolve bindings raw (no esc), then let mdLite's single esc pass handle everything.
      // That means we need a "resolveRaw" variant. Simplest: just do it inline here.
      var rawContent = content;
      // Replace {$.path} with raw (unescaped) resolved values for mdLite to escape uniformly
      rawContent = rawContent.replace(/\{(\$\.[^}]+)\}/g, function(_, path) {
        var v = resolvePath(data, path);
        return v === undefined ? '' : String(v);
      });
      return '<div class="ax-article">' + mdLite(rawContent) + '</div>';
    }

    // ── list ──────────────────────────────────────────────────────────────────
    case 'list': {
      var items = resolveValue(comp.items, data);
      if (!Array.isArray(items)) items = [];
      var listStyle = comp.style || 'cards'; // 'cards' or 'simple'

      if (listStyle === 'cards') {
        var out = '<div class="ax-grid">';
        for (var li = 0; li < items.length; li++) {
          var item = items[li];
          if (typeof item === 'string') item = { title: item };
          var thumb = item.thumb || '';
          var href = item.href || '';
          var title = item.title || '';
          var sub = item.sub || item.subtitle || '';
          var meta = item.meta || '';
          var listCardIdx = _cardIndex++;
          var listCardStyle = ' style="--i:' + listCardIdx + '"';

          var cardInner = '';
          if (thumb) cardInner += '<img class="ax-thumb" src="' + esc(thumb) + '" alt="' + esc(title) + '">';
          cardInner += '<div class="ax-headline">' + esc(title) + '</div>';
          if (sub) cardInner += '<p class="ax-snippet">' + esc(sub) + '</p>';
          if (meta) cardInner += '<div class="ax-meta">' + esc(meta) + '</div>';

          if (href) {
            out += '<a class="ax-card" href="' + esc(href) + '" style="text-decoration:none;--i:' + listCardIdx + '">' + cardInner + '</a>';
          } else {
            out += '<div class="ax-card"' + listCardStyle + '>' + cardInner + '</div>';
          }
        }
        out += '</div>';
        return out;
      } else {
        // simple list inside panel
        var out = '<div class="ax-panel"><ul style="margin:0;padding:0;list-style:none">';
        for (var li2 = 0; li2 < items.length; li2++) {
          var item2 = items[li2];
          if (typeof item2 === 'string') item2 = { title: item2 };
          var title2 = item2.title || '';
          var sub2 = item2.sub || item2.subtitle || '';
          var href2 = item2.href || '';
          var liInner = '<strong>' + esc(title2) + '</strong>';
          if (sub2) liInner += ' <span style="color:var(--muted)">' + esc(sub2) + '</span>';
          if (href2) {
            out += '<li style="padding:8px 0;border-bottom:1px solid var(--border)"><a href="' + esc(href2) + '">' + liInner + '</a></li>';
          } else {
            out += '<li style="padding:8px 0;border-bottom:1px solid var(--border)">' + liInner + '</li>';
          }
        }
        out += '</ul></div>';
        return out;
      }
    }

    // ── kv ────────────────────────────────────────────────────────────────────
    case 'kv': {
      var pairs = resolveValue(comp.pairs || comp.items, data);
      if (!Array.isArray(pairs)) {
        // accept object form too
        if (pairs && typeof pairs === 'object') {
          var keys = Object.keys(pairs);
          var arr = [];
          for (var ki = 0; ki < keys.length; ki++) arr.push({ k: keys[ki], v: pairs[keys[ki]] });
          pairs = arr;
        } else {
          pairs = [];
        }
      }
      var out = '<div class="ax-panel"><dl class="ax-fields">';
      for (var pi = 0; pi < pairs.length; pi++) {
        var pair = pairs[pi];
        var k = pair.k || pair.key || pair.label || '';
        var v = pair.v || pair.value || pair.val || '';
        out += '<dt>' + esc(k) + '</dt><dd>' + esc(v) + '</dd>';
      }
      out += '</dl></div>';
      return out;
    }

    // ── badge ─────────────────────────────────────────────────────────────────
    case 'badge': {
      var label = resolveValue(comp.label || comp.text, data);
      var tone = comp.tone || '';
      // Semantic tone via CSS class (Directive 1) — legacy inline styles removed in favor of classes
      var toneClass = '';
      if (tone === 'ok' || tone === 'green' || tone === 'success') toneClass = ' ax-ok';
      else if (tone === 'warn' || tone === 'yellow' || tone === 'warning') toneClass = ' ax-warn';
      else if (tone === 'err' || tone === 'red' || tone === 'error' || tone === 'danger') toneClass = ' ax-err';
      else if (tone === 'info' || tone === 'blue') toneClass = ' ax-info';
      return '<span class="ax-badge' + toneClass + '">' + esc(label || '') + '</span>';
    }

    // ── progress ──────────────────────────────────────────────────────────────
    case 'progress': {
      var value = resolveValue(comp.value, data);
      var label = resolveValue(comp.label, data);
      var pct = Math.min(100, Math.max(0, parseFloat(value) || 0));
      var out = '<div style="margin:8px 0">';
      if (label) out += '<div style="font-size:12px;color:var(--muted);margin-bottom:4px">' + esc(label) + '</div>';
      out += '<div class="ax-rating"><div class="ax-rating-pill">' + esc(pct) + '%</div>';
      out += '<div class="ax-rating-bar" style="--v:' + pct + '"></div></div>';
      out += '</div>';
      return out;
    }

    // ── timeline ──────────────────────────────────────────────────────────────
    case 'timeline': {
      var items = resolveValue(comp.items, data);
      if (!Array.isArray(items)) items = [];
      var out = '<div class="ax-timeline">';
      for (var ti = 0; ti < items.length; ti++) {
        var item = items[ti];
        var date = item.date || item.time || '';
        var title = item.title || item.label || '';
        var body = item.body || item.text || '';
        out += '<div class="ax-tl-item">';
        if (date) out += '<div class="ax-tl-date">' + esc(date) + '</div>';
        if (title) out += '<h3>' + esc(title) + '</h3>';
        if (body) out += '<p>' + esc(body) + '</p>';
        out += '</div>';
      }
      out += '</div>';
      return out;
    }

    // ── tabs ──────────────────────────────────────────────────────────────────
    case 'tabs': {
      // tabs: { items: [{label, id, children:[...]}] }
      var tabs = comp.items || comp.tabs || [];
      if (!tabs.length) return '';
      var tabBar = '<div class="ax-tabs">';
      var panes = '';
      for (var ti = 0; ti < tabs.length; ti++) {
        var tab = tabs[ti];
        var tabId = tab.id || ('tab-' + ti);
        var tabLabel = resolveValue(tab.label || tab.title, data);
        var isActive = ti === 0 ? ' active' : '';
        tabBar += '<button class="ax-tab' + isActive + '" data-tab="' + esc(tabId) + '">' + esc(tabLabel || '') + '</button>';
        panes += '<div class="ax-tabpane' + isActive + '" id="' + esc(tabId) + '">' +
          buildComponents(tab.children || tab.items || [], data) +
          '</div>';
      }
      tabBar += '</div>';
      return tabBar + panes;
    }

    // ── image ─────────────────────────────────────────────────────────────────
    case 'image': {
      var src = resolveValue(comp.src || comp.url, data);
      var alt = resolveValue(comp.alt || comp.caption, data);
      if (!src) return '';
      return '<div class="ax-gallery" style="column-count:1"><figure>' +
        '<img src="' + esc(src) + '" alt="' + esc(alt || '') + '">' +
        (alt ? '<figcaption>' + esc(alt) + '</figcaption>' : '') +
        '</figure></div>';
    }

    // ── gallery ───────────────────────────────────────────────────────────────
    case 'gallery': {
      var images = resolveValue(comp.images || comp.items, data);
      if (!Array.isArray(images)) images = [];
      var out = '<div class="ax-gallery">';
      for (var gi = 0; gi < images.length; gi++) {
        var img = images[gi];
        if (typeof img === 'string') img = { src: img };
        var src = img.src || img.url || '';
        var alt = img.alt || img.caption || '';
        if (!src) continue;
        out += '<figure><img src="' + esc(src) + '" alt="' + esc(alt) + '">';
        if (alt) out += '<figcaption>' + esc(alt) + '</figcaption>';
        out += '</figure>';
      }
      out += '</div>';
      return out;
    }

    // ── input ─────────────────────────────────────────────────────────────────
    case 'input': {
      var id = comp.id || ('inp-' + Math.random().toString(36).slice(2, 7));
      var label = resolveValue(comp.label, data);
      var placeholder = resolveValue(comp.placeholder, data);
      var defaultVal = resolveValue(comp.default || comp.value, data);
      var formId = comp.form || comp.id || id;
      var inputType = comp.inputType || comp.subtype || 'text';

      var out = '<div class="ax-field-row">';
      if (label) out += '<label for="' + esc(id) + '">' + esc(label) + '</label>';

      if (inputType === 'select' && comp.options) {
        var opts = resolveValue(comp.options, data);
        if (!Array.isArray(opts)) opts = [];
        out += '<select id="' + esc(id) + '" class="ax-select" data-ax-form="' + esc(formId) + '">';
        for (var oi = 0; oi < opts.length; oi++) {
          var opt = opts[oi];
          var optVal = typeof opt === 'string' ? opt : (opt.value || opt.v || '');
          var optLabel = typeof opt === 'string' ? opt : (opt.label || opt.text || optVal);
          var sel = (defaultVal !== undefined && String(defaultVal) === String(optVal)) ? ' selected' : '';
          out += '<option value="' + esc(optVal) + '"' + sel + '>' + esc(optLabel) + '</option>';
        }
        out += '</select>';
      } else if (inputType === 'slider' || inputType === 'range') {
        var min = comp.min !== undefined ? comp.min : 0;
        var max = comp.max !== undefined ? comp.max : 100;
        var step = comp.step || 1;
        var val = defaultVal !== undefined ? defaultVal : min;
        out += '<input type="range" id="' + esc(id) + '" class="ax-slider" ' +
          'min="' + esc(min) + '" max="' + esc(max) + '" step="' + esc(step) + '" ' +
          'value="' + esc(val) + '" data-ax-form="' + esc(formId) + '">';
      } else if (inputType === 'textarea') {
        out += '<textarea id="' + esc(id) + '" class="ax-textarea" ' +
          'placeholder="' + esc(placeholder || '') + '" ' +
          'data-ax-form="' + esc(formId) + '">' +
          esc(defaultVal !== undefined ? defaultVal : '') + '</textarea>';
      } else {
        out += '<input type="' + esc(inputType) + '" id="' + esc(id) + '" class="ax-input" ' +
          'placeholder="' + esc(placeholder || '') + '" ' +
          'value="' + esc(defaultVal !== undefined ? defaultVal : '') + '" ' +
          'data-ax-form="' + esc(formId) + '">';
      }
      out += '</div>';
      return out;
    }

    // ── button ────────────────────────────────────────────────────────────────
    case 'button': {
      var label = resolveValue(comp.label || comp.text, data);
      var action = comp.action || {};
      var ghost = comp.ghost ? ' ax-btn-ghost' : '';
      var actionJson;
      try {
        actionJson = JSON.stringify(action);
      } catch (e) {
        actionJson = '{}';
      }
      return '<button class="ax-btn' + ghost + '" data-ax-action="' + esc(actionJson) + '">' +
        esc(label || 'Submit') + '</button>';
    }

    // ── row ───────────────────────────────────────────────────────────────────
    case 'row': {
      var gap = comp.gap || '12px';
      var align = comp.align || 'center';
      return '<div style="display:flex;gap:' + esc(gap) + ';align-items:' + esc(align) + ';flex-wrap:wrap">' +
        buildComponents(comp.items || comp.children || [], data) +
        '</div>';
    }

    // ── html (legacy lane) ────────────────────────────────────────────────────
    case 'html': {
      // Defense in depth on the legacy lane: strip <script> blocks, inline on*= event handlers,
      // and script-scheme URLs — tag-scoped + attribute-aware (text nodes and quoted attribute
      // VALUES are never touched). Spec strings elsewhere are escaped; this is the only raw path.
      return sanitizeHtmlFragment(comp.content || comp.html || '');
    }

    default:
      return '';
  }
}

/**
 * Build HTML for an array of components.
 * @param {Array} components
 * @param {object} data
 * @returns {string}
 */
function buildComponents(components, data) {
  if (!Array.isArray(components)) return '';
  var out = '';
  for (var i = 0; i < components.length; i++) {
    out += buildComponent(components[i], data);
  }
  return out;
}

/**
 * Build the full inner-HTML string for the board body from a spec.
 * @param {object} spec  — BoardSpec v2
 * @param {object} data  — resolved data bindings
 * @returns {string}
 */
function buildHtml(spec, data) {
  if (!spec || typeof spec !== 'object') return '';
  var d = data || spec.data || {};
  // Reset counters per build for test reproducibility
  // (in browser, counter persists for stable chart IDs across re-renders; card index resets per render)
  _cardIndex = 0;
  return buildComponents(spec.body || [], d);
}

// ── RFC 6902 PATCH ────────────────────────────────────────────────────────────

/**
 * Apply RFC 6902 JSON Patch operations to a spec (pure, no mutation of input).
 * Supports: add, replace, remove. Array paths with "-" for append.
 * @param {object} spec
 * @param {Array}  ops   — [{op, path, value?}]
 * @returns {{ok: boolean, spec?: object, errors?: string[]}}
 */
function applyPatchToSpec(spec, ops) {
  if (!Array.isArray(ops)) return { ok: false, errors: ['ops must be an array'] };

  // Deep clone via JSON round-trip (spec must be JSON-serialisable)
  var cloned;
  try {
    cloned = JSON.parse(JSON.stringify(spec));
  } catch (e) {
    return { ok: false, errors: ['spec is not JSON-serialisable: ' + e.message] };
  }

  var errors = [];

  for (var i = 0; i < ops.length; i++) {
    var op = ops[i];
    if (!op || typeof op !== 'object') { errors.push('op[' + i + '] is not an object'); continue; }
    var result = applyOneOp(cloned, op);
    if (result.error) {
      errors.push('op[' + i + '] ' + op.op + ' "' + op.path + '": ' + result.error);
    } else {
      cloned = result.doc;
    }
  }

  if (errors.length) return { ok: false, errors: errors };
  return { ok: true, spec: cloned };
}

function parsePatchPath(path) {
  // RFC 6902 path: "/a/b/c" or "/a/b/-" (array append)
  if (typeof path !== 'string' || path[0] !== '/') return null;
  if (path === '/') return [''];
  return path.slice(1).split('/').map(function(seg) {
    return seg.replace(/~1/g, '/').replace(/~0/g, '~');
  });
}

function applyOneOp(doc, op) {
  var parts = parsePatchPath(op.path);
  if (!parts) return { error: 'invalid path "' + op.path + '"' };

  if (op.op === 'add' || op.op === 'replace') {
    if (!('value' in op)) return { error: 'missing value' };
    if (parts.length === 1 && parts[0] === '') {
      // replace root
      return { doc: op.value };
    }
    var parent = getAt(doc, parts.slice(0, -1));
    if (parent === undefined) return { error: 'parent path does not exist' };
    var key = parts[parts.length - 1];
    if (Array.isArray(parent)) {
      if (key === '-') {
        parent.push(op.value);
      } else {
        var idx = parseInt(key, 10);
        if (isNaN(idx)) return { error: 'non-numeric index "' + key + '" on array' };
        if (op.op === 'add') {
          parent.splice(idx, 0, op.value);
        } else {
          if (idx < 0 || idx >= parent.length) return { error: 'index ' + idx + ' out of bounds' };
          parent[idx] = op.value;
        }
      }
    } else if (typeof parent === 'object' && parent !== null) {
      if (op.op === 'replace' && !(key in parent)) return { error: 'key "' + key + '" does not exist for replace' };
      parent[key] = op.value;
    } else {
      return { error: 'parent is not an object or array' };
    }
    return { doc: doc };
  }

  if (op.op === 'remove') {
    if (parts.length === 1 && parts[0] === '') return { error: 'cannot remove root' };
    var parent = getAt(doc, parts.slice(0, -1));
    if (parent === undefined) return { error: 'parent path does not exist' };
    var key = parts[parts.length - 1];
    if (Array.isArray(parent)) {
      var idx = parseInt(key, 10);
      if (isNaN(idx) || idx < 0 || idx >= parent.length) return { error: 'invalid array index "' + key + '"' };
      parent.splice(idx, 1);
    } else if (typeof parent === 'object' && parent !== null) {
      if (!(key in parent)) return { error: 'key "' + key + '" does not exist' };
      delete parent[key];
    } else {
      return { error: 'parent is not an object or array' };
    }
    return { doc: doc };
  }

  return { error: 'unsupported op "' + op.op + '"' };
}

function getAt(doc, parts) {
  var cur = doc;
  for (var i = 0; i < parts.length; i++) {
    if (cur === null || cur === undefined) return undefined;
    var key = parts[i];
    if (Array.isArray(cur)) {
      var idx = parseInt(key, 10);
      if (isNaN(idx)) return undefined;
      cur = cur[idx];
    } else {
      cur = cur[key];
    }
  }
  return cur;
}

// ─────────────────────────────────────────────────────────────────────────────
// DOM LAYER — browser only
// ─────────────────────────────────────────────────────────────────────────────

if (typeof document !== 'undefined') {

  // ── Supplemental runtime CSS (injected once) ────────────────────────────
  (function injectStyle() {
    var style = document.createElement('style');
    // ax-loading now uses the shimmer gradient defined in CanvasTemplate.cs CSS.
    // We add the binding transition + board-region transition here since those
    // are runtime-only and not in the static stylesheet.
    style.textContent =
      '[data-ax-bind]{transition:color .15s ease;}' +
      '.ax-board-region{transition:opacity .2s ease;}';
    document.head.appendChild(style);
  })();

  // ── State ─────────────────────────────────────────────────────────────────
  var _spec = null;
  var _data = {};
  var _chartRegistry = {};   // chartId -> Chart instance

  // ── postMessage bridge (matched to CanvasTemplate.cs AskBridgeJs pattern) ─
  // AskBridgeJs posts: window.chrome.webview.postMessage(string)
  // For structured action messages we post JSON strings the same way.
  function axSend(obj) {
    var msg = typeof obj === 'string' ? obj : JSON.stringify(obj);
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(msg);
    } else if (window.parent && window.parent !== window) {
      window.parent.postMessage(msg, '*');
    }
  }

  // ── Number tween ──────────────────────────────────────────────────────────
  function tweenNumber(el, fromVal, toVal, duration) {
    var from = parseFloat(fromVal);
    var to = parseFloat(toVal);
    if (isNaN(from) || isNaN(to) || from === to) {
      el.textContent = toVal;
      return;
    }
    var start = null;
    function step(ts) {
      if (!start) start = ts;
      var progress = Math.min((ts - start) / duration, 1);
      // ease-out cubic
      var eased = 1 - Math.pow(1 - progress, 3);
      var current = from + (to - from) * eased;
      // Preserve original format (integer vs decimal)
      var formatted = Number.isInteger(to) ? Math.round(current).toString() : current.toFixed(2);
      el.textContent = formatted;
      if (progress < 1) requestAnimationFrame(step);
      else el.textContent = String(toVal);
    }
    requestAnimationFrame(step);
  }

  // ── Substitute $form.ID references in action strings ──────────────────────
  function substituteFormValues(str) {
    if (typeof str !== 'string') return str;
    var root = document.querySelector('.ax-shell') || document;
    return str.replace(/\$form\.([A-Za-z0-9_-]+)/g, function(_, id) {
      var el = root.querySelector('[data-ax-form="' + id + '"]');
      if (!el) return '';
      return esc(el.value || '');
    });
  }

  function substituteActionFormValues(action) {
    if (!action || typeof action !== 'object') return action;
    var a = JSON.parse(JSON.stringify(action));
    if (typeof a.text === 'string') a.text = substituteFormValues(a.text);
    if (a.args && typeof a.args === 'object') {
      var keys = Object.keys(a.args);
      for (var i = 0; i < keys.length; i++) {
        if (typeof a.args[keys[i]] === 'string') {
          a.args[keys[i]] = substituteFormValues(a.args[keys[i]]);
        }
      }
    }
    return a;
  }

  // ── Chart.js dark-glass global defaults (Directive 2) ───────────────────
  function applyChartDefaults() {
    if (!window.Chart || !window.Chart.defaults) return;
    var D = window.Chart.defaults;
    // Grid lines: near-invisible
    if (D.scale && D.scale.grid) {
      if (!D.scale.grid._axSet) {
        D.scale.grid.color = 'rgba(255,255,255,.06)';
        D.scale.grid.drawBorder = false;
        D.scale.grid._axSet = true;
      }
    }
    // Tick color + size
    if (D.scale && D.scale.ticks) {
      if (!D.scale.ticks._axSet) {
        D.scale.ticks.color = '#8C8C97';
        D.scale.ticks.font = { size: 11 };
        D.scale.ticks._axSet = true;
      }
    }
    // No axis border
    if (D.scale && D.scale.border) {
      D.scale.border.display = false;
    }
    // Legend: small pills
    if (D.plugins && D.plugins.legend && D.plugins.legend.labels) {
      if (!D.plugins.legend.labels._axSet) {
        D.plugins.legend.labels.usePointStyle = true;
        D.plugins.legend.labels.boxWidth = 8;
        D.plugins.legend.labels.color = '#ECECF0';
        D.plugins.legend.labels._axSet = true;
      }
    }
    // Dark tooltip
    if (D.plugins && D.plugins.tooltip) {
      if (!D.plugins.tooltip._axSet) {
        D.plugins.tooltip.backgroundColor = '#16161E';
        D.plugins.tooltip.borderColor = 'rgba(255,255,255,.08)';
        D.plugins.tooltip.borderWidth = 1;
        D.plugins.tooltip.padding = 10;
        D.plugins.tooltip.cornerRadius = 10;
        D.plugins.tooltip.titleColor = '#ECECF0';
        D.plugins.tooltip.bodyColor = '#8C8C97';
        D.plugins.tooltip._axSet = true;
      }
    }
    // Line defaults: tension, width, point radius 0 (hover 4)
    if (D.elements) {
      if (D.elements.line && !D.elements.line._axSet) {
        D.elements.line.tension = 0.35;
        D.elements.line.borderWidth = 2.5;
        D.elements.line._axSet = true;
      }
      if (D.elements.point && !D.elements.point._axSet) {
        D.elements.point.radius = 0;
        D.elements.point.hoverRadius = 4;
        D.elements.point._axSet = true;
      }
      if (D.elements.bar && !D.elements.bar._axSet) {
        D.elements.bar.borderRadius = 6;
        D.elements.bar._axSet = true;
      }
      if (D.elements.arc && !D.elements.arc._axSet) {
        D.elements.arc.borderWidth = 0;
        D.elements.arc._axSet = true;
      }
    }
    // Bar: maxBarThickness
    if (D.datasets && D.datasets.bar) {
      D.datasets.bar.maxBarThickness = 42;
    }
    // Doughnut: cutout 68%
    if (D.datasets && D.datasets.doughnut) {
      D.datasets.doughnut.cutout = '68%';
    }
    // Animation: 700ms easeOutQuart
    D.animation = D.animation || {};
    if (!D.animation._axSet) {
      D.animation.duration = 700;
      D.animation.easing = 'easeOutQuart';
      D.animation._axSet = true;
    }
  }

  // ── Hydrate (Chart + actions + inputs) ────────────────────────────────────
  function hydrate(root) {
    root = root || document.querySelector('.ax-shell') || document;

    // Apply Chart.js dark-glass defaults once before creating any charts
    applyChartDefaults();

    // Charts
    var canvases = root.querySelectorAll('[data-ax-chart]');
    for (var ci = 0; ci < canvases.length; ci++) {
      var canvas = canvases[ci];
      var chartId = canvas.id;
      var cfgStr = canvas.getAttribute('data-ax-chart');
      var cfg;
      try { cfg = JSON.parse(cfgStr); } catch (e) { continue; }

      if (!cfg || !cfg.type) continue;

      if (window.Chart) {
        // Destroy old instance if same id
        if (_chartRegistry[chartId]) {
          try { _chartRegistry[chartId].destroy(); } catch (e) {}
          delete _chartRegistry[chartId];
        }
        try {
          _chartRegistry[chartId] = new window.Chart(canvas, cfg);
        } catch (e) {
          // Chart.js not ready or config bad — ignore
        }
      }
    }

    // Action buttons
    var buttons = root.querySelectorAll('[data-ax-action]');
    for (var bi = 0; bi < buttons.length; bi++) {
      (function(btn) {
        btn.addEventListener('click', function() {
          var actionStr = btn.getAttribute('data-ax-action');
          var action;
          try { action = JSON.parse(actionStr); } catch (e) { return; }
          action = substituteActionFormValues(action);

          if (action.route === 'tool') {
            btn.classList.add('ax-loading');
            // Mark bound regions as loading
            var regions = (root.querySelectorAll ? root : document).querySelectorAll('[data-ax-bind]');
            for (var ri = 0; ri < regions.length; ri++) regions[ri].classList.add('ax-loading');
          }

          axSend({ type: 'action', action: action });
        });
      })(buttons[bi]);
    }

    // Input: Enter key → trigger first sibling/nearby button
    var inputs = root.querySelectorAll('input.ax-input, textarea.ax-textarea');
    for (var ii = 0; ii < inputs.length; ii++) {
      (function(inp) {
        inp.addEventListener('keydown', function(e) {
          if (e.key !== 'Enter' || e.shiftKey) return;
          // Find next sibling button with data-ax-action
          var parent = inp.closest('.ax-field-row') || inp.parentElement;
          var sibling = parent && parent.nextElementSibling;
          while (sibling) {
            var btn = sibling.matches('[data-ax-action]') ? sibling : sibling.querySelector('[data-ax-action]');
            if (btn) { btn.click(); return; }
            sibling = sibling.nextElementSibling;
          }
          // Fallback: first button in same container
          var container = inp.closest('.ax-card, .ax-panel, .ax-shell') || root;
          var firstBtn = container.querySelector('[data-ax-action]');
          if (firstBtn) firstBtn.click();
        });
      })(inputs[ii]);
    }
  }

  // ── Render ────────────────────────────────────────────────────────────────
  function render() {
    var shell = document.querySelector('.ax-shell');
    if (!shell || !_spec) return;
    var scrollY = window.scrollY;

    var html = buildHtml(_spec, _data);
    var title = _spec.title || 'Axon';
    var safeTitle = esc(title);
    var newInner =
      '<header class="ax-header"><div class="ax-title">' + safeTitle + '</div></header>' +
      '<main class="ax-content">' + html + '</main>';

    function doSwap() {
      shell.innerHTML = newInner;
      // Re-execute any <script> tags (mirrors CanvasTemplate's UpdateJs pattern)
      var scripts = shell.querySelectorAll('script');
      for (var si = 0; si < scripts.length; si++) {
        var s = scripts[si];
        var n = document.createElement('script');
        if (s.src) n.src = s.src; else n.textContent = s.textContent;
        s.replaceWith(n);
      }
      hydrate(shell);
      window.scrollTo(0, scrollY);
    }

    if (document.startViewTransition) {
      document.startViewTransition(doSwap);
    } else {
      doSwap();
    }
  }

  // ── Public API ────────────────────────────────────────────────────────────

  /**
   * Boot: parse #ax-spec, render, hydrate.
   * Called once when the document is ready.
   */
  function boot() {
    var el = document.getElementById('ax-spec');
    if (!el) return;
    try {
      var parsed = JSON.parse(el.textContent);
      _spec = parsed.spec || parsed;
      _data = parsed.data || _spec.data || {};
    } catch (e) {
      return;
    }
    // Widget mode: add body class so CSS rules apply (Directive 6)
    var mode = (_spec && _spec.mode) || '';
    if (mode === 'widget') {
      document.body.classList.add('ax-mode-widget');
    }
    axSend({ type: 'ready' });
    render();
  }

  /**
   * bind(name, newData): update a named data binding and re-render.
   * Stat elements with matching binding get a number tween.
   * @param {string} name
   * @param {*} newData
   */
  function bind(name, newData) {
    // Capture old bound values for tween before re-render
    var oldValues = {};
    var shell = document.querySelector('.ax-shell');
    if (shell) {
      var bound = shell.querySelectorAll('[data-ax-bind]');
      for (var i = 0; i < bound.length; i++) {
        var el = bound[i];
        var binding = el.getAttribute('data-ax-bind');
        oldValues[binding] = el.textContent;
      }
      // Remove loading class from all bound regions
      for (var i = 0; i < bound.length; i++) bound[i].classList.remove('ax-loading');
    }

    _data[name] = newData;
    render();

    // After render: tween any stat values that changed
    if (shell) {
      var bound2 = shell.querySelectorAll('[data-ax-bind]');
      for (var i = 0; i < bound2.length; i++) {
        var el = bound2[i];
        var binding = el.getAttribute('data-ax-bind');
        var oldVal = oldValues[binding];
        var newVal = el.textContent;
        if (oldVal !== undefined && oldVal !== newVal) {
          tweenNumber(el, oldVal, newVal, 400);
        }
      }
    }

    // Remove loading from buttons
    if (shell) {
      var btns = shell.querySelectorAll('.ax-loading[data-ax-action]');
      for (var i = 0; i < btns.length; i++) btns[i].classList.remove('ax-loading');
    }
  }

  /**
   * respec(newSpec): replace the spec (+ merge data), re-render.
   * @param {object} newSpec
   */
  function respec(newSpec) {
    _spec = newSpec;
    if (newSpec.data) _data = Object.assign({}, _data, newSpec.data);
    render();
  }

  /**
   * applyPatch(ops): RFC 6902 patch the spec then re-render.
   * @param {Array} ops
   */
  function applyPatch(ops) {
    var result = applyPatchToSpec(_spec, ops);
    if (result.ok) {
      respec(result.spec);
    }
  }

  // ── Incoming message handler ──────────────────────────────────────────────
  function handleMessage(raw) {
    var msg;
    if (typeof raw === 'string') {
      try { msg = JSON.parse(raw); } catch (e) { return; }
    } else if (raw && typeof raw === 'object') {
      msg = raw;
    } else {
      return;
    }
    if (!msg || typeof msg !== 'object') return;

    if (msg.type === 'data') {
      if (typeof msg.bind === 'string') {
        bind(msg.bind, msg.data);
      }
    } else if (msg.type === 'spec') {
      respec(msg.spec);
    } else if (msg.type === 'patch') {
      applyPatch(msg.ops);
    }
  }

  // WebView2 message listener
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', function(ev) {
      try { handleMessage(ev.data); } catch (e) {}
    });
  }

  // iframe/phone postMessage listener
  window.addEventListener('message', function(ev) {
    try { handleMessage(ev.data); } catch (e) {}
  });

  // ── Auto-boot on DOMContentLoaded ─────────────────────────────────────────
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }

  // ── Public surface ────────────────────────────────────────────────────────
  window.axBoard = {
    boot: boot,
    bind: bind,
    respec: respec,
    applyPatch: applyPatch,
    buildHtml: buildHtml,
    resolvePath: resolvePath
  };
}

// ─────────────────────────────────────────────────────────────────────────────
// Node export (for testing)
// ─────────────────────────────────────────────────────────────────────────────
if (typeof module !== 'undefined') {
  module.exports = {
    esc: esc,
    resolvePath: resolvePath,
    interpolate: interpolate,
    isBinding: isBinding,
    buildHtml: buildHtml,
    applyPatchToSpec: applyPatchToSpec,
    mdLite: mdLite,
    buildComponent: buildComponent,
    // New exports for visual overhaul (Directive 1-7)
    fmtNumber: fmtNumber,
    isNumericCell: isNumericCell,
    paletteColor: paletteColor,
    PALETTE: PALETTE
  };
}
