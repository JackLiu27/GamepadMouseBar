# GamepadMouseBar v3 architecture: DS5Dongle first, graceful fallback

Both apps (macOS `Sources/`, Windows `windows/src/`) use the same layers and the same rules. The rules are
pure logic with unit tests on both platforms (`scripts/test-macos.sh`, `windows/tests`); CI runs both suites on
every push / PR (`.github/workflows/build-macos.yml` runs `scripts/test-macos.sh` and `scripts/test-signing.sh`
before packaging, `build-windows.yml` runs `dotnet test`). The Edge Relay protocol is specified once in
`protocol/edge-relay.json`, which both suites load.

```
Transport ─▶ Identity & dedup ─▶ Capabilities ─▶ Normalized input + Seats ─▶ Intents ─▶ Outputs
```

| Layer | macOS | Windows |
|---|---|---|
| Transport | `hidtouch.swift` (IOKit HID, shared, never seized), GameController | `DualSenseHidReader` / `HidLink` (shared handles), `XInputReader` |
| Transport classification | `TransportClassifier` in `padmodel.swift` | `TransportClassifier` in `Core/PadModel.cs` |
| Identity & dedup | `IdentityResolver`, `SourceDedup` (`padmodel.swift`), glue in `padregistry.swift` | same names in `Core/PadModel.cs`, glue in `Engine.ResolvePadModel` |
| Capabilities | `PadCapabilities.derive` | `PadCapabilities.Derive` |
| Normalized input + seats | GC + HID masks, `FnGuard`, `SeatManager` | `PadSnapshot`, `FnGuard`, `ControllerMouseModes` |
| Intents | `FeedbackIntent`, mouse / key actions | same |
| Outputs | `FeedbackRouting` → `ControllerAudioManager` (HD haptics) / HID rumble / CoreHaptics; CGEvent | `FeedbackRouting` → `ControllerAudioWindows` (WASAPI) / HID rumble; SendInput |

## Transport

`dongleUSB`, `usb`, `bluetooth`, `streamVirtual`, `xinput`, and on macOS `gameController` (Xbox, Joy-Con).
A DS5Dongle and a plain wired DualSense have the same capabilities. Both are **wired-class**, and the UI labels
them "有线 / DS5Dongle" ("Wired / DS5Dongle"). A dongle is only told apart by product / manufacturer strings
(`TransportClassifier.dongleMarkers`). Each detection is logged with its confidence (`(inferred)` when there
was no hard signal), for example `hid touch: DualSense attached (USB, …, class=usb)` and
`hid: attached … transport=Usb`.

Windows paths: the Bluetooth HID service GUID means `bluetooth`, a USB composite function (`&mi_`) means `usb`,
and a path with neither is treated as the streamed virtual pad (inferred).

## Identity and dedup

- **Key priority:** MAC > serial > model.
  - On Bluetooth, the HID serial is the MAC.
  - On USB / DS5Dongle, the MAC comes from DualSense feature report `0x09` (pairing info, bytes 1–6, least
    significant byte first). It is read once on the shared handle, and never on Bluetooth.
- **Same key, same seat:** the same controller on Bluetooth and on the dongle gets the same key, so
  `SeatManager` / `ControllerMouseModes` keep its 1P/2P seat and mouse-mode flag (30 s reconnect grace,
  milestone 1).
- **Fallback when no MAC is available:** a pad without a hard identity inherits the key of the one controller of
  the same family that left within 30 s. This only happens when exactly one such controller left and no other
  unidentified pad of that family is connected. Otherwise it gets a `model:` key, and the seat rules from
  milestone 1 apply. Inheritance is logged (`identity: … inherited …`).
- **One controller on two transports at once:** only the best transport is used (wired-class > Bluetooth >
  stream > XInput). The other source is a "shadow": it gets no seat and no input.
- **A controller leaves:** held mouse buttons, touchpad state, push-to-talk dictation and Create holds are
  released, so nothing sticks during a switch.

## Capabilities

Every capability is `confirmed`, `inferred` (assumed) or `unavailable(reason)`. The list: buttons, touchpad,
Edge paddles & Fn, mic button, HD haptics (4-channel audio), built-in mic, battery, HID rumble, CoreHaptics
(macOS GameController pads). Observations can only upgrade a capability. For example:

- Edge bits seen on a "plain" DualSense make it an Edge.
- An audio endpoint seen for a streamed pad turns HD haptics into `inferred`.

Nothing is hard-coded as impossible for streaming: the stream case is one observation away from lighting up
once it can be tested live.

The menu bar (macOS) and the tray (Windows) list each controller under **Controllers & Capabilities / 手柄与能力**.
Unavailable features stay visible with the reason. On Bluetooth or a stream, for instance, HD haptics shows
"需要 DS5Dongle 或 USB 有线连接" ("Requires DS5Dongle or a wired USB connection").

## Feedback

Business code emits intents: `play(kind, pad:)` / `Feedback(intent, pads)`. `FeedbackRouting` picks the
renderer for each pad:

