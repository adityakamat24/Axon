/**
 * repro-webview-lifecycle.mjs — reproduce the in-app empty-chart bug.
 * WebView2 reality: the browser viewport starts ~0-size while the window is being
 * created/placed, the document loads and boots THEN, and the viewport grows afterwards.
 * Brave gate never sees this because pages load into a pre-sized viewport.
 *
 * Repro: open page at 60x60, wait for boot + hydrate, resize to 1366x900, wait,
 * then inspect every ECharts instance: does it hold data? what size is its canvas?
 */
import puppeteer from 'puppeteer-core';
import { existsSync } from 'node:fs';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { dirname, resolve } from 'node:path';

const __dir = dirname(fileURLToPath(import.meta.url));
const BROWSERS = [
  'C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
].filter(existsSync);

const DOC = resolve(__dir, 'smoke-docs', 'bento.html');

async function inspect(page, label) {
  const state = await page.evaluate(() => {
    const out = [];
    document.querySelectorAll('[data-ax-chart]').forEach((el, i) => {
      const inst = window.echarts && window.echarts.getInstanceByDom(el);
      const canvas = el.querySelector('canvas');
      out.push({
        id: el.id || ('chart-' + i),
        divW: el.clientWidth, divH: el.clientHeight,
        canvasW: canvas ? canvas.width : -1, canvasH: canvas ? canvas.height : -1,
        canvasRect: canvas ? (c => ({ x: Math.round(c.x), y: Math.round(c.y), w: Math.round(c.width) }))(canvas.getBoundingClientRect()) : null,
        hasInstance: !!inst,
        seriesLen: inst ? ((inst.getOption() || {}).series || []).reduce((a, s) => a + ((s.data || []).length), 0) : -1,
      });
    });
    return out;
  });
  console.log('--- ' + label + ' ---');
  for (const c of state) console.log(JSON.stringify(c));
  return state;
}

const browser = await puppeteer.launch({
  executablePath: BROWSERS[0], headless: true,
  args: ['--no-sandbox', '--disable-gpu', '--allow-file-access-from-files'],
});
const page = await browser.newPage();

// In-app, echarts loads SYNCHRONOUSLY from the virtual host (https://assets.axon.test/) —
// charts therefore init on the FIRST boot, before any resize. Emulate by fulfilling the
// virtual-host request with the real local file instead of letting it 404 to the CDN.
import { readFileSync } from 'node:fs';
const echartsSrc = readFileSync(resolve(__dir, '..', '..', 'src', 'Axon.App', 'Assets', 'echarts.min.js'), 'utf8');
await page.setRequestInterception(true);
page.on('request', req => {
  if (req.url().startsWith('https://assets.axon.test/echarts.min.js')) {
    req.respond({ status: 200, contentType: 'application/javascript', body: echartsSrc });
  } else {
    req.continue();
  }
});

// Phase 1: tiny viewport + the owner's odd 0.8 devicePixelRatio (1536px panel at 1920 DIP)
await page.setViewport({ width: 1, height: 1, deviceScaleFactor: 0.8 });
await page.goto(pathToFileURL(DOC).href, { waitUntil: 'domcontentloaded', timeout: 15000 });
await page.waitForFunction(() => typeof window.axBoard !== 'undefined', { timeout: 10000 });
try { await page.waitForFunction(() => typeof window.echarts !== 'undefined', { timeout: 20000 }); }
catch { console.log('echarts never loaded'); }
await new Promise(r => setTimeout(r, 1800));
await inspect(page, 'AT 60x60 (post-boot)');

// Phase 2: window placed/sized (PlacementForShow -> real bounds)
await page.setViewport({ width: 1366, height: 900, deviceScaleFactor: 0.8 });
await new Promise(r => setTimeout(r, 1800));
const after = await inspect(page, 'AFTER RESIZE to 1366x900');

await page.screenshot({ path: resolve(__dir, 'smoke-shots', 'repro-lifecycle.png') });
console.log('[screenshot] smoke-shots/repro-lifecycle.png');

const broken = after.filter(c => !c.hasInstance || c.seriesLen <= 0 || c.canvasW <= 10 || (c.canvasRect && c.canvasRect.w <= 10));
console.log(broken.length ? 'REPRODUCED: ' + broken.length + ' broken chart(s)' : 'NOT reproduced — all charts healthy');
await browser.close();
process.exit(0);
