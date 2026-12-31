<div align="center">

<img src="docs/logo.png" width="120" alt="GamepadMouseBar logo">

# GamepadMouseBar

<p>
<a href="README.md"><b>English</b></a> | <a href="README.zh-CN.md"><b>简体中文</b></a>
</p>

### The living-room controller mouse for couch PCs and Macs.

**v2.0** — free, open-source, native Swift on macOS and native 240 Hz .NET / Win32 on Windows. No Electron. No mapping profiles. Never leave the couch.

[![macOS 13+](https://img.shields.io/badge/macOS-13%2B-black?logo=apple&logoColor=white)](#requirements)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%2F11%20x64-0078D4?logo=windows&logoColor=white)](#requirements)
[![Apple Silicon](https://img.shields.io/badge/Apple%20Silicon-arm64-0a84ff?logo=apple&logoColor=white)](#requirements)
[![Native Swift](https://img.shields.io/badge/macOS-Native%20Swift-F05138?logo=swift&logoColor=white)](#build-from-source)
[![Native Win32](https://img.shields.io/badge/Windows-240%20Hz%20Win32-512BD4?logo=dotnet&logoColor=white)](#build-from-source)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![GitHub Stars](https://img.shields.io/github/stars/JackLiu27/GamepadMouseBar?style=social)](https://github.com/JackLiu27/GamepadMouseBar/stargazers)
[![Release](https://img.shields.io/github/v/release/JackLiu27/GamepadMouseBar?color=blue)](https://github.com/JackLiu27/GamepadMouseBar/releases)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-jackliu27-FFDD00?style=flat&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/jackliu27)

<img src="docs/keyboard-preview.png" alt="GamepadMouseBar's on-screen keyboard floating over a bright video site, staying crisp on a pure-white page while the search box keeps focus" width="100%">

<sub>Press <b>△ / Y</b> → the built-in on-screen keyboard pops up instantly. Drive it with the stick or D-pad, type into the focused field (it never steals focus), and it stays razor-sharp even on pure-white pages.</sub>

<br><br>

<a href="#download--quick-start"><b>⚡ Download</b></a> ·
<a href="#why-gamepadmousebar"><b>✨ Why v2.0</b></a> ·
<a href="#controls"><b>🎮 Controls</b></a> ·
<a href="#macos-vs-windows"><b>📊 macOS vs Windows</b></a> ·
<a href="https://github.com/JackLiu27/GamepadBatteryBar"><b>🔋 GamepadBatteryBar</b></a> ·
<a href="https://buymeacoffee.com/jackliu27"><b>☕ Buy Me a Coffee</b></a>

</div>

---

## Why GamepadMouseBar

You hooked a Mac mini or a living-room PC up to the TV. Clicking *Play*, switching apps, typing a search, or hopping back to the desktop still means getting off the couch. Generic remappers can fake a mouse, then fight the game or the stream for the same controller.

GamepadMouseBar is built for that sofa:

### 1. macOS + Windows, native on both

- **macOS:** Apple Silicon menu-bar app, native Swift, GameController + HID, 144 Hz cursor loop.
- **Windows:** self-contained single-file `GamepadMouseBar.exe`, native .NET / Win32 tray app, 240 Hz cursor loop.
- Same muscle memory on both machines: sticks, clicks, keyboard, voice typing, and the Mouse ↔ Gamepad toggle.

### 2. Instant stick response, no charge-up lag

- Instantaneous response curves — the cursor is fast as soon as the stick is tilted. No time-based wind-up.
- Four curves on both platforms: **Wide** (default), **Balanced**, **Extra Wide**, **Linear**.
- 9% circular dead zone, so diagonals stay diagonal.
- Full tilt at the default curve is about **1850 logical px/s**.
- **Windows:** 240 Hz loop, relative `SendInput` with `MOUSEEVENTF_MOVE_NOCOALESCE`, macOS-style subpixel accumulation, and a temporary 1:1 pointer mapping so Windows does not merge those updates or let Enhance Pointer Precision reshape the stick. Tray **Cursor Speed** is `0.5x`–`2.0x` with a `1.1x` step. **1.0x** is the locked macOS baseline, scaled for 4K / high-DPI TVs.
- **macOS:** 144 Hz time-scaled loop, same curves, same top speed. Menu bar **Cursor Speed** is `0.5x`–`2.0x` with a `1.1x` step; the confirmed feel stays the **1.0x** default and the curve never changes.

### 3. Games and streams keep the controller

- **Windows, 3-layer auto-pause:** Steam `RunningAppID`, fullscreen / borderless games, and your `pauseProcesses` list. Browsers, a built-in video-player whitelist, common desktop / Electron apps (Spotify, Code, Discord, WeChat …) and any window you fullscreened with **Options** stay in mouse mode, with D-pad seek / volume while a browser / player is fullscreen.
- **macOS stream passthrough:** Nightjar, Moonlight, Parsec, and Steam Link take the controller completely while frontmost. Options long-press, Edge paddles, Dictation, and Fn shortcuts cannot wake the Mac app during the stream.
- **Remote dictation while streaming (Mac → PC, Edge Relay):** the stream does not carry the controller mic to the PC, so the Mac listens instead. With Nightjar in front, hold the Edge **left back paddle** or the **Mic** button to talk (≥ 0.35 s, release to finish), or tap it to talk hands-free (tap again, or 2.5 s of silence after you spoke, finishes; 30 s cap). Holding **Create** for 2 s starts / stops it too. The Mac records the DualSense Edge mic (input only, so PC HD haptics keep playing), recognizes Mandarin (zh-CN) with Apple Speech, and the PC types the text at its caret (`SendInput` Unicode, no clipboard). The PC HUD shows 语音聆听中… / 识别中… / 已输入. Needs Edge Relay set up on both sides and the Mac permissions below. To go back to opening Windows Voice Typing (Win + H) instead: `defaults write io.github.jackliu27.GamepadMouseBar edgeRelay.voiceMode win-h`.
- Hold **Create + Options** for 0.6 s to open the Control Console (pause / resume is its first card, and in the menu bar / tray). Hold **L1 + R1 + L3 + R3** for 0.8 s on macOS to leave Nightjar / Moonlight and return to the desktop.

### 4. Symmetric controls, DualSense Edge included

| Side | DualSense Edge | Every supported pad |
| --- | --- | --- |
| **Left — Voice Typing** | Left back paddle, or the **Mic** button | Hold **Create** for 2 s |
| **Right — Mouse ↔ Gamepad** | Hold the right back paddle for 0.5 s | Hold **Options** for 2 s |

- Voice Typing sends **Win + H** on Windows and toggles native **macOS Dictation** on the Mac. The Mic button and Edge left paddle use hybrid Push-to-Talk + Tap-to-Toggle: hold to talk and release to finish, or tap once to start hands-free and tap again to stop. Hold **Create** for 2 s to start or stop. On Windows, stopping sends Win + H, waits about 0.14 s so the last words land, and closes the Voice Typing bar with Esc only if the bar is still open and the same window still has focus. It never sends a stray Esc to a game or dialog.
- The Edge right back paddle has to be held for **0.5 s** before it switches modes, so gripping the pad never switches by accident. The switch happens once, while you are still holding. A shorter press does nothing. The same 0.5 s hold applies when a Mac relays the paddle to a PC (Edge Relay).
- The right-side toggle works even when a Windows game has auto-paused mouse mode, so you can click a launcher or a prompt without putting the pad down.
- DualSense Edge **Fn + ↑ / ↓ / ← / →** launches or focuses four apps you assign from the menu bar / tray. `Fn + △/○/✕/□` stays with the controller’s own profile switcher.
- Holding **Fn** on the DualSense Edge never triggers △ ○ ✕ □, Options or Create here, so the Edge's own Fn + △○✕□ profile switching stays free. Single FnL / FnR presses do nothing by default.
- The first controller (1P) starts in mouse mode, later ones (2P+) join in gamepad mode; each toggles only its own mode, and 1P gets mouse mode back when it reconnects. Feedback vibrates only the controller that pressed.
- **Control Console:** the menu bar / tray now only shows a status line, **Open Control Console**, **Pause / Resume** and **Quit**. Hold **Create + Options** for 0.6 s on any controller to open the console without leaving the app in front. It has 6 tabs (Overview, Pointer, Voice, Quick Launch, Feedback, Keys & Help) and is fully navigable from the couch: D-pad / left stick to move, ✕ select, ○ back, L1 / R1 tabs, right stick scroll. 2P can only change its own controller. On Windows, pause moved from Create + Options to the console, the tray menu, or a "Toggle Pause" binding.
- **DS5Dongle / wired USB (full power):** HD haptics on the controller's own 4-channel audio (channels 3/4), built-in mic listed for Dictation, same seat when switching from Bluetooth. Over Bluetooth or a stream the app falls back to rumble, and enhanced features show "Requires DS5Dongle or a wired USB connection" under **Controllers & Capabilities**. The TV / AirPods stay the default audio device. See [docs/architecture.md](docs/architecture.md).
- DualSense, DualSense Edge, Xbox, and Switch controllers are supported. Standard pads get the same 2-second Create / Options shortcuts. The Mic button works on DualSense and DualSense Edge. Back paddles and Fn are DualSense Edge extras. DualSense touchpad gestures work on DualSense and DualSense Edge.
- Multiple controllers can stay connected. The first pad starts in mouse mode. Later pads join muted. Right back paddle 0.5 s or Options 2 s toggles **that pad only**, so 2P can turn mouse mode on or off without kicking 1P.

### 5. Living-room polish

- Borderless Dynamic Island HUD at the top of the screen: **Mouse Mode**, **Gamepad Mode**, **Voice Typing**.
- Full-power DualSense haptics and short mode chimes, both toggleable.
- Non-activating on-screen keyboard: compact and high-contrast on macOS, scaled up for 4K couch viewing on Windows.
- Smart fullscreen: Windows enters with **F11** and leaves with **Esc**, then, 150 ms later, **F11** only if the window is still fullscreen. macOS enters with **⌃⌘F** and leaves with **Esc**, then **⌃⌘F** if needed.

Also still built in: DualSense touchpad, PS5-style keyboard, window switching, media keys, and a control cheat sheet in the menu bar / tray.

---

## Controls

![GamepadMouseBar controls: mouse mode and keyboard mode](docs/controls.png)

Short **Create** / **Options** keep their old jobs. Hold them for 2 seconds for the v2.0 shortcuts.

### Mouse mode

| Input | macOS | Windows |
| --- | --- | --- |
| **Left stick** | Move cursor (144 Hz) | Move cursor (240 Hz) |
| **Right stick** | Smooth scroll | Smooth scroll |
| **✕ / A** | Left click / drag | Left click / drag |
| **○ / B** | Right click | Right click |
| **△ / Y** | On-screen keyboard | On-screen keyboard |
| **□ / X** | Browser back (`⌘[`) | Browser back (`Alt+←`) |
| **D-pad ↑ / ↓** | Page Up / Page Down | Page Up / Page Down |
| **D-pad ← / →** | Volume down / up | Volume down / up |
| **L1** | Minimize (`⌘M`) | Minimize |
| **R1** | AltTab window switcher | Alt+Tab switcher |
| **L2** | Show Desktop | Show Desktop (`Win+D`) |
| **R2** | Play / Pause | Play / Pause |
| **Create** short tap | Close window (`⌘W`) | Close tab (`Ctrl+W`) in browsers / tabbed apps; other apps get a graceful window close (`WM_CLOSE`, like the title-bar ✕). Never `Alt+F4`, never the desktop, taskbar, Start or lock screen |
| **Create** hold 2 s | Voice Typing (Dictation) | Voice Typing (`Win+H`) |
| **Options** short tap | Toggle fullscreen | Toggle fullscreen (`F11` / `Esc`) |
| **Options** hold 2 s | Mouse Mode ↔ Gamepad Mode | Mouse Mode ↔ Gamepad Mode |
| **Mic** (DualSense / Edge) | Voice Typing | Voice Typing |
| **Edge left paddle** | Voice Typing | Voice Typing (rebindable) |
| **Edge right paddle** hold 0.5 s | Mouse Mode ↔ Gamepad Mode | Mouse Mode ↔ Gamepad Mode (rebindable; other bound actions fire on press) |
| **Fn + ↑↓←→** (Edge) | Launch assigned apps | Launch assigned apps |
| **Create + Options** 0.6 s | Control Console | Control Console |
| **L1 + R1 + L3 + R3** 0.8 s | Leave Nightjar / Moonlight, back to desktop | — |
| **Single Joy-Con** | D-pad moves, A / X clicks | — |

### DualSense touchpad

| Gesture | Action |
| --- | --- |
| **1 finger move** | Move the cursor 1:1 — lift and re-touch to clutch |
| **1-finger tap** | Left click |
| **Press the touchpad** | Left click; hold and move to drag |
| **2-finger tap** | Right click |
| **2 fingers up / down** | Natural scroll with inertia |
| **2-finger swipe right / left** | Browser back / forward |

Touchpad sensitivity (**Fine**, **Standard**, **Fast**) is in the menu bar / tray.

### Fullscreen video (automatic)

When a supported browser or video player is fullscreen, the D-pad seeks and changes volume:

| Input | Action |
| --- | --- |
| **D-pad ← / →** | Seek backward / forward |
| **D-pad ↑ / ↓** | Volume up / down |

macOS players: Chrome, Safari, Edge, Firefox, Brave, Arc, Opera, Vivaldi, IINA, VLC, QuickTime, Apple TV, Infuse, Plex, mpv.  
Windows players include Chrome, Edge, Firefox, Brave, Opera, Vivaldi, VLC, mpv, MPC-HC, PotPlayer, Plex, and the built-in Chinese desktop players in the ignore list (bilibili, IQIYI, Tencent Video, Youku, QQLive, and others).

### On-screen keyboard

| Input | Action |
| --- | --- |
| **Left stick / D-pad** | Move the highlight |
| **✕ / A** | Type |
| **□ / X** | Delete (hold to repeat) |
| **R1** | Space |
| **L1** | One-shot Shift |
| **L2** | Switch input source (`Win+Space` on Windows) |
| **R2 / Options** | Enter |
| **R3** | Flip top ↔ bottom |
| **○ / B** or **△ / Y** | Close |

The panel never becomes the focused window, so the text field you were typing in keeps the caret.

---

## macOS vs Windows

| | **macOS** | **Windows** |
| --- | :---: | :---: |
| Native runtime | Swift menu-bar app | Self-contained .NET / Win32 tray app |
| Cursor loop | 144 Hz | 240 Hz |
| Response curves | Wide / Balanced / Extra Wide / Linear | Same four curves |
| Cursor Speed multiplier | Menu bar: 0.5x–2.0x (1.0x default) | Tray: 0.5x–2.0x (1.0x default) |
| Pointer path | CGEvent cursor moves | Relative `SendInput` + `MOVE_NOCOALESCE` |
| DualSense / Edge HID | Shared, never seized | Shared, never exclusive |
| Xbox / Switch | GameController | Xbox and other XInput pads; Switch when Windows exposes it as XInput |
| DualSense touchpad | ✅ | ✅ |
| Voice Typing | macOS Dictation | `Win+H` |
| 2 s Create / Options | ✅ | ✅ |
| Edge paddles, Mic, Fn launcher | ✅ | ✅ |
| Auto-pause | Stream passthrough: Nightjar, Moonlight, Parsec, Steam Link | Steam game, fullscreen / borderless game, `pauseProcesses` |
| Video-player whitelist | Fullscreen D-pad media mode | Fullscreen D-pad media mode + ignore list |
| Dynamic Island HUD | ✅ | ✅ |
| DualSense haptics + chimes | ✅ | ✅ |
| On-screen keyboard | Compact, non-activating | 4K-scaled, non-activating |
| Install | Unzip and move `GamepadMouseBar.app` to Applications | Portable `GamepadMouseBar.exe` |
| Extra permission | Accessibility; Dictation enabled | SmartScreen / Unblock on first launch |

---

## Requirements

**macOS**

- Apple Silicon (M1 or later), macOS 13 Ventura or later
- Accessibility permission
- For Dictation: **System Settings › Keyboard › Dictation** turned on
- GameController-compatible pad (DualSense, DualSense Edge, Xbox, Switch, …)

**Windows**

- Windows 10 or 11, 64-bit
- DualSense (`VID_054C&PID_0CE6`), DualSense Edge (`VID_054C&PID_0DF2`), or an XInput controller
- No .NET install required for the published single-file exe

---

## Download & Quick Start

Grab the latest build from [**GitHub Releases**](https://github.com/JackLiu27/GamepadMouseBar/releases). You can also build from `main` with the steps below, or download the latest successful **Build macOS** / **Build Windows** artifacts from [Actions](https://github.com/JackLiu27/GamepadMouseBar/actions).

### Windows

1. Download `GamepadMouseBar.exe` (or `GamepadMouseBar-v2.0.x-win-x64.exe`) from [GitHub Releases](https://github.com/JackLiu27/GamepadMouseBar/releases).
2. If SmartScreen appears, choose **More info › Run anyway**. You can also right-click the exe › **Properties › Unblock**.
3. Run it. A tray icon appears. Connect the controller.
4. Optional: tray › **Start with Windows**.

Config and logs: `%APPDATA%\GamepadMouseBar\` (`config.json`, `GamepadMouseBar.log`).

### macOS

1. Download `GamepadMouseBar-v2.0.x-macos-arm64.zip` from [GitHub Releases](https://github.com/JackLiu27/GamepadMouseBar/releases) and unzip it.
2. Move `GamepadMouseBar.app` to `/Applications` or `~/Applications`.
3. Open the app. If Gatekeeper blocks an ad-hoc signed build, use **System Settings › Privacy & Security › Open Anyway**.
4. Allow **Accessibility**, then turn on **Dictation** if you want Voice Typing.

To start at login and come back automatically after a crash, run `scripts/install.sh` (included in the release zip): it installs a LaunchAgent with `KeepAlive` (crash → restarted within ~5 s; menu **Quit** stays quit). Use either the LaunchAgent **or** a Login Item, not both. GamepadMouseBar refuses to run twice anyway (a second copy logs it and exits), but one start mechanism keeps things predictable. If you added it to **System Settings › General › Login Items** earlier, remove it there after running `install.sh`.

### Build from source

**macOS** (Xcode or Command Line Tools):

```bash
git clone https://github.com/JackLiu27/GamepadMouseBar.git
cd GamepadMouseBar
./scripts/build.sh
./scripts/install.sh
```

**Windows** (.NET 8 SDK):

```bat
dotnet publish windows\src\GamepadMouseBar\GamepadMouseBar.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o windows\publish
```

---

## Setup & permissions

### macOS Accessibility

![Accessibility setup](docs/accessibility-setup.png)

1. Click the menu-bar icon. If it says **Accessibility: Not allowed**, click it — or open **System Settings › Privacy & Security › Accessibility**.
2. Enable **GamepadMouseBar**. If it is missing, click **+** and choose `~/Applications/GamepadMouseBar.app`.
3. Confirm with Touch ID or your password. The app picks the permission up within a second.

If Accessibility is missing or gets revoked, the menu-bar icon turns into a yellow warning triangle, a persistent HUD says so (it stays until the permission is back, even with the HUD turned off, and hides while a stream client is in front), and the controller gives one soft triple buzz. Held mouse buttons are released right away, and everything returns to normal on its own once the permission is back.

#### Keep Accessibility across updates (stable local signing)

Ad-hoc signed builds (CI artifacts and builds without a certificate) get a new code identity on every build, so macOS drops the Accessibility grant after each update. To fix this once, at the Mac with a keyboard and mouse:

```bash
./scripts/setup-local-signing.sh           # creates "GamepadMouseBar Local Signing" in the login keychain
./scripts/setup-local-signing.sh --verify  # status check
```

It asks for your login keychain password (so `codesign` can use the key without a dialog) and macOS asks you to confirm trusting the certificate. After that, `build.sh` signs with this certificate and a stable designated requirement (`identifier "io.github.jackliu27.GamepadMouseBar" and certificate leaf[subject.CN] = "GamepadMouseBar Local Signing"`), and `install.sh path/to/GamepadMouseBar.app` re-signs an ad-hoc CI build with it before installing (`scripts/resign-local.sh` does the same for any copy). Re-enable Accessibility one last time after the first install with the new signature; later updates keep it. `install.sh` warns only if the signature identity really changed. Without the certificate (for example on GitHub Actions) builds fall back to ad-hoc signing and say so.

### macOS Dictation

Voice Typing needs Dictation enabled. The first press starts Dictation; the second press stops and commits it. GamepadMouseBar prefers **Start Dictation** / **Stop Dictation** in the frontmost app’s Edit menu, then falls back to Done / Return or your system Dictation shortcut (often a double-tap of Control on a Mac mini without an Apple keyboard).

Dictation follows the active keyboard input source. The menu bar **Voice Typing Input Source** defaults to **Follow Current**. Pick a source such as Pinyin if you want GamepadMouseBar to switch to it before Dictation and restore the previous source when Dictation stops.

### macOS Microphone & Speech Recognition (remote dictation)

Only used for remote dictation while streaming to a PC. The first time you trigger it, macOS asks for **Speech Recognition** and **Microphone** access for GamepadMouseBar. The prompts appear on the Mac, behind or over the stream, so switch to the Mac once to allow them (or trigger it once and accept). If you denied them, turn them on in **System Settings › Privacy & Security › Microphone** and **› Speech Recognition**; until then the PC HUD shows 请在 Mac 授权麦克风与语音识别. Ad-hoc signed updates can reset these, so re-allow them after an update if the HUD shows the hint again. Recognition uses Apple's speech service (server recognition allowed for best Mandarin accuracy). Nothing is recorded unless you press the trigger, and the mic is released as soon as listening ends.

### Windows SmartScreen

The exe is a normal unsigned desktop build. SmartScreen may warn on first launch. **More info › Run anyway**, or **Unblock** in the file Properties dialog.

### Windows UAC secure desktop (optional)

UAC prompts and the lock screen run on the Winlogon secure desktop, where no normal app can click. The optional **Secure Desktop Input Service** (tray submenu, or `GamepadMouseBar.exe --install-input-service`) is a small SYSTEM service like Sunshine's: Mouse Mode then works on UAC prompts and the lock screen, and stays on the direct fast path everywhere else. Details and the security model: [windows/README.md](windows/README.md#uac-secure-desktop--lock-screen-optional-input-service).

---

## Troubleshooting

| Problem | Fix |
| --- | --- |
| Cursor doesn't move (Mac) | Enable Accessibility. Confirm the menu says Active and a controller is connected. |
| Cursor stopped after a Mac update | Toggle GamepadMouseBar in Accessibility (the signature changed; `install.sh` says so). Run `scripts/setup-local-signing.sh` once so later updates keep the grant. |
| Voice Typing does nothing (Mac) | Turn on Dictation. Keep a text field focused. Accessibility must be allowed. |
| Voice Typing does nothing (Windows) | Click a text field first, then Mic / Create 2 s / left paddle. Windows Voice Typing must be available (`Win+H`). |
| Cursor can't click / move on a UAC or game-launcher window (Windows) | That window runs as Administrator and Windows blocks input from a non-elevated app (`SendInput` err=5); a HUD notice says so. In the Control Console → Overview → Permissions, use **Restart as administrator**, or turn on **Elevated Startup** (an elevated Task Scheduler logon task that replaces normal startup). For the UAC secure desktop (dimmed screen) and the lock screen, install the optional **Secure Desktop Input Service**. |
| Cursor moves in a Windows game | Auto-pause needs Steam `RunningAppID`, a fullscreen / borderless game, or a `pauseProcesses` entry. Hold **Options** 2 s if you need the mouse inside the game. |
| Mac and PC both grab the pad while streaming | Bring Nightjar, Moonlight, Parsec, or Steam Link to the front on the Mac. Stream passthrough is frontmost-app based. |
| Remote dictation types nothing on the PC | Edge Relay must be enabled on both sides (same secret). On the Mac allow Microphone + Speech Recognition (see above). Click a text field on the PC first. The PC HUD error tells you which part failed; `~/Library/Logs/GamepadMouseBar.log` has `voice relay:` lines. |
| Options 2 s does nothing on the Mac during a stream | That is intentional. Leave the stream, then toggle modes. |
| SmartScreen blocks the exe | More info › Run anyway, or Unblock the file. |
| Keyboard covers the text field | Press **R3** to flip it, or drag the top bar. |
| DualSense not detected on Windows | Pair Bluetooth or use USB. DualSense / Edge are read over HID; other pads need XInput. |

macOS logs: `~/Library/Logs/GamepadMouseBar.log`  
Windows logs: `%APPDATA%\GamepadMouseBar\GamepadMouseBar.log`

### Customize auto-pause

**macOS** — streaming clients live at the top of `Sources/main.swift` (`pauseBundleIDs`, `streamClientNames`).

**Windows** — edit `%APPDATA%\GamepadMouseBar\config.json`: `pauseProcesses`, `ignoreProcesses`, response curve, cursor speed, Edge bindings, and Fn shortcuts.

---

## Uninstall

**macOS**

```bash
bash scripts/uninstall.sh
```

**Windows** — quit from the tray, delete `GamepadMouseBar.exe`, and optionally delete `%APPDATA%\GamepadMouseBar\`. If you enabled start-with-Windows, turn that tray item off first. If you installed the Secure Desktop Input Service, uninstall it from the tray first (or run `GamepadMouseBar.exe --uninstall-input-service`).

---

## Project layout

```
Sources/                 Native macOS Swift app
windows/                 Native Windows tray app
scripts/build.sh         Build the macOS .app and release zip
scripts/install.sh       Install to ~/Applications + LaunchAgent (KeepAlive); re-signs CI builds locally
scripts/uninstall.sh     Remove the Mac app and LaunchAgent
scripts/setup-local-signing.sh  One-time stable signing certificate (keeps Accessibility across updates)
scripts/resign-local.sh  Re-sign a GamepadMouseBar.app with the local certificate
docs/                    Logo and README images
```

---

## Mac Couch Gaming Kit

| Tool | What it does |
| --- | --- |
| **GamepadMouseBar** (this repo) | Controller mouse, DualSense touchpad, on-screen keyboard, voice typing, and Mouse ↔ Gamepad toggle for living-room Macs and PCs |
| [**GamepadBatteryBar**](https://github.com/JackLiu27/GamepadBatteryBar) | PS5 / Xbox / Switch battery in the Mac menu bar, with a low-battery alert |

---

## Contributing

Issues and pull requests are welcome.

## License

[MIT](LICENSE) © 2026 JackLiu27

## Support the Project

<div align="center">

Built for a living-room Mac mini and a couch PC on a 144 Hz TV. If GamepadMouseBar kept you on the sofa, a ⭐ **Star** or a ☕ **Buy Me a Coffee** helps the next release.

<br>

<a href="https://buymeacoffee.com/jackliu27"><img src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-jackliu27-FFDD00?style=for-the-badge&logo=buy-me-a-coffee&logoColor=black" alt="Buy Me a Coffee" height="40"></a>
&nbsp;
<a href="https://github.com/JackLiu27/GamepadMouseBar"><img src="https://img.shields.io/github/stars/JackLiu27/GamepadMouseBar?style=for-the-badge&label=Star%20on%20GitHub&color=black" alt="Star on GitHub" height="40"></a>

</div>
