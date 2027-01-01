import Cocoa
import GameController
import QuartzCore

// MARK: - Mac speech relay: AppDelegate wiring
//
// In stream passthrough with Edge Relay configured, the Left Back Paddle / mic button / Create
// (held 2 s) drive VoiceRelayMachine (voicerelaylogic.swift). Its commands start / finish / cancel
// the capture + recognition in VoiceRelayController (voicerelay.swift); results come back on the
// main queue and go to the PC as type_text + voice_status. Default mode is remote dictation; the
// opt-out `edgeRelay.voiceMode = win-h` restores the old voice_down / voice_up (Win + H on the PC).
// Nothing here activates the app, opens a window or plays local feedback while streaming.

extension AppDelegate {
    func setUpVoiceRelay() {
        refreshVoiceRelayMode()
        voiceRelay.onEvent = { [weak self] id, event in self?.handleVoiceRelayEvent(id: id, event) }
    }

    /// Cheap; runs on housekeeping so `defaults write … edgeRelay.voiceMode` applies live.
    func refreshVoiceRelayMode() {
        let mode = VoiceRelayMode.from(UserDefaults.standard.string(forKey: SettingsSchema.edgeRelayVoiceMode))
        if mode != voiceRelayMode {
            voiceRelayMode = mode
            log("voice relay: mode \(mode.rawValue)")
        }
    }

    var remoteDictationEnabled: Bool { voiceRelayMode == .remoteDictation }

    /// Main loop, every tick (checkSymmetricControls) and on every front-app change (updatePause).
    /// `active` = stream passthrough, Edge Relay configured and remote dictation enabled; false
    /// cancels a running session.
    func updateVoiceRelay(active: Bool, leftPaddle: Bool = false, mic: Bool = false,
                          create: Bool = false, createBlocked: Bool = false) {
        let now = CACurrentMediaTime()
        let commands = voiceRelayMachine.update(passthrough: active, leftPaddle: leftPaddle, mic: mic,
                                                create: create, createBlocked: createBlocked, now: now)
        for command in commands { runVoiceRelay(command) }
        // A live caption update held back by the throttle goes out once its interval is over.
        if voiceRelayMachine.isListening, let text = voiceRelayPreview.poll(now: now) {
            edgeRelay.sendVoicePreview(text, session: voiceRelaySessionID)
        }
    }

    private func runVoiceRelay(_ command: VoiceRelayCommand) {
        switch command {
        case .start(let trigger):
            voiceRelaySessionID += 1
            voiceRelayPreview.begin()
            edgeRelay.sendVoiceStatus(.listening, session: voiceRelaySessionID)
            voiceRelay.start(source: trigger, id: voiceRelaySessionID)
            log("edgeRelay: voice relay listening (\(trigger.rawValue)); sent voice_status listening")
        case .finish(let reason):
            // No live caption update may follow processing (the PC keeps the last one, dimmed).
            voiceRelayPreview.stop()
            edgeRelay.sendVoiceStatus(.processing, session: voiceRelaySessionID)
            voiceRelay.finish(reason: reason)
        case .cancel(let why):
            voiceRelayPreview.stop()
            voiceRelay.cancel(reason: why)
            // The PC pill would otherwise linger until its safety timeout.
            edgeRelay.sendVoiceStatus(.error, reason: VoiceRelayHint.cancelled, session: voiceRelaySessionID)
            log("edgeRelay: voice relay cancelled (\(why))")
        }
    }

    private func handleVoiceRelayEvent(id: Int, _ event: VoiceRelayController.Event) {
        guard id == voiceRelaySessionID else { return }   // a late event of an older session
        switch event {
        case .speech(let text):
            let now = CACurrentMediaTime()
            voiceRelayMachine.noteSpeech(now: now)
            // Live caption on the PC HUD (throttled; the final text is still typed once, on release).
            if voiceRelayMachine.isListening, streamPassthrough, let wire = voiceRelayPreview.offer(text, now: now) {
                edgeRelay.sendVoicePreview(wire, session: voiceRelaySessionID)
            }
        case .finished(let text, let hint):
            let wasBusy = voiceRelayMachine.isBusy
            voiceRelayMachine.sessionEnded()
            voiceRelayPreview.stop()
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
            edgeRelay.sendVoiceStatus(.error, reason: hint, session: id)
            log("edgeRelay: voice relay could not start: \(hint)")
        }
    }
}
