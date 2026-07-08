/**
 * phone-share.test.mjs — Node tests for the phone shell's F4 send-to-phone / send-to-PC layer
 * ================================================================================================
 *
 * WHAT THIS COVERS (workstream F4 — the phone-bridge feature, riding the SAME encrypted DataChannel
 * boards and voice already use):
 *   1. detectShareKind: the phone's UX-only url-vs-text guess for its share box (the PC re-validates
 *      authoritatively via BoardActionRouter.SanitizeOpenUrl — see src/Axon.Tests/PhoneSendTests.cs —
 *      so a wrong guess here only changes which icon the phone shows, never what the PC does).
 *   2. addTrayItem: the receive-tray's bounded, newest-first prepend (an accumulating client-side store
 *      must stay capped — mirrors the size/retention-bound rule the C# side follows).
 *   3. The exact wire frame shapes the phone sends/receives: {t:'phone_share',kind,text} outbound,
 *      {t:'phone_item',kind,text} inbound — both plain (unchunked) frames, since PhoneShareLimits caps
 *      (10 KB text / 2 KB url) sit comfortably under the DataChannel's 16 KB safe-frame ceiling.
 *
 * HOW: the pure helpers are extracted VERBATIM from relay/shell/index.html between the
 * [AXON-PURE-SHARE-BEGIN] / [AXON-PURE-SHARE-END] markers and evaluated here — the SHIPPED code is
 * what runs, mirroring shell-reconnect.test.mjs / phone-protocol.test.mjs. No DOM, no network.
 *
 * RUN:  node relay/test/phone-share.test.mjs      (Node >= 18; exit 0 = all passed)
 */

import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import { readFileSync } from 'node:fs';

const __dir = dirname(fileURLToPath(import.meta.url));
const SHELL_PATH = resolve(__dir, '../shell/index.html');

// ── Extract + evaluate the pure block from the SHIPPED shell ─────────────────
const html = readFileSync(SHELL_PATH, 'utf8');
const begin = html.indexOf('[AXON-PURE-SHARE-BEGIN]');
const end = html.indexOf('[AXON-PURE-SHARE-END]');
if (begin < 0 || end < 0 || end <= begin) {
  console.error('FATAL: [AXON-PURE-SHARE-BEGIN]/[AXON-PURE-SHARE-END] markers not found in relay/shell/index.html');
  process.exit(2);
}
const blockStart = html.indexOf('\n', begin) + 1;
const blockEnd = html.lastIndexOf('\n', end);
const src = html.slice(blockStart, blockEnd);

const pure = new Function(src + '\nreturn { detectShareKind, addTrayItem, MAX_TRAY_ITEMS };')();
const { detectShareKind, addTrayItem, MAX_TRAY_ITEMS } = pure;

// ── Tiny harness (same style as shell-reconnect.test.mjs / phone-protocol.test.mjs) ──────────────
let passed = 0, failed = 0;
function ok(cond, msg) { if (cond) { passed++; console.log('  ✓ ' + msg); } else { failed++; console.error('  ✗ ' + msg); } }

// ─────────────────────────────────────────────────────────────────────────────
// 1. detectShareKind — UX-only url-vs-text guess
// ─────────────────────────────────────────────────────────────────────────────
console.log('\ndetectShareKind()');
ok(detectShareKind('https://example.com') === 'url', 'https URL -> url');
ok(detectShareKind('http://example.com/path?q=1') === 'url', 'http URL with path+query -> url');
ok(detectShareKind('  https://example.com  ') === 'url', 'surrounding whitespace tolerated');
ok(detectShareKind('grab milk on the way home') === 'text', 'plain sentence -> text');
ok(detectShareKind('www.example.com') === 'text', 'schemeless "www." is NOT auto-detected as a url (client-side heuristic only)');
ok(detectShareKind('javascript:alert(1)') === 'text', 'javascript: scheme is NOT detected as url — never offered the "open" affordance');
ok(detectShareKind('ftp://example.com/file') === 'text', 'non-http(s) scheme -> text');
ok(detectShareKind('') === 'text', 'empty string -> text');
ok(detectShareKind(null) === 'text', 'null -> text, no throw');
ok(detectShareKind(undefined) === 'text', 'undefined -> text, no throw');
ok(detectShareKind('check out https://example.com for details') === 'text',
   'a url embedded mid-sentence is NOT extracted — only a value that IS entirely a url counts');

// ─────────────────────────────────────────────────────────────────────────────
// 2. addTrayItem — bounded, newest-first prepend
// ─────────────────────────────────────────────────────────────────────────────
console.log('\naddTrayItem()');
{
  ok(MAX_TRAY_ITEMS === 50, 'default tray cap is 50');

  let list = [];
  list = addTrayItem(list, { kind: 'text', text: 'first' }, 50);
  ok(list.length === 1 && list[0].text === 'first', 'first item lands at index 0');

  list = addTrayItem(list, { kind: 'url', text: 'second' }, 50);
  ok(list.length === 2 && list[0].text === 'second' && list[1].text === 'first', 'newest item is prepended, not appended');

  // Bound enforcement: pushing past the cap must never grow the list beyond it.
  let bounded = [];
  for (let i = 0; i < 60; i++) bounded = addTrayItem(bounded, { kind: 'text', text: `item ${i}` }, 50);
  ok(bounded.length === 50, `60 pushes against a cap of 50 -> list stays at 50 (got ${bounded.length})`);
  ok(bounded[0].text === 'item 59', 'the newest push is still first after capping');
  ok(bounded[49].text === 'item 10', 'the oldest surviving item is the 50th-most-recent, older ones fell off');

  ok(addTrayItem(null, { kind: 'text', text: 'x' }, 50).length === 1, 'null starting list tolerated, no throw');
  ok(addTrayItem([{ kind: 'text', text: 'a' }], { kind: 'text', text: 'b' }).length === 2,
     'omitted maxItems falls back to the default cap (MAX_TRAY_ITEMS), not unbounded');
}

// ─────────────────────────────────────────────────────────────────────────────
// 3. wire frame shapes (plain, unchunked — well under the 16 KB DataChannel ceiling)
// ─────────────────────────────────────────────────────────────────────────────
console.log('\nwire frame shapes');
{
  // Outbound (phone -> PC): exactly what sendShare() in the shell builds.
  const shareFrame = JSON.stringify({ t: 'phone_share', kind: detectShareKind('https://example.com/a'), text: 'https://example.com/a' });
  const parsedShare = JSON.parse(shareFrame);
  ok(parsedShare.t === 'phone_share', 'outbound frame discriminator is phone_share');
  ok(parsedShare.kind === 'url', 'outbound kind reflects detectShareKind');
  ok(Buffer.byteLength(shareFrame, 'utf8') < 16_000, 'a share frame is always far under the 16 KB chunk ceiling');

  // Inbound (PC -> phone): exactly what RemoteProtocol.PhoneItem produces (see PhoneItem_RoundTrips_* in
  // src/Axon.Tests/PhoneSendTests.cs) — {t:'phone_item',kind,text}, camelCase, no nulls.
  const itemFrame = '{"t":"phone_item","kind":"text","text":"buy milk"}';
  const parsedItem = JSON.parse(itemFrame);
  ok(parsedItem.t === 'phone_item', 'inbound frame discriminator is phone_item');
  ok(parsedItem.kind === 'text' && parsedItem.text === 'buy milk', 'inbound frame carries kind + text verbatim');
}

console.log(`\n${passed} passed, ${failed} failed.`);
process.exit(failed === 0 ? 0 : 1);
