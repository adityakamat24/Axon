/**
 * inspect-live-webview.mjs — attach to Axon's REAL WebView2 (remote debugging :9223)
 * and report ground truth about the live board: echarts presence, chart instances,
 * canvas geometry, bento layout, console errors. Screenshot via CDP.
 */
import puppeteer from 'puppeteer-core';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const __dir = dirname(fileURLToPath(import.meta.url));

const browser = await puppeteer.connect({
  browserURL: 'http://127.0.0.1:9223',
  defaultViewport: null,
});

const pages = await browser.pages();
console.log('targets: ' + pages.length);
for (const p of pages) console.log('  - ' + (await p.title()) + ' | ' + p.url().slice(0, 80));

// The canvas board page is about:blank (NavigateToString) with axBoard defined.
let board = null;
for (const p of pages) {
  try {
    const has = await p.evaluate(() => typeof window.axBoard !== 'undefined');
    if (has) { board = p; break; }
  } catch {}
}
if (!board) { console.log('NO BOARD PAGE FOUND (no target with window.axBoard)'); process.exit(2); }

console.log('\n=== LIVE BOARD STATE ===');
const state = await board.evaluate(() => {
  const out = {
    url: location.href.slice(0, 60),
    viewport: { w: innerWidth, h: innerHeight, dpr: devicePixelRatio },
    echarts: typeof window.echarts,
    echartsVersion: (window.echarts && window.echarts.version) || null,
    shell: !!document.querySelector('.ax-shell'),
    bento: !!document.querySelector('.ax-bento'),
    statCount: document.querySelectorAll('.ax-stat').length,
    skeletons: document.querySelectorAll('.ax-chart-skel').length,
    livePill: !!document.querySelector('.ax-live-pill'),
    charts: [],
    scripts: Array.from(document.querySelectorAll('script[src]')).map(s => ({
      src: s.src.slice(0, 70),
    })),
    bodyClasses: document.body.className,
  };
  document.querySelectorAll('[data-ax-chart]').forEach((el, i) => {
    const inst = window.echarts && window.echarts.getInstanceByDom(el);
    const canvas = el.querySelector('canvas');
    const r = el.getBoundingClientRect();
    out.charts.push({
      id: el.id || 'chart-' + i,
      divRect: { x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.width), h: Math.round(r.height) },
      styleHeight: el.style.height,
      hasCanvas: !!canvas,
      canvasSize: canvas ? { w: canvas.width, h: canvas.height } : null,
      canvasRect: canvas ? (c => ({ x: Math.round(c.x), y: Math.round(c.y), w: Math.round(c.width), h: Math.round(c.height) }))(canvas.getBoundingClientRect()) : null,
      hasInstance: !!inst,
      seriesDataLen: inst ? ((inst.getOption() || {}).series || []).reduce((a, s) => a + ((s.data || []).length), 0) : -1,
    });
  });
  return out;
});
console.log(JSON.stringify(state, null, 1));

// Probe: can we fetch echarts from the virtual host inside the live page?
const probe = await board.evaluate(async () => {
  try {
    const r = await fetch('https://assets.axon.test/echarts.min.js', { method: 'GET' });
    const text = await r.text();
    return { status: r.status, length: text.length };
  } catch (e) { return { error: String(e) }; }
});
console.log('\nvirtual-host probe: ' + JSON.stringify(probe));

try {
  await board.screenshot({ path: resolve(__dir, 'smoke-shots', 'live-webview.png') });
  console.log('[screenshot] smoke-shots/live-webview.png');
} catch (e) { console.log('screenshot failed: ' + e.message); }

await browser.disconnect();
process.exit(0);