1. **HD haptics.** Used when the pad's own controller audio device is paired and has at least 4 output
   channels. A damped-spring pulse `A·e^(−t/τ)·sin(2πft)` of at most 60 ms (with a 45 ms rebound for
   "mouse on") is written to **channels 3/4 only**. Channels 1/2, the speaker / headset, stay silent.
   - On macOS this goes through an AUHAL unit bound explicitly to that device
     (`kAudioOutputUnitProperty_CurrentDevice`).
   - On Windows it goes through a WASAPI shared-mode stream on that endpoint.
   - A new pulse replaces the old one (latest wins).
2. **HID rumble.** Per pad, coalesced (milestone 1).
3. **CoreHaptics.** macOS GameController pads with haptics.
4. **None.**

**macOS stream passthrough.** When a stream client (Nightjar etc.) comes to the front, or is already
frontmost at launch, the stream needs exclusive use of the controller's USB audio device for controller
audio / HD haptics. `ControllerAudioManager.setStreamPassthrough(true)` stops and disposes every AUHAL
unit right away instead of waiting for the 2 s idle stop. It also cancels delayed audio-haptics
re-asserts (for example the ones scheduled when Dictation ends) and refuses to open the output, touch
its levels or send the mode HID report until the stream leaves the front. `FeedbackManager` stops its
CoreHaptics engines at once and HID rumble is suspended. When passthrough ends, `.passthroughEnded`
re-asserts the mode and the next pulse reopens the output. The suspension and cancellation rules live
in `HapticsPassthroughGate`, a generation counter.

## Audio routing

- **Defaults are never hijacked:** the system default output / input is never chosen by GamepadMouseBar.
- **macOS route guard:** if macOS makes a just-plugged controller audio device (DS5Dongle / wired DualSense)
  the default output or input within 5 s of it appearing, `AudioRouteGuard` restores the previous TV /
  AirPods default. A choice the user makes later is respected. This is on by default (`audio.keepDefaults`,
  menu toggle).
- **Recording only for remote dictation:** local Dictation (macOS) / Voice Typing (Win+H) stays with the OS and
  GamepadMouseBar opens no input stream for it. The one exception is the Mac speech relay below: while a stream
  client is in front and the user presses a voice trigger, the Mac records the controller mic (input only, released
  when listening ends) to recognize speech for the PC.
- **Using the controller mic:** neither OS has a public API to pick the dictation microphone without changing
  the system default input. The menu therefore links to the right settings page: macOS Keyboard › Dictation ›
  Microphone source, or Windows Sound settings.

## Live hardware checklist (Pico 2 W + awalol/DS5Dongle)

Check each item in the logs (`~/Library/Logs/GamepadMouseBar.log`, `%APPDATA%\GamepadMouseBar\GamepadMouseBar.log`).

- [ ] **USB identity:** VID/PID, product and manufacturer strings. Add dongle markers to `TransportClassifier`.
- [ ] **MAC:** feature report `0x09` returns the MAC through the dongle, and the Bluetooth HID serial is the same
      MAC. Look for `identity: … switched bluetooth -> usb`.
- [ ] **Audio device:**
  - It shows up as 4 output channels, and its CoreAudio UID contains the HID location id (pairing by location).
  - Windows: the endpoint friendly name matches `ControllerAudio.nameMarkers`.
  - Haptics are really on channels 3/4, and pulse strength / feel is right; tune `HapticWaveform.spec`.
- [ ] **Auto-switch:** whether macOS switches the default output / input on plug-in, and the guard restores it.
- [ ] **Edge extras over USB:** Edge paddles / Fn bits over the dongle's USB report (`capabilities … +Back paddles & Fn`).
- [ ] **Mic:** the built-in mic is listed as an input device, and Dictation can use it when selected.
- [ ] **Streaming:** the Vibepollo virtual pad path / product string (stream markers), its PID (0CE6 / 0DF2), and
      whether any audio endpoint or haptics reaches the PC through Nightjar.

## Cursor parity (Windows matches the Mac 1.0x baseline)

- **Speed:** the Mac moves 1850 pt/s on a 4K TV used as "looks like 1920 x 1080", which is 0.9635 screen
  widths per second. Windows uses `scale = physical width / 1920` on every display, so DPI scaling (125 %, 175 %,
  200 %) never changes speed. The physical width comes from the display mode (`EnumDisplaySettings`), so it is
  right even if the process were DPI-virtualized. The log line `display: … awareness=2 …` shows what was used.
- **Positioning:** absolute, on exact pixels of the virtual desktop (`MOUSEEVENTF_ABSOLUTE | VIRTUALDESK |
  MOVE_NOCOALESCE`), like macOS CGEvent. Windows pointer speed / Enhance Pointer Precision cannot change the
  feel, and the Mouse control panel is no longer touched. `"cursorInjection": "relative"` restores the old
  relative path, which pins the pointer to 1:1 while active.
- **Smoothing:** same 7 ms stick filter as the Mac for local pads (reports every 8 ms or less). A pad streamed
  over the LAN (Nightjar -> Vibepollo) whose reports arrive further apart gets a gently longer constant: half the
  extra gap, capped at 16 ms. The log line `stick reports: … ms, smoothing tau=…` shows it. The loop stays at
  1000 Hz, which already gives even per-frame steps on a 144 Hz display.

