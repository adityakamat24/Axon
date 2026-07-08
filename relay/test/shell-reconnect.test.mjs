/**
 * shell-reconnect.test.mjs — Node tests for the phone shell's reconnect/backoff/attribution state machine
 * ==========================================================================================================
 *
 * WHAT THIS COVERS (workstream A7 — "the phone companion fails silently today"):
 *   1. Capped exponential backoff sequence: 5s,10s,20s,40s,60s,60s,... (nextReconnectDelayMs).
 *   2. Honest failure attribution — the shell must tell the TRUE cause of a connect timeout, not one
 *      generic "check your PC" message for every failure (classifyRtcTimeout + rtcTimeoutMessage):
 *        (a) signaling socket never opened  -> "can't reach the relay server"
 *        (b) signaling open, no peer joined -> "make sure Axon is running" (the PC's own link is down)
 *        (c) signaling open + peer joined, but ICE/DataChannel never completed -> the TURN-starved
 *            cellular case: tell the truth, this network needs a relay (TURN) server.
 *
 * HOW: the helpers under test are extracted VERBATIM from relay/shell/index.html between the
 * [AXON-PURE-BEGIN] / [AXON-PURE-END] markers and evaluated here — the SHIPPED code is what runs,
 * mirroring the phone-protocol.test.mjs approach for PhonePage.cs's pure block. No DOM, no network,
 * no wrangler.
 *
 * RUN:  node relay/test/shell-reconnect.test.mjs      (Node >= 18; exit 0 = all passed)
 */

import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import { readFileSync } from 'node:fs';

const __dir = dirname(fileURLToPath(import.meta.url));
const SHELL_PATH = resolve(__dir, '../shell/index.html');

// ── Extract + evaluate the pure block from the SHIPPED shell ─────────────────
const html = readFileSync(SHELL_PATH, 'utf8');
const begin = html.indexOf('[AXON-PURE-BEGIN]');
const end = html.indexOf('[AXON-PURE-END]');
if (begin < 0 || end < 0 || end <= begin) {
  console.error('FATAL: [AXON-PURE-BEGIN]/[AXON-PURE-END] markers not found in relay/shell/index.html');
  process.exit(2);
}
const blockStart = html.indexOf('\n', begin) + 1;
const blockEnd = html.lastIndexOf('\n', end);
const src = html.slice(blockStart, blockEnd);

const pure = new Function(
  src + '\nreturn { nextReconnectDelayMs, classifyRtcTimeout, rtcTimeoutMessage, RTC_RECONNECT_START_MS, RTC_RECONNECT_CAP_MS };'
)();
const { nextReconnectDelayMs, classifyRtcTimeout, rtcTimeoutMessage, RTC_RECONNECT_START_MS, RTC_RECONNECT_CAP_MS } = pure;

// ── Tiny harness (same style as phone-protocol.test.mjs / handshake.test.mjs) ────────────────
let passed = 0, failed = 0;
function ok(cond, msg) { if (cond) { passed++; console.log('  ✓ ' + msg); } else { failed++; console.error('  ✗ ' + msg); } }

// ─────────────────────────────────────────────────────────────────────────────
// 1. capped exponential backoff sequence
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nnextReconnectDelayMs — capped exponential backoff');
{
  ok(RTC_RECONNECT_START_MS === 5000, 'start delay is 5s');
  ok(RTC_RECONNECT_CAP_MS === 60000, 'cap is 60s');

  let d = 0;
  const seq = [];
  for (let i = 0; i < 8; i++) { d = nextReconnectDelayMs(d); seq.push(d); }
  ok(seq[0] === 5000, 'first retry: 5s');
  ok(seq[1] === 10000, 'second retry: 10s');
  ok(seq[2] === 20000, 'third retry: 20s');
  ok(seq[3] === 40000, 'fourth retry: 40s');
  ok(seq[4] === 60000, 'fifth retry: capped at 60s');
  ok(seq[5] === 60000 && seq[6] === 60000 && seq[7] === 60000, 'stays capped at 60s indefinitely (no runaway growth)');

  ok(nextReconnectDelayMs(0) === 5000, '0 (fresh outage) -> 5s');
  ok(nextReconnectDelayMs(null) === 5000, 'null (manual retry / reconnect reset) -> 5s');
  ok(nextReconnectDelayMs(undefined) === 5000, 'undefined -> 5s');
  ok(nextReconnectDelayMs(70000) === 60000, 'a value already above the cap is clamped down, not grown further');
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. honest failure attribution
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nclassifyRtcTimeout — attributes the TRUE cause');
{
  ok(classifyRtcTimeout({ signalingOpened: false, peerJoined: false }) === 'no-relay',
     'signaling never opened -> no-relay (regardless of peerJoined)');
  ok(classifyRtcTimeout({ signalingOpened: false, peerJoined: true }) === 'no-relay',
     'signaling never opened wins even if a stale peerJoined flag is set');
  ok(classifyRtcTimeout({ signalingOpened: true, peerJoined: false }) === 'no-peer',
     'signaling open, no peer joined -> no-peer (the PC is the one not reachable)');
  ok(classifyRtcTimeout({ signalingOpened: true, peerJoined: true }) === 'no-turn',
     'signaling open AND peer joined, but timed out anyway -> no-turn (TURN-starved cellular case)');
  ok(classifyRtcTimeout(null) === 'no-relay', 'missing state -> defaults to no-relay, not a throw');
  ok(classifyRtcTimeout(undefined) === 'no-relay', 'undefined state -> no-relay, not a throw');
}

console.log('\nrtcTimeoutMessage — honest copy per cause, with the next-retry countdown');
{
  ok(rtcTimeoutMessage('no-relay', 5000).includes("Can't reach the relay server"),
     'no-relay names the relay, not the PC');
  ok(!rtcTimeoutMessage('no-relay', 5000).includes('PC'), 'no-relay message does not blame the PC');
  ok(rtcTimeoutMessage('no-relay', 5000).includes('Retrying in 5s'), 'shows the upcoming retry delay');
  ok(rtcTimeoutMessage('no-relay', 60000).includes('Retrying in 60s'), 'formats a 60s delay correctly');

  ok(rtcTimeoutMessage('no-peer', 10000).toLowerCase().includes('axon') &&
     rtcTimeoutMessage('no-peer', 10000).toLowerCase().includes('pc'),
     'no-peer keeps blaming the PC (the historically-accurate case)');

  const turnMsg = rtcTimeoutMessage('no-turn', 20000);
  ok(turnMsg.toLowerCase().includes('turn'), 'no-turn message names the real TURN-server cause');
  ok(!turnMsg.toLowerCase().includes('check that axon is running'),
     'no-turn message does NOT reuse the misleading "check that Axon is running" copy');

  // delayMs === null => retries are paused (page hidden) — no countdown should be shown.
  ok(!rtcTimeoutMessage('no-relay', null).includes('Retrying'), 'null delay omits the retry countdown (paused while hidden)');
  ok(!rtcTimeoutMessage('no-turn', null).includes('Retrying'), 'null delay omits the countdown for every cause');
}

console.log(`\n${passed} passed, ${failed} failed.`);
process.exit(failed === 0 ? 0 : 1);
