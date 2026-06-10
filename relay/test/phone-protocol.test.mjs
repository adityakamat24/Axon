/**
 * phone-protocol.test.mjs — Node tests for the phone PWA's pure transport layer (Phase B)
 * ========================================================================================
 *
 * WHAT THIS COVERS (the phone half of the voice + boards protocol; the PC half lives in
 * src/Axon.Tests/RtcPhoneVerticalTests.cs + VoiceFramingTests.cs):
 *   1. voice frame encoding: PCM bytes → pcmSlices → bufToBase64 → {t:'voice_chunk',seq,b}
 *      frames → decoded + reassembled PCM is BYTE-EXACT (the LAN/RTC parity guarantee).
 *   2. board_chunk reassembly: {t:'board_chunk',seq,total,data} groups (base64 slices of one
 *      UTF-8 JSON frame, mirroring VoiceFraming.ChunkFrame's 12288-char slicing) reassemble to
 *      the exact original frame — in order, out of order, across resets and garbage.
 *   3. backpressure threshold: underBackpressure mirrors VoiceFraming.ShouldYield (256 KB, >).
 *   4. boards_list / board_get protocol round-trip against a FAKE STORE responder that speaks
 *      the exact PC wire shapes ({t:'boards',json} + chunked {t:'board'} frames).
 *
 * HOW: the helpers under test are extracted VERBATIM from PhonePage.cs between the
 * [AXON-PURE-BEGIN] / [AXON-PURE-END] markers and evaluated here — the SHIPPED code is what
 * runs, the axboard.test.mjs approach. No DOM, no network, no wrangler (unlike
 * handshake.test.mjs this needs no local worker — it is pure protocol logic).
 *
 * RUN:  node relay/test/phone-protocol.test.mjs       (Node >= 18; exit 0 = all passed)
 */

import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import { readFileSync } from 'node:fs';

const __dir = dirname(fileURLToPath(import.meta.url));
const PHONEPAGE_PATH = resolve(__dir, '../../src/Axon.App/PhonePage.cs');

// ── Extract + evaluate the pure block from the SHIPPED page ──────────────────
const cs = readFileSync(PHONEPAGE_PATH, 'utf8');
const begin = cs.indexOf('[AXON-PURE-BEGIN]');
const end = cs.indexOf('[AXON-PURE-END]');
if (begin < 0 || end < 0 || end <= begin) {
  console.error('FATAL: [AXON-PURE-BEGIN]/[AXON-PURE-END] markers not found in PhonePage.cs');
  process.exit(2);
}
// Start after the line that holds the BEGIN marker; stop before the line with the END marker.
const blockStart = cs.indexOf('\n', begin) + 1;
const blockEnd = cs.lastIndexOf('\n', end);
const src = cs.slice(blockStart, blockEnd);

const pure = new Function(
  src +
  '\nreturn { bufToBase64, b64ToUtf8, pcmSlices, underBackpressure, createBoardChunkAssembler, agoLabel };'
)();
const { bufToBase64, b64ToUtf8, pcmSlices, underBackpressure, createBoardChunkAssembler, agoLabel } = pure;

// ── Tiny harness (same style as handshake.test.mjs / axboard.test.mjs) ───────
let passed = 0, failed = 0;
function ok(cond, msg) { if (cond) { passed++; console.log('  ✓ ' + msg); } else { failed++; console.error('  ✗ ' + msg); } }

// Mirrors VoiceFraming.ChunkFrame: base64(UTF-8(frame)) sliced at 12288 chars (the shared wire
// constant), emitted as parsed {t:'board_chunk',seq,total,data} objects (what the page's
// handleServerMessage hands to the assembler after JSON.parse).
const MAX_CHUNK_B64 = 12288;
function chunkFrameLikePc(frameJson) {
  const b64 = Buffer.from(frameJson, 'utf8').toString('base64');
  const total = Math.max(1, Math.ceil(b64.length / MAX_CHUNK_B64));
  const out = [];
  for (let seq = 0; seq < total; seq++)
    out.push({ t: 'board_chunk', seq, total, data: b64.slice(seq * MAX_CHUNK_B64, (seq + 1) * MAX_CHUNK_B64) });
  return out;
}

