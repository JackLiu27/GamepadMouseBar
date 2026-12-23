# GamepadMouseBar

### The missing couch-gaming mouse for macOS + Moonlight / Nightjar.

**Turn your DualSense, Xbox or Switch controller into a smooth 144 Hz mouse for the Mac desktop — and it automatically gets out of the way the moment you start streaming a game.**

[![macOS 13+](https://img.shields.io/badge/macOS-13%2B-black?logo=apple)](#requirements)
[![Apple Silicon](https://img.shields.io/badge/Apple%20Silicon-arm64-blue)](#requirements)
[![Swift](https://img.shields.io/badge/Swift-5-orange?logo=swift)](#build-from-source)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/JackLiu27/GamepadMouseBar)](https://github.com/JackLiu27/GamepadMouseBar/releases)

![GamepadMouseBar controls](docs/controls.png)

## The problem

You hooked your Mac mini up to the living-room TV and stream your gaming PC with **Moonlight** (or **Nightjar**, Sunshine, Vibepollo…). Then the small annoyances start:

1. **You keep getting up off the couch.** Click *Play*, close a launcher, switch apps, tweak a setting — every time, you reach for a mouse and keyboard across the room, or dig one out from under the sofa.
2. **The old tools weren't built for this.** [Enjoyable](https://yukkurigames.com/enjoyable/), the classic free Mac gamepad mapper, hasn't had a release since **2014**. General-purpose remappers and Steam Input *can* map a stick to the mouse, but they work by translating controller input into mouse/keyboard events — mappings you have to set up, toggle, and remember to turn off before the game (or the stream) sees the controller again.
3. **Janky cursor feel.** Tools built around fixed-rate polling, *square* dead zones (which snap diagonal movements toward the axes) or linear stick response make fine clicks on a big TV frustrating.

## The fix

GamepadMouseBar is a small, **native Swift** menu bar app built for exactly this setup:

- It **only reads** the controller through Apple's **GameController** framework (`GCController`) and never seizes or remaps the device — so games and streaming apps keep receiving normal controller input.
- It moves the cursor in a **144 Hz**, time-scaled loop with a **9% circular dead zone** and a smooth acceleration curve.
- It **auto-pauses** whenever Nightjar or Moonlight is the frontmost app, and resumes when you're back on the desktop.
- A **controller chord** (`L1 + R1 + L3 + R3` held for 0.8 s) hides Nightjar/Moonlight and takes you back to the desktop.

## Comparison

| | **GamepadMouseBar** | Enjoyable | Steam Input / generic remappers |
| --- | :---: | :---: | :---: |
| Apple Silicon native | ✅ Native Swift | ❌ Last release Oct 2014 (Intel era) | ⚠️ Depends on the app |
| 144 Hz, time-scaled (`dt`) cursor loop | ✅ | — | ⚠️ Varies |
| Circular dead zone + fine-control curve | ✅ 9% circular | — | ⚠️ Manual tuning |
| Read-only `GCController`, never seizes/remaps the controller | ✅ | ❌ Remaps input | ❌ Remaps input |
| Auto-pause while Moonlight / Nightjar is frontmost | ✅ | ❌ | ❌ |
| Return-to-desktop chord from inside the stream | ✅ | ❌ | ⚠️ Only if you map it |
| Zero setup, menu bar status | ✅ | ❌ Mapping profiles | ❌ Mapping profiles |
| Free & open source (MIT) | ✅ | ✅ | ⚠️ Varies |

<sub>Comparison reflects each project's design and typical use; Enjoyable release info from its official download page.</sub>

## Controls

| Input | Action |
| --- | --- |
| **Left stick** | Move the cursor (144 Hz, 9% circular dead zone, smooth acceleration curve) |
| **Right stick** | Smooth pixel scrolling, vertical and horizontal (12% dead zone) |
| **Cross / A** | Left click — hold and move the left stick to drag |
| **Circle / B** | Right click |
| **Hold L1 + R1 + L3 + R3 for 0.8 s** | Leave Nightjar / Moonlight and return to the desktop |
| **D-pad + A / X** (single Joy-Con) | Move the cursor / left click |

## Features

- **Smooth 144 Hz cursor** — a high-precision `DispatchSourceTimer` loop running at 144 Hz, with movement scaled by the real elapsed time, so motion stays even on 120/144 Hz displays.
- **PC-like stick feel** — a 9% *circular* dead zone (no snapping to horizontal/vertical axes) and a response curve `0.12·t + 0.88·t^2.35`: fine control for small movements, fast travel across large screens. Top speed ≈ 1350 px/s.
- **Smooth scrolling** with the right stick at 144 Hz.
- **Click & drag** with Cross/A, right click with Circle/B.
- **Auto-pause while streaming** — pauses automatically while Nightjar or Moonlight is the frontmost app, and resumes when you go back to the desktop.
- **Return to desktop chord** — hold `L1 + R1 + L3 + R3` for 0.8 s while Nightjar/Moonlight is frontmost to hide it and switch to Finder.
- **Single Joy-Con support** — uses the directional pad as the cursor.
- **Read-only controller access** — never remaps buttons or seizes the controller.
- **Menu bar status & controls** — filled icon = active, outlined icon = paused; pause/resume, check the Accessibility permission, or quit from the menu.
- **Multi-display aware** — the cursor is kept within the active displays.

## Requirements

- A Mac with **Apple Silicon** (M1 or later)
- **macOS 13 Ventura** or later
- A GameController-compatible controller (DualSense, DualShock, Xbox, Joy-Con, Switch Pro, …)
- **Accessibility permission** (required to move the cursor and click)
- To build from source: Xcode or the Xcode Command Line Tools (`xcode-select --install`)

## Quick Start

### One-line install (prebuilt app)

Paste this into Terminal:

```bash
cd "$(mktemp -d)" && curl -fsSL -o gmb.zip https://github.com/JackLiu27/GamepadMouseBar/releases/download/v1.0.0/GamepadMouseBar-v1.0.0-macos-arm64.zip && ditto -x -k gmb.zip . && bash GamepadMouseBar-v1.0.0-macos-arm64/scripts/install.sh
```

This downloads the v1.0.0 release, installs `GamepadMouseBar.app` to `~/Applications`, starts it at login, launches it and opens the Accessibility settings. Then allow **Accessibility** (see below). Requires an Apple Silicon Mac.

### Option A — Download the prebuilt app manually

1. Download `GamepadMouseBar-v1.0.0-macos-arm64.zip` from the [**Releases**](https://github.com/JackLiu27/GamepadMouseBar/releases) page and unzip it.
2. In Terminal, `cd` into the unzipped folder and run:

   ```bash
   bash scripts/install.sh
   ```

### Option B — Build from source

```bash
git clone https://github.com/JackLiu27/GamepadMouseBar.git
cd GamepadMouseBar
./scripts/build.sh      # builds build/GamepadMouseBar.app and dist/GamepadMouseBar-v1.0.0-macos-arm64.zip
./scripts/install.sh    # installs to ~/Applications and starts it at login
```

## Setup: Accessibility permission

![Accessibility setup](docs/accessibility-setup.png)

1. Click the GamepadMouseBar icon in the menu bar. If it says **“Accessibility: Not allowed (click to open Settings)”**, click it — or open **System Settings › Privacy & Security › Accessibility** yourself.
2. Find **GamepadMouseBar** in the list. If it is missing, click **+** and choose `~/Applications/GamepadMouseBar.app`.
3. Turn the switch **on** and confirm with Touch ID or your password.

The app picks up the permission automatically within a second — no restart needed.

> If you rebuild or update the app, macOS may treat it as a new app because it is ad-hoc signed. If the cursor stops moving, toggle GamepadMouseBar off and on again in Accessibility (or remove it with **−** and add it again with **+**).

## Menu bar

| Menu item | Meaning |
| --- | --- |
| Status: Active / Auto-paused / Paused manually | Current state |
| Accessibility: Allowed / Not allowed | Permission state; click to open Settings |
| Controllers connected | Number of detected controllers |
| Control hints | Quick reminder of the controls |
| Pause / Resume Gamepad Mouse | Manually disable or enable control |
| Quit GamepadMouseBar | Quit the app |

Logs are written to `~/Library/Logs/GamepadMouseBar.log`.

## Customizing auto-pause apps

The apps that trigger auto-pause are listed at the top of `Sources/main.swift`:

```swift
let pauseBundleIDs: Set<String> = [
    "io.github.ramazankara.nightjar.macos",
    "com.moonlight-stream.Moonlight",
]
```

Add another app's bundle identifier (find it with `osascript -e 'id of app "App Name"'`) and rebuild. Stick tuning constants (`leftDeadzone`, `maxCursorSpeed`, …) are in the same file.

## Uninstall

```bash
bash scripts/uninstall.sh
```

or manually:

```bash
launchctl bootout gui/$(id -u)/io.github.jackliu27.GamepadMouseBar
rm -f ~/Library/LaunchAgents/io.github.jackliu27.GamepadMouseBar.plist
rm -rf ~/Applications/GamepadMouseBar.app
```

You can also remove GamepadMouseBar from **System Settings › Privacy & Security › Accessibility**.

## Troubleshooting

| Problem | Fix |
| --- | --- |
| Cursor doesn't move | Check Accessibility (menu bar › *Accessibility*). Make sure the menu says *Status: Active* and a controller is connected. |
| Cursor stopped moving after an update | Toggle GamepadMouseBar off/on in Accessibility (ad-hoc signature changed). |
| Controller isn't detected | Pair it in **System Settings › Bluetooth**, or connect it via USB. Check `Controllers connected` in the menu. |
| Cursor moves while streaming | Auto-pause only triggers when Nightjar or Moonlight is **frontmost**. Bring the streaming window to the front, or pause manually from the menu. |
| Return-to-desktop chord does nothing | It only works while Nightjar or Moonlight is frontmost, and needs all four buttons (L1, R1, L3, R3) held for 0.8 s. |
| Cursor drifts slightly | Increase `leftDeadzone` in `Sources/main.swift` and rebuild. |

## Project layout

```
Sources/main.swift     App source (single file, AppKit + GameController)
scripts/build.sh       Build the .app and the release .zip
scripts/install.sh     Install to ~/Applications + LaunchAgent
scripts/uninstall.sh   Remove the app and LaunchAgent
docs/                  Images used in this README
```

## Part of the Mac Couch Gaming Kit

Two tiny native menu bar tools for playing PC games on your Mac from the couch:

| Tool | What it does |
| --- | --- |
| **GamepadMouseBar** (this repo) | Use your controller as a mouse: 144 Hz cursor, scrolling, clicks, auto-pause while streaming |
| [**GamepadBatteryBar**](https://github.com/JackLiu27/GamepadBatteryBar) | See your PS5 / Xbox / Switch controller battery in the menu bar, with a < 20% low-battery alert |

If GamepadMouseBar saves you a trip to the couch-side mouse, a ⭐️ and sharing it with other couch gamers really helps.

## Contributing

Issues and pull requests are welcome.

## License

[MIT](LICENSE) © 2026 JackLiu27

## Support

If this saved you from reaching for your keyboard from the couch, you can [buy me a coffee](https://buymeacoffee.com/jackliu27).

[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-jackliu27-FFDD00?style=flat&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/jackliu27)
