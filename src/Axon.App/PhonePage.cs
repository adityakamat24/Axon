namespace Axon;

/// <summary>
/// The phone companion PWA — ONE self-contained HTML file in the Axon design language. Served by
/// <see cref="RemoteServer"/> at "/". Text turns work over plain LAN HTTP; the hold-to-talk button appears
/// automatically when the page is served from a SECURE context (https — e.g. Tailscale Serve — or localhost),
/// because phone browsers gate getUserMedia on it. Voice-in: AudioWorklet → lerp-resample to 16 kHz Int16
/// (the same algorithm the desktop capture uses) → binary WebSocket frames on LAN, or base64
/// {t:'voice_chunk',seq,b} text frames on the WebRTC DataChannel (it is text-only). Replies: text + audio
/// (autoplay unlocked by the first user gesture; chunk-framed as audio_chunk over RTC) + the turn's canvas
/// board rendered in an iframe (chunk-framed as board_chunk over RTC). The header's boards button opens a
/// drawer that lists the PC's SAVED boards (boards_list) and re-renders any of them on tap (board_get).
/// The [AXON-PURE] helper block is extracted and unit-tested by relay/test/phone-protocol.test.mjs.
/// </summary>
internal static class PhonePage
{
    public const string Manifest = """
        {
          "name": "Axon",
          "short_name": "Axon",
          "id": "/",
          "scope": "/",
          "display": "standalone",
          "background_color": "#0A0A0C",
          "theme_color": "#0A0A0C",
          "start_url": "/",
          "icons": [
            { "src": "/icon-192.png", "sizes": "192x192", "type": "image/png", "purpose": "any" },
            { "src": "/icon-192.png", "sizes": "192x192", "type": "image/png", "purpose": "maskable" }
          ]
        }
        """;

    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover, user-scalable=no">
<meta name="color-scheme" content="dark">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
<link rel="manifest" href="/manifest.json">
<title>Axon</title>
<style>
  :root{--bg:#0A0A0C;--surface:#16161E;--border:#2AFFFFFF1A;--accent:#2563EB;--accent2:#3B78F0;
        --text:#ECECF0;--muted:#8C8C97;--amber:#E2C36A;--green:#4ADE80;}
  *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
  html,body{margin:0;height:100%;background:var(--bg);color:var(--text);
    font-family:'Segoe UI',system-ui,-apple-system,sans-serif;overscroll-behavior:none}
  #app{display:flex;flex-direction:column;height:100%;height:100dvh;padding:env(safe-area-inset-top) 0 env(safe-area-inset-bottom)}

  /* header */
  #hdr{display:flex;align-items:center;gap:10px;padding:14px 18px 10px}
  #mark{width:24px;height:24px;border-radius:50%;background:var(--accent);position:relative;flex:none}
  #mark::after{content:"";position:absolute;inset:6px;border:2px solid #fff;border-radius:50%}
  #title{font-weight:600;font-size:16px}
  #notif{margin-left:auto;background:none;border:0;font-size:18px;opacity:.45;cursor:pointer;padding:2px 6px}
  #notif.on{opacity:1}
  #state{display:flex;align-items:center;gap:7px;font-size:12px;color:var(--muted)}
  #dot{width:8px;height:8px;border-radius:50%;background:#555;transition:background .2s}
  #dot.ok{background:var(--green)} #dot.busy{background:var(--accent);animation:pulse 1s infinite}
  #dot.listen{background:#E25C5C;animation:pulse .8s infinite}
  @keyframes pulse{50%{opacity:.4}}

  /* feed */
  #feed{flex:1;overflow-y:auto;padding:6px 18px;display:flex;flex-direction:column;gap:10px}
  .msg{max-width:86%;padding:10px 14px;border-radius:16px;font-size:14.5px;line-height:1.45;
    animation:in .25s cubic-bezier(.2,.7,.3,1)}
  .me{align-self:flex-end;background:var(--accent);color:#fff;border-bottom-right-radius:6px}
  .ax{align-self:flex-start;background:var(--surface);border:1px solid rgba(255,255,255,.08);border-bottom-left-radius:6px}
  .sys{align-self:center;font-size:12px;color:var(--muted);padding:4px 10px}
  .interim{align-self:flex-end;color:var(--muted);font-style:italic}
  .activity{align-self:flex-start;color:var(--accent2);font-size:12.5px;opacity:.9;animation:apulse 1.4s ease-in-out infinite}
  @keyframes apulse{50%{opacity:.45}}
  /* a reply currently being spoken: tappable to stop, with a subtle speaker cue */
  .ax.playing{cursor:pointer;box-shadow:0 0 0 1px rgba(59,120,240,.5)}
  .ax.playing::after{content:" ⏹";color:var(--accent2);font-size:12px;opacity:.8}
  @keyframes in{from{opacity:0;transform:translateY(8px)}}

  /* board */
  #boardwrap{display:none;margin:4px 12px;border:1px solid rgba(255,255,255,.10);border-radius:14px;overflow:hidden;flex:none;position:relative}
  #boardwrap.show{display:block;height:42dvh}
  #board{width:100%;height:100%;border:0;background:#0E0E13}
  #boardx{position:absolute;top:8px;right:8px;width:30px;height:30px;border-radius:50%;border:0;
    background:rgba(0,0,0,.55);color:#fff;font-size:15px;backdrop-filter:blur(4px)}

  /* confirm card */
  #confirm{display:none;margin:4px 18px;background:#1d1a10;border:1px solid rgba(226,195,106,.45);
    border-radius:14px;padding:14px}
  #confirm.show{display:block;animation:in .25s}
  #cTitle{font-weight:600;color:var(--amber);font-size:14px}
  #cDetail{font-size:13px;margin:7px 0;color:var(--text)}
  #cMeta{font-size:11px;color:var(--muted);word-break:break-all}
  #cBtns{display:flex;gap:10px;margin-top:12px}
  #cBtns button{flex:1;height:42px;border-radius:10px;border:0;font-size:14px;font-weight:600}
  #cYes{background:var(--accent);color:#fff} #cNo{background:#2A2A30;color:var(--text)}

  /* composer */
  #bar{display:flex;gap:10px;align-items:flex-end;padding:10px 14px 14px}
  #input{flex:1;background:#0B0B0E;color:var(--text);border:1px solid rgba(255,255,255,.16);
    border-radius:14px;padding:11px 14px;font-size:15px;font-family:inherit;resize:none;max-height:110px;outline:none}
  #input:focus{border-color:var(--accent)}
  .btn{width:46px;height:46px;border-radius:50%;border:0;flex:none;display:grid;place-items:center;font-size:18px}
  #send{background:var(--accent);color:#fff}
  #mic{background:var(--surface);color:var(--text);border:1px solid rgba(255,255,255,.16);display:none;
    touch-action:none;user-select:none;-webkit-user-select:none}
  #mic.held{background:#E25C5C;border-color:#E25C5C;transform:scale(1.12);transition:transform .12s}

  /* boards drawer (browse saved boards) */
  #boardsBtn{margin-left:auto;background:none;border:0;font-size:17px;opacity:.45;cursor:pointer;padding:2px 6px;color:var(--text)}
  #drawer{position:fixed;left:0;right:0;bottom:0;max-height:62dvh;background:var(--surface);
    border:1px solid rgba(255,255,255,.10);border-bottom:0;border-radius:18px 18px 0 0;z-index:9;
    transform:translateY(105%);transition:transform .25s cubic-bezier(.2,.7,.3,1);
    display:flex;flex-direction:column;padding-bottom:env(safe-area-inset-bottom)}
  #drawer.show{transform:translateY(0)}
  #dHead{display:flex;align-items:center;justify-content:space-between;padding:14px 18px 8px;
    font-weight:600;font-size:15px;flex:none}
  #dClose{background:none;border:0;color:var(--muted);font-size:15px;padding:2px 8px}
  #dList{overflow-y:auto;padding:0 10px 12px}
  .dItem{padding:11px 10px;border-radius:10px;cursor:pointer}
  .dItem:active{background:rgba(255,255,255,.06)}
  .dTitle{font-size:14.5px}
  .dMeta{font-size:11.5px;color:var(--muted);margin-top:2px}
  .dEmpty{padding:18px 10px;color:var(--muted);font-size:13px;text-align:center}

  /* pairing screen */
  #pair{position:fixed;inset:0;background:var(--bg);display:none;place-items:center;z-index:10;text-align:center;padding:30px}
  #pair.show{display:grid}
  #pair h2{font-size:20px;margin:14px 0 8px} #pair p{color:var(--muted);font-size:14px;max-width:300px}

  /* share drawer (F4: send-to-phone receive tray / send-to-PC share box) — reuses .dItem/.dEmpty/.dTitle
     from the boards drawer above; boardsBtn already claimed the header's margin-left:auto slot. */
  #shareBtn{background:none;border:0;font-size:16px;opacity:.45;cursor:pointer;padding:2px 6px;color:var(--text)}
  #shareDrawer{position:fixed;left:0;right:0;bottom:0;max-height:62dvh;background:var(--surface);
    border:1px solid rgba(255,255,255,.10);border-bottom:0;border-radius:18px 18px 0 0;z-index:9;
    transform:translateY(105%);transition:transform .25s cubic-bezier(.2,.7,.3,1);
    display:flex;flex-direction:column;padding-bottom:env(safe-area-inset-bottom)}
  #shareDrawer.show{transform:translateY(0)}
  #sdHead{display:flex;align-items:center;justify-content:space-between;padding:14px 18px 8px;
    font-weight:600;font-size:15px;flex:none}
  #sdClose{background:none;border:0;color:var(--muted);font-size:15px;padding:2px 8px}
  #sdSend{display:flex;gap:8px;padding:0 14px 12px;flex:none}
  #shareInput{flex:1;background:#0B0B0E;color:var(--text);border:1px solid rgba(255,255,255,.16);
    border-radius:12px;padding:10px 12px;font-size:14px;font-family:inherit;outline:none}
  #shareInput:focus{border-color:var(--accent)}
  #shareSendBtn{background:var(--accent);color:#fff;border:0;border-radius:12px;padding:0 16px;font-size:13px;font-weight:600}
  #shareList{overflow-y:auto;padding:0 10px 12px}
