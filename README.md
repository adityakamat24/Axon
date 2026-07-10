<div align="center">

<img src="docs/mote.png" width="140" alt="Mote, Axon's mascot"/>

# Axon

### The assistant your PC never had. One that actually *does* things.

**A voice-first AI assistant for Windows that works your machine for you:**
hold a key, talk, and watch it answer in under a second, search the web, read your screen,
manage files and apps, build software in the background, and remember everything you did together,
all behind a cryptographically verifiable action log.

[![Platform](https://img.shields.io/badge/platform-Windows%2011-0078D4?logo=windows&logoColor=white)](#getting-started)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white)](#build-from-source)
[![UI](https://img.shields.io/badge/UI-WPF%20%2B%20WebView2-68217A)](#architecture)
[![Brain](https://img.shields.io/badge/brain-Claude-D97757?logo=anthropic&logoColor=white)](#bring-your-own-keys-byok)
[![Tests](https://img.shields.io/badge/tests-900%2B%20offline-2EA44F)](#build-from-source)
[![License](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

[Getting started](#getting-started) · [Features](#what-it-does) · [Architecture](#architecture) · [Security model](#the-glass-box-security-model) · [Privacy & data](#privacy--data) · [Connecting apps](#connecting-apps-mcp) · [Phone companion](#phone-companion) · [Roadmap](#roadmap)

</div>

---

## What is this?

Phones got voice assistants. Your PC, where you actually work, got nothing that can *act*.

Axon lives in a **Dynamic Island** at the top of your screen. Hold **`Ctrl+Shift+Space`** (or say
*"Hey Axon"*; wake-word detection is 100% on-device) and just talk:

> *"What can you do?"* · *"Pull up today's AI news"* · *"Make me a tip calculator"* ·
> *"Play my focus playlist"* · *"What did we do on Tuesday?"* · *"Build me a pomodoro app"* ·
> *"What have you done today, and what are you costing me?"*

|  | A phone assistant | **Axon** |
|---|---|---|
| Lives | on your phone | **on your PC, where your real work is** |
| Can touch your files, apps, windows | no | yes: a five-tier action system, least privilege |
| Shows rich visuals | cards | yes: live boards and working mini-apps on a canvas |
| Remembers across sessions | barely | yes: episodic + long-term memory |
| Learns new tricks | fixed | yes: synthesizes its own skills, sandboxed and approved by you |
| Builds software for you | no | yes: delegates briefs to Claude Code in the background |
| Shows you what it did | trust us™ | yes: a tamper-evident, hash-chained audit log |
| Your data | their cloud | stored on your machine; what you ask it to reason about goes to your own AI provider, not Axon's (there is no Axon account or server) |

---

## What it does

- **Voice-first and fast.** Push-to-talk, hands-free follow-ups, barge-in, and a separate dictation
  hotkey (`Ctrl+Alt+Space`). About 0.7s from release to reply. An on-device prosody read adapts the
  tone: sound rushed and it gets terse; sound flat and it warms up. No audio leaves your machine
  while idle.
- **It actually operates the PC.** Files, folders, apps (including Store/UWP), windows, clipboard,
  Spotify, reminders and watchers, PowerShell (every script shown for approval first), and screen
  vision: *"what's on my screen?"* captures the active monitor and reads it, PDFs included
  (on-device OCR).
- **The canvas.** Ask for news and get boards with real article photos; ask for *"a tip calculator"*
  and get a **working interactive app** rendered live. Charts, tables, galleries, timelines.
  *"Pin it"* keeps it forever.
- **Memory that behaves like memory.** Long-term facts (*"remember I'm allergic to peanuts"*) plus
  episodic recall (*"that site you showed me yesterday"*). Stored locally in SQLite, deletable on
  demand.
- **Self-extending skills.** When it lacks a tool, it writes one, tests it in a locked-down sandbox,
  and shows you the code and permissions for approval. Approved skills are trust-pinned (keyed HMAC)
  and reused instantly.
- **A background builder.** Hand it a brief (*"build me a pomodoro app"*) and it delegates to
  Claude Code, works autonomously, and pings you when it's done.
- **Mote.** A tiny animated creature lives in the island and reacts to everything: it perks up when
  listening, squints when thinking, grooves when music plays, and looks appropriately sheepish on
  errors. That's Mote at the top of this page.
- **Phone companion.** Pair your phone in 30 seconds with a QR code and talk to your PC from the
  couch. A PWA over your LAN: no app store, no cloud relay. ([details](#phone-companion))
- **The glass box.** Every action lands in an append-only, hash-chained, HMAC'd audit log. Ask
  *"what have you done today?"* and get a verified board straight from it. There is no cloud
  backend. There is no "us".

---

## Architecture

Axon is organized into three planes with a **tiered action ladder**: it always uses the safest,
most reliable tier that can do the job, and vision-clicking is a last resort (off by default).

```mermaid
flowchart LR
    subgraph P["Perception"]
        mic["Mic · WASAPI<br/>streaming STT"]
        wake["Wake word<br/>(on-device ONNX)"]
        screen["Screen · WGC<br/>+ OCR + PDF"]
        sys["System · files,<br/>apps, windows"]
    end
    subgraph R["Reasoning"]
        router["Fast router<br/>(Haiku)"]
        deep["Deep reasoning<br/>(Opus)"]
        skills["Skill synthesis"]
        untrusted["Untrusted-content<br/>isolation channel"]
    end
    subgraph A["Action (tiered)"]
        t1["1 · Approved skill"]
        t2["2 · App / service API"]
        t3["3 · OS system call"]
        t4["4 · UI Automation"]
        t5["5 · Vision-grounded<br/>(last resort, off by default)"]
    end
    P --> R --> A
    A --> audit["Hash-chained audit log<br/>+ spend cap + confirmation gates"]
```

**The reasoning plane routes by difficulty:** simple requests (*"play X"*, *"open Y"*) take the
cheap, fast router model (`claude-haiku-4-5` by default); multi-step or novel work escalates to the
reasoning model (`claude-opus-4-8` by default). Both are configurable in Settings.

**The voice stack works free by default:** two small on-device models handle speech (Parakeet STT
~640 MB, Kokoro TTS ~99 MB). ElevenLabs and AssemblyAI are optional upgrades for higher quality;
if you add an ElevenLabs key it leads the TTS chain, with the free local voice as the fallback.

### Project map

| Project | What it owns |
|---|---|
| `Axon.App` | WPF shell: Dynamic Island, tray, hotkeys, canvas, settings, wizard, phone server |
| `Axon.Core` | Contracts: settings (DPAPI-encrypted secrets), state machine, Win32, protocols |
| `Axon.Perception` | Mic capture, streaming STT, TTS (+ local fallback), wake word, screen/PDF/web reading |
| `Axon.Reasoning` | Claude client, router/reasoner orchestration, tool loop, untrusted-content reader |
| `Axon.Actions` | The tools: file/app/window/clipboard ops, Spotify, UI Automation, web |
| `Axon.Safety` | Audit log, confirmation gates, spend limiter, capability scopes, sandbox, trust pins |
| `Axon.Skills` | Skill synthesis, sandbox test, approval, registry |
| `Axon.Memory` | Episodic + long-term memory store and tools |
| `Axon.Execution` | Gated PowerShell execution, risk analysis, Claude Code delegation |
| `Axon.Reminders` | Reminders, timers, background watchers |
| `Axon.Storage` | Shared SQLite foundation (WAL, append-only safety tables) |
| `Axon.Tests` | 900+ offline xUnit tests (no API keys needed) |

---

## The glass-box security model

Axon assumes an AI that can act on your PC must be **contained by architecture, not promises**:

- **Append-only audit chain.** Every file write, app launch, script, and dollar spent is appended to
  a hash-chained, HMAC'd SQLite log that is re-verified on every startup. Tampering is detectable.
- **Confirmation gates.** Destructive or irreversible actions show you exactly what will happen and
  wait for a yes. Generated PowerShell is always displayed before it runs.
- **Hard spend cap.** A daily USD ceiling (default $5) enforced *outside* the model's reach; the
  model cannot see or call the limiter.
- **Sandboxed skills.** Self-written skills run under a write-restricted Windows token, on an
  isolated desktop, inside a job object, confined to a throwaway workspace. Real-file I/O goes
  through a trusted broker that stages inputs in and publishes outputs back; the untrusted code
  never sees your paths.
- **Untrusted-content firewall.** Web pages, file bodies, and other outside content never enter the
  privileged conversation. A tool-less reader distills them into structured fields first
  (prompt-injection containment), and the web tools carry their own SSRF guard.
- **Least privilege everywhere.** Every tool declares read/write/network scopes that are enforced at
  call time, not just documented.
- **No account, no backend, no telemetry.** Keys are DPAPI-encrypted on your machine and used
  directly from it. Everything Axon stores lives in `%APPDATA%\Axon`, yours to inspect or delete.

---

## Privacy & data

**Data is stored locally. What you ask Axon to reason about is sent directly to the providers you
configure (Anthropic, plus any MCP servers you add) under your own keys. There is no Axon account or
server.** That is the honest version of "your machine, your keys" above: storage is local, but
reasoning is not free of egress. Concretely:

| What | Goes to | When |
|---|---|---|
| Your voice/text and Axon's replies | Anthropic | every turn |
| Long-term facts you've asked Axon to remember | Anthropic | any turn they're relevant |
| Screen text, screenshots, clipboard, selected text | Anthropic | only when you trigger the tool that reads them |
| Web pages, search results, news/file content | Anthropic | only when a web/file/news tool fires |
| Meeting audio (opt-in) | Anthropic | while a meeting is being captured, as a live transcript |
| MCP server tool calls and results | that server's operator, and Anthropic | only for servers you connect and use |

Axon's own Settings has a **Data & privacy** panel that lists this same breakdown live, generated from
the actual tool list rather than hand-typed, so it can't drift out of date. Meeting notes are
transcribed through the same untrusted-content pipeline as everything else above, not purely on-device
despite the mic/audio capture itself being local.

---

## Connecting apps (MCP)

Axon speaks the Model Context Protocol, so it can use tools from other services: GitHub, Notion,
Linear, Sentry, Stripe, Cloudflare, Asana, Atlassian, PayPal, Square, Gmail, Google Calendar, and
more. You do not have to hunt for any of these. The built-in catalog now covers over 25 verified
servers spanning web search, email, spreadsheets, browser automation, smart-home control, and image
generation.

Open **Settings ▸ Connect apps (MCP) ▸ Add from catalog**. Pick a service and Axon connects it:

- **No sign-in servers** (a demo server, sequential thinking, a local knowledge graph, Cloudflare
  docs search, browser automation, library docs) connect immediately, so you can try MCP in under a
  minute. These local ones need Node.js on your PATH; Axon tells you if it is missing.
- **Browser sign-in servers** (GitHub, Notion, Linear, Sentry, Neon Postgres, and friends) open your
  system browser. You sign in, a tab says you can close it, and Axon is connected. The tokens are
  encrypted per server on this PC; **Sign out** deletes them.
- **Bring-your-own-credentials servers** (Gmail, Google Calendar, Asana) need an OAuth client you
  create in the provider's console. Axon explains the step and asks for the client ID.
- **API-key servers** (Stripe, GitHub token, Brave Search, Exa, Resend email, and others) take a key
  you paste into a labelled field. Stdio servers receive the key as an environment variable; remote
  servers receive it as an Authorization header.
- **Self-hosted servers** (Home Assistant) ask for your server's address first, then the access token.

You can also search the public MCP registry from the same panel to add anything else. If the network
is down, the catalog still works offline.

### Consent

Before Axon can use a server's tools, it shows you exactly what will run (the launch command or the
URL) and the full tool list, and asks you to approve. Tool results are always treated as untrusted,
and tools that can change things ride the same confirmation gate as Axon's built-in actions. If a
tool's description changes after you approved it, Axon un-registers it and asks again.

### For power users

Servers live in `mcp.json` at `%APPDATA%\Axon\mcp.json`. The catalog writes this file for you, but
you can hand-edit it. The format is the de-facto one used across MCP hosts:

```json
{
  "mcpServers": {
    "everything": {
      "command": "npx",
      "args": ["-y", "@modelcontextprotocol/server-everything"]
    },
    "github": {
      "type": "http",
      "url": "https://api.githubcopilot.com/mcp/",
      "axonAuth": { "kind": "oauth" }
    }
  }
}
```

`axonAuth.kind` is `oauth` for browser sign-in, or `oauthClientId` with a `clientId` (and optional
`clientSecret`) when you bring your own OAuth client. The catalog screenshot lives in
`docs/mcp-catalog.png`.

---

## Getting started

### Install

1. Grab **`Axon-win-Setup.exe`** from the [latest release](https://github.com/adityakamat24/Axon/releases) and run it.
   - Windows may show a one-time **"Windows protected your PC"** prompt while the app builds
     publisher reputation; click **More info ▸ Run anyway**. (The download is exactly what's in
     this repo.)
   - If prompted, let Windows install the **.NET 8 Desktop Runtime** (one click).
   - Visual boards use the **WebView2 runtime**: preinstalled on Windows 11; on older machines grab
     it free from [Microsoft](https://developer.microsoft.com/microsoft-edge/webview2).
2. On first launch, a welcome wizard walks you through your keys and your first words.

### Bring your own keys (BYOK)

Axon has no account and no server; you connect your own providers. Keys are stored **encrypted on
your PC** (Windows DPAPI) and used directly from it: each request carries your key as an authorization
header straight to the provider you configured (Anthropic, plus ElevenLabs/AssemblyAI if you add them).
Nothing is ever sent to an Axon-operated server, because there is no such thing, but data does leave
your machine to the providers you choose. See [Privacy & data](#privacy--data) for exactly what.

| Provider | Powers | Required? | Get a key | Rough cost |
|---|---|---|---|---|
| [Anthropic](https://console.anthropic.com/settings/keys) | the brain | **yes** | console.anthropic.com | ~a cent per voice exchange; hard daily cap built in |
| [ElevenLabs](https://elevenlabs.io/app/settings/api-keys) | premium voice | optional | elevenlabs.io | free tier ~10 min speech/month; free on-device voice is the fallback |
| [AssemblyAI](https://www.assemblyai.com/dashboard/signup) | streaming STT | optional | assemblyai.com | free streaming credit to start; free on-device STT is the default |

**Voice is free by default.** Axon ships with on-device speech recognition (Parakeet, ~640 MB) and
speech synthesis (Kokoro, ~99 MB). The wizard offers to download them on first run; you can also
grab them later in Settings. No voice API keys needed to hear or speak.

### First words

Hold **`Ctrl+Shift+Space`** (changeable in Settings), speak, let go:

> *"What can you do?"* · *"Pull up today's AI news"* · *"Make me a tip calculator"* ·
> *"Remind me at 6 to stretch"* · *"What have you done today?"*

Flip on **"Hey Axon"** from the tray icon for hands-free use. Detection is fully local; mic audio
never leaves your machine while idle.

---

## Phone companion

Talk to your PC from anywhere on your Wi-Fi, with no app install and no cloud relay:

1. Tray ▸ **Pair phone**. A QR code appears (the code expires in 30 seconds).
2. Scan it; your phone opens a PWA served by Axon itself over your LAN.
3. iOS gets a one-tap certificate profile; Android a one-tap download. Then the connection is HTTPS.

From the phone you can chat by text, dictate, hold push-to-talk, and receive push notifications
(*"your build is done"*). Pairing uses bearer tokens (hashes DPAPI-encrypted, constant-time
compared); every pair and revoke is audited.

---

## Build from source

**Requirements:** Windows 11 and the .NET 9 SDK (pinned via `global.json`; the app itself targets
.NET 8). Nothing else.

```powershell
git clone https://github.com/adityakamat24/Axon.git
cd Axon/src
dotnet build Axon.sln -c Release
# run it:
.\Axon.App\bin\Release\net8.0-windows10.0.22000.0\Axon.exe

# tests (fully offline, no API keys needed):
dotnet test Axon.sln -c Release

# package an installer (needs `dotnet tool install -g vpk`):
..\tasks\release.ps1 -Version 0.9.x
```

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| It can't hear me | Windows Settings ▸ Privacy & security ▸ Microphone ▸ allow desktop apps; check the default mic. Bluetooth headsets: Axon deliberately listens on the PC mic so your headphones keep hi-fi audio. |
| No visual boards | Install the [WebView2 runtime](https://developer.microsoft.com/microsoft-edge/webview2). |
| No voice yet after first run | The local voice models have not been downloaded yet. Open Settings ▸ Voice and click "Download" next to each model, or re-run the wizard. ElevenLabs and AssemblyAI keys are optional. |
| "Hey Axon" does nothing | Toggle it in the tray flyout; the on-device wake-word model installs itself on first enable. |
| Voice sounds different suddenly | If you have an ElevenLabs key and quota ran out, Axon switched to the free local voice. It switches back when credits return. |

---

## Roadmap

- [ ] Code signing (Azure Trusted Signing) so the SmartScreen prompt disappears
- [ ] WinGet submission: `winget install axon`
- [ ] Streaming sentence-by-sentence TTS for even lower perceived latency
- [ ] Companion reach beyond the LAN
- [ ] Opt-in, PII-scrubbed crash reporting

---

## Contributing

Issues and PRs are welcome. The ground rules mirror the architecture: keep changes minimal and
scoped, don't weaken the safety substrate (gates, audit, sandbox, scopes), and bring tests; the
offline suite must stay green with no API keys.

## License

[MIT](LICENSE) © 2026 Aditya Kamat

Third-party components bundled with or used by Axon are listed with their licenses in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

---

<div align="center">
<sub>Axon treats your machine as <b>yours</b>, by architecture, not promises: least-privilege tools,
confirmation gates, a spend cap, and an audit chain.</sub>
</div>
