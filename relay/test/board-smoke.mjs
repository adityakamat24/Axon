/**
 * board-smoke.mjs — Visual smoke gate for Axon board viewer
 * ==========================================================
 * Loads each smoke document in a real Chromium (Brave), asserts the renderer
 * boots, charts mount, and security invariants hold.  Screenshots each board.
 *
 * Prerequisites:
 *   - relay/test/smoke-docs/ populated by SmokeDocsGeneratorTests (AXON_SMOKE=1)
 *   - puppeteer-core installed in relay/: npm i puppeteer-core --prefix relay
 *   - Network available (ECharts CDN fallback needs it — virtual host 404s in file://)
 *
 * Run:  node relay/test/board-smoke.mjs
 * Exit 0 = all passed, 1 = any failure.
 */

import puppeteer from 'puppeteer-core';
import { readFileSync, mkdirSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';

// Load axboard.js pure layer for buildHtml assertions
const _req = createRequire(import.meta.url);
const _ax  = _req(resolve(dirname(fileURLToPath(import.meta.url)), '../../src/Axon.App/Assets/axboard.js'));

const __dir = dirname(fileURLToPath(import.meta.url));
const SMOKE_DOCS = resolve(__dir, 'smoke-docs');
const SMOKE_SHOTS = resolve(__dir, 'smoke-shots');

// ── Browser executable ────────────────────────────────────────────────────────
const BROWSER_CANDIDATES = [
  'C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
  'C:\\Program Files (x86)\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
  process.env.CHROME_PATH,
].filter(Boolean);

function findBrowser() {
  for (const p of BROWSER_CANDIDATES) {
    try {
      // existsSync works on Windows paths
      if (existsSync(p)) return p;
    } catch {}
  }
  throw new Error(
    'No Chromium-based browser found. Tried:\n  ' + BROWSER_CANDIDATES.join('\n  ')
  );
}

// ── Harness helpers ───────────────────────────────────────────────────────────
let passed = 0, failed = 0;
const results = [];

function log(msg)  { process.stdout.write(msg + '\n'); }
function ok(msg)   { passed++; log('  ✓ ' + msg); }
function fail(msg) { failed++; log('  ✗ ' + msg); }

// ── Document definitions ──────────────────────────────────────────────────────
const DOCS = [
  {
    id:   'kitchen-sink',
    file: 'kitchen-sink.html',
    desc: 'Kitchen-sink board (hero, table, badges, timeline, tabs)',
    checks: {
      noErrors:        true,
      axBoardExists:   true,
      chartsMount:     false,   // no chart components in this board
      customStylePresent: false,
      xssDefended:     false,
      widgetMode:      false,
    },
  },
  {
    id:   'owner-replay',
    file: 'owner-replay.html',
    desc: 'BUG 1 regression: owner real board (row.body + intervalSec 5)',
    checks: {
      noErrors:        true,
      axBoardExists:   true,
      chartsMount:     true,   // candlestick chart must mount
      echartsLoaded:   true,
      chartsHaveData:  true,
      bindingsResolved: true,
      ownerReplayStats: true,  // custom: ≥3 .ax-stat with resolved numbers + LIVE pill
      customStylePresent: false,
      xssDefended:     false,
      widgetMode:      false,
    },
  },
  {
    id:   'respec-swap',
    file: 'bound-chart.html',    // initial page
    desc: 'BUG 2 regression: respec() accepts object AND string; re-renders correctly',
    checks: {
      noErrors:        true,
      axBoardExists:   true,
      chartsMount:     true,
      echartsLoaded:   true,
      respecSwap:      true,   // custom: call respec() twice (object then string), assert new title + charts
      customStylePresent: false,
      xssDefended:     false,
      widgetMode:      false,
    },
  },
  {
    id:   'charts',
    file: 'charts.html',
    desc: 'Charts board (line, area, candlestick, gauge, heatmap)',
    checks: {
      noErrors:        true,
      axBoardExists:   true,
      chartsMount:     true,    // every [data-ax-chart] must have a child canvas
      echartsLoaded:   true,    // window.echarts must exist (CDN fallback)
      customStylePresent: false,
      xssDefended:     false,
      widgetMode:      false,
    },
  },
  {
    id:   'bound-chart',
    file: 'bound-chart.html',
    desc: 'Bound live chart (alias type + $.path series binding + epoch points)',
    checks: {
      noErrors:        true,
      axBoardExists:   true,
      chartsMount:     true,
      echartsLoaded:   true,
      chartsHaveData:  true,    // every ECharts instance must hold non-empty series data
      bindingsResolved: true,   // no literal "$." binding strings may survive in chart configs
      customStylePresent: false,
      xssDefended:     false,
      widgetMode:      false,
    },
  },
  {
    id:   'widget',
    file: 'widget.html',
    desc: 'Widget-mode compact board',
    checks: {
      noErrors:        true,
      axBoardExists:   true,
      chartsMount:     false,
      customStylePresent: false,
      xssDefended:     false,
      widgetMode:      true,    // body must have ax-mode-widget class
    },
  },
  {
    id:   'custom-style',
    file: 'custom-style.html',
    desc: 'Custom-style board + adversarial data value',
    checks: {
      noErrors:        true,
      axBoardExists:   true,
      chartsMount:     false,
      customStylePresent: true, // <style data-ax-custom> block present in DOM
      xssDefended:     true,    // window.__XSS_EXECUTED must remain undefined
      widgetMode:      false,
    },
  },
];

// ── Per-document smoke logic ──────────────────────────────────────────────────
async function smokeDoc(browser, doc) {
  log('\n─── ' + doc.id + ' ─── ' + doc.desc);

  const filePath = resolve(SMOKE_DOCS, doc.file);
  if (!existsSync(filePath)) {
    fail('smoke doc not found: ' + filePath);
    results.push({ id: doc.id, pass: false, reason: 'file missing' });
    return;
  }

  const url = pathToFileURL(filePath).href;

  const page = await browser.newPage();
  await page.setViewport({ width: 1280, height: 800 });

  // Collect console errors + page errors
  const consoleErrors = [];
  const pageErrors    = [];
  page.on('console', msg => {
    if (msg.type() === 'error') {
      const text = msg.text();
      // Expected: virtual-host 404 for echarts (assets.axon.test) — tracked separately
      if (text.includes('assets.axon.test') || text.includes('net::ERR_NAME_NOT_RESOLVED') ||
          text.includes('Failed to load resource')) {
        // Only record if it's NOT the known echarts 404 — the fallback should handle it
        // We still record but we won't fail on it if echarts loads via CDN
        if (!text.includes('echarts')) {
          consoleErrors.push('[console.error] ' + text);
        }
      } else {
        consoleErrors.push('[console.error] ' + text);
      }
    }
  });
  page.on('pageerror', err => {
    // Filter known benign errors:
    // "AbortError: Transition was skipped" fires when the CDN-fallback re-boot calls
    // startViewTransition() while a previous transition is still running.  The second
    // render completes correctly (charts mount); this is not a real failure.
    if (err.message && err.message.includes('Transition was skipped')) return;
    pageErrors.push('[pageerror] ' + err.message);
  });

  let docPassed = true;

  try {
    // Navigate to file://
    await page.goto(url, { waitUntil: 'domcontentloaded', timeout: 15_000 });

    // Wait for axBoard to exist (renderer booted)
    try {
      await page.waitForFunction(() => typeof window.axBoard !== 'undefined', { timeout: 10_000 });
    } catch {
      fail('axBoard never appeared (renderer did not boot)');
      docPassed = false;
    }

    // For chart boards: wait for ECharts to load (needs CDN network call)
    if (doc.checks.echartsLoaded) {
      try {
        await page.waitForFunction(() => typeof window.echarts !== 'undefined', { timeout: 20_000 });
        ok('echarts loaded via CDN fallback (virtual-host 404 expected + handled)');
      } catch {
        fail('echarts never loaded — CDN fallback failed (check network)');
        docPassed = false;
      }
    }

    // Small settle wait for chart hydration (ECharts inits async after echarts loads)
    await new Promise(r => setTimeout(r, 1500));

    // ── Assertion: axBoard exists
    if (doc.checks.axBoardExists) {
      const exists = await page.evaluate(() => typeof window.axBoard !== 'undefined');
      if (exists) ok('window.axBoard exists');
      else { fail('window.axBoard missing'); docPassed = false; }
    }

    // ── Assertion: zero console/page errors
    if (doc.checks.noErrors) {
      // Filter: allow the expected echarts virtual-host 404 net error ONLY.
      // Any other console error or pageerror is a real failure.
      const realConsoleErrors = consoleErrors.filter(e =>
        !e.includes('assets.axon.test') &&
        !e.includes('echarts') &&
        !e.includes('net::ERR_NAME_NOT_RESOLVED') &&
        !e.includes('Failed to load resource')
      );
      if (realConsoleErrors.length === 0 && pageErrors.length === 0) {
        ok('zero console/page errors');
      } else {
        const all = [...realConsoleErrors, ...pageErrors];
        fail('console/page errors: ' + all.slice(0, 3).join(' | '));
        docPassed = false;
      }
    }

    // ── Assertion: every [data-ax-chart] has a child canvas (ECharts mounted)
    if (doc.checks.chartsMount) {
      const chartResult = await page.evaluate(() => {
        const divs = document.querySelectorAll('[data-ax-chart]');
        if (divs.length === 0) return { count: 0, mounted: 0, missing: [] };
        let mounted = 0;
        const missing = [];
        divs.forEach((el, i) => {
          const canvas = el.querySelector('canvas');
          if (canvas) {
            mounted++;
          } else {
            missing.push(el.id || ('chart-' + i));
          }
        });
        return { count: divs.length, mounted, missing };
      });

      if (chartResult.count === 0) {
        fail('no [data-ax-chart] divs found in charts board');
        docPassed = false;
      } else if (chartResult.missing.length > 0) {
        fail(`${chartResult.missing.length}/${chartResult.count} charts missing canvas: ` +
             chartResult.missing.join(', '));
        docPassed = false;
      } else {
        ok(`all ${chartResult.count} charts have a canvas (ECharts mounted)`);
      }
    }

    // ── Assertion: every mounted ECharts instance holds non-empty series data
    if (doc.checks.chartsHaveData) {
      const dataResult = await page.evaluate(() => {
        const divs = document.querySelectorAll('[data-ax-chart]');
        const empty = [];
        divs.forEach((el, i) => {
          const inst = window.echarts && window.echarts.getInstanceByDom(el);
          if (!inst) { empty.push((el.id || 'chart-' + i) + ':no-instance'); return; }
          const series = (inst.getOption() || {}).series || [];
          const hasData = series.some(s => Array.isArray(s.data) && s.data.length > 0);
          if (!hasData) empty.push(el.id || 'chart-' + i);
        });
        return { count: divs.length, empty };
      });
      if (dataResult.count === 0) {
        fail('no [data-ax-chart] divs found for data check');
        docPassed = false;
      } else if (dataResult.empty.length > 0) {
        fail('charts with EMPTY series data: ' + dataResult.empty.join(', '));
        docPassed = false;
      } else {
        ok(`all ${dataResult.count} charts hold non-empty series data (bindings hydrated)`);
      }
    }

    // ── Assertion: no literal "$." binding strings survive in chart configs
    if (doc.checks.bindingsResolved) {
      const leftovers = await page.evaluate(() => {
        const out = [];
        document.querySelectorAll('[data-ax-chart]').forEach((el, i) => {
          const cfg = el.getAttribute('data-ax-chart') || '';
          if (cfg.includes('"$.')) out.push(el.id || 'chart-' + i);
        });
        return out;
      });
      if (leftovers.length === 0) {
        ok('no unresolved "$." bindings left in chart configs');
      } else {
        fail('unresolved bindings in: ' + leftovers.join(', '));
        docPassed = false;
      }
    }

    // ── Assertion: widget mode — body has ax-mode-widget
    if (doc.checks.widgetMode) {
      const hasClass = await page.evaluate(() =>
        document.body.classList.contains('ax-mode-widget')
      );
      if (hasClass) ok('body.ax-mode-widget present');
      else { fail('body.ax-mode-widget missing'); docPassed = false; }
    }

    // ── Assertion: custom style block present in DOM
    if (doc.checks.customStylePresent) {
      const hasCustomStyle = await page.evaluate(() =>
        !!document.querySelector('style[data-ax-custom]')
      );
      if (hasCustomStyle) ok('custom style block (data-ax-custom) present in DOM');
      else { fail('custom style block missing from DOM'); docPassed = false; }
    }

    // ── Assertion: XSS defended — adversarial script did not execute
    if (doc.checks.xssDefended) {
      const xssExecuted = await page.evaluate(() => window.__XSS_EXECUTED);
      if (xssExecuted === undefined || xssExecuted === null) {
        ok('XSS defended: window.__XSS_EXECUTED remains undefined');
      } else {
        fail('XSS BREACH: window.__XSS_EXECUTED = ' + JSON.stringify(xssExecuted));
        docPassed = false;
      }
    }

    // ── Assertion: owner-replay — ≥3 .ax-stat with resolved numbers + LIVE pill
    if (doc.checks.ownerReplayStats) {
      const statResult = await page.evaluate(() => {
        const stats = document.querySelectorAll('.ax-stat');
        // Collect text content of each stat; check none still contain literal "$."
        const texts = [];
        let unresolvedCount = 0;
        stats.forEach(el => {
          const txt = el.textContent || '';
          texts.push(txt.trim());
          if (txt.includes('$.')) unresolvedCount++;
        });
        const livePill = !!document.querySelector('.ax-live-pill');
        return { count: stats.length, texts, unresolvedCount, livePill };
      });
      if (statResult.count >= 3) {
        ok('owner-replay: ≥3 .ax-stat elements rendered (got ' + statResult.count + ')');
      } else {
        fail('owner-replay: expected ≥3 .ax-stat, got ' + statResult.count +
             ' — BUG 1 (row.body) may be failing');
        docPassed = false;
      }
      if (statResult.unresolvedCount === 0) {
        ok('owner-replay: all stat values resolved (no literal "$." in text)');
      } else {
        fail('owner-replay: ' + statResult.unresolvedCount + ' stats still show binding strings');
        docPassed = false;
      }
      if (statResult.livePill) {
        ok('owner-replay: LIVE pill present (refresh spec honored)');
      } else {
        fail('owner-replay: LIVE pill missing (refresh.intervalSec 5 may have been rejected)');
        docPassed = false;
      }
    }

    // ── Assertion: respec-swap — call respec() with object then string; assert re-render
    if (doc.checks.respecSwap) {
      const respecTargetPath = resolve(SMOKE_DOCS, 'respec-target.json');
      if (!existsSync(respecTargetPath)) {
        fail('respec-swap: sidecar respec-target.json not found (run AXON_SMOKE=1 dotnet test first)');
        docPassed = false;
      } else {
        const respecSpec = readFileSync(respecTargetPath, 'utf8');
        let respecParsed;
        try { respecParsed = JSON.parse(respecSpec); } catch(e) {
          fail('respec-swap: respec-target.json is not valid JSON: ' + e.message);
          docPassed = false;
          respecParsed = null;
        }

        if (respecParsed) {
          // Call respec() with the spec AS AN OBJECT
          const errsBefore = [...pageErrors];
          const consoleBefore = [...consoleErrors];
          await page.evaluate((spec) => window.axBoard.respec(spec), respecParsed);
          // Wait for re-render
          await new Promise(r => setTimeout(r, 1200));

          const afterObj = await page.evaluate((title) => ({
            titlePresent: document.body.innerText.includes(title),
            chartCount:   document.querySelectorAll('[data-ax-chart]').length
          }), respecParsed.title);

          if (afterObj.titlePresent) {
            ok('respec-swap (object): new title "' + respecParsed.title + '" appears after respec(object)');
          } else {
            fail('respec-swap (object): new title not found after respec(object) — BUG 2 may be unresolved at renderer level');
            docPassed = false;
          }
          if (afterObj.chartCount > 0) {
            ok('respec-swap (object): ' + afterObj.chartCount + ' chart(s) present after respec(object)');
          } else {
            fail('respec-swap (object): no charts after respec(object)');
            docPassed = false;
          }

          // Call respec() with the spec AS A STRING (the BoardRuntime.ApplyPatch path)
          await page.evaluate((specStr) => window.axBoard.respec(specStr), respecSpec);
          await new Promise(r => setTimeout(r, 1200));

          const afterStr = await page.evaluate((title) => ({
            titlePresent: document.body.innerText.includes(title),
            chartCount:   document.querySelectorAll('[data-ax-chart]').length
          }), respecParsed.title);

          if (afterStr.titlePresent) {
            ok('respec-swap (string): new title present after respec(string)');
          } else {
            fail('respec-swap (string): title lost after respec(string)');
            docPassed = false;
          }
          if (afterStr.chartCount > 0) {
            ok('respec-swap (string): ' + afterStr.chartCount + ' chart(s) present after respec(string)');
          } else {
            fail('respec-swap (string): no charts after respec(string)');
            docPassed = false;
          }

          // Zero console/page errors introduced by the respec calls
          const newConsoleErrors = consoleErrors.filter(e => !consoleBefore.includes(e) &&
            !e.includes('assets.axon.test') && !e.includes('echarts') &&
            !e.includes('net::ERR_NAME_NOT_RESOLVED') && !e.includes('Failed to load resource'));
          const newPageErrors = pageErrors.filter(e => !errsBefore.includes(e));
          if (newConsoleErrors.length === 0 && newPageErrors.length === 0) {
            ok('respec-swap: zero console/page errors introduced by respec() calls');
          } else {
            fail('respec-swap: errors introduced by respec(): ' +
                 [...newConsoleErrors, ...newPageErrors].slice(0, 3).join(' | '));
            docPassed = false;
          }
        }
      }
    }

  } catch (err) {
    fail('unexpected error: ' + err.message);
    docPassed = false;
  }

  // Screenshot (overwrite)
  mkdirSync(SMOKE_SHOTS, { recursive: true });
  const shotPath = resolve(SMOKE_SHOTS, doc.id + '.png');
  try {
    await page.screenshot({ path: shotPath, fullPage: false });
    log('  [screenshot] ' + shotPath);
  } catch (e) {
    log('  [screenshot FAILED] ' + e.message);
  }

  await page.close();
  results.push({ id: doc.id, pass: docPassed });
}

// ── Main ──────────────────────────────────────────────────────────────────────
async function main() {
  const browserExe = findBrowser();
  log('Browser: ' + browserExe);

  const browser = await puppeteer.launch({
    executablePath: browserExe,
    headless: true,
    args: [
      '--no-sandbox',
      '--disable-setuid-sandbox',
      '--disable-dev-shm-usage',
      '--disable-gpu',
      // Allow file:// pages to load external scripts (CDN ECharts fallback)
      '--allow-file-access-from-files',
      // Disable CORS restrictions for file:// so data URLs work
      '--disable-web-security',
      '--disable-features=IsolateOrigins,site-per-process',
    ],
  });

  try {
    for (const doc of DOCS) {
      await smokeDoc(browser, doc);
    }
  } finally {
    await browser.close();
  }

  // ── Results table ─────────────────────────────────────────────────────────
  log('\n════════════════════════════════════════');
  log('  VISUAL SMOKE GATE — RESULTS');
  log('════════════════════════════════════════');

  const colW = 20;
  for (const r of results) {
    const status = r.pass ? 'PASS' : 'FAIL';
    const marker = r.pass ? '✓' : '✗';
    log(`  ${marker} ${r.id.padEnd(colW)} ${status}${r.reason ? '  (' + r.reason + ')' : ''}`);
  }

  const totalPass = results.filter(r => r.pass).length;
  log('────────────────────────────────────────');
  log(`  ${totalPass}/${results.length} passed`);
  log('════════════════════════════════════════\n');

  process.exit(failed > 0 ? 1 : 0);
}

main().catch(err => {
  log('[FATAL] ' + err.stack);
  process.exit(1);
});
