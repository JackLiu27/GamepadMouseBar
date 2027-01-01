import Cocoa
import GameController
import QuartzCore

// MARK: - Voice input: AppDelegate wiring (remote dictation while streaming, local on the desktop)
//
// ONE speech pipeline, two contexts, identical feel (PR #24):
//   - Remote (stream passthrough, Edge Relay configured): the Left Back Paddle / mic button /
//     Create (held 2 s) drive voiceRelayMachine; the text goes to the PC as type_text, the live
//     caption as voice_status partial (the PC's Dynamic Island), the start / done / error taps are
//     played by the PC (the stream owns the controller). A listening keepalive every 5 s keeps the
//     PC pill up through long pauses. Opt-out `edgeRelay.voiceMode = win-h`: the old voice_down /
//     voice_up (Win + H on the PC).
//   - Local (Mac desktop, VoiceLocalEngine.speech = default): the same buttons drive
//     localVoiceMachine; the text is typed into the focused Mac app as Unicode key events
//     (VoiceTypedText, no clipboard, no input source switch), the live caption is the Mac's
//     Dynamic Island pill, the taps are the Mac's own haptics. Opt-out `voice.localEngine =
//     system-dictation`: Apple's system Dictation as before (dictation.swift).
// Both: VoiceRelayController (voicerelay.swift) records the controller mic, recognizes zh-CN,
// accumulates across pauses and rolls recognition tasks over seamlessly; a session ends only on
// PTT release, the second tap, the context ending (cancel) or the 10-minute safety cap.
// Nothing here activates the app or opens a window.

extension AppDelegate {
    func setUpVoiceRelay() {
        refreshVoiceRelayMode()
        voiceRelay.onEvent = { [weak self] id, event in self?.handleVoiceRelayEvent(id: id, event) }
    }

    /// Cheap; runs on housekeeping so `defaults write … edgeRelay.voiceMode` / `voice.localEngine`
    /// apply live.
    func refreshVoiceRelayMode() {
        let mode = VoiceRelayMode.from(UserDefaults.standard.string(forKey: SettingsSchema.edgeRelayVoiceMode))
        if mode != voiceRelayMode {
            voiceRelayMode = mode
            log("voice relay: mode \(mode.rawValue)")
        }
        let engine = VoiceLocalEngine.from(UserDefaults.standard.string(forKey: SettingsSchema.voiceLocalEngine))
        if engine != localVoiceEngine {
            localVoiceEngine = engine
            log("voice typing: local engine \(engine.rawValue)")
        }
    }

    var remoteDictationEnabled: Bool { voiceRelayMode == .remoteDictation }

    /// Local dictation uses the speech pipeline (else Apple's system Dictation, dictation.swift).
    var localSpeechEnabled: Bool { localVoiceEngine == .speech }

    // MARK: Remote (stream passthrough)

    /// Main loop, every tick (checkSymmetricControls) and on every front-app change (updatePause).
    /// `active` = stream passthrough, Edge Relay configured and remote dictation enabled; false
    /// cancels a running session.
    func updateVoiceRelay(active: Bool, leftPaddle: Bool = false, mic: Bool = false,
                          create: Bool = false, createBlocked: Bool = false) {
        let now = CACurrentMediaTime()
        let commands = voiceRelayMachine.update(passthrough: active, leftPaddle: leftPaddle, mic: mic,
                                                create: create, createBlocked: createBlocked, now: now)
        for command in commands { runVoiceRelay(command) }
        guard voiceRelayMachine.isListening, !voiceSessionIsLocal else { return }
        // A live caption update held back by the throttle goes out once its interval is over.
        if let text = voiceRelayPreview.poll(now: now) {
            edgeRelay.sendVoicePreview(text, session: voiceRelaySessionID)
            voiceRelayKeepalive.noteSent(now: now)
        }
        // A long pause sends nothing: keep the PC pill (35 s safety) alive.
        if voiceRelayKeepalive.poll(now: now) {
            edgeRelay.sendVoiceKeepalive(session: voiceRelaySessionID)
        }
    }

