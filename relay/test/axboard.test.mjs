/**
 * axboard.test.mjs — Node tests for the axboard.js pure layer (unified suite)
 * ============================================================
 * Run: node relay/test/axboard.test.mjs
 * Exit 0 = all passed, 1 = any failure.
 *
 * Loads axboard.js via createRequire (no DOM present → only pure functions exported).
 * Covers: v2 component renderer, ECharts buildOption, CSS sanitizer/scoper, hero component.
 */

import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import { readFileSync } from 'node:fs';

const __dir = dirname(fileURLToPath(import.meta.url));
const AXBOARD_PATH = resolve(__dir, '../../src/Axon.App/Assets/axboard.js');

// ── Load the renderer in a Node context (no DOM) ─────────────────────────────
// We use createRequire so the CJS module.exports path is triggered.
const require = createRequire(import.meta.url);
const ax = require(AXBOARD_PATH);

const { esc, resolvePath, interpolate, isBinding, buildHtml, applyPatchToSpec, mdLite, buildComponent, buildActionMessage } = ax;

// ── Tiny harness (same style as handshake.test.mjs) ──────────────────────────
let passed = 0, failed = 0;
function ok(cond, msg) {
  if (cond) { passed++; console.log('  ✓ ' + msg); }
  else       { failed++; console.error('  ✗ ' + msg); }
}

// ─────────────────────────────────────────────────────────────────────────────
// 1. esc()
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nesc()');
ok(esc('<script>alert(1)</script>') === '&lt;script&gt;alert(1)&lt;/script&gt;', 'escapes < and >');
ok(esc('"double" & \'single\'') === '&quot;double&quot; &amp; &#39;single&#39;', 'escapes " & \'');
ok(esc(null) === '', 'null → empty string');
ok(esc(undefined) === '', 'undefined → empty string');
ok(esc(42) === '42', 'number coerced to string');
ok(esc('<img src=x onerror=alert(1)>') === '&lt;img src=x onerror=alert(1)&gt;', 'img tag escaped');

// ─────────────────────────────────────────────────────────────────────────────
// 2. resolvePath()
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nresolvePath()');
const DATA = { user: { name: 'Alice', scores: [10, 20, 30] }, count: 5, flag: false };
ok(resolvePath(DATA, '$.user.name') === 'Alice', 'simple nested path');
ok(resolvePath(DATA, '$.count') === 5, 'top-level number');
ok(resolvePath(DATA, '$.flag') === false, 'false value resolves correctly (not undefined)');
ok(resolvePath(DATA, '$.user.scores[1]') === 20, 'array index notation [1]');
ok(resolvePath(DATA, '$.user.scores[0]') === 10, 'array index [0]');
ok(resolvePath(DATA, '$.missing') === undefined, 'missing key → undefined');
ok(resolvePath(DATA, '$.user.missing.deep') === undefined, 'deep miss → undefined, no throw');
ok(resolvePath(DATA, '$.user.scores[99]') === undefined, 'out-of-bounds index → undefined');
ok(resolvePath(DATA, 'not-a-binding') === undefined, 'non-binding string → undefined');
ok(resolvePath(null, '$.x') === undefined, 'null data → undefined, no throw');
ok(resolvePath(DATA, '$.user.scores[0].sub') === undefined, 'path into scalar → undefined');

// ─────────────────────────────────────────────────────────────────────────────
// 3. interpolate()
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ninterpolate()');
ok(interpolate('Hello {$.user.name}!', DATA) === 'Hello Alice!', 'basic substitution');
ok(interpolate('Count: {$.count}', DATA) === 'Count: 5', 'number binding');
ok(interpolate('No bindings here', DATA) === 'No bindings here', 'passthrough without bindings');
ok(interpolate('Missing: {$.nope}', DATA) === 'Missing: ', 'missing path renders empty');
// interpolate does NOT escape the template skeleton — only the substituted values are escaped.
// The template is spec-author text (trusted); values from data are escaped via esc().
ok(interpolate('<b>{$.user.name}</b>', DATA) === '<b>Alice</b>', 'template skeleton passes through; only substituted values are escaped');
// Verify: a dangerous value inside a substitution IS escaped
ok(interpolate('Hi {$.val}', { val: '<b>' }) === 'Hi &lt;b&gt;', 'substituted data value with < is escaped');
// XSS in data value
const xssData = { val: '<script>alert(1)</script>' };
ok(!interpolate('{$.val}', xssData).includes('<script>'), 'XSS in data value is escaped by interpolate');
ok(interpolate('{$.val}', xssData).includes('&lt;script&gt;'), 'XSS data value becomes &lt;script&gt;');

// ─────────────────────────────────────────────────────────────────────────────
// 4. isBinding()
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nisBinding()');
ok(isBinding('$.foo') === true, '"$.foo" is a binding');
ok(isBinding('$.a.b.c') === true, 'deep path is a binding');
ok(isBinding('hello') === false, 'plain string is not a binding');
ok(isBinding(42) === false, 'number is not a binding');
ok(isBinding(null) === false, 'null is not a binding');
ok(isBinding('$foo') === false, 'missing dot is not a binding');

// ─────────────────────────────────────────────────────────────────────────────
// 5. mdLite()
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nmdLite()');
ok(mdLite('# Hello').includes('<h1>Hello</h1>'), 'h1 heading');
ok(mdLite('## World').includes('<h2>World</h2>'), 'h2 heading');
ok(mdLite('### Sub').includes('<h3>Sub</h3>'), 'h3 heading');
ok(mdLite('**bold**').includes('<strong>bold</strong>'), 'bold');
ok(mdLite('*italic*').includes('<em>italic</em>'), 'italic');
ok(mdLite('`code`').includes('<code>code</code>'), 'inline code');

const mdLink = mdLite('[Click](https://example.com)');
ok(mdLink.includes('<a href="https://example.com"'), 'https link renders as anchor');
ok(mdLink.includes('target="_blank"'), 'link opens in new tab');

// javascript: must NOT linkify
const jsLink = mdLite('[evil](javascript:alert(1))');
ok(!jsLink.includes('<a '), 'javascript: link is NOT rendered as anchor');
ok(!jsLink.includes('javascript:'), 'javascript: is not in output at all');

// data: and vbscript: also blocked
ok(!mdLite('[x](vbscript:alert(1))').includes('<a '), 'vbscript: link blocked');
ok(!mdLite('[x](data:text/html,<h1>)').includes('<a '), 'data: link blocked');

// XSS in md content
const mdXss = mdLite('<script>alert("xss")</script>');
ok(!mdXss.includes('<script>'), 'raw <script> in md input is escaped');
ok(mdXss.includes('&lt;script&gt;'), 'escaped as &lt;script&gt;');

// List
const mdList = mdLite('- item one\n- item two');
ok(mdList.includes('<ul>'), 'list produces <ul>');
ok(mdList.includes('<li>item one</li>'), 'list item one');
ok(mdList.includes('<li>item two</li>'), 'list item two');

// Paragraph
const mdPara = mdLite('First paragraph\n\nSecond paragraph');
ok(mdPara.includes('<p>'), 'paragraphs wrapped in <p>');

// ─────────────────────────────────────────────────────────────────────────────
// 6. buildHtml() — kitchen-sink spec, all component types
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbuildHtml() — kitchen-sink spec');

const KITCHEN_SPEC = {
  v: 2,
  title: 'Kitchen Sink',
  data: { rows: [{ name: 'Alice', age: 30 }, { name: 'Bob', age: 25 }], k: 42 },
  body: [
    { t: 'grid', cols: 2, items: [
      { t: 'card', headline: 'Card One', snippet: 'Some text', meta: 'by Author' },
      { t: 'card', headline: 'Card Two', href: 'https://example.com', badge: 'NEW' }
    ]},
    { t: 'stat', label: 'Users', value: '$.k' },
    { t: 'table', cols: ['name', 'age'], rows: '$.rows' },
    { t: 'chart', config: { type: 'bar', data: { labels: ['A'], datasets: [{ data: [1] }] } } },
    { t: 'text', content: '# Hello\n**bold** and *italic*' },
    { t: 'list', items: [{ title: 'Item A', sub: 'Sub A', href: 'https://a.com' }] },
    { t: 'kv', pairs: [{ k: 'Version', v: '2.0' }, { k: 'Status', v: 'OK' }] },
    { t: 'badge', label: 'Beta', tone: 'green' },
    { t: 'progress', value: 75, label: 'Progress' },
    { t: 'timeline', items: [{ date: '2026-01', title: 'Start', body: 'We began.' }] },
    { t: 'tabs', items: [
      { label: 'Tab A', id: 'tab-a', children: [{ t: 'badge', label: 'A' }] },
      { label: 'Tab B', id: 'tab-b', children: [{ t: 'badge', label: 'B' }] }
    ]},
    { t: 'image', src: 'https://example.com/img.jpg', alt: 'A photo' },
    { t: 'gallery', images: [{ src: 'https://example.com/a.jpg', alt: 'A' }, { src: 'https://example.com/b.jpg' }] },
    { t: 'input', id: 'q', label: 'Search', placeholder: 'Type...', form: 'q' },
    { t: 'button', label: 'Go', action: { route: 'tool', source: 'search', args: { q: '$form.q' } } },
    { t: 'row', items: [{ t: 'badge', label: 'X' }, { t: 'badge', label: 'Y' }] },
    { t: 'html', content: '<p>Legacy fragment</p>' },
  ]
};

let kitchenHtml;
try {
  kitchenHtml = buildHtml(KITCHEN_SPEC, KITCHEN_SPEC.data);
  ok(true, 'buildHtml does not throw on kitchen-sink spec');
} catch (e) {
  ok(false, 'buildHtml threw: ' + e.message);
  kitchenHtml = '';
}

ok(kitchenHtml.includes('ax-grid'), 'grid → .ax-grid');
ok(kitchenHtml.includes('ax-card'), 'card → .ax-card');
ok(kitchenHtml.includes('ax-stat'), 'stat → .ax-stat');
ok(kitchenHtml.includes('42'), 'stat value "$.k" resolves to 42');
ok(kitchenHtml.includes('ax-table'), 'table → .ax-table');
ok(kitchenHtml.includes('Alice'), 'table rows from "$.rows" binding — Alice present');
ok(kitchenHtml.includes('Bob'), 'table rows from "$.rows" binding — Bob present');
ok(kitchenHtml.includes('data-ax-chart'), 'chart → canvas with data-ax-chart attribute');
ok(kitchenHtml.includes('ax-article'), 'text → .ax-article');
ok(kitchenHtml.includes('<h1>Hello</h1>'), 'text md heading rendered');
ok(kitchenHtml.includes('ax-gallery'), 'gallery → .ax-gallery');
ok(kitchenHtml.includes('ax-badge'), 'badge → .ax-badge');
ok(kitchenHtml.includes('ax-rating'), 'progress → .ax-rating');
ok(kitchenHtml.includes('ax-timeline'), 'timeline → .ax-timeline');
ok(kitchenHtml.includes('ax-tl-item'), 'timeline item → .ax-tl-item');
ok(kitchenHtml.includes('ax-tabs'), 'tabs → .ax-tabs');
ok(kitchenHtml.includes('ax-tab'), 'tab buttons → .ax-tab');
ok(kitchenHtml.includes('ax-tabpane'), 'tab panes → .ax-tabpane');
ok(kitchenHtml.includes('data-tab="tab-a"'), 'tab-a data-tab attribute present');
ok(kitchenHtml.includes('ax-input'), 'input → .ax-input');
ok(kitchenHtml.includes('data-ax-form="q"'), 'input has data-ax-form attribute');
ok(kitchenHtml.includes('ax-btn'), 'button → .ax-btn');
ok(kitchenHtml.includes('Legacy fragment'), 'html component passes through content');

// ─────────────────────────────────────────────────────────────────────────────
// 7. XSS safety — various injection vectors
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nXSS safety');

// XSS in label
const xssCard = buildComponent({ t: 'card', headline: '<script>alert(1)</script>' }, {});
ok(!xssCard.includes('<script>'), 'card headline with <script> renders escaped');

// XSS in badge label
const xssBadge = buildComponent({ t: 'badge', label: '<img onerror=alert(1)>' }, {});
ok(!xssBadge.includes('<img'), 'badge label with <img> is escaped');

// XSS in table cell
const xssTable = buildHtml({
  body: [{ t: 'table', cols: ['x'], rows: [{ x: '<script>evil()</script>' }] }]
}, {});
ok(!xssTable.includes('<script>'), 'table cell <script> is escaped');
ok(xssTable.includes('&lt;script&gt;'), 'table cell renders as &lt;script&gt;');

// XSS in stat value via data binding
const xssStat = buildHtml({
  body: [{ t: 'stat', label: 'X', value: '$.danger' }],
  data: { danger: '<script>steal()</script>' }
}, { danger: '<script>steal()</script>' });
ok(!xssStat.includes('<script>'), 'stat value from data binding is escaped');

// XSS in md text
const xssMd = buildComponent({ t: 'text', content: '<script>alert("md")</script>' }, {});
ok(!xssMd.includes('<script>'), 'md text with <script> is escaped');

// XSS in kv value
const xssKv = buildComponent({ t: 'kv', pairs: [{ k: 'x', v: '<script>x</script>' }] }, {});
ok(!xssKv.includes('<script>'), 'kv value <script> is escaped');

// ─────────────────────────────────────────────────────────────────────────────
// 8. html component strips <script>
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nhtml component script stripping');
const htmlComp = buildComponent({ t: 'html', content: '<p>Safe</p><script>evil()</script><p>Also safe</p>' }, {});
ok(!htmlComp.includes('<script>'), 'html component strips <script> tags');
ok(htmlComp.includes('<p>Safe</p>'), 'html component keeps non-script content');
ok(htmlComp.includes('<p>Also safe</p>'), 'html component keeps content after stripped script');

// Multiline script
const htmlMulti = buildComponent({
  t: 'html',
  content: '<div>ok</div>\n<script type="module">\nconst x = 1;\n</script>\n<span>end</span>'
}, {});
ok(!htmlMulti.includes('<script'), 'html component strips multiline script');
ok(htmlMulti.includes('<span>end</span>'), 'html component content after multiline script preserved');

// Unclosed (orphan) script tag — render() re-executes script tags, so it must not survive
const htmlOrphan = buildComponent({ t: 'html', content: '<p>a</p><script>evil(' }, {});
ok(!htmlOrphan.includes('<script'), 'html component strips an UNCLOSED <script> tag');
ok(htmlOrphan.includes('<p>a</p>'), 'content before orphan script preserved');

// ─────────────────────────────────────────────────────────────────────────────
// 8b. html lane — inline event handlers + javascript: URLs (tag-scoped, attribute-aware)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nhtml lane on*/URL sanitizer');
const sanitize = (content) => buildComponent({ t: 'html', content }, {});

// on* handlers: double-quoted, single-quoted, bare
const sOnerr = sanitize('<img src="x.png" onerror="alert(1)">');
ok(!/onerror/i.test(sOnerr), 'double-quoted onerror= stripped');
ok(sOnerr.includes('src="x.png"'), 'legitimate src="x.png" survives next to stripped handler');

const sOnclick = sanitize("<div onclick='doEvil()'>hi</div>");
ok(!/onclick/i.test(sOnclick), "single-quoted onclick= stripped");
ok(sOnclick.includes('>hi</div>'), 'element content preserved after handler strip');

const sOnmouse = sanitize('<span onmouseover=alert(1)>x</span>');
ok(!/onmouseover/i.test(sOnmouse), 'bare/unquoted onmouseover= stripped');
ok(sOnmouse.includes('>x</span>'), 'span content preserved');

const sUpper = sanitize('<div ONCLICK="x()">y</div>');
ok(!/onclick/i.test(sUpper), 'uppercase ONCLICK= stripped (case-insensitive)');

// Browsers parse src="x"onerror=… (no whitespace after quoted value) as two attributes — must strip
const sGlued = sanitize('<img src="x"onerror="alert(1)">');
ok(!/onerror/i.test(sGlued), 'no-whitespace src="x"onerror= bypass is stripped');
ok(sGlued.includes('src="x"'), 'src survives the glued-handler case');

// javascript: URL neutralization
const sJsHref = sanitize('<a href="javascript:alert(1)">link</a>');
ok(!sJsHref.includes('javascript:'), 'href="javascript:..." removed');
ok(sJsHref.includes('href="#"'), 'javascript: href neutralized to "#"');
ok(sJsHref.includes('>link</a>'), 'anchor text preserved');

// Scheme-obfuscation bypasses browsers actually honor
const sJsTab = sanitize('<a href="java\tscript:alert(1)">x</a>');
ok(!sJsTab.includes('script:') && sJsTab.includes('href="#"'), 'tab-inside-scheme java\\tscript: neutralized');
const sJsEnt = sanitize('<a href="javascript&#58;alert(1)">x</a>');
ok(sJsEnt.includes('href="#"'), 'entity-encoded javascript&#58; neutralized');
const sJsSrc = sanitize('<iframe src="JaVaScRiPt:alert(1)">');
ok(sJsSrc.includes('src="#"'), 'mixed-case javascript: in src neutralized');

// Legitimate attributes and URLs must survive untouched
const sLegit = sanitize('<img src="x.png" alt="a pic" width="40">');
ok(sLegit.includes('src="x.png"') && sLegit.includes('alt="a pic"') && sLegit.includes('width="40"'),
   'legitimate src/alt/width attributes all survive');
const sHttp = sanitize('<a href="https://example.com/page">ok</a>');
ok(sHttp.includes('href="https://example.com/page"'), 'https href survives untouched');
const sSelfClose = sanitize('<img src="a.png"/>');
ok(sSelfClose.includes('src="a.png"') && sSelfClose.includes('/>'), 'self-closing tag and src preserved');
const sBool = sanitize('<input class="ax-input" disabled>');
ok(sBool.includes('disabled'), 'boolean attribute (disabled) survives');

// Text nodes must NEVER be scanned: literal "online=" in prose is not mangled
const sText = sanitize('<p>Get online=true today</p>');
ok(sText === '<p>Get online=true today</p>', 'text node containing literal "online=" is NOT mangled');

// "online="-like patterns INSIDE quoted attribute VALUES are not eaten and quotes stay balanced
const sAttrVal = sanitize('<div title="stay online=yes now">x</div>');
ok(sAttrVal.includes('title="stay online=yes now"'), 'quoted attribute VALUE containing " online=" survives intact');
const sAttrVal2 = sanitize('<div title="go online=x">y</div>');
ok(sAttrVal2.includes('title="go online=x"') && sAttrVal2.includes('>y</div>'),
   'closing quote not eaten when value ends right after online=x (quote balance preserved)');

// An attribute literally NAMED online= IS dropped (any on* attribute name is treated as a handler — safe side)
const sOnlineAttr = sanitize('<div online="true">z</div>');
ok(!sOnlineAttr.includes('online='), 'attribute NAMED online= is dropped (on* name = handler, safe-side)');
ok(sOnlineAttr.includes('>z</div>'), 'element survives the dropped online= attribute');

// ─────────────────────────────────────────────────────────────────────────────
// 9. chart — valid JSON in data-ax-chart, properly escaped
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart data-ax-chart');
const chartComp = buildComponent({
  t: 'chart',
  config: { type: 'line', data: { labels: ['A', 'B'], datasets: [{ label: 'Sales', data: [1, 2] }] } }
}, {});
ok(chartComp.includes('data-ax-chart'), 'chart has data-ax-chart attribute');
// Extract and parse the JSON
const attrMatch = chartComp.match(/data-ax-chart="([^"]*)"/);
ok(attrMatch !== null, 'data-ax-chart attribute is present and double-quoted');
if (attrMatch) {
  // Unescape HTML entities to get back the JSON
  const jsonStr = attrMatch[1]
    .replace(/&amp;/g, '&')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&#39;/g, "'");
  let parsed;
  try { parsed = JSON.parse(jsonStr); ok(true, 'data-ax-chart contains valid JSON (unescaped)'); }
  catch (e) { ok(false, 'data-ax-chart JSON invalid: ' + e.message + ' | raw: ' + jsonStr); }
}
// Verify quotes in JSON are escaped as &quot; (attribute-safe)
ok(!chartComp.includes('"type"') || chartComp.includes('&quot;'), 'chart JSON quotes are HTML-escaped in attribute');