## Control Console (控制台)

- **Menu bar / tray:** one status line, **打开控制台 / Open Control Console** (⌘, on the Mac, double-click on the
  Windows tray icon), **暂停 / 恢复**, **退出**. Every other setting lives in the console.
- **Tabs:** 概览 Overview, 指针 Pointer, 语音 Voice, 快捷启动 Quick Launch, 反馈 Feedback, 按键与帮助 Keys & Help.
  - **Overview:** one card per controller with its seat, connection, battery and capability tags, plus a per-pad
    mouse-mode toggle. Also the DS5Dongle card, Pause all, and on the Mac the accessibility warning with "打开设置".
  - **Pointer:** 1.0× Mac baseline, the 1.1× step, and the response curve shown locked ("与 Mac 一致 · 已锁定").
  - **Quick Launch:** a cross layout for Fn + ↑↓←→. Choosing a slot opens an app picker you can drive with the
    controller.
  - **Unavailable features stay visible:** features that need DS5Dongle / wired USB are disabled with the reason.
    When the controller arrives as a standard DualSense 0x0CE6 over a stream, Fn / back paddles carry the
    `edgeNotForwarded` explanation.
- **Controller navigation** (shared `ConsoleController`, tested on both platforms):
  - **Create + Options held 0.6 s** on any pad toggles the console. It never takes focus from the frontmost app:
    non-activating `NSPanel` on the Mac, `WS_EX_NOACTIVATE` WPF window on Windows.
  - **D-pad / left stick** moves focus; **✕** confirms; **○** goes back (closes the picker, then the console);
    **L1 / R1** switch tabs; **right stick** scrolls; **Options** closes.
  - **Permissions:** 2P can only change its own controller; global settings need 1P (or the mouse on the
    computer itself).
  - **While open:** no cursor, clicks or shortcuts. On close every held button is re-synced, so nothing fires.
  - **Auto-hide:** the console hides when the Nightjar stream (Mac) or a game (Windows) comes to the front.
- **Pause on Windows:** Create + Options used to toggle pause. Pause is now on the console's first card, in the
  tray menu, and on any paddle / Fn binding set to "Toggle Pause / Resume" (Keys & Help), so it still works
  without the console.
- **Look:** dark obsidian glass with 10-foot type (title 40 / tabs 26 / body 24 / captions ≥ 20, in points / DIPs).
  At most 2 columns of cards, no horizontal scrolling. macOS uses SwiftUI; Windows uses WPF on .NET 8 next to
  the WinForms tray, built in code without XAML.

## Unified settings schema 3

| Key | Default | macOS v2 key (migrated) | Windows v2 key (migrated) |
|---|---|---|---|
| `schemaVersion` | 3 | — | `configVersion` (dropped) |
| `cursorSpeedMultiplier` | 1.0 | same | same |
| `responseCurve` | `wide` (locked in the console) | same | same |
| `touchpadSensitivity` | `fine` | `touchpadSensitivityPreset` | same |
| `feedback.haptics` / `feedback.sounds` | on / on | same | `haptics` / `uiSounds` |
| `hud.enabled` | on | new | new |
| `voice.trigger` | `mic_or_create_long` | — | `voiceTypingTrigger` |
| `voice.inputSource` | follow current | `dictationInputSourceID` | — |
| `fnShortcuts` `{up,down,left,right}` | empty | `fnShortcut.<slot>` | same |
| `bindings.leftPaddle/rightPaddle/fnL/fnR/l3/r3` | voice / mode / none / none / none / none | — | `edgeLeftPaddle`, … `r3` |

Right Back Paddle bound to `toggle_mode` / `toggle_pause` must be held 0.5 s (`HoldGesture`, `PaddleHold` in
`Sources/paddlehold.swift` and `GamepadMouseBar.Core/HoldGesture.cs`): it fires once while held and ignores shorter
presses. Other bindings fire on press. In stream passthrough the Mac times the hold and sends `toggle_mode` over Edge
Relay; the PC runs it immediately. Windows Voice Typing stop/dismiss is `VoiceTypingStopper` (`Core/VoiceTyping.cs`):
Win + H, ~140 ms commit, then Esc only if a non-cloaked TextInputHost.exe window is still visible on two looks, focus
has not moved, and no new session started. Detection failure means no Esc.
| `audio.keepDefaults` | on | same | — |
| `cursorInjection` | `absolute` | — | new |

How migration works on each platform:

- **macOS** (`SettingsSchema.migrate`) runs before any setting is read. It copies v2 keys to the new names, keeps
  the old keys so a downgrade still works, and a value already under a new key always wins.
- **Windows** (`ConfigMigration.Upgrade`) rewrites the JSON object in place before deserializing. The v2
  FnL / FnR factory defaults become `none`, unless a milestone build had already written `configVersion` 3. The
  file is then saved atomically (temp file + replace + `.bak`).

## Mac speech relay (Edge Relay `type_text` / `voice_status`) and Mac voice typing

