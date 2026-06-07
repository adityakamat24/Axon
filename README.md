<div align="center">

<img src="src/Axon.App/Assets/icon-192.png" width="96" alt="Axon logo"/>

# Axon

### Siri, but it lives on your PC — and it actually *does* things.

**A voice-first AI assistant for Windows that works your machine for you:**
hold a key, talk, and watch it answer in under a second, search the web, read your screen,
manage files and apps, build software in the background, and remember everything you did together —
all behind a cryptographically verifiable action log.

[![Platform](https://img.shields.io/badge/platform-Windows%2011-0078D4?logo=windows&logoColor=white)](#-getting-started)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white)](#%EF%B8%8F-build-from-source)
[![UI](https://img.shields.io/badge/UI-WPF%20%2B%20WebView2-68217A)](#%EF%B8%8F-architecture)
[![Brain](https://img.shields.io/badge/brain-Claude-D97757?logo=anthropic&logoColor=white)](#-bring-your-own-keys-byok)
[![Tests](https://img.shields.io/badge/tests-900%2B%20offline-2EA44F)](#%EF%B8%8F-build-from-source)
[![License](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

[Getting started](#-getting-started) · [Features](#-what-it-does) · [Architecture](#%EF%B8%8F-architecture) · [Security model](#-the-glass-box-security-model) · [Phone companion](#-phone-companion) · [Roadmap](#%EF%B8%8F-roadmap)

</div>

---

## 🤔 What is this?

Phones got Siri. Your PC — where you actually work — got nothing that can *act*.

Axon lives in a **Dynamic Island** at the top of your screen. Hold **`Ctrl+Shift+Space`** (or say
*"Hey Axon"* — wake-word detection is 100% on-device) and just talk:

> *"What can you do?"* · *"Pull up today's AI news"* · *"Make me a tip calculator"* ·
> *"Play my focus playlist"* · *"What did we do on Tuesday?"* · *"Build me a pomodoro app"* ·
> *"What have you done today — and what are you costing me?"*

|  | A phone assistant | **Axon** |
|---|---|---|
| Lives | on your phone | **on your PC, where your real work is** |
| Can touch your files, apps, windows | ❌ | ✅ five-tier action system, least-privilege |
| Shows rich visuals | cards | ✅ **live boards & working mini-apps** on a canvas |
| Remembers across sessions | barely | ✅ episodic + long-term memory |
| Learns new tricks | fixed | ✅ **synthesizes its own skills**, sandboxed & approved by you |
| Builds software for you | ❌ | ✅ delegates briefs to Claude Code in the background |
| Shows you what it did | trust us™ | ✅ **tamper-evident, hash-chained audit log** |
| Your data | their cloud | **your machine, your keys — no account, no backend** |

---

## ✨ What it does

- 🎙️ **Voice-first, fast** — push-to-talk, hands-free follow-ups, barge-in, and a separate dictation
  hotkey (`Ctrl+Alt+Space`). ~0.7s from release-to-reply. An on-device prosody read adapts the tone:
  sound rushed and it gets terse; sound flat and it warms up. No audio leaves your machine while idle.
- 🖥️ **It actually operates the PC** — files, folders, apps (including Store/UWP), windows, clipboard,
  Spotify, reminders & watchers, PowerShell (every script shown for approval first), and screen vision:
  *"what's on my screen?"* captures the active monitor and reads it, PDFs included (on-device OCR).
- 🎨 **The canvas** — ask for news and get boards with real article photos; ask for *"a tip calculator"*
  and get a **working interactive app** rendered live. Charts, tables, galleries, timelines. *"Pin it"*
  keeps it forever.
- 🧠 **Memory that behaves like memory** — long-term facts (*"remember I'm allergic to peanuts"*) plus
  episodic recall (*"that site you showed me yesterday"*). Stored locally in SQLite, deletable on demand.
- 🛠️ **Self-extending skills** — when it lacks a tool, it writes one, tests it in a locked-down sandbox,
  and shows you the code and permissions for approval. Approved skills are trust-pinned (keyed HMAC) and
  reused instantly.
- 🤖 **A background builder** — hand it a brief (*"build me a pomodoro app"*) and it delegates to
  Claude Code, works autonomously, and pings you when it's done.
- 🟣 **Mote** — a tiny animated creature lives in the island and reacts to everything: it perks up when
  listening, squints when thinking, grooves when music plays, and looks appropriately sheepish on errors.
- 📱 **Phone companion** — pair your phone in 30 seconds with a QR code and talk to your PC from the
  couch. A PWA over your LAN — no app store, no cloud relay. ([details](#-phone-companion))
- 🪟 **The glass box** — every action lands in an append-only, hash-chained, HMAC'd audit log. Ask
  *"what have you done today?"* and get a verified board straight from it. There is no cloud backend.
  There is no "us".

---

## 🏗️ Architecture

Axon is organized into three planes with a **tiered action ladder** — it always uses the safest,
most reliable tier that can do the job, and vision-clicking is a last resort (off by default).

```mermaid
flowchart LR
    subgraph P["👁️ Perception"]
        mic["Mic · WASAPI<br/>streaming STT"]
        wake["Wake word<br/>(on-device ONNX)"]
        screen["Screen · WGC<br/>+ OCR + PDF"]
        sys["System · files,<br/>apps, windows"]
    end
    subgraph R["🧠 Reasoning"]
        router["Fast router<br/>(Haiku)"]
        deep["Deep reasoning<br/>(Opus)"]
        skills["Skill synthesis"]
        untrusted["Untrusted-content<br/>isolation channel"]
    end
    subgraph A["⚡ Action — tiered"]
        t1["1 · Approved skill"]
        t2["2 · App / service API"]
        t3["3 · OS system call"]
        t4["4 · UI Automation"]
        t5["5 · Vision-grounded<br/>(last resort, off by default)"]
    end
    P --> R --> A
    A --> audit["🔒 Hash-chained audit log<br/>+ spend cap + confirmation gates"]
```

**The reasoning plane routes by difficulty:** simple requests (*"play X"*, *"open Y"*) take the cheap,
fast router model (`claude-haiku-4-5` by default); multi-step or novel work escalates to the reasoning
model (`claude-opus-4-8` by default). Both are configurable in Settings.

**The voice stack degrades gracefully:** ElevenLabs for the primary voice; if you run out of credits or
go offline, a free on-device Piper voice (~64 MB, downloaded once) takes over automatically.

### Project map

| Project | What it owns |
|---|---|
| `Axon.App` | WPF shell — Dynamic Island, tray, hotkeys, canvas, settings, wizard, phone server |
| `Axon.Core` | Contracts — settings (DPAPI-encrypted secrets), state machine, Win32, protocols |
| `Axon.Perception` | Mic capture, streaming STT, TTS (+ local fallback), wake word, screen/PDF/web reading |
| `Axon.Reasoning` | Claude client, router↔reasoner orchestration, tool loop, untrusted-content reader |
| `Axon.Actions` | The tools — file/app/window/clipboard ops, Spotify, UI Automation, web |
| `Axon.Safety` | Audit log, confirmation gates, spend limiter, capability scopes, sandbox, trust pins |
| `Axon.Skills` | Skill synthesis → sandbox test → approval → registry |
| `Axon.Memory` | Episodic + long-term memory store and tools |
| `Axon.Execution` | Gated PowerShell execution, risk analysis, Claude Code delegation |
| `Axon.Reminders` | Reminders, timers, background watchers |
| `Axon.Storage` | Shared SQLite foundation (WAL, append-only safety tables) |
| `Axon.Tests` | 900+ offline xUnit tests (no API keys needed) |

---

## 🔒 The glass-box security model

Axon assumes an AI that can act on your PC must be **contained by architecture, not promises**:

- **Append-only audit chain** — every file write, app launch, script, and dollar spent is appended to a
  hash-chained, HMAC'd SQLite log that is re-verified on every startup. Tampering is detectable.
- **Confirmation gates** — destructive or irreversible actions show you exactly what will happen and
  wait for a yes. Generated PowerShell is always displayed before it runs.
- **Hard spend cap** — a daily USD ceiling (default $5) enforced *outside* the model's reach; the model
  cannot see or call the limiter.
- **Sandboxed skills** — self-written skills run under a write-restricted Windows token, on an isolated
  desktop, inside a job object, confined to a throwaway workspace. Real-file I/O goes through a trusted
  broker that stages inputs in and publishes outputs back — the untrusted code never sees your paths.
- **Untrusted-content firewall** — web pages, file bodies, and other outside content never enter the
  privileged conversation. A tool-less reader distills them into structured fields first
  (prompt-injection containment), and the web tools carry their own SSRF guard.
- **Least privilege everywhere** — every tool declares read/write/network scopes that are enforced at
  call time, not just documented.
- **No account, no backend, no telemetry.** Keys are DPAPI-encrypted on your machine and used directly
  from it. Everything Axon stores lives in `%APPDATA%\Axon` — yours to inspect or delete.

---

## 🚀 Getting started

### Install

1. Grab **`Axon-win-Setup.exe`** from the [latest release](https://github.com/adityakamat24/Axon/releases) and run it.
   - Windows may show a one-time **"Windows protected your PC"** prompt while the app builds publisher
     reputation — click **More info ▸ Run anyway**. (The download is exactly what's in this repo.)
   - If prompted, let Windows install the **.NET 8 Desktop Runtime** (one click).
   - Visual boards use the **WebView2 runtime** — preinstalled on Windows 11; on older machines grab it
     free from [Microsoft](https://developer.microsoft.com/microsoft-edge/webview2).
2. On first launch, a welcome wizard walks you through your keys and your first words.

### 🔑 Bring your own keys (BYOK)

Axon has no account and no server — you connect your own providers. Keys are stored **encrypted on your
PC** (Windows DPAPI) and never leave it.

| Provider | Powers | Get a key | Rough cost |
|---|---|---|---|
| [Anthropic](https://console.anthropic.com/settings/keys) | 🧠 the brain *(required)* | console.anthropic.com | ~a cent per voice exchange; hard daily cap built in |
| [ElevenLabs](https://elevenlabs.io/app/settings/api-keys) | 🗣️ the voice | elevenlabs.io | free tier ≈ 10 min speech/month, then free local fallback |
| [AssemblyAI](https://www.assemblyai.com/dashboard/signup) | 👂 the ears | assemblyai.com | free streaming credit to start |

Without the two voice keys Axon still runs — it just can't hear or speak until you add them.

### First words

Hold **`Ctrl+Shift+Space`** (changeable in Settings), speak, let go:

> *"What can you do?"* · *"Pull up today's AI news"* · *"Make me a tip calculator"* ·
> *"Remind me at 6 to stretch"* · *"What have you done today?"*

Flip on **"Hey Axon"** from the tray icon for hands-free — detection is fully local; mic audio never
leaves your machine while idle.

---

## 📱 Phone companion

Talk to your PC from anywhere on your Wi-Fi — no app install, no cloud relay:

1. Tray ▸ **Pair phone** — a QR code appears (the code expires in 30 seconds).
2. Scan it; your phone opens a PWA served by Axon itself over your LAN.
3. iOS gets a one-tap certificate profile; Android a one-tap download — then the connection is HTTPS.

From the phone you can chat by text, dictate, hold push-to-talk, and receive push notifications
(*"your build is done"*). Pairing uses bearer tokens (hashes DPAPI-encrypted, constant-time compared);
every pair and revoke is audited.

---

## 🛠️ Build from source

**Requirements:** Windows 11, .NET 8 SDK (or 9 — the repo pins via `global.json`), nothing else.

```powershell
git clone https://github.com/adityakamat24/Axon.git
cd Axon/src
dotnet build Axon.sln -c Release
# run it:
.\Axon.App\bin\Release\net8.0-windows10.0.22000.0\Axon.exe

# tests (fully offline — no API keys needed):
dotnet test Axon.sln -c Release

# package an installer (needs `dotnet tool install -g vpk`):
..\tasks\release.ps1 -Version 0.9.x
```

---

## 🩹 Troubleshooting

| Symptom | Fix |
|---|---|
| It can't hear me | Windows Settings ▸ Privacy & security ▸ Microphone ▸ allow desktop apps; check the default mic. Bluetooth headsets: Axon deliberately listens on the PC mic so your headphones keep hi-fi audio. |
| No visual boards | Install the [WebView2 runtime](https://developer.microsoft.com/microsoft-edge/webview2). |
| It can't speak / transcribe | Add the ElevenLabs / AssemblyAI keys (tray ▸ Settings). |
| "Hey Axon" does nothing | Toggle it in the tray flyout; the on-device model installs itself on first enable. |
| Voice sounds different suddenly | ElevenLabs quota likely ran out — Axon switched to the free local voice. It switches back when credits return. |

---

## 🗺️ Roadmap

- [ ] Code signing (Azure Trusted Signing) so the SmartScreen prompt disappears
- [ ] WinGet submission — `winget install axon`
- [ ] Streaming sentence-by-sentence TTS for even lower perceived latency
- [ ] Companion reach beyond the LAN
- [ ] Opt-in, PII-scrubbed crash reporting

---

## 🤝 Contributing

Issues and PRs are welcome. The ground rules mirror the architecture: keep changes minimal and scoped,
don't weaken the safety substrate (gates, audit, sandbox, scopes), and bring tests — the offline suite
must stay green with no API keys.

## 📄 License

[MIT](LICENSE) © 2026 Aditya Kamat

---

<div align="center">
<sub>Axon treats your machine as <b>yours</b>: least-privilege tools, confirmation gates,
a spend cap, and an audit chain — by architecture, not promises.</sub>
</div>