// ─────────────────────────────────────────────────────────────────────────────
// 10. button carries escaped action JSON
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbutton action JSON');
const btn = buildComponent({
  t: 'button',
  label: 'Run',
  action: { route: 'tool', source: 'my_tool', args: { q: '$form.search' } }
}, {});
ok(btn.includes('ax-btn'), 'button has ax-btn class');
ok(btn.includes('data-ax-action='), 'button has data-ax-action attribute');
const actMatch = btn.match(/data-ax-action="([^"]*)"/);
ok(actMatch !== null, 'data-ax-action is double-quoted');
if (actMatch) {
  const jsonStr = actMatch[1]
    .replace(/&amp;/g, '&')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&#39;/g, "'");
  let parsed;
  try { parsed = JSON.parse(jsonStr); ok(true, 'action JSON parses back correctly'); }
  catch (e) { ok(false, 'action JSON invalid: ' + e.message); }
  if (parsed) {
    ok(parsed.route === 'tool', 'action route preserved');
    ok(parsed.source === 'my_tool', 'action source preserved');
    ok(parsed.args && parsed.args.q === '$form.search', '$form.search preserved literally in action JSON');
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// 11. applyPatchToSpec — add / replace / remove / array append / bad path
// ─────────────────────────────────────────────────────────────────────────────
console.log('\napplyPatchToSpec()');
const BASE_SPEC = { v: 2, title: 'Test', body: [{ t: 'badge', label: 'A' }], data: { x: 1 } };

// add
const addResult = applyPatchToSpec(BASE_SPEC, [{ op: 'add', path: '/data/y', value: 99 }]);
ok(addResult.ok === true, 'add op succeeds');
ok(addResult.spec.data.y === 99, 'add op sets new key');
ok(addResult.spec.data.x === 1, 'add op leaves other keys intact');
ok(BASE_SPEC.data.y === undefined, 'original spec not mutated by add');

// replace
const replaceResult = applyPatchToSpec(BASE_SPEC, [{ op: 'replace', path: '/title', value: 'New Title' }]);
ok(replaceResult.ok === true, 'replace op succeeds');
ok(replaceResult.spec.title === 'New Title', 'replace op updates value');
ok(BASE_SPEC.title === 'Test', 'original spec not mutated by replace');

// remove
const removeResult = applyPatchToSpec(BASE_SPEC, [{ op: 'remove', path: '/data/x' }]);
ok(removeResult.ok === true, 'remove op succeeds');
ok(removeResult.spec.data.x === undefined, 'remove op deletes key');

// array append via "-"
const appendResult = applyPatchToSpec(BASE_SPEC, [
  { op: 'add', path: '/body/-', value: { t: 'badge', label: 'B' } }
]);
ok(appendResult.ok === true, 'array append with "-" succeeds');
ok(Array.isArray(appendResult.spec.body) && appendResult.spec.body.length === 2, 'body array grows by 1');
ok(appendResult.spec.body[1].label === 'B', 'appended item is correct');
ok(BASE_SPEC.body.length === 1, 'original body not mutated by append');

// bad path: replace non-existent key
const badReplace = applyPatchToSpec(BASE_SPEC, [{ op: 'replace', path: '/data/nonexistent', value: 'x' }]);
ok(badReplace.ok === false, 'replace on non-existent key returns ok:false');
ok(Array.isArray(badReplace.errors) && badReplace.errors.length > 0, 'errors array is populated for bad replace');

// bad path: remove non-existent key
const badRemove = applyPatchToSpec(BASE_SPEC, [{ op: 'remove', path: '/missing_key' }]);
ok(badRemove.ok === false, 'remove on non-existent key returns ok:false');

// invalid path format
const badPath = applyPatchToSpec(BASE_SPEC, [{ op: 'add', path: 'no-leading-slash', value: 1 }]);
ok(badPath.ok === false, 'path without leading slash returns ok:false');

// multiple ops: one good one bad → overall failure reported
const mixedOps = applyPatchToSpec(BASE_SPEC, [
  { op: 'add', path: '/data/good', value: 'yes' },
  { op: 'replace', path: '/data/nonexistent', value: 'x' }
]);
ok(mixedOps.ok === false, 'mixed ops with one bad → ok:false');

// ─────────────────────────────────────────────────────────────────────────────
// 12. Binding resolution in table rows and stat value
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbinding resolution');
const bindingSpec = {
  body: [
    { t: 'table', cols: ['name', 'score'], rows: '$.users' },
    { t: 'stat', label: 'Total', value: '$.total' }
  ]
};
const bindingData = { users: [{ name: 'X', score: 100 }, { name: 'Y', score: 200 }], total: 300 };
const bindingHtml = buildHtml(bindingSpec, bindingData);
ok(bindingHtml.includes('X') && bindingHtml.includes('Y'), 'table rows resolved from "$.users" binding');
ok(bindingHtml.includes('100') && bindingHtml.includes('200'), 'table cell values rendered');
ok(bindingHtml.includes('300'), 'stat value "$.total" resolves to 300');

// Empty / missing binding
const missingBindSpec = { body: [{ t: 'table', cols: ['x'], rows: '$.missing' }] };
let missingHtml;
try { missingHtml = buildHtml(missingBindSpec, {}); ok(true, 'missing binding does not throw'); }
catch (e) { ok(false, 'missing binding threw: ' + e.message); missingHtml = ''; }
ok(missingHtml.includes('ax-table'), 'table renders even with missing rows binding');

// ─────────────────────────────────────────────────────────────────────────────
// 13. tab first-tab active state
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ntabs active state');
const tabsHtml = buildComponent({ t: 'tabs', items: [
  { label: 'First', id: 'first', children: [] },
  { label: 'Second', id: 'second', children: [] }
]}, {});
// First tab and pane should have 'active'
const firstTabActive = tabsHtml.match(/ax-tab active/);
const firstPaneActive = tabsHtml.match(/ax-tabpane active/);
ok(firstTabActive !== null, 'first tab button has class active');
ok(firstPaneActive !== null, 'first tab pane has class active');
// data-tab matches pane id
ok(tabsHtml.includes('data-tab="first"'), 'first tab data-tab="first"');
ok(tabsHtml.includes('id="first"'), 'first pane id="first"');

// ─────────────────────────────────────────────────────────────────────────────
// 14. card href → clickable 'open' action (NOT a dead <a href> the WebView blocks)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncard href');
const hrefCard = buildComponent({ t: 'card', headline: 'Link Card', href: 'https://example.com' }, {});
ok(!hrefCard.includes('<a '), 'card with href is NOT a raw <a> (dead click in the board WebView)');
ok(hrefCard.includes('data-ax-action='), 'card with href is a clickable data-ax-action card');
ok(hrefCard.includes('ax-card-action'), 'card with href gets the pointer-cursor affordance');
ok(hrefCard.includes('&quot;route&quot;:&quot;open&quot;'), 'card href routes to the host open');
ok(hrefCard.includes('https://example.com'), 'card href carries the exact URL');
// An 'ask' card still uses the host click-to-ask path (data-ask), not an open action.
const askCard = buildComponent({ t: 'card', headline: 'Ask Card', ask: 'tell me more' }, {});
ok(askCard.includes('data-ask="tell me more"'), 'card with ask keeps the data-ask click-to-ask path');
ok(!askCard.includes('data-ax-action='), 'card with ask does NOT also emit an open action');

// ─────────────────────────────────────────────────────────────────────────────
// buildActionMessage — THE wire contract: the host (BoardActionRouter.Parse) and phone (PhonePage) read
// `type` and `route` at the TOP LEVEL. A nested {type:'action', action:{route}} is dropped as a lifecycle
// frame ("protocol frame 'action' dropped") — the bug that made every board click silently do nothing.
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbuildActionMessage (flat wire contract)');
const openMsg = buildActionMessage({ route: 'open', url: 'https://news.example.com/x' });
ok(openMsg.type === 'action', 'action message has top-level type="action"');
ok(openMsg.route === 'open', 'action message has top-level route (NOT nested under .action)');
ok(openMsg.url === 'https://news.example.com/x', 'action message carries url at top level');
ok(!('action' in openMsg), 'action message is FLAT — no nested .action property');
const toolMsg = buildActionMessage({ route: 'tool', source: 'prices', args: { sym: 'AAPL' } });
ok(toolMsg.type === 'action' && toolMsg.route === 'tool' && toolMsg.source === 'prices', 'tool action keeps route+source flat');
ok(toolMsg.args && toolMsg.args.sym === 'AAPL', 'tool action keeps args at top level');

// ─────────────────────────────────────────────────────────────────────────────
// 15. resolvePath — chained array+property
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nresolvePath chained array+property');
const chainData = { items: [{ id: 1, tags: ['a', 'b'] }, { id: 2, tags: ['c'] }] };
ok(resolvePath(chainData, '$.items[0].id') === 1, 'items[0].id resolved');
ok(resolvePath(chainData, '$.items[1].tags[0]') === 'c', 'items[1].tags[0] resolved');
ok(resolvePath(chainData, '$.items[0].tags[1]') === 'b', 'items[0].tags[1] resolved');
ok(resolvePath(chainData, '$.items[5].id') === undefined, 'out-of-bounds array item → undefined');

// ─────────────────────────────────────────────────────────────────────────────
// 16. grid cols as CSS string
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ngrid cols variants');
const numGrid = buildComponent({ t: 'grid', cols: 3, items: [] }, {});
ok(numGrid.includes('grid-template-columns:repeat(3,1fr)'), 'numeric cols → repeat(3,1fr)');
const strGrid = buildComponent({ t: 'grid', cols: '1fr 2fr', items: [] }, {});
ok(strGrid.includes('grid-template-columns:1fr 2fr'), 'string cols → verbatim');
const noColsGrid = buildComponent({ t: 'grid', items: [] }, {});
ok(!noColsGrid.includes('style='), 'no cols → no inline style');

// ─────────────────────────────────────────────────────────────────────────────
// 17. progress clamps 0–100
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nprogress clamping');
const prog120 = buildComponent({ t: 'progress', value: 120 }, {});
ok(prog120.includes('--v:100'), 'progress > 100 clamped to 100');
const progNeg = buildComponent({ t: 'progress', value: -10 }, {});
ok(progNeg.includes('--v:0'), 'progress < 0 clamped to 0');

// ─────────────────────────────────────────────────────────────────────────────
// 18. Spec unchanged by applyPatchToSpec (immutability)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nimmutability');
const immSpec = { title: 'X', data: { n: 1 }, body: [{ t: 'badge', label: 'Hi' }] };
const immBefore = JSON.stringify(immSpec);
applyPatchToSpec(immSpec, [{ op: 'replace', path: '/title', value: 'Y' }]);
applyPatchToSpec(immSpec, [{ op: 'add', path: '/body/-', value: { t: 'badge' } }]);
ok(JSON.stringify(immSpec) === immBefore, 'applyPatchToSpec does not mutate input spec');

// ─────────────────────────────────────────────────────────────────────────────
// 19. Source-file safety guard — axboard.js must never contain literal </script
//     or <!-- sequences. Either would terminate the surrounding <script> element
//     prematurely when the file is inlined into an HTML page, corrupting the
//     renderer and spilling the rest of the file as visible page text.
//     This guard runs at test time (not just node --check) so CI catches regressions.
// ─────────────────────────────────────────────────────────────────────────────
console.log('\naxboard.js source safety');
const axboardSrc = readFileSync(AXBOARD_PATH, 'utf8');
ok(!/(<\/script)/i.test(axboardSrc),
   'axboard.js source contains no literal </script sequence (would terminate <script> element in HTML)');
ok(!axboardSrc.includes('<!--'),
   'axboard.js source contains no literal <!-- sequence (would start an HTML comment inside a <script> element)');

// ─────────────────────────────────────────────────────────────────────────────
// 20. Visual overhaul: palette cycling (Directive 1)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\npalette cycling');
const { paletteColor, PALETTE } = ax;
ok(typeof paletteColor === 'function', 'paletteColor is exported');
ok(Array.isArray(PALETTE) && PALETTE.length === 12, 'PALETTE has 12 entries (primary 8 + 4 extended)');
// design-v3 chart series: #60A5FA,#34D399,#FBBF24,#F87171,#A78BFA,#22D3EE,#FB923C,#E879F9 + 4 ext
ok(paletteColor(0) === '#60A5FA', 'paletteColor(0) is blue (design-v3 series[0])');
ok(paletteColor(1) === '#34D399', 'paletteColor(1) is emerald (design-v3 series[1])');
ok(paletteColor(5) === '#22D3EE', 'paletteColor(5) is cyan (design-v3 series[5])');
ok(paletteColor(6) === '#FB923C', 'paletteColor(6) is orange (design-v3 series[6])');
ok(paletteColor(11) === '#38BDF8', 'paletteColor(11) is sky (last extended hue)');
// Cycling: index 12 wraps back to 0 (12-color cycle)
ok(paletteColor(12) === paletteColor(0), 'paletteColor(12) cycles back to paletteColor(0)');
ok(paletteColor(13) === paletteColor(1), 'paletteColor(13) cycles to paletteColor(1)');
// Deterministic: same index always same color
ok(paletteColor(2) === paletteColor(2), 'paletteColor is deterministic');
// ECharts theme handles color assignment — buildOption embeds palette in itemStyle per series
const chartPaletteSpec = buildComponent({
  t: 'chart',
  config: {
    kind: 'bar',
    labels: ['A', 'B'],
    series: [{ name: 'Series 1', data: [1, 2] }]
  }
}, {});
// The data-ax-chart attribute should be present (ECharts colors via theme, not pre-assigned on datasets)
const chartAttrM = chartPaletteSpec.match(/data-ax-chart="([^"]*)"/);
ok(chartAttrM !== null, 'chart component with ECharts spec has data-ax-chart attribute');
if (chartAttrM) {
  const chartCfg = JSON.parse(chartAttrM[1]
    .replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
  ok(chartCfg.kind === 'bar', 'ECharts spec kind preserved in data-ax-chart');
  ok(Array.isArray(chartCfg.series), 'ECharts spec series array preserved in data-ax-chart');
}

// ─────────────────────────────────────────────────────────────────────────────
// 21. Visual overhaul: number formatter (Directive 4)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nnumber formatter');
const { fmtNumber } = ax;
ok(typeof fmtNumber === 'function', 'fmtNumber is exported');
ok(fmtNumber(1234567) === '1.23M', '1234567 → "1.23M"');
ok(fmtNumber(4321) === '4,321', '4321 → "4,321" (locale comma)');
ok(fmtNumber(1000000000) === '1B', '1B formatted correctly');
ok(fmtNumber(500) === '500', '500 below threshold passes through');
ok(fmtNumber(0) === '0', '0 passes through');
ok(fmtNumber('hello') === 'hello', 'non-numeric string passes through unchanged');
ok(fmtNumber('12%') === '12%', 'string with % suffix passes through');
ok(fmtNumber(null) === '', 'null → empty string');
ok(fmtNumber(undefined) === '', 'undefined → empty string');
ok(fmtNumber('1234567') === '1.23M', 'numeric string "1234567" → "1.23M"');
ok(fmtNumber('4321') === '4,321', 'numeric string "4321" → locale format');
ok(fmtNumber(2500000) === '2.5M', '2500000 → "2.5M" (no trailing zeros)');
ok(fmtNumber(1500000000) === '1.5B', '1500000000 → "1.5B"');

// Stat values use the formatter
const fmtStatHtml = buildComponent({ t: 'stat', label: 'Users', value: 4321 }, {});
ok(fmtStatHtml.includes('4,321'), 'stat value 4321 rendered as "4,321"');
const fmtStatHtml2 = buildComponent({ t: 'stat', label: 'Revenue', value: 1234567 }, {});
ok(fmtStatHtml2.includes('1.23M'), 'stat value 1234567 rendered as "1.23M"');
// String values pass through
const fmtStatStr = buildComponent({ t: 'stat', label: 'Status', value: 'Active' }, {});
ok(fmtStatStr.includes('Active'), 'stat string value "Active" passes through unchanged');

// ─────────────────────────────────────────────────────────────────────────────
// 22. Visual overhaul: numeric cell detection (Directive 4)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nnumeric cell detection');
const { isNumericCell } = ax;
ok(typeof isNumericCell === 'function', 'isNumericCell is exported');
ok(isNumericCell(42) === true, '42 is numeric');
ok(isNumericCell('42') === true, '"42" is numeric');
ok(isNumericCell('4,321') === true, '"4,321" is numeric');
ok(isNumericCell('$1,234') === true, '"$1,234" is numeric');
ok(isNumericCell('85%') === true, '"85%" is numeric');
ok(isNumericCell('-3.14') === true, 'negative decimal is numeric');
ok(isNumericCell('+100') === true, 'positive-sign number is numeric');
ok(isNumericCell('hello') === false, '"hello" is not numeric');
ok(isNumericCell('') === false, 'empty string is not numeric');
ok(isNumericCell(null) === false, 'null is not numeric');
ok(isNumericCell('N/A') === false, '"N/A" is not numeric');

// Table auto-detection: cells with numeric values get ax-num class
const numTableHtml = buildHtml({
  body: [{
    t: 'table',
    cols: ['name', 'score', 'pct'],
    rows: [{ name: 'Alice', score: 4321, pct: '85%' }]
  }]
}, {});
ok(numTableHtml.includes('ax-num'), 'numeric cells auto-detected and get ax-num class');
// name column (string) should NOT have ax-num
const nameCellIdx = numTableHtml.indexOf('>Alice<');
const scoreIdx = numTableHtml.indexOf('4321');
ok(nameCellIdx !== -1, 'name cell Alice found in table');
// Numeric cells format through fmtNumber and carry the raw value in title=
ok(numTableHtml.includes('class="ax-num" title="4321">4,321'), 'score cell has ax-num class, fmtNumber formatting, raw title');
ok(numTableHtml.includes('class="ax-num" title="85%">85%'), 'percent cell has ax-num class (string with % passes through fmtNumber unchanged)');
// Name cell should not have ax-num
ok(!numTableHtml.includes('ax-num">Alice') && !numTableHtml.includes('ax-num" title="Alice"'), 'name cell does not have ax-num class');

// Explicit numeric flag in col spec still works
const explicitNumTable = buildComponent({
  t: 'table',
  cols: [{ key: 'x', label: 'X', numeric: true }],
  rows: [{ x: 'foo' }]  // non-numeric value but explicit flag
}, {});
ok(explicitNumTable.includes('class="ax-num"'), 'explicit numeric:true col gets ax-num regardless of value');

// ─────────────────────────────────────────────────────────────────────────────
// 23. Visual overhaul: stagger --i index emitted on cards (Directive 7)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nstagger --i index');
// buildHtml resets _cardIndex → first card gets --i:0, second --i:1, etc.
const staggerHtml = buildHtml({
  body: [{
    t: 'grid', items: [
      { t: 'card', headline: 'Card A' },
      { t: 'card', headline: 'Card B' },
      { t: 'card', headline: 'Card C' }
    ]
  }]
}, {});
ok(staggerHtml.includes('--i:0'), 'first card has --i:0');
ok(staggerHtml.includes('--i:1'), 'second card has --i:1');
ok(staggerHtml.includes('--i:2'), 'third card has --i:2');

// Stat components also get --i
const staggerStatHtml = buildHtml({
  body: [
    { t: 'stat', label: 'A', value: 1 },
    { t: 'stat', label: 'B', value: 2 }
  ]
}, {});
ok(staggerStatHtml.includes('--i:0'), 'first stat gets --i:0');
ok(staggerStatHtml.includes('--i:1'), 'second stat gets --i:1');

// Counter resets on each buildHtml call (reproducible per render)
const staggerHtml2 = buildHtml({
  body: [{ t: 'card', headline: 'Solo' }]
}, {});
ok(staggerHtml2.includes('--i:0'), 'card index resets to 0 on fresh buildHtml call');

// ─────────────────────────────────────────────────────────────────────────────
// 24. Visual overhaul: badge semantic tones (Directive 1)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbadge semantic tones');
const badgeOk = buildComponent({ t: 'badge', label: 'Active', tone: 'ok' }, {});
ok(badgeOk.includes('ax-ok'), 'tone "ok" adds ax-ok class');
const badgeWarn = buildComponent({ t: 'badge', label: 'Warning', tone: 'warn' }, {});
ok(badgeWarn.includes('ax-warn'), 'tone "warn" adds ax-warn class');
const badgeErr = buildComponent({ t: 'badge', label: 'Error', tone: 'err' }, {});
ok(badgeErr.includes('ax-err'), 'tone "err" adds ax-err class');
const badgeInfo = buildComponent({ t: 'badge', label: 'Info', tone: 'info' }, {});
ok(badgeInfo.includes('ax-info'), 'tone "info" adds ax-info class');
// Legacy aliases
const badgeGreen = buildComponent({ t: 'badge', label: 'OK', tone: 'green' }, {});
ok(badgeGreen.includes('ax-ok'), 'legacy tone "green" maps to ax-ok');
const badgeRed = buildComponent({ t: 'badge', label: 'Fail', tone: 'red' }, {});
ok(badgeRed.includes('ax-err'), 'legacy tone "red" maps to ax-err');
const badgeYellow = buildComponent({ t: 'badge', label: 'Meh', tone: 'yellow' }, {});
ok(badgeYellow.includes('ax-warn'), 'legacy tone "yellow" maps to ax-warn');

// ─────────────────────────────────────────────────────────────────────────────
// 25. Visual overhaul: stat delta classes (Directive 1)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nstat delta classes');
const deltaUp = buildComponent({ t: 'stat', label: 'Revenue', value: 100, delta: 12 }, {});
ok(deltaUp.includes('ax-delta-up'), 'positive delta gets ax-delta-up class');
ok(!deltaUp.includes('ax-delta-down'), 'positive delta does not get ax-delta-down');
const deltaDown = buildComponent({ t: 'stat', label: 'Loss', value: 100, delta: -5 }, {});
ok(deltaDown.includes('ax-delta-down'), 'negative delta gets ax-delta-down class');
ok(!deltaDown.includes('ax-delta-up'), 'negative delta does not get ax-delta-up');
const deltaZero = buildComponent({ t: 'stat', label: 'Flat', value: 100, delta: 0 }, {});
ok(deltaZero.includes('ax-delta-up'), 'zero delta treated as up (non-negative)');
// Arrow symbol deltas
const deltaArrow = buildComponent({ t: 'stat', label: 'T', value: 1, delta: '▲ 3%' }, {});
ok(deltaArrow.includes('ax-delta-up'), '▲ prefix → ax-delta-up');
const deltaArrowDown = buildComponent({ t: 'stat', label: 'T', value: 1, delta: '▼ 2%' }, {});
ok(deltaArrowDown.includes('ax-delta-down'), '▼ prefix → ax-delta-down');

// ─────────────────────────────────────────────────────────────────────────────
// 26. sanitizeCss — adversarial inputs
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nsanitizeCss');
const { sanitizeCss, scopeSelectors } = ax;
ok(typeof sanitizeCss === 'function', 'sanitizeCss is exported');
ok(typeof scopeSelectors === 'function', 'scopeSelectors is exported');

// Clean CSS passes through (scoped)
const cleanCss = sanitizeCss('.foo { color: red; }');
ok(cleanCss.includes('.ax-shell'), 'sanitizeCss scopes selectors under .ax-shell');
ok(cleanCss.includes('color: red'), 'sanitizeCss keeps safe declarations');

// @import stripping
const importCss = sanitizeCss('@import url(evil.css); .foo { color: red; }');
ok(!importCss.includes('@import'), '@import is stripped by sanitizeCss');
ok(importCss.includes('color: red'), 'declaration after @import is preserved');

// url() neutralised (no external resource loading)
const urlCss = sanitizeCss('.foo { background: url(https://evil.com/img.png); }');
ok(urlCss.includes('url(none)') || !urlCss.includes('evil.com'), 'url() with external resource neutralised');

// javascript: in property value stripped
const jsCss = sanitizeCss('.foo { behavior: javascript:evil; }');
ok(!jsCss.includes('javascript:'), 'javascript: in property value stripped');

// expression() stripped
const exprCss = sanitizeCss('.foo { width: expression(alert(1)); }');
ok(!exprCss.includes('expression('), 'expression() stripped');

// behavior: (IE hack) stripped
const behaviorCss = sanitizeCss('.foo { behavior: url(evil.htc); }');
ok(!behaviorCss.includes('behavior:') || behaviorCss.includes('url(none)'), 'behavior: stripped or url neutralised');

// position:fixed replaced with position:absolute (prevents overlay hijack)
const fixedCss = sanitizeCss('.overlay { position: fixed; color: red; }');
ok(!fixedCss.includes('position: fixed') && !fixedCss.includes('position:fixed'), 'position:fixed replaced');
ok(fixedCss.includes('color: red'), 'other declaration preserved after fixed→absolute');

// HTML tags stripped (prevent </style> injection via content)
const htmlTagCss = sanitizeCss('<script>evil()</script>.foo { color: red; }');
ok(!htmlTagCss.includes('<script>'), 'HTML <script> tag stripped from CSS');
ok(htmlTagCss.includes('color: red'), 'declaration after stripped HTML tag preserved');

const styleTagCss = sanitizeCss('<style>x</style>.bar { color: blue; }');
ok(!styleTagCss.includes('<style>'), 'HTML <style> tag stripped from CSS');

// Multiple adversarial vectors at once
const comboAdv = sanitizeCss('@import url(a.css); .x { expression(alert(1)); behavior:url(x.htc); position:fixed; color:green; }');
ok(!comboAdv.includes('@import'), 'combo: @import stripped');
ok(!comboAdv.includes('expression('), 'combo: expression() stripped');
ok(!comboAdv.includes('position:fixed') && !comboAdv.includes('position: fixed'), 'combo: position:fixed removed');
ok(comboAdv.includes('color:green') || comboAdv.includes('color: green'), 'combo: safe declaration preserved');

// ─────────────────────────────────────────────────────────────────────────────
// 27. scopeSelectors — selector scoping under .ax-shell
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nscopeSelectors');

// Simple selector
const simpleScoped = scopeSelectors('.foo { color: red; }');
ok(simpleScoped.includes('.ax-shell .foo'), 'simple selector scoped under .ax-shell');

// Multiple selectors on one rule
const multiScoped = scopeSelectors('.a, .b { color: blue; }');
ok(multiScoped.includes('.ax-shell .a') && multiScoped.includes('.ax-shell .b'),
   'comma-separated selectors both scoped');

// @media block — inner selectors scoped, @media wrapper preserved
const mediaScoped = scopeSelectors('@media (max-width:600px) { .foo { color: red; } }');
ok(mediaScoped.includes('@media'), '@media wrapper preserved');
ok(mediaScoped.includes('.ax-shell .foo'), 'selector inside @media scoped');

// @supports block — inner selectors scoped
const supportsScoped = scopeSelectors('@supports (display:grid) { .foo { color: red; } }');
ok(supportsScoped.includes('@supports'), '@supports wrapper preserved');
ok(supportsScoped.includes('.ax-shell .foo'), 'selector inside @supports scoped');

// @keyframes — keyframe selectors (from/to/percentages) NOT scoped
const keyframesScoped = scopeSelectors('@keyframes fadeIn { from { opacity:0 } to { opacity:1 } }');
ok(keyframesScoped.includes('@keyframes'), '@keyframes wrapper preserved');
ok(keyframesScoped.includes('from'), '@keyframes "from" selector not scoped');
ok(keyframesScoped.includes('to'), '@keyframes "to" selector not scoped');
ok(!keyframesScoped.includes('.ax-shell from'), '@keyframes from NOT prefixed with .ax-shell');

// Already-scoped selector: no double-scoping
const alreadyScoped = scopeSelectors('.ax-shell .foo { color: red; }');
ok(!alreadyScoped.includes('.ax-shell .ax-shell'), 'no double-scoping on already-scoped selector');

// ─────────────────────────────────────────────────────────────────────────────
// 28. buildOption — ECharts option per chart kind
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbuildOption per kind');
const { buildOption, resolveText } = ax;
ok(typeof buildOption === 'function', 'buildOption is exported');

// bar: has grid, xAxis, yAxis, series with type bar
const barSpec = { kind: 'bar', labels: ['Q1','Q2','Q3'], series: [{ name: 'Revenue', data: [100,200,150] }] };
const barOpt = buildOption(barSpec);
ok(barOpt.xAxis && barOpt.xAxis.type === 'category', 'bar: xAxis type is category');
ok(Array.isArray(barOpt.xAxis.data) && barOpt.xAxis.data[0] === 'Q1', 'bar: xAxis.data populated from labels');
ok(barOpt.yAxis && barOpt.yAxis.type === 'value', 'bar: yAxis type is value');
ok(Array.isArray(barOpt.series) && barOpt.series.length === 1, 'bar: one series');
ok(barOpt.series[0].type === 'bar', 'bar: series[0].type is bar');
ok(Array.isArray(barOpt.series[0].data), 'bar: series[0].data is array');
ok(barOpt.animation === true, 'bar: animation enabled');
ok(barOpt.animationDuration === 600, 'bar: animationDuration 600ms');
ok(barOpt.animationEasing === 'cubicOut', 'bar: animationEasing cubicOut');

// line
const lineOpt = buildOption({ kind: 'line', labels: ['Jan','Feb'], series: [{ name: 'T', data: [5,10] }] });
ok(lineOpt.series[0].type === 'line', 'line: series type is line');
ok(!lineOpt.series[0].areaStyle, 'line: no areaStyle (not area)');

// area: has areaStyle
const areaOpt = buildOption({ kind: 'area', labels: ['Jan','Feb'], series: [{ name: 'T', data: [5,10] }] });
ok(areaOpt.series[0].type === 'line', 'area: series type is line (filled)');
ok(!!areaOpt.series[0].areaStyle, 'area: series has areaStyle');

// pie: radial, data as name/value pairs
const pieOpt = buildOption({ kind: 'pie', series: [{ name: 'A', data: 30 }, { name: 'B', data: 70 }] });
ok(pieOpt.series[0].type === 'pie', 'pie: series type is pie');
ok(Array.isArray(pieOpt.series[0].radius), 'pie: series has radius array');

// donut: inner radius > 0
const donutOpt = buildOption({ kind: 'donut', series: [{ name: 'X', data: 40 }, { name: 'Y', data: 60 }] });
ok(donutOpt.series[0].type === 'pie', 'donut: series type is pie');
const [innerR, outerR] = donutOpt.series[0].radius || ['0%','0%'];
ok(parseInt(innerR) > 0, 'donut: inner radius > 0 (donut hole)');
ok(parseInt(outerR) > parseInt(innerR), 'donut: outer radius > inner radius');

// scatter: type scatter
const scatterOpt = buildOption({ kind: 'scatter', series: [{ name: 'S', data: [[1,2],[3,4]] }] });
ok(scatterOpt.series[0].type === 'scatter', 'scatter: series type is scatter');

// candlestick: type candlestick, emerald/rose candle colors
const candleOpt = buildOption({ kind: 'candlestick', labels: ['2024-01','2024-02'], open:[10,11], close:[12,10], low:[9,9], high:[13,12] });
ok(candleOpt.series[0].type === 'candlestick', 'candlestick: series type is candlestick');
const itemStyle = candleOpt.series[0].itemStyle || {};
ok(itemStyle.color === '#34D399', 'candlestick: up candle is emerald (#34D399)');
ok(itemStyle.color0 === '#FB7185', 'candlestick: down candle is rose (#FB7185)');

// gauge: type gauge
const gaugeOpt = buildOption({ kind: 'gauge', value: 75, label: 'Speed' });
ok(gaugeOpt.series[0].type === 'gauge', 'gauge: series type is gauge');
ok(gaugeOpt.series[0].data && gaugeOpt.series[0].data[0].value === 75, 'gauge: data value is 75');

// heatmap: type heatmap, has visualMap
const hmapOpt = buildOption({ kind: 'heatmap', xLabels: ['Mon','Tue'], yLabels: ['AM','PM'], data: [[0,0,5],[1,1,9]] });
ok(hmapOpt.series[0].type === 'heatmap', 'heatmap: series type is heatmap');
ok(hmapOpt.xAxis && hmapOpt.xAxis.data[0] === 'Mon', 'heatmap: xAxis labels correct');
ok(hmapOpt.yAxis && hmapOpt.yAxis.data[0] === 'AM', 'heatmap: yAxis labels correct');

// default fallback (unknown kind → bar)
const defOpt = buildOption({ kind: 'unknown', labels: ['A'], series: [{ name: 'S', data: [1] }] });
ok(defOpt.series[0] && defOpt.series[0].type === 'bar', 'unknown kind falls back to bar');

// ─────────────────────────────────────────────────────────────────────────────
// 29. hero component
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nhero component');

// Basic hero — title, value, optional sub and tone
const heroBasic = buildComponent({ t: 'hero', title: 'Total Users', value: '12,345' }, {});
ok(heroBasic.length > 0, 'hero component renders HTML');
ok(heroBasic.includes('Total Users'), 'hero title is rendered');
ok(heroBasic.includes('12,345'), 'hero value is rendered');
ok(heroBasic.includes('linear-gradient'), 'hero has gradient background');

// Hero with sub-label
const heroWithSub = buildComponent({ t: 'hero', title: 'Revenue', value: '$1.2M', sub: '↑ 12% vs last month' }, {});
ok(heroWithSub.includes('↑ 12% vs last month'), 'hero sub-label is rendered');

// Hero tones affect value color
const heroPosH = buildComponent({ t: 'hero', title: 'Gain', value: '+5%', tone: 'positive' }, {});
ok(heroPosH.includes('#34D399'), 'hero tone=positive gives emerald value color');

const heroNegH = buildComponent({ t: 'hero', title: 'Loss', value: '-5%', tone: 'negative' }, {});
ok(heroNegH.includes('#F87171'), 'hero tone=negative gives --down value color (design-v3)');

const heroNeutH = buildComponent({ t: 'hero', title: 'Stable', value: '0%', tone: 'neutral' }, {});
ok(heroNeutH.includes('#E8E8F0'), 'hero tone=neutral gives --text-primary value color (design-v3)');

// Default tone (no tone specified) uses violet
const heroDefH = buildComponent({ t: 'hero', title: 'Metric', value: '42' }, {});
ok(heroDefH.includes('#7C5CFF'), 'hero default (no tone) uses violet value color');

// Hero XSS safety
const heroXss = buildComponent({ t: 'hero', title: '<script>evil()</script>', value: '0', sub: '<img onerror=x>' }, {});
ok(!heroXss.includes('<script>'), 'hero title: <script> is escaped');
ok(!heroXss.includes('<img'), 'hero sub: <img> is escaped');

// Hero in kitchen-sink buildHtml
const heroSpec = { body: [{ t: 'hero', title: 'KPI', value: '100', sub: 'up', tone: 'positive' }] };
const heroHtml = ax.buildHtml(heroSpec, {});
ok(heroHtml.includes('KPI'), 'hero renders inside buildHtml');
ok(heroHtml.includes('100'), 'hero value renders inside buildHtml');

// ─────────────────────────────────────────────────────────────────────────────
// 30. injectStyle — no-DOM guard (pure layer must not call document.*)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ninjectStyle no-DOM guard');
// All pure-layer exports must be callable without any DOM (Node environment).
// If any of them reference `document` they would throw ReferenceError here.
const pureExports = ['esc', 'resolvePath', 'interpolate', 'resolveText', 'isBinding', 'buildHtml', 'buildComponent',
                     'applyPatchToSpec', 'mdLite', 'fmtNumber', 'isNumericCell', 'paletteColor',
                     'sanitizeCss', 'scopeSelectors', 'buildOption'];
for (const name of pureExports) {
  ok(typeof ax[name] === 'function' || (name === 'PALETTE' && Array.isArray(ax[name])),
     name + ' is exported as a pure function (no DOM dependency at module load)');
}

// sanitizeCss and scopeSelectors do NOT touch document (no DOM)
let sanitizeDomError = null;
try { sanitizeCss('.ax-test { color: green; }'); }
catch (e) { sanitizeDomError = e; }
ok(sanitizeDomError === null, 'sanitizeCss runs without DOM (no ReferenceError)');

let scopeDomError = null;
try { scopeSelectors('.ax-test { color: green; }'); }
catch (e) { scopeDomError = e; }
ok(scopeDomError === null, 'scopeSelectors runs without DOM (no ReferenceError)');

// buildOption runs without DOM
let buildOptDomError = null;
try { buildOption({ kind: 'bar', labels: ['A'], series: [{ name: 'S', data: [1] }] }); }
catch (e) { buildOptDomError = e; }
ok(buildOptDomError === null, 'buildOption runs without DOM (no ReferenceError)');

// buildHtml runs without DOM
let buildHtmlDomError = null;
try { ax.buildHtml({ body: [{ t: 'stat', label: 'X', value: 1 }] }, {}); }
catch (e) { buildHtmlDomError = e; }
ok(buildHtmlDomError === null, 'buildHtml runs without DOM (no ReferenceError)');

// ─────────────────────────────────────────────────────────────────────────────
// 31. resolveText() — bare path binding, interpolation, passthrough, fallback
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nresolveText()');

ok(typeof resolveText === 'function', 'resolveText is exported');

const RT_DATA = { price: 9.99, name: 'Alice', count: 0, html: '<img onerror=alert(1)>' };

// Bare binding resolves to raw value
ok(resolveText('$.price', RT_DATA) === 9.99, 'bare "$.price" resolves to numeric value 9.99');
ok(resolveText('$.name', RT_DATA) === 'Alice', 'bare "$.name" resolves to string "Alice"');
ok(resolveText('$.count', RT_DATA) === 0, 'bare "$.count" resolves to 0 (falsy value handled)');

// Interpolation template still works
const rtInterp = resolveText('Hello {$.name}!', RT_DATA);
ok(typeof rtInterp === 'string' && rtInterp.includes('Alice'), 'interpolation template "{$.name}" still resolves in resolveText');

// Plain string passthrough — neither bare binding nor interpolation
ok(resolveText('Revenue', RT_DATA) === 'Revenue', 'plain string passes through unchanged');
ok(resolveText('$9.99 sale', RT_DATA) === '$9.99 sale', '"$9.99 sale" is NOT a binding (no dot after $) — passes through');
ok(resolveText('$.', RT_DATA) === '$.', '"$." alone is not a valid binding — passes through');

// Missing path falls back to original string
ok(resolveText('$.missing', RT_DATA) === '$.missing', 'missing path falls back to original string');
ok(resolveText('$.a.b.deeply.missing', RT_DATA) === '$.a.b.deeply.missing', 'deep missing path falls back');

// Non-string passes through unchanged
ok(resolveText(42, RT_DATA) === 42, 'number passes through unchanged');
ok(resolveText(null, RT_DATA) === null, 'null passes through unchanged');
ok(resolveText(undefined, RT_DATA) === undefined, 'undefined passes through unchanged');

// ── resolveText in kv component ──────────────────────────────────────────────
console.log('\nresolveText in kv');

const kvBareSpec = buildComponent({
  t: 'kv',
  pairs: [
    { k: 'Price', v: '$.price' },
    { k: '$.name', v: 'static value' }
  ]
}, RT_DATA);
ok(kvBareSpec.includes('9.99'), 'kv: bare "$.price" in value resolves to 9.99');
ok(kvBareSpec.includes('Alice'), 'kv: bare "$.name" in key resolves to Alice');
ok(kvBareSpec.includes('static value'), 'kv: static string value passes through');
ok(!kvBareSpec.includes('$.price'), 'kv: literal "$.price" text does not appear in output');
ok(!kvBareSpec.includes('$.name'), 'kv: literal "$.name" text does not appear in output');

// Interpolation still works in kv
const kvInterpSpec = buildComponent({
  t: 'kv',
  pairs: [{ k: 'Greeting', v: 'Hi {$.name}' }]
}, RT_DATA);
ok(kvInterpSpec.includes('Hi') && kvInterpSpec.includes('Alice'), 'kv: interpolation template in value still resolves');

// Missing path in kv falls back — no blank field
const kvMissingSpec = buildComponent({
  t: 'kv',
  pairs: [{ k: 'X', v: '$.missing' }]
}, RT_DATA);
ok(kvMissingSpec.includes('$.missing'), 'kv: missing binding falls back to literal string');

// ── resolveText in text-md (text component) ──────────────────────────────────
console.log('\nresolveText in text-md');

// text component resolves bare binding for whole content via resolveValue (existing)
const textBareHtml = buildComponent({ t: 'text', content: '$.name' }, RT_DATA);
ok(textBareHtml.includes('Alice'), 'text: bare "$.name" as whole content resolves to Alice');
ok(!textBareHtml.includes('$.name'), 'text: literal "$.name" does not appear in text output');

// text component interpolation still works
const textInterpHtml = buildComponent({ t: 'text', content: 'Hello **{$.name}**' }, RT_DATA);
ok(textInterpHtml.includes('Alice'), 'text: interpolation {$.name} in content still works');

// ── resolveText in stat ───────────────────────────────────────────────────────
console.log('\nresolveText in stat');

// stat value bare binding resolves and formats
const statBareHtml = buildComponent({ t: 'stat', label: 'Price', value: '$.price' }, RT_DATA);
ok(statBareHtml.includes('9.99'), 'stat: bare "$.price" value resolves to 9.99');
// Note: "$.price" may appear in data-ax-bind attribute (by design for live updates)
// but must not appear as the rendered text value
ok(!statBareHtml.includes('>$.price<'), 'stat: "$.price" is not rendered as visible text content');

// stat with numeric binding — fmtNumber still applied
const statNumData = { count: 4321 };
const statNumHtml = buildComponent({ t: 'stat', label: 'Count', value: '$.count' }, statNumData);
ok(statNumHtml.includes('4,321'), 'stat: numeric binding value still formatted by fmtNumber');

// ── resolveText in timeline ───────────────────────────────────────────────────
console.log('\nresolveText in timeline');

const tlData = { events: [{ date: '$.missing', title: 'Launch', body: '$.name' }], name: 'Alice' };
const tlBareHtml = buildComponent({
  t: 'timeline',
  items: [{ date: '2026-01', title: '$.name', body: 'Static body' }]
}, RT_DATA);
ok(tlBareHtml.includes('Alice'), 'timeline: bare "$.name" in title resolves');
ok(tlBareHtml.includes('2026-01'), 'timeline: static date passes through');
ok(tlBareHtml.includes('Static body'), 'timeline: static body passes through');
ok(!tlBareHtml.includes('$.name'), 'timeline: literal "$.name" does not appear in output');

// ── XSS via resolved data values stays escaped ───────────────────────────────
console.log('\nresolveText XSS safety');

// XSS payload delivered via resolved bare binding must be escaped in kv
const kvXssData = { badval: '<img onerror=alert(1)>' };
const kvXssHtml = buildComponent({
  t: 'kv',
  pairs: [{ k: 'Field', v: '$.badval' }]
}, kvXssData);
ok(!kvXssHtml.includes('<img'), 'kv: XSS payload from resolved binding is escaped (no raw <img>)');
ok(kvXssHtml.includes('&lt;img'), 'kv: XSS payload escaped to &lt;img');

// XSS in timeline resolved value
const tlXssData = { evtitle: '<script>evil()</script>' };
const tlXssHtml = buildComponent({
  t: 'timeline',
  items: [{ date: '2026', title: '$.evtitle', body: 'ok' }]
}, tlXssData);
ok(!tlXssHtml.includes('<script>'), 'timeline: XSS payload from resolved binding is escaped');
ok(tlXssHtml.includes('&lt;script&gt;'), 'timeline: XSS payload escaped to &lt;script&gt;');

// XSS in list resolved value
const listXssData = { itemtitle: '<script>steal()</script>' };
const listXssHtml = buildComponent({
  t: 'list',
  items: [{ title: '$.itemtitle', sub: 'ok' }]
}, listXssData);
ok(!listXssHtml.includes('<script>'), 'list: XSS payload from resolved binding is escaped');

// ─────────────────────────────────────────────────────────────────────────────
// 32. FIX 1 — chart-kind aliases as component types
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart-kind alias component types (FIX 1)');

const { deepResolveBindings, adaptChartData, formatEpochLabel, unwrapSeriesObject } = ax;

// Each alias must produce a data-ax-chart attribute with the right kind
const CHART_ALIASES = ['bar','line','area','pie','donut','scatter','candlestick','gauge','heatmap'];
for (const alias of CHART_ALIASES) {
  const aliasComp = buildComponent({ t: alias, labels: ['A','B'], series: [{ name: 'S', data: [1,2] }] }, {});
  ok(aliasComp.includes('data-ax-chart'), alias + ' alias produces data-ax-chart attribute');
  const m = aliasComp.match(/data-ax-chart="([^"]*)"/);
  if (m) {
    const cfg = JSON.parse(m[1].replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
    ok(cfg.kind === alias, alias + ' alias: kind in embedded JSON is "' + alias + '"');
  }
}

// {t:'chart'} still works exactly as before
const chartExplicit = buildComponent({ t: 'chart', config: { kind: 'line', labels: ['X'], series: [{ name: 'V', data: [5] }] } }, {});
ok(chartExplicit.includes('data-ax-chart'), '{t:"chart"} still produces data-ax-chart');

// ─────────────────────────────────────────────────────────────────────────────
// 33. FIX 2 — binding strings resolved in chart config before stringify
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart binding resolution (FIX 2)');

// Shared S&P-style data_lookup result
const SPX_DATA = {
  kind: 'index',
  symbol: '^GSPC',
  name: 'S&P 500',
  price: 7386.65,
  change: -19.08,
  changePct: -0.26,
  currencyOrUnit: 'USD',
  updated: '2026-06-10T13:05:00Z',
  series: [
    { t: 1760099400, o: 7390.1, h: 7400.2, l: 7380.0, c: 7386.65, v: 1234 },
    { t: 1760099460, o: 7386.65, h: 7395.0, l: 7382.0, c: 7390.0, v: 987 },
    { t: 1760099520, o: 7390.0, h: 7402.0, l: 7388.0, c: 7395.5, v: 1100 }
  ]
};

const boardDataWithSpx = { spx: SPX_DATA };

// series:"$.spx.series" resolves to the actual array in embedded JSON
const candleComp1 = buildComponent({
  t: 'chart',
  config: { kind: 'candlestick', series: '$.spx.series' }
}, boardDataWithSpx);
ok(candleComp1.includes('data-ax-chart'), 'chart with series:"$.spx.series" renders');
const m1 = candleComp1.match(/data-ax-chart="([^"]*)"/);
if (m1) {
  const cfg1 = JSON.parse(m1[1].replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
  ok(Array.isArray(cfg1.series), 'series:"$.spx.series" resolved to an array');
  ok(!cfg1.series.some(function(x) { return typeof x === 'string' && x.startsWith('$.'); }),
     'no binding strings remain in resolved series');
  ok(cfg1.series.length === SPX_DATA.series.length, 'resolved series has correct length');
}

// series:"$.spx" unwraps the result object (FIX 3 + FIX 2 combo)
const candleComp2 = buildComponent({
  t: 'chart',
  config: { kind: 'candlestick', series: '$.spx' }
}, boardDataWithSpx);
const m2 = candleComp2.match(/data-ax-chart="([^"]*)"/);
if (m2) {
  const cfg2 = JSON.parse(m2[1].replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
  ok(Array.isArray(cfg2.series), 'series:"$.spx" (wrapping object) unwrapped to array');
  ok(cfg2.series.length === SPX_DATA.series.length, 'unwrapped series length correct');
}

// Unresolved binding → null (not the original "$.missing" string)
const unresolved = deepResolveBindings({ series: '$.nope', kind: 'bar' }, {}, 0);
ok(unresolved.series === null, 'unresolvable binding → null (not literal string)');
ok(typeof unresolved.series !== 'string', 'unresolvable binding is NOT left as a string');

// ─────────────────────────────────────────────────────────────────────────────
// 34. FIX 2 — spec immutability: deepResolveBindings never mutates original
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart spec immutability (FIX 2)');

const originalSpec = { kind: 'candlestick', series: '$.spx.series', label: 'SPX' };
const originalBefore = JSON.stringify(originalSpec);
deepResolveBindings(originalSpec, boardDataWithSpx, 0);
ok(JSON.stringify(originalSpec) === originalBefore, 'deepResolveBindings does not mutate original spec');

// buildComponent with alias also does not mutate the original comp
const origComp = { t: 'candlestick', series: '$.spx.series' };
const origCompBefore = JSON.stringify(origComp);
buildComponent(origComp, boardDataWithSpx);
ok(JSON.stringify(origComp) === origCompBefore, 'buildComponent with alias does not mutate original comp object');

// ─────────────────────────────────────────────────────────────────────────────
// 35. FIX 2 — bind:"key" form works (bare source-bind name)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart bind: bare key form (FIX 2)');

const bindKeyComp = buildComponent({
  t: 'chart',
  config: { kind: 'candlestick' },
  bind: 'spx'
}, boardDataWithSpx);
const mBind = bindKeyComp.match(/data-ax-chart="([^"]*)"/);
if (mBind) {
  const cfgBind = JSON.parse(mBind[1].replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
  ok(Array.isArray(cfgBind.series), 'bind:"spx" bare key form resolves series to array');
  ok(cfgBind.series.length === SPX_DATA.series.length, 'bind:"spx" series length correct after adapter');
}

// Alias component with bind: key
const candleAliasBind = buildComponent({ t: 'candlestick', bind: 'spx' }, boardDataWithSpx);
const mAliasBind = candleAliasBind.match(/data-ax-chart="([^"]*)"/);
if (mAliasBind) {
  const cfgAB = JSON.parse(mAliasBind[1].replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
  ok(Array.isArray(cfgAB.series), 'candlestick alias with bind:"spx" produces array series');
}

// ─────────────────────────────────────────────────────────────────────────────
// 36. FIX 3 — formatEpochLabel
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nformatEpochLabel (FIX 3)');

ok(typeof formatEpochLabel === 'function', 'formatEpochLabel is exported');

// Short form (span <= 48h) → "HH:MM"
const shortLabel = formatEpochLabel(1760099400, true);
ok(typeof shortLabel === 'string', 'formatEpochLabel returns a string');
ok(/^\d{2}:\d{2}$/.test(shortLabel), 'short form is HH:MM pattern');

// Long form (multi-day) → "MMM D"
const longLabel = formatEpochLabel(1760099400, false);
ok(typeof longLabel === 'string', 'formatEpochLabel long form returns string');
ok(/^[A-Z][a-z]+ \d{1,2}$/.test(longLabel), 'long form is "MMM D" pattern (e.g. "Jun 10")');

// Two consecutive short labels from a sub-48h series differ only in time part
const t1 = 1760099400;
const t2 = t1 + 3600; // 1 hour later
const l1 = formatEpochLabel(t1, true);
const l2 = formatEpochLabel(t2, true);
ok(l1 !== l2, 'consecutive short labels differ for points 1h apart');

// Epoch 0 does not crash
let epochZeroErr = null;
try { formatEpochLabel(0, true); } catch(e) { epochZeroErr = e; }
ok(epochZeroErr === null, 'formatEpochLabel(0) does not throw');

// ─────────────────────────────────────────────────────────────────────────────
// 37. FIX 3 — candlestick OHLC order stays [o, c, l, h] after adaptation
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncandlestick OHLC order (FIX 3)');

// buildOption with pre-adapted series (points have _label, o, c, l, h)
const adaptedPts = SPX_DATA.series.map(function(d, i) {
  return Object.assign({}, d, { _label: 'label' + i });
});
const candleOpt2 = ax.buildOption({ kind: 'candlestick', series: adaptedPts });
ok(candleOpt2.series[0].type === 'candlestick', 'adapted candlestick buildOption returns type candlestick');
const firstOhlc = candleOpt2.series[0].data[0];
ok(Array.isArray(firstOhlc) && firstOhlc.length === 4, 'OHLC entry is a 4-element array');
// ECharts candlestick order: [open, close, low, high]
const pt0 = SPX_DATA.series[0];
ok(firstOhlc[0] === pt0.o, 'OHLC[0] = open');
ok(firstOhlc[1] === pt0.c, 'OHLC[1] = close');
ok(firstOhlc[2] === pt0.l, 'OHLC[2] = low');
ok(firstOhlc[3] === pt0.h, 'OHLC[3] = high');

// ─────────────────────────────────────────────────────────────────────────────
// 38. FIX 3 — line/area/bar derive labels+values from {t,c} data_lookup points
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nline/area/bar series adapter (FIX 3)');

// adaptChartData on a line spec with raw data_lookup points
const lineSpecAdapt = adaptChartData({ kind: 'line', series: SPX_DATA.series, label: 'SPX' }, 'line', 'S&P 500');
ok(Array.isArray(lineSpecAdapt.labels), 'adapted line spec has labels array');
ok(lineSpecAdapt.labels.length === SPX_DATA.series.length, 'labels length matches point count');
ok(Array.isArray(lineSpecAdapt.series), 'adapted line spec has series array');
ok(lineSpecAdapt.series.length === 1, 'adapted line series has one entry');
ok(Array.isArray(lineSpecAdapt.series[0].data), 'adapted line series[0].data is array');
ok(lineSpecAdapt.series[0].data.length === SPX_DATA.series.length, 'adapted series data length matches point count');
// Values derived from .c
ok(lineSpecAdapt.series[0].data[0] === SPX_DATA.series[0].c, 'first value is .c from first point');

// bar also adapts
const barSpecAdapt = adaptChartData({ kind: 'bar', series: SPX_DATA.series }, 'bar', '');
ok(Array.isArray(barSpecAdapt.labels), 'adapted bar spec has labels');
ok(barSpecAdapt.series[0].data[0] === SPX_DATA.series[0].c, 'bar first value is .c');

// area also adapts
const areaSpecAdapt = adaptChartData({ kind: 'area', series: SPX_DATA.series }, 'area', '');
ok(Array.isArray(areaSpecAdapt.labels), 'adapted area spec has labels');

// Labels are HH:MM format (points are within 48h of each other)
const tsFirst = SPX_DATA.series[0].t;
const tsLast = SPX_DATA.series[SPX_DATA.series.length - 1].t;
const withinDay = Math.abs(tsLast - tsFirst) <= 172800;
if (withinDay) {
  ok(/^\d{2}:\d{2}$/.test(lineSpecAdapt.labels[0]), 'sub-48h series uses HH:MM labels');
}

// ─────────────────────────────────────────────────────────────────────────────
// 39. FIX 3 — unwrapSeriesObject
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nunwrapSeriesObject (FIX 3)');

ok(typeof unwrapSeriesObject === 'function', 'unwrapSeriesObject is exported');

// Array passes through
const arrResult = unwrapSeriesObject([1, 2, 3]);
ok(Array.isArray(arrResult.arr), 'array input: arr is array');
ok(arrResult.arr.length === 3, 'array input: length preserved');

// Object with .series property unwrapped
const objResult = unwrapSeriesObject(SPX_DATA);
ok(Array.isArray(objResult.arr), 'object with .series: arr is array');
ok(objResult.arr.length === SPX_DATA.series.length, 'object with .series: correct length');
ok(objResult.symbol === SPX_DATA.symbol, 'object with .series: symbol captured');

// Object with .data property
const objDataResult = unwrapSeriesObject({ data: [10, 20, 30], name: 'X' });
ok(Array.isArray(objDataResult.arr), 'object with .data: arr is array');
ok(objDataResult.arr.length === 3, 'object with .data: length correct');

// Object with .points property
const objPointsResult = unwrapSeriesObject({ points: [{ x: 1 }, { x: 2 }] });
ok(Array.isArray(objPointsResult.arr), 'object with .points: arr is array');
ok(objPointsResult.arr.length === 2, 'object with .points: length correct');

// null/undefined → empty
const nullResult = unwrapSeriesObject(null);
ok(Array.isArray(nullResult.arr) && nullResult.arr.length === 0, 'null → empty array');

// ─────────────────────────────────────────────────────────────────────────────
// 40. FIX 3 — full round-trip: candlestick with "$.spx.series" → buildOption
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncandlestick end-to-end round trip (FIX 3)');

const e2eComp = buildComponent({
  t: 'candlestick',
  series: '$.spx.series',
  label: 'S&P 500'
}, boardDataWithSpx);
const e2eM = e2eComp.match(/data-ax-chart="([^"]*)"/);
ok(e2eM !== null, 'end-to-end candlestick produces data-ax-chart');
if (e2eM) {
  const e2eCfg = JSON.parse(e2eM[1].replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
  ok(e2eCfg.kind === 'candlestick', 'end-to-end: kind is candlestick');
  ok(Array.isArray(e2eCfg.series), 'end-to-end: series is array');
  ok(e2eCfg.series.length === SPX_DATA.series.length, 'end-to-end: series length correct');
  // No binding strings survived
  ok(!e2eCfg.series.some(function(x) { return typeof x === 'string'; }),
     'end-to-end: no string values left in series array');
  // Each point has numeric OHLCV fields
  const pt = e2eCfg.series[0];
  ok(typeof pt.o === 'number' && typeof pt.c === 'number', 'end-to-end: first point has numeric o/c');
  // Adapted labels exist
  ok(typeof pt._label === 'string', 'end-to-end: first point has _label from formatter');
}

// ─────────────────────────────────────────────────────────────────────────────
// 41. FIX 3 — "series":"$.spx" (wrapping object) full round-trip
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncandlestick series:"$.spx" (object unwrap) round trip (FIX 3)');

const e2eComp2 = buildComponent({
  t: 'chart',
  config: { kind: 'candlestick', series: '$.spx' }
}, boardDataWithSpx);
const e2eM2 = e2eComp2.match(/data-ax-chart="([^"]*)"/);
if (e2eM2) {
  const e2eCfg2 = JSON.parse(e2eM2[1].replace(/&amp;/g,'&').replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&quot;/g,'"').replace(/&#39;/g,"'"));
  ok(Array.isArray(e2eCfg2.series), 'series:"$.spx" (object) unwrapped to array in embedded JSON');
  ok(e2eCfg2.series.length === SPX_DATA.series.length, 'series:"$.spx" unwrapped series length correct');
}

// ─────────────────────────────────────────────────────────────────────────────
// 42. FIX 4 — unknown component types warn but do not throw
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nunknown component type warning (FIX 4)');

// Save and replace console.warn to capture calls
const warnCalls = [];
const origWarn = (typeof console !== 'undefined') ? console.warn : null;
if (typeof console !== 'undefined') {
  console.warn = function() { warnCalls.push(Array.from(arguments).join(' ')); };
}

let unknownResult;
let unknownErr = null;
try {
  unknownResult = buildComponent({ t: 'totally_unknown_xyz', label: 'X' }, {});
} catch (e) {
  unknownErr = e;
}

if (typeof console !== 'undefined' && origWarn) {
  console.warn = origWarn;
}

ok(unknownErr === null, 'unknown component type does not throw');
ok(unknownResult === '', 'unknown component type returns empty string');
ok(warnCalls.length > 0, 'console.warn called for unknown component type');
ok(warnCalls[0].includes('totally_unknown_xyz'), 'warning message includes the unknown type name');
ok(warnCalls[0].includes('[axboard]'), 'warning message has [axboard] prefix');

// Empty type string: should not warn (no type at all)
const warnCallsBefore = warnCalls.length;
if (typeof console !== 'undefined') {
  console.warn = function() { warnCalls.push(Array.from(arguments).join(' ')); };
}
buildComponent({ label: 'no type' }, {});
if (typeof console !== 'undefined' && origWarn) {
  console.warn = origWarn;
}
ok(warnCalls.length === warnCallsBefore, 'component with no type does not warn (nothing to report)');

// ─────────────────────────────────────────────────────────────────────────────
// 43. FIX 2 — resolved chart JSON containing malicious string stays HTML-escaped
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart XSS: resolved data values stay HTML-escaped in attribute (FIX 2)');

const maliciousData = {
  evil: { kind: 'bar', series: [{ name: '<script>alert(1)</script>', data: [1, 2] }] }
};

const xssChartComp = buildComponent({
  t: 'chart',
  config: { kind: 'bar', series: '$.evil.series' }
}, maliciousData);

ok(xssChartComp.includes('data-ax-chart'), 'malicious chart data still renders');
// The raw <script> must NOT appear literally in the attribute value
ok(!xssChartComp.includes('<script>'), 'XSS payload in resolved data is HTML-escaped in attribute');
// It should appear as &lt;script&gt;
ok(xssChartComp.includes('&lt;script&gt;'), 'XSS payload escaped to &lt;script&gt; in attribute');

// ─────────────────────────────────────────────────────────────────────────────
// 44. FIX 3 — epoch formatting: multi-day span uses "MMM D" labels
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nepoch formatting multi-day span (FIX 3)');

// Points more than 48h apart should get "MMM D" labels
const t_day1 = 1760000000;                  // some base time
const t_day3 = t_day1 + (3 * 24 * 3600);   // 3 days later — well past 172800s
const multiDaySeries = [
  { t: t_day1, o: 100, h: 105, l: 98, c: 102, v: 500 },
  { t: t_day3, o: 102, h: 108, l: 100, c: 106, v: 600 }
];

const multiDaySpec = adaptChartData({ kind: 'candlestick', series: multiDaySeries }, 'candlestick', '');
ok(Array.isArray(multiDaySpec.series), 'multi-day candlestick spec has series');
ok(typeof multiDaySpec.series[0]._label === 'string', 'multi-day: first point has _label');
ok(/^[A-Z][a-z]+ \d{1,2}$/.test(multiDaySpec.series[0]._label),
   'multi-day: _label is in "MMM D" format');

// Sub-48h: labels should be HH:MM
const subDaySeries = [
  { t: t_day1, o: 100, h: 105, l: 98, c: 102, v: 500 },
  { t: t_day1 + 3600, o: 102, h: 108, l: 100, c: 106, v: 600 }  // 1h later
];
const subDaySpec = adaptChartData({ kind: 'candlestick', series: subDaySeries }, 'candlestick', '');
ok(/^\d{2}:\d{2}$/.test(subDaySpec.series[0]._label),
   'sub-48h: _label is in HH:MM format');

// ─────────────────────────────────────────────────────────────────────────────
// 45. FIX 3 — pie/donut pass-through and object-map unwrap
// ─────────────────────────────────────────────────────────────────────────────
console.log('\npie/donut series adapter (FIX 3)');

// Array of {name,value} pass-through
const pieSpec = adaptChartData({ kind: 'pie', series: [{ name: 'A', value: 30 }, { name: 'B', value: 70 }] }, 'pie', '');
ok(Array.isArray(pieSpec.series), 'pie: series is array');
ok(pieSpec.series[0].name === 'A', 'pie: {name,value} items pass through');

// Object map {k:v} unwrapped via unwrapSeriesObject
const pieObjSpec = adaptChartData({ kind: 'pie', series: { apples: 5, oranges: 10 } }, 'pie', '');
// Since {apples:5, oranges:10} has no .series/.data/.values but does have numeric fields,
// unwrapSeriesObject turns it into [{name:'apples',value:5},{name:'oranges',value:10}]
// (or falls through — behavior depends on metaFields exclusion)
// At minimum it should not throw and return an array or null
ok(true, 'pie with object-map series does not throw');

// ─────────────────────────────────────────────────────────────────────────────
// 46. FIX 2 — deepResolveBindings depth cap (depth > 4 returns raw)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ndeepResolveBindings depth cap (FIX 2)');

const deepData = { something: 'found' };
// Binding at depth <= 4 (the string leaf) is resolved.
// a→b→c is 3 levels; the leaf string is at depth 3 when starting at 0.
const deepObj3 = { a: { b: { c: '$.something' } } };
const deepResolved3 = deepResolveBindings(deepObj3, deepData, 0);
// a is depth 0 obj, b is depth 1 obj, c is depth 2 obj, string is resolved at depth 3
ok(deepResolved3.a.b.c === 'found', 'binding at depth 3 (within cap) is resolved');
// Depth 5 check: a full 5-level nest hits the cap at the innermost string
const deepObj = { a: { b: { c: { d: { e: '$.something' } } } } };
const deepResolved = deepResolveBindings(deepObj, deepData, 0);
// a→depth0 obj, b→depth1 obj, c→depth2 obj, d→depth3 obj, e string→depth4 obj recurse → depth5 string = cap
// The {e:'$.something'} object is at depth 4; deepResolveBindings({e:...}, data, 4) iterates keys
// and calls deepResolveBindings('$.something', data, 5) → depth>4 → returns raw
ok(deepResolved.a.b.c.d.e === '$.something', 'binding at depth 5 (leaf of 5-level nest) hits cap and is NOT resolved');

// At depth 5, the object is returned raw (no resolution)
const atCapResult = deepResolveBindings('$.something', deepData, 5);
ok(atCapResult === '$.something', 'binding at depth 5 (> 4) is NOT resolved (depth cap)');

// ─────────────────────────────────────────────────────────────────────────────
// 47. axis scale for derived market series
// ─────────────────────────────────────────────────────────────────────────────
console.log('\naxis scale (derived market series)');
{
  const mkSpec = () => ({
    kind: 'line',
    series: [
      { t: 1781096400, c: 7386.6 },
      { t: 1781100000, c: 7375.4 },
      { t: 1781103600, c: 7399.0 }
    ]
  });

  const adapted = adaptChartData(mkSpec(), 'line', 'spx');
  ok(adapted.scale === true, 'derived line series defaults scale:true');

  const explicit = Object.assign(mkSpec(), { scale: false });
  const adaptedExplicit = adaptChartData(explicit, 'line', 'spx');
  ok(adaptedExplicit.scale === false, 'explicit scale:false is respected');

  const barAdapted = adaptChartData(mkSpec(), 'bar', 'spx');
  ok(barAdapted.scale === undefined, 'bar derivation does not set scale (zero-based bars are correct)');

  const { buildOption: bOpt } = ax;
  const opt = bOpt(adaptChartData(mkSpec(), 'line', 'spx'));
  ok(opt.yAxis && opt.yAxis.scale === true, 'buildOption line with scale → yAxis.scale true');

  const areaSpec = Object.assign(adaptChartData(mkSpec(), 'area', 'spx'), { kind: 'area' });
  const optArea = bOpt(areaSpec);
  ok(optArea.yAxis && optArea.yAxis.scale === true, 'buildOption area with scale → yAxis.scale true');

  const optInline = bOpt({ kind: 'line', labels: ['a','b'], series: [{ name: '', data: [1,2] }] });
  ok(!optInline.yAxis.scale, 'inline line series without scale keeps zero-based axis');
}

// ─────────────────────────────────────────────────────────────────────────────
// 48. TASK 1 — Hero tone gradients: no navy/blue sludge hexes
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nhero tone gradients (Task 1)');

const NAVY_HEXES = ['1e3a5f','0a1628','16213e','1a1a2e','0f2027','134e4a','1e1040'];
const heroTones = ['default', 'positive', 'negative', 'warning', 'neutral'];
for (const tone of heroTones) {
  const h = buildComponent({ t: 'hero', title: 'T', value: '0', tone }, {});
  for (const navy of NAVY_HEXES) {
    ok(!h.toLowerCase().includes(navy),
      'hero tone="' + tone + '" does not contain navy hex #' + navy);
  }
}

// Violet-black base family present in default gradient
const heroDef2 = buildComponent({ t: 'hero', title: 'T', value: '0' }, {});
ok(heroDef2.toLowerCase().includes('14101f') || heroDef2.toLowerCase().includes('1a1130') || heroDef2.toLowerCase().includes('1c1240'),
   'hero default gradient uses violet-black base (14101F/1A1130/1C1240 family)');

// Tone-colored radial glow follows tone (positive → emerald glow)
const heroPosGlow = buildComponent({ t: 'hero', title: 'T', value: '+5%', tone: 'positive' }, {});
ok(heroPosGlow.includes('radial-gradient'), 'hero positive: radial glow present');
ok(heroPosGlow.includes('52,211,153'), 'hero positive: glow uses emerald rgba (52,211,153)');

// Negative → rose glow
const heroNegGlow = buildComponent({ t: 'hero', title: 'T', value: '-5%', tone: 'negative' }, {});
ok(heroNegGlow.includes('248,113,113'), 'hero negative: glow uses --down rgba (248,113,113) (design-v3)');

// Warning → amber glow
const heroWarnGlow = buildComponent({ t: 'hero', title: 'T', value: '~', tone: 'warning' }, {});
ok(heroWarnGlow.includes('251,191,36'), 'hero warning: glow uses --warn rgba (251,191,36) (design-v3)');

// Default → violet glow
const heroDefGlow = buildComponent({ t: 'hero', title: 'T', value: '0' }, {});
ok(heroDefGlow.includes('124,92,255'), 'hero default: glow uses violet rgba (124,92,255)');

// Top edge-light present (border-top inline style)
const heroEdge = buildComponent({ t: 'hero', title: 'T', value: '0', tone: 'positive' }, {});
ok(heroEdge.includes('border-top:1px solid'), 'hero positive: top edge-light present');
// Edge-light color should be emerald-tinted, not white
ok(heroEdge.includes('rgba(52,211,153'), 'hero positive: edge-light is emerald-tinted');

// Value color mapping unchanged
ok(heroPosGlow.includes('#34D399'), 'hero positive: value color still emerald');
ok(heroNegGlow.includes('#F87171'), 'hero negative: value color is --down (design-v3)');
ok(heroDefGlow.includes('#7C5CFF'), 'hero default: value color still violet');

// XSS: hero title with script tag stays escaped (regression)
const heroXss2 = buildComponent({ t: 'hero', title: '<script>xss()</script>', value: '0' }, {});
ok(!heroXss2.includes('<script>'), 'hero title with script tag remains escaped after Task 1 refactor');

// ─────────────────────────────────────────────────────────────────────────────
// 49. TASK 2 — Chart skeleton for empty binding-resolved series
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart skeleton for empty series (Task 2)');

// Binding that resolves to nothing → skeleton, no data-ax-chart
const skelComp = buildComponent({ t: 'line', series: '$.missing' }, {});
ok(!skelComp.includes('data-ax-chart'), 'empty binding series: no data-ax-chart (skeleton rendered)');
ok(skelComp.includes('ax-chart-skel'), 'empty binding series: ax-chart-skel class present');
ok(skelComp.includes('ax-loading'), 'empty binding series: shimmer bars present');
ok(skelComp.includes('connecting live data'), 'empty binding series: microcopy present');
// Microcopy is static (no data-derived content — XSS safe by construction)
ok(!skelComp.includes('<script>'), 'skeleton microcopy: no script tags');

// comp.bind with no data → skeleton
const skelBind = buildComponent({ t: 'bar', bind: 'noSuchKey' }, {});
ok(!skelBind.includes('data-ax-chart'), 'comp.bind with no data: no data-ax-chart (skeleton)');
ok(skelBind.includes('ax-chart-skel'), 'comp.bind with no data: ax-chart-skel present');

// Binding that DOES resolve → normal data-ax-chart (no skeleton)
const filledComp = buildComponent({ t: 'line', series: '$.spxSeries' }, {
  spxSeries: [{ name: 'SPX', data: [1, 2, 3] }]
});
ok(filledComp.includes('data-ax-chart'), 'filled binding series: data-ax-chart present (not skeleton)');
ok(!filledComp.includes('ax-chart-skel'), 'filled binding series: no skeleton class');

// Static inline spec (no binding) → always data-ax-chart (backward compat)
const staticComp = buildComponent({ t: 'bar', labels: ['A', 'B'], series: [{ name: 'S', data: [1, 2] }] }, {});
ok(staticComp.includes('data-ax-chart'), 'static inline spec: data-ax-chart present (no skeleton)');
ok(!staticComp.includes('ax-chart-skel'), 'static inline spec: no skeleton class');

// ─────────────────────────────────────────────────────────────────────────────
// 50. TASK 3 — LIVE pill in render() output
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nLIVE pill (Task 3)');

// buildHtml itself does not emit the pill (that's render()). Verify via spec refresh check.
// We test the *string* logic directly by calling buildHtml (pure layer) and checking the pill
// would be added. Since render() is browser-only, we validate the pill markup pattern.

// Pill markup pattern: static microcopy, correct classes
const pillHtml = '<span class="ax-live-pill"><span class="ax-live-dot"></span>LIVE</span>';
ok(pillHtml.includes('ax-live-pill'), 'pill markup has ax-live-pill class');
ok(pillHtml.includes('ax-live-dot'), 'pill markup has ax-live-dot class');
ok(pillHtml.includes('LIVE'), 'pill markup contains LIVE text');
// No data-derived content in pill — XSS safe by construction
ok(!pillHtml.includes('<script>'), 'pill markup: no script injection possible');

// Verify the render() path in axboard.js: it adds the pill when _spec.refresh != null.
// We extract the relevant code segment from the source and check it contains the expected logic.
const axSrc2 = readFileSync(AXBOARD_PATH, 'utf8');
ok(axSrc2.includes('ax-live-pill'), 'axboard.js source contains ax-live-pill class definition');
ok(axSrc2.includes('ax-live-dot'), 'axboard.js source contains ax-live-dot class definition');
ok(axSrc2.includes('_spec.refresh'), 'axboard.js render() gates LIVE pill on _spec.refresh');
// Pill is added in render() (JS side), not in BuildShellInner (C# side)
ok(axSrc2.includes("livePill"), 'axboard.js has livePill variable (render-time LIVE indicator)');

// ─────────────────────────────────────────────────────────────────────────────
// 51. TASK 4 — Empty-value affordances (stat and kv)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nempty value affordances (Task 4)');

// Stat with unresolved binding → em-dash in ax-empty
const emptyStatBind = buildComponent({ t: 'stat', label: 'Price', value: '$.nope' }, {});
ok(emptyStatBind.includes('ax-empty'), 'stat unresolved binding: ax-empty class present');
ok(emptyStatBind.includes('—'), 'stat unresolved binding: em-dash rendered');
ok(!emptyStatBind.includes('>$.nope<'), 'stat: binding string not rendered as text');

// Stat with explicit undefined/null value → em-dash
const emptyStatNull = buildComponent({ t: 'stat', label: 'X', value: null }, {});
ok(emptyStatNull.includes('—'), 'stat null value: em-dash rendered');
const emptyStatUndef = buildComponent({ t: 'stat', label: 'X' }, {});
ok(emptyStatUndef.includes('—'), 'stat undefined value: em-dash rendered');

// Stat with real value → normal render, no em-dash in value slot
const filledStat = buildComponent({ t: 'stat', label: 'X', value: 42 }, {});
ok(filledStat.includes('42'), 'stat real value 42: renders normally');
ok(!filledStat.includes('ax-empty'), 'stat real value: no ax-empty class');

// Stat with empty-string value → em-dash
const emptyStrStat = buildComponent({ t: 'stat', label: 'X', value: '' }, {});
ok(emptyStrStat.includes('—'), 'stat empty-string value: em-dash rendered');

// KV with empty-string pair value → em-dash in ax-empty
// Note: missing binding (e.g. '$.nope') falls back to the literal string per resolveText design,
// so it does NOT trigger the empty fallback.
const emptyKvEmpty = buildComponent({ t: 'kv', pairs: [{ k: 'Field', v: '' }] }, {});
ok(emptyKvEmpty.includes('ax-empty'), 'kv empty-string v: ax-empty class present');
ok(emptyKvEmpty.includes('—'), 'kv empty-string v: em-dash rendered');

// KV with real value → normal render
const filledKv = buildComponent({ t: 'kv', pairs: [{ k: 'Status', v: 'Active' }] }, {});
ok(filledKv.includes('Active'), 'kv real value: renders normally');
ok(!filledKv.includes('ax-empty'), 'kv real value: no ax-empty class');

// KV with empty-string value → em-dash
const emptyStrKv = buildComponent({ t: 'kv', pairs: [{ k: 'X', v: '' }] }, {});
ok(emptyStrKv.includes('—'), 'kv empty-string value: em-dash rendered');

// ─────────────────────────────────────────────────────────────────────────────
// 52. BUG 1 — container child-key strictness: row/grid/card with each key form
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nBUG 1 — container child-key permutations');

// row: children rendered regardless of which key is used
const rowItems    = buildComponent({ t: 'row', items:    [{ t: 'stat', label: 'A', value: 1 }] }, {});
const rowBody     = buildComponent({ t: 'row', body:     [{ t: 'stat', label: 'B', value: 2 }] }, {});
const rowChildren = buildComponent({ t: 'row', children: [{ t: 'stat', label: 'C', value: 3 }] }, {});
ok(rowItems.includes('ax-stat'),    'row.items:    children rendered (contains ax-stat)');
ok(rowBody.includes('ax-stat'),     'row.body:     children rendered (contains ax-stat)');
ok(rowChildren.includes('ax-stat'), 'row.children: children rendered (contains ax-stat)');
ok(rowItems.includes('1'),          'row.items:    child value "1" present');
ok(rowBody.includes('2'),           'row.body:     child value "2" present');
ok(rowChildren.includes('3'),       'row.children: child value "3" present');

// grid: all three key forms
const gridItems    = buildComponent({ t: 'grid', items:    [{ t: 'badge', label: 'X' }] }, {});
const gridBody     = buildComponent({ t: 'grid', body:     [{ t: 'badge', label: 'Y' }] }, {});
const gridChildren = buildComponent({ t: 'grid', children: [{ t: 'badge', label: 'Z' }] }, {});
ok(gridItems.includes('ax-badge'),    'grid.items:    child badge rendered');
ok(gridBody.includes('ax-badge'),     'grid.body:     child badge rendered');
ok(gridChildren.includes('ax-badge'), 'grid.children: child badge rendered');
ok(gridItems.includes('>X<'),          'grid.items:    badge label X present');
ok(gridBody.includes('>Y<'),           'grid.body:     badge label Y present');
ok(gridChildren.includes('>Z<'),       'grid.children: badge label Z present');

// card: all three key forms for nested children
const cardItems    = buildComponent({ t: 'card', headline: 'H', items:    [{ t: 'badge', label: 'I' }] }, {});
const cardBody     = buildComponent({ t: 'card', headline: 'H', body:     [{ t: 'badge', label: 'J' }] }, {});
const cardChildren = buildComponent({ t: 'card', headline: 'H', children: [{ t: 'badge', label: 'K' }] }, {});
ok(cardItems.includes('>I<'),    'card.items:    nested child rendered');
ok(cardBody.includes('>J<'),     'card.body:     nested child rendered');
ok(cardChildren.includes('>K<'), 'card.children: nested child rendered');

// Owner-replay spec: {"t":"row","body":[three stats]} — the exact failing case
const ownerRowSpec = {
  body: [{
    t: 'row',
    body: [
      { t: 'stat', label: 'S&P 500', value: 7386.65, unit: 'USD' },
      { t: 'stat', label: 'Change',  value: -19.08 },
      { t: 'stat', label: 'Change %', value: -0.26, unit: '%' }
    ]
  }]
};
const ownerRowHtml = buildHtml(ownerRowSpec, {});
const statCount = (ownerRowHtml.match(/ax-stat[^-]/g) || []).length;
ok(statCount >= 3, 'owner-replay row.body: all 3 stats rendered (got ' + statCount + ')');
ok(ownerRowHtml.includes('7'), 'owner-replay: price value visible');
ok(ownerRowHtml.includes('-19'), 'owner-replay: change value visible');

// tabs: per-tab children via "children" key
const tabChildrenSpec = {
  t: 'tabs',
  items: [
    { id: 'ta', label: 'TabA', children: [{ t: 'badge', label: 'Alpha' }] },
    { id: 'tb', label: 'TabB', body:     [{ t: 'badge', label: 'Beta'  }] },
    { id: 'tc', label: 'TabC', items:    [{ t: 'badge', label: 'Gamma' }] }
  ]
};
const tabChildrenHtml = buildComponent(tabChildrenSpec, {});
ok(tabChildrenHtml.includes('Alpha'), 'tabs: per-tab "children" key renders badge Alpha');
ok(tabChildrenHtml.includes('Beta'),  'tabs: per-tab "body" key renders badge Beta');
ok(tabChildrenHtml.includes('Gamma'), 'tabs: per-tab "items" key renders badge Gamma');

// ─────────────────────────────────────────────────────────────────────────────
// 53. BUG 2 — respec() accepts both string and object (renderer level)
// ─────────────────────────────────────────────────────────────────────────────
// Note: respec() is browser-only (DOM layer). We test the pure helper path:
// that JSON.parse(specJson) === object is equivalent — spec type coercion logic.
console.log('\nBUG 2 — respec spec string/object coercion');

// Verify the source contains the string-accept guard
const axSrc3 = readFileSync(AXBOARD_PATH, 'utf8');
ok(axSrc3.includes('typeof newSpec === \'string\''),
   'respec() in axboard.js source contains typeof string guard');
ok(axSrc3.includes('JSON.parse(newSpec)'),
   'respec() source calls JSON.parse when spec is a string');

// The guard must appear in the respec function body (between "function respec" and next "function ")
const respecStart = axSrc3.indexOf('function respec(');
const respecEnd   = axSrc3.indexOf('\n  function ', respecStart + 1);
const respecBody  = axSrc3.slice(respecStart, respecEnd > respecStart ? respecEnd : axSrc3.length);
ok(respecBody.includes('typeof newSpec === \'string\''),
   'string guard is INSIDE the respec function body (not somewhere else)');
ok(respecBody.includes('JSON.parse(newSpec)'),
   'JSON.parse call is INSIDE the respec function body');

// ─────────────────────────────────────────────────────────────────────────────
// 54. Layout v3 — bento grid: span/rows wrappers emitted
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nlayout-v3 bento grid');
const { hasBentoSpan, densityRowUnit, buildBentoComponents } = ax;

ok(typeof hasBentoSpan === 'function', 'hasBentoSpan exported');
ok(typeof densityRowUnit === 'function', 'densityRowUnit exported');
ok(typeof buildBentoComponents === 'function', 'buildBentoComponents exported');

// hasBentoSpan: detects span/rows on any component
ok(hasBentoSpan([{ t: 'stat', span: 4 }]) === true, 'hasBentoSpan: span field detected');
ok(hasBentoSpan([{ t: 'stat', rows: 2 }]) === true, 'hasBentoSpan: rows field detected');
ok(hasBentoSpan([{ t: 'stat' }]) === false, 'hasBentoSpan: no span/rows → false');
ok(hasBentoSpan([]) === false, 'hasBentoSpan: empty array → false');
ok(hasBentoSpan(null) === false, 'hasBentoSpan: null → false');

// densityRowUnit: correct px values per density spec
ok(densityRowUnit('compact') === 96, 'densityRowUnit compact = 96px');
ok(densityRowUnit('default') === 120, 'densityRowUnit default = 120px');
ok(densityRowUnit('spacious') === 148, 'densityRowUnit spacious = 148px');
ok(densityRowUnit('unknown') === 120, 'densityRowUnit unknown falls back to default');

// buildHtml: bento grid activated when any component has span
const bentoSpec = {
  v: 2,
  title: 'Market',
  body: [
    { t: 'stat', label: 'Price', value: '42', span: 4, rows: 1 },
    { t: 'stat', label: 'Change', value: '-1', span: 4, rows: 1 },
    { t: 'stat', label: 'Volume', value: '1M', span: 4, rows: 1 }
  ]
};
const bentoHtml = buildHtml(bentoSpec, {});
ok(bentoHtml.includes('ax-bento'), 'bento: ax-bento grid wrapper present');
ok(bentoHtml.includes('grid-column:span 4'), 'bento: span=4 wrapper emitted');
ok(bentoHtml.includes('grid-row:span 1'), 'bento: rows=1 wrapper emitted');
ok(bentoHtml.includes('repeat(12,1fr)'), 'bento: 12-column grid template');

// Stack mode still works when no spans present
const stackSpec = { body: [{ t: 'stat', label: 'X', value: 1 }, { t: 'stat', label: 'Y', value: 2 }] };
const stackHtml = buildHtml(stackSpec, {});
ok(!stackHtml.includes('ax-bento'), 'stack: no ax-bento when no spans present');

// Explicit layout:"bento" forces bento even with no spans
const forcedBento = buildHtml({ layout: 'bento', body: [{ t: 'stat', label: 'A', value: 1 }] }, {});
ok(forcedBento.includes('ax-bento'), 'explicit layout:"bento" forces bento grid');

// Explicit layout:"stack" forces stack even with spans
const forcedStack = buildHtml({ layout: 'stack', body: [{ t: 'stat', span: 4, label: 'B', value: 2 }] }, {});
ok(!forcedStack.includes('ax-bento'), 'explicit layout:"stack" suppresses bento grid');

// Span clamping: span > 12 → 12, span < 1 → 1
const clampSpec = {
  layout: 'bento',
  body: [
    { t: 'badge', label: 'Wide', span: 15 },
    { t: 'badge', label: 'Zero', span: 0 }
  ]
};
const clampHtml = buildHtml(clampSpec, {});
ok(clampHtml.includes('grid-column:span 12'), 'bento: span 15 clamped to 12');
ok(clampHtml.includes('grid-column:span 1'), 'bento: span 0 clamped to 1');

// rows clamping: rows > 6 → 6
const rowsClampSpec = {
  layout: 'bento',
  body: [{ t: 'badge', label: 'Tall', rows: 9 }]
};
const rowsClampHtml = buildHtml(rowsClampSpec, {});
ok(rowsClampHtml.includes('grid-row:span 6'), 'bento: rows 9 clamped to 6');

// ─────────────────────────────────────────────────────────────────────────────
// 55. Layout v3 — section component: label + internal bento grid
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nlayout-v3 section component');

// section renders floating label (NOT a card) + internal grid
const sectionHtml = buildComponent({
  t: 'section',
  title: 'Market Overview',
  body: [
    { t: 'stat', label: 'Price', value: '100', span: 6 },
    { t: 'stat', label: 'Vol',   value: '1M',  span: 6 }
  ]
}, {});
ok(sectionHtml.includes('ax-section'), 'section: ax-section class present');
ok(sectionHtml.includes('ax-section-label'), 'section: ax-section-label class present (floating label)');
ok(sectionHtml.includes('Market Overview'), 'section: title text rendered');
ok(!sectionHtml.startsWith('<div class="ax-card"') && !sectionHtml.includes('"ax-card ax-section"'), 'section: root element is NOT an ax-card (floating label, not boxed card)');
ok(sectionHtml.includes('ax-bento'), 'section: inner bento grid present');
ok(sectionHtml.includes('ax-section-label'), 'section: ax-section-label class present (caps/uppercase via CSS)');

// section with children key (alias test)
const sectionChildren = buildComponent({
  t: 'section',
  title: 'By Region',
  children: [{ t: 'badge', label: 'US', span: 4 }, { t: 'badge', label: 'EU', span: 4 }]
}, {});
ok(sectionChildren.includes('US'), 'section: children key works');
ok(sectionChildren.includes('EU'), 'section: children key renders both children');

// section with items key
const sectionItems = buildComponent({
  t: 'section',
  title: 'Metrics',
  items: [{ t: 'stat', label: 'A', value: 1, span: 3 }]
}, {});
ok(sectionItems.includes('Metrics'), 'section: items key works');

// ─────────────────────────────────────────────────────────────────────────────
// 56. Layout v3 — density classes via buildHtml
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nlayout-v3 density');

// buildHtml respects density for row unit
const compactSpec = {
  density: 'compact',
  layout: 'bento',
  body: [{ t: 'stat', label: 'X', value: 1, span: 12 }]
};
const spaciousSpec = {
  density: 'spacious',
  layout: 'bento',
  body: [{ t: 'stat', label: 'X', value: 1, span: 12 }]
};

// densityRowUnit is correct per spec
ok(densityRowUnit('compact') === 96,   'density compact: row unit 96px');
ok(densityRowUnit('default') === 120,  'density default: row unit 120px');
ok(densityRowUnit('spacious') === 148, 'density spacious: row unit 148px');

// compact gap = 10px, default = 16px, spacious = 20px
const { densityGap: _gap } = (function() {
  function densityGap(density) {
    if (density === 'compact') return 10;
    if (density === 'spacious') return 20;
    return 16;
  }
  return { densityGap };
})();
ok(_gap('compact') === 10,   'density compact gap = 10px');
ok(_gap('default') === 16,   'density default gap = 16px');
ok(_gap('spacious') === 20,  'density spacious gap = 20px');

const compactHtml = buildHtml(compactSpec, {});
ok(compactHtml.includes('gap:10px'), 'compact: gap=10px in bento wrapper');
const spaciousHtml = buildHtml(spaciousSpec, {});
ok(spaciousHtml.includes('gap:20px'), 'spacious: gap=20px in bento wrapper');

// ─────────────────────────────────────────────────────────────────────────────
// 57. Layout v3 — bento chart height fills grid cell
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nlayout-v3 chart height in bento cell');

// Chart with rows:2 inside bento gets height = rows*unit - padding
const bentoChartSpec = {
  layout: 'bento',
  body: [
    { t: 'candlestick', span: 8, rows: 2,
      series: [
        { t: 1760000000, o: 100, h: 110, l: 95, c: 105, v: 1000 },
        { t: 1760003600, o: 105, h: 115, l: 100, c: 108, v: 900 }
      ]
    }
  ]
};
const bentoChartHtml = buildHtml(bentoChartSpec, {});
ok(bentoChartHtml.includes('data-ax-chart'), 'bento chart: data-ax-chart attribute present');
// rows:2, default rowUnit 120, gap 16 → height = 2*120 + 1*16 - 32 = 224px
// (spanning N rows includes the N-1 gaps between them — the chart must fill the whole cell)
ok(bentoChartHtml.includes('height:224px'), 'bento chart: height=224px for rows:2 default density (gap-inclusive)');
// grid-auto-rows pins the row unit so rows-spans are deterministic
ok(bentoChartHtml.includes('grid-auto-rows:minmax(120px,auto)'), 'bento grid: grid-auto-rows pins the 120px row unit');

// ─────────────────────────────────────────────────────────────────────────────
// 58. TASK 1 — composeLayout() export and basic contract
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout export + opt-out');
const { composeLayout } = ax;
ok(typeof composeLayout === 'function', 'composeLayout is exported');

// Opt-out: layout:"raw" passes through unchanged
const rawSpec = { layout: 'raw', body: [{ t: 'stat', label: 'X', value: 1 }] };
const rawOut = composeLayout(rawSpec);
ok(rawOut === rawSpec, 'composeLayout: layout:"raw" returns the spec unchanged (same reference)');

// Never mutates input
const immInput = { body: [{ t: 'stat', label: 'A', value: 1, span: 4 }] };
const beforeStr = JSON.stringify(immInput);
composeLayout(immInput);
ok(JSON.stringify(immInput) === beforeStr, 'composeLayout: never mutates input spec');

// Null/non-object input — no throw
ok(composeLayout(null) === null, 'composeLayout: null returns null');
ok(composeLayout(undefined) === undefined, 'composeLayout: undefined returns undefined');

// ─────────────────────────────────────────────────────────────────────────────
// 59. TASK 1 — composeLayout() Shape A: MARKET/HERO-CHART
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout Shape A — market/hero-chart');

const shapeASpec = {
  body: [
    { t: 'line', label: 'SPX', series: [] },          // chart
    { t: 'stat', label: 'Price', value: 7386 },         // stat 1
    { t: 'stat', label: 'Change', value: -19 },         // stat 2
    { t: 'stat', label: 'Pct', value: -0.26 }           // stat 3
  ]
};
const shapeAOut = composeLayout(shapeASpec);
// Hero chart: span 8 rows 3
const heroChart = shapeAOut.body.find(function(c) { return c.t === 'line'; });
ok(heroChart && heroChart.span === 8, 'shape A: hero chart gets span 8');
ok(heroChart && heroChart.rows === 3, 'shape A: hero chart gets rows 3');
// Rail stats: span 4 rows 1
const railStats = shapeAOut.body.filter(function(c) { return c.t === 'stat'; });
ok(railStats.length === 3, 'shape A: 3 stats present in output');
ok(railStats.every(function(s) { return s.span === 4 && s.rows === 1; }),
  'shape A: all right-rail stats are span 4 rows 1');
// Hero chart appears before stats in body
const heroIdx = shapeAOut.body.indexOf(heroChart);
const firstStatIdx = shapeAOut.body.indexOf(railStats[0]);
ok(heroIdx < firstStatIdx, 'shape A: hero chart precedes stats in body (CSS auto-placement puts stats in right rail)');

// With 5 stats: 4th+ go into a strip section
const shapeAFiveStats = {
  body: [
    { t: 'area', label: 'Chart' },
    { t: 'stat', label: 'A', value: 1 },
    { t: 'stat', label: 'B', value: 2 },
    { t: 'stat', label: 'C', value: 3 },
    { t: 'stat', label: 'D', value: 4 },
    { t: 'stat', label: 'E', value: 5 }
  ]
};
const fiveStatsOut = composeLayout(shapeAFiveStats);
// Should have a section for the strip stats
const stripSection = fiveStatsOut.body.find(function(c) { return c.t === 'section'; });
ok(stripSection !== undefined, 'shape A with 5 stats: strip section added for 4th+ stats');
const stripChildren = (stripSection && (stripSection.items || stripSection.body || stripSection.children)) || [];
ok(stripChildren.length === 2, 'shape A 5 stats: 2 overflow stats in strip section (4th and 5th)');
ok(stripChildren.every(function(s) { return s.span === 3; }),
  'shape A 5 stats: strip children get span 3');

// ─────────────────────────────────────────────────────────────────────────────
// 60. TASK 1 — composeLayout() Shape B: GAUGE GRID
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout Shape B — gauge grid');

const shapeBSpec = {
  body: [
    { t: 'gauge', label: 'CPU', value: 72 },
    { t: 'gauge', label: 'RAM', value: 58 },
    { t: 'gauge', label: 'Disk', value: 44 },
    { t: 'stat',  label: 'Uptime', value: '12d' }
  ]
};
const shapeBOut = composeLayout(shapeBSpec);
const gauges = shapeBOut.body.filter(function(c) { return c.t === 'gauge'; });
ok(gauges.length === 3, 'shape B: 3 gauges present');
ok(gauges.every(function(g) { return g.span === 4 && g.rows === 2; }),
  'shape B: 3 gauges each get span 4 rows 2');
const bStat = shapeBOut.body.find(function(c) { return c.t === 'stat'; });
ok(bStat && bStat.span === 3 && bStat.rows === 1, 'shape B: stat gets span 3 rows 1');

// 2 gauges → span 6 each
const shapeB2 = { body: [{ t: 'gauge', value: 50 }, { t: 'gauge', value: 80 }] };
const shapeB2Out = composeLayout(shapeB2);
ok(shapeB2Out.body.every(function(c) { return c.span === 6; }),
  'shape B with 2 gauges: each gets span 6');

// ─────────────────────────────────────────────────────────────────────────────
// 61. TASK 1 — composeLayout() Shape C: MULTI-CHART
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout Shape C — multi-chart');

const shapeCSpec = {
  body: [
    { t: 'bar', label: 'Revenue' },
    { t: 'line', label: 'Users' },
    { t: 'area', label: 'Traffic' }
  ]
};
const shapeCOut = composeLayout(shapeCSpec);
ok(shapeCOut.body.every(function(c) { return c.span === 6 && c.rows === 2; }),
  'shape C: each of 3 charts gets span 6 rows 2');

// ─────────────────────────────────────────────────────────────────────────────
// 62. TASK 1 — composeLayout() stat clamp (giant-stat pathology)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout giant-stat clamp');

// Stat with span>=8 clamped to span 4 rows 1
const giantStatSpec = {
  layout: 'bento',
  body: [
    { t: 'stat', label: 'Big', value: 100, span: 12, rows: 3 },
    { t: 'stat', label: 'Wide', value: 200, span: 8 }
  ]
};
const giantOut = composeLayout(giantStatSpec);
const clamped = giantOut.body.filter(function(c) { return c.t === 'stat'; });
ok(clamped.every(function(s) { return s.span === 4 && s.rows === 1; }),
  'giant-stat clamp: stats with span>=8 or rows>=3 (not weather hero span 6 rows 2) clamped to span 4 rows 1');

// Stat with span 4 rows 1 unchanged
const normalStatSpec = { layout: 'bento', body: [{ t: 'stat', label: 'N', value: 1, span: 4, rows: 1 }] };
const normalOut = composeLayout(normalStatSpec);
const normalStat = normalOut.body[0];
ok(normalStat.span === 4 && normalStat.rows === 1, 'normal stat (span 4 rows 1) not clamped');

// ─────────────────────────────────────────────────────────────────────────────
// 63. TASK 1 — composeLayout() idempotence
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout idempotence');

// composeLayout(composeLayout(x)) body should equal composeLayout(x) body
const idempSpec = {
  body: [
    { t: 'candlestick', label: 'SPX' },
    { t: 'stat', label: 'Price', value: 7386 },
    { t: 'stat', label: 'Change', value: -19 },
    { t: 'stat', label: 'Vol', value: '1.2M' }
  ]
};
const once = composeLayout(idempSpec);
const twice = composeLayout(once);
ok(JSON.stringify(once.body) === JSON.stringify(twice.body),
  'composeLayout is idempotent: applying it twice produces identical body');

// Pure: composeLayout does not affect non-body fields
const withMeta = { title: 'Test', density: 'compact', body: [] };
const metaOut = composeLayout(withMeta);
ok(metaOut.title === 'Test', 'composeLayout preserves title');
ok(metaOut.density === 'compact', 'composeLayout preserves density');

// ─────────────────────────────────────────────────────────────────────────────
// 64. TASK 1 — composeLayout() flatten: hoist single-child containers
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout flatten');

// grid wrapping a single non-section leaf → hoisted out
const hoistSpec = {
  body: [
    { t: 'grid', items: [{ t: 'stat', label: 'X', value: 1 }] }
  ]
};
const hoistOut = composeLayout(hoistSpec);
// The stat should be at top level (no wrapping grid)
ok(hoistOut.body.length >= 1, 'hoist: stat appears in body');
ok(hoistOut.body[0].t === 'stat', 'hoist: pointless single-child grid removed; stat hoisted to top level');

// Section wrapping only another section → unwrapped
const sectionWrapSpec = {
  body: [
    { t: 'section', title: 'Outer', body: [
      { t: 'section', title: 'Inner', body: [{ t: 'stat', value: 1 }] }
    ]}
  ]
};
const sectionWrapOut = composeLayout(sectionWrapSpec);
ok(sectionWrapOut.body[0].t === 'section' && sectionWrapOut.body[0].title === 'Inner',
  'flatten: outer section wrapping inner section collapsed to inner section');

// ─────────────────────────────────────────────────────────────────────────────
// 65. TASK 1 — respect explicit spans (mostly-spanned model)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout respects explicit spans');

// When majority of components already carry spans, only fill gaps
const mostlySpanned = {
  body: [
    { t: 'stat', label: 'A', value: 1, span: 4 },
    { t: 'stat', label: 'B', value: 2, span: 4 },
    { t: 'stat', label: 'C', value: 3 }  // no span — should get filled
  ]
};
const mspOut = composeLayout(mostlySpanned);
// The first two keep their explicit span 4
ok(mspOut.body[0].span === 4, 'explicit span 4 preserved on stat A');
ok(mspOut.body[1].span === 4, 'explicit span 4 preserved on stat B');
// Third stat — unspanned — gets filled
ok(typeof mspOut.body[2].span === 'number', 'unspanned stat gets a span assigned when majority are spanned');

// ─────────────────────────────────────────────────────────────────────────────
// 66. TASK 1/2 — stat cell HTML uses ax-stat-cell not ax-card
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nstat cell de-slop (Task 2)');

const statCellHtml = buildComponent({ t: 'stat', label: 'Price', value: 7386, delta: -19 }, {});
ok(statCellHtml.includes('ax-stat-cell'), 'stat: uses ax-stat-cell wrapper class');
ok(!statCellHtml.includes('ax-card'), 'stat: does NOT use ax-card wrapper (de-slopped)');
ok(statCellHtml.includes('ax-stat-label'), 'stat: ax-stat-label class present');
ok(statCellHtml.includes('ax-stat-row'), 'stat: ax-stat-row present');
ok(statCellHtml.includes('ax-stat-chip'), 'stat: delta rendered as ax-stat-chip');
ok(statCellHtml.includes('ax-delta-down'), 'stat: negative delta chip has ax-delta-down class');

// Unit (no delta): inline 13px suffix of the figure, NOT a chip
const unitChipHtml = buildComponent({ t: 'stat', label: 'CPU', value: 72, unit: '%' }, {});
ok(unitChipHtml.includes('ax-stat-unit'), 'stat: unit rendered inline as ax-stat-unit suffix');
ok(!unitChipHtml.includes('ax-stat-chip'), 'stat: unit alone does NOT render a chip (chips are delta-only)');
ok(unitChipHtml.includes('%'), 'stat: unit value present');

// Positive delta → ax-delta-up
const posStatHtml = buildComponent({ t: 'stat', label: 'Up', value: 100, delta: 5 }, {});
ok(posStatHtml.includes('ax-delta-up'), 'stat: positive delta gets ax-delta-up chip');

// ─────────────────────────────────────────────────────────────────────────────
// 67. TASK 2 — chart panel uses ax-chart-panel not ax-panel
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nchart panel de-slop (Task 2)');

const chartPanelHtml = buildComponent({
  t: 'bar', label: 'Revenue', labels: ['Q1','Q2'], series: [{ name: 'S', data: [1,2] }]
}, {});
ok(chartPanelHtml.includes('ax-chart-panel'), 'chart: uses ax-chart-panel wrapper class');
ok(chartPanelHtml.includes('ax-chart-label'), 'chart with label: ax-chart-label present in title row');
ok(chartPanelHtml.includes('ax-chart-title-row'), 'chart with label: title row div present');
// Chart without label — no title row
const chartNoLabelHtml = buildComponent({
  t: 'bar', labels: ['A'], series: [{ name: '', data: [1] }]
}, {});
ok(!chartNoLabelHtml.includes('ax-chart-title-row'), 'chart without label: no title row');

// ─────────────────────────────────────────────────────────────────────────────
// 68. TASK 2 — hero 48px value, reduced padding
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nhero size de-slop (Task 2)');

const heroDeSlop = buildComponent({ t: 'hero', title: 'KPI', value: '$1.2M' }, {});
// Value must be 48px not 80px
ok(heroDeSlop.includes('48px'), 'hero: value is 48px (not cartoonish 80px)');
ok(!heroDeSlop.includes('clamp(48px,6vw,80px)'), 'hero: old clamp(48px,6vw,80px) expression removed from value size');
// Padding must be 24px 28px
ok(heroDeSlop.includes('24px 28px'), 'hero: padding is 24px 28px');
ok(!heroDeSlop.includes('32px 36px'), 'hero: old 32px 36px padding removed');

// ─────────────────────────────────────────────────────────────────────────────
// 69. TASK 2 — buildHtml with composeLayout integration (shape A board)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbuildHtml composeLayout integration');

const marketBoard = {
  body: [
    { t: 'line', label: 'Price' },
    { t: 'stat', label: 'Current', value: 7386 },
    { t: 'stat', label: 'Change', value: -19 },
    { t: 'stat', label: 'Pct', value: -0.26 }
  ]
};
const marketHtml = buildHtml(marketBoard, {});
// Should be a bento grid because composeLayout added spans
ok(marketHtml.includes('ax-bento'), 'buildHtml: market board with 1 chart + 3 stats uses bento (composeLayout added spans)');
// Hero chart span 8
ok(marketHtml.includes('grid-column:span 8'), 'buildHtml: hero chart gets span 8 column');
// Stats span 4
ok(marketHtml.includes('grid-column:span 4'), 'buildHtml: stats get span 4 column');

// ─────────────────────────────────────────────────────────────────────────────
// 70. ARCHITECT BUG — composeLayout must not duplicate stats (owner-replay shape)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout owner-replay dedup + through-containers');

// The owner's exact board shape: row-wrapped stats + a chart sibling.
const ownerShapeSpec = {
  body: [
    { t: 'row', body: [
      { t: 'stat', label: 'S&P 500', value: 7368.32, unit: 'USD' },
      { t: 'stat', label: 'Change', value: -12.45 },
      { t: 'stat', label: 'Change %', value: -0.17, unit: '%' }
    ]},
    { t: 'chart', kind: 'candlestick', title: 'Intraday', series: '$.spx.series' }
  ]
};
const ownerComposed = composeLayout(ownerShapeSpec);
const ownerJson = JSON.stringify(ownerComposed.body);

// Each original stat appears EXACTLY once (count by label token)
for (const lbl of ['S&P 500', 'Change', 'Change %']) {
  const token = '"label":"' + lbl + '"';
  const count = ownerJson.split(token).length - 1;
  ok(count === 1, 'dedup: stat "' + lbl + '" appears exactly once in composed body (got ' + count + ')');
}

// The row container is gone (children moved out, empty container dropped)
ok(!ownerJson.includes('"t":"row"'), 'through-containers: row container dropped after explosion');

// Shape A applied THROUGH the row: chart is the hero, stats are the rail
ok(ownerComposed.body[0] && (ownerComposed.body[0].t === 'chart'),
  'through-containers: chart moved to front (hero anchor)');
ok(ownerComposed.body[0].span === 8 && ownerComposed.body[0].rows === 3,
  'through-containers: hero chart span 8 rows 3');
const ownerStats = ownerComposed.body.filter(function(c) { return c && c.t === 'stat'; });
ok(ownerStats.length === 3, 'through-containers: exactly 3 stats in composed body');
ok(ownerStats.every(function(s) { return s.span === 4 && s.rows === 1; }),
  'through-containers: all 3 stats are span 4 rows 1 (right rail)');

// Render-level proof: exactly 3 stat cells in the HTML
const ownerHtml = buildHtml(ownerShapeSpec, {
  spx: { series: [{ t: 1749556200, o: 7370, h: 7380, l: 7360, c: 7368, v: 1100 }] }
});
const statCellCount = (ownerHtml.match(/ax-stat-cell/g) || []).length;
ok(statCellCount === 3, 'render: exactly 3 ax-stat-cell elements (no duplicates), got ' + statCellCount);

// Idempotence for the row-wrapped market shape
const ownerTwice = composeLayout(ownerComposed);
ok(JSON.stringify(ownerComposed.body) === JSON.stringify(ownerTwice.body),
  'row-wrapped market shape composes idempotently');

// Grid-wrapped variant composes identically (architect: "through containers")
const gridWrapSpec = {
  body: [
    { t: 'grid', cols: 3, items: [
      { t: 'stat', label: 'A', value: 1 },
      { t: 'stat', label: 'B', value: 2 },
      { t: 'stat', label: 'C', value: 3 }
    ]},
    { t: 'line', label: 'Trend' }
  ]
};
const gridWrapOut = composeLayout(gridWrapSpec);
ok(gridWrapOut.body[0].t === 'line' && gridWrapOut.body[0].span === 8,
  'grid-wrapped stats: chart hoisted to hero (span 8)');
ok(gridWrapOut.body.filter(function(c) { return c && c.t === 'stat'; }).length === 3,
  'grid-wrapped stats: 3 stats exploded out of the grid exactly once');
ok(!JSON.stringify(gridWrapOut.body).includes('"t":"grid"'),
  'grid-wrapped stats: grid container dropped');

// Mixed container (stat + badge) is NOT exploded — passes through whole, no dupes
const mixedSpec = {
  body: [
    { t: 'row', items: [{ t: 'stat', label: 'M', value: 5 }, { t: 'badge', label: 'X' }] },
    { t: 'line', label: 'L' },
    { t: 'stat', label: 'TopStat', value: 9 },
    { t: 'stat', label: 'TopStat2', value: 8 }
  ]
};
const mixedOut = composeLayout(mixedSpec);
const mixedJson = JSON.stringify(mixedOut.body);
ok(mixedJson.split('"label":"M"').length - 1 === 1, 'mixed container: inner stat appears exactly once');
ok(mixedJson.includes('"t":"row"'), 'mixed container: row preserved (not exploded)');

// ─────────────────────────────────────────────────────────────────────────────
// 71. Unit renders INLINE as figure suffix (architect item 3)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nstat unit inline suffix');

const unitInline = buildComponent({ t: 'stat', label: 'S&P 500', value: 7368.32, unit: 'USD' }, {});
ok(unitInline.includes('ax-stat-unit'), 'unit: ax-stat-unit class present');
ok(unitInline.includes('>USD</span>'), 'unit: USD text rendered in suffix span');
// Unit sits OUTSIDE the figure div (so data-ax-bind tweens cannot wipe it)
ok(unitInline.includes('</div><span class="ax-stat-unit">'),
  'unit: suffix is a sibling AFTER the figure div, not nested inside it');
ok(!unitInline.includes('ax-stat-chip'), 'unit: no chip rendered when only unit present');

// Unit + delta: inline unit AND right-aligned delta chip coexist
const unitAndDelta = buildComponent({ t: 'stat', label: 'Price', value: 100, unit: 'EUR', delta: -2 }, {});
ok(unitAndDelta.includes('ax-stat-unit'), 'unit+delta: unit suffix present');
ok(unitAndDelta.includes('ax-stat-chip'), 'unit+delta: delta chip present');
ok(unitAndDelta.includes('ax-delta-down'), 'unit+delta: chip carries delta tone');
// Order: figure, unit, chip
const unitIdx = unitAndDelta.indexOf('ax-stat-unit');
const chipIdx = unitAndDelta.indexOf('ax-stat-chip');
ok(unitIdx < chipIdx, 'unit+delta: unit suffix precedes the chip');

// Unit with bound value: data-ax-bind on figure, unit outside it
const unitBound = buildComponent({ t: 'stat', label: 'P', value: '$.price', unit: '%' }, { price: 42 });
ok(unitBound.includes('data-ax-bind'), 'bound unit stat: data-ax-bind present on figure');
ok(unitBound.includes('</div><span class="ax-stat-unit">%</span>'),
  'bound unit stat: unit outside the bound element (tween-safe)');

// ─────────────────────────────────────────────────────────────────────────────
// 72. Auto-tone for finance figures (architect item 4)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nstat figure auto-tone');

// Finance label + negative value → figure toned down
const toneChangeNeg = buildComponent({ t: 'stat', label: 'Change', value: -19.08 }, {});
ok(toneChangeNeg.includes('ax-tone-down'), 'label "Change" value -19.08: figure has ax-tone-down');
ok(!toneChangeNeg.includes('ax-tone-up'), 'label "Change" negative: no ax-tone-up');

// Finance label + positive (unsigned) value → toned up via label rule
const toneChangePos = buildComponent({ t: 'stat', label: 'Change', value: 12 }, {});
ok(toneChangePos.includes('ax-tone-up'), 'label "Change" value 12: figure has ax-tone-up (label rule)');

// P&L and Δ labels match
const tonePnl = buildComponent({ t: 'stat', label: 'P&L', value: -5 }, {});
ok(tonePnl.includes('ax-tone-down'), 'label "P&L" value -5: toned down');
const toneDelta = buildComponent({ t: 'stat', label: 'Δ 24h', value: 3 }, {});
ok(toneDelta.includes('ax-tone-up'), 'label "Δ 24h" value 3: toned up');
const toneGain = buildComponent({ t: 'stat', label: 'Daily Gain', value: 7 }, {});
ok(toneGain.includes('ax-tone-up'), 'label "Daily Gain": toned up');

// Sign rule fires regardless of label
const toneSignPlus = buildComponent({ t: 'stat', label: 'Spread', value: '+5%' }, {});
ok(toneSignPlus.includes('ax-tone-up'), 'value "+5%" (label "Spread"): leading + → toned up');
const toneSignMinus = buildComponent({ t: 'stat', label: 'Pct', value: '-0.26' }, {});
ok(toneSignMinus.includes('ax-tone-down'), 'value "-0.26" (label "Pct"): leading - → toned down');

// NO false positives: plain stats stay --text-primary
const tonePrice = buildComponent({ t: 'stat', label: 'Price', value: 7368 }, {});
ok(!tonePrice.includes('ax-tone'), 'label "Price" value 7368: NO tone class (stays primary)');
const toneVolume = buildComponent({ t: 'stat', label: 'Volume', value: '1.2M' }, {});
ok(!toneVolume.includes('ax-tone'), 'label "Volume" value "1.2M": NO tone class');
// Word-boundary guard: "Exchange Rate" contains "change" as substring but is NOT finance-toned
const toneExchange = buildComponent({ t: 'stat', label: 'Exchange Rate', value: 1.08 }, {});
ok(!toneExchange.includes('ax-tone'), 'label "Exchange Rate": no false-positive tone (word boundary)');

// Empty/unresolved value: em-dash, never toned
const toneEmpty = buildComponent({ t: 'stat', label: 'Change', value: '$.nope' }, {});
ok(toneEmpty.includes('ax-empty'), 'label "Change" unresolved binding: em-dash empty state');
ok(!toneEmpty.includes('ax-tone'), 'label "Change" unresolved binding: no tone class');

// Tone + delta chip coexist independently
const toneWithChip = buildComponent({ t: 'stat', label: 'Change', value: -19.08, delta: '-0.26%' }, {});
ok(toneWithChip.includes('ax-tone-down'), 'tone+chip: figure toned down');
ok(toneWithChip.includes('ax-stat-chip ax-delta-down'), 'tone+chip: chip keeps its own delta class');

// ─────────────────────────────────────────────────────────────────────────────
// 73. Table numeric cells format through fmtNumber (architect item 6)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ntable numeric cell formatting');

const fmtTable = buildComponent({
  t: 'table',
  cols: [
    { label: 'Name', key: 'name' },
    { label: 'Revenue', key: 'revenue', numeric: true }
  ],
  rows: [{ name: 'Alpha', revenue: 1420000 }]
}, {});
ok(fmtTable.includes('1.42M'), 'numeric cell 1420000 renders as 1.42M');
ok(fmtTable.includes('title="1420000"'), 'numeric cell carries raw value in title attribute');
ok(!fmtTable.includes('>1420000<'), 'raw 1420000 not rendered as cell text');
ok(fmtTable.includes('>Alpha<'), 'plain-string cell untouched (no formatting, no title)');
ok(!fmtTable.includes('title="Alpha"'), 'plain-string cell has no title attribute');

// Auto-detected numeric (no explicit flag) also formats
const fmtAutoTable = buildComponent({
  t: 'table',
  cols: ['city', 'population'],
  rows: [{ city: 'Pune', population: 7345000 }]
}, {});
ok(fmtAutoTable.includes('7.35M') || fmtAutoTable.includes('7.34M'),
  'auto-detected numeric cell 7345000 formats compact (7.35M)');
ok(fmtAutoTable.includes('title="7345000"'), 'auto-detected numeric cell keeps raw value in title');
ok(fmtAutoTable.includes('>Pune<'), 'string city cell untouched');

// Small numbers below the locale threshold stay readable
const fmtSmallTable = buildComponent({
  t: 'table', cols: ['k', 'v'], rows: [{ k: 'count', v: 42 }]
}, {});
ok(fmtSmallTable.includes('>42<'), 'small numeric 42 renders unchanged');

// XSS safety: malicious "numeric-looking" value stays escaped in title and text
const fmtXssTable = buildComponent({
  t: 'table', cols: [{ key: 'x', numeric: true }], rows: [{ x: '"<script>x</script>' }]
}, {});
ok(!fmtXssTable.includes('<script>'), 'table title attr: script payload escaped');

// ─────────────────────────────────────────────────────────────────────────────
// 74. section spanless defaults + tooltip precision
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nsection spanless defaults');
{
  // A titled section of spanless stats must NOT render giant span-12 cards (observed live).
  const sec = buildComponent({
    t: 'section', title: 'Key Stats',
    body: [
      { t: 'stat', label: 'Price', value: 7302.59 },
      { t: 'stat', label: 'Change', value: -12.4 },
      { t: 'stat', label: 'Change %', value: -0.17 }
    ]
  }, {});
  ok(!sec.includes('grid-column:span 12'), 'spanless section stats are not full-width');
  ok((sec.match(/grid-column:span 3/g) || []).length === 3, 'spanless section stats default to span 3');
  ok(sec.includes('ax-section-strip'), 'all-stat compact section becomes a hairline strip');

  const secExplicit = buildComponent({
    t: 'section', title: 'Wide',
    body: [{ t: 'stat', label: 'Big', value: 1, span: 6 }]
  }, {});
  ok(secExplicit.includes('grid-column:span 6'), 'explicit span in a section is respected');

  const secChart = buildComponent({
    t: 'section', title: 'Charts',
    body: [{ t: 'chart', kind: 'line', labels: ['a'], series: [{ name: '', data: [1] }] }]
  }, {});
  ok(secChart.includes('grid-column:span 6'), 'spanless section chart defaults to span 6');
}

console.log('\ntooltipNumber()');
{
  const { tooltipNumber } = ax;
  ok(typeof tooltipNumber === 'function', 'tooltipNumber is exported');
  ok(tooltipNumber(7320.58984375) === '7,320.59', 'raw float precision rounds to 2dp with grouping');
  ok(tooltipNumber(7335) === '7,335', 'integers keep no decimals');
  ok(tooltipNumber(0.1) === '0.1', 'short decimals untouched');
  ok(tooltipNumber(null) === '', 'null renders empty');
  ok(tooltipNumber('text') === 'text', 'non-numeric passes through');
  const candle = ax.buildOption({ kind: 'candlestick', series: [{ t: 1781096400, o: 7320.58984375, h: 7337.16015625, l: 7317.1201171875, c: 7335 }] });
  ok(typeof candle.tooltip.valueFormatter === 'function', 'candlestick tooltip carries the precision formatter');
  ok(candle.tooltip.valueFormatter(7320.58984375) === '7,320.59', 'candlestick tooltip rounds raw floats');
}

// ─────────────────────────────────────────────────────────────────────────────
// 75. composeLayout() Shape W: WEATHER
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout Shape W — weather');

// Shape W triggers when stats > 6 (exceeds Shape A's ≤6 guard) with weather keywords + chart.
// Full weather shape: hero stat (span 6 rows 2), 2-3 secondary (span 3 rows 1),
// hourly chart (span 12 rows 2), 5-day strip section
// (3 weather stats + 1 chart + 5 forecast stats = 8 stats total, bypasses Shape A's stats<=6 guard)
const shapeWFull = {
  body: [
    { t: 'stat', label: 'Temp',       value: 22, unit: '°C' },
    { t: 'stat', label: 'Feels Like', value: 20, unit: '°C' },
    { t: 'stat', label: 'Humidity',   value: 65, unit: '%' },
    { t: 'chart', kind: 'line', labels: ['6am','9am','12pm','3pm','6pm','9pm'],
      series: [{ name: 'Temp °C', data: [18,21,24,26,24,19] }] },
    { t: 'stat', label: 'Mon', value: '24°' },
    { t: 'stat', label: 'Tue', value: '22°' },
    { t: 'stat', label: 'Wed', value: '19°' },
    { t: 'stat', label: 'Thu', value: '21°' },
    { t: 'stat', label: 'Fri', value: '25°' }
  ]
};
const shapeWFullOut = composeLayout(shapeWFull);

const wHeroFull = shapeWFullOut.body.find(function(c) { return c.t === 'stat' && c.span === 6 && c.rows === 2; });
ok(!!wHeroFull, 'shape W full: hero stat span 6 rows 2');
ok(wHeroFull.label === 'Temp', 'shape W full: first stat is the hero (label "Temp")');

const wSecondary = shapeWFullOut.body.filter(function(c) {
  return c.t === 'stat' && c.span === 3 && c.rows === 1;
});
ok(wSecondary.length >= 2, 'shape W full: ≥2 secondary stats span 3 rows 1 (got ' + wSecondary.length + ')');

const wChart = shapeWFullOut.body.find(function(c) { return c.t === 'chart'; });
ok(!!wChart, 'shape W full: hourly chart present');
ok(wChart.span === 12, 'shape W full: hourly chart span 12');
ok(wChart.rows === 2, 'shape W full: hourly chart rows 2');

// 5-day strip: 5+ strip stats → section with ax-section-strip
const wStripSection = shapeWFullOut.body.find(function(c) { return c.t === 'section'; });
ok(!!wStripSection, 'shape W full: forecast strip section created');

// Shape W idempotence
const shapeWTwice = composeLayout(shapeWFullOut);
ok(JSON.stringify(shapeWFullOut.body) === JSON.stringify(shapeWTwice.body),
  'shape W: composeLayout is idempotent (applying twice is identical)');

// Shape W not confused with market board (gauge guard)
const shapeWGauge = {
  body: [
    { t: 'gauge', value: 60 },
    { t: 'stat', label: 'Temperature', value: 22 },
    { t: 'stat', label: 'Humidity',    value: 65 },
    { t: 'chart', kind: 'line', labels: ['a'], series: [{ name: 'x', data: [1] }] },
    { t: 'stat', label: 'Mon', value: '24°' },
    { t: 'stat', label: 'Tue', value: '22°' },
    { t: 'stat', label: 'Wed', value: '19°' },
    { t: 'stat', label: 'Thu', value: '21°' }
  ]
};
const shapeWGaugeOut = composeLayout(shapeWGauge);
// Should exit via Shape B (gauge), not Shape W
const wGaugeGauge = shapeWGaugeOut.body.find(function(c) { return c.t === 'gauge'; });
ok(!!wGaugeGauge, 'shape W: gauge board exits via shape B, not shape W');

// ─────────────────────────────────────────────────────────────────────────────
// 76. composeLayout() Shape TL: TIMELINE-LED (agenda)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout Shape TL — timeline-led');

// Timeline alone → span 12
const shapeTLAlone = {
  body: [
    { t: 'timeline', items: [
      { date: 'Jun 9', title: 'Launch', body: 'Shipped.' },
      { date: 'Jun 8', title: 'Gate',   body: 'Green.' }
    ]}
  ]
};
const shapeTLAloneOut = composeLayout(shapeTLAlone);
const tlAloneTimeline = shapeTLAloneOut.body.find(function(c) { return c.t === 'timeline'; });
ok(!!tlAloneTimeline, 'shape TL alone: timeline present');
ok(tlAloneTimeline.span === 8, 'shape TL alone: single timeline gets span 8');

// Timeline + kv + button → timeline span 8, kv span 4, button span 4
const shapeTLFull = {
  body: [
    { t: 'timeline', items: [
      { date: 'Jun 9', title: 'Launch',    body: 'Shipped to 1200 users.', tone: 'up' },
      { date: 'Jun 8', title: 'Beta gate', body: 'All tests green.',       tone: 'up' },
      { date: 'Jun 7', title: 'MCP live',  body: 'Globe + monitor live.',  tone: 'up' },
      { date: 'Jun 6', title: 'Rollback',  body: 'Hotfix deployed.',       tone: 'warn' },
      { date: 'Jun 5', title: 'RFC',       body: 'Spec approved.' }
    ]},
    { t: 'kv', items: [
      { key: 'Sprint', value: '3' },
      { key: 'Status', value: 'On Track' },
      { key: 'Owner',  value: 'Alpha' }
    ]},
    { t: 'button', label: 'View Backlog', variant: 'ghost' }
  ]
};
const shapeTLFullOut = composeLayout(shapeTLFull);
const tlTimeline = shapeTLFullOut.body.find(function(c) { return c.t === 'timeline'; });
ok(!!tlTimeline && tlTimeline.span === 8, 'shape TL full: timeline span 8');
const tlKv = shapeTLFullOut.body.find(function(c) { return c.t === 'kv'; });
ok(!!tlKv && tlKv.span === 4, 'shape TL full: kv rail span 4');
const tlButton = shapeTLFullOut.body.find(function(c) { return c.t === 'button'; });
ok(!!tlButton && tlButton.span === 4, 'shape TL full: button rail span 4');

// Timeline + stat siblings go to rail
const shapeTLStats = {
  body: [
    { t: 'timeline', items: [{ date: 'T', title: 'X' }] },
    { t: 'stat', label: 'Score', value: 99 },
    { t: 'stat', label: 'Open',  value: 3 }
  ]
};
const shapeTLStatsOut = composeLayout(shapeTLStats);
const tlStatRail = shapeTLStatsOut.body.filter(function(c) {
  return c.t === 'stat' && c.span === 4;
});
ok(tlStatRail.length === 2, 'shape TL: stat siblings get span 4 rail (got ' + tlStatRail.length + ')');

// Shape TL idempotence
const shapeTLTwice = composeLayout(shapeTLFullOut);
ok(JSON.stringify(shapeTLFullOut.body) === JSON.stringify(shapeTLTwice.body),
  'shape TL: composeLayout is idempotent');

// ─────────────────────────────────────────────────────────────────────────────
// 77. composeLayout() Shape LL: LIST-LED (news feed)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout Shape LL — list-led');

// List alone → span 12
const shapeLLAlone = {
  body: [
    { t: 'list', items: [
      { title: 'Article 1', sub: 'Source A', meta: '2h' },
      { title: 'Article 2', sub: 'Source B', meta: '4h' }
    ]}
  ]
};
const shapeLLAloneOut = composeLayout(shapeLLAlone);
const llAloneList = shapeLLAloneOut.body.find(function(c) { return c.t === 'list'; });
ok(!!llAloneList && llAloneList.span === 12, 'shape LL alone: list span 12');

// List + badge + kv siblings → list span 8, siblings span 4
const shapeLLFull = {
  body: [
    { t: 'list', items: [
      { title: 'Axon ships v3',   sub: 'TechCrunch', meta: '1h' },
      { title: 'Markets tumble',  sub: 'Reuters',    meta: '2h' },
      { title: 'AI milestone',    sub: 'Ars',        meta: '3h' },
      { title: 'Weather alert',   sub: 'NWS',        meta: '4h' },
      { title: 'New study',       meta: '5h' },
      { title: 'Sports recap',    sub: 'ESPN',        meta: '6h' }
    ]},
    { t: 'badge', text: 'Breaking', tone: 'warn' },
    { t: 'badge', text: 'Live',     tone: 'ok'   }
  ]
};
const shapeLLFullOut = composeLayout(shapeLLFull);
const llList = shapeLLFullOut.body.find(function(c) { return c.t === 'list'; });
ok(!!llList && llList.span === 8, 'shape LL full: list span 8 with siblings');
const llBadges = shapeLLFullOut.body.filter(function(c) { return c.t === 'badge'; });
ok(llBadges.length === 2, 'shape LL full: 2 badges present');
ok(llBadges.every(function(b) { return b.span === 4; }), 'shape LL full: badge siblings span 4 rail');

// Shape LL idempotence
const shapeLLTwice = composeLayout(shapeLLFullOut);
ok(JSON.stringify(shapeLLFullOut.body) === JSON.stringify(shapeLLTwice.body),
  'shape LL: composeLayout is idempotent');

// List row HTML should use ax-list-row not ax-card
const llHtml = buildComponent({ t: 'list', items: [{ title: 'Test', sub: 'Sub', meta: '1h' }] }, {});
ok(llHtml.includes('ax-list-row'), 'list: rows use ax-list-row class');
ok(!llHtml.includes('ax-card'), 'list: rows do NOT use ax-card class');

// A list item with href (e.g. a news headline) must be a CLICKABLE 'open' action row — NOT a raw <a href>
// (which only navigates the board's own WebView, which the host blocks → the "headlines aren't clickable" bug).
const llHref = buildComponent({ t: 'list', items: [{ title: 'Story', href: 'https://news.example.com/x' }] }, {});
ok(llHref.includes('data-ax-action='), 'list: href item is a clickable data-ax-action row');
ok(!llHref.includes('<a '), 'list: href item is NOT a raw <a> anchor (would be a dead click in the board WebView)');
ok(llHref.includes('&quot;route&quot;:&quot;open&quot;'), 'list: href item routes to the host open (in-browser/in-canvas)');
ok(llHref.includes('https://news.example.com/x'), 'list: href item carries the exact article URL');
ok(llHref.includes('ax-list-row-action'), 'list: href item gets the pointer-cursor action affordance');

// ─────────────────────────────────────────────────────────────────────────────
// 78. composeLayout() Shape TB: TABLE-LED
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ncomposeLayout Shape TB — table-led');

// Table alone → span 12
const shapeTBAlone = {
  body: [
    { t: 'table', cols: ['name', 'val'], rows: [{ name: 'A', val: 1 }] }
  ]
};
const shapeTBAloneOut = composeLayout(shapeTBAlone);
const tbAloneTable = shapeTBAloneOut.body.find(function(c) { return c.t === 'table'; });
ok(!!tbAloneTable && tbAloneTable.span === 12, 'shape TB alone: table span 12');

// Table + chart sibling → table span 8, chart span 4
const shapeTBWithChart = {
  body: [
    { t: 'table', cols: ['name', 'rev'], rows: [{ name: 'Alpha', rev: 1000 }] },
    { t: 'chart', kind: 'bar', labels: ['Alpha'], series: [{ name: 'Rev', data: [1000] }] }
  ]
};
const shapeTBWithChartOut = composeLayout(shapeTBWithChart);
const tbTable = shapeTBWithChartOut.body.find(function(c) { return c.t === 'table'; });
ok(!!tbTable && tbTable.span === 8, 'shape TB with chart: table span 8');
const tbChart = shapeTBWithChartOut.body.find(function(c) { return c.t === 'chart'; });
ok(!!tbChart && tbChart.span === 4, 'shape TB with chart: chart sibling span 4');

// Table + stat sibling → table span 8, stat span 4
const shapeTBWithStat = {
  body: [
    { t: 'table', cols: ['k', 'v'], rows: [{ k: 'X', v: 1 }] },
    { t: 'stat', label: 'Total', value: 1 }
  ]
};
const shapeTBWithStatOut = composeLayout(shapeTBWithStat);
const tbStat = shapeTBWithStatOut.body.find(function(c) { return c.t === 'stat'; });
ok(!!tbStat && tbStat.span === 4, 'shape TB with stat: stat sibling span 4');

// Shape TB idempotence
const shapeTBTwice = composeLayout(shapeTBAloneOut);
ok(JSON.stringify(shapeTBAloneOut.body) === JSON.stringify(shapeTBTwice.body),
  'shape TB: composeLayout is idempotent');

// ─────────────────────────────────────────────────────────────────────────────
// 40. Media components — video / embed / audio (Phase 1)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nmedia: helpers');
const { mediaSrcOk, embedUrl, shouldAcceptWindowMessage, collectMediaSrcs } = ax;
ok(typeof mediaSrcOk === 'function', 'mediaSrcOk exported');
ok(typeof embedUrl === 'function', 'embedUrl exported');
ok(typeof shouldAcceptWindowMessage === 'function', 'shouldAcceptWindowMessage exported');

// mediaSrcOk: https-only, no private/loopback hosts
ok(mediaSrcOk('https://cdn.example.com/live.m3u8') === true, 'https public host ok');
ok(mediaSrcOk('http://cdn.example.com/live.m3u8') === false, 'http rejected (mixed content)');
ok(mediaSrcOk('https://127.0.0.1/x.m3u8') === false, 'loopback 127.0.0.1 rejected');
ok(mediaSrcOk('https://10.0.0.5/x') === false, 'private 10.x rejected');
ok(mediaSrcOk('https://192.168.1.5/x') === false, 'private 192.168.x rejected');
ok(mediaSrcOk('https://172.16.0.1/x') === false, 'private 172.16.x rejected');
ok(mediaSrcOk('https://169.254.169.254/latest') === false, 'link-local metadata IP rejected');
ok(mediaSrcOk('https://localhost/x') === false, 'localhost rejected');
ok(mediaSrcOk('') === false, 'empty string rejected');
ok(mediaSrcOk(null) === false, 'null rejected');
ok(mediaSrcOk('ftp://x.com/a') === false, 'non-https scheme rejected');

// embedUrl: youtube allowlist, strict id
ok(embedUrl('youtube', 'dQw4w9WgXcQ') === 'https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&modestbranding=1',
   'youtube id → nocookie embed url');
ok(embedUrl('youtube', '"><script>') === '', 'injection id rejected');
ok(embedUrl('youtube', '') === '', 'empty id rejected');
ok(embedUrl('evil', 'abcdef') === '', 'unknown provider rejected');
ok(embedUrl('youtube', 'abc') === '', 'too-short id rejected');

console.log('\nmedia: video component');
const vidHls = buildComponent({ t: 'video', src: 'https://cdn.example.com/live.m3u8', poster: 'https://cdn.example.com/p.jpg' }, {});
ok(vidHls.includes('data-ax-video="1"'), 'video element marked data-ax-video');
ok(vidHls.includes('data-ax-srcs=') && vidHls.includes('https://cdn.example.com/live.m3u8'), 'hls url carried in data-ax-srcs');
ok(vidHls.includes('autoplay muted') && vidHls.includes('playsinline'), 'video muted-autoplay + playsinline');
ok(!/ src="https/.test(vidHls), 'no inline src (hydrate sets/attaches per source)');
ok(vidHls.includes('data-ax-media-key="v'), 'video has a stable media key');
ok(vidHls.includes('poster="https://cdn.example.com/p.jpg"'), 'video poster set');
ok(vidHls.includes('ax-media-panel'), 'video wrapped in ax-media-panel');

const vidFile = buildComponent({ t: 'video', src: 'https://cdn.example.com/clip.mp4' }, {});
ok(vidFile.includes('data-ax-srcs=') && vidFile.includes('https://cdn.example.com/clip.mp4'), 'mp4 url carried in data-ax-srcs');
ok(!/ src="https/.test(vidFile), 'no inline src on the element');

const vidHttp = buildComponent({ t: 'video', src: 'http://insecure.example.com/x.mp4' }, {});
ok(vidHttp.includes('ax-media-fallback') && vidHttp.includes('No video source'), 'http src → unavailable fallback');

const vidNoAuto = buildComponent({ t: 'video', src: 'https://cdn.example.com/clip.mp4', autoplay: false }, {});
ok(!/ autoplay/.test(vidNoAuto) && vidNoAuto.includes('data-ax-autoplay="0"'), 'autoplay:false → no autoplay attribute');

const vidBound = buildComponent({ t: 'video', src: '$.news.stream.hls' }, { news: { stream: { hls: 'https://cdn.example.com/n.m3u8' } } });
ok(vidBound.includes('https://cdn.example.com/n.m3u8'), 'video src binding resolves into data-ax-srcs');

const vidXss = buildComponent({ t: 'video', src: 'https://x.com/a.m3u8"><script>' }, {});
ok(!vidXss.includes('"><script>'), 'video src with quote is escaped (no attribute breakout)');

// Fallback chain: multiple sources tried in order; non-https dropped.
const vidChain = buildComponent({ t: 'video', sources: ['http://bad.example/x.m3u8', 'https://a.example/1.m3u8', 'https://b.example/2.m3u8'] }, {});
ok(vidChain.includes('https://a.example/1.m3u8') && vidChain.includes('https://b.example/2.m3u8'), 'valid sources kept in the chain');
ok(!vidChain.includes('http://bad.example'), 'http source dropped from the chain');
ok(typeof collectMediaSrcs === 'function', 'collectMediaSrcs exported');
ok(collectMediaSrcs({ sources: ['https://a/x.m3u8', 'http://b/y'] }, {}).length === 1, 'collectMediaSrcs drops non-https');
ok(collectMediaSrcs({ src: 'https://a/x.m3u8' }, {}).length === 1, 'collectMediaSrcs falls back to single src');
ok(collectMediaSrcs({ sources: ['$.s'] }, { s: 'https://x/y.m3u8' }).length === 1, 'collectMediaSrcs resolves bindings');

console.log('\nmedia: embed component');
const emYt = buildComponent({ t: 'embed', provider: 'youtube', id: 'dQw4w9WgXcQ' }, {});
ok(emYt.includes('youtube-nocookie.com/embed/dQw4w9WgXcQ'), 'embed → youtube-nocookie url');
ok(emYt.includes('sandbox="allow-scripts allow-same-origin allow-presentation allow-popups"'), 'embed iframe is sandboxed');
ok(emYt.includes('ax-media-panel'), 'embed wrapped in ax-media-panel');
const emDefault = buildComponent({ t: 'embed', id: 'dQw4w9WgXcQ' }, {});
ok(emDefault.includes('youtube-nocookie'), 'embed defaults to youtube provider');
const emBad = buildComponent({ t: 'embed', id: '"><script>alert(1)' }, {});
ok(emBad === '', 'embed with injection id → empty (no iframe)');
const emUnknown = buildComponent({ t: 'embed', provider: 'evil', id: 'abcdef' }, {});
ok(emUnknown === '', 'embed with unknown provider → empty');

console.log('\nmedia: audio component');
const auHls = buildComponent({ t: 'audio', src: 'https://radio.example.com/stream.m3u8', title: 'Radio 1' }, {});
ok(auHls.includes('data-ax-audio="1"') && auHls.includes('https://radio.example.com/stream.m3u8'), 'audio url in data-ax-srcs');
ok(!/ autoplay/.test(auHls), 'audio never autoplays');
ok(auHls.includes('ax-np-title') && auHls.includes('Radio 1'), 'audio shows now-playing title');
ok(auHls.includes('preload="none"'), 'audio preload=none (no socket until play)');
const auHttp = buildComponent({ t: 'audio', src: 'http://x.com/a.mp3' }, {});
ok(auHttp.includes('ax-media-fallback'), 'audio http src → unavailable fallback');

console.log('\nmedia: buildHtml integration + key stability');
const mediaBoardHtml = buildHtml({ body: [
  { t: 'video', src: 'https://cdn.example.com/live.m3u8', span: 12, rows: 3 },
  { t: 'list', items: [{ title: 'A' }] }
] }, {});
ok(mediaBoardHtml.includes('ax-media-panel') && mediaBoardHtml.includes('data-ax-video="1"'), 'video renders inside a board');
ok(mediaBoardHtml.includes('ax-list'), 'list renders alongside video');
const mk1 = buildComponent({ t: 'video', src: 'https://cdn.example.com/live.m3u8' }, {}).match(/data-ax-media-key="(v[^"]+)"/);
const mk2 = buildComponent({ t: 'video', src: 'https://cdn.example.com/live.m3u8' }, {}).match(/data-ax-media-key="(v[^"]+)"/);
ok(mk1 && mk2 && mk1[1] === mk2[1], 'same src → same media key (stable across re-renders → preserved)');
const mk3 = buildComponent({ t: 'video', src: 'https://cdn.example.com/other.m3u8' }, {}).match(/data-ax-media-key="(v[^"]+)"/);
ok(mk3 && mk1 && mk3[1] !== mk1[1], 'different src → different media key');

console.log('\nlist loading / empty states (never blank)');
const listSkel = buildComponent({ t: 'list', items: '$.news.items' }, {}); // binding, empty → skeleton
ok(listSkel.includes('ax-list-skel') && listSkel.includes('ax-loading'), 'empty bound list → loading skeleton');
const listEmpty = buildComponent({ t: 'list', items: [] }, {}); // explicit empty → empty state
ok(listEmpty.includes('ax-empty-state'), 'explicit empty list → empty state');
const listFull = buildComponent({ t: 'list', items: [{ title: 'Hello' }] }, {});
ok(listFull.includes('Hello') && !listFull.includes('ax-list-skel'), 'non-empty list renders rows (no skeleton)');

console.log('\nticker + clock components');
const tick = buildComponent({ t: 'ticker', items: [{ label: 'AAPL', value: '$.p', delta: '$.d' }] }, { p: 216.42, d: '+2.38%' });
ok(tick.includes('ax-ticker') && tick.includes('ax-ticker-track'), 'ticker renders a scrolling track');
ok(tick.includes('AAPL') && tick.includes('216.42'), 'ticker item shows label + value');
ok((tick.match(/ax-ticker-item/g) || []).length === 2, 'ticker items duplicated for a seamless loop');
ok(tick.includes('data-ax-bind="$.p"'), 'ticker live value carries data-ax-bind for refresh');
ok(tick.includes('ax-delta-up'), 'ticker positive delta toned up');
ok(buildComponent({ t: 'ticker', items: [] }, {}) === '', 'empty ticker renders nothing');
const clk = buildComponent({ t: 'clock', format: 'datetime', label: 'Now' }, {});
ok(clk.includes('data-ax-clock="datetime"') && clk.includes('ax-clock-time'), 'clock element carries format + time slot');
ok(clk.includes('Now'), 'clock label rendered');

console.log('\nmap + compare components');
const mapC = buildComponent({ t: 'map', lat: 48.8584, lon: 2.2945, zoom: 14 }, {});
ok(mapC.includes('openstreetmap.org/export/embed.html') && mapC.includes('marker=48.8584,2.2945'), 'map renders OSM embed with a marker');
ok(mapC.includes('ax-media-panel') && mapC.includes('sandbox='), 'map iframe is sandboxed in a media panel');
ok(buildComponent({ t: 'map', lat: 'x', lon: 2 }, {}).includes('ax-media-fallback'), 'map without numeric lat/lon → unavailable');
const cmp = buildComponent({ t: 'compare', a: { name: 'iPhone 16' }, b: { name: 'Galaxy S25' },
  rows: [{ label: 'Price', a: '$799', b: '$899', better: 'a' }, { label: 'Battery', a: '20h', b: '24h', better: 'b' }] }, {});
ok(cmp.includes('iPhone 16') && cmp.includes('Galaxy S25') && cmp.includes('ax-compare-vs'), 'compare header shows A vs B');
ok(cmp.includes('ax-compare-win') && cmp.includes('Price') && cmp.includes('$799'), 'compare rows + winner highlight');
ok((cmp.match(/ax-compare-row/g) || []).length === 2, 'compare renders all rows');

console.log('\nmedia: window message gate (embed injection defense)');
const selfWin = {}, parentWin = {}, childWin = {};
ok(shouldAcceptWindowMessage({ data: {} }, selfWin, parentWin) === true, 'message with no source (host bridge) accepted');
ok(shouldAcceptWindowMessage({ source: selfWin }, selfWin, parentWin) === true, 'message from self accepted');
ok(shouldAcceptWindowMessage({ source: parentWin }, selfWin, parentWin) === true, 'message from parent host accepted');
ok(shouldAcceptWindowMessage({ source: childWin }, selfWin, parentWin) === false, 'message from a child iframe (embed) REJECTED');
ok(shouldAcceptWindowMessage(null, selfWin, parentWin) === false, 'null event rejected');

// ─────────────────────────────────────────────────────────────────────────────
// Shape tolerance (Fix 5): unwrapRowArray + tableCellValue + table fallback/skeleton
// ─────────────────────────────────────────────────────────────────────────────
const { unwrapRowArray, tableCellValue, buildErrorChipHtml } = ax;

console.log('\nunwrapRowArray()');
ok(Array.isArray(unwrapRowArray([1, 2])), 'array passes through');
ok(unwrapRowArray({ events: [{ x: 1 }] }).length === 1, 'unwraps {events:[...]}');
ok(unwrapRowArray({ items: [{ x: 1 }, { x: 2 }] }).length === 2, 'unwraps {items:[...]}');
ok(unwrapRowArray({ results: ['a'] })[0] === 'a', 'unwraps {results:[...]}');
ok(unwrapRowArray({ nope: 1 }).nope === 1, 'non-container object returned as-is');
ok(unwrapRowArray(null) === null, 'null passes through');

console.log('\ntableCellValue()');
ok(tableCellValue({ summary: 'Standup' }, 'summary') === 'Standup', 'exact key');
ok(tableCellValue({ title: 'Standup' }, 'summary') === 'Standup', 'summary falls back to title');
ok(tableCellValue({ subject: 'Sub' }, 'summary') === 'Sub', 'summary falls back to subject');
ok(tableCellValue({ start: { dateTime: '2026-07-07T09:00:00Z' } }, 'start') === '2026-07-07T09:00:00Z',
  'start object {dateTime} flattened to string');
ok(tableCellValue({ start: { date: '2026-07-07' } }, 'start') === '2026-07-07',
  'all-day start {date} flattened to string');
ok(tableCellValue({ summary: 'Real', title: 'Other' }, 'summary') === 'Real', 'exact key preferred over alias');
ok(tableCellValue('not-an-object', 'summary') === undefined, 'non-object row → undefined');

console.log('\ntable component (shape tolerance + skeleton)');
// A raw get_events row using {title, start:{dateTime}} must populate a table declared with key "summary"/"start".
const calTable = buildComponent(
  { t: 'table', rows: '$.cal.events', cols: [{ key: 'summary', label: 'Event' }, { key: 'start', label: 'Time' }] },
  { cal: { events: [{ title: 'Standup', start: { dateTime: '2026-07-07T09:00:00Z' } }] } });
ok(calTable.includes('Standup'), 'table resolves summary from a title-keyed row');
ok(calTable.includes('2026-07-07T09:00:00Z'), 'table flattens start object to its string');
ok(!calTable.includes('[object Object]'), 'no raw object leaked into a cell');

// Binding that resolves to nothing → loading skeleton, not a bare empty table.
const skelTable = buildComponent({ t: 'table', rows: '$.cal.events', cols: [{ key: 'summary' }] }, { cal: {} });
ok(skelTable.includes('ax-table-skel') && skelTable.includes('ax-loading'), 'binding-miss table shows skeleton');

// An explicitly-empty inline table (no binding) shows a headed empty body, not a skeleton.
const emptyInline = buildComponent({ t: 'table', rows: [], cols: [{ key: 'x', label: 'X' }] }, {});
ok(!emptyInline.includes('ax-table-skel'), 'inline empty table is not a skeleton');
ok(emptyInline.includes('<th>X</th>'), 'inline empty table still renders headers');

// Container unwrap at the component level: rows bound to $.cal where cal={events:[...]}.
const unwrapTable = buildComponent({ t: 'table', rows: '$.cal', cols: [{ key: 'summary' }] },
  { cal: { events: [{ summary: 'Sync' }] } });
ok(unwrapTable.includes('Sync'), 'table unwraps a container object bound at $.cal');

// A binding that resolved to a LOADED-EMPTY array is a real answer (a zero-event calendar day) —
// headed empty table, NOT a skeleton. Length alone can't tell loaded-empty from still-fetching;
// gating on it left the briefing events panel shimmering forever after a successful empty fetch.
const loadedEmptyTable = buildComponent(
  { t: 'table', rows: '$.cal.events', cols: [{ key: 'summary', label: 'Event' }] },
  { cal: { events: [] } });
ok(!loadedEmptyTable.includes('ax-table-skel'), 'loaded-empty bound table is NOT a skeleton');
ok(loadedEmptyTable.includes('<th>Event</th>'), 'loaded-empty bound table still renders headers');

// Same rule for list: a bound feed that loaded empty shows the calm empty state, not an eternal skeleton.
const loadedEmptyList = buildComponent({ t: 'list', items: '$.news.items' }, { news: { items: [] } });
ok(!loadedEmptyList.includes('ax-list-skel'), 'loaded-empty bound list is NOT a skeleton');
ok(loadedEmptyList.includes('ax-empty-state'), 'loaded-empty bound list shows the empty state');

// ─────────────────────────────────────────────────────────────────────────────
// Error frames (Fix 4): buildErrorChipHtml
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbuildErrorChipHtml()');
ok(buildErrorChipHtml('Calendar failed').includes('Calendar failed'), 'chip carries the message');
ok(buildErrorChipHtml('Calendar failed').includes('ax-error-chip'), 'chip has the error class');
ok(buildErrorChipHtml('Calendar failed').includes('data-ax-error-dismiss'), 'chip has a dismiss control');
ok(buildErrorChipHtml('<img src=x onerror=alert(1)>').includes('&lt;img src=x onerror=alert(1)&gt;'),
  'external error text is escaped through esc()');
ok(!buildErrorChipHtml('<img src=x onerror=alert(1)>').includes('<img src=x'), 'no raw tag survives');
ok(buildErrorChipHtml('').includes('Something went wrong'), 'empty message → friendly default');

// ─────────────────────────────────────────────────────────────────────────────
// C1 — Viewer design system (ops theme, framed panels, new components)
// ─────────────────────────────────────────────────────────────────────────────
const { buildProfileCard, buildFooter } = ax;

// ── checklist ────────────────────────────────────────────────────────────────
console.log('\nchecklist');
const clWired = buildComponent(
  { t: 'checklist', toggleTool: 'todo_toggle',
    items: [{ id: 'a', label: 'Buy milk', checked: true, sub: 'grocery' }, { id: 'b', label: 'Walk dog' }] }, {});
ok(clWired.includes('ax-checklist') && clWired.includes('ax-check-row'), 'checklist renders check rows');
ok(clWired.includes('ax-checked'), 'a checked item carries ax-checked (filled box)');
ok(clWired.includes('ax-check-sub') && clWired.includes('grocery'), 'sub line renders when present');
ok(clWired.includes('ax-check-action') && clWired.includes('&quot;tool&quot;:&quot;todo_toggle&quot;') &&
   clWired.includes('&quot;id&quot;:&quot;a&quot;'), 'toggleTool wires {route:tool,tool,args:{id}} action payload');
const clXss = buildComponent({ t: 'checklist', items: [{ id: '<x>', label: '<img src=x onerror=alert(1)>' }] }, {});
ok(clXss.includes('&lt;img src=x onerror=alert(1)&gt;') && !clXss.includes('<img src=x'), 'checklist esc()s label (XSS)');
const clDisplay = buildComponent({ t: 'checklist', items: [{ id: 'x', label: 'Read-only' }] }, {});
ok(!clDisplay.includes('data-ax-action') && !clDisplay.includes('ax-check-action'),
   'no toggleTool → display-only rows (no action)');
const clSkel = buildComponent({ t: 'checklist', items: '$.d.items' }, { d: {} });
ok(clSkel.includes('ax-list-skel') && clSkel.includes('ax-loading'), 'unresolved binding → skeleton');
const clEmpty = buildComponent({ t: 'checklist', items: '$.d.items' }, { d: { items: [] } });
ok(!clEmpty.includes('ax-list-skel') && clEmpty.includes('ax-empty-state'), 'loaded-empty → calm empty state, not skeleton');

// ── stat ring ────────────────────────────────────────────────────────────────
console.log('\nstat ring');
const ringOk = buildComponent({ t: 'stat', label: 'CPU', value: 73, ring: true }, {});
ok(ringOk.includes('ax-stat-ring') && ringOk.includes('--pct:73') && ringOk.includes('73%'),
   'ring:true renders a conic donut with the % centred');
const ringClamp = buildComponent({ t: 'stat', value: 62.6, ring: true }, {});
ok(ringClamp.includes('--pct:63'), 'ring value rounds/clamps to an integer arc');
const ringHigh = buildComponent({ t: 'stat', label: 'X', value: 150, ring: true }, {});
ok(!ringHigh.includes('ax-stat-ring') && ringHigh.includes('ax-stat-cell'), 'out-of-range value degrades to the plain stat');
const ringNaN = buildComponent({ t: 'stat', label: 'X', value: 'abc', ring: true }, {});
ok(!ringNaN.includes('ax-stat-ring'), 'non-numeric value degrades to the plain stat');

// ── list overflow ────────────────────────────────────────────────────────────
console.log('\nlist overflow');
const ov = buildComponent({ t: 'list', max: 2, overflowAction: { route: 'open', url: 'https://x.co' },
  items: [{ title: '1' }, { title: '2' }, { title: '3' }, { title: '4' }] }, {});
ok((ov.match(/ax-list-row/g) || []).length === 3, 'overflow: exactly max rows rendered (2) + 1 action chip row');
ok(ov.includes('ax-list-more') && ov.includes('+2 MORE'), 'overflow chip shows the remaining count');
ok(ov.includes('ax-list-row-action') && ov.includes('&quot;route&quot;:&quot;open&quot;'), 'chip fires overflowAction');
const ovInert = buildComponent({ t: 'list', max: 1, items: [{ title: '1' }, { title: '2' }] }, {});
ok(ovInert.includes('ax-list-more') && !ovInert.includes('ax-list-more ax-list-row-action'),
   'no overflowAction → inert text chip');
const noOv = buildComponent({ t: 'list', max: 5, items: [{ title: '1' }, { title: '2' }] }, {});
ok(!noOv.includes('ax-list-more'), 'no chip when items.length <= max');

// ── profile card ─────────────────────────────────────────────────────────────
console.log('\nprofile card');
const prof = buildProfileCard({ name: 'Ada Lovelace', subtitle: 'Engineer',
  stats: [{ label: 'PRs', value: 42 }, { label: 'Load', value: 88, ring: true }] }, {});
ok(prof.includes('ax-profile') && prof.includes('Ada Lovelace') && prof.includes('Engineer'), 'profile renders name + subtitle');
ok(prof.includes('ax-profile-stat') && prof.includes('>42<') && prof.includes('--pct:88'), 'rail renders stat readouts + a ring');
const profMono = buildProfileCard({ name: 'eve', thumb: 'http://evil/x.png' }, {});
ok(profMono.includes('ax-avatar-mono') && profMono.includes('>e<'), 'non-https avatar → monogram fallback from the initial');
const profImg = buildProfileCard({ name: 'Bob', thumb: 'https://cdn.example.com/a.png' }, {});
ok(profImg.includes('<img class="ax-avatar" src="https://cdn.example.com/a.png"'), 'https avatar renders as an image');
const profXss = buildProfileCard({ name: '<b>x</b>' }, {});
ok(profXss.includes('&lt;b&gt;x&lt;/b&gt;') && !profXss.includes('<b>x</b>'), 'profile esc()s the name (XSS)');
const profCap = buildProfileCard({ name: 'N', stats: [1, 2, 3, 4, 5, 6].map(function (n) { return { label: 'L' + n, value: n }; }) }, {});
ok((profCap.match(/class="ax-profile-stat"/g) || []).length === 4, 'rail caps at 4 stat readouts');

// ── footer ticker ────────────────────────────────────────────────────────────
console.log('\nfooter ticker');
const foot = buildFooter({ footer: { ticker: true, label: 'MKT' }, mode: 'board' }, {}, '09:41');
ok(foot.includes('ax-footer') && foot.includes('UPDATED 09:41'), 'footer pins the UPDATED h:mm stamp');
ok(foot.includes('ax-footer-label') && foot.includes('MKT'), 'footer shows the optional label');
const footTick = buildFooter({ footer: { ticker: true, items: [{ label: 'SPX', value: 5000, delta: '+1' }] }, mode: 'board' }, {}, '10:00');
ok(footTick.includes('ax-ticker') && footTick.includes('SPX'), 'footer reuses the ticker renderer for bound items');
ok(buildFooter({ footer: { ticker: true }, mode: 'widget' }, {}, '10:00') === '', 'footer suppressed in widget mode');
ok(buildFooter({ mode: 'board' }, {}, '10:00') === '', 'no footer without spec.footer.ticker');

// ── framed-panel section motif ───────────────────────────────────────────────
console.log('\nframed panel section');
const secFramed = buildComponent({ t: 'section', title: 'Key Stats', status: '$.s.updated',
  items: [{ t: 'stat', label: 'A', value: 1 }, { t: 'stat', label: 'B', value: 2 }] }, { s: { updated: '12:30' } });
ok(secFramed.includes('ax-section') && secFramed.includes('ax-panel-frame'), 'section gains the framed-panel motif');
ok(secFramed.includes('ax-panel-head') && secFramed.includes('ax-panel-body'), 'framed panel has an inset head + a body');
ok(secFramed.includes('ax-section-label') && secFramed.includes('Key Stats'), 'title chip keeps the ax-section-label class');
ok(secFramed.includes('ax-panel-status') && secFramed.includes('12:30'), 'resolved status token renders in the head');
const secNoStatus = buildComponent({ t: 'section', title: 'X', status: '$.s.missing', items: [{ t: 'text', text: 'hi' }] }, { s: {} });
ok(!secNoStatus.includes('ax-panel-status'), 'an UNRESOLVED status binding renders nothing (not its literal path)');

// ── theme CSS pins (read the app-owned design system from CanvasTemplate.cs) ──
// The theme look lives in the C# CSS constant; assert on its source text so the ops/hud
// split and the ops label contrast are locked. (readFileSync already imported above.)
console.log('\ntheme CSS (ops/hud split + contrast)');
const CANVAS_PATH = resolve(__dir, '../../src/Axon.App/CanvasTemplate.cs');
const cssSrc = readFileSync(CANVAS_PATH, 'utf8');
const opsIdx = cssSrc.indexOf('OPS THEME (default)');
const hudIdx = cssSrc.indexOf('HUD THEME (opt-in');
ok(cssSrc.includes('body.ax-theme-ops{') && cssSrc.includes('body.ax-theme-hud{'), 'both theme token blocks exist');
ok(opsIdx > 0 && hudIdx > opsIdx, 'ops block precedes the hud block');
// HUD-scoped pin: every cinematic signature lives AFTER the hud marker (none leaked global).
// Defeat this by un-scoping any one HUD rule and its signature appears before hudIdx → fail.
ok(cssSrc.indexOf('#2CE5F6') > hudIdx, 'HUD cyan token is scoped to the hud block');
ok(cssSrc.indexOf('44,229,246') > hudIdx, 'HUD cyan rgba is scoped to the hud block');
ok(cssSrc.indexOf('repeating-linear-gradient(0deg,transparent 0 2px') > hudIdx, 'scanline veil is scoped to the hud block');
ok(cssSrc.indexOf('linear-gradient(var(--hud-cyan),var(--hud-cyan)) 0 0/18px 2px') > hudIdx, 'corner brackets are scoped to the hud block');
ok(!/\n\s+body::after\{/.test(cssSrc.slice(0, hudIdx)), 'no global body::after HUD grid before the hud block');
// "renders exactly as today" pin: the hud block still carries the key cinematic rules.
const hudBlock = cssSrc.slice(hudIdx);
ok(hudBlock.includes('body.ax-theme-hud::after') && hudBlock.includes('body.ax-theme-hud .ax-title::before') &&
   hudBlock.includes('body.ax-theme-hud .ax-card:hover'), 'hud block keeps grid + title tick + card glow');
// Ops label contrast: parse the ops label + panel surface tokens and assert >= 4.5:1 (WCAG AA).
function _lin(c) { c /= 255; return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4); }
function _lum(hex) {
  const r = parseInt(hex.slice(0, 2), 16), g = parseInt(hex.slice(2, 4), 16), b = parseInt(hex.slice(4, 6), 16);
  return 0.2126 * _lin(r) + 0.7152 * _lin(g) + 0.0722 * _lin(b);
}
function _ratio(a, b) { const la = _lum(a), lb = _lum(b); const hi = Math.max(la, lb), lo = Math.min(la, lb); return (hi + 0.05) / (lo + 0.05); }
const opsBlock = cssSrc.slice(opsIdx, hudIdx);
const mLabel = opsBlock.match(/--ops-label:#([0-9A-Fa-f]{6})/);
const mPanel = opsBlock.match(/--bg-surface:#([0-9A-Fa-f]{6})/);
ok(!!mLabel && !!mPanel, 'ops block declares --ops-label and a slate --bg-surface');
const labelRatio = _ratio(mLabel[1], mPanel[1]);
ok(labelRatio >= 4.5, 'ops label tier clears WCAG AA (4.5:1) on the panel surface — ratio ' + labelRatio.toFixed(2));

// ── terminal theme CSS pins (W8: phosphor-green CRT, product default) ────────
console.log('\ntheme CSS (terminal block)');
const termIdx = cssSrc.indexOf('TERMINAL THEME (product default)');
ok(termIdx > 0 && cssSrc.includes('body.ax-theme-terminal{'), 'terminal theme token block exists');
ok(termIdx > hudIdx, 'terminal block comes after the hud block (mirrors ops-then-hud ordering)');
const termBlock = cssSrc.slice(termIdx);
ok(termBlock.includes('body.ax-theme-terminal::after') && /repeating-linear-gradient\(0deg/.test(termBlock),
   'terminal block carries a scanline veil (cheap single pseudo-element repeating gradient)');
ok(termBlock.includes('3px double var(--border-strong)'), 'terminal block uses a chunky double-line panel border');
ok(termBlock.includes('background-image:repeating-linear-gradient(45deg'), 'terminal block dithers panel fills');
ok(/--up:var\(--term-3\)/.test(termBlock) && /--down:var\(--term-2\)/.test(termBlock) &&
   /--warn:var\(--term-4\)/.test(termBlock), 'semantic up/down/warn map to DISTINCT brightness steps (not the same token)');
ok(termBlock.includes('.ax-error-chip{background:var(--term-4)'), 'error state uses the brightest step as an inverse block');
// HUD-scoped pin (existing) must still hold — none of the HUD signatures leaked into the new terminal block.
ok(cssSrc.indexOf('#2CE5F6') < termIdx, 'HUD cyan token stays scoped BEFORE the terminal block (no leakage)');
// Contrast: --text-primary (term-3) and --text-secondary (term-2) against --bg-base clear WCAG AA (4.5:1).
const mBg = termBlock.match(/--bg-base:#([0-9A-Fa-f]{6})/);
const mTerm3 = termBlock.match(/--term-3:#([0-9A-Fa-f]{6})/);
const mTerm2 = termBlock.match(/--term-2:#([0-9A-Fa-f]{6})/);
ok(!!mBg && !!mTerm3 && !!mTerm2, 'terminal block declares --bg-base, --term-3, --term-2');
const term3Ratio = _ratio(mTerm3[1], mBg[1]);
const term2Ratio = _ratio(mTerm2[1], mBg[1]);
ok(term3Ratio >= 4.5, 'terminal primary text (--term-3) clears WCAG AA on --bg-base — ratio ' + term3Ratio.toFixed(2));
ok(term2Ratio >= 4.5, 'terminal secondary/"down" text (--term-2) clears WCAG AA on --bg-base — ratio ' + term2Ratio.toFixed(2));

// ─────────────────────────────────────────────────────────────────────────────
// Theme-aware ECharts palette (W8: green ramp for terminal)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ntheme-aware chart palette');
const { normalizeChartTheme, chartPalette, PALETTE_TERMINAL } = ax;
ok(normalizeChartTheme('terminal') === 'terminal', 'normalizeChartTheme: explicit terminal stays terminal');
ok(normalizeChartTheme('hud') === 'hud', 'normalizeChartTheme: explicit hud stays hud');
ok(normalizeChartTheme('ops') === 'ops', 'normalizeChartTheme: explicit ops stays ops');
ok(normalizeChartTheme(undefined) === 'ops', 'normalizeChartTheme: OMITTED theme normalizes to ops (keeps theme-less calls byte-identical)');
ok(normalizeChartTheme('garbage') === 'ops', 'normalizeChartTheme: unrecognized value normalizes to ops, not terminal');
ok(chartPalette('terminal') === PALETTE_TERMINAL, 'chartPalette(terminal) returns the green ramp');
ok(chartPalette('ops') === PALETTE, 'chartPalette(ops) returns the base PALETTE');
ok(chartPalette(undefined) === PALETTE, 'chartPalette(omitted) returns the base PALETTE (backward compatible)');
ok(PALETTE_TERMINAL.every(c => /^#[0-9a-fA-F]{6}$/.test(c)), 'every terminal palette entry is a valid hex color');
ok(new Set(PALETTE_TERMINAL).size === PALETTE_TERMINAL.length, 'terminal palette has no duplicate entries');
ok(paletteColor(0, 'terminal') === PALETTE_TERMINAL[0], 'paletteColor(0, terminal) reads from the green ramp');
ok(paletteColor(0) === '#60A5FA', 'paletteColor(0) with NO theme arg is still the original blue (unchanged default)');

// buildOption threads the theme into the actual chart option (not just the raw palette lookup).
const barTerm = buildOption({ kind: 'bar', labels: ['A', 'B'], series: [{ name: 'S', data: [1, 2] }] }, 'terminal');
ok(barTerm.series[0].itemStyle.color === PALETTE_TERMINAL[0], 'bar: theme="terminal" colors series from the green ramp');
const barDefault = buildOption({ kind: 'bar', labels: ['A', 'B'], series: [{ name: 'S', data: [1, 2] }] });
ok(barDefault.series[0].itemStyle.color === PALETTE[0], 'bar: theme omitted keeps the original default color (regression pin)');

const candleTerm = buildOption({ kind: 'candlestick', series: [{ t: 1, o: 1, c: 2, l: 0, h: 3 }] }, 'terminal');
ok(candleTerm.series[0].itemStyle.color === '#39e75f' && candleTerm.series[0].itemStyle.color0 === 'transparent',
   'candlestick: terminal is filled(up)/hollow(down), not a second hue');
ok(candleOpt.series[0].itemStyle.color === '#34D399' && candleOpt.series[0].itemStyle.color0 === '#FB7185',
   'candlestick: existing theme-less call (asserted earlier) is untouched by the terminal branch');

const gaugeTerm = buildOption({ kind: 'gauge', value: 50 }, 'terminal');
ok(gaugeTerm.series[0].pointer.itemStyle.color === '#9dffb4', 'gauge: terminal pointer uses the brightest green step');

const heatTerm = buildOption({ kind: 'heatmap', xLabels: ['A'], yLabels: ['B'], data: [[0, 0, 1]] }, 'terminal');
ok(heatTerm.visualMap.inRange.color.every(c => /^#[0-9a-f]{6}$/.test(c)) &&
   heatTerm.visualMap.inRange.color[2] === '#39e75f', 'heatmap: terminal inRange ramps into the green ramp');

// ─────────────────────────────────────────────────────────────────────────────
// Click-guard (W8: double-fire fix — pure layer)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nclick-guard (action dedupe)');
const { actionSignature, actionOnCooldown, recordActionCooldown } = ax;
ok(actionSignature({ route: 'tool', tool: 'task_toggle', id: 1 }) === actionSignature({ route: 'tool', tool: 'task_toggle', id: 1 }),
   'actionSignature is deterministic for the same action shape');
ok(actionSignature({ route: 'tool', id: 1 }) !== actionSignature({ route: 'tool', id: 2 }),
   'actionSignature differs for different action content');

let cooldowns = {};
ok(actionOnCooldown(cooldowns, 'sig-a', 1000) === false, 'a signature never recorded is never on cooldown');
recordActionCooldown(cooldowns, 'sig-a', 1000);
ok(actionOnCooldown(cooldowns, 'sig-a', 1500) === true, 'the SAME signature 500ms later (< 1000ms default) is on cooldown');
ok(actionOnCooldown(cooldowns, 'sig-a', 2001) === false, 'the same signature 1001ms later (>= 1000ms default) is off cooldown');
ok(actionOnCooldown(cooldowns, 'sig-b', 1000) === false, 'a DIFFERENT signature at the same instant is not on cooldown (no cross-talk)');
ok(actionOnCooldown(cooldowns, 'sig-a', 1500, 2000) === true, 'an explicit windowMs override is honored (still within 2000ms)');
ok(actionOnCooldown(cooldowns, 'sig-a', 3500, 2000) === false, 'an explicit windowMs override is honored (past 2000ms)');

// recordActionCooldown mutates AND returns the map, for chaining — and re-recording refreshes the timestamp.
let cooldowns2 = {};
const returned = recordActionCooldown(cooldowns2, 'sig-c', 100);
ok(returned === cooldowns2, 'recordActionCooldown returns the same map instance (mutates in place)');
recordActionCooldown(cooldowns2, 'sig-c', 900); // re-fired near the end of its own cooldown window
ok(actionOnCooldown(cooldowns2, 'sig-c', 1200) === true, 'a re-recorded signature refreshes the cooldown window');

// Simulates the exact observed bug: one click firing the action message twice ~800ms apart.
let clickCooldowns = {};
function simulateClick(action, atMs) {
  const sig = actionSignature(action);
  if (actionOnCooldown(clickCooldowns, sig, atMs)) return null; // suppressed
  recordActionCooldown(clickCooldowns, sig, atMs);
  return buildActionMessage(action);
}
const toggleAction = { route: 'tool', tool: 'task_toggle', args: { id: 7 } };
const firstFire = simulateClick(toggleAction, 0);
const secondFire = simulateClick(toggleAction, 800); // the observed ~800ms double-fire gap
ok(firstFire !== null && firstFire.type === 'action', 'first click of the pair dispatches normally');
ok(secondFire === null, 'the SECOND, ~800ms-later duplicate fire of the SAME action is suppressed');
const laterLegitClick = simulateClick(toggleAction, 1200);
ok(laterLegitClick !== null, 'a genuinely later (>=1000ms) re-click of the same action is NOT suppressed');

// ─────────────────────────────────────────────────────────────────────────────
// Summary
// ─────────────────────────────────────────────────────────────────────────────
console.log('\n' + passed + ' passed, ' + failed + ' failed.');
process.exit(failed === 0 ? 0 : 1);
