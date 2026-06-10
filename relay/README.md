# Axon Signaling Relay

A Cloudflare Worker + Durable Object that acts as a **blind WebSocket mailbox** for the
Axon WebRTC pairing handshake.  It routes sealed blobs between the PC and the phone; it
never sees the raw pairing code and never decrypts anything.

## What it does

- Each channel is identified by `codeHash = lowercase-hex(SHA-256(UTF-8(rawCode)))`.
- URL: `wss://<worker>/pair/<codeHash>`
- Accepts up to 2 WebSocket clients per channel; rejects a 3rd with HTTP 409.
- Blindly forwards `{"t":"blob","b":"<base64>"}` from one socket to the other.
- Emits `{"t":"peer-joined"}` / `{"t":"peer-left"}` control messages.
- Uses WebSocket Hibernation: idle channels cost ~$0 (no CPU, no DO RAM).
- Channels expire automatically 30 minutes after the last message.

## Deploy

### Prerequisites

```
npm install -g wrangler
wrangler login        # authenticate with your Cloudflare account
```

### One-time setup

```bash
cd relay
npm create cloudflare@latest .  -- --type=durable-object --no-deploy
# When prompted, choose "Use existing files" (keep worker.js + wrangler.toml).
```

### Deploy

```bash
wrangler deploy
```

Wrangler prints your worker URL, e.g.:
```
https://axon-relay.<your-subdomain>.workers.dev
```

Your signaling WSS URL is:
```
wss://axon-relay.<your-subdomain>.workers.dev
```

### Subsequent deploys

```bash
wrangler deploy
```

## Axon Settings

Once deployed, paste the two URLs into Axon Settings:

| Setting | Value |
|---|---|
| Remote Signaling URL | `wss://axon-relay.<subdomain>.workers.dev` |
| Remote Hosted Shell URL | your Cloudflare Pages URL (see `SHELL_DEPLOY.md`) |

Leave **Remote Pairing Code** empty — Axon generates one automatically.

## Cost

Cloudflare Workers free tier: 100,000 requests/day and 1 GB-s Durable Object compute/day.
Each pairing handshake is ~10–20 messages.  For personal use this is effectively free.

## Security

- The relay sees `codeHash` (SHA-256 of the code), opaque base64 blobs, and connection metadata only.
- SDP / ICE candidates are AES-256-GCM sealed under a key derived from the raw code (HKDF).
- A compromised relay cannot learn candidates, DTLS fingerprints, or the DataChannel content.
- See `INTEROP_CHECK.md` for the exact JS↔C# crypto mapping.
