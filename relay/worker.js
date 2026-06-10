/**
 * Axon WebRTC Signaling Relay — Cloudflare Worker + Durable Object
 * =================================================================
 *
 * PROTOCOL  (axon-rtc-v1)
 * -----------------------
 * URL:  wss://<worker>/pair/<codeHash>
 *   codeHash = lowercase hex SHA-256(UTF-8(rawPairingCode))
 *   The relay NEVER sees the raw code and NEVER decrypts anything.
 *
 * Client → relay:
 *   { "t": "blob", "b": "<base64 AES-256-GCM sealed payload>" }
 *
 * Relay → client:
 *   { "t": "peer-joined" }   — the other peer connected
 *   { "t": "peer-left"   }   — the other peer disconnected
 *   { "t": "blob", "b": "..." } — forwarded from the other peer (BLIND forward, no decryption)
 *
 * RENDEZVOUS BY ROLE
 *   Each socket declares a role in the query string: /pair/<codeHash>?r=pc  (PC, the answerer)
 *   or  ?r=ph  (phone, the offerer; the default when absent). A channel holds at most ONE socket
 *   per role; a new socket of a role REPLACES the stale one of that role (same pairing code = same
 *   device reconnecting). This is reliable where a blunt "max 2, reject the 3rd" was not: it never
 *   drops the OTHER peer, and it self-heals a zombie socket (tab closed without a clean WS close)
 *   that would otherwise hold a slot forever and strand the real peer on "connecting".
 *
 * TURN  (NAT traversal for cellular / symmetric NAT)
 *   GET /turn?h=<codeHash>  →  { iceServers: { urls:[...], username, credential } }
 *   Short-lived Cloudflare TURN credentials, minted on demand. The long-lived TURN API token lives
 *   ONLY as a Worker secret (env.TURN_API_TOKEN); clients never see it. Returns { iceServers: [] }
 *   (not an error) when TURN is unconfigured or upstream fails, so clients fall back to STUN.
 *
 * Cost model: WebSocket Hibernation — idle pairings consume NO CPU, only one DO alarm
 * to expire stale channels after 30 min of complete silence.
 *
 * DEPLOY
 *   npm create cloudflare@latest relay -- --type=durable-object
 *   (replace worker.js + wrangler.toml), then: wrangler deploy
 */

// ── Worker entry ──────────────────────────────────────────────────────────────

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    // Health check
    if (url.pathname === '/health') {
      return new Response('ok', { status: 200 });
    }

    // TURN credential minting — clients GET /turn?h=<codeHash> for SHORT-LIVED ICE servers so WebRTC
    // can traverse symmetric NAT / CGNAT (cellular). The TURN API token is a Worker secret, never sent
    // to clients. Gated by a well-formed codeHash (256-bit-derived, unguessable) to deter quota abuse.
    if (url.pathname === '/turn') {
      const cors = {
        'Access-Control-Allow-Origin': '*',
        'Access-Control-Allow-Methods': 'GET, OPTIONS',
        'Access-Control-Allow-Headers': 'Content-Type',
      };
      const json = (obj, status = 200) =>
        new Response(JSON.stringify(obj), { status, headers: { ...cors, 'Content-Type': 'application/json' } });

      if (request.method === 'OPTIONS') return new Response(null, { status: 204, headers: cors });

      const h = url.searchParams.get('h') || '';
      if (!/^[0-9a-f]{64}$/i.test(h)) return json({ iceServers: [], error: 'bad codeHash' }, 400);

      // Not configured → empty list so clients gracefully fall back to STUN-only (no hard failure).
      if (!env.TURN_KEY_ID || !env.TURN_API_TOKEN) return json({ iceServers: [] });

      try {
        const r = await fetch(
          `https://rtc.live.cloudflare.com/v1/turn/keys/${env.TURN_KEY_ID}/credentials/generate-ice-servers`,
          {
            method: 'POST',
            headers: { Authorization: `Bearer ${env.TURN_API_TOKEN}`, 'Content-Type': 'application/json' },
            body: JSON.stringify({ ttl: 86400 }),
          },
        );
        if (!r.ok) return json({ iceServers: [], error: 'turn upstream ' + r.status });
        // Cloudflare returns { iceServers: { urls:[...], username, credential } } — pass through verbatim.
        return json(await r.json());
      } catch (e) {
        return json({ iceServers: [], error: String(e) });
      }
    }

    // WebSocket upgrade for /pair/<codeHash>
    const m = url.pathname.match(/^\/pair\/([0-9a-f]{64})$/i);
    if (!m) {
      return new Response('Not found. Connect to /pair/<codeHash>.', { status: 404 });
    }

    if (request.headers.get('Upgrade') !== 'websocket') {
      return new Response('Expected WebSocket upgrade.', { status: 426 });
    }

    // Route to the Durable Object keyed by codeHash (one DO per channel).
    const id = env.CHANNELS.idFromName(m[1].toLowerCase());
    const stub = env.CHANNELS.get(id);
    return stub.fetch(request);
  },
};