</style>
</head>
<body>
<script>function dbg(m){}</script>
<div id="app">
  <div id="hdr">
    <div id="mark"></div><div id="title">Axon</div>
    <button id="boardsBtn" title="Saved boards">▦</button>
    <button id="shareBtn" title="Send &amp; receive">⇄</button>
    <button id="notif" title="Notifications" style="margin-left:0">🔔</button>
    <div id="state"><span id="stateText">connecting</span><span id="dot"></span></div>
  </div>
  <div id="feed"></div>
  <div id="boardwrap"><iframe id="board" sandbox="allow-scripts allow-popups"></iframe><button id="boardx">✕</button></div>
  <div id="confirm">
    <div id="cTitle"></div><div id="cDetail"></div><div id="cMeta"></div>
    <div id="cBtns"><button id="cNo">Deny</button><button id="cYes">Approve</button></div>
  </div>
  <div id="drawer"><div id="dHead"><span>Saved boards</span><button id="dClose">✕</button></div><div id="dList"></div></div>
  <div id="shareDrawer">
    <div id="sdHead"><span>Send &amp; receive</span><button id="sdClose">✕</button></div>
    <div id="sdSend">
      <input id="shareInput" placeholder="Paste a link or type a note…" maxlength="4000">
      <button id="shareSendBtn">Send to PC</button>
    </div>
    <div id="shareList"></div>
  </div>
  <div id="bar">
    <textarea id="input" rows="1" placeholder="Ask Axon…" enterkeyhint="send"></textarea>
    <button id="mic" class="btn">🎙</button>
    <button id="send" class="btn">➤</button>
  </div>
</div>
<div id="pair"><div>
  <div id="mark" style="margin:0 auto;width:40px;height:40px"></div>
  <h2>Pair this phone</h2>
  <p id="pairMsg">On your PC, open Axon's tray menu → "Pair your phone…". Scan the QR, or type the 6-character code below.</p>
  <div style="display:flex;gap:8px;margin-top:16px;justify-content:center">
    <input id="codeInput" maxlength="6" autocapitalize="characters" autocomplete="off"
      placeholder="CODE" style="width:130px;background:#0B0B0E;color:#ECECF0;border:1px solid rgba(255,255,255,.18);
      border-radius:12px;padding:11px;font-size:18px;font-family:Consolas,monospace;text-align:center;letter-spacing:3px;text-transform:uppercase;outline:none">
    <button id="codeBtn" style="background:#2563EB;color:#fff;border:0;border-radius:12px;padding:0 18px;font-size:15px;font-weight:600">Pair</button>
  </div>
  <p id="pairErr" style="color:#E2C36A;font-size:13px;margin-top:12px;min-height:16px"></p>
</div></div>

