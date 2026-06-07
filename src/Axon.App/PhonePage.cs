namespace Axon;

/// <summary>
/// The phone companion PWA — ONE self-contained HTML file in the Axon design language. Served by
/// <see cref="RemoteServer"/> at "/". Text turns work over plain LAN HTTP; the hold-to-talk button appears
/// automatically when the page is served from a SECURE context (https — e.g. Tailscale Serve — or localhost),
/// because phone browsers gate getUserMedia on it. Voice-in: AudioWorklet → lerp-resample to 16 kHz Int16
/// (the same algorithm the desktop capture uses) → binary WebSocket frames. Replies: text + MP3 (autoplay
/// unlocked by the first user gesture) + the turn's canvas board rendered in an iframe.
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

  /* pairing screen */
  #pair{position:fixed;inset:0;background:var(--bg);display:none;place-items:center;z-index:10;text-align:center;padding:30px}
  #pair.show{display:grid}
  #pair h2{font-size:20px;margin:14px 0 8px} #pair p{color:var(--muted);font-size:14px;max-width:300px}
</style>
</head>
<body>
<div id="app">
  <div id="hdr">
    <div id="mark"></div><div id="title">Axon</div>
    <button id="notif" title="Notifications">🔔</button>
    <div id="state"><span id="stateText">connecting</span><span id="dot"></span></div>
  </div>
  <div id="feed"></div>
  <div id="boardwrap"><iframe id="board" sandbox="allow-scripts allow-popups"></iframe><button id="boardx">✕</button></div>
  <div id="confirm">
    <div id="cTitle"></div><div id="cDetail"></div><div id="cMeta"></div>
    <div id="cBtns"><button id="cNo">Deny</button><button id="cYes">Approve</button></div>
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
  <p id="pairMsg">On your PC, open Axon's tray menu → “Pair your phone…”. Scan the QR, or type the 6-character code below.</p>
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
  let audioCtx = null, unlocked = false;

  // A STABLE per-phone id so re-pairing replaces this phone's entry instead of making a duplicate on the PC.
  let deviceId = localStorage.getItem('axonDeviceId');
  if (!deviceId) { deviceId = (crypto.randomUUID ? crypto.randomUUID() : String(Date.now()) + Math.random()); localStorage.setItem('axonDeviceId', deviceId); }

  // ── pairing: scan the QR (?code=XXXXXX) OR type the code on the pairing screen ──
  async function tryPair(code) {
    const name = (navigator.userAgentData?.platform || navigator.platform || 'Phone').slice(0, 24);
    try {
      const r = await fetch('/api/pair', { method: 'POST', headers: {'Content-Type':'application/json'},
        body: JSON.stringify({ code: (code || '').trim().toUpperCase(), deviceName: name, deviceId }) });
      if (r.status === 403) return { ok: false, why: 'That code was rejected or expired. On the PC, reopen “Pair your phone…” and use the fresh code.' };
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

  // Manual escape hatch: tap the status when NOT connected to re-pair (e.g. if the PC revoked this device).
  $('state').style.cursor = 'pointer';
  $('state').onclick = () => {
    if (ws && ws.readyState === 1) return;
    if (confirm('Re-pair this phone with Axon?')) {
      localStorage.removeItem('axonToken'); token = null; wantConnect = false;
      try { ws && ws.close(); } catch {}
      $('pairErr').textContent = ''; $('pair').classList.add('show');
    }
  };

  // ── websocket ──
  // Once paired, we KEEP the token and just reconnect — closing/reopening the app or locking the screen must
  // never force a re-pair. The token is only forgotten by an explicit "Re-pair" tap. (A bad-token handshake
  // fails as 1006, indistinguishable from a server restart, so we simply keep retrying rather than guess.)
  function connect() {
    if (!token) { wantConnect = false; $('pair').classList.add('show'); return; }
    wantConnect = true;
    if (ws && (ws.readyState === 0 || ws.readyState === 1)) return; // already connecting/open
    const proto = location.protocol === 'https:' ? 'wss' : 'ws';
    ws = new WebSocket(`${proto}://${location.host}/api/session?token=${encodeURIComponent(token)}`);
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => {
      reconnectMs = 1000; setState('idle'); $('pair').classList.remove('show');
      idbSet('axonToken', token);     // the SW reads this to re-subscribe on pushsubscriptionchange
      subscribePush(false);           // self-heal: re-assert the push subscription every time we connect (quiet)
    };
    ws.onclose = () => {
      setState('reconnecting');
      ws = null;
      if (wantConnect) setTimeout(connect, reconnectMs = Math.min(reconnectMs * 1.5, 12000));
    };
    ws.onmessage = ev => {
      if (typeof ev.data !== 'string') return;
      const m = JSON.parse(ev.data);
      if (m.t === 'state') setState(m.s);
      else if (m.t === 'interim') setInterim(m.text);
      else if (m.t === 'reply') { settleInterimIfAny(); add('ax', m.text); }
      else if (m.t === 'board') showBoard(m.html);
      else if (m.t === 'audio') playMp3(m.b64);
      else if (m.t === 'busy') sys('PC is busy right now — try again in a moment');
      else if (m.t === 'error') sys(m.msgText || 'error');
      else if (m.t === 'push_ok') { sys('🔔 Notifications connected — Axon can reach this phone now.'); updateNotifChip(); }
      else if (m.t === 'confirm_req') showConfirm(m);
    };
  }
  function settleInterimIfAny(){ if (interimEl) { interimEl.classList.remove('interim'); interimEl = null; } }
  setInterval(() => { if (ws?.readyState === 1) ws.send(JSON.stringify({t:'ping'})); }, 25000);

  // Reconnect promptly when the app returns to the foreground or the network comes back (mobile drops the
  // socket on background/lock — this makes "reopen the app" instantly live again instead of dead).
  function kick() { if (token && (!ws || ws.readyState > 1)) { reconnectMs = 1000; connect(); } }
  document.addEventListener('visibilitychange', () => { if (!document.hidden) kick(); });
  window.addEventListener('online', kick);
  window.addEventListener('focus', kick);

  // ── text turns ──
  function sendText() {
    const text = input.value.trim();
    if (!text || ws?.readyState !== 1) return;
    unlockAudio();
    add('me', text);
    ws.send(JSON.stringify({ t: 'text', text }));
    input.value = ''; input.style.height = 'auto';
  }
  $('send').onclick = sendText;
  input.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); sendText(); } });
  input.addEventListener('input', () => { input.style.height = 'auto'; input.style.height = Math.min(input.scrollHeight, 110) + 'px'; });

  // ── audio out (unlock on first gesture; replies then autoplay) ──
  function unlockAudio() {
    if (unlocked) return;
    try { audioCtx = audioCtx || new (window.AudioContext || window.webkitAudioContext)(); audioCtx.resume(); unlocked = true; } catch {}
  }
  function playMp3(b64) {
    try { new Audio('data:audio/mpeg;base64,' + b64).play().catch(()=>{}); } catch {}
  }

  // ── board ──
  function showBoard(html) {
    $('board').srcdoc = html;
    $('boardwrap').classList.add('show');
  }
  $('boardx').onclick = () => $('boardwrap').classList.remove('show');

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
    if (confirmId && ws?.readyState === 1)
      ws.send(JSON.stringify({ t: 'confirm', id: confirmId, approved }));
    confirmId = null; $('confirm').classList.remove('show');
  }
  $('cYes').onclick = () => answerConfirm(true);
  $('cNo').onclick = () => answerConfirm(false);

  // ── voice-in: hold-to-talk (secure contexts only — http://LAN hides the mic, by browser design) ──
  const voiceCapable = window.isSecureContext && !!navigator.mediaDevices?.getUserMedia;
  if (voiceCapable) micBtn.style.display = 'grid';
  let stream = null, workletNode = null, srcNode = null, holding = false;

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

  const workletSrc = `class P extends AudioWorkletProcessor{process(i){const c=i[0];if(c&&c[0])this.port.postMessage(c[0]);return true}}registerProcessor('axon-cap',P);`;

  async function startHold(e) {
    e.preventDefault();
    if (holding || ws?.readyState !== 1) return;
    holding = true;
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
          if (holding && ws?.readyState === 1) ws.send(toPcm16k(all, audioCtx.sampleRate).buffer);
        }
      };
      srcNode.connect(workletNode);
      ws.send(JSON.stringify({ t: 'voice_start' }));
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
    if (ws?.readyState === 1) ws.send(JSON.stringify({ t: 'voice_end' }));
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
      if (ws?.readyState === 1) ws.send(JSON.stringify({ t: 'push_sub', endpoint: j.endpoint, p256dh: j.keys.p256dh, auth: j.keys.auth }));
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
    if (!window.isSecureContext) { sys('Open Axon over the secure https:// address first (the “② pair” QR uses it).'); return; }
    if (!('serviceWorker' in navigator) || !('Notification' in window) || !('PushManager' in window)) {
      sys(isiOS
        ? 'On iPhone, notifications only work in the installed app. Tap Share → “Add to Home Screen” (from THIS https page), then open Axon from that icon and tap the bell again.'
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
    // iOS over plain HTTP can evict localStorage between PWA launches — fall back to IndexedDB (more durable)
    // before concluding we need to re-pair. ALWAYS strip ?code up front so a stale home-screen code can't
    // force re-pairing, and PREFER an existing token over pairing.
    const hadCode = new URLSearchParams(location.search).has('code');
    if (!token) { try { token = await idbGet('axonToken'); } catch (e) {} }
    if (token) {
      if (hadCode) history.replaceState(null, '', location.pathname);
      connect();
    } else {
      await pairFromUrl();
      connect();
    }
    // Explain (don't silently hide) why voice + notifications might be unavailable.
    if (!window.isSecureContext) {
      sys('Text chat works here. For hold-to-talk voice and notifications, open Axon over the secure https:// address (the “② pair” QR).');
    } else if (isiOS && !isStandalone()) {
      sys('Tip: for notifications, add Axon to your Home Screen (Share → Add to Home Screen) and open it from that icon — then tap the 🔔.');
    }
  })();
})();
</script>
</body>
</html>
""";
}
