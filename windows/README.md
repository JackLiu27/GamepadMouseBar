# GamepadMouseBar for Windows

Native Windows 11 tray port of GamepadMouseBar v1.2.0. The published `GamepadMouseBar.exe` is a **self-contained single-file win-x64** build: the target PC does not need the .NET SDK or Desktop Runtime.

## Run

1. Download `GamepadMouseBar.exe` from the GitHub Actions artifact **GamepadMouseBar-win-x64** (workflow `Build Windows`).
2. Start the exe. A tray icon appears.
3. Connect a DualSense (`VID_054C&PID_0CE6`), DualSense Edge (`VID_054C&PID_0DF2`), or an XInput controller.

Config and logs live in `%APPDATA%\GamepadMouseBar\` (`config.json`, `GamepadMouseBar.log`).

## Build from source (Windows)

```bat
dotnet publish windows\src\GamepadMouseBar\GamepadMouseBar.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o windows\publish
```

The macOS Swift sources in `Sources/` are unchanged.

## Controller access

DualSense / DualSense Edge are opened **shared** (`FILE_SHARE_READ | FILE_SHARE_WRITE`). The app never takes exclusive HID access, never installs a virtual driver, and never writes haptic / adaptive-trigger output reports.

XInput is used only when no DualSense HID device is live.

## Auto-pause

1. Steam `HKCU\Software\Valve\Steam\RunningAppID != 0`
2. Fullscreen / borderless-fullscreen games, excluding Desktop, Explorer, the taskbar, and supported browsers / video players
3. `pauseProcesses` in `config.json`, plus hold **Create + Options** for 0.6 s

Hold Create+Options again to resume. On pause the app releases mouse buttons and hides the on-screen keyboard.
