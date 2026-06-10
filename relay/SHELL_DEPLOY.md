# Hosting the Phone PWA Shell (Cloudflare Pages / GitHub Pages — $0)

The phone PWA is a **single self-contained HTML file** served by the PC's local HTTP server today.
To make scanning the QR open a real-HTTPS app (no cert workaround, works anywhere), you host
that same file on a public HTTPS domain.  The page reads `#c=` and `#s=` from the URL hash at
runtime — it never bakes in a PC address.

## Step 1 — Extract the HTML

The HTML is the verbatim string `PhonePage.Html` in `src/Axon.App/PhonePage.cs`.
You need a static file called `index.html` containing exactly that string.

**Option A — manual copy (simplest):**
Open `src/Axon.App/PhonePage.cs`, copy everything between the opening `"""` and the closing `"""`
of the `Html` const, paste it into a new file called `index.html`.

**Option B — tiny build step (add to your CI):**
```powershell
# Run from repo root after dotnet build
$cs = Get-Content src\Axon.App\PhonePage.cs -Raw
$m  = [regex]::Match($cs, '(?s)public const string Html = """(.+?)""";')
if ($m.Success) { $m.Groups[1].Value | Set-Content -Encoding utf8 shell\index.html }
```
This writes `shell/index.html` (create the `shell/` directory first).

## Step 2 — Deploy to Cloudflare Pages ($0 free tier)

```bash
# One-time: create the Pages project
npx wrangler pages project create axon-shell

# Deploy (run from the directory containing index.html)
npx wrangler pages deploy shell/ --project-name axon-shell
```

Cloudflare assigns: `https://axon-shell.<your-subdomain>.pages.dev`

Subsequent deploys (after updating PhonePage.cs):
```bash
# Re-extract index.html, then:
npx wrangler pages deploy shell/ --project-name axon-shell
```

## Step 3 — Deploy to GitHub Pages (alternative)

1. Put `index.html` in a `gh-pages` branch (or a `docs/` folder on `main`).
2. In repo Settings → Pages, set source to that branch/folder.
3. GitHub assigns: `https://<owner>.github.io/<repo>/`

## Step 4 — Wire up Axon Settings

In Axon Settings, set:
```
Remote Signaling URL:      wss://axon-relay.<subdomain>.workers.dev
Remote Hosted Shell URL:   https://axon-shell.<subdomain>.pages.dev
```
Leave Remote Pairing Code empty (Axon generates it).

When both fields are set, the QR in "Pair your phone…" encodes:
```
https://axon-shell.<subdomain>.pages.dev/#c=<rtcCode>&s=wss://axon-relay.<subdomain>.workers.dev
```

Scanning that URL opens the real-HTTPS app on the phone, which reads `#c` and `#s` from the
hash, derives the signaling key from the code, connects to the relay, and negotiates WebRTC —
all without needing to trust a self-signed cert.

## How the page reads the params

The JS in `PhonePage.Html` already reads `#c` and `#s` from `location.hash` at boot:
```js
const hash = new URLSearchParams(location.hash.slice(1));
const rtcCode = hash.get('c');   // raw pairing code (not the hash)
const relayUrl = hash.get('s'); // wss:// signaling relay URL
```
If both are present the page skips the LAN WebSocket path and goes straight to WebRTC.
If either is absent it falls back to the existing LAN `ws://` path unchanged.

## LAN fallback

If you do NOT set `RemoteHostedShellUrl`, the QR stays the existing LAN flow
(`http://lan-ip/?code=...`) and nothing changes.  The WebRTC path is purely additive.

## Security note

The pairing code in the URL hash is NOT sent to the server (hash fragments stay in the browser).
It is displayed only on the PC's pairing window and is used solely to derive the AES key.
The relay sees only the SHA-256 of the code, not the code itself.