Vibepollo does not forward the controller mic to the PC, so in stream passthrough the Mac does the dictation. The
same pipeline also serves voice typing on the Mac desktop (`VoiceLocalEngine.speech`, default; `voice.localEngine =
system-dictation` keeps Apple's system Dictation, `dictation.swift`), so local and remote voice input behave the
same: same recognizer, pause-proof accumulation, seamless rollover, no silence stop, 10-minute cap, live caption
(Mac Dynamic Island locally, the PC HUD while streaming) and the same start / done / error haptics (Mac haptics
locally, PC haptics while streaming: the stream owns the controller).

- **Triggers** (`VoiceRelayMachine`, `Sources/voicerelaylogic.swift`, pure + unit tested; one instance for the stream,
  one for the desktop): Left Back Paddle and mic button use the hybrid (hold ≥ 0.35 s = push-to-talk, tap = toggle),
  Create held 2 s toggles (short Create and Fn / Options + Create do nothing; on the desktop the short press stays
  ⌘W and the hold calls `toggle`). **The user ends a session:** PTT release, the second tap, or the context ending
  (stream passthrough left / a stream came to the front / Mouse Mode or Accessibility lost: cancel, nothing typed);
  the only automatic end is the forgotten-mic cap (`maxDuration`, 600 s). There is no silence or initial-silence
  stop (PR #24: it cut people off while they were thinking). Buttons already held when the context begins are
  spent. Default mode `remote-dictation` never sends `voice_down` / `voice_up`; `edgeRelay.voiceMode = win-h`
  restores them (Windows Voice Typing, with its own silence behaviour and the PC's 60 s `voice_down` safety).
- **Pause-proof transcript** (`VoiceTranscriptAccumulator`, `Sources/voicetranscript.swift`, pure + unit tested):
  SFSpeechRecognizer can restart `bestTranscription` after a ~1.5–3 s pause, reporting only the words said after it;
  the old code overwrote its latest partial with that, erasing everything before the pause (caption and typed
  text). Each recognition task is a generation with committed segments + the active one. A new result commits the
  active segment first when it is empty (dropped at the reset), when its segment timestamps start at / after the old
  end (timed results only; partials often report 0), when after a pause (≥ 1 s without the words changing) it is not
  a small edit of the old text (prefix edit distance > max(1, 34 %): a late homophone fix or an earlier word revised
  while new words are appended is still a revision; "第一句话" -> "第二句" is not), or, without a pause, when a long
  transcript (≥ 8 chars) shrinks to half or less. Otherwise it is a revision (quick rewrites of a short phrase,
  LCS ≥ 50 %). Punctuation-only revisions do not reset the pause clock. Segments are joined without spaces around
  CJK and with one space between Latin words; an overlap repeated at a boundary (≥ 2 CJK characters or whole Latin
  words) appears once. The caption and the typed text are the accumulated text.
- **Seamless rollover** (`VoiceRolloverPolicy`, `VoiceTaskGenerations`, `VoiceTaskFailureBudget`; spec
  `voice_rollover`): the engine and tap run for the whole session; at the first quiet moment (0.8 s) after 45 s, at
  the latest at 50 s (Apple ends a task at ~60 s), a new request + task takes over: `TapSink.replace` swaps the
  request under the same lock the tap thread appends under, so every buffer goes to exactly one request (no audio
  lost or recognized twice) and the old request can get `endAudio` at once; the old task drains ≤ 1.5 s for its
  final result, then is cancelled (its latest partial is kept). A task that ends by itself while the user is still
  talking (isFinal, 1110 "No speech detected" in a long pause, task limit, network) is replaced at once; only 5
  tasks in a row that die < 2 s after starting without text end the session (error hint). Callbacks of a superseded
  generation that is not draining are ignored. An on-device task that dies of a real error continues on the server;
  1110 "No speech detected" (a silent pause) never counts as an on-device failure. The last error code is per task.
- **Keepalive** (`VoiceRelayKeepalive`): the PC pill hides 35 s after its last update (for a Mac that vanishes), and
  a session can now last minutes with long pauses, so while listening the Mac re-sends `voice_status listening`
  (same session, once, untracked) whenever nothing was sent for 5 s. The PC tracker keeps the caption and renews the
  hold; it ignores a `listening` of a session that is already processing / done (never brings the pill back).
- **Capture** (`VoiceRelayController`, `Sources/voicerelay.swift`): AVAudioEngine input node only (outputNode /
  mainMixerNode are never touched, nothing is connected, no explicit `prepare()`), bound with
  `kAudioOutputUnitProperty_CurrentDevice` to the input-only "DualSense" device, else the default input, never a
  combined controller in/out device (`VoiceRelayDeviceChoice`). The controller's 4-channel output (PC HD haptics via
  Nightjar) is never opened, and `ControllerAudioManager`'s passthrough gate is unchanged. The engine stops and the
  tap is removed as soon as the session ends (never for a rollover).
- **Tap format** (`VoiceRelayTapFormat`): after the re-bind the input node's client format can still be the previous
  default device's (crash 2026-12-31: tap at 44.1 kHz on a 48 kHz DualSense -> uncaught "Failed to create tap due to
  format mismatch"). The tap is installed only once the AUHAL device side, `inputFormat(forBus: 0)` (hardware) and
  `outputFormat(forBus: 0)` (client) agree, re-checked every 50 ms for ≤ 0.3 s; if they never agree the tap uses the
  hardware format. 0 ch / 0 Hz / absurd formats are never tapped.
- **NSException firewall** (`Sources/objc/GMBAudioGuard.m`, via `GamepadMouseBar-Bridging-Header.h`): installTap,
  removeTap, `start` and `stop` run inside `@try/@catch`; an exception is logged (name + reason), the session is torn
  down and the PC gets `voice_status error` (`VoiceRelayAudioFault`), while mouse / controller / haptics keep running.
  A last-resort `NSSetUncaughtExceptionHandler` writes any other uncaught exception's reason + stack to the log.
- **Recognition:** `SFSpeechRecognizer` zh-CN (fallback `Locale.current`), partial results, `addsPunctuation`.
  On-device when `supportsOnDeviceRecognition` (`VoiceRelayRecognitionPolicy`): an on-device task that errors
  while still listening with nothing recognized is replaced by a server task on the same tap; an on-device session
  that ends without text although sound was captured sends the next sessions to the server (30 min, then for the
  rest of the run). After `endAudio` it waits ≤ 1.5 s for the final results (current and draining tasks), else uses
  the accumulated partials. Permissions are requested on first use; failures go to the PC as `voice_status error` with a Chinese hint.
  Everything runs on its own queue; the 144 Hz tick only posts.
- **Wire** (`EdgeRelaySpeech`, `EdgeRelayCodec`; Windows `EdgeRelay.cs`): `type_text {text, msg_id}` ≤ 900 UTF-8
  bytes per chunk (split on Character boundaries, chunk ids `<id>-<i>`), each chunk sent 3× 40 ms apart, each copy
  a new packet (new `seq`, fresh `ts`, same `msg_id`) because the replay window needs a strictly increasing `seq`;
  all copies of chunk i go before chunk i + 1. `voice_status {state: listening|partial|processing|done|error,
  preview?, reason?, session?}` (preview / reason ≤ 120 chars; partial ≤ 1200 bytes, see Live caption). Canonical JSON keys stay in byte order (`msg_id preview reason sender seq slot state text
  ts type v`; v2 adds level-2 keys, full order in `protocol/edge-relay.json`); strings escape `\" \\ \n \r \t` and any other control character below U+0020 as `\u00xx`, so
  legacy packets are byte-identical. Old receivers drop the new types as "failed to decode". Cross-platform vectors:
  `EdgeRelaySpeechTestVector` on both sides.
- **PC:** `EdgeRelayMsgIdDedup` (last 64 sender + msg_id) types each chunk once, on the key worker in FIFO order, via
  `InputInjector.TypeUnicodeText` (`UnicodeTextInput`: sanitize, `KEYEVENTF_UNICODE` down / up per UTF-16 unit, one
  local `SendInput` for the whole string, service batches ≤ 64 records that never split a surrogate pair, same
  routing / no-double-inject rules as `Send`). `VoiceRelayHud` maps the status to `ToastForm.ShowVoiceStatus`.
- **PC haptics for remote dictation** (`RemoteVoiceHaptics`, `HapticPulseSchedule`, `Core/RemoteVoiceHaptics.cs`):
  the Mac leaves the pad alone while streaming, so the PC taps: `listening` -> VoiceOn, `done` -> VoiceOff, `error`
  (failure or cancel) -> VoiceOff twice 0.12 s apart; never on `partial` / `processing` / keepalives, at most one
  start and one end per (sender, session), nothing for an older session or after the end (same session rules as
  `VoicePreviewTracker`). Through `Engine.Feedback` (HD audio haptics when ready, else rumble; `haptics` setting
  respected), independent of the HUD setting. The table is `voice_haptics` in the spec; the Mac plays the same one
  for desktop voice typing (`FeedbackManager.playVoiceCue`), the Windows and Mac tests both check it.
- **Mac desktop output** (`voicerelayapp.swift`): the accumulated text is typed into the focused app as Unicode
  key events (`VoiceTypedText`: same sanitizing as the PC, ≤ 20 UTF-16 units per event, never splitting a
  Character), on `keyInjectionQueue`; the caption is `DynamicIslandToast.showVoiceStatus` (`VoiceIslandHud`, same
  texts as the PC pill, updated in place, listening held 35 s and renewed every 5 s like the PC pill). zh-CN as for the relay (the input
  source does not matter: the IME is bypassed and never switched).
- **Live caption (protocol level 3).** While listening, each new partial transcript goes through
  `VoiceRelayPreviewThrottle` (`voicerelaylogic.swift`): first update at once, then at most one per 0.15 s and only
  when the text changed; a change inside the interval is held and sent when the interval ends (the 144 Hz tick
  polls), replaced by any newer one; `stop()` at finish / cancel / end, so nothing follows `processing`. The packet is
  `voice_status {state: partial, preview: <whole transcript so far>, session}`; `EdgeRelaySpeech.livePreview` makes
  it one line and keeps at most 1200 UTF-8 bytes (about a minute of speech; longer text keeps its tail, cut on a
  Character boundary at multiples of 32 Characters so the PC wrap rarely re-flows). Every voice_status of a session
  carries `session` (`voiceRelaySessionID`). Sent once per update (no copies). The Mac draws no HUD in passthrough,
  so the PC pill seen through the stream is the only one.
  PC: `VoicePreviewTracker` (`RemoteDictation.cs`, cursor thread, arrival order) ignores older sessions, starts a
  newer one even if its `listening` was lost (new sender id = new Mac run), never shows a partial after
  processing / done / error, and keeps the old behaviour for a session-less (older) Mac. `ToastForm` morphs the
  island in place (no re-fade) into a fixed-size two-line caption: `CaptionLayout.Wrap` breaks greedily from the
  start (CJK anywhere, Latin at spaces, closing punctuation hangs), so appended words never re-flow earlier lines;
  when a third line starts the text slides up one line in 160 ms and a hanging "…" marks hidden lines; processing
  dims it, done / error morph back to the classic pill. The receiver logs the first partial of a session and the
  count, never the text.
  Why not stream into the PC text field (type + backspace to rewrite): the recognizer revises earlier words, and
  synthetic backspaces fight IME composition, Start / Search and browser autocomplete, and the undo history; a
  preview plus one clean `type_text` keeps "typed exactly once" and all of the ack / dedup guarantees. No
  incremental commit either: SFSpeech partials carry no stability flag before `isFinal`, and the recognizer revises
  words until then; a 10-minute session is still one `type_text` (chunked at 900 bytes, in order).

## Edge Relay v2 (heartbeat, acks, emergency remote mouse)

Spec: `protocol/edge-relay.json` (constants, message table, decode cases, HMAC vectors; regenerate the vectors with
`python3 protocol/generate-vectors.py`, CI checks they are current). Wire format unchanged (`v: 1`, canonical JSON +
HMAC); level-2 types are new message types, so level-1 peers drop them as unknown and keep working.

- **Reply path:** the Mac reads replies on its existing `NWConnection` (connected UDP: only the configured PC
  host:port), the PC replies with `udp.Send(…, remote)` on its bound socket. No new port, NAT / firewall friendly.
  Replies are HMAC-verified, decoded, and pass a replay window keyed by the PC's per-run sender id
  (`<MachineName>#<random>`); the legacy `pong` (seq 0) is used for reachability only.
- **Heartbeat** (`EdgeRelayHeartbeat`, `EdgeRelayPeerHealth`, `Sources/edgerelayv2.swift`): `ping` every 2 s only in
  stream passthrough with a valid config; states idle / waiting / online / online (legacy) / clock skew / no
  response (6 s); `controllersLost` after > 3 s of `controllers == 0`; RTT from the echoed `ping_seq`
  (`EdgeRelayPingClock`, on the relay queue). The main thread only reads the health struct; packets are built,
  signed and parsed on the relay queue.
- **HUD** (`EdgeRelayAlertPolicy`, `edgerelayapp.swift`): one persistent pill owned by the relay (emergency on >
  PC lost its controller > clock skew), cleared only if it is the relay's own text; transient notices are rate
  limited. Non-activating panel, never steals focus. "PC lost its controller" additionally needs > 3 s of a
  live stream (`StreamScreenTracker.streamSince`): Nightjar's lobby has 0 controllers by design. `StreamScreenProbe`
  (`contextprobe.swift`, own queue, 0.5 s) reads the window list; `StreamScreenClassifier` (pure) says stream when a
  layer-0 Nightjar window covers a display, lobby when only smaller ones are on screen (1920x30 strips ignored,
  titles never decisive). Unknown readings keep the last state 5 s, then fall back to stream; Moonlight / other
  clients and a windowed Nightjar `window_mode` always count as a stream. The chord itself is never gated.
- **type_text_ack** (`EdgeRelayTextAckTracker`): remaining copies of an acked chunk are skipped; an unacked chunk is
  reported only once a `pc_status` proved the PC speaks level 2.
- **Emergency remote mouse:** Mac `EmergencyChord` (Fn + L3 held 1 s; L1 / R1 / R3 block it) and
  `EmergencyRemoteMouse` (left stick pointer via the Wide curve at up to 1600 px/s × Cursor Speed, coalesced to
  ≤ 100 packets/s; right stick wheel; ✕ ○ □ buttons; △ ← → ↑ ↓ allowlisted keys; Fn owns face buttons / D-pad; the
  keepalive every 0.5 s re-asserts the mode and every button state). PC `EmergencyInputGate` + `EdgeRelayRateLimiter`
  (`Core/EdgeRelayV2.cs`): session per sender, 0 controllers required, idempotent buttons, 2 s button release,
  10 s session timeout, release on controller return / relay restart / tick-failure reset / exit; injected via
  `InputInjector` (secure desktop through the SYSTEM service).

## On-screen keyboard vs. Windows 11 shell flyouts

Start (StartMenuExperienceHost), Search (SearchHost), notification center / quick settings (ShellExperienceHost,
ShellHost on 24H2+) are drawn in immersive Z-order bands above every `WS_EX_TOPMOST` window. Only a `uiAccess`
process (trusted signature + secure install location) or the undocumented band APIs (`CreateWindowInBand` /
`SetWindowBand`, which additionally require Microsoft-signed callers) can be drawn above them; an unsigned per-user
install can do neither, and the undocumented route is neither stable nor safe. So the keyboard avoids them instead:

- **Detection** (`ShellFlyoutProbe`, `windows/src/GamepadMouseBar/ShellFlyouts.cs`, UI thread, only while the
  keyboard is visible, every 200 ms; decisions in `Core/ShellFlyoutDetection.cs`, pure + unit tested): `EnumWindows`
  over the windows of the host processes and the input hosts (pid set refreshed every 3 s), plus the foreground
  window if it belongs to a host (Start is reported not to register its window with the window manager on recent
  builds). Bounds: `DWMWA_EXTENDED_FRAME_BOUNDS` (physical px, matches the per-monitor-V2 coordinates of the app;
  `GetWindowRect` if the thread were not PMv2). `ShellFlyoutClassifier.Classify`: input hosts (TextInputHost: IME
  candidates, touch keyboard, emoji) are never flyouts; not visible / iconic / cloak query failed / cloaked (closed
  Start / Search) / < 48 px (× DPI) / off the monitor are rejected with the reason; a window covering ≥ 97 % of
  the monitor or ≥ 75 % of the work area is a **frame**, anything else a **panel** (its rectangle is the obstacle).
  Read-only: nothing is activated, focused or dismissed.
- **Why PR #23 never fired on build 26300 (4K, 200 %):** the Start / Search hosts own no window while closed and
  create a transparent CoreWindow over the monitor (or the work area, 95.6 % of it) when opened; the visible panel
  is drawn inside it. The old policy discarded any window covering ≥ 97 % of the monitor (so a monitor-sized frame
  was never an obstacle, and a work-area-sized one would have been taken as a panel covering everything), and only
  Moved / Reflowed was logged, so the log could not tell "nothing found" from "everything rejected".
- **Frames** (`ShellFlyoutResolver.Resolve`) count only while their process owns the foreground window (Start,
  Search, notification center and quick settings take the foreground when they open and close when they lose it),
  so an idle transparent host never moves the keyboard. The panel inside comes from UI Automation
  (`ShellPanelAutomation`: its own MTA thread, latest request wins, cached per hwnd, refreshed every 0.5 s while
  shown, a lookup stuck > 3 s counts as failed; raw-view walk ≤ 5 levels / 160 elements, offscreen elements skipped,
  `ShellPanelLocator.ChoosePanel` takes the largest element ≥ 160 DIP per side that is not itself frame-sized).
  Until it answers, or if it fails, Start / Search get `ShellPanelEstimate.StartPanel`: 720 × 760 DIP (measured
  panels are 642 × 726 and ~660 × 720), 12 DIP above the taskbar edge, centered or left-aligned like the taskbar
  (`TaskbarAl`), clamped to the work area. Other hosts' frames without a panel are rejected.
- **Diagnostics** (`ShellFlyoutDiagnostics`, `ShellFlyoutLogGate`): one line when the keyboard is shown
  (`keyboard: flyout scan at show: …`) and whenever the detected / rejected set changes, at most once a second, the
  latest state always logged (`keyboard: flyout scan changed: …`): per window process, class, title, bounds,
  visible, cloak, foreground and the verdict (panel / frame + panel source / rejected + reason). UI Automation
  lookups log their result and duration (rate-limited).
- **Placement** (`KeyboardPlacement.Decide`, `Core/KeyboardPlacement.cs`, pure): home (auto bottom / top center, R3
  flip, or the user's drop spot) unless a flyout overlaps it; else the largest scale (100 % → 50 % in 2 % steps) with
  a position inside the work area that keeps 12 px (× DPI) from every flyout, preferring not to cover the caret /
  pointer anchor, then the spot closest to home — in practice hugging the flyout from above (Start: 773 × 263 at
  66 % on 1920 × 1080 logical; Search: 62 %), so its search box stays visible. Nothing fits: 50 % at the least
  overlap. Candidates are the home / centered / work-area-edge / flyout-edge coordinates; flyouts on other monitors
  are clipped away by the keyboard's work area.
- **Hysteresis** (`KeyboardOcclusionAvoider`): move at once; stay put while the avoiding spot is clear (no chasing a
  slightly better spot, no oscillation when a flyout blinks); move again only if a flyout covers that spot; go home
  only after it has been clear for 0.3 s. A drag while avoiding keeps the drop spot (moved only if covered) and makes
  it home; R3 re-decides for the new home at once; hiding resets.
- **Applying:** `SetWindowPos(HWND_TOPMOST, …, SWP_NOACTIVATE)`, key layout re-flowed for the new size
  (`WS_EX_NOACTIVATE` + `MA_NOACTIVATE` unchanged, so typing keeps going to Start / Search). The flyout poll is paused
  inside the drag's modal move loop. Log lines: `keyboard: moved out of the way of <process> [<class>] <rect>
  (<window | ui automation | estimated Start/Search panel>): home … -> … at 66 %` and `keyboard: shell flyout gone;
  restored to …`.

## Stream exit / re-entry (Windows)

Nightjar -> Vibepollo tears down the virtual DualSense (0x0CE6) and its virtual 4K display when the stream
ends, then re-creates both. Instances can overlap, and a fresh one can start out neutral. What handles it:

- **Shared rules:**
  - Dedup only merges hard identities (MAC / serial). Two virtual pads that share a model key are separate
    sources.
  - A pad that has produced input always outranks one that has not.
  - After every controller left, the returning 1P is always back in mouse mode, and a manual pause from
    before is cleared.
- **HID session:**
  - A newly appeared or lost path is opened only after a 0.4 s settle.
  - A link that delivers only neutral reports for 5 s (doubling to 30 s) is closed and reopened, keeping the
    pad's seat.
  - Rumble is only written to links that have delivered input.
- **Cursor:** `SystemEvents` display / session / resume changes and every controller (re)attach drop the
  cached monitor and the virtual cursor. The next move re-reads `GetCursorPos` and the virtual-desktop bounds.
  The console also tells the engine whenever its window disappears.
- **Log lines:** `cursor: resync after …`, `hid: link delivered … but no input …, reopening`,
  `all controllers left`, `controllers returned`.

## macOS health: signing, single instance, KeepAlive, Accessibility watch

Decision logic is Foundation-only in `Sources/healthlogic.swift` (unit-tested); `main.swift`, `toast.swift` and
`feedback.swift` only apply it.

- **Stable signing** (`scripts/signing-lib.sh`, used by `build.sh`, `install.sh`, `resign-local.sh`):
  - Identity: `GMB_SIGN_IDENTITY` (a CN or SHA-1; `-` forces ad-hoc), else the
    `GamepadMouseBar Local Signing` identity from `scripts/setup-local-signing.sh` if it is valid in the
    keychain, else ad-hoc (CI). An explicit identity that is missing is an error, never a silent ad-hoc
    fallback. The identity is passed to `codesign` by hash, so a duplicate CN can never be ambiguous.
  - Designated requirement: `identifier "io.github.jackliu27.GamepadMouseBar" and certificate
    leaf[subject.CN] = "<CN>"`, with no cdhash, so TCC keeps the Accessibility grant across rebuilds.
    `GMB_SIGN_PIN_CERT=1` adds `and certificate leaf = H"<sha1>"`. This makes little practical difference,
    because the key is usable by `/usr/bin/codesign` without a prompt by design, but it stops a different
    certificate that only reuses the CN from matching.
  - `install.sh` stages the copy next to the target, re-signs it if it is not already signed with the local
    identity, verifies `--strict`, and only then stops the running app and swaps the bundle by rename. It
    compares the old and new requirement (`codesign -d -r-`) and warns only when they differ. The app logs its
    own signature kind at launch (`code signature: stable local identity …` / `ad-hoc …`).
- **LaunchAgent:** `KeepAlive = { SuccessfulExit = false; Crashed = true }`, `ThrottleInterval = 5`. A
  crash, trap or `kill -9` is restarted within about 5 s. Menu **Quit** (`NSApp.terminate`, exit status 0)
  and a refused duplicate (exit 0) stay down. `install.sh` / `uninstall.sh` run `launchctl bootout`
  before `pkill`, so KeepAlive never fights them.
- **Single instance:** before anything else at startup, the app takes `flock(LOCK_EX | LOCK_NB)` on
  `~/Library/Caches/GamepadMouseBar/instance.lock` (`O_CLOEXEC`, never closed, pid written for the log).
  The kernel drops the lock when the holder dies, so a stale file never blocks. A holder that is still
  exiting is waited for up to 3 s (covers launchd's crash restart, `install.sh`, a double-click during
  Quit). After that the new copy logs `single instance: GamepadMouseBar is already running (pid …)` and
  exits 0. If the lock file cannot be opened, the app runs unguarded: running beats not running from the
  couch. Copies with the same bundle id that do not hold the lock (older builds) are only logged.
- **Accessibility watch** (`AccessibilityHealth`, fed at launch, every 0.25 s and on stream changes):
  - Missing at launch, or trusted → untrusted:
    - held virtual buttons are released (the tick guard also releases them while untrusted);
    - the menu-bar icon becomes a yellow `exclamationmark.triangle.fill`;
    - a persistent amber Dynamic Island HUD appears ("辅助功能权限已失效，请在系统设置中重新打开" /
      English). It shows even with the HUD setting off, because it is a safety alert. Normal toasts still
      show over it, and it comes back when they end;
    - the controller gives one soft triple buzz (`voiceOff` × 3, 0.22 s apart, no sound) per episode,
      deferred until a pad is connected.
  - Stream passthrough hides the HUD and holds the buzz: the stream owns the pad and does not need
    Accessibility. Both come back when the stream leaves.
  - untrusted → trusted: the HUD clears and the icon is restored. If a button was held when the grant was
    lost, one mouse-up per button is posted and the modifiers are released, in case the earlier
    mouse-up was dropped.
  - Repeated polls in the same state do nothing.
  - No spoken announcement: `AVSpeechSynthesizer` would go to the default output (the TV, or the
    controller's audio device that the HD-haptics / voice-relay code manages).
  - The launch `AXIsProcessTrustedWithOptions(prompt)` is shown at most once per 10 minutes, so a crash
    loop under KeepAlive cannot re-open it every few seconds.