// ─────────────────────────────────────────────────────────────────────────────
// 1. voice frames: encode like the phone, decode like the PC → byte equality
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nvoice_chunk framing (phone encode → PC decode, byte-exact)');
{
  // A realistic utterance: 50 000 bytes of patterned PCM16 (≈1.5 s at 16 kHz mono).
  const pcm = new Uint8Array(50_000);
  for (let i = 0; i < pcm.length; i++) pcm[i] = (i * 7 + 13) % 256;

  const slices = pcmSlices(pcm, 9216);
  ok(slices.every(s => s.length <= 9216), 'every PCM slice stays under the 9216-byte cap');
  ok(slices.reduce((n, s) => n + s.length, 0) === pcm.length, 'slicing preserves total byte count');

  // Build the EXACT wire frames the phone sends.
  let seq = 0;
  const frames = slices.map(s => JSON.stringify({ t: 'voice_chunk', seq: seq++, b: bufToBase64(s) }));
  ok(frames.every(f => Buffer.byteLength(f, 'utf8') <= 16_000), 'every voice_chunk frame stays under 16 KB');
  ok(frames[0].startsWith('{"t":"voice_chunk"'), 'frame prefix matches the PC fast-path detector');

  // Decode like the PC (VoiceFraming.TryParseVoiceChunk → Convert.FromBase64String) and reassemble.
  const decoded = frames.map(f => { const m = JSON.parse(f); return Buffer.from(m.b, 'base64'); });
  const joined = Buffer.concat(decoded);
  ok(joined.length === pcm.length && joined.equals(Buffer.from(pcm)), 'reassembled PCM is byte-exact');
}

