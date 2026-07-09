/**
 * Axon relay — automated handshake / rendezvous test  (the production regression gate)
 * =====================================================================================
 *
 * WHY THIS EXISTS
 *   For hours the owner's phone WAS the regression detector — every relay/signaling bug was found
 *   by scanning a QR and watching it hang. That is unacceptable for a product. This test runs the
 *   REAL worker.js (via `wrangler dev` in local/workerd mode) and exercises the exact protocol layer
 *   where every bug lived:
 *     1. /turn endpoint — well-formed response + codeHash gating (the cellular-NAT fix).
 *     2. Role rendezvous — pc + ph coexist; a 2nd ph REPLACES the stale ph (4002) without dropping pc.
 *     3. peer-joined fires to the OTHER role (covers "offerer connected first").
 *     4. Blob forwarding is verbatim + the AES-256-GCM/HKDF wire format round-trips (matches RtcPairing.cs).
 *   The WebRTC ICE/DTLS itself is handled by mature libraries (browser + SIPSorcery) and is out of scope;
 *   our bugs were never there — they were in OUR protocol layer, which this covers end-to-end.
 *
 * RUN
 *   node relay/test/handshake.test.mjs
 *   (No npm install: uses Node's built-in crypto + global WebSocket. Spawns/kills wrangler itself.)
 *
 * Requires Node >= 22 (global WebSocket) and wrangler available via npx. Exit code 0 = all passed.
 */

import crypto from 'node:crypto';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const PORT = 8799;
const BASE = `http://127.0.0.1:${PORT}`;
const WSBASE = `ws://127.0.0.1:${PORT}`;
const RELAY_DIR = resolve(dirname(fileURLToPath(import.meta.url)), '..'); // relay/
const enc = new TextEncoder();

// ── Crypto (must MATCH Axon.Core/RtcPairing.cs and the phone JS exactly) ──────────────
const normalize = (c) => (c || '').replace(/-/g, '').replace(/ /g, '').toUpperCase().trim();
const codeHash = (c) => crypto.createHash('sha256').update(normalize(c), 'utf8').digest('hex');
const sigKey = (c) =>
  Buffer.from(crypto.hkdfSync('sha256', enc.encode(normalize(c)), enc.encode('axon-rtc-v1'), enc.encode('signaling-aes-key'), 32));
function seal(code, jsonStr) {
  const key = sigKey(code), nonce = crypto.randomBytes(12);
  const c = crypto.createCipheriv('aes-256-gcm', key, nonce);
  const ct = Buffer.concat([c.update(Buffer.from(jsonStr, 'utf8')), c.final()]);
  return Buffer.concat([nonce, ct, c.getAuthTag()]).toString('base64');
}
function open(code, b64) {
  const key = sigKey(code), buf = Buffer.from(b64, 'base64');
  const nonce = buf.subarray(0, 12), tag = buf.subarray(buf.length - 16), ct = buf.subarray(12, buf.length - 16);
  const d = crypto.createDecipheriv('aes-256-gcm', key, nonce);
  d.setAuthTag(tag);
  return Buffer.concat([d.update(ct), d.final()]).toString('utf8');
}

// ── Tiny test harness ─────────────────────────────────────────────────────────────────
let passed = 0, failed = 0;
function ok(cond, msg) { if (cond) { passed++; console.log('  ✓ ' + msg); } else { failed++; console.error('  ✗ ' + msg); } }
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// A WebSocket client that records messages and resolves waiters.
function peer(role, hash) {
  const ws = new WebSocket(`${WSBASE}/pair/${hash}?r=${role}`);
  const inbox = [];
  const waiters = [];
  let closeInfo = null;
  ws.addEventListener('message', (ev) => {
    let m; try { m = JSON.parse(ev.data); } catch { return; }
    inbox.push(m);
    for (let i = waiters.length - 1; i >= 0; i--) { if (waiters[i].pred(m)) { waiters.splice(i, 1)[0].resolve(m); } }
  });
  ws.addEventListener('close', (ev) => { closeInfo = { code: ev.code, reason: ev.reason }; });
  return {
    ws,
    get closeInfo() { return closeInfo; },
    opened: () => new Promise((res, rej) => { ws.addEventListener('open', () => res(), { once: true }); ws.addEventListener('error', () => rej(new Error('ws error')), { once: true }); }),
    waitFor: (pred, ms = 5000) =>
      new Promise((res, rej) => {
        const hit = inbox.find(pred); if (hit) return res(hit);
        const w = { pred, resolve: res }; waiters.push(w);
        setTimeout(() => { const i = waiters.indexOf(w); if (i >= 0) { waiters.splice(i, 1); rej(new Error('timeout waiting for message')); } }, ms);
      }),
    send: (obj) => ws.send(JSON.stringify(obj)),
    close: () => { try { ws.close(); } catch {} },
  };
}

async function httpJson(path) {
  const r = await fetch(BASE + path);
  let body = null; try { body = await r.json(); } catch {}
  return { status: r.status, body };
}

