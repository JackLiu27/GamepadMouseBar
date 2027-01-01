<div align="center">

<img src="docs/logo.png" width="120" alt="GamepadMouseBar logo">

# GamepadMouseBar

<p>
<a href="README.md"><b>English</b></a> | <a href="README.zh-CN.md"><b>简体中文</b></a>
</p>

### The living-room controller mouse for couch PCs and Macs.

**v2.0** — free, open-source, native Swift on macOS and native 1000 Hz .NET / Win32 on Windows. No Electron. No mapping profiles. Never leave the couch.

[![macOS 13+](https://img.shields.io/badge/macOS-13%2B-black?logo=apple&logoColor=white)](#requirements)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%2F11%20x64-0078D4?logo=windows&logoColor=white)](#requirements)
[![Apple Silicon](https://img.shields.io/badge/Apple%20Silicon-arm64-0a84ff?logo=apple&logoColor=white)](#requirements)
[![Native Swift](https://img.shields.io/badge/macOS-Native%20Swift-F05138?logo=swift&logoColor=white)](#build-from-source)
[![Native Win32](https://img.shields.io/badge/Windows-1000%20Hz%20Win32-512BD4?logo=dotnet&logoColor=white)](#build-from-source)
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
- **Windows:** self-contained single-file `GamepadMouseBar.exe`, native .NET / Win32 tray app, 1000 Hz cursor loop.
- Same muscle memory on both machines: sticks, clicks, keyboard, voice typing, and the Mouse ↔ Gamepad toggle.

### 2. Instant stick response, no charge-up lag

- Instantaneous response curves — the cursor is fast as soon as the stick is tilted. No time-based wind-up.
- Four curves on both platforms: **Wide** (default), **Balanced**, **Extra Wide**, **Linear**.
- 9% circular dead zone, so diagonals stay diagonal.
- Full tilt at the default curve is about **1850 logical px/s**.
- **Windows:** 1000 Hz loop (250 Hz while idle). By default (`cursorInjection: "absolute"`) the cursor is placed on exact pixels with absolute `SendInput` (`MOUSEEVENTF_ABSOLUTE | VIRTUALDESK | MOVE_NOCOALESCE`), like macOS CGEvent positioning, so Windows pointer speed / Enhance Pointer Precision never reshape the stick. `"cursorInjection": "relative"` in `config.json` switches to relative `SendInput` with macOS-style subpixel accumulation and a temporary 1:1 pointer mapping. **Cursor Speed** (Control Console › Pointer, or the tray) is `0.5x`–`2.0x` with a `1.1x` step. **1.0x** is the locked macOS baseline, scaled for 4K / high-DPI TVs.
- **macOS:** 144 Hz time-scaled loop, same curves, same top speed. **Cursor Speed** is in the Control Console › Pointer tab (`0.5x`–`2.0x` with a `1.1x` step); the confirmed feel stays the **1.0x** default and the curve never changes.

### 3. Games and streams keep the controller

- **Windows, 3-layer auto-pause:** Steam `RunningAppID`, fullscreen / borderless games, and your `pauseProcesses` list. Browsers, a built-in video-player whitelist, common desktop / Electron apps (Spotify, Code, Discord, WeChat …) and any window you fullscreened with **Options** stay in mouse mode, with D-pad seek / volume while a browser / player is fullscreen.
- **macOS stream passthrough:** Nightjar, Moonlight, Parsec, and Steam Link take the controller completely while frontmost. Options long-press, Edge paddles, Dictation, and Fn shortcuts cannot wake the Mac app during the stream.
- **Remote dictation while streaming (Mac → PC, Edge Relay):** the stream does not carry the controller mic to the PC, so the Mac listens instead. With Nightjar in front, hold the Edge **left back paddle** or the **Mic** button to talk (≥ 0.35 s, release to finish), or tap it to talk hands-free (only the next tap finishes). **You decide when it ends:** pauses never stop it and never erase what you already said, and long dictation keeps going past Apple's one-minute recognition limit without a gap (10-minute forgotten-mic cap). Holding **Create** for 2 s starts / stops it too. The Mac records the DualSense Edge mic (input only, so PC HD haptics keep playing), recognizes Mandarin (zh-CN) with Apple Speech, and the PC types the text at its caret (`SendInput` Unicode, no clipboard). The PC HUD shows 语音聆听中… with a live caption of everything said so far, then 识别中… / 已输入, and the controller (PC HD haptics / rumble) taps when listening starts, settles when the text is typed and gives a double settle on an error or cancel — the same feel as voice typing on the Mac desktop. Needs Edge Relay set up on both sides and the Mac permissions below. To go back to opening Windows Voice Typing (Win + H) instead: `defaults write io.github.jackliu27.GamepadMouseBar edgeRelay.voiceMode win-h`.
- Hold **Create + Options** for 0.6 s to open the Control Console (pause / resume is its first card, and in the menu bar / tray). Hold **L1 + R1 + L3 + R3** for 0.8 s on macOS to leave Nightjar / Moonlight and return to the desktop.
- **PC lost its controller while streaming?** (Vibepollo's virtual DualSense failed, e.g. `err=1167`.) The Mac HUD tells you; hold **Fn + L3** for 1 s to drive the PC with the emergency remote mouse over Edge Relay (left stick = pointer, ✕ / ○ = left / right click, △ = Enter). See [Edge Relay](#edge-relay-mac--pc-while-streaming).

### 4. Symmetric controls, DualSense Edge included

| Side | DualSense Edge | Every supported pad |
| --- | --- | --- |
| **Left — Voice Typing** | Left back paddle, or the **Mic** button | Hold **Create** for 2 s |
| **Right — Mouse ↔ Gamepad** | Hold the right back paddle for 0.5 s | Hold **Options** for 2 s |

- Voice Typing sends **Win + H** on Windows. On the Mac it uses the same speech engine as remote dictation (see [macOS voice typing](#macos-voice-typing)): a live caption in the Dynamic Island, pauses never stop it or erase earlier words, and the text is typed into the focused app. The Mic button and Edge left paddle use hybrid Push-to-Talk + Tap-to-Toggle: hold to talk and release to finish, or tap once to start hands-free and tap again to stop. Hold **Create** for 2 s to start or stop. On Windows, stopping sends Win + H, waits about 0.14 s so the last words land, and closes the Voice Typing bar with Esc only if the bar is still open and the same window still has focus. It never sends a stray Esc to a game or dialog.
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
| **Left stick** | Move cursor (144 Hz) | Move cursor (1000 Hz) |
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
| **Create** hold 2 s | Voice Typing | Voice Typing (`Win+H`) |
| **Options** short tap | Toggle fullscreen | Toggle fullscreen (`F11` / `Esc`) |
| **Options** hold 2 s | Mouse Mode ↔ Gamepad Mode | Mouse Mode ↔ Gamepad Mode |
| **Mic** (DualSense / Edge) | Voice Typing | Voice Typing |
| **Edge left paddle** | Voice Typing | Voice Typing (rebindable) |
| **Edge right paddle** hold 0.5 s | Mouse Mode ↔ Gamepad Mode | Mouse Mode ↔ Gamepad Mode (rebindable; other bound actions fire on press) |
| **Fn + ↑↓←→** (Edge) | Launch assigned apps | Launch assigned apps |
| **Create + Options** 0.6 s | Control Console | Control Console |
| **L1 + R1 + L3 + R3** 0.8 s | Leave Nightjar / Moonlight, back to desktop | — |
| **Fn + L3** 1 s (while streaming) | Emergency remote mouse for the PC on / off (Edge Relay) | Receives it while it has no controller |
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

Touchpad sensitivity (**Fine**, **Standard**, **Fast**) is in the Control Console › Pointer tab (and the Windows tray).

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

**Windows 11 Start / Search.** Start, Search, the notification center and quick settings are drawn by the shell *above* every normal always-on-top window (only signed `uiAccess` apps installed under Program Files can go higher), so they used to cover the middle of the keyboard. The keyboard now gets out of their way instead: while it is open it checks every 200 ms for a shown shell flyout (`StartMenuExperienceHost`, `SearchHost`, `ShellExperienceHost`, … — visible, not DWM-cloaked, real frame bounds). Current Windows 11 builds draw Start / Search inside a transparent window as large as the screen, so when such a frame is in the foreground the real panel is read with UI Automation (in the background, never blocking the keyboard), and until that answers the keyboard dodges the usual Start / Search panel spot (centered or left like your taskbar, just above it, Windows 11 size at your scale). The touch keyboard / IME candidate host (`TextInputHost`) is never treated as a flyout. If a flyout overlaps the keyboard, it moves to the largest free spot — on a 4K TV at 200 % that is right **above** the Start / Search panel at about 60–66 % size, so the search box stays visible just below it (Phone Link side panel, multiple monitors and centered / left taskbars included). When the flyout closes it returns to its normal place at full size (after 0.3 s, so switching Start → Search does not bounce it). If you dragged or flipped it, that spot is its home: it dodges from there and comes back there. Moving never takes focus, so Start / Search stay open and keep receiving the keys. The log says `keyboard: flyout scan at show: …` when the keyboard opens and `keyboard: flyout scan changed: …` when something opens or closes (each shell window with its process, class, bounds, visibility, cloak state and why it was used or rejected), then `keyboard: moved out of the way of …` / `keyboard: shell flyout gone; restored …`.

---

## macOS vs Windows

| | **macOS** | **Windows** |
| --- | :---: | :---: |
| Native runtime | Swift menu-bar app | Self-contained .NET / Win32 tray app |
| Cursor loop | 144 Hz | 1000 Hz (250 Hz idle) |
| Response curves | Wide / Balanced / Extra Wide / Linear | Same four curves |
| Cursor Speed multiplier | Control Console: 0.5x–2.0x (1.0x default) | Control Console / tray: 0.5x–2.0x (1.0x default) |
| Pointer path | CGEvent cursor moves | Absolute `SendInput` (default) or relative + `MOVE_NOCOALESCE` |
| DualSense / Edge HID | Shared, never seized | Shared, never exclusive |
| Xbox / Switch | GameController | Xbox and other XInput pads; Switch when Windows exposes it as XInput |
| DualSense touchpad | ✅ | ✅ |
| Voice Typing | Apple Speech, typed into the focused app (system Dictation as an opt-out) | `Win+H` |
| 2 s Create / Options | ✅ | ✅ |
| Edge paddles, Mic, Fn launcher | ✅ | ✅ |
| Auto-pause | Stream passthrough: Nightjar, Moonlight, Parsec, Steam Link | Steam game, fullscreen / borderless game, `pauseProcesses` |
| Video-player whitelist | Fullscreen D-pad media mode | Fullscreen D-pad media mode + ignore list |
| Dynamic Island HUD | ✅ | ✅ |
| DualSense haptics + chimes | ✅ | ✅ |
| On-screen keyboard | Compact, non-activating | 4K-scaled, non-activating |
| Install | Unzip and move `GamepadMouseBar.app` to Applications | Portable `GamepadMouseBar.exe` |
| Extra permission | Accessibility; Microphone + Speech Recognition (voice typing; Dictation only for the `system-dictation` opt-out) | SmartScreen / Unblock on first launch; optional SYSTEM input service for UAC prompts |

---

## Requirements

**macOS**

- Apple Silicon (M1 or later), macOS 13 Ventura or later
- Accessibility permission
- For Voice Typing: allow **Microphone** and **Speech Recognition** when asked (the first press asks; the `system-dictation` opt-out needs **System Settings › Keyboard › Dictation** instead)
- For remote dictation to a PC (Edge Relay): **Microphone** and **Speech Recognition** permission
- For Edge Relay: Mac and PC clocks within **±30 s** of each other (both on automatic network time)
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
4. Allow **Accessibility**; the first Voice Typing press asks for **Microphone** and **Speech Recognition**.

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

### macOS voice typing

Voice typing on the Mac desktop uses exactly the pipeline of remote dictation, so it feels the same whether you type on the Mac or, while streaming, on the PC: the controller mic (the DS5Dongle's input-only DualSense device, else the default input) is recognized as Mandarin (zh-CN, Latin words included) with Apple Speech, a two-line live caption of everything said so far shows in the Dynamic Island, and when you release (push-to-talk) or tap again (hands-free) the text is typed **once** into the focused app as Unicode key events (no clipboard, the input source / IME is not involved and never switched). Pauses never end a session or erase earlier speech (Apple's recognizer restarts its transcript after a pause; the app keeps what was said before), dictation longer than a minute rolls over to a fresh recognition task without a gap, and a forgotten session stops after 10 minutes. The controller taps when listening starts, settles when the text is typed, and gives a double settle on an error or cancel. The first press asks for Microphone and Speech Recognition access.

To use Apple's system Dictation instead (the old behaviour: it stops on silence and follows the keyboard input source): `defaults write io.github.jackliu27.GamepadMouseBar voice.localEngine system-dictation` (`speech` or deleting the key goes back). With system Dictation, the first press starts Dictation and the second stops and commits it; GamepadMouseBar prefers **Start Dictation** / **Stop Dictation** in the frontmost app’s Edit menu, then falls back to Done / Return or your system Dictation shortcut (often a double-tap of Control on a Mac mini without an Apple keyboard). It follows the active keyboard input source; the menu bar **Voice Typing Input Source** (default **Follow Current**) can switch to a source such as Pinyin before Dictation and restore the previous one afterwards.

### macOS Microphone & Speech Recognition (remote dictation)

Only used for remote dictation while streaming to a PC. The first time you trigger it, macOS asks for **Speech Recognition** and **Microphone** access for GamepadMouseBar. The prompts appear on the Mac, behind or over the stream, so switch to the Mac once to allow them (or trigger it once and accept). If you denied them, turn them on in **System Settings › Privacy & Security › Microphone** and **› Speech Recognition**; until then the PC HUD shows 请在 Mac 授权麦克风与语音识别. Ad-hoc signed updates can reset these, so re-allow them after an update if the HUD shows the hint again. Recognition runs on-device when macOS offers it for Mandarin (faster, no network round trip) and falls back to Apple's speech server automatically if on-device recognition fails or yields nothing. Nothing is recorded unless you press the trigger, and the mic is released as soon as listening ends.

### Windows SmartScreen

The exe is a normal unsigned desktop build. SmartScreen may warn on first launch. **More info › Run anyway**, or **Unblock** in the file Properties dialog.

### Windows UAC secure desktop (optional)

UAC prompts and the lock screen run on the Winlogon secure desktop, where no normal app can click. The optional **Secure Desktop Input Service** (tray submenu, or `GamepadMouseBar.exe --install-input-service`) is a small SYSTEM service like Sunshine's: Mouse Mode then works on UAC prompts and the lock screen, and stays on the direct fast path everywhere else. Details and the security model: [windows/README.md](windows/README.md#uac-secure-desktop--lock-screen-optional-input-service).

### Edge Relay (Mac → PC while streaming)

Edge Relay is a small signed UDP side channel (port **47891**) from the Mac to the PC while Nightjar / Moonlight is in front on the Mac. It carries what the stream cannot: Edge paddles (`toggle_mode`, voice), Fn + D-pad (`fn_slot`), remote dictation (`type_text`, `voice_status`) and, since v2, a PC health heartbeat and an emergency remote mouse.

**Setup.** Mac: `defaults write io.github.jackliu27.GamepadMouseBar edgeRelay.targetHost 192.168.x.y` (the PC's LAN IP) and `edgeRelay.secret <shared secret>`, then turn on **Edge button relay** in the Control Console (Overview). PC: `config.json` → `"edgeRelay.enabled": true`, `"edgeRelay.secret": "<same secret>"` (port: `edgeRelay.port`, default 47891), and allow GamepadMouseBar for inbound UDP in the Windows firewall. Every packet is canonical JSON + HMAC-SHA256 with the shared secret; the PC accepts only private / link-local sources, and both sides reject replays (strictly increasing sequence per sender) and timestamps more than **±30 s** off — **keep both clocks on automatic network time**. The Mac needs no open port: the PC answers on the Mac's own outgoing UDP flow.

**Heartbeat (v2).** While streaming, the Mac sends a `ping` every 2 s; the PC answers with a signed `pc_status` (usable controllers, Mouse Mode, secure-desktop input service `ok` / `degraded` / `not_installed`, app version, and the last HID open error such as `1167` when no controller is present). The Mac Control Console therefore shows the real state of the last stream — `Connected · PC online · 1 pad · 3 ms`, `PC has no controller! (err=1167)`, `PC not responding` (nothing for 6 s), an older PC app, or a clock-skew hint — instead of "Relaying". If the PC is reachable but reports **0 controllers for more than 3 s of a live stream**, a non-blocking HUD pill says so and tells you the emergency chord; it clears as soon as a controller is back or the stream ends. Nightjar's launcher (lobby) is not a stream: there the PC normally has no virtual controller yet (`hid_err=2`), so no pill is shown, but Fn + L3 still works. The lobby is recognised by window geometry (a Nightjar window covering the whole display = stream); Moonlight and other clients, or a Nightjar `window_mode` that is windowed, always count as a live stream.

**Emergency remote mouse (v2).** When Vibepollo fails to create the virtual DualSense on the PC, you would otherwise have no way to operate the PC from the couch. While streaming, hold **Fn + L3 for 1 s** (either Fn button) to turn the Mac's controller into a remote mouse for the PC; the same chord turns it off. The HUD shows **应急遥控鼠标：开** and the mapping:

| Control | Emergency remote mouse |
| --- | --- |
| Left stick | Move the pointer (relative moves, ~70–100 updates/s) |
| Right stick | Scroll (vertical and horizontal) |
| ✕ / ○ / □ | Left / right / middle button (hold ✕ to drag) |
| △ | Enter |
| D-pad ← / → / ↑ / ↓ | Esc / Tab / Win / Alt+Tab |

Why this chord: Fn + △ ○ ✕ □ / Fn + Create / Fn + Options belong to the Edge firmware, Fn + D-pad is Quick Launch (`fn_slot`), L1 + R1 + L3 + R3 is return-to-desktop (an L1 / R1 / R3 press cancels the chord), and paddles / mic / Create keep their relay jobs (voice still works during the emergency mouse). Fn + D-pad stays Quick Launch while the emergency mouse is on. It only turns on if the PC answers with `pc_status` and reports 0 controllers, and it **turns itself off** the moment the PC reports a controller again (so it never fights the restored virtual DualSense), when the stream leaves the front, or when the relay is turned off. The PC injects these events only while (a) that Mac has an enabled emergency session (keepalive every 0.5 s) **and** (b) the PC has 0 controllers; with a controller present every emergency packet is rejected. Keys are a fixed allowlist (Esc, Enter, Tab, Win, Alt+Tab) — nothing else can be typed — deltas are clamped, every type is rate-limited, and buttons still held are released after 2 s without packets. Injection goes through the same input path as Mouse Mode, so with the optional Secure Desktop Input Service it also clicks UAC prompts.

**Live caption while you speak (v3).** While you hold the paddle and talk, the PC HUD expands into a two-line caption that shows everything said so far (pauses included) as the Mac recognizes it (like Mac dictation or Live Captions), the latest line at the bottom sliding up as you go, earlier text marked with "…". It is a preview only: when you release, the final text is typed **once**, cleanly, exactly as before — nothing is typed-and-backspaced into the PC field, so IMEs, Start / Search suggestions and web inputs are never disturbed. The Mac sends the changed transcript at most ~7 times a second (`voice_status` `partial`, with a `session` id so a late or lost datagram can never bring old text back); it draws no HUD of its own while streaming, so the TV shows one pill, not two. During a long pause the Mac repeats `listening` every 5 s so the PC pill stays up for the whole session (it still disappears within 35 s if the Mac goes away). An older PC simply ignores the caption packets; an older Mac never sends them.

**Dictation acks (v2).** The PC acknowledges every `type_text` chunk (`type_text_ack`); the Mac stops resending a chunk once it is acked, and if a v2 PC never confirms one the Mac HUD says **PC 未确认输入**. An older PC that never acks keeps working as before.

Mixed versions are safe: unknown packet types are ignored on both sides, an older PC answers pings with its old `pong` (the console then says "older PC app"), and an older Mac never pings. The protocol is specified in [`protocol/edge-relay.json`](protocol/edge-relay.json) (constants, messages, HMAC test vectors); the macOS and Windows test suites both load it.

---

## Troubleshooting

| Problem | Fix |
| --- | --- |
| Cursor doesn't move (Mac) | Enable Accessibility. Confirm the menu says Active and a controller is connected. |
| Cursor stopped after a Mac update | Toggle GamepadMouseBar in Accessibility (the signature changed; `install.sh` says so). Run `scripts/setup-local-signing.sh` once so later updates keep the grant. |
| Voice Typing does nothing (Mac) | Allow Microphone and Speech Recognition for GamepadMouseBar (System Settings › Privacy & Security), keep a text field focused, and allow Accessibility. With `voice.localEngine = system-dictation`, turn on Dictation. |
| Voice Typing does nothing (Windows) | Click a text field first, then Mic / Create 2 s / left paddle. Windows Voice Typing must be available (`Win+H`). |
| Cursor can't click / move on a UAC or game-launcher window (Windows) | That window runs as Administrator and Windows blocks input from a non-elevated app (`SendInput` err=5); a HUD notice says so. In the Control Console → Overview → Permissions, use **Restart as administrator**, or turn on **Elevated Startup** (an elevated Task Scheduler logon task that replaces normal startup). For the UAC secure desktop (dimmed screen) and the lock screen, install the optional **Secure Desktop Input Service**. |
| Cursor moves in a Windows game | Auto-pause needs Steam `RunningAppID`, a fullscreen / borderless game, or a `pauseProcesses` entry. Hold **Options** 2 s if you need the mouse inside the game. |
| Mac and PC both grab the pad while streaming | Bring Nightjar, Moonlight, Parsec, or Steam Link to the front on the Mac. Stream passthrough is frontmost-app based. |
| Remote dictation types nothing on the PC | Edge Relay must be enabled on both sides (same secret). On the Mac allow Microphone + Speech Recognition (see above). Click a text field on the PC first. The PC HUD error tells you which part failed; `~/Library/Logs/GamepadMouseBar.log` has `voice relay:` lines. |
| Console says "PC 无响应" / "PC not responding" | Check the PC IP, port 47891 and the shared secret on both sides; allow GamepadMouseBar in the Windows firewall (UDP in). The Mac needs no inbound port: the PC answers on the Mac's own outgoing flow. |
| HUD says the PC lost its controller | Vibepollo's virtual DualSense failed (e.g. `err=1167`). Hold **Fn + L3** for 1 s for the emergency remote mouse, fix it on the PC, then leave and re-enter the stream. |
| HUD says the Mac and PC clocks differ | Edge Relay rejects packets more than ±30 s off. Turn on automatic time on both (Windows: Settings › Time › Sync now; Mac: System Settings › General › Date & Time). |
| Options 2 s does nothing on the Mac during a stream | That is intentional. Leave the stream, then toggle modes. |
| SmartScreen blocks the exe | More info › Run anyway, or Unblock the file. |
| Keyboard covers the text field | Press **R3** to flip it, or drag the top bar. |
| Keyboard got smaller / moved while Start or Search is open (Windows) | Intended: those panels are drawn above every app window, so the keyboard moves into the free space above them and returns when they close. The log has `keyboard: moved out of the way of …` with the panel's position. |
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
protocol/edge-relay.json Shared Edge Relay protocol spec + HMAC test vectors (both test suites load it)
docs/                    Architecture notes, logo and README images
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