<script>
(() => {
  const $ = id => document.getElementById(id);
  const feed = $('feed'), input = $('input'), micBtn = $('mic');
  let ws = null, token = localStorage.getItem('axonToken'), reconnectMs = 1000, wantConnect = false;
  let audioCtx = null, unlocked = false, everDropped = false;

  // A STABLE per-phone id so re-pairing replaces this phone's entry instead of making a duplicate on the PC.
  let deviceId = localStorage.getItem('axonDeviceId');
  if (!deviceId) { deviceId = (crypto.randomUUID ? crypto.randomUUID() : String(Date.now()) + Math.random()); localStorage.setItem('axonDeviceId', deviceId); }

  // ── pure transport helpers ─────────────────────────────────────────────────
  // [AXON-PURE-BEGIN] — this block is extracted VERBATIM by relay/test/phone-protocol.test.mjs and
  // executed under Node. Keep it dependency-free: no DOM, no closures over page state. atob/btoa
  // and TextDecoder exist in both browsers and Node >= 18. Wire constants must match
  // src/Axon.App/VoiceFraming.cs (MaxChunkBase64Chars = 12288, backpressure high water = 256 KB).

  // base64 for ArrayBuffer/TypedArray slices — avoids spread-into-String which blows the stack on
  // large buffers (iOS Safari caps Function.apply args around 65k).
  function bufToBase64(buf) {
    const bytes = buf instanceof Uint8Array ? buf : new Uint8Array(buf);
    let s = '';
    const SLICE = 4096;
    for (let i = 0; i < bytes.length; i += SLICE)
      s += String.fromCharCode.apply(null, bytes.subarray(i, Math.min(i + SLICE, bytes.length)));
    return btoa(s);
  }

  // base64(UTF-8 bytes) → string. Throws on invalid base64 (callers catch).
  function b64ToUtf8(b64) {
    const bin = atob(b64);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    return new TextDecoder('utf-8').decode(bytes);
  }

  // Splits one PCM16 buffer into <= maxBytes slices, each becoming its own voice_chunk frame —
  // a render-jank backlog can flush a large buffer at once, and a single oversized DataChannel
  // message would be truncated/dropped. 9216 bytes -> 12288 base64 chars (the shared chunk cap).
  function pcmSlices(u8, maxBytes) {
    const cap = maxBytes || 9216;
    const out = [];
    for (let i = 0; i < u8.length; i += cap) out.push(u8.subarray(i, Math.min(i + cap, u8.length)));
    return out;
  }

  // Pure backpressure threshold — mirror of VoiceFraming.ShouldYield (256 KB high water).
  function underBackpressure(bufferedAmount) { return bufferedAmount > 256 * 1024; }

  // Reassembles {t:'board_chunk', seq, total, data} frames — base64 slices of ONE UTF-8 JSON frame
  // (board / board_data / boards). Returns the decoded inner-frame JSON string when the group
  // completes, else null. The DataChannel is reliable+ordered so one group is in flight at a time:
  // a total change starts a fresh group, and seq 0 starts a fresh group ONLY when slot 0 is already
  // filled (a true restart — ordered delivery means a stale half group always holds its seq 0, so
  // this never misfires on out-of-order delivery within one group). Malformed input resets — a
  // half-delivered group can never wedge the next one.
  function createBoardChunkAssembler() {
    let parts = null, total = 0, got = 0;
    function reset() { parts = null; total = 0; got = 0; }
    return {
      reset,
      pending() { return parts !== null; },
      push(m) {
        if (!m || typeof m.seq !== 'number' || typeof m.total !== 'number' || typeof m.data !== 'string') return null;
        if (m.total < 1 || m.total > 4096 || m.seq < 0 || m.seq >= m.total || m.data.length > 16384) { reset(); return null; }
        if (!parts || total !== m.total || (m.seq === 0 && parts[0] !== null)) { parts = new Array(m.total).fill(null); total = m.total; got = 0; }
        if (parts[m.seq] === null) { parts[m.seq] = m.data; got++; }
        if (got < total) return null;
        const joined = parts.join('');
        reset();
        try { return b64ToUtf8(joined); } catch (e) { return null; }
      }
    };
  }

  // "2h ago" labels for the boards drawer.
  function agoLabel(iso, nowMs) {
    const t = Date.parse(iso || '');
    if (!isFinite(t)) return '';
    const s = Math.max(0, ((nowMs === undefined ? Date.now() : nowMs) - t) / 1000);
    if (s < 60) return 'just now';
    if (s < 3600) return Math.floor(s / 60) + 'm ago';
    if (s < 86400) return Math.floor(s / 3600) + 'h ago';
    return Math.floor(s / 86400) + 'd ago';
  }
  // [AXON-PURE-END]

  // ── F4: send-to-phone / send-to-PC — pure helpers ──────────────────────────
  // Same functions, verbatim, as relay/shell/index.html's [AXON-PURE-SHARE-BEGIN/END] block (extracted by
  // relay/test/phone-share.test.mjs from THAT file — this copy is the LAN-served twin, kept in sync by hand
  // like the rest of this page's relationship to relay/shell/index.html; see relay/SHELL_DEPLOY.md).
  const MAX_TRAY_ITEMS = 50;

  function detectShareKind(value) {
    if (typeof value !== 'string') return 'text';
    const v = value.trim();
    if (!v) return 'text';
    try {
      const u = new URL(v);
      return (u.protocol === 'http:' || u.protocol === 'https:') ? 'url' : 'text';
    } catch (e) { return 'text'; }
  }

  function addTrayItem(list, item, maxItems) {
    const cap = (typeof maxItems === 'number' && maxItems > 0) ? maxItems : MAX_TRAY_ITEMS;
    const base = Array.isArray(list) ? list : [];
    const next = [item, ...base];
    return next.length > cap ? next.slice(0, cap) : next;
  }

  // ── WebRTC transport (relay path) ─────────────────────────────────────────
  //
  // CRYPTO DERIVATION — must match src/Axon.Core/RtcPairing.cs EXACTLY.
  //
  // All inputs are UTF-8 encoded.  The pairing code is normalized (uppercase, no dashes/spaces)
  // before any derivation — mirroring RtcPairing.NormalizeCode().
  //
  //   codeHash        = SHA-256(UTF-8(normalizedCode))          — hex, relay channel id
  //   signalingKey    = HKDF-SHA-256(ikm=UTF-8(normalizedCode),
  //                                  salt=UTF-8("axon-rtc-v1"),
  //                                  info=UTF-8("signaling-aes-key"),
  //                                  length=256 bits / 32 bytes)
  //   authToken       = HKDF-SHA-256(ikm=UTF-8(normalizedCode),
  //                                  salt=UTF-8("axon-rtc-v1"),
  //                                  info=UTF-8("auth-token"),
  //                                  length=256 bits / 32 bytes)
  //                     → base64url (+ → -, / → _, no padding)
  //
  // Seal layout: [12B random nonce][ciphertext][16B GCM tag]
  //   SubtleCrypto.encrypt({AES-GCM, iv:nonce, tagLength:128}) returns ciphertext‖tag.
  //   Wire format = nonce ‖ (ciphertext ‖ tag), base64-encoded (standard, not url-safe).
  //
  // Inner JSON: {"kind":"sdp","type":"offer"|"answer","sdp":"..."}
  //             {"kind":"ice","candidate":"...","sdpMid":"0","sdpMLineIndex":0}
  //
  // See relay/INTEROP_CHECK.md for the full field-by-field mapping.

  const enc = new TextEncoder();

  function normalizeCode(raw) {
    return raw.replace(/-/g, '').replace(/ /g, '').toUpperCase().trim();
  }

  async function importHkdfKey(codeNorm) {
    return crypto.subtle.importKey('raw', enc.encode(codeNorm), 'HKDF', false, ['deriveBits']);
  }

  async function hkdfDerive(hkdfKey, infoStr) {
    const bits = await crypto.subtle.deriveBits(
      { name: 'HKDF', hash: 'SHA-256',
        salt: enc.encode('axon-rtc-v1'),
        info: enc.encode(infoStr) },
      hkdfKey, 256);
    return new Uint8Array(bits); // 32 bytes
  }

  async function deriveKeys(codeRaw) {
    const norm = normalizeCode(codeRaw);
    const hkdfKey = await importHkdfKey(norm);
    const [sigKeyBytes, authBytes] = await Promise.all([
      hkdfDerive(hkdfKey, 'signaling-aes-key'),
      hkdfDerive(hkdfKey, 'auth-token'),
    ]);
    const sigKey = await crypto.subtle.importKey('raw', sigKeyBytes, {name:'AES-GCM'}, false, ['encrypt','decrypt']);
    const authToken = btoa(String.fromCharCode(...authBytes))
      .replace(/\+/g,'-').replace(/\//g,'_').replace(/=/g,'');
    return { sigKey, authToken };
  }

  async function codeHashHex(codeRaw) {
    const norm = normalizeCode(codeRaw);
    const buf = await crypto.subtle.digest('SHA-256', enc.encode(norm));
    return Array.from(new Uint8Array(buf)).map(b=>b.toString(16).padStart(2,'0')).join('');
  }

  // AES-256-GCM seal: returns Uint8Array [12B nonce | ciphertext | 16B tag]
  async function sealBlob(sigKey, innerJson) {
    const nonce = crypto.getRandomValues(new Uint8Array(12));
    const ctWithTag = new Uint8Array(await crypto.subtle.encrypt(
      {name:'AES-GCM', iv: nonce, tagLength: 128}, sigKey, enc.encode(innerJson)));
    const result = new Uint8Array(12 + ctWithTag.byteLength);
    result.set(nonce, 0);
    result.set(ctWithTag, 12);
    return result;
  }

  // AES-256-GCM open: returns inner JSON string, or null on authentication failure
  async function openBlob(sigKey, sealedB64) {
    try {
      const sealed = Uint8Array.from(atob(sealedB64), c => c.charCodeAt(0));
      if (sealed.length < 28) return null; // 12 nonce + 16 tag minimum
      const nonce = sealed.slice(0, 12);
      const ctWithTag = sealed.slice(12); // ciphertext + tag (SubtleCrypto handles the split internally)
      const plain = await crypto.subtle.decrypt(
        {name:'AES-GCM', iv: nonce, tagLength: 128}, sigKey, ctWithTag);
      return new TextDecoder().decode(plain);
    } catch { return null; }
  }

  function u8ToBase64(bytes) {
    return btoa(String.fromCharCode(...bytes));
  }

  // ── WebRTC state ─────────────────────────────────────────────────────────
  let rtcCode = null, rtcRelayUrl = null, rtcSigKey = null, rtcAuthToken = null;
  let rtcWs = null, rtcPc = null, rtcDc = null;
  let rtcReady = false; // DataChannel open and ready
  let rtcIceServers = [];          // short-lived TURN servers fetched from the relay (cellular/NAT traversal)
  let rtcConnectTimer = null;      // watchdog: surface a clear error if no DataChannel opens in time
  let rtcRetryScheduled = false;   // we auto-retry once on the first timeout before asking the user

  // ── Abstract transport: send / recv behind one interface ──────────────────
  // The rest of the app code never calls ws.send() directly — it calls transport.send().
  // transport.recv is set to a handler function that processes incoming frames.
  // This lets LAN-WS and WebRTC-DataChannel share identical frame-level code.

  const transport = {
    mode: 'lan', // 'lan' | 'rtc'
    send(text) {
      if (this.mode === 'lan') {
        if (ws?.readyState === 1) ws.send(text);
      } else {
        if (rtcDc?.readyState === 'open') rtcDc.send(text);
      }
    },
    isOpen() {
      return this.mode === 'lan' ? ws?.readyState === 1 : rtcDc?.readyState === 'open';
    }
  };

  // Fetch short-lived TURN ICE servers from the relay's /turn endpoint. The relay mints them with its
  // TURN API token (a server-side secret); the phone never holds a long-lived secret. Returns [] on any
  // failure so we degrade to STUN-only rather than blocking the connection.
  async function fetchTurnIce(codeHash, relayWss) {
    try {
      const https = relayWss.replace(/^wss:/i, 'https:').replace(/^ws:/i, 'http:');
      const origin = new URL(https).origin;
      const ctl = new AbortController();
      const t = setTimeout(() => ctl.abort(), 6000);
      const r = await fetch(origin + '/turn?h=' + codeHash, { cache: 'no-store', signal: ctl.signal });
      clearTimeout(t);
      if (!r.ok) return [];
      const d = await r.json();
      if (!d || !d.iceServers) return [];
      // Cloudflare returns iceServers as an OBJECT {urls:[...],username,credential}; browsers accept it
      // directly. Tolerate an array form too.
      return Array.isArray(d.iceServers) ? d.iceServers : [d.iceServers];
    } catch (e) { return []; }
  }

  // Watchdog action: no DataChannel opened within the deadline. Auto-retry once (most failures are a
  // transient relay/PC hiccup), then surface an honest, specific error — never a silent "connecting".
  function rtcConnectTimedOut() {
    rtcConnectTimer = null;
    if (rtcReady || transport.isOpen()) return; // already connected (RTC or LAN) — nothing to report
    setState('offline');
    if (!rtcRetryScheduled) {
      rtcRetryScheduled = true;
      sys("Couldn't reach your PC yet — retrying. Make sure Axon is open and the PC is awake.");
      setTimeout(() => {
        if (!rtcReady && !transport.isOpen() && rtcCode && rtcRelayUrl) { setState('connecting'); rtcConnect(rtcCode, rtcRelayUrl); }
      }, 5000);
    } else {
      sys("Still can't connect. Check that Axon is running on your PC and that this phone has internet. Tap the status dot to try again.");
    }
  }

  // ── RTC: connect to signaling relay and negotiate ──────────────────────────
  async function rtcConnect(codeRaw, relayWss) {
    if (rtcPc) { try { rtcPc.close(); } catch {} rtcPc = null; rtcDc = null; rtcReady = false; }
    if (rtcWs) { try { rtcWs.close(); } catch {} rtcWs = null; }

    // Watchdog: if no DataChannel opens within the deadline, surface a clear error instead of a silent hang.
    if (rtcConnectTimer) { clearTimeout(rtcConnectTimer); }
    rtcConnectTimer = setTimeout(rtcConnectTimedOut, 20000);

    try {
      const hash = await codeHashHex(codeRaw);
      const { sigKey, authToken } = await deriveKeys(codeRaw);
      rtcSigKey = sigKey; rtcAuthToken = authToken;

      // Fetch short-lived TURN ICE servers so the call can traverse symmetric NAT / CGNAT (cellular).
      // Non-fatal: an empty list just means STUN-only (works on most Wi-Fi, fails on strict cellular).
      rtcIceServers = await fetchTurnIce(hash, relayWss);
      dbg('turn ice n=' + rtcIceServers.length);

      // role=ph: the relay rendezvous keys by role so a phone reconnect replaces only the stale phone
      // socket, never the PC. Without a role the PC and phone would collide on the same default slot.
      const wsUrl = relayWss.replace(/\/$/, '') + '/pair/' + hash + '?r=ph';
      const rws = new WebSocket(wsUrl);
      rtcWs = rws;

      rws.onopen = () => {
        dbg('relay OPEN -> offer');
        setState('pairing');
        rtcCreateOffer();
      };
      rws.onclose = () => {
        if (transport.mode === 'rtc' && !rtcReady) {
          setState('reconnecting');
        }
      };
      rws.onerror = () => { dbg('relay WS ERROR url='+wsUrl); };
      rws.onmessage = async ev => {
        let m;
        try { m = JSON.parse(ev.data); } catch { return; }
        if (m.t === 'peer-joined') {
          // The PC (re)joined the channel. If we're not connected yet, (re)send our offer — a freshly
          // (re)connected PC has a NEW peer connection waiting for one. This also covers "phone connected
          // first": that first offer reached no peer, so we re-offer the moment the PC shows up.
          if (!rtcReady) { dbg('peer-joined -> (re)offer'); rtcCreateOffer(); }
        } else if (m.t === 'peer-left') {
          if (transport.mode === 'rtc') { rtcReady = false; setState('reconnecting'); }
        } else if (m.t === 'blob') {
          const inner = await openBlob(rtcSigKey, m.b);
          if (!inner) return;
          let p; try { p = JSON.parse(inner); } catch { return; }
          if (p.kind === 'sdp' && p.type === 'answer') {
            try { await rtcPc.setRemoteDescription({type:'answer', sdp: p.sdp}); } catch {}
          } else if (p.kind === 'ice') {
            try { await rtcPc.addIceCandidate({candidate: p.candidate, sdpMid: p.sdpMid, sdpMLineIndex: p.sdpMLineIndex}); } catch {}
          }
        }
      };
    } catch (e) {
      // If relay connect fails, we are still on LAN path
    }
  }

  async function rtcSendBlob(innerJson) {
    if (!rtcWs || rtcWs.readyState !== 1 || !rtcSigKey) return;
    const sealed = await sealBlob(rtcSigKey, innerJson);
    rtcWs.send(JSON.stringify({t:'blob', b: u8ToBase64(sealed)}));
  }

  async function rtcCreateOffer() {
    // Re-offer (on peer-joined / reconnect) must not leak the previous peer connection.
    if (rtcPc) { try { rtcPc.close(); } catch {} }
    const pc = new RTCPeerConnection({iceServers:[
      {urls:'stun:stun.l.google.com:19302'},
      {urls:'stun:stun.cloudflare.com:3478'},
      ...rtcIceServers,   // short-lived TURN (cellular / symmetric-NAT traversal)
    ]});
    rtcPc = pc;

    // DataChannel — label "axon". The PHONE (offerer) is the sole creator; the PC answerer RECEIVES it
    // via ondatachannel (both creating made two unlinked channels — see lessons.md).
    const dc = pc.createDataChannel('axon');
    rtcDc = dc;

    dc.onopen = () => {
      rtcReady = true;
      transport.mode = 'rtc';
      if (rtcConnectTimer) { clearTimeout(rtcConnectTimer); rtcConnectTimer = null; }
      rtcRetryScheduled = false;
      // Close the LAN WebSocket once RTC is up (don't need two connections)
      try { if (ws) { wantConnect = false; ws.close(); ws = null; } } catch {}
      // Send the auth token as the first frame (RtcSessionBridge derives and verifies this)
      dc.send(JSON.stringify({t:'auth', token: rtcAuthToken}));
      reconnectMs = 1000;
      setState('idle');
      $('pair').classList.remove('show');
    };
    dc.onclose = () => {
      rtcReady = false;
      if (transport.mode === 'rtc') {
        transport.mode = 'lan';
        setState('reconnecting');
        // Fall back to LAN reconnect
        wantConnect = true;
        setTimeout(() => { reconnectMs = 1000; connect(); }, 1000);
      }
    };
    dc.onerror = () => {};
    dc.onmessage = ev => {
      if (typeof ev.data !== 'string') return;
      // Reuse the exact same message handler as the LAN WebSocket path
      handleServerMessage(JSON.parse(ev.data));
    };

    pc.onicecandidate = async e => {
      if (!e.candidate) return;
      await rtcSendBlob(JSON.stringify({kind:'ice', candidate: e.candidate.candidate,
        sdpMid: e.candidate.sdpMid ?? '0', sdpMLineIndex: e.candidate.sdpMLineIndex ?? 0}));
    };
    pc.onconnectionstatechange = () => {
      if (pc.connectionState === 'failed' || pc.connectionState === 'closed') {
        rtcReady = false;
      }
    };

    const offer = await pc.createOffer();
    await pc.setLocalDescription(offer);
    await rtcSendBlob(JSON.stringify({kind:'sdp', type:'offer', sdp: offer.sdp}));
  }

  // ── pairing: scan the QR (?code=XXXXXX or #c=CODE&s=wss://...) OR type the code ──
  async function tryPair(code) {
    const name = (navigator.userAgentData?.platform || navigator.platform || 'Phone').slice(0, 24);
    try {
      const r = await fetch('/api/pair', { method: 'POST', headers: {'Content-Type':'application/json'},
        body: JSON.stringify({ code: (code || '').trim().toUpperCase(), deviceName: name, deviceId }) });
      if (r.status === 403) return { ok: false, why: 'That code was rejected or expired. On the PC, reopen "Pair your phone…" and use the fresh code.' };
      if (!r.ok) return { ok: false, why: 'Pairing failed (' + r.status + ').' };
      saveToken((await r.json()).token);
      return { ok: true };
    } catch (e) {
      return { ok: false, why: "Couldn't reach Axon — make sure this phone is on the same Wi-Fi as the PC." };
    }
  }
  async function pairFromUrl() {
    const code = new URLSearchParams(location.search).get('code');
    if (!code) return false;
    const res = await tryPair(code);
    if (res.ok) { history.replaceState(null, '', location.pathname); sys('Paired ✓'); return true; }
    $('pairErr').textContent = res.why; $('pair').classList.add('show'); return false;
  }
  $('codeBtn').onclick = async () => {
    $('codeBtn').textContent = '…';
    const res = await tryPair($('codeInput').value);
    $('codeBtn').textContent = 'Pair';
    if (res.ok) { $('pairErr').textContent = ''; $('pair').classList.remove('show'); sys('Paired ✓'); connect(); }
    else $('pairErr').textContent = res.why;
  };

  // ── feed helpers ──
  function add(cls, text) {
    const d = document.createElement('div');
    d.className = 'msg ' + cls; d.textContent = text;
    feed.appendChild(d); feed.scrollTop = feed.scrollHeight;
    return d;
  }
  const sys = t => add('sys', t);
  let interimEl = null;
  function setInterim(t) {
    if (!interimEl) interimEl = add('me interim', t); else interimEl.textContent = t;
    feed.scrollTop = feed.scrollHeight;
  }
  function settleInterim(t) { if (interimEl) { interimEl.textContent = t; interimEl.classList.remove('interim'); interimEl = null; } else add('me', t); }

  function setState(s) {
    $('stateText').textContent = s;
    $('dot').className = s === 'idle' ? 'ok' : (s === 'listening' ? 'listen' : (s === 'connecting' || s === 'offline' || s === 'reconnecting' ? '' : 'busy'));
  }

  // Tap the status when NOT connected. If we have a saved pairing, RETRY first (most failures are a
  // transient relay/PC hiccup or a network that needed TURN). Re-pairing from scratch is the fallback
  // (Cancel) — rarely needed now that the pairing persists across launches.
  $('state').style.cursor = 'pointer';
  $('state').onclick = () => {
    if (transport.isOpen()) return;
    if (rtcCode && rtcRelayUrl) {
      if (!confirm('Retry connecting to your PC?\n\n(Cancel to re-pair from scratch.)')) { doRepair(); return; }
      rtcRetryScheduled = false; sys('Retrying…'); setState('connecting'); rtcConnect(rtcCode, rtcRelayUrl); return;
    }
    if (confirm('Re-pair this phone with Axon?')) doRepair();
  };
  function doRepair() {
    localStorage.removeItem('axonToken'); token = null; wantConnect = false;
    try { localStorage.removeItem('axonRtcCode'); localStorage.removeItem('axonRtcRelay'); } catch (e) {}
    idbSet('axonRtcCode', null); idbSet('axonRtcRelay', null);
    rtcCode = null; rtcRelayUrl = null;
    try { ws && ws.close(); } catch {}
    try { rtcDc && rtcDc.close(); } catch {}
    try { rtcPc && rtcPc.close(); } catch {}
    try { rtcWs && rtcWs.close(); } catch {}
    rtcReady = false; transport.mode = 'lan';
    $('pairErr').textContent = ''; $('pair').classList.add('show');
  }

  // ── websocket ──
  // Once paired, we KEEP the token and just reconnect — closing/reopening the app or locking the screen must
  // never force a re-pair. The token is only forgotten by an explicit "Re-pair" tap. (A bad-token handshake
  // fails as 1006, indistinguishable from a server restart, so we simply keep retrying rather than guess.)

  // ── audio_chunk reassembler (RTC chunked audio reply) ───────────────────────
  // The PC splits WAV/MP3 replies into ≤12 KB base64 chunks: {t:'audio_chunk',seq,last,b,fmt}.
  // We collect them in order (sorted by seq) and play on last===true.
  // A 10-second stale-chunk timeout prevents a half-received reply from blocking future audio.
  let acChunks = [];          // {seq, b} entries collected so far
  let acFmt = 'audio/wav';   // fmt from the first chunk received
  let acTimer = null;        // stale-chunk timeout handle

  function acReset() {
    acChunks = []; acFmt = 'audio/wav';
    if (acTimer) { clearTimeout(acTimer); acTimer = null; }
  }
  function acHandleChunk(m) {
    try {
      // Ignore if we don't have seq; tolerate out-of-order (sort on last).
      if (typeof m.seq !== 'number') return;
      if (!acChunks.find(c => c.seq === m.seq)) {
        acChunks.push({ seq: m.seq, b: m.b || '' });
        if (m.fmt) acFmt = m.fmt;
      }
      // Arm / refresh a stale-chunk timeout so a missing chunk doesn't block forever.
      if (acTimer) clearTimeout(acTimer);
      acTimer = setTimeout(() => {
        sys('Audio reply timed out — partial chunk discarded.');
        acReset();
      }, 10000);
      if (m.last) {
        clearTimeout(acTimer); acTimer = null;
        // Sort and concatenate slices, then play.
        acChunks.sort((a, b) => a.seq - b.seq);
        const full = acChunks.map(c => c.b).join('');
        acReset();
        if (full) playAudio(full, acFmt);
      }
    } catch (e) { acReset(); }
  }

  // Shared message handler — called by BOTH the LAN WebSocket and the RTC DataChannel.
  function handleServerMessage(m) {
    if (m.t === 'state') { setState(m.s); if (m.s === 'idle') clearActivity(); }
    else if (m.t === 'interim') setInterim(m.text);
    else if (m.t === 'activity') setActivity(m.text);
    else if (m.t === 'reply') { settleInterimIfAny(); clearActivity(); add('ax', m.text); }
    else if (m.t === 'board') showBoard(m.html);
    else if (m.t === 'board_data') handleBoardData(m.json || '');
    else if (m.t === 'audio') playAudio(m.b64, m.mime);
    else if (m.t === 'audio_chunk') acHandleChunk(m);
    else if (m.t === 'board_chunk') bcHandleChunk(m);
    else if (m.t === 'boards') renderBoardsList(m.json);
    else if (m.t === 'busy') sys('PC is busy right now — try again in a moment');
    else if (m.t === 'error') sys(m.msgText || 'error');
    else if (m.t === 'push_ok') { sys('Notifications connected — Axon can reach this phone now.'); updateNotifChip(); }
    else if (m.t === 'confirm_req') showConfirm(m);
    else if (m.t === 'phone_item') handlePhoneItem(m);
  }

  function connect() {
    if (!token) { wantConnect = false; $('pair').classList.add('show'); return; }
    wantConnect = true;
    if (ws && (ws.readyState === 0 || ws.readyState === 1)) return; // already connecting/open

    // AUTO-SELECT: if we have RTC params (#c/#s from the hosted shell URL), try LAN first with a
    // short timeout, then fall back to WebRTC.  If no RTC params, LAN only (existing behaviour).
    if (rtcCode && rtcRelayUrl && !rtcReady) {
      // Try LAN with a 3-second timeout; on timeout/fail, engage WebRTC.
      let rtcFallbackTimer = null;
      const proto = location.protocol === 'https:' ? 'wss' : 'ws';
      // Only try LAN if we're on the same origin as the PC (not the hosted shell origin).
      const onHostedShell = !location.host.includes('192.') && !location.host.includes('10.')
                            && !location.host.includes('localhost') && !location.host.includes('127.');
      if (!onHostedShell) {
        // We might be on the LAN — try it first.
        const lanWs = new WebSocket(`${proto}://${location.host}/api/session?token=${encodeURIComponent(token)}`);
        lanWs.binaryType = 'arraybuffer';
        rtcFallbackTimer = setTimeout(() => {
          try { lanWs.close(); } catch {}
          rtcConnect(rtcCode, rtcRelayUrl);
        }, 3000);
        lanWs.onopen = () => {
          clearTimeout(rtcFallbackTimer);
          ws = lanWs;
          transport.mode = 'lan';
          reconnectMs = 1000; setState('idle'); $('pair').classList.remove('show');
          if (everDropped) { sys('Back online ✓'); everDropped = false; }
          idbSet('axonToken', token);
          subscribePush(false);
        };
        lanWs.onclose = () => {
          clearTimeout(rtcFallbackTimer);
          if (ws === lanWs) {
            ws = null;
            setState('reconnecting');
            if (wantConnect) everDropped = true;
            clearActivity(); stopReplyAudio();
            // If RTC is already up, stay on it; otherwise fall back
            if (!rtcReady) rtcConnect(rtcCode, rtcRelayUrl);
          }
        };
        lanWs.onmessage = ev => {
          if (typeof ev.data !== 'string') return;
          handleServerMessage(JSON.parse(ev.data));
        };
        return;
      }
      dbg('hosted-shell RTC c='+(rtcCode?rtcCode.slice(0,4):'NULL')+' relay='+(rtcRelayUrl||'NULL'));
      rtcConnect(rtcCode, rtcRelayUrl);
      return;
    }

    dbg('LAN path (no #c/#s) host='+location.host);
    const proto = location.protocol === 'https:' ? 'wss' : 'ws';
    ws = new WebSocket(`${proto}://${location.host}/api/session?token=${encodeURIComponent(token)}`);
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => {
      transport.mode = 'lan';
      reconnectMs = 1000; setState('idle'); $('pair').classList.remove('show');
      if (everDropped) { sys('Back online ✓'); everDropped = false; } // banner only after a real drop, not first connect
      idbSet('axonToken', token);     // the SW reads this to re-subscribe on pushsubscriptionchange
      subscribePush(false);           // self-heal: re-assert the push subscription every time we connect (quiet)
    };
    ws.onclose = () => {
      setState('reconnecting');
      if (wantConnect) everDropped = true; // remember so the next open shows "Back online"
      clearActivity();                      // a dropped turn isn't "doing" anything anymore
      stopReplyAudio();
      ws = null;
      if (wantConnect) setTimeout(connect, reconnectMs = Math.min(reconnectMs * 1.5, 12000));
    };
    ws.onmessage = ev => {
      if (typeof ev.data !== 'string') return;
      handleServerMessage(JSON.parse(ev.data));
    };
  }
  function settleInterimIfAny(){ if (interimEl) { interimEl.classList.remove('interim'); interimEl = null; } }
  setInterval(() => {
    if (ws?.readyState === 1) ws.send(JSON.stringify({t:'ping'}));
    else if (rtcDc?.readyState === 'open') rtcDc.send(JSON.stringify({t:'ping'}));
  }, 25000);

  // Reconnect promptly when the app returns to the foreground or the network comes back (mobile drops the
  // socket on background/lock — this makes "reopen the app" instantly live again instead of dead).
  function kick() {
    if (!token) return;
    const lanDead = !ws || ws.readyState > 1;
    const rtcDead = !rtcReady;
    if (lanDead && rtcDead) { reconnectMs = 1000; connect(); }
  }
  document.addEventListener('visibilitychange', () => { if (!document.hidden) kick(); });
  window.addEventListener('online', kick);
  window.addEventListener('focus', kick);

  // ── text turns ──
  function sendText() {
    const text = input.value.trim();
    if (!text || !transport.isOpen()) return;
    unlockAudio();
    add('me', text);
    transport.send(JSON.stringify({ t: 'text', text }));
    input.value = ''; input.style.height = 'auto';
  }
  $('send').onclick = sendText;
  input.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); sendText(); } });
  input.addEventListener('input', () => { input.style.height = 'auto'; input.style.height = Math.min(input.scrollHeight, 110) + 'px'; });

  // ── audio out (unlock on first gesture; replies then autoplay; tap the reply to stop) ──
  function unlockAudio() {
    if (unlocked) return;
    try { audioCtx = audioCtx || new (window.AudioContext || window.webkitAudioContext)(); audioCtx.resume(); unlocked = true; } catch {}
  }
  let replyAudio = null;
  function stopReplyAudio() {
    if (replyAudio) { try { replyAudio.pause(); replyAudio.currentTime = 0; } catch {} replyAudio = null; }
    document.querySelectorAll('.ax.playing').forEach(e => e.classList.remove('playing'));
  }
  function playAudio(b64, mime) {
    stopReplyAudio();
    try {
      replyAudio = new Audio('data:' + (mime || 'audio/mpeg') + ';base64,' + b64);
      // Mark the most recent Axon bubble as playing so a tap can stop it (tap-to-stop the spoken reply).
      const last = feed.querySelector('.ax:last-of-type');
      if (last) {
        last.classList.add('playing');
        last.onclick = stopReplyAudio;
      }
      replyAudio.onended = () => { if (last) last.classList.remove('playing'); replyAudio = null; };
      replyAudio.play().catch(()=>{});
    } catch {}
  }

  // ── activity line (glass box: "what Axon is doing now" between send and reply) ──
  let activityEl = null;
  function setActivity(text) {
    if (!text) { clearActivity(); return; }
    if (!activityEl) { activityEl = add('sys activity', ''); }
    activityEl.textContent = '• ' + text;
    feed.scrollTop = feed.scrollHeight;
  }
  function clearActivity() { if (activityEl) { activityEl.remove(); activityEl = null; } }

  // ── board ──
  function showBoard(html) {
    $('board').srcdoc = html;
    $('boardwrap').classList.add('show');
  }
  $('boardx').onclick = () => $('boardwrap').classList.remove('show');

  // ── boards drawer: browse the PC's saved boards from the phone ──
  // {t:'boards_list'} → PC replies {t:'boards', json:'[{name,title,updated},...]'};
  // tap → {t:'board_get', id:name} → PC streams the rebuilt board as the normal {t:'board'} frame
  // (board_chunk-framed over RTC when large; reassembled below, then rendered by showBoard).
  const bcAsm = createBoardChunkAssembler();
  let bcTimer = null;
  function bcHandleChunk(m) {
    if (bcTimer) { clearTimeout(bcTimer); bcTimer = null; }
    const inner = bcAsm.push(m);
    if (inner === null) {
      // Group incomplete — arm a staleness reset so a dropped chunk can't wedge the next board.
      if (bcAsm.pending()) bcTimer = setTimeout(() => bcAsm.reset(), 15000);
      return;
    }
    let f = null;
    try { f = JSON.parse(inner); } catch (e) { return; }
    if (f && f.t && f.t !== 'board_chunk') handleServerMessage(f);
  }
  function openDrawer() {
    if (!transport.isOpen()) { sys('Not connected to the PC yet.'); return; }
    const list = $('dList');
    list.textContent = '';
    const ld = document.createElement('div'); ld.className = 'dEmpty'; ld.textContent = 'Loading…';
    list.appendChild(ld);
    $('drawer').classList.add('show');
    transport.send(JSON.stringify({ t: 'boards_list' }));
  }
  $('boardsBtn').onclick = openDrawer;
  $('dClose').onclick = () => $('drawer').classList.remove('show');
  function renderBoardsList(json) {
    let items = [];
    try { items = JSON.parse(json || '[]'); } catch (e) {}
    const list = $('dList');
    list.textContent = '';
    if (!Array.isArray(items) || items.length === 0) {
      const d = document.createElement('div'); d.className = 'dEmpty';
      d.textContent = 'No saved boards yet — ask Axon to pin one on the PC first.';
      list.appendChild(d);
      return;
    }
    for (const it of items) {
      if (!it || typeof it.name !== 'string') continue;
      const row = document.createElement('div'); row.className = 'dItem';
      const t = document.createElement('div'); t.className = 'dTitle';
      t.textContent = it.title || it.name;                      // textContent — never innerHTML
      const meta = document.createElement('div'); meta.className = 'dMeta';
      meta.textContent = it.name + (it.updated ? ' · ' + agoLabel(it.updated) : '');
      row.appendChild(t); row.appendChild(meta);
      row.onclick = () => {
        $('drawer').classList.remove('show');
        transport.send(JSON.stringify({ t: 'board_get', id: it.name }));
      };
      list.appendChild(row);
    }
  }

  // ── board interactivity: action relay (board iframe → PC) and data relay (PC → board iframe) ──
  // The board iframe (sandbox="allow-scripts allow-popups") posts actions via postMessage to this window.
  // We validate the shape and forward over the transport as {t:'board_action', json:...}.
  // Incoming {t:'board_data', json:...} from the PC gets forwarded into the iframe.
  const ALLOWED_ROUTES = new Set(['tool', 'message', 'context', 'open']);
  window.addEventListener('message', function(ev) {
    // Only accept messages from the board iframe (same window for srcdoc).
    const boardIframe = $('board');
    if (!boardIframe) return;
    // Validate shape: must be a JSON string with {type:'action', route:string} in allowed set.
    let data = ev.data;
    if (typeof data !== 'string') {
      try { data = JSON.stringify(data); } catch { return; }
    }
    if (data.length > 4096) return; // 4 KB cap
    let parsed;
    try { parsed = JSON.parse(data); } catch { return; }
    if (!parsed || parsed.type !== 'action') return;
    if (!parsed.route || !ALLOWED_ROUTES.has(parsed.route)) return;
    // Forward to PC.
    if (transport.isOpen()) {
      transport.send(JSON.stringify({ t: 'board_action', json: data }));
    }
  });

  // Handle incoming board_data: forward into the board iframe.
  function handleBoardData(frameJson) {
    const boardIframe = $('board');
    if (!boardIframe || !$('boardwrap').classList.contains('show')) return;
    try {
      // The frameJson is the inner payload (the {type:"data",...} string).
      boardIframe.contentWindow && boardIframe.contentWindow.postMessage(frameJson, '*');
    } catch {}
  }

  // ── confirmations ──
  let confirmId = null;
  function showConfirm(m) {
    confirmId = m.id;
    $('cTitle').textContent = m.title || 'Axon wants to act';
    $('cDetail').textContent = m.detail || '';
    $('cMeta').textContent = (m.tool || '') + '  ' + (m.args || '');
    $('confirm').classList.add('show');
    if (navigator.vibrate) navigator.vibrate(80);
  }
  function answerConfirm(approved) {
    if (confirmId && transport.isOpen())
      transport.send(JSON.stringify({ t: 'confirm', id: confirmId, approved }));
    confirmId = null; $('confirm').classList.remove('show');
  }
  $('cYes').onclick = () => answerConfirm(true);
  $('cNo').onclick = () => answerConfirm(false);

  // ── F4: send-to-phone (receive tray) / send-to-PC (share box) ──────────────
  // Inbound {t:'phone_item',kind,text} (send_to_phone on the PC) lands in a local, session-only tray —
  // newest first, capped — with tap-to-open (url) / tap-to-copy (text). Outbound {t:'phone_share',kind,
  // text} is this phone's own share box; the PC re-validates everything (SanitizeOpenUrl / size caps /
  // rate limit) before acting on it, so this side only needs to be a reasonable, honest UI.
  let shareTray = [];
  function renderShareTray() {
    const list = $('shareList');
    list.textContent = '';
    if (!shareTray.length) {
      const d = document.createElement('div'); d.className = 'dEmpty';
      d.textContent = 'Nothing sent to this phone yet.';
      list.appendChild(d);
      return;
    }
    for (const it of shareTray) {
      const row = document.createElement('div'); row.className = 'dItem';
      const t = document.createElement('div'); t.className = 'dTitle';
      t.textContent = (it.kind === 'url' ? '🔗 ' : '') + it.text; // textContent — never innerHTML
      row.appendChild(t);
      row.onclick = () => {
        if (it.kind === 'url') window.open(it.text, '_blank', 'noopener');
        else copyTextToClipboard(it.text);
      };
      list.appendChild(row);
    }
  }
  function copyTextToClipboard(text) {
    try {
      navigator.clipboard.writeText(text).then(() => sys('Copied.'), () => sys('Could not copy.'));
    } catch (e) { sys('Could not copy.'); }
  }
  function handlePhoneItem(m) {
    shareTray = addTrayItem(shareTray, { kind: m.kind === 'url' ? 'url' : 'text', text: m.text || '' });
    if ($('shareDrawer').classList.contains('show')) renderShareTray();
    sys(m.kind === 'url' ? 'Your PC sent you a link — tap ⇄ to view it.' : 'Your PC sent you a note — tap ⇄ to view it.');
  }
  $('shareBtn').onclick = () => { renderShareTray(); $('shareDrawer').classList.add('show'); };
  $('sdClose').onclick = () => $('shareDrawer').classList.remove('show');
  function sendShare() {
    const v = $('shareInput').value.trim();
    if (!v) return;
    if (!transport.isOpen()) { sys('Not connected to the PC yet.'); return; }
    transport.send(JSON.stringify({ t: 'phone_share', kind: detectShareKind(v), text: v }));
    $('shareInput').value = '';
    sys('Sent to your PC.');
  }
  $('shareSendBtn').onclick = sendShare;
  $('shareInput').addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); sendShare(); } });

  // ── voice-in: hold-to-talk (secure contexts only — http://LAN hides the mic, by browser design) ──
  const voiceCapable = window.isSecureContext && !!navigator.mediaDevices?.getUserMedia;
  if (voiceCapable) micBtn.style.display = 'grid';
  let stream = null, workletNode = null, srcNode = null, holding = false;
  let voiceSeq = 0; // monotonic sequence number for voice_chunk frames (RTC path)

  // 1:1 JS port of the desktop ConvertFloat32ToPcm16 (lerp resample → Int16LE).
  function toPcm16k(f32, srcRate) {
    const ratio = 16000 / srcRate, n = Math.floor(f32.length * ratio), out = new Int16Array(n);
    for (let i = 0; i < n; i++) {
      const s = i / ratio, lo = Math.floor(s), hi = Math.min(lo + 1, f32.length - 1), f = s - lo;
      let v = f32[lo] * (1 - f) + f32[hi] * f;
      v = Math.max(-1, Math.min(1, v));
      out[i] = (v * 32767) | 0;
    }
    return out;
  }

  // bufToBase64 lives in the [AXON-PURE] block above (shared with the Node protocol tests).

  const workletSrc = `class P extends AudioWorkletProcessor{process(i){const c=i[0];if(c&&c[0])this.port.postMessage(c[0]);return true}}registerProcessor('axon-cap',P);`;

  async function startHold(e) {
    e.preventDefault();
    if (holding || !transport.isOpen()) return;
    // Barge-in: if audio is playing, cancel it and tell the PC to stop sending.
    if (replyAudio) {
      stopReplyAudio();
      acReset();
      if (transport.mode === 'rtc') {
        // voice_cancel stops any in-progress PC synth send gracefully.
        try { if (rtcDc?.readyState === 'open') rtcDc.send(JSON.stringify({t:'voice_cancel'})); } catch {}
      }
    }
    holding = true;
    voiceSeq = 0;
    unlockAudio();
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
      audioCtx = audioCtx || new (window.AudioContext || window.webkitAudioContext)();
      await audioCtx.resume();
      if (!audioCtx._axonWorklet) {
        await audioCtx.audioWorklet.addModule(URL.createObjectURL(new Blob([workletSrc], { type: 'text/javascript' })));
        audioCtx._axonWorklet = true;
      }
      srcNode = audioCtx.createMediaStreamSource(stream);
      workletNode = new AudioWorkletNode(audioCtx, 'axon-cap');
      let pend = [];
      let pendLen = 0;
      workletNode.port.onmessage = ev => {
        pend.push(new Float32Array(ev.data)); pendLen += ev.data.length;
        if (pendLen >= 2048) { // ~128ms at 16k after resample; the PC coalescer reframes anyway
          const all = new Float32Array(pendLen); let o = 0;
          for (const c of pend) { all.set(c, o); o += c.length; }
          pend = []; pendLen = 0;
          if (holding && transport.isOpen()) {
            // LAN WebSocket accepts raw binary frames; RTC DataChannel uses text (base64-encoded PCM)
            if (transport.mode === 'lan' && ws?.readyState === 1) {
              ws.send(toPcm16k(all, audioCtx.sampleRate).buffer);
            } else if (transport.mode === 'rtc' && rtcDc?.readyState === 'open') {
              // Encode as base64 for the DataChannel text transport; include seq for in-order
              // reassembly. A jank backlog can flush a big buffer at once — split it so every
              // frame stays under the DataChannel-safe size (9216 B PCM -> 12288 b64 chars).
              // Under hard backpressure (a board streaming at full tilt) skip this 128 ms frame
              // rather than queueing behind a megabyte — the ASR rides through small gaps.
              if (!underBackpressure(rtcDc.bufferedAmount || 0)) {
                const pcm = new Uint8Array(toPcm16k(all, audioCtx.sampleRate).buffer);
                for (const slice of pcmSlices(pcm, 9216))
                  rtcDc.send(JSON.stringify({t:'voice_chunk', seq: voiceSeq++, b: bufToBase64(slice)}));
              }
            }
          }
        }
      };
      srcNode.connect(workletNode);
      transport.send(JSON.stringify({ t: 'voice_start' }));
      micBtn.classList.add('held');
      try { navigator.wakeLock?.request('screen'); } catch {}
    } catch (err) {
      holding = false;
      sys('Mic unavailable: ' + err.message);
    }
  }
  function endHold(e) {
    e.preventDefault();
    if (!holding) return;
    holding = false;
    micBtn.classList.remove('held');
    try { srcNode?.disconnect(); workletNode?.disconnect(); } catch {}
    stream?.getTracks().forEach(t => t.stop()); stream = null;
    transport.send(JSON.stringify({ t: 'voice_end' }));
  }
  micBtn.addEventListener('pointerdown', startHold, { passive: false });
  micBtn.addEventListener('pointerup', endHold, { passive: false });
  micBtn.addEventListener('pointercancel', endHold, { passive: false });
  micBtn.addEventListener('pointerleave', e => { if (holding) endHold(e); }, { passive: false });

  // ── notifications (Web Push) ──
  function idbSet(k, v) {
    try {
      const o = indexedDB.open('axon', 1);
      o.onupgradeneeded = () => o.result.createObjectStore('kv');
      o.onsuccess = () => { try { o.result.transaction('kv', 'readwrite').objectStore('kv').put(v, k); } catch (e) {} };
    } catch (e) {}
  }
  function idbGet(k) {
    return new Promise(res => {
      try {
        const o = indexedDB.open('axon', 1);
        o.onupgradeneeded = () => o.result.createObjectStore('kv');
        o.onsuccess = () => { try { const r = o.result.transaction('kv').objectStore('kv').get(k); r.onsuccess = () => res(r.result || null); r.onerror = () => res(null); } catch (e) { res(null); } };
        o.onerror = () => res(null);
      } catch (e) { res(null); }
    });
  }
  function saveToken(t) { token = t; try { localStorage.setItem('axonToken', t); } catch (e) {} idbSet('axonToken', t); }
  // Durable pairing record: the RTC code + relay let the phone reconnect on EVERY launch — reload,
  // app re-open, and crucially the home-screen/standalone launch, which opens the HASH-LESS URL that
  // Add-to-Home-Screen captured (the boot strips the hash). Without this the home-screen launch has
  // no code, can't derive the key, and falls back to the manual 6-char pair screen. Persist to BOTH
  // localStorage (fast, sync) and IndexedDB (survives iOS PWA storage partitioning / eviction).
  function saveRtcPairing(code, relay) {
    rtcCode = code; rtcRelayUrl = relay;
    try { localStorage.setItem('axonRtcCode', code); localStorage.setItem('axonRtcRelay', relay); } catch (e) {}
    idbSet('axonRtcCode', code); idbSet('axonRtcRelay', relay);
  }
  function b64ToU8(s) {
    const pad = '='.repeat((4 - s.length % 4) % 4);
    const b = atob((s + pad).replace(/-/g, '+').replace(/_/g, '/'));
    return Uint8Array.from(b, c => c.charCodeAt(0));
  }
  // Push needs a service worker, which browsers only allow on a SECURE origin (https / localhost) — gate the
  // bell on it so it never silently fails over plain http (the non-secure banner explains the fix).
  const pushable = window.isSecureContext && ('serviceWorker' in navigator) && ('PushManager' in window) && ('Notification' in window);
  function updateNotifChip() {
    const n = $('notif');
    n.style.display = '';  // ALWAYS visible — tapping it explains what's needed rather than hiding silently
    const granted = ('Notification' in window) && Notification.permission === 'granted';
    n.classList.toggle('on', granted);
    n.title = granted ? 'Notifications on' : 'Turn on notifications';
  }
  async function subscribePush(verbose) {
    if (!pushable) { if (verbose) sys('This screen can’t do notifications — open Axon from the Home Screen over the https address.'); return; }
    if (Notification.permission !== 'granted') return;
    try {
      const reg = await navigator.serviceWorker.register('/sw.js');
      await navigator.serviceWorker.ready;
      const vapid = await (await fetch('/api/vapid')).json();
      if (!vapid.publicKey) { if (verbose) sys('Axon hasn’t generated a notification key yet — open the Pair window on the PC once.'); return; }
      let sub = await reg.pushManager.getSubscription();
      if (!sub) sub = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: b64ToU8(vapid.publicKey) });
      const j = sub.toJSON();
      if (transport.isOpen()) transport.send(JSON.stringify({ t: 'push_sub', endpoint: j.endpoint, p256dh: j.keys.p256dh, auth: j.keys.auth }));
      else if (verbose) sys('Reconnecting first — try the bell again in a second.');
    } catch (e) {
      sys('Couldn’t turn on notifications: ' + (e && e.message ? e.message : e));
    }
    updateNotifChip();
  }
  const isiOS = /iphone|ipad|ipod/i.test(navigator.userAgent);
  const isStandalone = () => window.matchMedia('(display-mode: standalone)').matches || window.navigator.standalone === true;
  $('notif').onclick = async () => {
    // Diagnose out loud, step by step — never fail silently.
    if (!window.isSecureContext) { sys('Open Axon over the secure https:// address first (the "② pair" QR uses it).'); return; }
    if (!('serviceWorker' in navigator) || !('Notification' in window) || !('PushManager' in window)) {
      sys(isiOS
        ? 'On iPhone, notifications only work in the installed app. Tap Share → "Add to Home Screen" (from THIS https page), then open Axon from that icon and tap the bell again.'
        : 'This browser doesn’t support web notifications.');
      return;
    }
    if (isiOS && !isStandalone()) {
      sys('You’re in a Safari tab. Open Axon from its Home Screen icon (added from this https page) to enable notifications.');
      return;
    }
    if (Notification.permission === 'denied') { sys('Notifications are blocked — turn them on in iPhone Settings ▸ Axon ▸ Notifications.'); return; }
    sys('Setting up notifications…');
    const perm = await Notification.requestPermission();
    if (perm === 'granted') await subscribePush(true);          // confirmation arrives as 'push_ok' from the PC
    else sys('You didn’t allow it — tap the bell again to retry.');
    updateNotifChip();
  };
  updateNotifChip();

  // ── boot ──
  setState('connecting');
  (async () => {
    // Read WebRTC params from the URL hash (#c=<code>&s=<wss-relay>).
    // These are set by the PC's QR when RemoteHostedShellUrl + RemoteSignalingUrl are configured.
    // Hash params never reach the server (browser strips them), so the raw code is not logged.
    const hashParams = new URLSearchParams(location.hash.replace(/^#/, ''));
    const hashCode = hashParams.get('c');
    const hashRelay = hashParams.get('s');
    if (hashCode && hashRelay) {
      // First pair from the QR. We DELIBERATELY DO NOT strip the #c/#s fragment from the URL: on iOS,
      // "Add to Home Screen" has NO access to Safari's localStorage/IndexedDB (the installed app gets a
      // SEPARATE storage jar), and the hosted shell has no valid manifest, so iOS uses the current
      // address-bar URL as the launch URL. Keeping the fragment is the ONLY way the installed icon can
      // carry the pairing code into the standalone launch and reconnect. The fragment is never sent to
      // any server (browsers don't transmit #...), so the code stays private. We ALSO persist to storage
      // for platforms that DO share it (Android/desktop) and for plain in-tab reloads.
      saveRtcPairing(hashCode, hashRelay);
    } else {
      // No hash (reload / home-screen / app re-open): restore the durable pairing record.
      // localStorage first (sync), then IndexedDB (survives iOS PWA localStorage eviction).
      let c = null, r = null;
      try { c = localStorage.getItem('axonRtcCode'); r = localStorage.getItem('axonRtcRelay'); } catch (e) {}
      if (!c || !r) {
        try {
          c = await Promise.race([idbGet('axonRtcCode'), new Promise(function(res){setTimeout(function(){res(null);},1500);})]);
          r = await Promise.race([idbGet('axonRtcRelay'), new Promise(function(res){setTimeout(function(){res(null);},1500);})]);
        } catch (e) {}
      }
      if (c && r) { rtcCode = c; rtcRelayUrl = r; dbg('restored rtc pairing'); }
    }

    // iOS over plain HTTP can evict localStorage between PWA launches — fall back to IndexedDB (more durable)
    // before concluding we need to re-pair. ALWAYS strip ?code up front so a stale home-screen code can't
    // force re-pairing, and PREFER an existing token over pairing.
    const hadCode = new URLSearchParams(location.search).has('code');
    dbg('pre-idb'); if (!token) { try { token = await Promise.race([idbGet('axonToken'), new Promise(function(r){setTimeout(function(){r(null);},1500);})]); } catch (e) {} } dbg('post-idb t='+(token?'y':'n'));

    // A lone synthetic RTC token with no restored code is useless (stale pre-persistence install) —
    // drop it so we show the pair screen instead of silently failing on the LAN path.
    if (token === '__rtc__' && !(rtcCode && rtcRelayUrl)) { token = null; try { localStorage.removeItem('axonToken'); } catch (e) {} }

    // WebRTC path: if we have relay params (from hash OR restored), token is derived from the code — no /api/pair needed.
    if (rtcCode && rtcRelayUrl && !token) {
      // The auth token is derived from the pairing code; we don't need a stored LAN token.
      // We'll send it inside the DataChannel after it opens (rtcDc.onopen).
      // Set a synthetic token so connect() doesn't show the pair screen.
      token = '__rtc__';
      try { localStorage.setItem('axonToken', token); } catch {}
    }

    dbg('pre-connect rtc='+(rtcCode?'y':'n')+' tok='+(token?'y':'n'));
    if (token) {
      if (hadCode) history.replaceState(null, '', location.pathname);
      connect();
    } else {
      await pairFromUrl();
      connect();
    }
    // Explain (don't silently hide) why voice + notifications might be unavailable.
    if (!window.isSecureContext) {
      sys('Text chat works here. For hold-to-talk voice and notifications, open Axon over the secure https:// address.');
    } else if (isiOS && !isStandalone()) {
      sys('Tip: for notifications, add Axon to your Home Screen (Share → Add to Home Screen) and open it from that icon — then tap the bell.');
    }
  })();
})();
</script>
</body>
</html>
""";
}
