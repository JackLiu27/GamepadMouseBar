<div align="center">

<img src="docs/logo.png" width="120" alt="GamepadMouseBar logo">

# GamepadMouseBar

### Turn your PS5 / Xbox / Switch controller into a 144Hz Mac mouse, DualSense touchpad, PS5-style on-screen keyboard and window switcher — with crisp haptics and UI sounds — never leave the couch again.

[![macOS 13+](https://img.shields.io/badge/macOS-13%2B-black?logo=apple&logoColor=white)](#requirements)
[![Apple Silicon](https://img.shields.io/badge/Apple%20Silicon-arm64-0a84ff?logo=apple&logoColor=white)](#requirements)
[![Native Swift](https://img.shields.io/badge/Native-Swift-F05138?logo=swift&logoColor=white)](#build-from-source)
[![Zero Dependencies](https://img.shields.io/badge/Dependencies-Zero-2ea44f)](#the-fix)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![GitHub Stars](https://img.shields.io/github/stars/JackLiu27/GamepadMouseBar?style=social)](https://github.com/JackLiu27/GamepadMouseBar/stargazers)
[![Release](https://img.shields.io/github/v/release/JackLiu27/GamepadMouseBar?color=blue)](https://github.com/JackLiu27/GamepadMouseBar/releases)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-jackliu27-FFDD00?style=flat&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/jackliu27)

<img src="docs/keyboard-preview.png" alt="GamepadMouseBar's PS5-style on-screen keyboard floating over a bright video site, staying crisp on a pure-white page while the search box keeps focus" width="100%">

<sub>Press <b>△ / Y</b> → the built-in PS5-style keyboard pops up instantly. Drive it with the stick or D-pad, type into the focused field (it never steals focus), and it stays razor-sharp even on pure-white pages.</sub>

<br><br>

<a href="#quick-start"><b>⚡ Install in 30 seconds</b></a> ·
<a href="#controls"><b>🎮 Controls</b></a> ·
<a href="#comparison"><b>📊 Comparison</b></a> ·
<a href="https://github.com/JackLiu27/GamepadBatteryBar"><b>🔋 GamepadBatteryBar</b></a> ·
<a href="https://buymeacoffee.com/jackliu27"><b>☕ Buy Me a Coffee</b></a>

</div>

---

## 😩 The problem

You hooked your Mac mini up to the living-room TV and stream your gaming PC with **Moonlight** (or **Nightjar**, Sunshine, Vibepollo…). Then the small annoyances start:

1. **You keep getting up off the couch.** Click *Play*, close a launcher, switch apps, type a search or a password — every time, you reach for a mouse and keyboard across the room, or dig one out from under the sofa.
2. **The old tools weren't built for this.** [Enjoyable](https://yukkurigames.com/enjoyable/), the classic free Mac gamepad mapper, hasn't had a release since **2014**. General-purpose remappers and Steam Input *can* map a stick to the mouse, but they work by translating controller input into mouse/keyboard events — mappings you have to set up, toggle, and remember to turn off before the game (or the stream) sees the controller again.
3. **Janky cursor feel.** Tools built around fixed-rate polling, *square* dead zones (which snap diagonal movements toward the axes) or linear stick response make fine clicks on a big TV frustrating.
4. **Typing is the worst part.** Even if you can move the cursor, entering a URL or a password from the couch still means hunting for a keyboard.

## ✨ The fix

GamepadMouseBar is a small, **native Swift** menu bar app built for exactly this setup:

- 🖱️ **144 Hz cursor** — it **only reads** the controller through Apple's **GameController** framework (`GCController`) and never seizes or remaps the device, so games and streaming apps keep receiving normal controller input. Movement runs in a time-scaled loop with a **9% circular dead zone** and a smooth acceleration curve.
- ⌨️ **PS5-style on-screen keyboard** — press **△ / Y** and a built-in floating keyboard appears instantly. Navigate it with the stick or D-pad like on a console: no mouse pointer, no System Settings, no focus stealing.
- ⏸️ **Auto-pause while streaming** — pauses whenever Nightjar or Moonlight is the frontmost app, and resumes when you're back on the desktop.
- 🛋️ **Return-to-desktop chord** — hold `L1 + R1 + L3 + R3` for 0.8 s to hide Nightjar/Moonlight and go back to the desktop.
- 🪶 **Zero dependencies, zero setup** — one tiny menu bar app. No drivers, no mapping profiles.
- 📳 **Tactile couch UX** — crisp, ultra-short CoreHaptics micro-vibrations on mode switches and key actions, plus subtle PS5-style synthesized UI sounds. Both can be toggled independently from the menu bar, and D-pad navigation never buzzes constantly.
- 🖲️ **Native DualSense touchpad** — direct HID 1:1 cursor tracking with zero drift, clutching and click anti-jitter, plus 1-finger tap left-click, 2-finger tap right-click and 2-finger back / forward swipes.
- 🪟 **Window switching with AltTab** — press **R1** to browse all open and minimized windows, then pick one with the D-pad, **✕** or **○**.
- 🎬 **Automatic fullscreen video D-pad mode** — while a browser or video player is fullscreen, the D-pad automatically seeks and adjusts volume.
- 🛋️ **Full couch control map** — minimize, Show Desktop, play/pause, close window / quit app, fullscreen, page up/down, volume and browser back, all without a keyboard.
- 📋 **Menu bar cheat sheet** — a quick visual reference of every control, right inside the menu bar menu.
- 🎮 **Zero-conflict game streaming** — automatically pauses and yields completely to Nightjar / Moonlight while you're gaming.

## 📊 Comparison

| | **GamepadMouseBar** | Enjoyable | Steam Input / generic remappers |
| --- | :---: | :---: | :---: |
| Apple Silicon native | ✅ Native Swift | ❌ Last release Oct 2014 (Intel era) | ⚠️ Depends on the app |
| 144 Hz, time-scaled (`dt`) cursor loop | ✅ | — | ⚠️ Varies |
| Circular dead zone + fine-control curve | ✅ 9% circular | — | ⚠️ Manual tuning |
| Read-only `GCController` — **0% remapping**, never seizes the controller | ✅ | ❌ Remaps input | ❌ Remaps input |
| Auto-pause while Moonlight / Nightjar is frontmost | ✅ | ❌ | ❌ |
| Return-to-desktop chord from inside the stream | ✅ | ❌ | ⚠️ Only if you map it |
| **Built-in PS5-style on-screen keyboard** | ✅ Instant, controller-driven | ❌ | ⚠️ Only if you map it |
| Native DualSense touchpad (1:1 tracking, taps, swipes) | ✅ | ❌ | ⚠️ Varies |
| Haptic + UI-sound feedback, independently toggleable | ✅ | ❌ | ❌ |
| Window switching, minimize, Show Desktop, media keys | ✅ Built in | ⚠️ Manual mapping | ⚠️ Manual mapping |
| Automatic fullscreen-video D-pad mode | ✅ | ❌ | ❌ |
| Zero setup, menu bar status | ✅ | ❌ Mapping profiles | ❌ Mapping profiles |
| Free & open source (MIT) | ✅ | ✅ | ⚠️ Varies |

<sub>Comparison reflects each project's design and typical use; Enjoyable release info from its official download page.</sub>

## 🎮 Controls

![GamepadMouseBar controls: mouse mode and PS5-style keyboard mode](docs/controls.png)

### Mouse mode

| Input | Action |
| --- | --- |
| **Left stick** | Move the cursor (144 Hz, 9% circular dead zone, smooth acceleration curve) |
| **Right stick** | Smooth pixel scrolling, vertical and horizontal (12% dead zone) |
| **Cross / A** | Left click — hold and move the left stick to drag |
| **Circle / B** | Right click |
| **Triangle / Y** | Show / hide the built-in on-screen keyboard (also available from the menu bar) |
| **Square / X** | Browser back (\`⌘[\`) |
| **D-pad ↑ / ↓** | Page Up / Page Down |
| **D-pad ← / →** | Volume down / up |
| **L1** (short tap) | Minimize the focused window (\`⌘M\`) |
| **R1** (short tap) | Open the AltTab window switcher (Mission Control if AltTab isn't installed) |
| **L2** | Show Desktop (press again to bring windows back) |
| **R2** | Play / Pause |
| **Create** short tap | Close the current window (\`⌘W\`) |
| **Create** long hold | Quit the frontmost app (\`⌘Q\`) — skipped for Finder, loginwindow and GamepadMouseBar itself |
| **Options** | Toggle fullscreen |
| **Hold L1 + R1 + L3 + R3 for 0.8 s** | Leave Nightjar / Moonlight and return to the desktop |
| **D-pad + A / X** (single Joy-Con) | Move the cursor / left click |

### DualSense touchpad

| Gesture | Action |
| --- | --- |
| **1 finger move** | Move the cursor 1:1 — lift and re-touch to clutch, with no jump |
| **1-finger tap** | Left click |
| **Press the touchpad** | Left click; hold and move to drag (2 fingers on the pad → right click) |
| **2-finger tap** | Right click |
| **2 fingers up / down** | Pixel-smooth natural scrolling with inertia |
| **2-finger swipe right / left** | Browser back (\`⌘[\`) / forward (\`⌘]\`) |

Touchpad sensitivity (**Fine**, **Standard**, **Fast**) can be changed from the menu bar.

### Window switcher (R1 → AltTab)

| Input | Action |
| --- | --- |
| **R1** | Open the AltTab panel with all open and minimized windows (press again to step through) |
| **D-pad** | Move the selection between windows |
| **Cross / A** | Switch to the selected window |
| **Circle / B** | Close the switcher without switching |

<sub>Window switching uses the free, open-source [AltTab](https://alt-tab-macos.netlify.app/) app; GamepadMouseBar launches it automatically if it is installed but not running. Without AltTab, R1 opens Mission Control.</sub>

### Fullscreen video mode (automatic)

When a supported browser (Chrome, Safari, Edge, Firefox, Brave, Arc, Opera, Vivaldi) or video player (IINA, VLC, QuickTime, Apple TV, Infuse, Plex, mpv) is fullscreen, the D-pad switches automatically:

| Input | Action |
| --- | --- |
| **D-pad ← / →** | Seek backward / forward |
| **D-pad ↑ / ↓** | Volume up / down |

### On-screen keyboard controls

While the keyboard is open, the cursor and mouse clicks are suspended and the controller drives the keyboard directly:

| Input | Action |
| --- | --- |
| **Left stick / D-pad** | Glide the highlight between keys (with hysteresis and hold-to-repeat) |
| **Cross / A** | Type the highlighted key |
| **Square / X** | Delete — hold to keep deleting |
| **R1** | Space — hold to repeat |
| **L1** | Shift (one-shot) |
| **L2** | Cycle macOS input sources (e.g. switch languages) |
| **R2 / Options** | Enter |
| **R3** | Flip the keyboard between the bottom and the top of the screen |
| **Circle / B** or **Triangle / Y** | Close the keyboard and return to mouse mode |

You can also click keys with the mouse, and drag the panel by its top grab bar.

## 🚀 Features

- **Smooth 144 Hz cursor** — a high-precision `DispatchSourceTimer` loop running at 144 Hz, with movement scaled by the real elapsed time, so motion stays even on 120/144 Hz displays.
- **PC-like stick feel** — a 9% *circular* dead zone (no snapping to horizontal/vertical axes) and a response curve `0.12·t + 0.88·t^2.35`: fine control for small movements, fast travel across large screens. Top speed ≈ 1350 px/s.
- **Smooth scrolling** with the right stick at 144 Hz.
- **Click & drag** with Cross/A, right click with Circle/B.
- **Auto-pause while streaming** — pauses automatically while Nightjar or Moonlight is the frontmost app, and resumes when you go back to the desktop.
- **Return to desktop chord** — hold `L1 + R1 + L3 + R3` for 0.8 s while Nightjar/Moonlight is frontmost to hide it and switch to Finder.
- **Single Joy-Con support** — uses the directional pad as the cursor.
- **Read-only controller access** — never remaps buttons or seizes the controller.
- **PS5-style built-in floating on-screen keyboard** — press **△ / Y** (or use the menu bar item) and a dark frosted-glass keyboard appears instantly:
  - **Instant and non-intrusive** — no System Settings involved, and the panel never becomes key or main, so the text field you were typing in keeps focus.
  - **Controller-first, PS5 style** — the mouse pointer is suspended while the keyboard is open; a bright blue-white highlight glides between keys with the left stick or D-pad, with console-style shortcuts for type, delete, space, Shift, input source, Enter, flip and close (listed on the panel itself).
  - **High-contrast dark slate look** — a near-opaque dark slate backing with solid charcoal keys and bright white labels, so the keyboard stays crisp and readable even over pure-white web pages.
  - **Smart auto-positioning** — sits ~10 pt above the Dock at the bottom center by default. On open, it checks the focused text field (or the pointer) and moves to ~10 pt below the menu bar at the top if the bottom position would overlap it or is closer to it. The compact ~306 pt panel leaves a wide unobstructed band in the middle of the screen.
  - **R3 flips top ↔ bottom** — one press smoothly glides the keyboard to the other edge (~140 ms ease-out), handy when an app doesn't report its focused field.
  - **Full layout** — five rows including Esc, Tab, modifiers (one-shot Shift / ⌘ Cmd for shortcuts like copy & paste), arrow keys, a 🌐 key that cycles macOS input sources, and close.
  - **Auto-hides** when you switch to Moonlight / Nightjar or pause GamepadMouseBar; after closing, mouse clicks resume only once all buttons are released, so closing never clicks by accident.
- **Distinct menu bar icon** — a pointer with motion lines (`cursorarrow.motionlines`), easy to tell apart from other menu bar icons; it switches to a plain pointer and dims while paused.
- **Menu bar status & controls** — pause/resume, toggle the on-screen keyboard, check the Accessibility permission, or quit from the menu.
- 📳 **Tactile couch UX** — feedback you can feel and hear from the couch, tuned to stay subtle:
  - **Crisp, ultra-short micro-vibrations** through CoreHaptics on DualSense — a single sharp transient with no lingering rumble — on mode switches (keyboard, window switcher, back to desktop, pause/resume), left clicks, and key actions such as minimize, Show Desktop, \`⌘W\` / \`⌘Q\` and confirming a window in AltTab.
  - **Subtle PS5-style synthesized UI sounds** for clicks, D-pad steps, mode changes and confirmations.
  - **Never buzzes constantly** — D-pad navigation, scrolling, volume, seeking, typing on the on-screen keyboard and right clicks only play the light sound, never a vibration.
  - **Independently toggleable** — **Haptic Feedback** and **UI Sounds** each have their own checkmarked item in the menu bar menu.
  - **Yields while gaming** — no haptics are driven while GamepadMouseBar is paused or Nightjar / Moonlight is frontmost.
- 🖲️ **Native DualSense touchpad** — reads the DualSense touchpad directly from its HID input reports (passive, non-exclusive), so finger contact, lift and re-touch are detected exactly:
  - **1:1 zero-drift tracking** in real physical millimetres with a MacBook-style acceleration curve; lift and re-touch (clutching) never snaps the cursor back.
  - **Click anti-jitter** — tapping or pressing the touchpad doesn't nudge the cursor.
  - **1-finger tap** left-click, **2-finger tap** right-click, physical press for click-and-drag, **2-finger scroll** with inertia, and **2-finger swipes** for browser back / forward.
  - Sensitivity presets (**Fine**, **Standard**, **Fast**) in the menu bar.
- 🪟 **Window switching with AltTab** — **R1** opens AltTab with all open and minimized windows; while it is open the D-pad selects, **✕** confirms and **○** closes.
- 🎬 **Automatic fullscreen video D-pad mode** — detects when a supported browser or video player is fullscreen and maps the D-pad to seek (← / →) and volume (↑ / ↓), then switches back when you leave fullscreen.
- 🛋️ **Full couch control map** — **L1** minimize (\`⌘M\`), **L2** Show Desktop, **R2** Play/Pause, **Create** short tap close window (\`⌘W\`) / long hold quit app (\`⌘Q\`), **Options** toggle fullscreen, **D-pad** Page Up/Down and volume, **□** browser back (\`⌘[\`) in cursor mode (Delete while the keyboard is open).
- 📋 **Menu bar dropdown cheat sheet** — grouped quick reference (Mouse & browsing, Windows & media, PS5 touchpad, On-screen keyboard) shown right inside the menu bar menu.
- **Multi-display aware** — the cursor is kept within the active displays.

## 📋 Requirements

- A Mac with **Apple Silicon** (M1 or later)
- **macOS 13 Ventura** or later
- A GameController-compatible controller (DualSense, DualShock, Xbox, Joy-Con, Switch Pro, …)
- **Accessibility permission** (required to move the cursor and click)
- To build from source: Xcode or the Xcode Command Line Tools (`xcode-select --install`)

## ⚡ Quick Start

### 30-second one-line install (prebuilt app)

Paste this into Terminal:

```bash
cd "$(mktemp -d)" && curl -fsSL -o gmb.zip https://github.com/JackLiu27/GamepadMouseBar/releases/download/v1.2.0/GamepadMouseBar-v1.2.0-macos-arm64.zip && ditto -x -k gmb.zip . && bash GamepadMouseBar-v1.2.0-macos-arm64/scripts/install.sh
```

This downloads the v1.2.0 release, installs `GamepadMouseBar.app` to `~/Applications`, starts it at login, launches it and opens the Accessibility settings. Then allow **Accessibility** (see below). Requires an Apple Silicon Mac.

### Option A — Download the prebuilt app manually

1. Download `GamepadMouseBar-v1.2.0-macos-arm64.zip` from the [**Releases**](https://github.com/JackLiu27/GamepadMouseBar/releases) page and unzip it.
2. In Terminal, `cd` into the unzipped folder and run:

   ```bash
   bash scripts/install.sh
   ```

### Option B — Build from source

```bash
git clone https://github.com/JackLiu27/GamepadMouseBar.git
cd GamepadMouseBar
./scripts/build.sh      # builds build/GamepadMouseBar.app and dist/GamepadMouseBar-v1.2.0-macos-arm64.zip
./scripts/install.sh    # installs to ~/Applications and starts it at login
```

## 🔐 Setup: Accessibility permission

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
| Control cheat sheet | Grouped quick reference: Mouse & browsing, Windows & media, PS5 touchpad, On-screen keyboard |
| Touchpad Sensitivity | *Fine (Mac feel)* / *Standard* / *Fast* |
| Haptic Feedback | Turn the DualSense micro-vibrations on or off |
| UI Sounds | Turn the PS5-style UI sounds on or off |
| Pause / Resume Gamepad Mouse | Manually disable or enable control |
| Quit GamepadMouseBar | Quit the app |

Logs are written to `~/Library/Logs/GamepadMouseBar.log`.

## Customizing auto-pause apps

Remote-streaming clients that trigger strict stream passthrough are listed at the top of `Sources/main.swift` (`pauseBundleIDs` and `streamClientNames`). The default list covers Nightjar, Moonlight, Parsec, and Steam Link, matched by bundle identifier or app name. While one of those apps is frontmost, GamepadMouseBar yields completely and ignores Options long-press, Edge paddles, Dictation, and Fn shortcuts.

Add another bundle identifier (find it with `osascript -e 'id of app "App Name"'`) and rebuild. Stick tuning constants (`leftDeadzone`, `maxCursorSpeed`, …) are in the same file.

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

## 🛠️ Troubleshooting

| Problem | Fix |
| --- | --- |
| Cursor doesn't move | Check Accessibility (menu bar › *Accessibility*). Make sure the menu says *Status: Active* and a controller is connected. |
| Cursor stopped moving after an update | Toggle GamepadMouseBar off/on in Accessibility (ad-hoc signature changed). |
| Controller isn't detected | Pair it in **System Settings › Bluetooth**, or connect it via USB. Check `Controllers connected` in the menu. |
| Cursor moves while streaming | Auto-pause only triggers when Nightjar or Moonlight is **frontmost**. Bring the streaming window to the front, or pause manually from the menu. |
| Return-to-desktop chord does nothing | It only works while Nightjar or Moonlight is frontmost, and needs all four buttons (L1, R1, L3, R3) held for 0.8 s. |
| Cursor drifts slightly | Increase `leftDeadzone` in `Sources/main.swift` and rebuild. |
| On-screen keyboard doesn't open | It only opens while GamepadMouseBar is active (not paused, and Nightjar / Moonlight not frontmost). |
| Keys don't type anything | Typing needs the same Accessibility permission as moving the cursor. |
| Keyboard covers the text field | Press **R3** to flip it to the other edge of the screen, or drag it by its top bar. |

## Project layout

```
Sources/main.swift     App source: menu bar, 144 Hz mouse loop, auto-pause, chords
Sources/kbpanel.swift  Built-in floating on-screen keyboard (panel, keys, placement)
Sources/kbnav.swift    PS5-style controller navigation for the keyboard
Sources/touchpad.swift DualSense touchpad: 1:1 tracking, taps, clicks, scroll, swipes
Sources/hidtouch.swift Passive DualSense HID reader for exact finger contact
Sources/feedback.swift CoreHaptics micro-vibrations and synthesized UI sounds
Sources/dictation.swift Reliable Dictation trigger via Edit menu, then the system hotkey
Sources/toast.swift    Dynamic Island mode and Voice Typing HUD
Sources/fnshortcuts.swift DualSense Edge Fn + D-pad app launcher shortcuts
Sources/cursor.swift   Dual-zone cursor curve and outer-rim cruise boost
scripts/build.sh       Build the .app and the release .zip
scripts/install.sh     Install to ~/Applications + LaunchAgent
scripts/uninstall.sh   Remove the app and LaunchAgent
docs/                  Logo and images used in this README
```

## 🛋️ Part of the Mac Couch Gaming Kit

Two tiny native menu bar tools for playing PC games on your Mac from the couch:

| Tool | What it does |
| --- | --- |
| **GamepadMouseBar** (this repo) | Use your controller as a 144 Hz mouse + DualSense touchpad + PS5-style on-screen keyboard + window switcher, with haptic / sound feedback and auto-pause while streaming |
| [**GamepadBatteryBar**](https://github.com/JackLiu27/GamepadBatteryBar) | See your PS5 / Xbox / Switch controller battery in the menu bar, with a < 20% low-battery alert |

## Contributing

Issues and pull requests are welcome.

## License

[MIT](LICENSE) © 2026 JackLiu27

## ☕ Support the Project

<div align="center">

Built on a living-room Mac mini hooked up to a 144Hz TV. If these tools saved you from getting off the couch, a ⭐ **Star** or a ☕ **Buy Me a Coffee** keeps new features coming!

<br>

<a href="https://buymeacoffee.com/jackliu27"><img src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-jackliu27-FFDD00?style=for-the-badge&logo=buy-me-a-coffee&logoColor=black" alt="Buy Me a Coffee" height="40"></a>
&nbsp;
<a href="https://github.com/JackLiu27/GamepadMouseBar"><img src="https://img.shields.io/github/stars/JackLiu27/GamepadMouseBar?style=for-the-badge&label=Star%20on%20GitHub&color=black" alt="Star on GitHub" height="40"></a>

</div>
