/**
 * axboard.js — Axon "Living Boards" renderer  (Viewer v2 + ECharts)
 * =================================================================
 * Self-contained, dual-environment: browser renders boards; Node exports pure functions.
 * Chart engine: ECharts (loaded via https://assets.axon.test/echarts.min.js virtual host;
 * CDN fallback for phone iframe). Global `echarts` is registered once with the axon theme.
 *
 * Integration notes (matched from CanvasTemplate.cs):
 *   Container : document.querySelector('.ax-shell')  — same target as window.axUpdate
 *   postMessage: window.chrome.webview.postMessage(jsonString) for action/ready messages
 *                parent.postMessage(jsonString, '*') for phone iframe fallback
 *   Morph      : replaces .ax-shell innerHTML, wrapped in document.startViewTransition
 *   axUpdate   : existing CanvasTemplate.cs pattern (BuildShellInner)
 */

// ─────────────────────────────────────────────────────────────────────────────
// PURE LAYER — Node-testable, no DOM access
// ─────────────────────────────────────────────────────────────────────────────

/**
 * Categorical palette — design-v3 chart series (primary 8 + 4 extended).
 * Used for auto-cycling chart series colors.
 */
var PALETTE = ['#60A5FA', '#34D399', '#FBBF24', '#F87171', '#A78BFA', '#22D3EE',
               '#FB923C', '#E879F9', '#818CF8', '#4ADE80', '#F472B6', '#38BDF8'];

/**
 * Categorical palette for the "terminal" theme (phosphor-green CRT) — a monochrome green ramp
 * standing in for hue, since a multi-color categorical palette would break the theme's whole
 * premise. Cycles the SAME way PALETTE does; series read as distinct via luminance, not color.
 */
var PALETTE_TERMINAL = ['#39e75f', '#9dffb4', '#1f9e3c', '#c8ffd6', '#0f5a22', '#66f08a',
                         '#bdf5c9', '#2fbf52', '#7dffa0', '#1b7a30', '#e4fff0', '#57cc7a'];

/**
 * Normalizes an arbitrary theme value to one of the three known board themes. Pure (no DOM) so
 * it is directly Node-testable. An OMITTED/garbage theme normalizes to "ops" (NOT "terminal") —
 * that keeps every existing theme-less buildOption()/paletteColor() call (including the shared
 * pure-layer test suite, which pins the original violet/cyan chart colors) byte-identical. The
 * DOM layer's hydrate() always passes an EXPLICIT resolved theme (falling back to "terminal" —
 * the product default — only when actually rendering with no theme class present), so real
 * board rendering still gets the terminal palette; only a bare, theme-less function call doesn't.
 * @param {*} theme
 * @returns {'ops'|'hud'|'terminal'}
 */
function normalizeChartTheme(theme) {
  if (theme === 'terminal') return 'terminal';
  if (theme === 'hud') return 'hud';
  return 'ops';
}

/**
 * Returns the active categorical palette array for a (normalized) theme.
 * @param {string} theme
 * @returns {string[]}
 */
function chartPalette(theme) {
  return normalizeChartTheme(theme) === 'terminal' ? PALETTE_TERMINAL : PALETTE;
}

/**
 * Returns the palette color at index i (cycles) for the given theme. Theme omitted/garbage
 * normalizes to "ops" (the base PALETTE) — see normalizeChartTheme — preserving the original
 * no-arg call shape byte-for-byte.
 * @param {number} i
 * @param {string} [theme]
 * @returns {string}
 */
function paletteColor(i, theme) {
  var pal = chartPalette(theme);
  return pal[i % pal.length];
}

/**
 * Number formatter: compact notation for large numbers, locale for thousands.
 * @param {*} v
 * @returns {string}
 */