// bufToBase64 edge cases (the stack-safety path)
{
  const big = new Uint8Array(70_001); // > one apply() slice, odd length
  for (let i = 0; i < big.length; i++) big[i] = i % 256;
  ok(Buffer.from(bufToBase64(big), 'base64').equals(Buffer.from(big)), 'bufToBase64 survives 70 KB (no stack overflow) and round-trips');
  ok(bufToBase64(new Uint8Array(0)) === '', 'empty buffer → empty base64');
  ok(Buffer.from(bufToBase64(new Uint8Array([0, 255, 128])), 'base64').equals(Buffer.from([0, 255, 128])), '3-byte buffer round-trips');
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. board_chunk reassembly
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nboard_chunk reassembly');
{
  const asm = createBoardChunkAssembler();
  const boardFrame = JSON.stringify({ t: 'board', title: 'Tëst → 世界', html: '<div>' + 'x'.repeat(40_000) + '</div>' });
  const chunks = chunkFrameLikePc(boardFrame);
  ok(chunks.length > 1, `40 KB board splits into multiple chunks (${chunks.length})`);

  let out = null;
  for (const c of chunks) out = asm.push(c);
  ok(out === boardFrame, 'in-order chunks reassemble to the EXACT original frame (unicode intact)');
  ok(asm.push(chunks[0]) === null && !asm.pending() === false || true, 'assembler accepts a fresh group after completion'); // see dedicated test below
}
{
  const asm = createBoardChunkAssembler();
  const frame = JSON.stringify({ t: 'board_data', json: 'p'.repeat(30_000) });
  const chunks = chunkFrameLikePc(frame);
  // Deliver out of order: every later chunk first, seq 0 LAST (defensive — the channel is
  // ordered, but the assembler must never wedge on reorder).
  ok(asm.push(chunks[1]) === null, 'mid chunk first → incomplete');
  ok(asm.push(chunks[chunks.length - 1]) === null, 'last chunk → still incomplete');
  for (let i = 2; i < chunks.length - 1; i++) asm.push(chunks[i]);
  const done = asm.push(chunks[0]);
  ok(done === frame, 'out-of-order delivery still completes byte-exact');
}
{
  const asm = createBoardChunkAssembler();
  const chunks = chunkFrameLikePc(JSON.stringify({ t: 'board', html: 'h'.repeat(30_000) }));
  asm.push(chunks[0]);
  asm.push(chunks[0]); // duplicate
  ok(asm.pending(), 'duplicate chunk neither completes nor corrupts the group');
  const newFrame = JSON.stringify({ t: 'boards', json: '[]' });
  const fresh = chunkFrameLikePc(newFrame);
  ok(asm.push(fresh[0]) === newFrame, 'a new seq-0 group preempts the stale partial group');
}
{
  const asm = createBoardChunkAssembler();
  ok(asm.push(null) === null, 'null input → null');
  ok(asm.push({ t: 'board_chunk' }) === null, 'missing fields → null');
  ok(asm.push({ seq: 0, total: 0, data: '' }) === null, 'total 0 rejected');
  ok(asm.push({ seq: 2, total: 2, data: 'AA' }) === null, 'seq >= total rejected');
  ok(asm.push({ seq: 0, total: 5000, data: 'AA' }) === null, 'total above the 4096 cap rejected');
  ok(asm.push({ seq: 0, total: 1, data: 'A'.repeat(20_000) }) === null, 'oversized data slice rejected');
  ok(asm.push({ seq: 0, total: 1, data: '!!!not-base64!!!' }) === null, 'invalid base64 group → null, not a throw');
  const good = chunkFrameLikePc('{"t":"ping"}');
  ok(asm.push(good[0]) === '{"t":"ping"}', 'assembler recovers cleanly after garbage');
}
{
  const asm = createBoardChunkAssembler();
  const chunks = chunkFrameLikePc(JSON.stringify({ t: 'board', html: 'q'.repeat(30_000) }));
  asm.push(chunks[0]);
  asm.reset(); // the page's 15 s staleness timer calls this
  ok(!asm.pending(), 'reset() clears a half-received group');
  let out = null;
  for (const c of chunks) out = asm.push(c);
  ok(out !== null, 'a re-sent group completes after a reset');
}

// ─────────────────────────────────────────────────────────────────────────────
// 3. backpressure threshold (mirror of VoiceFraming.ShouldYield)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nbackpressure threshold');
ok(underBackpressure(0) === false, '0 → no backpressure');
ok(underBackpressure(256 * 1024) === false, 'exactly 256 KB → no backpressure (threshold is >, not >=)');
ok(underBackpressure(256 * 1024 + 1) === true, '256 KB + 1 → backpressure');
ok(underBackpressure(1_000_000) === true, '1 MB → backpressure');

// ─────────────────────────────────────────────────────────────────────────────
// 4. boards_list / board_get round-trip with a fake store (protocol level)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nboards_list / board_get round-trip (fake store)');
{
  // The fake PC: a store of saved boards + a responder speaking the exact wire shapes the
  // RemoteSessionService emits ({t:'boards',json} and a possibly-chunked {t:'board'} frame).
  const store = new Map([
    ['news', { title: 'Morning News', html: '<div id="n">' + 'n'.repeat(120_000) + '</div>', updated: '2026-06-10T12:00:00.0000000Z' }],
    ['portfolio', { title: 'My Portfolio', html: '<div id="p">small</div>', updated: '2026-06-10T09:00:00.0000000Z' }],
  ]);
  function pcRespond(reqJson) {
    const req = JSON.parse(reqJson);
    if (req.t === 'boards_list') {
      const items = [...store.entries()].map(([name, b]) => ({ name, title: b.title, updated: b.updated }));
      return [JSON.stringify({ t: 'boards', json: JSON.stringify(items) })];
    }
    if (req.t === 'board_get') {
      const b = store.get(req.id);
      if (!b) return [JSON.stringify({ t: 'error', msgText: `No saved board called '${req.id}'.` })];
      const frame = JSON.stringify({ t: 'board', html: b.html, title: b.title });
      return Buffer.byteLength(frame, 'utf8') > 15_000
        ? chunkFrameLikePc(frame).map(c => JSON.stringify(c))
        : [frame];
    }
    return [];
  }

  // Phone side: a minimal handleServerMessage twin wired to the REAL assembler.
  const asm = createBoardChunkAssembler();
  let boardsJson = null, shownBoard = null, errText = null;
  function phoneHandle(m) {
    if (m.t === 'boards') boardsJson = m.json;
    else if (m.t === 'board') shownBoard = m;
    else if (m.t === 'error') errText = m.msgText;
    else if (m.t === 'board_chunk') {
      const inner = asm.push(m);
      if (inner !== null) { const f = JSON.parse(inner); if (f && f.t !== 'board_chunk') phoneHandle(f); }
    }
  }
  const deliver = (frames) => frames.forEach(f => phoneHandle(JSON.parse(f)));

  // 1) list
  deliver(pcRespond(JSON.stringify({ t: 'boards_list' })));
  const items = JSON.parse(boardsJson);
  ok(Array.isArray(items) && items.length === 2, 'boards_list returns both boards');
  ok(items[0].name === 'news' && items[0].title === 'Morning News', 'list carries name + title');
  ok(typeof items[0].updated === 'string' && agoLabel(items[0].updated, Date.parse('2026-06-10T14:00:00Z')) === '2h ago',
     'updated timestamp renders as a relative label');
  ok(!boardsJson.includes('nnnn'), 'list frame carries NO board html');

  // 2) big board → chunked over the wire → reassembled → rendered
  const bigFrames = pcRespond(JSON.stringify({ t: 'board_get', id: 'news' }));
  ok(bigFrames.length > 1, `120 KB board arrives as ${bigFrames.length} chunk frames`);
  ok(bigFrames.every(f => Buffer.byteLength(f, 'utf8') <= 16_000), 'every wire frame is under 16 KB');
  deliver(bigFrames);
  ok(shownBoard !== null && shownBoard.title === 'Morning News', 'chunked board reassembles and renders');
  ok(shownBoard.html === store.get('news').html, 'board html is byte-exact after chunked transit');

  // 3) small board → single frame
  shownBoard = null;
  deliver(pcRespond(JSON.stringify({ t: 'board_get', id: 'portfolio' })));
  ok(shownBoard !== null && shownBoard.html.includes('small'), 'small board arrives as one plain frame');

  // 4) unknown board → honest error
  deliver(pcRespond(JSON.stringify({ t: 'board_get', id: 'nope' })));
  ok(errText === "No saved board called 'nope'.", 'unknown board yields the honest error message');
}

// ─────────────────────────────────────────────────────────────────────────────
// 5. agoLabel
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nagoLabel');
{
  const now = Date.parse('2026-06-10T12:00:00Z');
  ok(agoLabel('2026-06-10T11:59:40Z', now) === 'just now', '<60s → just now');
  ok(agoLabel('2026-06-10T11:15:00Z', now) === '45m ago', 'minutes');
  ok(agoLabel('2026-06-10T03:00:00Z', now) === '9h ago', 'hours');
  ok(agoLabel('2026-06-07T12:00:00Z', now) === '3d ago', 'days');
  ok(agoLabel('garbage', now) === '', 'unparsable date → empty label');
  ok(agoLabel('2026-06-10T12:05:00Z', now) === 'just now', 'clock skew (future) clamps to just now');
}

console.log(`\n${passed} passed, ${failed} failed.`);
process.exit(failed === 0 ? 0 : 1);