    private func runVoiceRelay(_ command: VoiceRelayCommand) {
        let now = CACurrentMediaTime()
        switch command {
        case .start(let trigger):
            voiceRelaySessionID += 1
            voiceSessionIsLocal = false
            voiceRelayPreview.begin()
            voiceRelayKeepalive.begin(now: now)
            edgeRelay.sendVoiceStatus(.listening, session: voiceRelaySessionID)
            voiceRelay.start(source: trigger, id: voiceRelaySessionID)
            log("edgeRelay: voice relay listening (\(trigger.rawValue)); sent voice_status listening")
        case .finish(let reason):
            // No live caption update / keepalive may follow processing (the PC keeps the last caption, dimmed).
            voiceRelayPreview.stop()
            voiceRelayKeepalive.stop()
            edgeRelay.sendVoiceStatus(.processing, session: voiceRelaySessionID)
            voiceRelay.finish(reason: reason)
            log("edgeRelay: voice relay finishing (\(reason.rawValue))")
        case .cancel(let why):
            voiceRelayPreview.stop()
            voiceRelayKeepalive.stop()
            voiceRelay.cancel(reason: why)
            // The PC pill would otherwise linger until its safety timeout.
            edgeRelay.sendVoiceStatus(.error, reason: VoiceRelayHint.cancelled, session: voiceRelaySessionID)
            log("edgeRelay: voice relay cancelled (\(why))")
        }
    }

    // MARK: Local (Mac desktop)