function fmtNumber(v) {
  if (v === null || v === undefined) return '';
  if (typeof v === 'string') {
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
 * Returns true if a cell value looks like a numeric value.
 * @param {*} v
 * @returns {boolean}
 */
function isNumericCell(v) {
  if (v === null || v === undefined || v === '') return false;
  var s = String(v).trim();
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
 * @param {object} data
 * @param {string} path
 * @returns {*}
 */
function resolvePath(data, path) {
  if (typeof path !== 'string' || path.slice(0, 2) !== '$.') return undefined;
  var parts = path.slice(2).split('.');
  var cur = data;
  for (var i = 0; i < parts.length; i++) {
    if (cur === null || cur === undefined) return undefined;
    var part = parts[i];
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
 * Resolve a display string: bare binding paths ("$.foo") are resolved to their
 * data value; interpolation templates ("Price: {$.foo}") go through interpolate();
 * non-string values and plain strings pass through unchanged.
 * Fallback: if a bare path resolves to undefined/null, return the original string
 * (so static text that happens to start with "$." is never silently blanked).
 * @param {*} str
 * @param {object} data
 * @returns {*}  resolved value (may be non-string) or original str
 */
function resolveText(str, data) {
  if (typeof str !== 'string') return str;
  if (/^\$\.[\w$\[\]."'\-]+$/.test(str.trim())) {
    var resolved = resolvePath(data, str.trim());
    return (resolved === undefined || resolved === null) ? str : resolved;
  }
  return interpolate(str, data);
}

/**
 * Returns true if v is a binding expression (string starting with "$.").
 * @param {*} v
 * @returns {boolean}
 */
function isBinding(v) {
  return typeof v === 'string' && v.slice(0, 2) === '$.';
}

// Build the wire message for a board action. The host (BoardActionRouter.Parse) and the phone (PhonePage)
// both read `type` and `route` at the TOP LEVEL, so the action's fields are SPREAD flat — a nested
// {type:'action', action:{...}} has no top-level route, so BoardProtocol.Classify drops it as a lifecycle
// frame ("protocol frame 'action' dropped"): the bug that made every board click silently do nothing.
// Top-level (export scope) + pure, so the flat shape is test-locked.
function buildActionMessage(action) {
  return Object.assign({ type: 'action' }, action || {});
}

// ── Click-guard (double-fire fix) ────────────────────────────────────────────
// Bug: the [data-ax-action] click handler added the 'ax-loading' class but never CHECKED it, so
// a single tap could post the SAME action twice (observed: one tap → two task_toggle calls
// ~800ms apart — toggle then revert). Two independent, pure, Node-testable guards live here; the
// DOM layer (hydrate()'s click handler) wires them around axSend. See also App.xaml.cs
// HandleBoardAction's server-side (board,action,args-json) dedupe — belt-and-braces.

/** Default cooldown window (ms) — how long an identical action signature is suppressed for. */
var ACTION_COOLDOWN_MS = 1000;

/**
 * Stable signature for an action object — same shape → same string. Used as the cooldown key so
 * two DIFFERENT elements carrying the identical action (e.g. two rows of the same checklist
 * item rendered twice) still dedupe against each other, not just the same element.
 * @param {object} action
 * @returns {string}
 */
function actionSignature(action) {
  try { return JSON.stringify(action); } catch (e) { return String(action); }
}

/**
 * Returns true if `sig` fired within the last `windowMs` (default ACTION_COOLDOWN_MS), per the
 * timestamps recorded in `cooldowns`. Pure — takes the map explicitly rather than closing over
 * module state, so it's directly Node-testable.
 * @param {object} cooldowns  map of signature -> last-fired epoch ms
 * @param {string} sig
 * @param {number} nowMs
 * @param {number} [windowMs]
 * @returns {boolean}
 */
function actionOnCooldown(cooldowns, sig, nowMs, windowMs) {
  var w = typeof windowMs === 'number' ? windowMs : ACTION_COOLDOWN_MS;
  var last = cooldowns && cooldowns[sig];
  return typeof last === 'number' && (nowMs - last) < w;
}

/**
 * Records `sig` as fired at `nowMs` in `cooldowns` (mutates and returns it for chaining).
 * @param {object} cooldowns
 * @param {string} sig
 * @param {number} nowMs
 * @returns {object}
 */
function recordActionCooldown(cooldowns, sig, nowMs) {
  if (cooldowns) cooldowns[sig] = nowMs;
  return cooldowns;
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
 * @param {string} s
 * @returns {string}
 */
function mdLite(s) {
  if (typeof s !== 'string') return '';
  var e = esc(s);
  e = e.replace(/^### (.+)$/gm, '<h3>$1</h3>');
  e = e.replace(/^## (.+)$/gm, '<h2>$1</h2>');
  e = e.replace(/^# (.+)$/gm, '<h1>$1</h1>');
  e = e.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
  e = e.replace(/\*([^*]+)\*/g, '<em>$1</em>');
  e = e.replace(/`([^`]+)`/g, '<code>$1</code>');
  e = e.replace(/\[([^\]]+)\]\(([^)]+)\)/g, function(_, text, url) {
    var trimmed = url.trim();
    if (/^https?:\/\//i.test(trimmed)) {
      return '<a href="' + esc(trimmed) + '" target="_blank" rel="noopener">' + text + '</a>';
    }
    return text;
  });
  e = e.replace(/((?:^- .+\n?)+)/gm, function(block) {
    var items = block.replace(/^- (.+)$/gm, '<li>$1</li>');
    return '<ul>' + items + '</ul>';
  });
  var paras = e.split(/\n{2,}/);
  e = paras.map(function(p) {
    p = p.trim();
    if (!p) return '';
    if (/^<(h[123]|ul|ol|li|blockquote)/.test(p)) return p;
    return '<p>' + p.replace(/\n/g, ' ') + '</p>';
  }).filter(Boolean).join('\n');
  return e;
}

// ── HTML-FRAGMENT SANITIZER (the legacy `html` lane) ─────────────────────────

/**
 * Defense-in-depth sanitizer for the raw-HTML component.
 * Strips: <script> blocks, on* attributes, javascript:/vbscript:/data:text/html URLs.
 * @param {string} raw
 * @returns {string}
 */
function sanitizeHtmlFragment(raw) {
  if (typeof raw !== 'string') return '';
  raw = raw.replace(/<script\b[\s\S]*?<\/script\s*>/gi, '');
  raw = raw.replace(/<\/?script\b[^>]*>/gi, '');
  return raw.replace(
    /<([a-zA-Z][a-zA-Z0-9-]*)((?:[^>"']|"[^"]*"|'[^']*')*?)(\s*\/?)>/g,
    function (whole, name, attrs, tail) {
      return '<' + name + sanitizeAttrs(attrs) + tail + '>';
    }
  );
}

/**
 * Rebuild one tag's attribute chunk: drop on* handlers, neutralize script-scheme URLs.
 * @param {string} attrs
 * @returns {string}
 */
function sanitizeAttrs(attrs) {
  var out = '';
  var re = /([a-zA-Z_:][-a-zA-Z0-9_:.]*)(\s*=\s*("[^"]*"|'[^']*'|[^\s"'>]*))?/g;
  var m;
  while ((m = re.exec(attrs)) !== null) {
    if (m[0] === '') { re.lastIndex++; continue; }
    var name = m[1];
    if (/^on/i.test(name)) continue;
    var eq = m[2];
    var val = m[3];
    if (val !== undefined && /^(href|src|xlink:href|formaction|action)$/i.test(name)) {
      var quote = '';
      var inner = val;
      if (val.length >= 2 && (val.charAt(0) === '"' || val.charAt(0) === "'") &&
          val.charAt(val.length - 1) === val.charAt(0)) {
        quote = val.charAt(0);
        inner = val.slice(1, -1);
      }
      var probe = inner
        .replace(/&#x([0-9a-f]+);?/gi, function (_, h) { return String.fromCharCode(parseInt(h, 16)); })
        .replace(/&#(\d+);?/g, function (_, d) { return String.fromCharCode(parseInt(d, 10)); })
        .replace(/&colon;/gi, ':')
        .replace(/&(tab|newline);/gi, ' ')
        .replace(/[\s\x00-\x1F]+/g, '')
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

// ── CSS SANITIZER (per-board custom CSS) ─────────────────────────────────────

/**
 * Sanitize per-board custom CSS. Pure function, no side effects.
 * Strips: @import, url() (replaced with url(none)), javascript:, expression(), behavior:,
 *         position:fixed (replaced with position:absolute), HTML tags, </style sequences.
 * Scopes all rule selectors under .ax-shell via scopeSelectors().
 * @param {string} raw
 * @returns {string}
 */
function sanitizeCss(raw) {
  if (!raw || typeof raw !== 'string') return '';

  // Strip <script>...<\/script> blocks (content included)
  var css = raw.replace(/<script[\s\S]*?<\/script>/gi, '');
  // Strip remaining HTML tags (including <\/style escape attempts)
  css = css.replace(/<[^>]*>/g, '');

  // Strip @import rules entirely
  css = css.replace(/@import\b[^;]*/gi, '');

  // Strip url() values — no external loads
  css = css.replace(/url\s*\([^)]*\)/gi, 'url(none)');

  // Strip javascript: references
  css = css.replace(/javascript\s*:/gi, 'invalid:');

  // Strip expression() — IE legacy
  css = css.replace(/expression\s*\([^)]*\)/gi, 'invalid');

  // Strip behavior: — IE only
  css = css.replace(/behavior\s*:[^;]*/gi, '');

  // Replace position:fixed with position:absolute
  css = css.replace(/position\s*:\s*fixed/gi, 'position:absolute');

  // Scope all selectors
  css = scopeSelectors(css);

  return css;
}

/**
 * Scope all CSS selectors with .ax-shell prefix.
 * Handles: regular rules, @media/@supports (recurse), @keyframes (verbatim).
 * @param {string} css
 * @returns {string}
 */
function scopeSelectors(css) {
  var out = '';
  var i = 0;
  var len = css.length;

  while (i < len) {
    // Check for @-rule
    if (css[i] === '@') {
      var atEnd = css.indexOf('{', i);
      if (atEnd === -1) { out += css.slice(i); break; }
      var atRule = css.slice(i, atEnd + 1).trim();
      var atKeyword = atRule.split(/[\s({]/)[0].toLowerCase();

      if (atKeyword === '@keyframes' || atKeyword === '@-webkit-keyframes' ||
          atKeyword === '@-moz-keyframes') {
        // Copy entire @keyframes block verbatim — selectors inside are %, from, to
        var depth = 1;
        var j = atEnd + 1;
        while (j < len && depth > 0) {
          if (css[j] === '{') depth++;
          else if (css[j] === '}') depth--;
          j++;
        }
        out += css.slice(i, j);
        i = j;
      } else if (atKeyword === '@media' || atKeyword === '@supports' ||
                 atKeyword === '@layer' || atKeyword === '@container') {
        // Output @-header, recurse into body
        out += css.slice(i, atEnd + 1);
        var depth2 = 1;
        var k = atEnd + 1;
        var bodyStart = k;
        while (k < len && depth2 > 0) {
          if (css[k] === '{') depth2++;
          else if (css[k] === '}') depth2--;
          k++;
        }
        var inner = css.slice(bodyStart, k - 1);
        out += scopeSelectors(inner);
        out += '}';
        i = k;
      } else {
        // Other @-rules — copy verbatim until semicolon or block end
        var semiPos = css.indexOf(';', i);
        var bracePos = css.indexOf('{', i);
        if (semiPos !== -1 && (bracePos === -1 || semiPos < bracePos)) {
          out += css.slice(i, semiPos + 1);
          i = semiPos + 1;
        } else if (bracePos !== -1) {
          var depth3 = 1;
          var m2 = bracePos + 1;
          while (m2 < len && depth3 > 0) {
            if (css[m2] === '{') depth3++;
            else if (css[m2] === '}') depth3--;
            m2++;
          }
          out += css.slice(i, m2);
          i = m2;
        } else {
          out += css.slice(i);
          break;
        }
      }
      continue;
    }

    // Regular rule: find the opening brace
    var ruleStart = i;
    var braceOpen = css.indexOf('{', i);
    if (braceOpen === -1) { out += css.slice(i); break; }

    var braceClose = css.indexOf('}', braceOpen);
    if (braceClose === -1) { out += css.slice(i); break; }

    var selectorStr = css.slice(ruleStart, braceOpen).trim();
    var declarations = css.slice(braceOpen, braceClose + 1);

    if (selectorStr.length === 0) {
      out += declarations;
      i = braceClose + 1;
      continue;
    }

    // Scope each comma-separated selector
    var scoped = selectorStr.split(',').map(function (sel) {
      sel = sel.trim();
      if (!sel) return '';
      if (sel.indexOf('.ax-shell') === 0) return sel; // already scoped
      if (sel === ':root') return '.ax-shell';
      if (sel === 'html' || sel === 'body') return '.ax-shell';
      if (sel.indexOf('html ') === 0) return '.ax-shell ' + sel.slice(5);
      if (sel.indexOf('body ') === 0) return '.ax-shell ' + sel.slice(5);
      return '.ax-shell ' + sel;
    }).filter(Boolean).join(', ');

    out += scoped + ' ' + declarations + '\n';
    i = braceClose + 1;
  }

  return out;
}

// ── ECHARTS OPTION BUILDERS ───────────────────────────────────────────────────

/**
 * Animation config applied to all ECharts option objects.
 */
var ANIMATION_CFG = {
  animation: true,
  animationDuration: 600,
  animationEasing: 'cubicOut'
};

/**
 * Convert a hex color + alpha (0-1) to rgba(...).
 * @param {string} hex  e.g. '#7C5CFF'
 * @param {number} alpha
 * @returns {string}
 */
function hexAlpha(hex, alpha) {
  var r = parseInt(hex.slice(1, 3), 16);
  var g = parseInt(hex.slice(3, 5), 16);
  var b = parseInt(hex.slice(5, 7), 16);
  return 'rgba(' + r + ',' + g + ',' + b + ',' + alpha + ')';
}

/**
 * Normalize series input to [{name, data}] form.
 * @param {*} series
 * @param {Array} labels
 * @returns {Array}
 */
function normalizeSeries(series, labels) {
  if (!Array.isArray(series) || series.length === 0) return [];
  // Array of numbers (single series)
  if (typeof series[0] === 'number' || series[0] === null) {
    return [{ name: '', data: series }];
  }
  // Array of {name, data} objects
  if (series[0] && typeof series[0] === 'object' && 'data' in series[0]) {
    return series;
  }
  // Candlestick OHLC passthrough
  if (series[0] && typeof series[0] === 'object' && ('o' in series[0] || 'open' in series[0])) {
    return series;
  }
  return [{ name: '', data: series }];
}

/** Shared grid/axis base for cartesian charts — design-v3 tightened margins. */
/**
 * Tooltip number formatter: raw series floats leak full precision into tooltips
 * ("7,320.58984375" observed live). Round to 2dp, trim trailing zeros, locale-group.
 * @param {*} v
 * @returns {string}
 */
function tooltipNumber(v) {
  if (typeof v !== 'number' || !isFinite(v)) return v == null ? '' : String(v);
  var r = Math.round(v * 100) / 100;
  return r.toLocaleString('en-US', { maximumFractionDigits: 2 });
}

function cartesianBase() {
  return {
    // Tight grid: left 8 containLabel, right 8, top 8, bottom 24
    // (top becomes 28 at render-time when a title row is present — controlled via data-ax-grid-top)
    grid: { left: 8, right: 8, top: 8, bottom: 24, containLabel: true },
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' }, valueFormatter: tooltipNumber },
    // Axis: 10px --text-secondary labels, rgba splitLine, hide y-axis line+ticks
    _axonAxes: true
  };
}

/**
 * Apply design-v3 axis style to a built cartesian option.
 * Sets axis label size, splitLine opacity, and hides y-axis line/ticks.
 * @param {object} opt
 * @returns {object}
 */
function applyAxisStyle(opt) {
  if (!opt || !opt._axonAxes) return opt;
  var muted = '#9090A8';
  var splitLine = { lineStyle: { color: 'rgba(255,255,255,.04)', type: 'solid' } };
  if (opt.xAxis) {
    opt.xAxis = Object.assign({}, opt.xAxis, {
      axisLabel: Object.assign({ fontSize: 10, color: muted }, opt.xAxis.axisLabel || {}),
      splitLine: splitLine
    });
  }
  if (opt.yAxis) {
    opt.yAxis = Object.assign({}, opt.yAxis, {
      axisLine: { show: false },
      axisTick: { show: false },
      axisLabel: Object.assign({ fontSize: 10, color: muted }, opt.yAxis.axisLabel || {}),
      splitLine: splitLine
    });
  }
  return opt;
}

/** Emphasis/glow shadow tint used on hover — matches the theme's accent hue. */
function emphasisShadowColor(theme) {
  return normalizeChartTheme(theme) === 'terminal' ? 'rgba(57,231,95,0.4)' : 'rgba(124,92,255,0.4)';
}

function buildBar(labels, seriesArr, horizontal, theme) {
  var pal = chartPalette(theme);
  var base = cartesianBase();
  base.tooltip.axisPointer.type = 'shadow';
  var option = Object.assign({}, base, ANIMATION_CFG, {
    xAxis: horizontal
      ? { type: 'value' }
      : { type: 'category', data: labels, axisTick: { alignWithLabel: true } },
    yAxis: horizontal
      ? { type: 'category', data: labels }
      : { type: 'value' },
    series: seriesArr.map(function (s, i) {
      return {
        name: s.name || '',
        type: 'bar',
        data: s.data,
        itemStyle: {
          color: pal[i % pal.length],
          borderRadius: [4, 4, 0, 0]
        },
        emphasis: {
          itemStyle: { shadowBlur: 10, shadowColor: emphasisShadowColor(theme) }
        },
        barMaxWidth: 48
      };
    })
  });
  if (seriesArr.length > 1) {
    option.legend = { show: true, bottom: 0 };
    option.grid = Object.assign({}, option.grid, { bottom: 40 });
  }
  return applyAxisStyle(option);
}

function buildLine(labels, seriesArr, theme) {
  var pal = chartPalette(theme);
  var base = cartesianBase();
  base.tooltip.axisPointer.type = 'line';
  return applyAxisStyle(Object.assign({}, base, ANIMATION_CFG, {
    xAxis: { type: 'category', data: labels, boundaryGap: false },
    yAxis: { type: 'value' },
    series: seriesArr.map(function (s, i) {
      var color = pal[i % pal.length];
      return {
        name: s.name || '',
        type: 'line',
        data: s.data,
        smooth: true,
        symbol: 'circle',
        symbolSize: 6,
        lineStyle: { color: color, width: 2.5 },
        itemStyle: { color: color, borderWidth: 2, borderColor: '#16161E' },
        emphasis: {
          scale: true,
          lineStyle: { width: 3.5, shadowBlur: 8, shadowColor: color }
        }
      };
    }),
    legend: seriesArr.length > 1 ? { show: true, bottom: 0 } : undefined
  }));
}

function buildArea(labels, seriesArr, theme) {
  var pal = chartPalette(theme);
  var base = buildLine(labels, seriesArr, theme);
  base.series = base.series.map(function (s, i) {
    var color = pal[i % pal.length];
    return Object.assign({}, s, {
      areaStyle: {
        color: {
          type: 'linear', x: 0, y: 0, x2: 0, y2: 1,
          colorStops: [
            { offset: 0, color: hexAlpha(color, 0.35) },
            { offset: 1, color: hexAlpha(color, 0.02) }
          ]
        }
      }
    });
  });
  return base;
}

function buildPie(seriesArr) {
  var data = seriesArr.length > 0 ? seriesArr[0].data : [];
  var items = Array.isArray(data) ? data.map(function (v, i) {
    if (v && typeof v === 'object' && 'name' in v) return v;
    return { value: v, name: String(i) };
  }) : [];
  return Object.assign({}, ANIMATION_CFG, {
    tooltip: { trigger: 'item', formatter: '{b}: {c} ({d}%)' },
    legend: { show: true, bottom: 0, type: 'scroll' },
    series: [{
      type: 'pie',
      radius: ['0%', '65%'],
      center: ['50%', '46%'],
      data: items,
      label: { color: '#ECECF0', fontSize: 12 },
      emphasis: {
        itemStyle: { shadowBlur: 15, shadowColor: 'rgba(0,0,0,0.5)' },
        scale: true
      }
    }]
  });
}

function buildDonut(seriesArr) {
  var opt = buildPie(seriesArr);
  opt.series[0].radius = ['45%', '68%'];
  opt.series[0].label = { color: '#ECECF0' };
  opt.series[0].labelLine = { show: false };
  return opt;
}

function buildScatter(seriesArr, theme) {
  var pal = chartPalette(theme);
  var base = cartesianBase();
  base.tooltip.trigger = 'item';
  return applyAxisStyle(Object.assign({}, base, ANIMATION_CFG, {
    xAxis: { type: 'value', scale: true },
    yAxis: { type: 'value', scale: true },
    series: seriesArr.map(function (s, i) {
      return {
        name: s.name || '',
        type: 'scatter',
        data: s.data,
        symbolSize: 10,
        itemStyle: { color: pal[i % pal.length], opacity: 0.85 }
      };
    })
  }));
}

/**
 * Format an epoch-seconds timestamp as a readable label.
 * Span <= 48h (172800s) detected by comparing first and last t values in an
 * array; when called for a single point the caller passes the span hint.
 * @param {number} epochSec
 * @param {boolean} shortForm  true → "HH:MM", false → "MMM D"
 * @returns {string}
 */
function formatEpochLabel(epochSec, shortForm) {
  var ms = epochSec * 1000;
  var d = new Date(ms);
  if (shortForm) {
    var hh = d.getHours();
    var mm = d.getMinutes();
    return (hh < 10 ? '0' : '') + hh + ':' + (mm < 10 ? '0' : '') + mm;
  }
  var months = ['Jan','Feb','Mar','Apr','May','Jun','Jul','Aug','Sep','Oct','Nov','Dec'];
  return months[d.getMonth()] + ' ' + d.getDate();
}

/**
 * Detect whether an array of points looks like data_lookup OHLC/time-series
 * points (objects with numeric `t` plus at least one of o/h/l/c/v).
 * @param {Array} arr
 * @returns {boolean}
 */
function isDataLookupSeries(arr) {
  if (!Array.isArray(arr) || arr.length === 0) return false;
  var p = arr[0];
  return p && typeof p === 'object' && typeof p.t === 'number' &&
    (p.o !== undefined || p.h !== undefined || p.l !== undefined ||
     p.c !== undefined || p.v !== undefined);
}

/**
 * Unwrap a data_lookup result object into a raw series array (or return arr
 * unchanged if it is already an array).
 * Checks .series / .points / .data / .values in that order.
 * Also captures the symbol/name for labelling if present.
 * @param {*} raw
 * @returns {{ arr: Array, symbol: string }}
 */
function unwrapSeriesObject(raw) {
  if (Array.isArray(raw)) return { arr: raw, symbol: '' };
  if (raw && typeof raw === 'object') {
    var symbol = raw.symbol || raw.name || '';
    var arr = raw.series || raw.points || raw.data || raw.values;
    if (Array.isArray(arr)) return { arr: arr, symbol: symbol };
    // object map {k:v} for pie/donut
    var keys = Object.keys(raw);
    // filter out meta fields
    var metaFields = { kind:1, symbol:1, name:1, price:1, change:1, changePct:1,
                       currencyOrUnit:1, updated:1, series:1, points:1, data:1, values:1 };
    var dataKeys = keys.filter(function(k) { return !metaFields[k]; });
    if (dataKeys.length > 0 && typeof raw[dataKeys[0]] === 'number') {
      // treat remaining numeric keys as pie entries
      return { arr: dataKeys.map(function(k) { return { name: k, value: raw[k] }; }), symbol: symbol };
    }
  }
  return { arr: [], symbol: '' };
}

/**
 * Adapt a raw series value (from binding resolution) into the form that the
 * chart builder for `kind` expects, storing results back on a cloned spec.
 * Pure function — no DOM access.
 * @param {object} spec   shallow-cloned chart spec (will be mutated)
 * @param {string} kind
 * @param {string} seriesName  fallback series name (from symbol etc.)
 * @returns {object}  same spec reference (mutated for convenience)
 */
function adaptChartData(spec, kind, seriesName) {
  // Determine raw input: spec.series takes priority, then spec.data
  var raw = spec.series !== undefined ? spec.series : spec.data;
  if (raw === undefined || raw === null) return spec;

  // Unwrap object wrapper if needed
  var unwrapped = unwrapSeriesObject(raw);
  var arr = unwrapped.arr;
  var symbol = unwrapped.symbol || seriesName || '';

  if (!Array.isArray(arr) || arr.length === 0) {
    // pie/donut: object map {k:v} already handled by unwrapSeriesObject
    spec.series = arr;
    return spec;
  }

  if (kind === 'candlestick') {
    // Candlestick: expects spec.series = array of OHLC point objects.
    // Detect span for date formatting
    var firstT = arr[0] && arr[0].t;
    var lastT = arr[arr.length - 1] && arr[arr.length - 1].t;
    var span = (typeof firstT === 'number' && typeof lastT === 'number')
      ? Math.abs(lastT - firstT) : 0;
    var shortForm = span <= 172800;

    // Attach formatted labels to each point so buildCandlestick can use them
    spec.series = arr.map(function(d) {
      var pt = Object.assign({}, d);
      if (typeof d.t === 'number') pt._label = formatEpochLabel(d.t, shortForm);
      return pt;
    });
    return spec;
  }

  if (kind === 'line' || kind === 'area' || kind === 'bar') {
    if (isDataLookupSeries(arr)) {
      // Derive labels from t, values from c (fallback v, then o)
      var firstT2 = arr[0] && arr[0].t;
      var lastT2 = arr[arr.length - 1] && arr[arr.length - 1].t;
      var span2 = (typeof firstT2 === 'number' && typeof lastT2 === 'number')
        ? Math.abs(lastT2 - firstT2) : 0;
      var shortForm2 = span2 <= 172800;
      var labels = [];
      var values = [];
      for (var i = 0; i < arr.length; i++) {
        var pt = arr[i];
        labels.push(typeof pt.t === 'number' ? formatEpochLabel(pt.t, shortForm2) : String(pt.t));
        var val = pt.c !== undefined ? pt.c : (pt.v !== undefined ? pt.v : (pt.o !== undefined ? pt.o : null));
        values.push(val);
      }
      spec.labels = labels;
      spec.series = [{ name: spec.label || symbol, data: values }];
      // Market series sit far from zero — a zero-based axis renders them as a flat line.
      // Default the value axis to scale (start near data min); explicit spec.scale wins.
      if (kind !== 'bar' && spec.scale === undefined) spec.scale = true;
      return spec;
    }
    // Already an array of plain values or {name,data} — leave as-is
    spec.series = arr;
    return spec;
  }

  if (kind === 'pie' || kind === 'donut') {
    // Array of {name,value} → pass through; object map already unwrapped above
    spec.series = arr;
    return spec;
  }

  // scatter, gauge, heatmap — just place the unwrapped array
  spec.series = arr;
  return spec;
}

/**
 * Applies spec.scale to a built cartesian option's value y-axis (line/area).
 * scale:true makes ECharts start the axis near the data min instead of zero.
 * @param {object} option built ECharts option
 * @param {object} spec   chart spec (may carry scale)
 * @returns {object} the option (axis cloned when modified)
 */
function applyAxisScale(option, spec) {
  if (spec && spec.scale === true && option && option.yAxis && option.yAxis.type === 'value') {
    option.yAxis = Object.assign({}, option.yAxis, { scale: true });
  }
  return option;
}

function buildCandlestick(spec, theme) {
  var rawSeries = spec.series || [];
  var dates = [];
  var ohlc = [];
  rawSeries.forEach(function (d) {
    // Use pre-formatted label if adaptChartData added one; otherwise fall back
    var label = d._label !== undefined ? d._label : (d.t || d.time || '');
    var o = d.o !== undefined ? d.o : (d.open || 0);
    var c = d.c !== undefined ? d.c : (d.close || 0);
    var l = d.l !== undefined ? d.l : (d.low || 0);
    var h = d.h !== undefined ? d.h : (d.high || 0);
    dates.push(label);
    ohlc.push([o, c, l, h]); // ECharts: [open, close, low, high]
  });
  var base = cartesianBase();
  base.tooltip = {
    trigger: 'axis',
    axisPointer: { type: 'cross' },
    valueFormatter: tooltipNumber
  };
  // Terminal is monochrome green — up/down read via a FILLED (bullish) vs HOLLOW (bearish)
  // body instead of a second hue, same brightness-and-pattern encoding as the CSS badges.
  var candleStyle = normalizeChartTheme(theme) === 'terminal'
    ? { color: '#39e75f', color0: 'transparent', borderColor: '#39e75f', borderColor0: '#1b7a30', borderWidth: 1.5 }
    : { color: '#34D399', color0: '#FB7185', borderColor: '#34D399', borderColor0: '#FB7185', borderWidth: 1.5 };
  return applyAxisStyle(Object.assign({}, base, ANIMATION_CFG, {
    xAxis: { type: 'category', data: dates, boundaryGap: true },
    yAxis: { type: 'value', scale: true, splitArea: { show: true, areaStyle: {
      color: ['rgba(255,255,255,0.015)', 'transparent']
    }}},
    series: [{
      type: 'candlestick',
      data: ohlc,
      itemStyle: candleStyle
    }]
  }));
}

function buildGauge(spec, theme) {
  var value = spec.value !== undefined ? spec.value : 0;
  var min = spec.min !== undefined ? spec.min : 0;
  var max = spec.max !== undefined ? spec.max : 100;
  var label = spec.label || '';
  var isTerminal = normalizeChartTheme(theme) === 'terminal';
  var progressStops = isTerminal
    ? [{ offset: 0, color: '#1b7a30' }, { offset: 1, color: '#9dffb4' }] // dim -> bright green
    : [{ offset: 0, color: '#7C5CFF' }, { offset: 1, color: '#22D3EE' }]; // violet -> cyan
  var pointerColor = isTerminal ? '#9dffb4' : '#7C5CFF';
  return Object.assign({}, ANIMATION_CFG, {
    tooltip: { formatter: '{b}: {c}' },
    series: [{
      type: 'gauge',
      min: min,
      max: max,
      startAngle: 210,
      endAngle: -30,
      radius: '80%',
      center: ['50%', '55%'],
      data: [{ value: value, name: label }],
      progress: {
        show: true,
        width: 14,
        itemStyle: {
          color: {
            type: 'linear', x: 0, y: 0, x2: 1, y2: 0,
            colorStops: progressStops
          }
        }
      },
      axisLine: { lineStyle: { width: 14, color: [[1, 'rgba(255,255,255,0.07)']] } },
      axisTick: { show: false },
      splitLine: { length: 10, lineStyle: { color: 'rgba(255,255,255,0.15)', width: 1.5 } },
      axisLabel: { color: '#8B8B97', fontSize: 11, distance: 18 },
      pointer: {
        icon: 'roundRect',
        length: '55%',
        width: 6,
        itemStyle: { color: pointerColor }
      },
      title: { fontSize: 13, color: '#8B8B97', offsetCenter: [0, '70%'] },
      detail: {
        valueAnimation: true,
        formatter: '{value}',
        color: '#ECECF0',
        fontSize: 32,
        fontWeight: 700,
        offsetCenter: [0, '40%']
      }
    }]
  });
}

function buildHeatmap(spec, theme) {
  var xLabels = spec.xLabels || [];
  var yLabels = spec.yLabels || [];
  var cells = spec.cells || [];
  var allValues = cells.map(function (c) { return c[2] || 0; });
  var minVal = allValues.length ? Math.min.apply(null, allValues) : 0;
  var maxVal = allValues.length ? Math.max.apply(null, allValues) : 1;
  var heatRange = normalizeChartTheme(theme) === 'terminal'
    ? ['#03170a', '#1b7a30', '#39e75f'] // near-black -> dim -> bright green
    : ['#1e103f', '#7C5CFF', '#22D3EE']; // violet -> cyan
  return Object.assign({}, ANIMATION_CFG, {
    tooltip: {
      position: 'top',
      formatter: function (params) {
        return (xLabels[params.data[0]] || params.data[0]) + ', ' +
               (yLabels[params.data[1]] || params.data[1]) + ': ' + params.data[2];
      }
    },
    grid: { left: 80, right: 80, top: 24, bottom: 64 },
    xAxis: { type: 'category', data: xLabels, splitArea: { show: true } },
    yAxis: { type: 'category', data: yLabels, splitArea: { show: true } },
    visualMap: {
      min: minVal, max: maxVal,
      calculable: true,
      orient: 'horizontal',
      left: 'center',
      bottom: 0,
      inRange: { color: heatRange },
      textStyle: { color: '#8B8B97' }
    },
    series: [{
      type: 'heatmap',
      data: cells,
      emphasis: { itemStyle: { shadowBlur: 10, shadowColor: 'rgba(124,92,255,0.5)' } }
    }]
  });
}

/**
 * Build an ECharts option from an axboard chart spec.
 * Spec shape: {kind, labels?, series?, ...kind-specific fields}
 * @param {object} spec
 * @returns {object}  ECharts option
 */
function buildEChartsOption(spec, theme) {
  var kind = (spec.kind || 'bar').toLowerCase();
  var labels = spec.labels || [];
  var series = spec.series || [];
  var seriesArr = normalizeSeries(series, labels);

  switch (kind) {
    case 'bar':         return buildBar(labels, seriesArr, false, theme);
    case 'line':        return applyAxisScale(buildLine(labels, seriesArr, theme), spec);
    case 'area':        return applyAxisScale(buildArea(labels, seriesArr, theme), spec);
    case 'pie':         return buildPie(seriesArr);
    case 'donut':       return buildDonut(seriesArr);
    case 'scatter':     return buildScatter(seriesArr, theme);
    case 'candlestick': return buildCandlestick(spec, theme);
    case 'gauge':       return buildGauge(spec, theme);
    case 'heatmap':     return buildHeatmap(spec, theme);
    default:            return buildBar(labels, seriesArr, false, theme);
  }
}

/**
 * Deep-resolve binding strings in a chart spec object (up to depth `maxDepth`).
 * Returns a deep clone with every string value for which isBinding() is true
 * replaced with the resolved data value (or null if unresolvable).
 * Arrays are walked element-by-element.
 * Non-binding strings and non-object values pass through unchanged.
 * Never mutates the input.
 * @param {*} obj
 * @param {object} data
 * @param {number} depth
 * @returns {*}
 */
function deepResolveBindings(obj, data, depth) {
  if (depth > 4) return obj;
  if (typeof obj === 'string') {
    if (isBinding(obj)) {
      var resolved = resolvePath(data, obj);
      return resolved === undefined ? null : resolved;
    }
    return obj;
  }
  if (Array.isArray(obj)) {
    var out = [];
    for (var i = 0; i < obj.length; i++) {
      out.push(deepResolveBindings(obj[i], data, depth + 1));
    }
    return out;
  }
  if (obj !== null && typeof obj === 'object') {
    var copy = {};
    var keys = Object.keys(obj);
    for (var i = 0; i < keys.length; i++) {
      copy[keys[i]] = deepResolveBindings(obj[keys[i]], data, depth + 1);
    }
    return copy;
  }
  return obj;
}

// ── COMPOSE LAYOUT ────────────────────────────────────────────────────────────

/**
 * Return a shallow clone of a component object.
 * @param {object} comp
 * @returns {object}
 */
function cloneComp(comp) {
  var c = {};
  var keys = Object.keys(comp);
  for (var i = 0; i < keys.length; i++) c[keys[i]] = comp[keys[i]];
  return c;
}

/**
 * Deep-clone a spec body (array of component objects, no circular refs).
 * Only goes 1 level deep for the child array — sufficient for layout composition.
 * @param {Array} body
 * @returns {Array}
 */
function cloneBody(body) {
  if (!Array.isArray(body)) return [];
  return body.map(function(comp) {
    if (!comp || typeof comp !== 'object') return comp;
    var c = cloneComp(comp);
    // clone child arrays so we don't mutate the original
    if (Array.isArray(c.items))    c.items    = c.items.slice();
    if (Array.isArray(c.body))     c.body     = c.body.slice();
    if (Array.isArray(c.children)) c.children = c.children.slice();
    return c;
  });
}

/**
 * Collect the children array from a component using the childList aliasing rules.
 * (forward-declared — full impl comes after childList is defined below, so we
 * inline the same pattern here to keep composeLayout self-contained.)
 * @param {object} comp
 * @returns {Array}
 */
function childListOf(comp) {
  if (!comp || typeof comp !== 'object') return [];
  if (Array.isArray(comp.items))    return comp.items;
  if (Array.isArray(comp.body))     return comp.body;
  if (Array.isArray(comp.children)) return comp.children;
  return [];
}

/**
 * Returns true if the component type is a chart type.
 * @param {string} t
 * @returns {boolean}
 */
function isChartType(t) {
  return t === 'chart' || t === 'bar' || t === 'line' || t === 'area' ||
    t === 'pie' || t === 'donut' || t === 'scatter' ||
    t === 'candlestick' || t === 'gauge' || t === 'heatmap';
}

/**
 * Returns true if the component type is a stat-like type.
 * @param {string} t
 * @returns {boolean}
 */
function isStatType(t) { return t === 'stat'; }

/**
 * Returns true if the component type is a gauge.
 * @param {string} t
 * @returns {boolean}
 */
function isGaugeType(t) { return t === 'gauge'; }

/**
 * Flatten: hoist components out of a section/container that holds ONLY ONE
 * non-section child. Unwrap sections containing ONLY another container.
 * Returns a new flat array; does not mutate input.
 * @param {Array} body
 * @returns {Array}
 */
function flattenBody(body) {
  if (!Array.isArray(body)) return [];
  var result = [];
  for (var i = 0; i < body.length; i++) {
    var comp = body[i];
    if (!comp || typeof comp !== 'object') { result.push(comp); continue; }
    var t = comp.t || comp.type || '';
    var children = childListOf(comp);

    // Unwrap a section containing ONLY another container (section/grid/row)
    if (t === 'section' && children.length === 1) {
      var child = children[0];
      var ct = child && (child.t || child.type || '');
      if (ct === 'section' || ct === 'grid' || ct === 'row') {
        result.push(child);
        continue;
      }
    }

    // Hoist out of a pointless single-child container (grid/row wrapping exactly 1 non-section leaf)
    if ((t === 'grid' || t === 'row') && children.length === 1 && !comp.cols) {
      var child2 = children[0];
      var ct2 = child2 && (child2.t || child2.type || '');
      if (ct2 !== 'section' && ct2 !== 'grid' && ct2 !== 'row') {
        result.push(child2);
        continue;
      }
    }

    result.push(comp);
  }
  return result;
}

/**
 * Explode pure layout containers (row/grid, plus UNTITLED sections) whose
 * children are ALL composable leaves (stat/chart/gauge) into the parent list:
 * children move out in order, the emptied container is dropped.
 * Titled sections are NOT exploded (their label is semantic); containers with
 * mixed content pass through untouched.
 *
 * CRITICAL INVARIANT: shape detection AND shape rebuild must BOTH consume this
 * same flat list. The round-1 bug detected stats deep (through containers) but
 * rebuilt shallow (top level only) — the container full of stats passed through
 * as an "other" component while its stats were ALSO re-placed, duplicating them
 * on the owner-replay board.
 * @param {Array} body
 * @returns {Array}
 */
function explodeComposableContainers(body) {
  if (!Array.isArray(body)) return [];
  var flat = [];
  for (var i = 0; i < body.length; i++) {
    var comp = body[i];
    if (!comp || typeof comp !== 'object') { flat.push(comp); continue; }
    var t = comp.t || comp.type || '';
    var isPlainContainer = (t === 'row' || t === 'grid');
    var isUntitledSection = (t === 'section' && !comp.title && !comp.label);
    if (isPlainContainer || isUntitledSection) {
      var children = childListOf(comp);
      if (children.length > 0) {
        var allComposable = true;
        for (var j = 0; j < children.length; j++) {
          var ch = children[j];
          var ct = (ch && typeof ch === 'object') ? (ch.t || ch.type || '') : '';
          if (!(isStatType(ct) || isChartType(ct))) { allComposable = false; break; }
        }
        if (allComposable) {
          for (var k = 0; k < children.length; k++) flat.push(children[k]);
          continue; // container dropped
        }
      }
    }
    flat.push(comp);
  }
  return flat;
}

/**
 * Clamp a stat's span/rows to prevent the "giant stat card" pathology.
 * A stat with span>=8 or rows>=2 is clamped to span:4 rows:1.
 * @param {object} comp
 * @returns {object}  same or clamped clone
 */
function clampStatSize(comp) {
  if (!comp || typeof comp !== 'object') return comp;
  if (!isStatType(comp.t || comp.type || '')) return comp;
  var span = typeof comp.span === 'number' ? comp.span : 0;
  var rows = typeof comp.rows === 'number' ? comp.rows : 1;
  // Clamp pathologically large stat spans (span>=8), or multi-row stats that
  // aren't the weather-hero (span 6 rows 2 is a valid Shape W assignment).
  // Shape W hero: span===6 && rows===2 is the one legitimate tall stat — let it through.
  var isWeatherHero = (span === 6 && rows === 2);
  if (!isWeatherHero && (span >= 8 || rows >= 2)) {
    var c = cloneComp(comp);
    c.span = 4; c.rows = 1;
    return c;
  }
  return comp;
}

/**
 * composeLayout(spec) — pure, exported.
 *
 * Applies layout composition rules to a clone of spec.body (never mutates input).
 * Detects board shape and assigns spans/rows so the renderer produces a focal
 * anchor + supporting cells rather than equal-weight cards.
 *
 * Opt-out: spec.layout === "raw" returns the spec unchanged.
 * Idempotent: composeLayout(composeLayout(x)) deep-equals composeLayout(x).
 *
 * @param {object} spec  BoardSpec (must have body array)
 * @returns {object}  cloned spec with composed body
 */
function composeLayout(spec) {
  if (!spec || typeof spec !== 'object') return spec;
  // Opt-out
  if (spec.layout === 'raw') return spec;

  // Clone the spec shallowly and body deeply so we never mutate input
  var out = {};
  var specKeys = Object.keys(spec);
  for (var ki = 0; ki < specKeys.length; ki++) out[specKeys[ki]] = spec[specKeys[ki]];
  out.body = cloneBody(spec.body || []);

  // Step 1: flatten pointless wrappers (single-child hoist, section-of-container unwrap)
  out.body = flattenBody(out.body);

  // Step 2: clamp giant stats at top level (pathology guard for every shape incl. D)
  out.body = out.body.map(clampStatSize);

  // Step 3: build the candidate flat list — explode composable containers and clamp
  // their exploded children too. Detection and rebuild BOTH use this list; the
  // explosion is only COMMITTED when a shape (A/B/C) actually matches, so stack
  // boards (kitchen-sink grids etc.) keep their authored containers.
  var flat = explodeComposableContainers(out.body).map(clampStatSize);

  // Step 4: census on the flat list ONLY (stats hidden in mixed containers are
  // invisible to detection AND rebuild alike — consistency prevents duplication)
  var charts = [], stats = [], gauges = [];
  for (var ci = 0; ci < flat.length; ci++) {
    var cc = flat[ci];
    if (!cc || typeof cc !== 'object') continue;
    var ct = cc.t || cc.type || '';
    if (isChartType(ct)) { charts.push(cc); if (isGaugeType(ct)) gauges.push(cc); }
    else if (isStatType(ct)) stats.push(cc);
  }

  // How many flat components already carry an explicit span?
  var alreadySpanned = 0;
  for (var ai = 0; ai < flat.length; ai++) {
    if (flat[ai] && typeof flat[ai].span === 'number') alreadySpanned++;
  }
  // If model already set sensible spans for the majority, only fill gaps
  var mostlySpanned = alreadySpanned > 0 && alreadySpanned >= Math.ceil(flat.length / 2);

  // ── SHAPE A: MARKET/HERO-CHART — first chart + 2-6 stats ──────────────────
  if (charts.length >= 1 && stats.length >= 2 && stats.length <= 6 && gauges.length === 0) {
    if (!mostlySpanned) {
      // Single pass over the SAME flat list detection saw — each component is
      // routed to exactly one bucket, so nothing can render twice.
      var hero = null;
      var rail = [];
      var strip = [];
      var others = [];
      for (var i3 = 0; i3 < flat.length; i3++) {
        var c3 = flat[i3];
        if (!c3 || typeof c3 !== 'object') continue;
        var t3 = c3.t || c3.type || '';
        if (isChartType(t3) && hero === null) {
          hero = cloneComp(c3);
          hero.span = 8; hero.rows = 3;
        } else if (isStatType(t3)) {
          var sc = cloneComp(c3);
          if (rail.length < 3) { sc.span = 4; sc.rows = 1; rail.push(sc); }
          else { sc.span = 3; sc.rows = 1; strip.push(sc); }
        } else {
          others.push(cloneComp(c3));
        }
      }
      // Hero FIRST (even if the spec listed stats before the chart) so the
      // span-4 stats auto-place into the right rail beside the rows-3 chart.
      var newBody = [hero];
      for (var ri = 0; ri < rail.length; ri++) newBody.push(rail[ri]);
      // 4th+ stats: full-width strip section below the hero+rail block
      if (strip.length > 0) {
        newBody.push({ t: 'section', title: 'Overview', span: 12, rows: 1, items: strip });
      }
      // Tables/lists/timelines: span 12 each, or 8+4 when there are exactly two
      for (var oi = 0; oi < others.length; oi++) {
        var oc = others[oi];
        if (typeof oc.span !== 'number') {
          oc.span = (others.length === 2) ? (oi === 0 ? 8 : 4) : 12;
        }
        newBody.push(oc);
      }
      out.body = newBody;
      return out;
    }
    // mostlySpanned: model already laid it out — fill gaps on the authored body
    out.body = out.body.map(function(comp) {
      if (!comp || typeof comp !== 'object') return comp;
      var c = cloneComp(comp);
      if (typeof c.span !== 'number') c.span = 12;
      return c;
    });
    return out;
  }

  // ── SHAPE B: GAUGE GRID — 2-4 gauges (gauges also count as charts: charts===gauges) ──
  if (gauges.length >= 2 && gauges.length <= 4 && charts.length === gauges.length &&
      stats.length <= 4 && !mostlySpanned) {
    var gSpan = gauges.length === 2 ? 6 : 4;
    out.body = flat.map(function(comp) {
      if (!comp || typeof comp !== 'object') return comp;
      var c = cloneComp(comp);
      var t = c.t || c.type || '';
      if (isGaugeType(t)) { c.span = gSpan; c.rows = 2; return c; }
      if (isStatType(t))  { c.span = 3; c.rows = 1; return c; }
      if (typeof c.span !== 'number') c.span = 12;
      return c;
    });
    return out;
  }

  // ── SHAPE C: MULTI-CHART — 2-4 charts, no clear hero, no stats ────────────
  if (charts.length >= 2 && charts.length <= 4 && stats.length === 0 && !mostlySpanned) {
    out.body = flat.map(function(comp) {
      if (!comp || typeof comp !== 'object') return comp;
      var c = cloneComp(comp);
      var t = c.t || c.type || '';
      if (isChartType(t)) { c.span = 6; c.rows = 2; return c; }
      if (typeof c.span !== 'number') c.span = 12;
      return c;
    });
    return out;
  }

  // ── SHAPE W: WEATHER — hero/stat with temp/°/weather + chart + optional forecast strip ──
  // Detection: at least one chart AND at least one stat whose unit/label matches weather patterns
  // AND either a large stat group (≥4) or combined stat+chart count makes it weather-like.
  // Conservative: explicit guard against market boards (they exit via Shape A already).
  var weatherStats = [];
  var weatherCharts = [];
  var weatherOthers = [];
  var weatherStatKeywords = /\b(temp|temperature|feels|feelslike|humidity|uv|wind|dew|pressure|heat|chill|precip|rain|snow|cloud)\b/i;
  var weatherUnitKeywords = /^(°|°[cf]|[cf]$|°F|°C|%rh|mph|km\/h|mb|hpa)$/i;
  for (var wi = 0; wi < flat.length; wi++) {
    var wc = flat[wi];
    if (!wc || typeof wc !== 'object') continue;
    var wt = wc.t || wc.type || '';
    if (isChartType(wt)) { weatherCharts.push(wc); continue; }
    if (isStatType(wt)) {
      var wLabel = String(wc.label || '');
      var wUnit = String(wc.unit || '');
      var isWeatherStat = weatherStatKeywords.test(wLabel) || weatherUnitKeywords.test(wUnit) ||
        /°/.test(wUnit) || /°/.test(wLabel);
      weatherStats.push({ comp: wc, isWeather: isWeatherStat });
      continue;
    }
    weatherOthers.push(wc);
  }
  var weatherMatchCount = weatherStats.filter(function(s) { return s.isWeather; }).length;
  var isWeatherShape = weatherCharts.length >= 1 && weatherStats.length >= 2 &&
    weatherMatchCount >= 1 && !mostlySpanned && gauges.length === 0;
  if (isWeatherShape) {
    var newBodyW = [];
    var wHeroStat = null;
    var wSecondary = [];
    var wStrip = [];
    var wChartPlaced = false;
    // First weather stat = hero (span 6 rows 2), next 2-4 secondary (span 3 rows 1), rest = strip
    for (var wsi = 0; wsi < weatherStats.length; wsi++) {
      var wsEntry = weatherStats[wsi];
      var wsc = cloneComp(wsEntry.comp);
      if (wHeroStat === null) {
        wsc.span = 6; wsc.rows = 2; wHeroStat = wsc;
      } else if (wSecondary.length < 3) {
        wsc.span = 3; wsc.rows = 1; wSecondary.push(wsc);
      } else {
        wsc.span = 3; wsc.rows = 1; wStrip.push(wsc);
      }
    }
    // Place hero + secondary together (hero 6 + up to 2 secondary 3 = 12).
    // An ODD secondary count leaves a visible hole beside the 2-row hero — widen the last
    // secondary to fill its row (3 stats: row1 = hero+3+3, row2 = hero+6).
    if (wSecondary.length % 2 === 1) wSecondary[wSecondary.length - 1].span = 6;
    newBodyW.push(wHeroStat);
    for (var wri = 0; wri < wSecondary.length; wri++) newBodyW.push(wSecondary[wri]);
    // Chart (hourly) spans full row below. Temperature-style series sit far from zero — a
    // zero-based axis squashes the curve; default scale on (explicit spec.scale wins).
    for (var wci = 0; wci < weatherCharts.length; wci++) {
      var wcc = cloneComp(weatherCharts[wci]);
      wcc.span = 12; wcc.rows = 2;
      if (wcc.scale === undefined) wcc.scale = true;
      newBodyW.push(wcc); break; // first chart only
    }
    // Strip section for forecast row (4-7 stats)
    if (wStrip.length >= 2) {
      newBodyW.push({ t: 'section', title: 'Forecast', span: 12, rows: 1, items: wStrip });
    } else {
      for (var wxi = 0; wxi < wStrip.length; wxi++) newBodyW.push(wStrip[wxi]);
    }
    for (var woi = 0; woi < weatherOthers.length; woi++) {
      var woc = cloneComp(weatherOthers[woi]);
      if (typeof woc.span !== 'number') woc.span = 12;
      newBodyW.push(woc);
    }
    out.body = newBodyW;
    return out;
  }

  // ── SHAPE TL: AGENDA/TIMELINE-LED — timeline is largest/first content component ──
  // Detection: a timeline component present AND is the dominant/first non-stat component.
  var tlComps = [], tlStats = [], tlOthers = [];
  for (var tli2 = 0; tli2 < flat.length; tli2++) {
    var tlc = flat[tli2];
    if (!tlc || typeof tlc !== 'object') continue;
    var tlt = tlc.t || tlc.type || '';
    if (tlt === 'timeline') { tlComps.push(tlc); continue; }
    if (isStatType(tlt)) { tlStats.push(tlc); continue; }
    tlOthers.push(tlc);
  }
  var isTimelineLed = tlComps.length >= 1 && tlComps.length <= 2 && !mostlySpanned;
  if (isTimelineLed) {
    var newBodyTL = [];
    // First timeline spans 8, auto rows
    var tlMain = cloneComp(tlComps[0]);
    tlMain.span = 8;
    newBodyTL.push(tlMain);
    // Right rail: stats/kv/badge/button siblings span 4
    var tlRailItems = [];
    for (var tlsi = 0; tlsi < tlStats.length; tlsi++) {
      var tls = cloneComp(tlStats[tlsi]); tls.span = 4; tls.rows = 1; tlRailItems.push(tls);
    }
    for (var tloi = 0; tloi < tlOthers.length; tloi++) {
      var tlo = cloneComp(tlOthers[tloi]);
      var tlot = tlo.t || tlo.type || '';
      if (tlot === 'kv' || tlot === 'badge' || tlot === 'button' || tlot === 'progress') {
        tlo.span = 4; tlRailItems.push(tlo);
      } else {
        if (typeof tlo.span !== 'number') tlo.span = 12;
        newBodyTL.push(tlo);
      }
    }
    // Additional timelines: span 12
    for (var tli3 = 1; tli3 < tlComps.length; tli3++) {
      var tlc2 = cloneComp(tlComps[tli3]); tlc2.span = 12; newBodyTL.push(tlc2);
    }
    for (var tlri = 0; tlri < tlRailItems.length; tlri++) newBodyTL.push(tlRailItems[tlri]);
    out.body = newBodyTL;
    return out;
  }

  // ── SHAPE LL: LIST-LED — list is dominant (e.g. news feed) ──────────────────
  var llLists = [], llSiblings = [], llRail = [];
  for (var lli = 0; lli < flat.length; lli++) {
    var llc = flat[lli];
    if (!llc || typeof llc !== 'object') continue;
    var llt = llc.t || llc.type || '';
    if (llt === 'list') { llLists.push(llc); continue; }
    llSiblings.push(llc);
  }
  var isListLed = llLists.length >= 1 && !mostlySpanned;
  if (isListLed) {
    var newBodyLL = [];
    var llHasSiblings = llSiblings.length > 0;
    // First (dominant) list: span 8 if siblings, else span 12
    var llMain = cloneComp(llLists[0]);
    llMain.span = llHasSiblings ? 8 : 12;
    newBodyLL.push(llMain);
    // Siblings: stat/kv/badge → span 4 rail; rest → span 12
    for (var llsi = 0; llsi < llSiblings.length; llsi++) {
      var lls = cloneComp(llSiblings[llsi]);
      var llst = lls.t || lls.type || '';
      if (isStatType(llst) || llst === 'kv' || llst === 'badge' || llst === 'button') {
        lls.span = 4; newBodyLL.push(lls);
      } else {
        if (typeof lls.span !== 'number') lls.span = 12;
        newBodyLL.push(lls);
      }
    }
    // Additional lists: span 12
    for (var lli2 = 1; lli2 < llLists.length; lli2++) {
      var llc2 = cloneComp(llLists[lli2]); llc2.span = 12; newBodyLL.push(llc2);
    }
    out.body = newBodyLL;
    return out;
  }

  // ── SHAPE TB: TABLE-LED — table + optional sibling ──────────────────────────
  var tbTables = [], tbSiblings = [];
  for (var tbi = 0; tbi < flat.length; tbi++) {
    var tbc = flat[tbi];
    if (!tbc || typeof tbc !== 'object') continue;
    var tbt = tbc.t || tbc.type || '';
    if (tbt === 'table') { tbTables.push(tbc); continue; }
    tbSiblings.push(tbc);
  }
  var isTableLed = tbTables.length >= 1 && !mostlySpanned;
  if (isTableLed) {
    var newBodyTB = [];
    var tbHasSibling = tbSiblings.length > 0;
    var tbMain = cloneComp(tbTables[0]);
    tbMain.span = tbHasSibling ? 8 : 12;
    newBodyTB.push(tbMain);
    for (var tbsi = 0; tbsi < tbSiblings.length; tbsi++) {
      var tbs = cloneComp(tbSiblings[tbsi]);
      var tbst = tbs.t || tbs.type || '';
      if (isChartType(tbst) || isStatType(tbst) || tbst === 'kv' || tbst === 'badge') {
        tbs.span = 4;
      } else {
        if (typeof tbs.span !== 'number') tbs.span = 12;
      }
      newBodyTB.push(tbs);
    }
    // Additional tables
    for (var tbi2 = 1; tbi2 < tbTables.length; tbi2++) {
      var tbc2 = cloneComp(tbTables[tbi2]); tbc2.span = 12; newBodyTB.push(tbc2);
    }
    out.body = newBodyTB;
    return out;
  }

  // ── SHAPE D: default — leave model spans; only fill gaps if bento is engaged
  // (some component already carries a span, or explicit layout:"bento").
  // No spans + no bento layout → stack board, leave untouched (explosion NOT committed).
  var hasSomeSpan = out.body.some(function(c) { return c && typeof c.span === 'number'; });
  var isBentoLayout = (spec.layout === 'bento');
  if (hasSomeSpan || isBentoLayout) {
    out.body = out.body.map(function(comp) {
      if (!comp || typeof comp !== 'object') return comp;
      var c = cloneComp(comp);
      if (typeof c.span !== 'number') c.span = 12;
      return c;
    });
  }
  return out;
}

// ── COMPONENT BUILDERS ───────────────────────────────────────────────────────

/**
 * BUG 1 FIX — child-key strictness: returns the children array from whichever
 * of items|body|children is present first, or [] if none are.
 * Shared helper used by every container type (grid, row, card, tabs per-tab).
 * @param {object} comp
 * @returns {Array}
 */
function childList(comp) {
  if (Array.isArray(comp.items)) return comp.items;
  if (Array.isArray(comp.body)) return comp.body;
  if (Array.isArray(comp.children)) return comp.children;
  // Fallback: coerce a non-array truthy value to [] gracefully
  var raw = comp.items !== undefined ? comp.items : (comp.body !== undefined ? comp.body : comp.children);
  return Array.isArray(raw) ? raw : [];
}

var _chartCounter = 0;
var _cardIndex = 0;  // stagger index reset per buildHtml call

// ── BENTO LAYOUT HELPERS ─────────────────────────────────────────────────────

/**
 * Returns true if any component in the array carries a span or rows field.
 * Used to auto-detect bento grid mode.
 * @param {Array} comps
 * @returns {boolean}
 */
function hasBentoSpan(comps) {
  if (!Array.isArray(comps)) return false;
  for (var i = 0; i < comps.length; i++) {
    var c = comps[i];
    if (c && typeof c === 'object' && (c.span !== undefined || c.rows !== undefined)) return true;
  }
  return false;
}

/**
 * Returns the row-unit height in px for the given density.
 * @param {string} density  'compact'|'default'|'spacious'
 * @returns {number}
 */
function densityRowUnit(density) {
  if (density === 'compact') return 96;
  if (density === 'spacious') return 148;
  return 120; // default
}

/**
 * Returns the gap in px for the given density.
 * @param {string} density
 * @returns {number}
 */
function densityGap(density) {
  if (density === 'compact') return 10;
  if (density === 'spacious') return 20;
  return 16; // default
}

/**
 * Wraps a rendered component HTML string in a bento grid-column/row wrapper div.
 * span is clamped 1-12, rows 1-6.
 * @param {string} html   rendered HTML
 * @param {object} comp   component spec (may have span/rows)
 * @param {number} span   resolved span (default 12)
 * @param {number} rows   resolved rows (default 1)
 * @returns {string}
 */
function bentoWrap(html, comp, span, rows) {
  var s = Math.min(12, Math.max(1, (typeof comp.span === 'number' ? comp.span : span) || 12));
  var r = Math.min(6, Math.max(1, (typeof comp.rows === 'number' ? comp.rows : rows) || 1));
  return '<div style="grid-column:span ' + s + ';grid-row:span ' + r + '">' + html + '</div>';
}

/**
 * Build HTML for an array of components as a bento 12-col CSS grid.
 * @param {Array} comps
 * @param {object} data
 * @param {string} density
 * @param {number} rowUnit
 * @returns {string}
 */
function buildBentoComponents(comps, data, density, rowUnit) {
  if (!Array.isArray(comps)) return '';
  var gap = densityGap(density);
  // grid-auto-rows pins the row unit so `rows` spans mean what the contract says — without it,
  // auto rows size to content and a rows:2 chart sits in dead space beside a tall neighbour.
  var out = '<div class="ax-bento" style="display:grid;grid-template-columns:repeat(12,1fr);' +
    'grid-auto-rows:minmax(' + rowUnit + 'px,auto);gap:' + gap + 'px">';
  for (var i = 0; i < comps.length; i++) {
    var comp = comps[i];
    if (!comp || typeof comp !== 'object') continue;
    var span = Math.min(12, Math.max(1, typeof comp.span === 'number' ? comp.span : 12));
    var rows = Math.min(6, Math.max(1, typeof comp.rows === 'number' ? comp.rows : 1));
    var compForBuild = comp;
    var t = comp.t || comp.type || '';
    // Sections default to full-width, BUT an explicit span/rows lets a section sit BESIDE a sibling
    // (e.g. a scrolling headlines column next to a video). A spanned multi-row section gets a fixed
    // pixel height so its content SCROLLS inside the cell instead of inflating the shared grid row.
    if (t === 'section') {
      if (typeof comp.span !== 'number') { span = 12; rows = 1; }
      else if (rows > 1) {
        var secH = (rows * rowUnit) + ((rows - 1) * gap);
        compForBuild = Object.assign({}, comp, { _fixedHeight: secH });
      }
    }
    var isChart = (t === 'chart' || t === 'bar' || t === 'line' || t === 'area' ||
                   t === 'pie' || t === 'donut' || t === 'scatter' ||
                   t === 'candlestick' || t === 'gauge' || t === 'heatmap');
    if (isChart && rows > 1) {
      // Chart fills its cell: rows×unit plus the gaps BETWEEN spanned rows, minus panel padding.
      var chartH = (rows * rowUnit) + ((rows - 1) * gap) - 32;
      if (chartH < 80) chartH = 80;
      compForBuild = Object.assign({}, comp, { height: chartH });
    }
    // Video/embed/map panels fill a multi-row cell the same way (explicit px height overrides the
    // default 16:9 aspect so a rows:3 news video isn't letterboxed in a tall cell).
    if ((t === 'video' || t === 'embed' || t === 'map') && rows > 1) {
      var mediaH = (rows * rowUnit) + ((rows - 1) * gap);
      if (mediaH < 120) mediaH = 120;
      compForBuild = Object.assign({}, comp, { height: mediaH });
    }
    // A multi-row stat is a HERO figure (weather current temp, portfolio value): without the
    // hint it renders at normal stat size and floats tiny in a big empty cell (observed in the
    // weather screenshot review).
    if (t === 'stat' && rows > 1) {
      compForBuild = Object.assign({}, compForBuild === comp ? comp : compForBuild, { _hero: true });
    }
    var html = buildComponent(compForBuild, data);
    out += '<div style="grid-column:span ' + span + ';grid-row:span ' + rows + '">' + html + '</div>';
  }
  out += '</div>';
  return out;
}

// ── MEDIA HELPERS (pure) ──────────────────────────────────────────────────────

/**
 * True if a media src is a safe https URL — no mixed content, no private/loopback host.
 * Client-side mirror of the host SSRF intent for <video>/<audio> srcs loaded straight by the page.
 * @param {*} src
 * @returns {boolean}
 */
function mediaSrcOk(src) {
  if (typeof src !== 'string' || !src) return false;
  if (src.slice(0, 8).toLowerCase() !== 'https://') return false;
  var m = src.match(/^https:\/\/([^\/:?#]+)/i);
  var host = m ? m[1].toLowerCase() : '';
  if (!host) return false;
  if (host === 'localhost' || host === '0.0.0.0' || host === '[::1]' || host === '::1') return false;
  if (/^127\./.test(host) || /^10\./.test(host) || /^192\.168\./.test(host) || /^169\.254\./.test(host)) return false;
  if (/^172\.(1[6-9]|2[0-9]|3[01])\./.test(host)) return false;
  return true;
}

/**
 * Collect a media component's playable sources as a validated https list. Prefers `sources` (an
 * array tried IN ORDER as a fallback chain — if one stream is dead/geo-blocked the next is tried),
 * else a single `src`/`url`. Each entry is binding-resolved and must pass mediaSrcOk. Pure.
 * @param {object} comp
 * @param {object} data
 * @returns {string[]}
 */
function collectMediaSrcs(comp, data) {
  var out = [];
  if (comp && Array.isArray(comp.sources)) {
    for (var i = 0; i < comp.sources.length; i++) {
      var v = resolveValue(comp.sources[i], data);
      if (mediaSrcOk(v)) out.push(v);
    }
  }
  if (out.length === 0) {
    var single = resolveValue(comp.src || comp.url, data);
    if (mediaSrcOk(single)) out.push(single);
  }
  return out;
}

/** Allowlisted embed providers → safe player URL. Provider+id only; never a raw URL. */
var EMBED_PROVIDERS = {
  youtube: function (id) { return 'https://www.youtube-nocookie.com/embed/' + id + '?rel=0&modestbranding=1'; }
};

/**
 * Build a safe embed URL from a provider name + id, or '' if the provider is unknown or the id
 * fails the strict pattern (closes the open-redirect / arbitrary-iframe hole — no `url` field).
 * @param {string} provider
 * @param {string} id
 * @returns {string}
 */
function embedUrl(provider, id) {
  var p = String(provider || '').toLowerCase();
  if (!EMBED_PROVIDERS[p]) return '';
  if (!/^[A-Za-z0-9_-]{6,20}$/.test(String(id || ''))) return '';
  return EMBED_PROVIDERS[p](String(id));
}

/** Tiny stable string hash (djb2) → base36, used for media-panel keys. */
function hashStr(s) {
  var h = 5381;
  s = String(s);
  for (var i = 0; i < s.length; i++) h = ((h << 5) + h + s.charCodeAt(i)) | 0;
  return (h >>> 0).toString(36);
}

/** Fallback "media unavailable" panel HTML (pure; used when a src is missing/unsafe). */
function mediaUnavailableHtml(poster, msg) {
  return '<div class="ax-media-panel"><div class="ax-media-fallback">' +
    (mediaSrcOk(poster) ? '<img src="' + esc(poster) + '" alt="">' : '') +
    '<div class="ax-media-fallback-cap">' + esc(msg || 'Unavailable') + '</div></div></div>';
}

/**
 * Gate for the in-page window 'message' listener: accept only messages with no source (the host
 * chrome.webview bridge) or from our own window / parent host iframe — NEVER from a child iframe
 * (a sandboxed embed could otherwise postMessage a {type:'spec'} and respec the board).
 * @param {object} ev      the MessageEvent
 * @param {*} selfWin      window
 * @param {*} parentWin    window.parent
 * @returns {boolean}
 */
function shouldAcceptWindowMessage(ev, selfWin, parentWin) {
  if (!ev) return false;
  var s = ev.source;
  if (!s) return true;
  return s === selfWin || s === parentWin;
}

// Per-column key aliases so a table cell resolves a value even when a raw tool/MCP row used a
// synonym for the declared column key (the same shape-tolerance the list component already has).
var TABLE_KEY_ALIASES = {
  summary: ['summary', 'title', 'subject', 'name', 'label'],
  title:   ['title', 'summary', 'subject', 'name', 'label'],
  start:   ['start', 'startTime', 'dateTime', 'date', 'time', 'when'],
  end:     ['end', 'endTime', 'until'],
  time:    ['time', 'start', 'startTime', 'dateTime', 'date', 'when']
};

/**
 * Unwrap a container object ({events|items|results|rows|data:[...]}) to its array so a table/list
 * binding survives a raw response that nested the rows one level deeper than the spec expected.
 * Arrays pass through untouched; anything else is returned as-is.
 */
function unwrapRowArray(v) {
  if (Array.isArray(v)) return v;
  if (v && typeof v === 'object') {
    var keys = ['events', 'items', 'results', 'rows', 'data'];
    for (var i = 0; i < keys.length; i++) {
      if (Array.isArray(v[keys[i]])) return v[keys[i]];
    }
  }
  return v;
}

/**
 * Resolve a table cell from a row by column key, trying a small set of synonyms and flattening a
 * calendar-style {dateTime|date} object to its string. Returns undefined only when nothing matched.
 */
function tableCellValue(row, key) {
  if (typeof row !== 'object' || row === null) return undefined;
  var aliases = TABLE_KEY_ALIASES[key] || [key];
  var v;
  for (var i = 0; i < aliases.length; i++) {
    var candidate = row[aliases[i]];
    if (candidate !== undefined && candidate !== null && candidate !== '') { v = candidate; break; }
  }
  if (v === undefined) v = row[key];
  if (v && typeof v === 'object' && !Array.isArray(v)) {
    if (typeof v.dateTime === 'string') return v.dateTime;
    if (typeof v.date === 'string') return v.date;
  }
  return v;
}

/**
 * Build a small dismissible inline error chip for a failed source ({type:"error"} frame). The message
 * can come from an external tool's error string, so it is ALWAYS escaped through esc(). Pure — the DOM
 * insertion and dismiss wiring live in the runtime layer.
 */
function buildErrorChipHtml(message) {
  var m = (message === undefined || message === null || message === '')
    ? 'Something went wrong loading this.' : String(message);
  return '<div class="ax-error-chip" role="alert">' +
    '<span class="ax-error-chip-msg">' + esc(m) + '</span>' +
    '<button type="button" class="ax-error-chip-x" data-ax-error-dismiss aria-label="Dismiss">&#215;</button>' +
    '</div>';
}

/**
 * Build a single component's HTML string.
 * Chart components now emit a sized <div> (ECharts needs a div, not a canvas).
 * @param {object} comp  — component spec
 * @param {object} data  — current data bindings
 * @returns {string}
 */
/**
 * Profile card (card kind:"profile"): a circular avatar (https-only via mediaSrcOk, with a
 * monogram fallback from the name's initial), name, subtitle, and a right rail of up to 4
 * {label,value} stat readouts (one may carry ring:true for a 0-100 donut). Pure markup that
 * reuses the stat-ring styles. Every field is esc()'d.
 * @param {object} comp
 * @param {object} data
 * @returns {string}
 */
function buildProfileCard(comp, data) {
  var name = resolveText(comp.name || comp.title || '', data);
  var nameStr = (name === undefined || name === null) ? '' : String(name);
  var sub = resolveText(comp.subtitle || comp.sub || '', data);
  var avatar = resolveValue(comp.thumb || comp.avatar, data);
  var avatarHtml;
  if (mediaSrcOk(avatar)) {
    avatarHtml = '<img class="ax-avatar" src="' + esc(avatar) + '" alt="' + esc(nameStr) + '">';
  } else {
    var initial = nameStr.replace(/^\s+/, '').charAt(0) || '?';
    avatarHtml = '<div class="ax-avatar ax-avatar-mono">' + esc(initial) + '</div>';
  }
  var out = '<div class="ax-profile"><div class="ax-profile-main">' + avatarHtml +
    '<div class="ax-profile-id">' +
    '<div class="ax-profile-name">' + esc(nameStr) + '</div>' +
    (sub ? '<div class="ax-profile-sub">' + esc(String(sub)) + '</div>' : '') +
    '</div></div>';

  var stats = resolveValue(comp.stats, data);
  if (Array.isArray(stats) && stats.length) {
    out += '<div class="ax-profile-rail">';
    var shown = 0;
    for (var i = 0; i < stats.length && shown < 4; i++) {
      var s = stats[i];
      if (!s || typeof s !== 'object') continue;
      shown++;
      var sLabel = resolveText(s.label || '', data);
      var sVal = resolveValue(s.value, data);
      var valHtml;
      var rn = (s.ring === true)
        ? (typeof sVal === 'number' ? sVal : parseFloat(String(sVal)))
        : NaN;
      if (s.ring === true && isFinite(rn) && rn >= 0 && rn <= 100) {
        var rp = Math.max(0, Math.min(100, Math.round(rn)));
        valHtml = '<div class="ax-stat-ring" style="--pct:' + rp + '"><div class="ax-ring-hole">' +
          '<span class="ax-ring-pct">' + rp + '%</span></div></div>';
      } else {
        var disp = (sVal !== undefined && sVal !== null && sVal !== '') ? fmtNumber(sVal) : '—';
        valHtml = '<div class="ax-profile-stat-val">' + esc(disp) + '</div>';
      }
      out += '<div class="ax-profile-stat">' + valHtml +
        (sLabel ? '<div class="ax-profile-stat-label">' + esc(String(sLabel)) + '</div>' : '') + '</div>';
    }
    out += '</div>';
  }
  return out + '</div>';
}

/**
 * Footer ticker (board-level spec.footer {ticker:true, label?}): a slim pinned status strip —
 * mono "UPDATED h:mm" from the shell's live-refresh timestamp, plus optional scrolling ticker
 * items (footer.items, inline or "$.path"). Reuses the ticker renderer. Empty for widget mode
 * or when footer.ticker is not set. Pure/exported so it is Node-testable.
 * @param {object} spec
 * @param {object} data
 * @param {string} hhmm  the shell's "updated" HH:MM stamp
 * @returns {string}
 */
function buildFooter(spec, data, hhmm) {
  if (!spec || typeof spec !== 'object') return '';
  var f = spec.footer;
  if (!f || typeof f !== 'object' || !f.ticker) return '';
  if (spec.mode === 'widget') return '';
  var d = data || {};
  var label = f.label ? esc(String(resolveText(f.label, d))) : '';
  var updated = '<span class="ax-footer-updated">UPDATED ' + esc(String(hhmm || '')) + '</span>';
  var tick = '';
  var items = resolveValue(f.items, d);
  if (Array.isArray(items) && items.length) {
    tick = buildComponent({ t: 'ticker', items: items }, d);
  }
  return '<footer class="ax-footer">' +
    (label ? '<span class="ax-footer-label">' + label + '</span>' : '') +
    updated + tick + '</footer>';
}

function buildComponent(comp, data) {
  if (!comp || typeof comp !== 'object') return '';
  var t = comp.t || comp.type || '';

  switch (t) {

    // ── grid ──────────────────────────────────────────────────────────────────
    case 'grid': {
      var style = '';
      if (comp.cols) {
        var cols = resolveValue(comp.cols, data);
        if (typeof cols === 'number') {
          style = ' style="grid-template-columns:repeat(' + cols + ',1fr)"';
        } else if (typeof cols === 'string') {
          style = ' style="grid-template-columns:' + esc(cols) + '"';
        }
      }
      // BUG 1 FIX: read children from whichever of items|body|children is present
      var inner = buildComponents(childList(comp), data);
      return '<div class="ax-grid"' + style + '>' + inner + '</div>';
    }

    // ── card ──────────────────────────────────────────────────────────────────
    case 'card': {
      // kind:"profile" — avatar + identity + a rail of stat readouts (own layout).
      if (comp.kind === 'profile') return buildProfileCard(comp, data);
      var href = resolveValue(comp.href, data);
      var thumb = resolveValue(comp.thumb, data);
      var badge = resolveValue(comp.badge, data);
      var headline = resolveValue(comp.headline || comp.title, data);
      var snippet = resolveValue(comp.snippet || comp.body, data);
      var meta = resolveValue(comp.meta, data);
      var lead = comp.lead ? ' ax-lead' : '';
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
      // Headline is plain text — the whole CARD carries the click (open/ask) below, so there's no nested
      // anchor. A raw <a href> here was a dead click in the board WebView, and nested inside the old card
      // <a> wrapper it was also invalid HTML.
      if (headline) cardInner += '<div class="ax-headline">' + esc(headline) + '</div>';
      if (snippet) cardInner += '<p class="ax-snippet">' + esc(snippet) + '</p>';
      // BUG 1 FIX: read card children via shared helper (items|body|children)
      var cardChildren = childList(comp);
      if (cardChildren.length) {
        cardInner += buildComponents(cardChildren, data);
      }
      if (meta) cardInner += '<div class="ax-meta">' + esc(meta) + '</div>';
      if (lead && thumb) cardInner += '</div>';

      // Card-level interaction: an 'ask' chip (host click-to-ask) takes precedence; else an href OPENS the
      // article through the host's §12 'open' route (clickable action row, not a dead <a href>); else static.
      if (comp.ask) {
        return '<div class="ax-card' + lead + '" data-ask="' + esc(comp.ask) + '"' + staggerStyle + '>' + cardInner + '</div>';
      }
      if (href) {
        var cardOpen = JSON.stringify({ route: 'open', url: String(href) });
        return '<div class="ax-card ax-card-action' + lead + '" data-ax-action="' + esc(cardOpen) + '"' + staggerStyle + '>' + cardInner + '</div>';
      }
      return '<div class="ax-card' + lead + '"' + staggerStyle + '>' + cardInner + '</div>';
    }

    // ── stat ──────────────────────────────────────────────────────────────────
    case 'stat': {
      var value = resolveValue(comp.value, data);
      var label = resolveValue(comp.label, data);
      var delta = resolveValue(comp.delta, data);
      var unit  = resolveValue(comp.unit, data);
      var sparkNums = resolveValue(comp.spark, data);
      var dataSource = isBinding(comp.value) ? comp.value : null;
      var staggerIdx = _cardIndex++;

      // Stat ring (option ring:true): a pure-CSS conic donut for a 0-100 percentage — accent
      // arc on a hairline track, % centred. A non-numeric or out-of-range value degrades to
      // the plain stat below (no ECharts). The clamp guards the CSS --pct against bad input.
      if (comp.ring === true) {
        var ringNum = typeof value === 'number' ? value : parseFloat(String(value));
        if (isFinite(ringNum) && ringNum >= 0 && ringNum <= 100) {
          var ringPct = Math.max(0, Math.min(100, Math.round(ringNum)));
          var rOut = '<div class="ax-stat-cell ax-stat-ring-cell" style="--i:' + staggerIdx + '">';
          if (label) rOut += '<div class="ax-stat-label">' + esc(label) + '</div>';
          rOut += '<div class="ax-stat-ring" style="--pct:' + ringPct + '">' +
            '<div class="ax-ring-hole"><span class="ax-ring-pct">' + ringPct + '%</span></div></div>';
          return rOut + '</div>';
        }
      }

      // design-v3 stat cell: height ≤96px, label top, figure below-left, delta chip right
      // NO shadow, NO gradient, NO hover-lift (stats are NOT buttons)
      // _hero (set by the bento layer for rows>=2 cells): the figure scales up and centers
      // so a hero stat fills its multi-row cell instead of floating tiny in dead space.
      var out = '<div class="ax-stat-cell' + (comp._hero ? ' ax-stat-hero' : '') +
        '" style="--i:' + staggerIdx + '">';
      if (label) out += '<div class="ax-stat-label">' + esc(label) + '</div>';

      var displayVal = value !== undefined && value !== null && value !== '' ? fmtNumber(value) : null;
      var dataAttr = dataSource ? ' data-ax-bind="' + esc(dataSource) + '"' : '';

      // Auto-tone for finance figures: an explicit +/- sign on the value, or a
      // finance-flavored label (change/delta/Δ/p&l/gain/loss) with a numeric value,
      // colors the FIGURE itself --up/--down. Plain stats (price, volume) stay
      // --text-primary. Word boundaries prevent false positives ("Exchange Rate").
      var toneClass = '';
      var valHead = displayVal !== null ? String(displayVal).charAt(0) : '';
      if (valHead === '-') toneClass = ' ax-tone-down';
      else if (valHead === '+') toneClass = ' ax-tone-up';
      else if (label && /\bchange\b|\bdelta\b|Δ|p&l|\bgain\b|\bloss\b/i.test(String(label))) {
        var toneNum = parseFloat(String(value).replace(/[,$\s]/g, ''));
        if (!isNaN(toneNum)) toneClass = toneNum < 0 ? ' ax-tone-down' : ' ax-tone-up';
      }

      out += '<div class="ax-stat-row">';
      if (displayVal !== null && displayVal !== '') {
        out += '<div class="ax-stat' + toneClass + '"' + dataAttr + '>' + esc(displayVal) + '</div>';
      } else {
        out += '<div class="ax-stat ax-empty"' + dataAttr + '>—</div>';
      }

      // Unit renders INLINE as a 13px suffix of the figure ("7,368.32 USD"),
      // kept OUTSIDE the [data-ax-bind] element so live value tweens (which
      // replace textContent) can never wipe it.
      if (unit !== undefined && unit !== null && unit !== '') {
        out += '<span class="ax-stat-unit">' + esc(String(unit)) + '</span>';
      }

      // Right-aligned tone chip — ONLY for deltas (explicit +/- semantics)
      if (delta !== undefined && delta !== null) {
        var dStr = String(delta).trim();
        var dNum = parseFloat(dStr);
        var isUp = (!isNaN(dNum) && dNum >= 0) || /^[+▲↑]/.test(dStr);
        var isDown = (!isNaN(dNum) && dNum < 0) || /^[-▼↓]/.test(dStr);
        var chipClass = isUp ? 'ax-delta-up' : (isDown ? 'ax-delta-down' : '');
        var prefix = (!isNaN(dNum) && dNum >= 0 && !/^[+\-]/.test(dStr)) ? '+' : '';
        out += '<span class="ax-stat-chip ' + chipClass + '">' + prefix + esc(dStr) + '</span>';
      }
      out += '</div>';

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
      // Shape tolerance: unwrap a container object ({events|items|results|...}) to its row array so a
      // raw response that nested the rows one level deeper than $.source.rows still populates the table.
      var rawRows = resolveValue(comp.rows, data);
      var rows = unwrapRowArray(rawRows);
      if (!Array.isArray(rows)) rows = [];

      // Binding-miss skeleton (same treatment as the list): rows bound from a $.path that has NOT
      // RESOLVED yet (undefined/null — the source is still fetching, or shape-mismatched) → loading
      // skeleton. A binding that resolved to an EMPTY array is a LOADED result (e.g. a zero-event
      // calendar day) and falls through to a headed empty table — length alone cannot tell loaded-empty
      // from still-fetching, and gating on it left the briefing events panel shimmering forever.
      if (isBinding(comp.rows) && (rawRows === undefined || rawRows === null)) {
        var tskel = '<table class="ax-table ax-table-skel"><tbody>';
        for (var tsr = 0; tsr < 4; tsr++) {
          tskel += '<tr><td><div class="ax-loading" style="height:11px;width:' +
            (70 - tsr * 8) + '%;border-radius:5px"></div></td></tr>';
        }
        return tskel + '</tbody></table>';
      }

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
          // Fallback-key resolution + calendar {dateTime|date} flatten.
          var cellVal = tableCellValue(row, key);
          if (cellVal === undefined || cellVal === null) cellVal = '';
          var explicitNumeric = typeof col2 === 'object' && col2.numeric;
          var autoNumeric = !explicitNumeric && isNumericCell(cellVal);
          if (explicitNumeric || autoNumeric) {
            // Numeric cells format through fmtNumber (1420000 → 1.42M);
            // the ORIGINAL value rides in title= for hover inspection.
            out += '<td class="ax-num" title="' + esc(String(cellVal)) + '">' +
              esc(fmtNumber(cellVal)) + '</td>';
          } else {
            out += '<td>' + esc(cellVal) + '</td>';
          }
        }
        out += '</tr>';
      }
      out += '</tbody></table>';
      return out;
    }

    // ── chart — ECharts (div container; hydrate() initializes the instance) ────
    // Also handles chart-kind aliases as component types (bar, line, area, pie,
    // donut, scatter, candlestick, gauge, heatmap).
    case 'chart':
    case 'bar':
    case 'line':
    case 'area':
    case 'pie':
    case 'donut':
    case 'scatter':
    case 'candlestick':
    case 'gauge':
    case 'heatmap': {
      _chartCounter++;
      var chartId = 'ax-chart-' + _chartCounter;

      // For chart-kind aliases, comp IS the chart spec (with kind = the type).
      // For {t:'chart'}, the spec lives in comp.config or comp itself.
      var espec;
      if (t === 'chart') {
        espec = comp.config || comp;
        // Allow both {kind, labels, series} (ECharts spec) and legacy {config:{type,...}} shapes.
        if (espec !== comp && espec.type && !espec.kind) {
          espec = Object.assign({}, espec, { kind: espec.type });
        }
      } else {
        // comp itself is the chart spec; inject kind from the component type
        espec = Object.assign({}, comp, { kind: t });
      }

      // ── FIX 2: deep-resolve binding strings in chart config ────────────────
      // Clone espec so we never mutate the original spec.
      espec = deepResolveBindings(espec, data, 0);

      // ── comp.bind / comp.data fallback: bare source-bind key ──────────────
      // If series is still absent or unresolvable, try comp.bind as a bare key.
      var resolvedKind = (espec.kind || t || 'bar').toLowerCase();
      var seriesIsEmpty = (espec.series === undefined || espec.series === null ||
        (typeof espec.series === 'string'));
      if (seriesIsEmpty && typeof comp.bind === 'string' && data[comp.bind] !== undefined) {
        espec = Object.assign({}, espec, { series: data[comp.bind] });
      }

      // ── FIX 3: smart series adapter ────────────────────────────────────────
      espec = adaptChartData(espec, resolvedKind, '');

      // ── TASK 2: skeleton state for empty/unhydrated data ───────────────────
      // Show a skeleton only when the spec had a binding-based data source
      // (series/cells/value was a $.path or comp.bind) that resolved to nothing.
      // Static/inline specs always emit data-ax-chart (they may render empty
      // charts intentionally; hydration fills them on demand).
      //
      // "hadBindingIntent": the raw spec (before deepResolveBindings) used a
      // binding string for its primary data field, OR comp.bind was set.
      var specBeforeAdapt = t === 'chart'
        ? (comp.config || comp)
        : comp;
      var rawSeries = specBeforeAdapt.series !== undefined
        ? specBeforeAdapt.series
        : specBeforeAdapt.data;
      var hadBindingIntent = (typeof rawSeries === 'string' && rawSeries.slice(0, 2) === '$.') ||
        (typeof comp.bind === 'string') ||
        (resolvedKind === 'gauge' && typeof specBeforeAdapt.value === 'string' && specBeforeAdapt.value.slice(0, 2) === '$.') ||
        (resolvedKind === 'heatmap' && typeof specBeforeAdapt.cells === 'string' && specBeforeAdapt.cells.slice(0, 2) === '$.');

      // Now check whether the adapted espec has usable data
      var hasData = true; // default: assume data present for non-binding specs
      if (hadBindingIntent) {
        // Only gate behind skeleton when binding resolved to nothing
        if (resolvedKind === 'gauge') {
          hasData = (espec.value !== undefined && espec.value !== null);
        } else if (resolvedKind === 'heatmap') {
          hasData = Array.isArray(espec.cells) && espec.cells.length > 0;
        } else {
          // line/area/bar/scatter/candlestick/pie/donut
          var checkSeries2 = espec.series;
          hasData = false;
          if (Array.isArray(checkSeries2) && checkSeries2.length > 0) {
            for (var si2 = 0; si2 < checkSeries2.length; si2++) {
              var cs = checkSeries2[si2];
              if (cs !== null && cs !== undefined && cs !== '') {
                if (Array.isArray(cs) && cs.length > 0) { hasData = true; break; }
                if (cs && typeof cs === 'object' && Array.isArray(cs.data) && cs.data.length > 0) { hasData = true; break; }
                if (typeof cs === 'number') { hasData = true; break; }
                // candlestick/pie: object points in series
                if (cs && typeof cs === 'object') { hasData = true; break; }
              }
            }
          }
          if (!hasData && Array.isArray(espec.labels) && espec.labels.length > 0 &&
              Array.isArray(espec.series) && espec.series.length > 0) {
            hasData = true;
          }
        }
      }

      var height = (espec.height || 320);

      if (!hasData) {
        return '<div class="ax-chart-panel ax-chart-skel" style="height:' + (height + 32) + 'px;' +
          'display:flex;align-items:center;justify-content:center;flex-direction:column;gap:14px">' +
          '<div class="ax-loading" style="width:60%;height:8px;border-radius:4px"></div>' +
          '<div class="ax-loading" style="width:40%;height:8px;border-radius:4px"></div>' +
          '<div style="display:flex;align-items:center;gap:7px;margin-top:6px">' +
            '<span class="ax-live-dot-pulse" style="width:7px;height:7px;border-radius:50%;' +
              'background:var(--violet-500,#7C5CFF);display:inline-block;flex-shrink:0"></span>' +
            '<span style="font-size:12px;color:var(--text-secondary,#9090A8);font-weight:500;letter-spacing:.02em">' +
              'connecting live data…</span>' +
          '</div>' +
          '</div>';
      }

      // Chart panel: design-v3 — title row inside panel (11px caps label left + latest-value right)
      // then chart div fills the rest; ONE subtle shadow, hairline border, radius 14px
      var chartLabel = espec.label || espec.title || '';
      var titleRowHtml = '';
      if (chartLabel) {
        titleRowHtml = '<div class="ax-chart-title-row">' +
          '<span class="ax-chart-label">' + esc(chartLabel) + '</span>' +
          '</div>';
      }
      // Top-grid offset: 28px when title row, else 8px
      var topGridOffset = chartLabel ? 28 : 8;
      var specJson;
      try { specJson = JSON.stringify(espec); } catch (e) { specJson = '{}'; }
      return '<div class="ax-chart-panel">' +
        titleRowHtml +
        '<div id="' + esc(chartId) + '" data-ax-chart="' + esc(specJson) +
        '" data-ax-grid-top="' + topGridOffset +
        '" style="width:100%;height:' + height + 'px"></div></div>';
    }

    // ── ticker — scrolling live marquee (prices / headlines) ───────────────────
    // items:[{label,value,delta}] (values/deltas may be $.bindings). Rendered TWICE for a seamless
    // -50% loop; live values carry data-ax-bind so the refresh tween updates them in place.
    case 'ticker': {
      var titems = resolveValue(comp.items, data);
      if (!Array.isArray(titems)) titems = [];
      if (titems.length === 0) return '';
      var tspeed = (typeof comp.speed === 'number' && comp.speed > 0) ? comp.speed : Math.max(20, titems.length * 7);
      var tickInner = '';
      for (var tki = 0; tki < titems.length; tki++) {
        var tit = titems[tki];
        if (!tit || typeof tit !== 'object') continue;
        var tLbl = resolveText(tit.label, data);
        var tValBind = isBinding(tit.value) ? tit.value : null;
        var tVal = resolveValue(tit.value, data);
        var tValDisp = (tVal !== undefined && tVal !== null && tVal !== '') ? fmtNumber(tVal) : '—';
        var tDelta = resolveValue(tit.delta, data);
        var tDeltaHtml = '';
        if (tDelta !== undefined && tDelta !== null && tDelta !== '') {
          var tdStr = String(tDelta).trim();
          var tdNum = parseFloat(tdStr.replace(/[,%$\s]/g, ''));
          var tIsUp = (!isNaN(tdNum) && tdNum >= 0) || /^[+▲↑]/.test(tdStr);
          var tIsDown = (!isNaN(tdNum) && tdNum < 0) || /^[-▼↓]/.test(tdStr);
          var tTone = tIsUp ? 'ax-delta-up' : (tIsDown ? 'ax-delta-down' : '');
          var tPrefix = (!isNaN(tdNum) && tdNum >= 0 && !/^[+\-]/.test(tdStr)) ? '+' : '';
          tDeltaHtml = '<span class="ax-ticker-delta ' + tTone + '">' + tPrefix + esc(tdStr) + '</span>';
        }
        tickInner += '<span class="ax-ticker-item">' +
          (tLbl ? '<span class="ax-ticker-label">' + esc(tLbl) + '</span>' : '') +
          '<span class="ax-ticker-val"' + (tValBind ? ' data-ax-bind="' + esc(tValBind) + '"' : '') + '>' +
          esc(tValDisp) + '</span>' + tDeltaHtml + '</span>';
      }
      if (!tickInner) return '';
      return '<div class="ax-ticker"><div class="ax-ticker-track" style="animation-duration:' + tspeed + 's">' +
        tickInner + tickInner + '</div></div>';
    }

    // ── clock — live ticking time/date (no source; $0) ─────────────────────────
    case 'clock': {
      var cfmt = (comp.format === 'date' || comp.format === 'datetime') ? comp.format : 'time';
      var cLabel = resolveText(comp.label, data);
      var cSec = comp.seconds === true ? '1' : '0';
      return '<div class="ax-clock-wrap">' +
        (cLabel ? '<div class="ax-clock-label">' + esc(cLabel) + '</div>' : '') +
        '<div class="ax-clock" data-ax-clock="' + cfmt + '" data-ax-seconds="' + cSec + '">' +
        '<span class="ax-clock-time"></span></div></div>';
    }

    // ── map — keyless OpenStreetMap embed (where is X / directions) ────────────
    case 'map': {
      var mlat = resolveValue(comp.lat, data);
      var mlon = resolveValue(comp.lon, data);
      if (typeof mlat !== 'number' || typeof mlon !== 'number') return mediaUnavailableHtml('', 'No location');
      var mzoom = (typeof comp.zoom === 'number') ? comp.zoom : 11;
      var md = 0.08 * Math.pow(2, 12 - mzoom);
      var bbox = (mlon - md).toFixed(4) + ',' + (mlat - md).toFixed(4) + ',' +
                 (mlon + md).toFixed(4) + ',' + (mlat + md).toFixed(4);
      var murl = 'https://www.openstreetmap.org/export/embed.html?bbox=' + bbox +
                 '&layer=mapnik&marker=' + mlat.toFixed(4) + ',' + mlon.toFixed(4);
      var mH = (typeof comp.height === 'number' && comp.height > 0) ? ' style="height:' + comp.height + 'px"' : '';
      return '<div class="ax-media-panel"' + mH + '>' +
        '<iframe class="ax-embed" src="' + esc(murl) + '" loading="lazy" ' +
        'sandbox="allow-scripts allow-same-origin allow-popups" referrerpolicy="strict-origin-when-cross-origin"></iframe></div>';
    }

    // ── compare — head-to-head A vs B (decisions / shopping) ───────────────────
    case 'compare':
    case 'vs': {
      var ca = (comp.a && typeof comp.a === 'object') ? comp.a : {};
      var cb = (comp.b && typeof comp.b === 'object') ? comp.b : {};
      var caThumb = resolveValue(ca.thumb, data);
      var cbThumb = resolveValue(cb.thumb, data);
      var crows = resolveValue(comp.rows, data);
      if (!Array.isArray(crows)) crows = [];
      var co = '<div class="ax-compare"><div class="ax-compare-head">' +
        '<div class="ax-compare-name">' + (mediaSrcOk(caThumb) ? '<img src="' + esc(caThumb) + '" alt="">' : '') +
        esc(resolveText(ca.name || ca.label, data) || 'A') + '</div>' +
        '<div class="ax-compare-vs">VS</div>' +
        '<div class="ax-compare-name">' + (mediaSrcOk(cbThumb) ? '<img src="' + esc(cbThumb) + '" alt="">' : '') +
        esc(resolveText(cb.name || cb.label, data) || 'B') + '</div></div>';
      for (var cci = 0; cci < crows.length; cci++) {
        var ccr = crows[cci];
        if (!ccr || typeof ccr !== 'object') continue;
        var cwa = ccr.better === 'a' ? ' ax-compare-win' : '';
        var cwb = ccr.better === 'b' ? ' ax-compare-win' : '';
        co += '<div class="ax-compare-row">' +
          '<div class="ax-compare-val' + cwa + '">' + esc(resolveText(ccr.a, data)) +
          (cwa ? ' <span class="ax-compare-check">✓</span>' : '') + '</div>' +
          '<div class="ax-compare-mid">' + esc(resolveText(ccr.label, data)) + '</div>' +
          '<div class="ax-compare-val' + cwb + '">' + esc(resolveText(ccr.b, data)) +
          (cwb ? ' <span class="ax-compare-check">✓</span>' : '') + '</div></div>';
      }
      return co + '</div>';
    }

    // ── hero — full-width gradient banner metric ───────────────────────────────
    case 'hero': {
      var title = resolveValue(comp.title, data) || '';
      var value = resolveValue(comp.value, data) || '';
      var sub = resolveValue(comp.sub, data) || '';
      var tone = comp.tone || 'default';

      // Violet-aurora bases: deep violet-black family, no navy sludge
      // Token values aligned with design-v3: --bg-base #0B0B10, --bg-surface #111118
      var toneMap = {
        'positive': 'linear-gradient(135deg, #0D1F18 0%, #14201A 50%, #1A1130 100%)',
        'negative': 'linear-gradient(135deg, #1F0D15 0%, #1E0F1A 50%, #1A1130 100%)',
        'warning':  'linear-gradient(135deg, #1F160A 0%, #1E180E 50%, #1A1130 100%)',
        'neutral':  'linear-gradient(135deg, #14101F 0%, #1A1130 100%)',
        'default':  'linear-gradient(135deg, #14101F 0%, #1A1130 50%, #1C1240 100%)'
      };
      // Radial glow color per tone — design-v3 semantic tokens
      var toneGlowMap = {
        'positive': 'rgba(52,211,153,0.18)',   // --up rgba
        'negative': 'rgba(248,113,113,0.18)',   // --down rgba (design-v3 #F87171)
        'warning':  'rgba(251,191,36,0.18)',    // --warn rgba (design-v3 #FBBF24)
        'neutral':  'rgba(232,232,240,0.10)',   // --text-primary muted
        'default':  'rgba(124,92,255,0.20)'    // --violet-glow
      };
      // Top edge-light color per tone — design-v3 --border-violet / semantic
      var toneEdgeMap = {
        'positive': 'rgba(52,211,153,0.30)',
        'negative': 'rgba(248,113,113,0.30)',
        'warning':  'rgba(251,191,36,0.30)',
        'neutral':  'rgba(232,232,240,0.15)',
        'default':  'rgba(124,92,255,0.35)'
      };
      // Value display color — design-v3 semantic tokens
      var toneColorMap = {
        'positive': '#34D399',   // --up
        'negative': '#F87171',   // --down (design-v3)
        'warning':  '#FBBF24',   // --warn (design-v3)
        'neutral':  '#E8E8F0',   // --text-primary (design-v3)
        'default':  '#7C5CFF'    // --violet-500
      };

      var gradient = comp.gradient || toneMap[tone] || toneMap['default'];
      var glowColor = toneGlowMap[tone] || toneGlowMap['default'];
      var edgeColor = toneEdgeMap[tone] || toneEdgeMap['default'];
      var valueColor = toneColorMap[tone] || toneColorMap['default'];

      // Hero value: 48px (not 80) — was cartoonish at 56-80px in a window
      // Padding: 24px 28px per design-v3 verdict
      return '<div style="background:' + esc(gradient) + ';border-radius:20px;padding:24px 28px;' +
        'margin-bottom:24px;border:1px solid rgba(255,255,255,0.06);' +
        'border-top:1px solid ' + edgeColor + ';' +
        'position:relative;overflow:hidden">' +
        '<div style="position:absolute;top:-80px;right:-80px;width:320px;height:320px;' +
          'background:radial-gradient(circle, ' + glowColor + ' 0%, transparent 68%);' +
          'pointer-events:none;"></div>' +
        '<div style="position:relative;z-index:1;">' +
          '<div style="font-size:11px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;' +
            'color:rgba(255,255,255,0.45);margin-bottom:8px;">' + esc(title) + '</div>' +
          '<div style="font-size:48px;font-weight:600;letter-spacing:-.02em;line-height:1;' +
            'font-family:var(--font-display,\'Segoe UI Variable Display\',\'Segoe UI\',system-ui,sans-serif);' +
            'color:' + valueColor + ';font-variant-numeric:tabular-nums;margin-bottom:6px;">' +
            esc(String(value)) + '</div>' +
          (sub ? '<div style="font-size:13px;color:rgba(255,255,255,0.55);margin-top:4px;">' +
            esc(String(sub)) + '</div>' : '') +
        '</div></div>';
    }

    // ── text (markdown) ───────────────────────────────────────────────────────
    // Design-v3: max-width 68ch; body 14px/1.65 --text-secondary; h2 16px/700 --text-primary margin-top 20px;
    // h3 13px caps --text-muted; inline code --font-mono 12px --bg-elevated padding 1px 5px radius 4;
    // links --violet-300 underline-on-hover; ul markers --text-muted.
    case 'text': {
      var content = resolveValue(comp.content || comp.text, data);
      if (typeof content !== 'string') content = content !== undefined ? String(content) : '';
      var rawContent = content;
      rawContent = rawContent.replace(/\{(\$\.[^}]+)\}/g, function(_, path) {
        var v = resolvePath(data, path);
        return v === undefined ? '' : String(v);
      });
      return '<div class="ax-article ax-article-v3">' + mdLite(rawContent) + '</div>';
    }

    // ── list ──────────────────────────────────────────────────────────────────
    // Design-v3: row-separated flat list (no boxed cards).
    // Optional thumb 40px radius-8; title 14px/600; sub 12px muted; meta 11px right;
    // row padding 10px 4px; hover --bg-elevated 120ms; whole row clickable when href/action.
    case 'list': {
      var rawItems = resolveValue(comp.items, data);
      var items = rawItems;
      if (!Array.isArray(items)) items = [];

      // Never paint a blank column. If items came from a binding ($.source.field) that has NOT RESOLVED
      // yet (undefined/null — the source is still fetching) → show a loading skeleton (the refresh tween
      // swaps in the real rows). A binding that resolved to an EMPTY array is a LOADED result (an empty
      // feed is a real answer) and shows the calm empty state, same as an explicitly-empty inline list —
      // otherwise a legitimately-empty feed shimmers forever.
      if (items.length === 0) {
        if (isBinding(comp.items) && (rawItems === undefined || rawItems === null)) {
          var skel = '<div class="ax-list ax-list-skel">';
          for (var sk = 0; sk < 4; sk++) {
            skel += '<div class="ax-list-row"><div class="ax-list-body">' +
              '<div class="ax-loading" style="width:' + (72 - sk * 9) + '%;height:11px;margin:4px 0;border-radius:5px"></div>' +
              '<div class="ax-loading" style="width:' + (46 - sk * 5) + '%;height:9px;margin:4px 0;border-radius:5px"></div>' +
              '</div></div>';
          }
          return skel + '</div>';
        }
        return '<div class="ax-list"><div class="ax-empty-state">Nothing to show yet.</div></div>';
      }

      // Overflow (option max:N): render the first N rows then a "+{rem} MORE" chip. Only when
      // items.length > N — a list at or under the cap renders in full with no chip.
      var listMax = (typeof comp.max === 'number' && comp.max > 0) ? comp.max : 0;
      var overflowN = (listMax > 0 && items.length > listMax) ? (items.length - listMax) : 0;
      var renderItems = overflowN > 0 ? items.slice(0, listMax) : items;

      var out = '<div class="ax-list">';
      for (var li = 0; li < renderItems.length; li++) {
        var item = renderItems[li];
        if (typeof item === 'string') item = { title: item };
        var thumb = resolveText(item.thumb || '', data);
        var href = resolveText(item.href || item.url || '', data);
        var action = item.action;
        var title = resolveText(item.title || item.label || '', data);
        var sub = resolveText(item.sub || item.subtitle || item.description || '', data);
        var meta = resolveText(item.meta || item.time || item.source || '', data);

        var rowInner = '';
        if (thumb) {
          rowInner += '<img class="ax-list-thumb" src="' + esc(thumb) + '" alt="' + esc(String(title)) + '">';
        }
        rowInner += '<div class="ax-list-body">';
        rowInner += '<div class="ax-list-title">' + esc(String(title)) + '</div>';
        if (sub) rowInner += '<div class="ax-list-sub">' + esc(String(sub)) + '</div>';
        rowInner += '</div>';
        if (meta) rowInner += '<div class="ax-list-meta">' + esc(String(meta)) + '</div>';

        if (href) {
          // Clickable headline → open the article through the host's §12 'open' route (in-canvas, with Back
          // to the board). A raw <a href> only tries to navigate the board's OWN WebView, which the host
          // blocks — a dead click (the "headlines aren't clickable" bug). Route it like any other action.
          var openAction = JSON.stringify({ route: 'open', url: String(href) });
          out += '<div class="ax-list-row ax-list-row-action" data-ax-action="' + esc(openAction) + '">' + rowInner + '</div>';
        } else if (action) {
          var actionJson;
          try { actionJson = JSON.stringify(action); } catch (e) { actionJson = '{}'; }
          out += '<div class="ax-list-row ax-list-row-action" data-ax-action="' + esc(actionJson) + '">' + rowInner + '</div>';
        } else {
          out += '<div class="ax-list-row">' + rowInner + '</div>';
        }
      }
      if (overflowN > 0) {
        var moreLabel = '+' + overflowN + ' MORE [ TAP TO OPEN ]';
        if (comp.overflowAction) {
          var ofJson;
          try { ofJson = JSON.stringify(comp.overflowAction); } catch (e) { ofJson = '{}'; }
          out += '<div class="ax-list-more ax-list-row-action" data-ax-action="' + esc(ofJson) + '">' +
            esc(moreLabel) + '</div>';
        } else {
          out += '<div class="ax-list-more">' + esc(moreLabel) + '</div>';
        }
      }
      out += '</div>';
      return out;
    }

    // ── checklist — square check rows with optimistic toggle ──────────────────
    // items = inline array OR "$.path" binding of [{id,label,checked,sub?}]. Same
    // LOADED-EMPTY vs UNRESOLVED skeleton discipline as list/table. A declared
    // comp.toggleTool wires each row to the action pipeline ({route:'tool',tool,args:{id}});
    // without it, rows are display-only. Every field is esc()'d.
    case 'checklist': {
      var rawCitems = resolveValue(comp.items, data);
      var citems = rawCitems;
      if (!Array.isArray(citems)) citems = [];

      if (citems.length === 0) {
        // Skeleton ONLY when a binding has not resolved yet (undefined/null); a binding that
        // resolved to an empty array is a LOADED result → calm empty state (never shimmer forever).
        if (isBinding(comp.items) && (rawCitems === undefined || rawCitems === null)) {
          var cskel = '<div class="ax-checklist ax-list-skel">';
          for (var csk = 0; csk < 4; csk++) {
            cskel += '<div class="ax-check-row"><span class="ax-check-box"></span>' +
              '<div class="ax-check-body"><div class="ax-loading" style="width:' + (68 - csk * 9) +
              '%;height:11px;margin:3px 0;border-radius:5px"></div></div></div>';
          }
          return cskel + '</div>';
        }
        return '<div class="ax-checklist"><div class="ax-empty-state">Nothing to check off yet.</div></div>';
      }

      var toggleTool = (typeof comp.toggleTool === 'string' && comp.toggleTool) ? comp.toggleTool : null;
      var cout = '<div class="ax-checklist">';
      for (var cli = 0; cli < citems.length; cli++) {
        var citem = citems[cli];
        if (typeof citem === 'string') citem = { label: citem };
        if (!citem || typeof citem !== 'object') continue;
        var cid = (citem.id !== undefined && citem.id !== null) ? String(citem.id) : '';
        var clabel = resolveText(citem.label || citem.title || '', data);
        var csub = resolveText(citem.sub || citem.subtitle || '', data);
        var cchecked = citem.checked === true || citem.checked === 'true' || citem.done === true;
        var rowCls = 'ax-check-row' + (cchecked ? ' ax-checked' : '');
        if (toggleTool) {
          var cAction = JSON.stringify({ route: 'tool', tool: toggleTool, args: { id: cid } });
          cout += '<div class="' + rowCls + ' ax-check-action" data-ax-action="' + esc(cAction) +
            '" data-ax-check-id="' + esc(cid) + '">';
        } else {
          cout += '<div class="' + rowCls + '" data-ax-check-id="' + esc(cid) + '">';
        }
        cout += '<span class="ax-check-box"></span><div class="ax-check-body">' +
          '<div class="ax-check-label">' + esc(String(clabel)) + '</div>' +
          (csub ? '<div class="ax-check-sub">' + esc(String(csub)) + '</div>' : '') +
          '</div></div>';
      }
      return cout + '</div>';
    }

    // ── kv ────────────────────────────────────────────────────────────────────
    case 'kv': {
      var pairs = resolveValue(comp.pairs || comp.items, data);
      if (!Array.isArray(pairs)) {
        if (pairs && typeof pairs === 'object') {
          var keys = Object.keys(pairs);
          var arr = [];
          for (var ki = 0; ki < keys.length; ki++) arr.push({ k: keys[ki], v: pairs[keys[ki]] });
          pairs = arr;
        } else {
          pairs = [];
        }
      }
      // ax-kv rides alongside the legacy ax-fields class so styling/tests can target the
      // component by its spec name (checks previously probed a class that never existed).
      var out = '<div class="ax-panel ax-kv"><dl class="ax-fields">';
      for (var pi = 0; pi < pairs.length; pi++) {
        var pair = pairs[pi];
        var k = pair.k || pair.key || pair.label || '';
        var v = pair.v || pair.value || pair.val || '';
        var kResolved = resolveText(k, data);
        var vResolved = resolveText(v, data);
        // Empty value fallback: show em-dash in dim color
        var vDisplay = (vResolved !== undefined && vResolved !== null && vResolved !== '')
          ? '<dd>' + esc(vResolved) + '</dd>'
          : '<dd class="ax-empty">—</dd>';
        out += '<dt>' + esc(kResolved) + '</dt>' + vDisplay;
      }
      out += '</dl></div>';
      return out;
    }

    // ── badge ─────────────────────────────────────────────────────────────────
    case 'badge': {
      var label = resolveValue(comp.label || comp.text, data);
      var tone = comp.tone || '';
      var toneClass = '';
      if (tone === 'ok' || tone === 'green' || tone === 'success') toneClass = ' ax-ok';
      else if (tone === 'warn' || tone === 'yellow' || tone === 'warning') toneClass = ' ax-warn';
      else if (tone === 'err' || tone === 'red' || tone === 'error' || tone === 'danger') toneClass = ' ax-err';
      else if (tone === 'info' || tone === 'blue') toneClass = ' ax-info';
      return '<span class="ax-badge' + toneClass + '">' + esc(label || '') + '</span>';
    }

    // ── progress ──────────────────────────────────────────────────────────────
    // Design-v3: 6px track --bg-elevated radius 3; fill gradient violet→cyan (or tone solid);
    // label 10px caps muted above left; value 11px mono right on same label line. Total ≤44px.
    case 'progress': {
      var value = resolveValue(comp.value, data);
      var label = resolveValue(comp.label, data);
      var pct = Math.min(100, Math.max(0, parseFloat(value) || 0));
      var tone = comp.tone || '';
      // Fill color: tone variants use solid semantic color; default = violet→cyan gradient
      var fillStyle;
      if (tone === 'up' || tone === 'success') {
        fillStyle = 'background:var(--up,#34D399)';
      } else if (tone === 'down' || tone === 'error') {
        fillStyle = 'background:var(--down,#F87171)';
      } else if (tone === 'warn') {
        fillStyle = 'background:var(--warn,#FBBF24)';
      } else {
        fillStyle = 'background:linear-gradient(90deg,var(--violet-500,#7C5CFF),#22D3EE)';
      }
      var out = '<div class="ax-progress-wrap">';
      // Label row: label left, value right — same 10px caps line
      out += '<div class="ax-progress-label-row">';
      if (label) out += '<span class="ax-progress-label">' + esc(label) + '</span>';
      out += '<span class="ax-progress-value">' + esc(pct) + '%</span>';
      out += '</div>';
      // Track + fill
      out += '<div class="ax-rating"><div class="ax-rating-bar" style="--v:' + pct + '">';
      out += '<div class="ax-progress-fill" style="width:' + pct + '%;' + fillStyle + '"></div>';
      out += '</div></div>';
      // Hidden: still emit .ax-rating class for test compatibility (keeps ax-rating present)
      out += '</div>';
      return out;
    }

    // ── timeline ──────────────────────────────────────────────────────────────
    // Design-v3: left rail 2px --border-mid; dots 8px tone-able (item.tone);
    // date column fixed 64px 11px mono muted; title 13px/600; body 12px secondary;
    // 10px vertical rhythm; no boxes.
    case 'timeline': {
      var items = resolveValue(comp.items, data);
      if (!Array.isArray(items)) items = [];
      var out = '<div class="ax-timeline">';
      for (var ti = 0; ti < items.length; ti++) {
        var item = items[ti];
        var date = resolveText(item.date || item.time || '', data);
        var title = resolveText(item.title || item.label || '', data);
        var body = resolveText(item.body || item.text || '', data);
        var tone = item.tone || '';
        // Dot color from tone: up=emerald, down=red, warn=amber, default=violet-500
        var dotColor = tone === 'up' ? 'var(--up,#34D399)'
                     : tone === 'down' ? 'var(--down,#F87171)'
                     : tone === 'warn' ? 'var(--warn,#FBBF24)'
                     : 'var(--violet-500,#7C5CFF)';
        out += '<div class="ax-tl-item">';
        out += '<div class="ax-tl-dot" style="background:' + dotColor + '"></div>';
        if (date) out += '<div class="ax-tl-date">' + esc(date) + '</div>';
        out += '<div class="ax-tl-content">';
        if (title) out += '<div class="ax-tl-title">' + esc(title) + '</div>';
        if (body) out += '<div class="ax-tl-body">' + esc(body) + '</div>';
        out += '</div>';
        out += '</div>';
      }
      out += '</div>';
      return out;
    }

    // ── tabs ──────────────────────────────────────────────────────────────────
    // Design-v3: underline style (not buttons). Tab 12px/600 caps muted; active =
    // --text-primary + 2px --violet-500 underline; hover --text-secondary; pane 150ms fade.
    case 'tabs': {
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
        // BUG 1 FIX: read tab children from whichever of items|body|children is present
        panes += '<div class="ax-tabpane' + isActive + '" id="' + esc(tabId) + '">' +
          buildComponents(childList(tab), data) +
          '</div>';
      }
      tabBar += '</div>';
      return tabBar + panes;
    }

    // ── video — <video> + live HLS (.m3u8) ─────────────────────────────────────
    // Controlled element (no raw user HTML). hydrate() attaches hls.js + muted autoplay; the panel
    // is preserved across refresh re-renders by its data-ax-media-key so the stream never reloads.
    // https-only src (mediaSrcOk) — mixed content / private hosts fall back to a poster.
    case 'video': {
      var vposter = resolveValue(comp.poster, data);
      var vlist = collectMediaSrcs(comp, data);
      if (vlist.length === 0) return mediaUnavailableHtml(vposter, 'No video source');
      var vAuto = comp.autoplay === false ? 0 : 1;
      var vCtl = comp.controls === false ? '' : ' controls';
      var vH = (typeof comp.height === 'number' && comp.height > 0) ? ' style="height:' + comp.height + 'px"' : '';
      // hydrate() reads data-ax-srcs and tries each in order (hls.js for .m3u8, native for files),
      // advancing to the next on a fatal error — a dead/geo-blocked stream falls through to a backup.
      return '<div class="ax-media-panel"' + vH + ' data-ax-media-key="v' + hashStr(vlist.join('|')) + '">' +
        '<video class="ax-video" data-ax-video="1" data-ax-srcs="' + esc(JSON.stringify(vlist)) + '"' +
        ' data-ax-autoplay="' + vAuto + '"' +
        (mediaSrcOk(vposter) ? ' poster="' + esc(vposter) + '"' : '') +
        vCtl + ' playsinline preload="metadata"' +
        (vAuto ? ' autoplay muted' : '') +
        '></video></div>';
    }

    // ── embed — allowlisted sandboxed iframe (YouTube nocookie) ────────────────
    case 'embed': {
      var eId = String(resolveValue(comp.id || comp.videoId, data) || '');
      var eurl = embedUrl(comp.provider || 'youtube', eId);
      if (!eurl) return '';
      var eH = (typeof comp.height === 'number' && comp.height > 0) ? ' style="height:' + comp.height + 'px"' : '';
      return '<div class="ax-media-panel"' + eH + ' data-ax-media-key="e' + esc(eId) + '">' +
        '<iframe class="ax-embed" src="' + esc(eurl) + '" loading="lazy"' +
        ' sandbox="allow-scripts allow-same-origin allow-presentation allow-popups"' +
        ' allow="autoplay; encrypted-media; picture-in-picture; fullscreen"' +
        ' referrerpolicy="strict-origin-when-cross-origin" allowfullscreen></iframe></div>';
    }

    // ── audio — <audio> + HLS radio/podcast (no autoplay) ──────────────────────
    case 'audio': {
      var alist = collectMediaSrcs(comp, data);
      if (alist.length === 0) return mediaUnavailableHtml('', 'No audio source');
      var aTitle = resolveValue(comp.title || comp.label, data);
      return '<div class="ax-media-panel ax-audio-panel" data-ax-media-key="a' + hashStr(alist.join('|')) + '">' +
        (aTitle ? '<div class="ax-np-title">' + esc(aTitle) + '</div>' : '') +
        '<audio class="ax-audio" data-ax-audio="1" data-ax-srcs="' + esc(JSON.stringify(alist)) + '"' +
        ' data-ax-autoplay="0" controls preload="none"></audio></div>';
    }

    // ── image ─────────────────────────────────────────────────────────────────
    // Design-v3: radius 10, 1px --border-subtle.
    case 'image': {
      var src = resolveValue(comp.src || comp.url, data);
      var alt = resolveValue(comp.alt || comp.caption, data);
      if (!src) return '';
      return '<div class="ax-gallery ax-gallery-single" style="column-count:1"><figure>' +
        '<img src="' + esc(src) + '" alt="' + esc(alt || '') + '" class="ax-img-v3">' +
        (alt ? '<figcaption>' + esc(alt) + '</figcaption>' : '') +
        '</figure></div>';
    }

    // ── gallery ───────────────────────────────────────────────────────────────
    // Design-v3: CSS grid 4 cols (2 below 560px), 8px gap, radius 8 cells, hover scale(1.02) 120ms.
    case 'gallery': {
      var images = resolveValue(comp.images || comp.items, data);
      if (!Array.isArray(images)) images = [];
      var out = '<div class="ax-gallery ax-gallery-grid">';
      for (var gi = 0; gi < images.length; gi++) {
        var img = images[gi];
        if (typeof img === 'string') img = { src: img };
        var src = img.src || img.url || '';
        var alt = img.alt || img.caption || '';
        if (!src) continue;
        out += '<figure><img src="' + esc(src) + '" alt="' + esc(alt) + '" class="ax-gallery-cell-img">';
        if (alt) out += '<figcaption>' + esc(alt) + '</figcaption>';
        out += '</figure>';
      }
      out += '</div>';
      return out;
    }

    // ── input ─────────────────────────────────────────────────────────────────
    // Design-v3: 13px --font-text; bg --bg-elevated; 1px --border-subtle; radius 8; padding 8px 12px;
    // focus = 1px --violet-300 border + 0 0 0 3px rgba(124,92,255,.15) ring; placeholder --text-muted.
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
        // Design-v3 text input: bg-elevated, radius 8, padding 8px 12px, focus ring via CSS class
        out += '<input type="' + esc(inputType) + '" id="' + esc(id) + '" class="ax-input ax-input-v3" ' +
          'placeholder="' + esc(placeholder || '') + '" ' +
          'value="' + esc(defaultVal !== undefined ? defaultVal : '') + '" ' +
          'data-ax-form="' + esc(formId) + '">';
      }
      out += '</div>';
      return out;
    }

    // ── button ────────────────────────────────────────────────────────────────
    // Design-v3: primary = --violet-500 bg, white text 13px/600, radius 8, padding 8px 14px,
    // hover --violet-400 120ms. variant:"ghost" = hairline border, --text-secondary, hover --bg-elevated.
    case 'button': {
      var label = resolveValue(comp.label || comp.text, data);
      var action = comp.action || {};
      // Support variant:"ghost" (new) OR legacy comp.ghost bool (kept)
      var isGhost = comp.ghost || comp.variant === 'ghost';
      var ghost = isGhost ? ' ax-btn-ghost' : '';
      var loading = comp.loading ? ' ax-loading' : '';
      var actionJson;
      try { actionJson = JSON.stringify(action); } catch (e) { actionJson = '{}'; }
      return '<button class="ax-btn' + ghost + loading + '" data-ax-action="' + esc(actionJson) + '">' +
        esc(label || 'Submit') + '</button>';
    }

    // ── row ───────────────────────────────────────────────────────────────────
    case 'row': {
      var gap = comp.gap || '12px';
      var align = comp.align || 'center';
      // BUG 1 FIX: read row children from whichever of items|body|children is present
      return '<div style="display:flex;gap:' + esc(gap) + ';align-items:' + esc(align) + ';flex-wrap:wrap">' +
        buildComponents(childList(comp), data) +
        '</div>';
    }

    // ── html (legacy lane) ────────────────────────────────────────────────────
    case 'html': {
      return sanitizeHtmlFragment(comp.content || comp.html || '');
    }

    // ── section — floating label + internal 12-col bento grid ─────────────────
    case 'section': {
      var sectionTitle = resolveValue(comp.title || comp.label, data) || '';
      var sectionChildren = childList(comp);
      // Always render section children as a bento grid (sections are bento by definition)
      var density = (comp.density || 'default');
      var rowUnit = densityRowUnit(density);
      // Spanless children get COMPACT defaults instead of full width: a "Key Stats" section of
      // spanless stats otherwise renders as a stack of giant span-12 cards (observed live —
      // the exact AI-slop shape this pass exists to kill). Explicit spans always win.
      // In a WIDE section, spanless stats/charts get compact strip defaults (span 3 / span 6). In a
      // NARROW side-column section (a _fixedHeight section sitting beside a sibling, e.g. the key-stats
      // rail next to a chart), STACK them full-width (span 12) so a hero figure isn't crushed into a
      // character-wrapping sliver. Explicit spans always win.
      var sectionNarrow = typeof comp._fixedHeight === 'number' && comp._fixedHeight > 0;
      sectionChildren = sectionChildren.map(function (sc) {
        if (!sc || typeof sc !== 'object' || typeof sc.span === 'number') return sc;
        var st0 = sc.t || sc.type || '';
        if (isStatType(st0)) return Object.assign({}, sc, { span: sectionNarrow ? 12 : 3 });
        if (isChartType(st0)) return Object.assign({}, sc, { span: sectionNarrow ? 12 : 6, rows: typeof sc.rows === 'number' ? sc.rows : 2 });
        return sc;
      });
      // Detect "uniform strip": all children are stats with span <= 3 → borderless hairline-separated strip
      var isStrip = sectionChildren.length >= 2 && sectionChildren.every(function(sc) {
        if (!sc || typeof sc !== 'object') return false;
        var st = sc.t || sc.type || '';
        var sspan = typeof sc.span === 'number' ? sc.span : 12;
        return isStatType(st) && sspan <= 3;
      });
      var sectionClass = 'ax-section' + (isStrip ? ' ax-section-strip' : '');
      // A bento-spanned section gets a fixed height and scrolls its content (e.g. a tall headlines
      // column beside a video); a plain full-width section keeps its natural intrinsic height.
      var secFixedH = (typeof comp._fixedHeight === 'number' && comp._fixedHeight > 0) ? comp._fixedHeight : 0;
      var secStyle = secFixedH > 0 ? ' style="height:' + secFixedH + 'px"' : ' style="width:100%"';
      if (secFixedH > 0) sectionClass += ' ax-section-fit';
      var innerHtml = buildBentoComponents(sectionChildren, data, density, rowUnit);
      // Framed-panel motif (ops): an inset header strip carrying the uppercase title chip and an
      // optional right-aligned status token, then the bento grid in a padded body. Under the HUD
      // theme the frame is neutralised back to a floating label (see CanvasTemplate CSS). The
      // status uses resolveValue so an UNRESOLVED binding shows nothing (not its literal path).
      var statusTok = comp.status !== undefined ? resolveValue(comp.status, data) : undefined;
      var hasStatus = statusTok !== undefined && statusTok !== null && statusTok !== '';
      var headHtml = '';
      if (sectionTitle || hasStatus) {
        headHtml = '<div class="ax-panel-head">' +
          (sectionTitle ? '<div class="ax-section-label ax-panel-head-title">' + esc(sectionTitle) + '</div>' : '<span></span>') +
          (hasStatus ? '<div class="ax-panel-status">' + esc(statusTok) + '</div>' : '') +
          '</div>';
      }
      return '<div class="' + sectionClass + ' ax-panel-frame"' + secStyle + '>' +
        headHtml +
        '<div class="ax-panel-body">' + innerHtml + '</div>' +
        '</div>';
    }

    default:
      if (t) {
        // FIX 4: warn about unknown component types (console may be absent in Node tests)
        if (typeof console !== 'undefined') {
          console.warn('[axboard] unknown component type: ' + t);
        }
      }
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
 * Supports bento layout when layout:"bento" is declared or any component
 * carries span/rows fields.
 * @param {object} spec  — BoardSpec v2 (may have layout, density fields)
 * @param {object} data  — resolved data bindings
 * @returns {string}
 */
function buildHtml(spec, data) {
  if (!spec || typeof spec !== 'object') return '';
  var d = data || spec.data || {};
  _cardIndex = 0;
  var density = spec.density || 'default';
  var rowUnit = densityRowUnit(density);
  var layout = spec.layout || '';

  // Apply auto-composition (clones spec — never mutates input; opt-out via layout:"raw")
  var composed = composeLayout(spec);
  var body = composed.body || [];

  // Determine if bento mode applies: explicit "bento" layout OR any component has span/rows
  var useBento = (layout === 'bento') || (layout !== 'stack' && layout !== 'raw' && hasBentoSpan(body));

  // Widget mode: bento off unless explicit layout:"bento"
  var isWidget = spec.mode === 'widget';
  if (isWidget && layout !== 'bento') useBento = false;

  if (useBento) {
    return buildBentoComponents(body, d, density, rowUnit);
  }
  return buildComponents(body, d);
}

// ── RFC 6902 PATCH ────────────────────────────────────────────────────────────

/**
 * Apply RFC 6902 JSON Patch operations to a spec (pure, no mutation of input).
 * @param {object} spec
 * @param {Array}  ops
 * @returns {{ok: boolean, spec?: object, errors?: string[]}}
 */
function applyPatchToSpec(spec, ops) {
  if (!Array.isArray(ops)) return { ok: false, errors: ['ops must be an array'] };
  var cloned;
  try { cloned = JSON.parse(JSON.stringify(spec)); }
  catch (e) { return { ok: false, errors: ['spec is not JSON-serialisable: ' + e.message] }; }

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
    if (parts.length === 1 && parts[0] === '') return { doc: op.value };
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

  // ── Supplemental runtime CSS ────────────────────────────────────────────
  (function injectRuntimeStyle() {
    var style = document.createElement('style');
    style.textContent =
      '[data-ax-bind]{transition:color .15s ease;}' +
      '.ax-board-region{transition:opacity .2s ease;}' +
      '.ax-error-chip{display:flex;align-items:center;gap:10px;margin:8px 0;padding:8px 12px;' +
        'border-radius:10px;background:rgba(224,72,72,0.12);border:1px solid rgba(224,72,72,0.34);' +
        'color:#ffb3b3;font-size:13px;line-height:1.4;}' +
      '.ax-error-chip-msg{flex:1 1 auto;min-width:0;overflow-wrap:anywhere;}' +
      '.ax-error-chip-x{flex:0 0 auto;margin-left:auto;background:none;border:none;color:inherit;' +
        'cursor:pointer;font-size:17px;line-height:1;padding:0 2px;opacity:.75;}' +
      '.ax-error-chip-x:hover{opacity:1;}';
    document.head.appendChild(style);
  })();

  // ── Active board theme (DOM layer) ───────────────────────────────────────
  // Resolves the theme actually painted on <body> right now — used to pick the ECharts theme
  // name AND the option-builder palette so charts match the CSS look. Falls back to "terminal"
  // (the product default) when no theme class is present, UNLIKE normalizeChartTheme's pure-
  // layer default of "ops" (which exists only to keep theme-less unit-test calls unchanged).
  function resolveChartTheme() {
    if (typeof document === 'undefined' || !document.body) return 'terminal';
    if (document.body.classList.contains('ax-theme-ops')) return 'ops';
    if (document.body.classList.contains('ax-theme-hud')) return 'hud';
    return 'terminal';
  }

  // ── ECharts theme registration (once) ───────────────────────────────────
  var _themeRegistered = false;
  function ensureTheme() {
    if (_themeRegistered || typeof echarts === 'undefined') return;
    _themeRegistered = true;
    echarts.registerTheme('axon', {
      color: PALETTE,
      backgroundColor: 'transparent',
      textStyle: { color: '#ECECF0', fontFamily: "'Segoe UI', system-ui, -apple-system, sans-serif" },
      title: {
        textStyle: { color: '#ECECF0', fontWeight: 700 },
        subtextStyle: { color: '#8B8B97' }
      },
      legend: {
        textStyle: { color: '#8B8B97' },
        inactiveColor: '#3A3A4A',
        itemStyle: { borderWidth: 0 },
        icon: 'roundRect'
      },
      tooltip: {
        backgroundColor: '#16161E',
        borderColor: 'rgba(255,255,255,0.08)',
        borderWidth: 1,
        borderRadius: 10,
        textStyle: { color: '#ECECF0', fontSize: 13 },
        extraCssText: 'box-shadow: 0 8px 32px rgba(0,0,0,0.5); backdrop-filter: blur(8px);'
      },
      categoryAxis: {
        axisLine: { lineStyle: { color: 'rgba(255,255,255,0.08)' } },
        axisTick: { lineStyle: { color: 'rgba(255,255,255,0.08)' } },
        axisLabel: { color: '#9090A8', fontSize: 10 },
        splitLine: { lineStyle: { color: 'rgba(255,255,255,.04)', type: 'solid' } }
      },
      valueAxis: {
        axisLine: { show: false },
        axisTick: { show: false },
        axisLabel: { color: '#9090A8', fontSize: 10 },
        splitLine: { lineStyle: { color: 'rgba(255,255,255,.04)', type: 'solid' } }
      },
      line: { lineStyle: { width: 2.5 }, smooth: false },
      bar: { itemStyle: { barBorderRadius: [4, 4, 0, 0] } },
      pie: { itemStyle: { borderColor: '#16161E', borderWidth: 2 } },
      candlestick: {
        itemStyle: {
          color: '#34D399', color0: '#FB7185',
          borderColor: '#34D399', borderColor0: '#FB7185', borderWidth: 1.5
        }
      },
      gauge: {
        title: { color: '#8B8B97' },
        detail: { color: '#ECECF0' }
      }
    });
    // Terminal (phosphor-green CRT) — same shape as 'axon' but retinted to the green ramp so
    // the chrome (axis labels, tooltip, legend) matches the CSS theme, not just series colors.
    echarts.registerTheme('axon-terminal', {
      color: PALETTE_TERMINAL,
      backgroundColor: 'transparent',
      textStyle: { color: '#39e75f', fontFamily: "'Cascadia Mono','Cascadia Code',Consolas,monospace" },
      title: {
        textStyle: { color: '#9dffb4', fontWeight: 700 },
        subtextStyle: { color: '#1f9e3c' }
      },
      legend: {
        textStyle: { color: '#1f9e3c' },
        inactiveColor: '#0f5a22',
        itemStyle: { borderWidth: 0 },
        icon: 'roundRect'
      },
      tooltip: {
        backgroundColor: '#03150a',
        borderColor: 'rgba(57,231,95,0.35)',
        borderWidth: 1,
        borderRadius: 2,
        textStyle: { color: '#39e75f', fontSize: 13 },
        extraCssText: 'box-shadow: 0 8px 32px rgba(0,0,0,0.5);'
      },
      categoryAxis: {
        axisLine: { lineStyle: { color: 'rgba(57,231,95,0.24)' } },
        axisTick: { lineStyle: { color: 'rgba(57,231,95,0.24)' } },
        axisLabel: { color: '#1f9e3c', fontSize: 10 },
        splitLine: { lineStyle: { color: 'rgba(57,231,95,.08)', type: 'solid' } }
      },
      valueAxis: {
        axisLine: { show: false },
        axisTick: { show: false },
        axisLabel: { color: '#1f9e3c', fontSize: 10 },
        splitLine: { lineStyle: { color: 'rgba(57,231,95,.08)', type: 'solid' } }
      },
      line: { lineStyle: { width: 2.5 }, smooth: false },
      bar: { itemStyle: { barBorderRadius: [4, 4, 0, 0] } },
      pie: { itemStyle: { borderColor: '#03150a', borderWidth: 2 } },
      candlestick: {
        itemStyle: {
          color: '#39e75f', color0: 'transparent',
          borderColor: '#39e75f', borderColor0: '#1b7a30', borderWidth: 1.5
        }
      },
      gauge: {
        title: { color: '#1f9e3c' },
        detail: { color: '#9dffb4' }
      }
    });
  }

  // ── ECharts instance registry ────────────────────────────────────────────
  var _chartRegistry = {};

  // ── Action click-guard cooldown map ──────────────────────────────────────
  // signature -> last-fired epoch ms (see actionOnCooldown/recordActionCooldown, pure layer
  // above). Cleared eagerly on the next data/reconcile (bind/respec) so a legitimate fast
  // re-tap right after the server responds is never blocked by a stale cooldown entry.
  var _actionCooldowns = {};

  function disposeChart(id) {
    if (_chartRegistry[id]) {
      try { _chartRegistry[id].dispose(); } catch (e) {}
      delete _chartRegistry[id];
    }
  }

  // ── Media (video/embed/audio) registry + lifecycle ───────────────────────
  // hls.js instances keyed by a panel's data-ax-media-key, so they tear down on dispose and a
  // panel that survives a refresh re-render keeps its single hls instance (no reload/rebuffer).
  var _mediaRegistry = {};

  function disposeMediaByKey(key) {
    if (key && _mediaRegistry[key]) {
      try { _mediaRegistry[key].destroy(); } catch (e) {}
      delete _mediaRegistry[key];
    }
  }

  function disposeMediaPanel(panel) {
    if (!panel || !panel.querySelectorAll) return;
    var els = panel.querySelectorAll('video,audio');
    for (var i = 0; i < els.length; i++) {
      try { els[i].pause(); els[i].removeAttribute('src'); if (els[i].load) els[i].load(); } catch (e) {}
    }
    disposeMediaByKey(panel.getAttribute('data-ax-media-key'));
  }

  // Snapshot live media panels in the shell, keyed by data-ax-media-key.
  function collectMedia(root) {
    var map = {};
    if (!root || !root.querySelectorAll) return map;
    var nodes = root.querySelectorAll('.ax-media-panel[data-ax-media-key]');
    for (var i = 0; i < nodes.length; i++) map[nodes[i].getAttribute('data-ax-media-key')] = nodes[i];
    return map;
  }

  // Detach preserved panels BEFORE innerHTML reset so the live <video>/hls survive the rebuild.
  function detachMedia(preserved) {
    var keys = Object.keys(preserved);
    for (var i = 0; i < keys.length; i++) {
      var n = preserved[keys[i]];
      if (n && n.parentNode) n.parentNode.removeChild(n);
    }
  }

  // After the rebuild, swap each fresh placeholder for its preserved live node; dispose any
  // preserved panel whose key no longer appears on the board.
  function reattachMedia(root, preserved) {
    if (root && root.querySelectorAll) {
      var fresh = root.querySelectorAll('.ax-media-panel[data-ax-media-key]');
      for (var i = 0; i < fresh.length; i++) {
        var key = fresh[i].getAttribute('data-ax-media-key');
        var live = preserved[key];
        if (live && fresh[i].parentNode) {
          fresh[i].parentNode.replaceChild(live, fresh[i]);
          delete preserved[key];
        }
      }
    }
    var orphans = Object.keys(preserved);
    for (var j = 0; j < orphans.length; j++) disposeMediaPanel(preserved[orphans[j]]);
  }

  // Replace a media panel's contents with its poster + caption when a stream fails.
  function failToPoster(el, msg) {
    try {
      var panel = el.closest ? el.closest('.ax-media-panel') : null;
      var poster = el.getAttribute ? (el.getAttribute('poster') || '') : '';
      if (!panel) return;
      disposeMediaByKey(panel.getAttribute('data-ax-media-key'));
      panel.innerHTML = '<div class="ax-media-fallback">' +
        (poster ? '<img src="' + esc(poster) + '" alt="">' : '') +
        '<div class="ax-media-fallback-cap">' + esc(msg || 'Unavailable') + '</div></div>';
    } catch (e) {}
  }

  // hls.js attach for ONE source; calls onFatal() on a fatal error so the caller can try the next source.
  function attachHls(el, src, mkey, onFatal) {
    try {
      var h = new Hls({ maxBufferLength: 20, liveSyncDurationCount: 3, enableWorker: true });
      h.loadSource(src);
      h.attachMedia(el);
      h.on(Hls.Events.ERROR, function (_e, data) { if (data && data.fatal) onFatal(); });
      if (mkey) _mediaRegistry[mkey] = h;
    } catch (e) { onFatal(); }
  }

  function tryAutoplay(el) {
    if (el.tagName === 'VIDEO' && el.getAttribute('data-ax-autoplay') === '1') {
      var p = el.play();
      if (p && p.catch) p.catch(function () {});
    }
  }

  // Format the live clock value (time / date / datetime). DOM-layer (reads the wall clock).
  function formatClock(fmt, withSec) {
    var d = new Date();
    function p(n) { return (n < 10 ? '0' : '') + n; }
    var months = ['Jan','Feb','Mar','Apr','May','Jun','Jul','Aug','Sep','Oct','Nov','Dec'];
    var days = ['Sun','Mon','Tue','Wed','Thu','Fri','Sat'];
    var time = p(d.getHours()) + ':' + p(d.getMinutes()) + (withSec ? ':' + p(d.getSeconds()) : '');
    var date = days[d.getDay()] + ', ' + months[d.getMonth()] + ' ' + d.getDate();
    if (fmt === 'date') return date;
    if (fmt === 'datetime') return date + '  ·  ' + time;
    return time;
  }

  // Play a media element from its data-ax-srcs FALLBACK CHAIN: try each source in order (hls.js for
  // .m3u8 — preferred over canPlayType, which lies "maybe" in Chromium — native for files). A
  // dead/geo-blocked source advances to the next; exhaustion → poster.
  function hydrateMediaEl(el) {
    var isVideo = el.tagName === 'VIDEO';
    var panel = el.closest ? el.closest('.ax-media-panel') : null;
    var mkey = panel ? panel.getAttribute('data-ax-media-key') : null;
    var srcs = [];
    try { srcs = JSON.parse(el.getAttribute('data-ax-srcs') || '[]'); } catch (e) {}
    if (!srcs.length) { var single = el.getAttribute('data-ax-src'); if (single) srcs = [single]; }
    if (isVideo) el.muted = true; // property (not just attr) unlocks muted autoplay
    var idx = 0, settled = false;

    function advance() {
      if (settled) return;
      disposeMediaByKey(mkey); // tear down the failed attempt's hls instance
      if (idx >= srcs.length) { failToPoster(el, isVideo ? 'Video unavailable' : 'Audio unavailable'); return; }
      var src = srcs[idx++];
      if (/\.m3u8(\?|#|$)/i.test(src)) {
        if (typeof Hls !== 'undefined' && Hls.isSupported()) {
          attachHls(el, src, mkey, advance);
        } else if (el.canPlayType && el.canPlayType('application/vnd.apple.mpegurl')) {
          el.src = src; // native HLS (Safari/iOS)
        } else {
          // hls.js may still be loading (CDN fallback); wait briefly, then retry THIS source.
          var tries = 0;
          var iv = setInterval(function () {
            if (settled) { clearInterval(iv); return; }
            if (typeof Hls !== 'undefined' && Hls.isSupported()) { clearInterval(iv); idx--; advance(); }
            else if (++tries > 16) {
              clearInterval(iv);
              if (typeof console !== 'undefined') console.warn('[axboard] hls.js not loaded — cannot play live stream');
              advance();
            }
          }, 250);
          return;
        }
      } else {
        el.src = src; // direct file (mp4/webm/mp3)
      }
      tryAutoplay(el);
    }

    // A native media error (file 404 / decode fail) also advances the chain; once a source is actually
    // decoding (loadeddata/playing) we stop advancing so a later transient blip can't blank a live stream.
    el.addEventListener('error', function () { advance(); });
    el.addEventListener('loadeddata', function () { settled = true; });
    el.addEventListener('playing', function () { settled = true; });
    advance();
  }

  // ── State ────────────────────────────────────────────────────────────────
  var _spec = null;
  var _data = {};

  // ── postMessage bridge ───────────────────────────────────────────────────
  function axSend(obj) {
    var msg = typeof obj === 'string' ? obj : JSON.stringify(obj);
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(msg);
    } else if (window.parent && window.parent !== window) {
      window.parent.postMessage(msg, '*');
    }
  }

  // ── Number tween ─────────────────────────────────────────────────────────
  function tweenNumber(el, fromVal, toVal, duration) {
    var from = parseFloat(fromVal);
    var to = parseFloat(toVal);
    if (isNaN(from) || isNaN(to) || from === to) { el.textContent = toVal; return; }
    var start = null;
    function step(ts) {
      if (!start) start = ts;
      var progress = Math.min((ts - start) / duration, 1);
      var eased = 1 - Math.pow(1 - progress, 3);
      var current = from + (to - from) * eased;
      var formatted = Number.isInteger(to) ? Math.round(current).toString() : current.toFixed(2);
      el.textContent = formatted;
      if (progress < 1) requestAnimationFrame(step);
      else el.textContent = String(toVal);
    }
    requestAnimationFrame(step);
  }

  // ── Form value substitution ──────────────────────────────────────────────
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
        if (typeof a.args[keys[i]] === 'string') a.args[keys[i]] = substituteFormValues(a.args[keys[i]]);
      }
    }
    return a;
  }

  // ── Hydrate: ECharts init + actions + inputs ─────────────────────────────
  function hydrate(root) {
    root = root || document.querySelector('.ax-shell') || document;

    ensureTheme();

    // ECharts chart divs
    var chartDivs = root.querySelectorAll('[data-ax-chart]');
    for (var ci = 0; ci < chartDivs.length; ci++) {
      var el = chartDivs[ci];
      var chartId = el.id;
      var cfgStr = el.getAttribute('data-ax-chart');
      var cfg;
      try { cfg = JSON.parse(cfgStr); } catch (e) { continue; }
      if (!cfg) continue;

      if (typeof echarts === 'undefined') {
        // Loud, not silent: a missing chart engine looked like an "empty panel with zero
        // errors" for four debugging rounds. The host captures console.warn into axon.log.
        if (typeof console !== 'undefined') console.warn('[axboard] echarts is not loaded — chart "' + chartId + '" cannot render');
      } else {
        disposeChart(chartId);
        try {
          var activeTheme = resolveChartTheme();
          var instance = echarts.init(el, activeTheme === 'terminal' ? 'axon-terminal' : 'axon', { renderer: 'canvas' });
          var option = buildEChartsOption(cfg, activeTheme);
          instance.setOption(option);
          _chartRegistry[chartId] = instance;
          // Resize observer
          if (typeof ResizeObserver !== 'undefined') {
            (function(inst) {
              var ro = new ResizeObserver(function() {
                try { inst.resize(); } catch (e2) {}
              });
              ro.observe(el);
            })(instance);
          }
        } catch (e) { /* ECharts not ready or config bad */ }
      }
    }

    // Action buttons
    var buttons = root.querySelectorAll('[data-ax-action]');
    for (var bi = 0; bi < buttons.length; bi++) {
      (function(btn) {
        btn.addEventListener('click', function() {
          // Guard 1: this exact element already has an unresolved click in flight.
          if (btn.classList.contains('ax-loading')) return;
          var actionStr = btn.getAttribute('data-ax-action');
          var action;
          try { action = JSON.parse(actionStr); } catch (e) { return; }
          action = substituteActionFormValues(action);
          // Guard 2: the SAME action signature (route+args) fired within the cooldown window,
          // even from a different element (e.g. two rows carrying the identical action).
          var sig = actionSignature(action);
          if (actionOnCooldown(_actionCooldowns, sig, Date.now())) return;
          recordActionCooldown(_actionCooldowns, sig, Date.now());
          if (action.route === 'tool') {
            btn.classList.add('ax-loading');
            var regions = (root.querySelectorAll ? root : document).querySelectorAll('[data-ax-bind]');
            for (var ri = 0; ri < regions.length; ri++) regions[ri].classList.add('ax-loading');
          }
          // Post the action FLAT — the host (BoardActionRouter.Parse) and the phone (PhonePage) both read
          // `type` and `route` at the TOP LEVEL. A nested {type:'action', action:{route}} has no top-level
          // route, so BoardProtocol.Classify treats it as a lifecycle frame and DROPS it (the live-log
          // "protocol frame 'action' dropped" — why every board click silently did nothing).
          axSend(buildActionMessage(action));
        });
      })(buttons[bi]);
    }

    // Checklist optimistic toggle: flip the box instantly on click so the tap visibly registers;
    // the row's data-ax-action still fires (the generic handler above), and the next {type:'data'}
    // reconcile re-renders the real checked state. Display-only rows (no toggleTool) are inert.
    var checkRows = root.querySelectorAll('.ax-check-action');
    for (var chi = 0; chi < checkRows.length; chi++) {
      (function (rowEl) {
        rowEl.addEventListener('click', function () { rowEl.classList.toggle('ax-checked'); });
      })(checkRows[chi]);
    }

    // Any remaining external <a href> (e.g. a markdown link inside a text component) would only navigate the
    // board's OWN WebView, which the host blocks — a dead click. Intercept http(s) anchors and route them
    // through the host 'open' route, exactly like a headline. In-page anchors (href="#", neutralized links)
    // are excluded by the http(s) selector, so tab/anchor navigation is untouched.
    var extLinks = root.querySelectorAll('a[href^="http://"], a[href^="https://"]');
    for (var ali = 0; ali < extLinks.length; ali++) {
      (function(a) {
        a.addEventListener('click', function(e) {
          e.preventDefault();
          axSend(buildActionMessage({ route: 'open', url: a.getAttribute('href') }));
        });
      })(extLinks[ali]);
    }

    // Input Enter key handler
    var inputs = root.querySelectorAll('input.ax-input, textarea.ax-textarea');
    for (var ii = 0; ii < inputs.length; ii++) {
      (function(inp) {
        inp.addEventListener('keydown', function(e) {
          if (e.key !== 'Enter' || e.shiftKey) return;
          var parent = inp.closest('.ax-field-row') || inp.parentElement;
          var sibling = parent && parent.nextElementSibling;
          while (sibling) {
            var btn = sibling.matches('[data-ax-action]') ? sibling : sibling.querySelector('[data-ax-action]');
            if (btn) { btn.click(); return; }
            sibling = sibling.nextElementSibling;
          }
          var container = inp.closest('.ax-card, .ax-panel, .ax-shell') || root;
          var firstBtn = container.querySelector('[data-ax-action]');
          if (firstBtn) firstBtn.click();
        });
      })(inputs[ii]);
    }

    // Media panels: attach hls.js to <video>/<audio>, set muted-autoplay, fall back to the poster
    // on a fatal error. Idempotent (data-ax-hydrated guard) so media preserved across a refresh
    // re-render is left playing — only brand-new panels are (re)attached.
    var mediaEls = root.querySelectorAll('video[data-ax-video], audio[data-ax-audio]');
    for (var mdi = 0; mdi < mediaEls.length; mdi++) {
      var mel = mediaEls[mdi];
      if (mel.getAttribute('data-ax-hydrated')) continue;
      mel.setAttribute('data-ax-hydrated', '1');
      hydrateMediaEl(mel);
    }

    // Live clocks: tick the time/date in place. The interval self-clears once the element leaves the
    // document (a re-render rebuilds it), so it never leaks across morphs.
    var clockEls = root.querySelectorAll('[data-ax-clock]');
    for (var cki = 0; cki < clockEls.length; cki++) {
      (function (cel) {
        if (cel.getAttribute('data-ax-clock-live')) return;
        cel.setAttribute('data-ax-clock-live', '1');
        var fmt = cel.getAttribute('data-ax-clock') || 'time';
        var withSec = cel.getAttribute('data-ax-seconds') === '1';
        var timeEl = cel.querySelector('.ax-clock-time') || cel;
        var iv = setInterval(function () {
          if (typeof document !== 'undefined' && !document.contains(cel)) { clearInterval(iv); return; }
          timeEl.textContent = formatClock(fmt, withSec);
        }, withSec ? 1000 : 15000);
        timeEl.textContent = formatClock(fmt, withSec);
      })(clockEls[cki]);
    }
  }

  // ── Render ────────────────────────────────────────────────────────────────
  function render() {
    var shell = document.querySelector('.ax-shell');
    if (!shell || !_spec) return;
    var scrollY = window.scrollY;

    // Dispose all chart instances before re-render to avoid leaks
    var ids = Object.keys(_chartRegistry);
    for (var i = 0; i < ids.length; i++) disposeChart(ids[i]);

    // Snapshot live media (video/embed/audio) so it SURVIVES the full innerHTML rebuild — a
    // refreshing source re-renders the whole shell, which would otherwise destroy + rebuffer a
    // playing stream every tick. Preserved by stable data-ax-media-key; the inverse of charts.
    var preservedMedia = collectMedia(shell);

    var html = buildHtml(_spec, _data);
    var title = _spec.title || 'Axon';
    var safeTitle = esc(title);
    // LIVE pill + updated time caption — inline to right of title on same line
    var nowHHMM = (function() {
      var d = new Date();
      var h = d.getHours(), m = d.getMinutes();
      return (h < 10 ? '0' : '') + h + ':' + (m < 10 ? '0' : '') + m;
    })();
    var livePill = _spec.refresh != null
      ? '<span class="ax-live-pill"><span class="ax-live-dot"></span>LIVE</span>' +
        '<span class="ax-updated-cap">updated ' + nowHHMM + '</span>'
      : '';
    var footerHtml = buildFooter(_spec, _data, nowHHMM);
    var newInner =
      '<header class="ax-header"><div class="ax-header-row"><div class="ax-title">' + safeTitle + '</div>' +
      livePill + '</div></header>' +
      '<main class="ax-content">' + html + '</main>' + footerHtml;

    function doSwap() {
      // No script re-execution: spec components can't carry live scripts (sanitized), and
      // clone-replace re-running them throws on top-level const/let redeclaration. Charts
      // re-initialize through hydrate(), which is the supported path.
      detachMedia(preservedMedia);          // pull live media out before innerHTML wipes the tree
      shell.innerHTML = newInner;
      reattachMedia(shell, preservedMedia); // drop live nodes into fresh placeholders; dispose orphans
      hydrate(shell);
      window.scrollTo(0, scrollY);
    }

    if (document.startViewTransition) {
      // A rapid second respec aborts the in-flight transition with AbortError ("Transition was
      // skipped") as an unhandled rejection — the swap itself still ran, so swallow it.
      var vt = document.startViewTransition(doSwap);
      if (vt && vt.finished && vt.finished.catch) vt.finished.catch(function () {});
      if (vt && vt.ready && vt.ready.catch) vt.ready.catch(function () {});
    } else {
      doSwap();
    }
  }

  // ── Public API ────────────────────────────────────────────────────────────

  // Stamp the single active theme class on <body>. Any value other than the explicit "hud" or
  // "ops" opt-ins resolves to the product default "terminal" (so an absent/garbage theme is terminal).
  // The C# shell (CanvasTemplateSpec.ThemeClass) already stamps the SAME resolution server-side (so the
  // phone iframe themes on first paint without waiting for JS); this re-affirms it client-side for a
  // respec that changes theme (see respec()).
  function applyThemeClass(theme) {
    if (typeof document === 'undefined' || !document.body) return;
    var t = (theme === 'hud' || theme === 'ops') ? theme : 'terminal';
    document.body.classList.remove('ax-theme-ops', 'ax-theme-hud', 'ax-theme-terminal');
    document.body.classList.add('ax-theme-' + t);
  }

  function boot() {
    var el = document.getElementById('ax-spec');
    if (!el) return;
    try {
      var parsed = JSON.parse(el.textContent);
      _spec = parsed.spec || parsed;
      _data = parsed.data || _spec.data || {};
    } catch (e) { return; }
    var mode = (_spec && _spec.mode) || '';
    if (mode === 'widget') document.body.classList.add('ax-mode-widget');
    var density = (_spec && _spec.density) || '';
    if (density === 'compact') document.body.classList.add('ax-density-compact');
    else if (density === 'spacious') document.body.classList.add('ax-density-spacious');
    // Theme: the C# shell already stamps body.ax-theme-* (so it travels to the phone), but
    // re-affirm from the spec here so a respec that switches theme takes effect. Default: terminal.
    applyThemeClass(_spec && _spec.theme);
    axSend({ type: 'ready' });
    render();
  }

  function bind(name, newData) {
    var oldValues = {};
    var shell = document.querySelector('.ax-shell');
    if (shell) {
      var bound = shell.querySelectorAll('[data-ax-bind]');
      for (var i = 0; i < bound.length; i++) {
        var el = bound[i];
        oldValues[el.getAttribute('data-ax-bind')] = el.textContent;
      }
      for (var i = 0; i < bound.length; i++) bound[i].classList.remove('ax-loading');
    }
    _data[name] = newData;
    render();
    // Refresh updated-time caption after render
    if (shell) {
      var caps = shell.querySelectorAll('.ax-updated-cap');
      if (caps.length) {
        var d2 = new Date();
        var h2 = d2.getHours(), m2 = d2.getMinutes();
        var cap2 = (h2 < 10 ? '0' : '') + h2 + ':' + (m2 < 10 ? '0' : '') + m2;
        for (var ci = 0; ci < caps.length; ci++) caps[ci].textContent = 'updated ' + cap2;
      }
    }
    if (shell) {
      var bound2 = shell.querySelectorAll('[data-ax-bind]');
      for (var i = 0; i < bound2.length; i++) {
        var el = bound2[i];
        var binding = el.getAttribute('data-ax-bind');
        var oldVal = oldValues[binding];
        var newVal = el.textContent;
        if (oldVal !== undefined && oldVal !== newVal) tweenNumber(el, oldVal, newVal, 400);
      }
      var btns = shell.querySelectorAll('.ax-loading[data-ax-action]');
      for (var i = 0; i < btns.length; i++) btns[i].classList.remove('ax-loading');
    }
    // A real data update means the action (if any) that triggered it has resolved — clear the
    // click-guard cooldown so a legitimate fast re-tap right after isn't blocked by a stale entry.
    _actionCooldowns = {};
  }

  function respec(newSpec) {
    // BUG 2 FIX: BoardRuntime.ApplyPatch posts spec as a JSON string; accept both string and object.
    if (typeof newSpec === 'string') {
      try { newSpec = JSON.parse(newSpec); } catch (e) { return; }
    }
    if (!newSpec || typeof newSpec !== 'object') return;
    _spec = newSpec;
    if (newSpec.data) _data = Object.assign({}, _data, newSpec.data);
    // Update density class
    document.body.classList.remove('ax-density-compact', 'ax-density-spacious');
    var newDensity = newSpec.density || '';
    if (newDensity === 'compact') document.body.classList.add('ax-density-compact');
    else if (newDensity === 'spacious') document.body.classList.add('ax-density-spacious');
    applyThemeClass(newSpec.theme);
    _actionCooldowns = {};
    render();
  }

  function applyPatch(ops) {
    var result = applyPatchToSpec(_spec, ops);
    if (result.ok) respec(result.spec);
  }

  // A source run failed ({type:"error"}): clear the action-triggered loading shimmer so regions don't
  // spin forever, and drop a small dismissible inline chip. All message text is escaped in the pure
  // buildErrorChipHtml() — it can originate from an external tool's error string.
  function showSourceError(msg) {
    var host = document.querySelector('.ax-shell') || document.body;
    if (!host) return;
    // Clear the loading state for the FAILED source's bound region only — other sources may still be
    // legitimately fetching and must keep their shimmer. Action buttons can't be attributed to a
    // source, so all of them are cleared (the failed run corresponds to the most recent click).
    var bindKey = msg && typeof msg.bind === 'string' ? msg.bind : '';
    var safeBind = bindKey.replace(/\\/g, '\\\\').replace(/"/g, '\\"');
    var sel = bindKey
      ? '[data-ax-bind="' + safeBind + '"].ax-loading, [data-ax-action].ax-loading'
      : '[data-ax-bind].ax-loading, [data-ax-action].ax-loading';
    var loading = host.querySelectorAll(sel);
    for (var i = 0; i < loading.length; i++) loading[i].classList.remove('ax-loading');
    // One chip per source: a re-run of the same failing source (inline first-paint run + the ready
    // re-run, or a later refresh tick) REPLACES its chip instead of stacking duplicates.
    var srcKey = (msg && typeof msg.source === 'string' && msg.source) ? msg.source : bindKey;
    if (srcKey) {
      var prior = host.querySelectorAll('.ax-error-chip');
      for (var p = 0; p < prior.length; p++) {
        if (prior[p].getAttribute('data-ax-error-src') === srcKey && prior[p].parentNode)
          prior[p].parentNode.removeChild(prior[p]);
      }
    }
    var wrap = document.createElement('div');
    wrap.innerHTML = buildErrorChipHtml(msg && msg.message);
    var chip = wrap.firstChild;
    if (!chip) return;
    if (srcKey) chip.setAttribute('data-ax-error-src', srcKey);
    var dismiss = chip.querySelector('[data-ax-error-dismiss]');
    if (dismiss) {
      dismiss.addEventListener('click', function () {
        if (chip.parentNode) chip.parentNode.removeChild(chip);
      });
    }
    host.insertBefore(chip, host.firstChild);
  }

  function handleMessage(raw) {
    var msg;
    if (typeof raw === 'string') {
      try { msg = JSON.parse(raw); } catch (e) { return; }
    } else if (raw && typeof raw === 'object') {
      msg = raw;
    } else { return; }
    if (!msg || typeof msg !== 'object') return;

    if (msg.type === 'data') {
      if (typeof msg.bind === 'string') bind(msg.bind, msg.data);
    } else if (msg.type === 'spec') {
      respec(msg.spec);
    } else if (msg.type === 'patch') {
      applyPatch(msg.ops);
    } else if (msg.type === 'error') {
      showSourceError(msg);
    }
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', function(ev) {
      try { handleMessage(ev.data); } catch (e) {}
    });
  }
  window.addEventListener('message', function(ev) {
    // §12: ignore child-iframe sources (a sandboxed embed must not respec the board); accept only
    // the host bridge (no source) or our own window / parent host iframe.
    if (!shouldAcceptWindowMessage(ev, window, window.parent)) return;
    try { handleMessage(ev.data); } catch (e) {}
  });

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }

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
    // v2 pure layer
    esc: esc,
    resolvePath: resolvePath,
    interpolate: interpolate,
    resolveText: resolveText,
    isBinding: isBinding,
    buildHtml: buildHtml,
    applyPatchToSpec: applyPatchToSpec,
    mdLite: mdLite,
    buildComponent: buildComponent,
    buildProfileCard: buildProfileCard,
    buildFooter: buildFooter,
    fmtNumber: fmtNumber,
    isNumericCell: isNumericCell,
    paletteColor: paletteColor,
    PALETTE: PALETTE,
    PALETTE_TERMINAL: PALETTE_TERMINAL,
    normalizeChartTheme: normalizeChartTheme,
    chartPalette: chartPalette,
    // ECharts engine (grafted from donor)
    buildOption: buildEChartsOption,
    // CSS sanitizer (grafted from donor)
    sanitizeCss: sanitizeCss,
    scopeSelectors: scopeSelectors,
    // Chart binding resolution and adaptation (exported for tests)
    deepResolveBindings: deepResolveBindings,
    adaptChartData: adaptChartData,
    formatEpochLabel: formatEpochLabel,
    unwrapSeriesObject: unwrapSeriesObject,
    // Bento layout helpers (exported for tests)
    hasBentoSpan: hasBentoSpan,
    densityRowUnit: densityRowUnit,
    buildBentoComponents: buildBentoComponents,
    // Layout composer (Task 1)
    composeLayout: composeLayout,
    // Tooltip number formatting (precision guard)
    tooltipNumber: tooltipNumber,
    // Media helpers (Phase 1: video/embed/audio)
    mediaSrcOk: mediaSrcOk,
    embedUrl: embedUrl,
    hashStr: hashStr,
    mediaUnavailableHtml: mediaUnavailableHtml,
    shouldAcceptWindowMessage: shouldAcceptWindowMessage,
    collectMediaSrcs: collectMediaSrcs,
    buildActionMessage: buildActionMessage,
    // Click-guard (double-fire fix, exported for tests)
    actionSignature: actionSignature,
    actionOnCooldown: actionOnCooldown,
    recordActionCooldown: recordActionCooldown,
    // Shape tolerance + error frames (Fix 5 / Fix 4)
    unwrapRowArray: unwrapRowArray,
    tableCellValue: tableCellValue,
    buildErrorChipHtml: buildErrorChipHtml
  };
}
