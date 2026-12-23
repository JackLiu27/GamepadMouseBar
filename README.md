# GamepadMouseBar

**Control your Mac's cursor, clicks and scrolling with a game controller — smooth 144 Hz movement, and it automatically gets out of the way when you stream a game.**

[![macOS 13+](https://img.shields.io/badge/macOS-13%2B-black?logo=apple)](#requirements)
[![Apple Silicon](https://img.shields.io/badge/Apple%20Silicon-arm64-blue)](#requirements)
[![Swift](https://img.shields.io/badge/Swift-5-orange?logo=swift)](#build-from-source)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/JackLiu27/GamepadMouseBar)](https://github.com/JackLiu27/GamepadMouseBar/releases)

![GamepadMouseBar controls](docs/controls.png)

GamepadMouseBar is a small native menu bar app that turns a DualSense, Xbox or Switch controller into a mouse for the macOS desktop — handy when your Mac is connected to a TV across the room. It reads the controller through Apple's GameController framework without taking exclusive control, so your games and streaming apps still receive normal controller input.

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

### Option A — Download the prebuilt app (recommended)

1. Download `GamepadMouseBar-v1.0.0-macos-arm64.zip` from the [**Releases**](https://github.com/JackLiu27/GamepadMouseBar/releases) page and unzip it.
2. In Terminal, `cd` into the unzipped folder and run:

   ```bash
   bash scripts/install.sh
   ```

   This copies `GamepadMouseBar.app` to `~/Applications`, creates a LaunchAgent so it starts at login, launches it and opens the Accessibility settings.
3. Allow **Accessibility** (see below).

> The app is ad-hoc signed (not notarized). If macOS says it "cannot be opened because it is from an unidentified developer", right-click the app › **Open**, or run `xattr -dr com.apple.quarantine ~/Applications/GamepadMouseBar.app`. `install.sh` removes the quarantine flag for you.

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

## Related

- [GamepadBatteryBar](https://github.com/JackLiu27/GamepadBatteryBar) — controller battery levels in the macOS menu bar.

## Contributing

Issues and pull requests are welcome.

## License

[MIT](LICENSE) © 2026 JackLiu27

<!-- Support
## Support

If you find GamepadMouseBar useful, you can support its development:

[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-support-yellow?logo=buy-me-a-coffee)](https://buymeacoffee.com/YOUR_BUYMEACOFFEE_USERNAME)
-->