    /// Main loop, every tick outside stream passthrough. `available`: local voice input can run now
    /// (Mouse Mode active, Accessibility trusted for typing, speech engine selected); false cancels
    /// a running local session.
    func updateLocalVoice(available: Bool, leftPaddle: Bool, mic: Bool) {
        let now = CACurrentMediaTime()
        let commands = localVoiceMachine.update(passthrough: available, leftPaddle: leftPaddle, mic: mic,
                                                create: false, now: now)
        for command in commands { runLocalVoice(command) }
        guard localVoiceMachine.isListening, voiceSessionIsLocal else { return }
        if let text = localVoicePreview.poll(now: now) {
            DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.listening(caption: text))
            localVoiceKeepalive.noteSent(now: now)
        }
        // A long pause: renew the pill (it also comes back if another toast replaced it).
        if localVoiceKeepalive.poll(now: now) {
            DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.listening(caption: localVoiceCaption))
        }
    }

    /// Create held 2 s on the desktop (handleCursorSideButtons times it and owns the short ⌘W).
    func toggleLocalVoice(source: VoiceRelayTrigger) {
        for command in localVoiceMachine.toggle(source, now: CACurrentMediaTime()) { runLocalVoice(command) }
    }

    private func runLocalVoice(_ command: VoiceRelayCommand) {
        switch command {
        case .start(let trigger):
            voiceRelaySessionID += 1
            voiceSessionIsLocal = true
            localVoicePreview.begin()
            localVoiceKeepalive.begin(now: CACurrentMediaTime())
            localVoiceCaption = nil
            // The controller mic opening can leave the DualSense in rumble emulation: re-assert
            // audio-haptics mode (like system Dictation did), then the start tap.
            dictationTransition(active: true)
            FeedbackManager.shared.playVoiceCue(.start)
            DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.listening(caption: nil))
            voiceRelay.start(source: trigger, id: voiceRelaySessionID, streamPassthrough: false)
            log("voice typing: local dictation listening (\(trigger.rawValue))")
        case .finish(let reason):
            localVoicePreview.stop()
            localVoiceKeepalive.stop()
            DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.processing(caption: localVoiceCaption))
            voiceRelay.finish(reason: reason)
            log("voice typing: local dictation finishing (\(reason.rawValue))")
        case .cancel(let why):
            localVoicePreview.stop()
            localVoiceKeepalive.stop()
            voiceRelay.cancel(reason: why)
            dictationTransition(active: false)
            // A stream took the front: the Mac draws nothing over it and leaves the pad alone.
            if !streamPassthrough {
                FeedbackManager.shared.playVoiceCue(.error)
                DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.error(hint: VoiceRelayHint.cancelled))
            }
            log("voice typing: local dictation cancelled (\(why))")
        }
    }

    // MARK: Results (both contexts)

    private func handleVoiceRelayEvent(id: Int, _ event: VoiceRelayController.Event) {
        guard id == voiceRelaySessionID else { return }   // a late event of an older session
        if voiceSessionIsLocal {
            handleLocalVoiceEvent(id: id, event)
        } else {
            handleRemoteVoiceEvent(id: id, event)
        }
    }

    private func handleRemoteVoiceEvent(id: Int, _ event: VoiceRelayController.Event) {
        switch event {
        case .speech(let text):
            let now = CACurrentMediaTime()
            voiceRelayMachine.noteSpeech(now: now)
            // Live caption on the PC HUD: the whole accumulated transcript (throttled; the final text
            // is still typed once, at the end).
            if voiceRelayMachine.isListening, streamPassthrough, let wire = voiceRelayPreview.offer(text, now: now) {
                edgeRelay.sendVoicePreview(wire, session: voiceRelaySessionID)
                voiceRelayKeepalive.noteSent(now: now)
            }
        case .finished(let text, let hint):
            let wasBusy = voiceRelayMachine.isBusy
            voiceRelayMachine.sessionEnded()
            voiceRelayPreview.stop()
            voiceRelayKeepalive.stop()
            // Cancelled meanwhile (stream left): never type into a PC nobody is looking at.
            guard wasBusy, streamPassthrough else { return }
            if let text {
                edgeRelay.sendTypeText(text)
                edgeRelay.sendVoiceStatus(.done, preview: text, session: id)
                log("edgeRelay: voice relay sent type_text (\(text.count) chars, \(text.utf8.count) bytes)")
            } else {
                edgeRelay.sendVoiceStatus(.error, reason: hint, session: id)
                log("edgeRelay: voice relay finished without text (\(hint ?? "-"))")
            }
        case .startFailed(let hint):
            voiceRelayMachine.startFailed()
            voiceRelayPreview.stop()
            voiceRelayKeepalive.stop()
            edgeRelay.sendVoiceStatus(.error, reason: hint, session: id)
            log("edgeRelay: voice relay could not start: \(hint)")
        }
    }

    private func handleLocalVoiceEvent(id: Int, _ event: VoiceRelayController.Event) {
        switch event {
        case .speech(let text):
            let now = CACurrentMediaTime()
            localVoiceMachine.noteSpeech(now: now)
            guard localVoiceMachine.isListening else { return }
            localVoiceCaption = text
            if let shown = localVoicePreview.offer(text, now: now) {
                DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.listening(caption: shown))
                localVoiceKeepalive.noteSent(now: now)
            }
        case .finished(let text, let hint):
            let wasBusy = localVoiceMachine.isBusy
            localVoiceMachine.sessionEnded()
            localVoicePreview.stop()
            localVoiceKeepalive.stop()
            dictationTransition(active: false)
            // Cancelled meanwhile (a stream came to the front): never type into it.
            guard wasBusy, !streamPassthrough else { return }
            if let text, let typed = VoiceTypedText.sanitize(text) {
                typeLocalVoiceText(typed)
                FeedbackManager.shared.playVoiceCue(.done)
                DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.done(text: typed))
                log("voice typing: local dictation typed \(typed.count) chars")
            } else {
                FeedbackManager.shared.playVoiceCue(.error)
                DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.error(hint: hint))
                log("voice typing: local dictation finished without text (\(hint ?? "-"))")
            }
        case .startFailed(let hint):
            localVoiceMachine.startFailed()
            localVoicePreview.stop()
            localVoiceKeepalive.stop()
            dictationTransition(active: false)
            FeedbackManager.shared.playVoiceCue(.error)
            // A failure the user must see, even with the HUD off.
            if DynamicIslandToast.shared.enabled {
                DynamicIslandToast.shared.showVoiceStatus(VoiceIslandHud.error(hint: hint))
            } else {
                DynamicIslandToast.shared.showNotice(hint)
            }
            log("voice typing: local dictation could not start: \(hint)")
        }
    }

    /// Types `text` into the focused Mac app: Unicode key events (keyboardSetUnicodeString), at most
    /// VoiceTypedText.maxUnitsPerEvent UTF-16 units per event, never splitting a character. No
    /// clipboard and no input source involved, so CJK / emoji arrive exactly as recognized and the
    /// active IME is bypassed. keyInjectionQueue keeps it in order with other synthetic keys.
    func typeLocalVoiceText(_ text: String) {
        let chunks = VoiceTypedText.chunks(text)
        keyInjectionQueue.async {
            let src = CGEventSource(stateID: .hidSystemState)
            for units in chunks {
                guard let down = CGEvent(keyboardEventSource: src, virtualKey: 0, keyDown: true),
                      let up = CGEvent(keyboardEventSource: src, virtualKey: 0, keyDown: false) else { continue }
                down.flags = []
                up.flags = []
                units.withUnsafeBufferPointer { buf in
                    down.keyboardSetUnicodeString(stringLength: buf.count, unicodeString: buf.baseAddress)
                    up.keyboardSetUnicodeString(stringLength: buf.count, unicodeString: buf.baseAddress)
                }
                down.post(tap: .cghidEventTap)
                usleep(2_000)
                up.post(tap: .cghidEventTap)
                usleep(4_000)
            }
        }
    }
}