// ── Durable Object: PairingChannel ───────────────────────────────────────────

export class PairingChannel {
  constructor(state, env) {
    this.state = state;
    // Hibernation: sessions are restored automatically on message; we track them here only for
    // metadata (count, send to-peer). The storage is used only to persist the alarm.
    this.sessions = []; // live WebSocket handles (max 2)
  }

  // Called by the Worker when a WebSocket upgrade arrives for this channel.
  async fetch(request) {
    const role = new URL(request.url).searchParams.get('r') === 'pc' ? 'pc' : 'ph'; // default phone
    const { 0: clientWs, 1: serverWs } = new WebSocketPair();

    // RENDEZVOUS BY ROLE: a channel holds at most ONE socket per role. A new socket of a given role
    // REPLACES any stale socket of that role — it is the same device (same pairing code = same trust)
    // reconnecting. This never drops the OTHER peer (a PC reconnect evicts only the old PC socket,
    // never the phone, and vice-versa) and it self-heals a zombie socket that closed without a clean
    // WS close and would otherwise hold the slot forever, stranding the real peer on "connecting".
    for (const stale of this.state.getWebSockets(role)) {
      try { stale.close(4002, 'Replaced by a newer connection from the same device.'); } catch (_) {}
    }

    // Accept using the Hibernation API (DO evicted between messages), tagged with the role so a
    // future reconnect of the same role can find and replace this socket.
    this.state.acceptWebSocket(serverWs, [role]);

    // Notify the OTHER role's socket (if present) so it can (re)start the offer/answer exchange.
    // Crucially this also covers "offerer connected first": the phone's first offer had no peer to
    // reach, so when the PC joins we ping the phone and it re-offers.
    const otherRole = role === 'pc' ? 'ph' : 'pc';
    for (const peer of this.state.getWebSockets(otherRole)) {
      try { peer.send(JSON.stringify({ t: 'peer-joined' })); } catch (_) {}
    }

    // Schedule a cleanup alarm 30 min from now (reset on each message).
    await this.state.storage.put('lastActivity', Date.now());
    await this.state.storage.setAlarm(Date.now() + 30 * 60 * 1000);

    return new Response(null, { status: 101, webSocket: clientWs });
  }

  // ── Hibernation callbacks ─────────────────────────────────────────────────

  async webSocketMessage(ws, message) {
    // Reset the inactivity alarm.
    await this.state.storage.put('lastActivity', Date.now());
    await this.state.storage.setAlarm(Date.now() + 30 * 60 * 1000);

    let parsed;
    try {
      parsed = JSON.parse(typeof message === 'string' ? message : new TextDecoder().decode(message));
    } catch (_) {
      ws.send(JSON.stringify({ t: 'error', msg: 'Invalid JSON.' }));
      return;
    }

    // Only "blob" messages are forwarded; everything else is ignored (the relay is dumb).
    if (parsed.t !== 'blob' || typeof parsed.b !== 'string') return;

    // Forward to the OTHER peer.
    const all = this.state.getWebSockets();
    for (const peer of all) {
      if (peer !== ws) {
        try {
          peer.send(JSON.stringify({ t: 'blob', b: parsed.b }));
        } catch (_) {
          // Peer socket gone — will be cleaned up in webSocketClose.
        }
      }
    }
  }

  async webSocketClose(ws, code, reason) {
    // Notify the remaining peer.
    const remaining = this.state.getWebSockets().filter(s => s !== ws);
    for (const peer of remaining) {
      try { peer.send(JSON.stringify({ t: 'peer-left' })); } catch (_) {}
    }
  }

  async webSocketError(ws, error) {
    // Mirror close behavior on error.
    await this.webSocketClose(ws, 1011, String(error));
  }

  // ── Inactivity alarm ──────────────────────────────────────────────────────

  async alarm() {
    // Close any lingering sockets and let the DO be evicted.
    for (const ws of this.state.getWebSockets()) {
      try { ws.close(1000, 'Channel expired.'); } catch (_) {}
    }
    await this.state.storage.delete('lastActivity');
  }
}
