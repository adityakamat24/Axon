# Axon - how to use it

Axon is a local-first assistant that lives in your Windows tray. You talk to it with a hotkey, it answers out loud, and when something is better *shown* than said it draws a live board on screen. Your API keys and data stay on your PC.

---

## The three hotkeys (this is the whole interface)

| Hotkey | What it does |
|---|---|
| **Ctrl + Shift + Space** | **Talk.** Hold it, speak, release. This is the main one. |
| **Ctrl + Alt + Space** | **Dictate Anywhere.** Hold it and speak to type clean text into whatever app your cursor is in. |
| **Ctrl + Alt + Esc** | **Stop.** Kill-switch - instantly halts anything Axon is doing on screen (only relevant if you turn on computer-use). |

All three are changeable in **Settings**. Axon also has a tray icon (bottom-right): right-click it for Settings, the capabilities board, the audit log, "Restart Axon", and Quit.

Not sure where to start? Press the talk hotkey and say **"what can you do?"** - it puts a board on screen you can tap through.

---

## The things you'll actually use every day

**Ask anything, hands-free**
> "What's the weather?" · "How do you spell restaurant?" · "Summarize what's on my screen."

**Instant math, units, timezones** (no internet, sub-second)
> "What's 15% of 240?" · "Convert 5 km to miles." · "What time is it in Tokyo?"

**Your morning briefing** - one board with weather, calendar, tasks, and headlines
> "Give me my daily briefing." · Turn on the automatic 8 AM version in Settings.

**Tasks & lists** - kept locally, add by voice, tick off by tapping the board
> "Add milk to my grocery list." · "Check off buy stamps." · "Show my tasks."

**Clipboard history** - never lose something you copied
> "What did I copy earlier?" · "Show my clipboard." Then tap an item to copy it back.

**Remember things for me**
> "Remember I parked on level 3." · "What did I ask you to remember?"

**Reminders & timers**
> "Remind me to call the dentist at 4." · "Set a timer for 10 minutes."

**Window management, by voice**
> "Snap this left." · "Maximize this window."

**Snippets** - expand saved text into any app
> "Save a snippet called sig…" · "Insert my signature."

**Dictation** (the sleeper hit) - hold **Ctrl+Alt+Space** and talk to write email, notes, messages, anywhere. Say "period", "new line", "scratch that" as you go.

**Send to your phone** (after pairing once)
> "Send this to my phone." - pushes the link/text you're looking at to the paired phone.

---

## The viewer (boards)

When Axon shows something, it's a live board - it keeps refreshing on its own, and where you see a checkbox, a list row, or a chip, **you can tap it**. Boards fail *loud* now: if a piece of data can't load, you get a small error chip instead of an endless spinner.

- **Two looks:** the default **"ops"** theme is a clean slate mission-control style. Prefer the old glowing sci-fi look? **Settings → Viewer → Cinematic HUD theme.**
- Boards also mirror to your phone when it's connected.

---

## Phone companion

Pair once (tray → Pair phone → scan the QR), then your phone can see your boards and talk to Axon from anywhere. On the same Wi-Fi it just works; for cellular it needs a relay server (a one-time setup documented in `relay/README.md`). Nothing about your data passes through the relay in readable form - it's an encrypted mailbox.

---

## Settings tour

Open from the tray icon. Grouped top to bottom:

- **API keys** - your Anthropic key (required - this is the brain). Optional keys for ElevenLabs (nicer voice) and AssemblyAI (cloud speech). Keys are encrypted on this PC and never leave it.
- **Speech / Voice** - on-device (free) or cloud speech; local voices (Kokoro/Piper) or ElevenLabs; wake word.
- **You & assistant** - your name and city, the automatic daily briefing + time, quiet hours, screen awareness, clipboard history, and Recall.
- **Viewer** - the ops/HUD theme toggle.
- **Startup** - start Axon when you sign in to Windows.
- **Advanced** - model choice, and switches for the power features below.
- **MCP servers** - connect Google Calendar/Gmail/Drive, Notion, and more (this is how "do I have new email?" works).
- **Remote access (phone)** - the relay URLs for cellular phone use.

---

## Power features (real, but you'll reach for them less often)

These are **off by default** - turn them on in Settings when you want them:

- **Recall** - a private, on-device, text-only history of what you had on screen, so you can ask *"what was that article I read yesterday?"* No screenshots; excludes password managers and any app you list; purgeable anytime.
- **Meeting notes** - "Take meeting notes" captures your mic + the call audio, transcribes locally, and gives you a recap. Fully on-device.
- **Computer-use** - Axon can click and type in apps for you (each action asks first; **Ctrl+Alt+Esc** stops it). You can also grant "trust this app for this session" to skip repeat prompts.
- **Watchers** - "Tell me when BTC drops below 60k" / "when a file lands in Downloads." Standing alerts that can re-arm.
- **Skills** - teach Axon a repeatable routine once, trigger it by name forever.
- **Build software** - hand it a small coding task to run in the background.

---

## Privacy & safety (how it's built)

- **Local-first:** speech, boards, memory, tasks, clipboard, and recall all run and store **on your PC**. Your keys never leave the machine.
- **Nothing costs money silently:** there's a spend cap, and the free/on-device paths are the default.
- **You're in control of actions:** anything that deletes, sends, or acts on your behalf asks first, and every action is written to a local, tamper-evident audit log you can read (tray → Audit).
- **Honest failure:** if the mic drops, the network dies, or a key is wrong, Axon tells you plainly instead of pretending it worked.

---

## Running it

Double-click **`Run-Axon.cmd`** in the project folder. It quits any running copy, builds a fresh Release, and launches it - no commands to type. Give it ~20 seconds, then press **Ctrl+Shift+Space** and start talking.
