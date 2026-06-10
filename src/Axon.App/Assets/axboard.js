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
 * Returns the palette color at index i (cycles).
 * @param {number} i
 * @returns {string}
 */
function paletteColor(i) {
  return PALETTE[i % PALETTE.length];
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

/** Shared grid/axis base for cartesian charts. */
function cartesianBase() {
  return {
    grid: { left: 48, right: 24, top: 32, bottom: 48, containLabel: true },
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' } }
  };
}

function buildBar(labels, seriesArr, horizontal) {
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
          color: PALETTE[i % PALETTE.length],
          borderRadius: [4, 4, 0, 0]
        },
        emphasis: {
          itemStyle: { shadowBlur: 10, shadowColor: 'rgba(124,92,255,0.4)' }
        },
        barMaxWidth: 48
      };
    })
  });
  if (seriesArr.length > 1) {
    option.legend = { show: true, bottom: 0 };
    option.grid.bottom = 64;
  }
  return option;
}

function buildLine(labels, seriesArr) {
  var base = cartesianBase();
  base.tooltip.axisPointer.type = 'line';
  return Object.assign({}, base, ANIMATION_CFG, {
    xAxis: { type: 'category', data: labels, boundaryGap: false },
    yAxis: { type: 'value' },
    series: seriesArr.map(function (s, i) {
      var color = PALETTE[i % PALETTE.length];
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
  });
}

function buildArea(labels, seriesArr) {
  var base = buildLine(labels, seriesArr);
  base.series = base.series.map(function (s, i) {
    var color = PALETTE[i % PALETTE.length];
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

function buildScatter(seriesArr) {
  var base = cartesianBase();
  base.tooltip.trigger = 'item';
  return Object.assign({}, base, ANIMATION_CFG, {
    xAxis: { type: 'value', scale: true },
    yAxis: { type: 'value', scale: true },
    series: seriesArr.map(function (s, i) {
      return {
        name: s.name || '',
        type: 'scatter',
        data: s.data,
        symbolSize: 10,
        itemStyle: { color: PALETTE[i % PALETTE.length], opacity: 0.85 }
      };
    })
  });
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

function buildCandlestick(spec) {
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
    axisPointer: { type: 'cross' }
  };
  return Object.assign({}, base, ANIMATION_CFG, {
    xAxis: { type: 'category', data: dates, boundaryGap: true, axisLabel: { color: '#8B8B97' } },
    yAxis: { type: 'value', scale: true, splitArea: { show: true, areaStyle: {
      color: ['rgba(255,255,255,0.015)', 'transparent']
    }}},
    series: [{
      type: 'candlestick',
      data: ohlc,
      itemStyle: {
        color: '#34D399',      // bull body: emerald
        color0: '#FB7185',     // bear body: rose
        borderColor: '#34D399',
        borderColor0: '#FB7185',
        borderWidth: 1.5
      }
    }]
  });
}

function buildGauge(spec) {
  var value = spec.value !== undefined ? spec.value : 0;
  var min = spec.min !== undefined ? spec.min : 0;
  var max = spec.max !== undefined ? spec.max : 100;
  var label = spec.label || '';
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
            colorStops: [
              { offset: 0, color: '#7C5CFF' }, // violet
              { offset: 1, color: '#22D3EE' }  // cyan
            ]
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
        itemStyle: { color: '#7C5CFF' }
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

function buildHeatmap(spec) {
  var xLabels = spec.xLabels || [];
  var yLabels = spec.yLabels || [];
  var cells = spec.cells || [];
  var allValues = cells.map(function (c) { return c[2] || 0; });
  var minVal = allValues.length ? Math.min.apply(null, allValues) : 0;
  var maxVal = allValues.length ? Math.max.apply(null, allValues) : 1;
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
      inRange: { color: ['#1e103f', '#7C5CFF', '#22D3EE'] },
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
function buildEChartsOption(spec) {
  var kind = (spec.kind || 'bar').toLowerCase();
  var labels = spec.labels || [];
  var series = spec.series || [];
  var seriesArr = normalizeSeries(series, labels);

  switch (kind) {
    case 'bar':         return buildBar(labels, seriesArr, false);
    case 'line':        return applyAxisScale(buildLine(labels, seriesArr), spec);
    case 'area':        return applyAxisScale(buildArea(labels, seriesArr), spec);
    case 'pie':         return buildPie(seriesArr);
    case 'donut':       return buildDonut(seriesArr);
    case 'scatter':     return buildScatter(seriesArr);
    case 'candlestick': return buildCandlestick(spec);
    case 'gauge':       return buildGauge(spec);
    case 'heatmap':     return buildHeatmap(spec);
    default:            return buildBar(labels, seriesArr, false);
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
    // Sections are full-width zones with intrinsic height (label + inner grid) — they must
    // never share grid rows with pinned-unit leaf cells, or every shared row inflates.
    if (t === 'section') { span = 12; rows = 1; }
    var isChart = (t === 'chart' || t === 'bar' || t === 'line' || t === 'area' ||
                   t === 'pie' || t === 'donut' || t === 'scatter' ||
                   t === 'candlestick' || t === 'gauge' || t === 'heatmap');
    if (isChart && rows > 1) {
      // Chart fills its cell: rows×unit plus the gaps BETWEEN spanned rows, minus panel padding.
      var chartH = (rows * rowUnit) + ((rows - 1) * gap) - 32;
      if (chartH < 80) chartH = 80;
      compForBuild = Object.assign({}, comp, { height: chartH });
    }
    var html = buildComponent(compForBuild, data);
    out += '<div style="grid-column:span ' + span + ';grid-row:span ' + rows + '">' + html + '</div>';
  }
  out += '</div>';
  return out;
}

/**
 * Build a single component's HTML string.
 * Chart components now emit a sized <div> (ECharts needs a div, not a canvas).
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
      if (headline) {
        if (href) {
          cardInner += '<div class="ax-headline"><a href="' + esc(href) + '">' + esc(headline) + '</a></div>';
        } else {
          cardInner += '<div class="ax-headline">' + esc(headline) + '</div>';
        }
      }
      if (snippet) cardInner += '<p class="ax-snippet">' + esc(snippet) + '</p>';
      // BUG 1 FIX: read card children via shared helper (items|body|children)
      var cardChildren = childList(comp);
      if (cardChildren.length) {
        cardInner += buildComponents(cardChildren, data);
      }
      if (meta) cardInner += '<div class="ax-meta">' + esc(meta) + '</div>';
      if (lead && thumb) cardInner += '</div>';

      var ask = comp.ask ? ' data-ask="' + esc(comp.ask) + '"' : '';
      var wrapper = '<div class="ax-card' + lead + '"' + ask + staggerStyle + '>' + cardInner + '</div>';
      if (href && !comp.ask) {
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

      var displayVal = value !== undefined && value !== null && value !== '' ? fmtNumber(value) : null;
      var dataAttr = dataSource ? ' data-ax-bind="' + esc(dataSource) + '"' : '';
      out += '<div class="ax-stat-row">';
      if (displayVal !== null && displayVal !== '') {
        out += '<div class="ax-stat"' + dataAttr + '>' + esc(displayVal) + '</div>';
      } else {
        out += '<div class="ax-stat ax-empty"' + dataAttr + '>—</div>';
      }

      if (delta !== undefined && delta !== null) {
        var dStr = String(delta).trim();
        var dNum = parseFloat(dStr);
        var isUp = (!isNaN(dNum) && dNum >= 0) || /^[+▲↑]/.test(dStr);
        var isDown = (!isNaN(dNum) && dNum < 0) || /^[-▼↓]/.test(dStr);
        var deltaClass = isUp ? 'ax-delta-up' : (isDown ? 'ax-delta-down' : '');
        var prefix = (!isNaN(dNum) && dNum >= 0 && !/^[+\-]/.test(dStr)) ? '+' : '';
        out += '<div class="ax-stat-delta ' + deltaClass + '">' + prefix + esc(dStr) + '</div>';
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
        return '<div class="ax-panel ax-chart-skel" style="padding:16px;height:' + (height + 32) + 'px;' +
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

      var specJson;
      try { specJson = JSON.stringify(espec); } catch (e) { specJson = '{}'; }
      return '<div class="ax-panel" style="padding:16px">' +
        '<div id="' + esc(chartId) + '" data-ax-chart="' + esc(specJson) +
        '" style="width:100%;height:' + height + 'px"></div></div>';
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

      // Hero value: design-v3 clamp(48px,6vw,80px) font-display 'opsz' 36 weight 600
      return '<div style="background:' + esc(gradient) + ';border-radius:20px;padding:32px 36px;' +
        'margin-bottom:24px;border:1px solid rgba(255,255,255,0.06);' +
        'border-top:1px solid ' + edgeColor + ';' +
        'position:relative;overflow:hidden">' +
        '<div style="position:absolute;top:-80px;right:-80px;width:320px;height:320px;' +
          'background:radial-gradient(circle, ' + glowColor + ' 0%, transparent 68%);' +
          'pointer-events:none;"></div>' +
        '<div style="position:relative;z-index:1;">' +
          '<div style="font-size:11px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;' +
            'color:rgba(255,255,255,0.45);margin-bottom:10px;">' + esc(title) + '</div>' +
          '<div style="font-size:clamp(48px,6vw,80px);font-weight:600;letter-spacing:-.02em;line-height:1;' +
            'font-family:var(--font-display,\'Segoe UI Variable Display\',\'Segoe UI\',system-ui,sans-serif);' +
            'color:' + valueColor + ';font-variant-numeric:tabular-nums;margin-bottom:8px;">' +
            esc(String(value)) + '</div>' +
          (sub ? '<div style="font-size:14px;color:rgba(255,255,255,0.55);margin-top:4px;">' +
            esc(String(sub)) + '</div>' : '') +
        '</div></div>';
    }

    // ── text (markdown) ───────────────────────────────────────────────────────
    case 'text': {
      var content = resolveValue(comp.content || comp.text, data);
      if (typeof content !== 'string') content = content !== undefined ? String(content) : '';
      var rawContent = content;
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
      var listStyle = comp.style || 'cards';

      if (listStyle === 'cards') {
        var out = '<div class="ax-grid">';
        for (var li = 0; li < items.length; li++) {
          var item = items[li];
          if (typeof item === 'string') item = { title: item };
          var thumb = item.thumb || '';
          var href = item.href || '';
          var title = resolveText(item.title || '', data);
          var sub = resolveText(item.sub || item.subtitle || '', data);
          var meta = resolveText(item.meta || '', data);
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
        var out = '<div class="ax-panel"><ul style="margin:0;padding:0;list-style:none">';
        for (var li2 = 0; li2 < items.length; li2++) {
          var item2 = items[li2];
          if (typeof item2 === 'string') item2 = { title: item2 };
          var title2 = resolveText(item2.title || '', data);
          var sub2 = resolveText(item2.sub || item2.subtitle || '', data);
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
        var date = resolveText(item.date || item.time || '', data);
        var title = resolveText(item.title || item.label || '', data);
        var body = resolveText(item.body || item.text || '', data);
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
      try { actionJson = JSON.stringify(action); } catch (e) { actionJson = '{}'; }
      return '<button class="ax-btn' + ghost + '" data-ax-action="' + esc(actionJson) + '">' +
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
      var innerHtml = buildBentoComponents(sectionChildren, data, density, rowUnit);
      return '<div class="ax-section" style="width:100%">' +
        (sectionTitle ? '<div class="ax-section-label" style="font-size:11px;font-weight:700;' +
          'letter-spacing:.08em;text-transform:uppercase;color:var(--text-muted,#52526A);' +
          'margin-bottom:8px;padding-left:2px;">' + esc(sectionTitle) + '</div>' : '') +
        innerHtml +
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
  var body = spec.body || [];
  var density = spec.density || 'default';
  var rowUnit = densityRowUnit(density);
  var layout = spec.layout || '';

  // Determine if bento mode applies: explicit "bento" layout OR any component has span/rows
  var useBento = (layout === 'bento') || (layout !== 'stack' && hasBentoSpan(body));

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
      '.ax-board-region{transition:opacity .2s ease;}';
    document.head.appendChild(style);
  })();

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
        axisLabel: { color: '#8B8B97', fontSize: 12 },
        splitLine: { lineStyle: { color: 'rgba(255,255,255,0.06)', type: 'solid' } }
      },
      valueAxis: {
        axisLine: { show: false },
        axisTick: { show: false },
        axisLabel: { color: '#8B8B97', fontSize: 12 },
        splitLine: { lineStyle: { color: 'rgba(255,255,255,0.06)', type: 'solid' } }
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
  }

  // ── ECharts instance registry ────────────────────────────────────────────
  var _chartRegistry = {};

  function disposeChart(id) {
    if (_chartRegistry[id]) {
      try { _chartRegistry[id].dispose(); } catch (e) {}
      delete _chartRegistry[id];
    }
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
          var instance = echarts.init(el, 'axon', { renderer: 'canvas' });
          var option = buildEChartsOption(cfg);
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
          var actionStr = btn.getAttribute('data-ax-action');
          var action;
          try { action = JSON.parse(actionStr); } catch (e) { return; }
          action = substituteActionFormValues(action);
          if (action.route === 'tool') {
            btn.classList.add('ax-loading');
            var regions = (root.querySelectorAll ? root : document).querySelectorAll('[data-ax-bind]');
            for (var ri = 0; ri < regions.length; ri++) regions[ri].classList.add('ax-loading');
          }
          axSend({ type: 'action', action: action });
        });
      })(buttons[bi]);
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
  }

  // ── Render ────────────────────────────────────────────────────────────────
  function render() {
    var shell = document.querySelector('.ax-shell');
    if (!shell || !_spec) return;
    var scrollY = window.scrollY;

    // Dispose all chart instances before re-render to avoid leaks
    var ids = Object.keys(_chartRegistry);
    for (var i = 0; i < ids.length; i++) disposeChart(ids[i]);

    var html = buildHtml(_spec, _data);
    var title = _spec.title || 'Axon';
    var safeTitle = esc(title);
    var livePill = _spec.refresh != null
      ? '<span class="ax-live-pill"><span class="ax-live-dot"></span>LIVE</span>'
      : '';
    var newInner =
      '<header class="ax-header"><div class="ax-title">' + safeTitle + '</div>' + livePill + '</header>' +
      '<main class="ax-content">' + html + '</main>';

    function doSwap() {
      // No script re-execution: spec components can't carry live scripts (sanitized), and
      // clone-replace re-running them throws on top-level const/let redeclaration. Charts
      // re-initialize through hydrate(), which is the supported path.
      shell.innerHTML = newInner;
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
    render();
  }

  function applyPatch(ops) {
    var result = applyPatchToSpec(_spec, ops);
    if (result.ok) respec(result.spec);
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
    }
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', function(ev) {
      try { handleMessage(ev.data); } catch (e) {}
    });
  }
  window.addEventListener('message', function(ev) {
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
    fmtNumber: fmtNumber,
    isNumericCell: isNumericCell,
    paletteColor: paletteColor,
    PALETTE: PALETTE,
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
    buildBentoComponents: buildBentoComponents
  };
}
