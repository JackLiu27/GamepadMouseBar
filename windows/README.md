# GamepadMouseBar for Windows

Native Windows tray port of GamepadMouseBar. Full docs: [README.md](../README.md) · [简体中文](../README.zh-CN.md).

The published `GamepadMouseBar.exe` is a **self-contained single-file win-x64** build. The target PC does not need the .NET SDK or Desktop Runtime.

## Run

1. Download `GamepadMouseBar.exe` from the [GitHub Releases](https://github.com/JackLiu27/GamepadMouseBar/releases) page, or from the **GamepadMouseBar-win-x64** artifact of the `Build Windows` workflow.
2. If SmartScreen appears, choose **More info › Run anyway**, or right-click the exe › **Properties › Unblock**.
3. Start the exe. A tray icon appears.
4. Connect a DualSense (`VID_054C&PID_0CE6`), DualSense Edge (`VID_054C&PID_0DF2`), or an XInput controller.

Config and logs live in `%APPDATA%\GamepadMouseBar\` (`config.json`, `GamepadMouseBar.log`).

## Build from source (Windows)

```bat
dotnet publish windows\src\GamepadMouseBar\GamepadMouseBar.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o windows\publish
```

## Controller access

DualSense / DualSense Edge are opened **shared** (`FILE_SHARE_READ | FILE_SHARE_WRITE`). The app never takes exclusive HID access and never installs a virtual driver. DualSense haptics use shared output reports and can be turned off from the tray.

XInput is used only when no DualSense HID device is live.

## Cursor

The Windows loop runs at **240 Hz**. Cursor motion uses relative `SendInput` with `MOUSEEVENTF_MOVE_NOCOALESCE`, subpixel accumulation matching macOS, and a temporary 1:1 pointer mapping so Enhance Pointer Precision does not reshape the stick. Response curves: Wide (default), Balanced, Extra Wide, Linear. Tray **Cursor Speed** is 0.5x–2.0x with a 1.1x step; **1.0x** is the locked macOS baseline.

## Auto-pause

1. Steam `HKCU\Software\Valve\Steam\RunningAppID != 0`
2. Fullscreen / borderless-fullscreen games, excluding Desktop, Explorer, the taskbar, supported browsers / video players, common desktop / Electron apps, and any window GamepadMouseBar fullscreened with Options (F11)
3. `pauseProcesses` in `config.json`, plus **Pause** in the tray menu / the Control Console (Create + Options 0.6 s opens the console)

Hold **Options** for 2 s to toggle mouse mode even while a game has auto-paused GamepadMouseBar. Resume from the tray or the Control Console. On pause the app releases mouse buttons and hides the on-screen keyboard.

## Symmetric shortcuts

- **Voice Typing (`Win+H`)**: DualSense Mic button, DualSense Edge left back paddle, or hold **Create** for 2 s
- **Mouse Mode ↔ Gamepad Mode**: DualSense Edge right back paddle, or hold **Options** for 2 s
- **Fn + ↑/↓/←/→**: launch or focus the four apps assigned in the tray