// ── Wrangler lifecycle ──────────────────────────────────────────────────────────────
// On Windows, `spawn(..., {shell:true})` returns the cmd.exe host, not wrangler itself.
// wrangler is a grandchild (npx -> cmd shim -> wrangler.js -> cli.js -> workerd.exe x2),
// and Node's proc.kill() never signals descendants — only the immediate child. Left as
// proc.kill('SIGKILL'), every run (pass or fail) leaks the whole tree bound to PORT, and
// the leaked workerd.exe processes accumulate run over run until a fresh `wrangler dev`
// can no longer claim the port and the health poll below times out. `taskkill /T /F`
// kills the whole descendant tree, matching what SIGKILL does on POSIX via the shell.
function killTree(proc) {
  if (!proc || proc.pid == null) return;
  if (process.platform === 'win32') {
    try { spawnSync('taskkill', ['/pid', String(proc.pid), '/T', '/F']); } catch {}
  } else {
    try { proc.kill('SIGKILL'); } catch {}
  }
}

async function startWrangler() {
  const proc = spawn('npx', ['wrangler', 'dev', '--port', String(PORT), '--ip', '127.0.0.1', '--log-level', 'error'],
    { cwd: RELAY_DIR, shell: process.platform === 'win32', stdio: ['ignore', 'pipe', 'pipe'] });
  proc.stdout.on('data', () => {}); proc.stderr.on('data', () => {});
  // Poll /health until the worker is live (workerd cold-start can take 10-30s on first run).
  const deadline = Date.now() + 60000;
  while (Date.now() < deadline) {
    try { const r = await fetch(BASE + '/health'); if (r.ok) return proc; } catch {}
    await sleep(500);
  }
  killTree(proc);
  throw new Error('wrangler dev did not become healthy within 60s');
}

async function main() {
  console.log('Starting wrangler dev (local worker)…');
  const proc = await startWrangler();
  console.log('Worker is healthy. Running tests:\n');
  try {
    const code = '12345-ABCDE-FGHJK-MNPQR-STVWX';   // canonical test code (Crockford alphabet)
    const hash = codeHash(code);

    // 1) /turn endpoint --------------------------------------------------------------
    console.log('/turn endpoint');
    const turn = await httpJson('/turn?h=' + hash);
    ok(turn.status === 200, '/turn returns 200 for a valid codeHash');
    ok(turn.body && Array.isArray(turn.body.iceServers) && turn.body.iceServers.length === 0,
       '/turn returns empty iceServers when TURN is unconfigured (graceful STUN fallback)');
    const badTurn = await httpJson('/turn?h=not-a-hash');
    ok(badTurn.status === 400, '/turn rejects a malformed codeHash with 400');

    // 2) Rendezvous by role + peer-joined to the OTHER role --------------------------
    console.log('\nRendezvous + signaling');
    const pc = peer('pc', hash);
    await pc.opened();
    const ph = peer('ph', hash);
    await ph.opened();
    // The PC (already present) must be told a peer joined when the phone connects.
    await pc.waitFor((m) => m.t === 'peer-joined');
    ok(true, 'PC receives peer-joined when the phone connects (other-role notify)');

    // 3) Blob forwarding is verbatim + crypto round-trips ----------------------------
    console.log('\nBlob forwarding + crypto');
    const offerJson = JSON.stringify({ kind: 'sdp', type: 'offer', sdp: 'v=0\r\no=- test\r\n' });
    ph.send({ t: 'blob', b: seal(code, offerJson) });
    const got = await pc.waitFor((m) => m.t === 'blob');
    ok(open(code, got.b) === offerJson, 'phone→PC blob forwards verbatim and unseals to the original (AES-GCM/HKDF matches RtcPairing.cs)');

    const answerJson = JSON.stringify({ kind: 'sdp', type: 'answer', sdp: 'v=0\r\no=- ans\r\n' });
    pc.send({ t: 'blob', b: seal(code, answerJson) });
    const gotA = await ph.waitFor((m) => m.t === 'blob');
    ok(open(code, gotA.b) === answerJson, 'PC→phone blob forwards verbatim and unseals to the original');

    // 4) Role replacement (the zombie-slot self-heal) --------------------------------
    console.log('\nRole replacement (reconnect self-heal)');
    const ph2 = peer('ph', hash);          // same role reconnecting (stale ph still "present")
    await ph2.opened();
    await sleep(400);                       // let the relay close the stale socket + notify pc
    ok(ph.closeInfo && ph.closeInfo.code === 4002, 'a 2nd phone socket REPLACES the stale phone socket (close 4002)');
    ok(pc.closeInfo === null, 'the PC socket is NOT dropped when the phone reconnects');
    await pc.waitFor((m) => m.t === 'peer-joined'); // pc re-notified so it re-answers the new offer
    ok(true, 'PC is re-notified (peer-joined) so the reconnected phone can re-handshake');

    pc.close(); ph.close(); ph2.close();
  } finally {
    killTree(proc);
  }

  console.log(`\n${passed} passed, ${failed} failed.`);
  process.exit(failed === 0 ? 0 : 1);
}

main().catch((e) => { console.error('FATAL', e); process.exit(2); });
