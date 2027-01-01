# GamepadMouseBar for Windows

Native Windows tray port of GamepadMouseBar. Full docs: [README.md](../README.md) · [简体中文](../README.zh-CN.md).

The published `GamepadMouseBar.exe` is a **self-contained single-file win-x64** build. The target PC does not need the .NET SDK or Desktop Runtime.

## Run

1. Download `GamepadMouseBar.exe` from the [GitHub Releases](https://github.com/JackLiu27/GamepadMouseBar/releases) page, or from the **GamepadMouseBar-win-x64** artifact of the `Build Windows` workflow.
2. If SmartScreen appears, choose **More info › Run anyway**, or right-click the exe › **Properties › Unblock**.
3. Start the exe. A tray icon appears.
4. Connect a DualSense (`VID_054C&PID_0CE6`), DualSense Edge (`VID_054C&PID_0DF2`), or an XInput controller.

Config and logs live in `%APPDATA%\GamepadMouseBar\` (`config.json`, `GamepadMouseBar.log`).
The log is capped at 5 MB: it then moves to `GamepadMouseBar.log.1` (one backup kept).

Only one copy runs. Launching it again never shows a dialog: the running copy shows a brief "already running" notice and the new one exits. An elevated launch (the *Elevated startup* logon task, or *Restart as administrator*) takes over from a non-elevated copy. At every launch, if the elevated logon task is installed, the `HKCU\…\Run\GamepadMouseBar` value is removed and `config.json` is set to elevated startup, so the app can't start twice at logon.

## Build from source (Windows)

```bat
dotnet publish windows\src\GamepadMouseBar\GamepadMouseBar.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o windows\publish
```

## Controller access

DualSense / DualSense Edge are opened **shared** (`FILE_SHARE_READ | FILE_SHARE_WRITE`). The app never takes exclusive HID access and never installs a virtual driver. DualSense haptics use shared output reports and can be turned off from the tray.

XInput is used only when no DualSense HID device is live.

## Cursor

The Windows loop runs at **1000 Hz** (250 Hz while idle). By default (`"cursorInjection": "absolute"`) the cursor is placed on exact pixels with absolute `SendInput` (`MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_MOVE_NOCOALESCE`), so Windows pointer speed and Enhance Pointer Precision never reshape the stick. `"cursorInjection": "relative"` uses relative `SendInput` with `MOUSEEVENTF_MOVE_NOCOALESCE`, subpixel accumulation matching macOS, and a temporary 1:1 pointer mapping instead. Response curves: Wide (default), Balanced, Extra Wide, Linear. Tray **Cursor Speed** is 0.5x–2.0x with a 1.1x step; **1.0x** is the locked macOS baseline.

## Auto-pause

1. Steam `HKCU\Software\Valve\Steam\RunningAppID != 0`
2. Fullscreen / borderless-fullscreen games, excluding Desktop, Explorer, the taskbar, supported browsers / video players, common desktop / Electron apps, and any window GamepadMouseBar fullscreened with Options (F11)
3. `pauseProcesses` in `config.json`, plus **Pause** in the tray menu / the Control Console (Create + Options 0.6 s opens the console)

Hold **Options** for 2 s to toggle mouse mode even while a game has auto-paused GamepadMouseBar. Resume from the tray or the Control Console. On pause the app releases mouse buttons and hides the on-screen keyboard.

## Symmetric shortcuts

- **Voice Typing (`Win+H`)**: DualSense Mic button, DualSense Edge left back paddle, or hold **Create** for 2 s. Stopping sends `Win+H`, waits ~140 ms so the final phrase is committed, then closes the Voice Typing bar with `Esc` **only** if it is still on screen (a visible, non-cloaked TextInputHost.exe window, checked twice ~220 ms apart), the same window still has focus, no input panel was open before you started, and no new session began. If detection fails, no `Esc` is sent.
- **Mouse Mode ↔ Gamepad Mode**: hold the DualSense Edge right back paddle for **0.5 s** (fires once while held; shorter presses are ignored), or hold **Options** for 2 s. A `toggle_mode` relayed from a Mac (Edge Relay) runs immediately, since the Mac already timed the 0.5 s hold. If the right paddle is rebound to another action, that action still fires on press.
- **Fn + ↑/↓/←/→**: launch or focus the four apps assigned in the tray. A running app's window is restored from the taskbar and brought to the front; an app that runs only in the system tray (no visible window) is re-run so a single-instance app shows itself. `shell:` folders such as `shell:MyComputerFolder` (This PC) always open a new File Explorer window; packaged apps (`shell:AppsFolder\Family_id!App`) are matched by package family name. The log says which path ran (`activated`, `relaunched-from-tray`, `launched`).
- **Remote dictation from a Mac** (Edge Relay `type_text` / `voice_status` while streaming): the Mac records the controller mic, recognizes the speech and sends the text; the PC types it into the focused window at the caret with `SendInput` `KEYEVENTF_UNICODE` (one key-down / key-up per UTF-16 code unit, no clipboard, no keyboard layout / IME involved). `\r` is dropped, `\n` / `\t` become a space and other control characters are dropped, so dictation never presses Enter or Tab. The whole string is one local `SendInput` call; on the secure desktop it goes through the input service as ordinary SendInput batches of ≤ 64 records (no service reinstall needed). Each chunk arrives three times (fresh sequence numbers, same `msg_id`) and is typed once. It types in Mouse Mode and Gamepad Mode (you triggered it on purpose). The controller taps when listening starts (VoiceOn), settles when the text is typed (VoiceOff) and settles twice on an error / cancel, through the normal HD haptics / rumble path (the `haptics` setting applies, the HUD setting does not), once per session and state — never for caption updates, keepalives or late packets. The HUD shows 语音聆听中… (up to 35 s after the last update; the Mac re-sends listening every 5 s during pauses, so it lasts the whole session), then — with a level-3 Mac — a two-line live caption of everything said so far (`voice_status` `partial`; updated in place, newest line at the bottom, hidden earlier text marked "…"; late or older-session updates are ignored), 识别中… (the caption dimmed), 已输入 or a short error. The caption is only a preview: the final text is still typed once, on release. A Mac in `win-h` mode still sends `voice_down` / `voice_up`, which open Windows Voice Typing as before.
- **Edge Relay v2 heartbeat**: every verified `ping` from the Mac is answered on the same socket, to the datagram's source, with a signed `pc_status` (`controllers` = usable pads after transport dedup, `mouse_mode`, `service_state` `ok` / `degraded` / `not_installed`, `version`, `hid_err` = last HID open error while no pad is present, `ping_seq`, `remote`). A ping whose timestamp is outside ±30 s still gets a `pc_status` (at most once a second, nothing is executed) so the Mac can show the clock skew. Every received `type_text` copy is acked with `type_text_ack` (`accepted` / `duplicate` / `rejected`); oversize text is rejected before deduplication, and any datagram above 8 KB is dropped before it is parsed.
- **Emergency remote mouse from a Mac** (`remote_mode` / `remote_move` / `remote_click` / `remote_scroll` / `remote_key`, Mac chord **Fn + L3** 1 s while streaming): for the case where Vibepollo could not create the virtual DualSense (`err=1167`) and the PC has no controller. Injected through `InputInjector` (relative moves whatever `cursorInjection` says; the SYSTEM input service covers the UAC secure desktop) only while the sending Mac has an enabled session (`remote_mode` keepalive every 0.5 s, ends after 10 s of silence or `enabled: false`) **and** the PC has 0 controllers; with a controller present every remote packet is rejected and held buttons are released. HMAC, ±30 s timestamp and replay checks as for every relay packet, plus per-type rate limits (move / scroll 250/s, click 50/s, key 10/s, mode 20/s), clamped deltas (±500 px, ±1200 wheel units) and a key allowlist (`escape`, `enter`, `tab`, `win`, `alt_tab` → fixed virtual-key chords; nothing else). Buttons still down are released after 2 s without a packet, when the session ends, on relay restart and on exit. A brief HUD notice shows when a Mac turns it on / off.
- **Fn combos relayed from a Mac** (Edge Relay `fn_slot` while streaming): the stream also delivers the raw D-pad press to the PC's virtual DualSense. To keep it from changing the volume / paging, D-pad actions are suppressed for 300 ms after a `fn_slot` (a direction still held stays suppressed until released), and while the relay is enabled D-pad presses from pads without an Fn button fire ~80 ms late, so a press that arrives just *before* its `fn_slot` is caught too.

## UAC secure desktop & lock screen (optional input service)

A UAC prompt (with the default *PromptOnSecureDesktop = 1*) and the lock screen run on the **Winlogon secure desktop**. No user process can inject input there, elevated or not, so normally Mouse Mode can't click **Yes / No**. The optional **GamepadMouseBar Input Service** (`GamepadMouseBarInputService`) uses the same design as Sunshine / Apollo / Vibepollo: a small SYSTEM service starts a SYSTEM worker in the active console session, and the worker follows the input desktop (`OpenInputDesktop` + `SetThreadDesktop`) before every `SendInput`.

Install / uninstall from the tray (**Secure Desktop Input Service** submenu), the Control Console (**Overview › Permissions**), or a command line. A UAC prompt appears only when you click it:

```bat
GamepadMouseBar.exe --install-input-service     :: copy to %ProgramFiles%\GamepadMouseBar\InputService, register, start (re-run to update)
GamepadMouseBar.exe --uninstall-input-service   :: stop, delete the service, stop the worker, remove the copy
```

- **Zero cost when it isn't needed.** Gamepad Mode and games never touch the pipe. In Mouse Mode the app still calls `SendInput` directly; it switches to the pipe only while the secure desktop is the input desktop (checked every 200 ms off the cursor thread: `OpenInputDesktop` → `ERROR_ACCESS_DENIED`) or right after a local `SendInput` failed (UIPI, an elevated window in front). Without the service installed the app behaves exactly as before.
- **Auto-pause** never triggers on the secure desktop while the service runs (there is no foreground window there), so Mouse Mode keeps working over a game that asked for elevation; controllers, XInput and the Edge relay keep being read. The Control Console and on-screen keyboard close there (they live on the normal desktop and can't be seen). Without the service all of this stays as before.
- **Installed copy.** The service runs `%ProgramFiles%\GamepadMouseBar\InputService\GamepadMouseBar.exe` (administrators-only folder), never the exe you downloaded, so a standard user can't swap the binary a SYSTEM service runs. The app compares builds by content hash (SHA-256 of the exe, or exe + dlls for a dev build; `FileVersion` can't tell two builds apart) and pings the service every 45 s (15 s while it is incompatible or not answering), at start and after resume; a revision-1 service also reports its own build id in the Ping reply. The tray / console show Running (up to date), Updating, Out of date, Incompatible, Running (not responding), Stopped or Not installed. When the app runs **elevated** and the installed service is out of date, it updates it silently in place (stop → back up to `InputService\previous` → copy → start; rolled back if the copy or start fails; at most 3 attempts per build combination with 15 min / 4 h pauses, recorded in `InputService\autosync.json`). It never installs the service and never touches it when not elevated: a standard instance only shows **Out of date**, and **Reinstall / update** stays the manual path. Service logs: `%ProgramFiles%\GamepadMouseBar\InputService\logs\`.
- **Recovery.** Automatic start, restart on failure (5 / 10 / 30 s). The worker is restarted when it exits, when the console session changes (fast user switching, RDP), or when a user logs on; it lives in a kill-on-close job, so it never outlives the service.

### Security model

The pipe `\\.\pipe\GamepadMouseBarInputService` (`PIPE_REJECT_REMOTE_CLIENTS`) has the descriptor
`O:SYG:SYD:P(A;;FA;;;SY)(A;;0x120083;;;BA)(A;;0x120083;;;<session user SID>)S:(ML;;NWNR;;;ME)`:

- Owner SYSTEM. The app refuses a pipe with any other owner, so a process that squats the name while the service is stopped never receives input.
- SYSTEM full control; Administrators and **the interactive user of the worker's session** get read / write data only (`0x120083`: no `FILE_CREATE_PIPE_INSTANCE`, `WRITE_DAC`, `WRITE_OWNER`). The user ACE is what lets a **non-elevated** GamepadMouseBar (standard user, or an admin's filtered token where Administrators is deny-only) connect. Everyone, INTERACTIVE, other users and AppContainers are not listed.
- Mandatory label **Medium, no-write-up / no-read-up**: Low-integrity processes of the same user (sandboxed browser renderers etc.) can't open it.
- The worker also rejects clients from another session, validates every frame (magic, version, sizes, at most 64 events, mouse / keyboard only, known flag bits), and the app opens the pipe at `SECURITY_IDENTIFICATION` only.

What it deliberately does **not** stop: any medium-integrity program running as you could connect and, like this app, click a UAC prompt. That is the same trust as Sunshine / Vibepollo (and Microsoft does not treat UAC as a security boundary), but if you rely on UAC prompts as a barrier against your own processes, don't install the service.

