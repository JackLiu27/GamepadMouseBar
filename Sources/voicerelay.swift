import Foundation
import AVFoundation
import AudioToolbox
import CoreAudio
import QuartzCore
import Speech

// MARK: - Mac speech relay: controller-mic capture + zh-CN recognition (macOS frameworks)
//
// NOT compiled by test-macos.sh (AVFoundation / Speech / CoreAudio). The trigger state machine,
// device choice, transcript choice, chunking and packet building are pure (voicerelaylogic.swift,
// edgerelay.swift) and unit tested.
//
// INPUT ONLY. The stream client (Nightjar) plays the PC's HD haptics on the controller's
// 4-channel USB audio output; if anything in this process opens that output, Nightjar's
// AudioQueueStart fails (-66681) and PC HD haptics die. So this file:
//   - never touches AVAudioEngine.outputNode / mainMixerNode (accessing either instantiates the
//     engine's output unit) and never connects anything; it only installs a tap on inputNode;
//   - binds the input unit to a device chosen by VoiceRelayDeviceChoice: the DS5Dongle's
//     input-only "DualSense Edge Wireless Controller" device, else the system default input,
//     never a combined controller device that also has outputs;
//   - sets kAudioOutputUnitProperty_CurrentDevice before the tap is installed and before start
//     (the input unit is not running then; skipped when the unit already reports that device),
//     and never calls prepare() explicitly;
//   - observes AVAudioEngineConfigurationChange only once the engine is running (binding the
//     device makes the engine post one asynchronously right after start). A change that leaves
//     the engine running is ignored; a stopped engine gets one recovery per session (re-bind if
//     needed, fresh native format, tap reinstalled on the same request, start) before the
//     session is finished (VoiceRelayConfigChange in voicerelaylogic.swift);
//   - uses a fresh engine per session and stops it / removes the tap the moment listening ends,
//     so the mic is released;
//   - never changes the system default input / output, never activates the app or opens a window.
// ControllerAudioManager's passthrough gate (audiohaptics.swift) stays untouched: it still owns
// (and keeps closed) every AUHAL output to the controller during stream passthrough.
//
// Threads: the main thread (144 Hz tick) only posts start / finish / cancel here and receives
// results back through `onEvent` on the main queue. Permission requests, engine start / stop and
// recognition callbacks run on `queue`; the tap block only appends buffers.

final class VoiceRelayController {
    enum Event {
        /// New non-empty partial text (feeds the silence timer).
        case speech
        /// The session is over: type `text` (nil = nothing recognized / failed, then `hint`).
        case finished(text: String?, hint: String?)
        /// Could not start (permissions, no mic, recognizer unavailable). `hint` is user-facing.
        case startFailed(hint: String)
    }

    /// Main queue. The Int is the session id given to `start`.
    var onEvent: ((Int, Event) -> Void)?

    private let queue = DispatchQueue(label: "io.github.jackliu27.GamepadMouseBar.voiceRelay", qos: .userInitiated)
    private lazy var recognitionQueue: OperationQueue = {
        let q = OperationQueue()
        q.maxConcurrentOperationCount = 1
        q.underlyingQueue = queue
        q.name = "GMB voice relay recognition"
        return q
    }()
    private let timing = VoiceRelayTiming()

    // Everything below: `queue` only.
    private final class Session {
        let id: Int
        var engine: AVAudioEngine?
        var tapInstalled = false
        var request: SFSpeechAudioBufferRecognitionRequest?
        var task: SFSpeechRecognitionTask?
        var latestPartial: String?
        var finalText: String?
        var ending = false
        var completed = false
        var awaitingPermission = false
        var configObserver: NSObjectProtocol?
        /// The input device the unit is bound to (recovery re-checks / re-binds it).
        var deviceID = AudioDeviceID(0)
        var deviceName = ""
        var recoveries = 0
        init(id: Int) { self.id = id }
    }
    private var session: Session?
    private var zhRecognizer: SFSpeechRecognizer?
    private var fallbackRecognizer: SFSpeechRecognizer?

    // MARK: Main-thread API

    /// `id` (chosen by the caller, unique per session) tags every event of this session.
    func start(source: VoiceRelayTrigger, id: Int) {
        queue.async { [self] in
            if let old = session { teardown(old, reason: "replaced") }
            let s = Session(id: id)
            session = s
            log("voice relay: start (\(source.rawValue))")
            ensurePermissions(s) { [self] granted, hint in
                guard session === s, !s.ending else { return }
                guard granted else { fail(s, hint: hint ?? VoiceRelayHint.permissions); return }
                begin(s)
            }
        }
    }

    func finish(reason: VoiceRelayFinishReason) {
        queue.async { [self] in
            guard let s = session, !s.ending else { return }
            s.ending = true
            log("voice relay: finish (\(reason.rawValue))")
            // Release the mic now; the recognizer still has every buffer appended so far.
            stopAudio(s)
            guard let request = s.request, s.task != nil else {
                // Never started (a permission prompt is still up, or start is failing): nothing to type.
                complete(s, hintIfEmpty: s.awaitingPermission ? VoiceRelayHint.permissions : nil)
                return
            }
            request.endAudio()
            queue.asyncAfter(deadline: .now() + timing.finalResultWait) { [self] in
                // isFinal did not arrive in time: use the latest non-empty partial.
                if session === s && !s.completed { complete(s) }
            }
        }
    }

    func cancel(reason: String) {
        queue.async { [self] in
            guard let s = session else { return }
            log("voice relay: cancel (\(reason))")
            teardown(s, reason: reason)
        }
    }

    // MARK: Permissions (queue)

    private func ensurePermissions(_ s: Session, _ done: @escaping (Bool, String?) -> Void) {
        let speech = SFSpeechRecognizer.authorizationStatus()
        let mic = AVCaptureDevice.authorizationStatus(for: .audio)
        if speech == .notDetermined {
            log("voice relay: requesting speech recognition authorization")
            s.awaitingPermission = true
            SFSpeechRecognizer.requestAuthorization { [self] status in
                queue.async { [self] in
                    s.awaitingPermission = false
                    log("voice relay: speech recognition authorization \(status.rawValue)")
                    guard session === s else { return }
                    ensurePermissions(s, done)
                }
            }
            return
        }
        if mic == .notDetermined {
            log("voice relay: requesting microphone access")
            s.awaitingPermission = true
            AVCaptureDevice.requestAccess(for: .audio) { [self] granted in
                queue.async { [self] in
                    s.awaitingPermission = false
                    log("voice relay: microphone access granted=\(granted)")
                    guard session === s else { return }
                    ensurePermissions(s, done)
                }
            }
            return
        }
        let speechOK = speech == .authorized
        let micOK = mic == .authorized
        if speechOK && micOK { done(true, nil); return }
        log("voice relay: permission missing (speech=\(speech.rawValue) mic=\(mic.rawValue)); " +
            "System Settings > Privacy & Security > Microphone / Speech Recognition > GamepadMouseBar")
        done(false, !speechOK && !micOK ? VoiceRelayHint.permissions : (micOK ? VoiceRelayHint.speech : VoiceRelayHint.microphone))
    }

    // MARK: Session (queue)

    /// zh-CN whenever it is available; Locale.current only as the fallback (checked every session,
    /// so a briefly unavailable zh-CN recognizer is used again as soon as it is back).
    private func availableRecognizer() -> SFSpeechRecognizer? {
        if zhRecognizer == nil {
            zhRecognizer = SFSpeechRecognizer(locale: Locale(identifier: "zh-CN"))
            zhRecognizer?.queue = recognitionQueue
        }
        if let r = zhRecognizer, r.isAvailable { return r }
        if fallbackRecognizer == nil {
            fallbackRecognizer = SFSpeechRecognizer()   // Locale.current
            fallbackRecognizer?.queue = recognitionQueue
        }
        if let r = fallbackRecognizer, r.isAvailable {
            log("voice relay: zh-CN recognizer \(zhRecognizer == nil ? "not supported" : "unavailable"), falling back to \(r.locale.identifier)")
            return r
        }
        return nil
    }

    private func begin(_ s: Session) {
        guard let recognizer = availableRecognizer() else {
            log("voice relay: no speech recognizer available (zh-CN / \(Locale.current.identifier))")
            fail(s, hint: VoiceRelayHint.recognizerUnavailable)
            return
        }
        guard let device = VoiceRelayAudioDevices.chooseInput() else {
            log("voice relay: no usable input device (no input-only DualSense, no safe default input)")
            fail(s, hint: VoiceRelayHint.noInputDevice)
            return
        }

        let engine = AVAudioEngine()
        let input = engine.inputNode   // input unit only: outputNode / mainMixerNode are never touched
        guard let unit = input.audioUnit else {
            log("voice relay: input node has no audio unit")
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }
        let deviceID = AudioDeviceID(device.id)
        let status = Self.bind(unit, to: deviceID)
        guard status == noErr else {
            log("voice relay: binding input to \(device.name) failed status=\(status)")
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }
        s.deviceID = deviceID
        s.deviceName = device.name
        let format = input.outputFormat(forBus: 0)
        guard format.sampleRate > 0, format.channelCount > 0 else {
            log("voice relay: input format invalid on \(device.name) (\(format))")
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }

        let request = SFSpeechAudioBufferRecognitionRequest()
        request.shouldReportPartialResults = true
        request.requiresOnDeviceRecognition = false
        request.addsPunctuation = true   // macOS 13+ (deployment target)
        request.taskHint = .dictation

        // Audio thread: append only (SFSpeech accepts the device's native PCM format).
        input.installTap(onBus: 0, bufferSize: 1024, format: format) { buffer, _ in
            request.append(buffer)
        }
        s.tapInstalled = true
        s.engine = engine
        s.request = request

        do {
            try engine.start()
        } catch {
            log("voice relay: engine start failed on \(device.name): \(error.localizedDescription)")
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }
        log("voice relay: listening on \(device.name) (in=\(device.inputChannels) ch, " +
            "\(Int(format.sampleRate)) Hz, locale \(recognizer.locale.identifier))")

        s.task = recognizer.recognitionTask(with: request) { [weak self] result, error in
            self?.handle(s, result: result, error: error)   // on recognitionQueue (= queue)
        }

        // Only now (engine running, task started): a configuration change posted asynchronously by
        // the device binding above must not end the session before the user has said anything.
        // Scoped to this engine, delivered on recognitionQueue (= queue), removed in teardown.
        s.configObserver = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange, object: engine, queue: recognitionQueue) { [weak self] _ in
            self?.configurationChanged(s, engine: engine)
        }
    }

    /// queue. See VoiceRelayConfigChange for the policy.
    private func configurationChanged(_ s: Session, engine: AVAudioEngine) {
        let current = session === s && s.engine === engine
        let running = engine.isRunning
        let deviceAvailable = running || VoiceRelayAudioDevices.isPresent(s.deviceID)
        let decision = VoiceRelayConfigChange.decide(
            sessionCurrent: current, ending: s.ending, completed: s.completed, engineRunning: running,
            deviceAvailable: deviceAvailable, recoveriesUsed: s.recoveries)
        switch decision {
        case .ignoreStale:
            log("voice relay: audio configuration changed for a finished / ending session; ignored")
        case .ignoreStillRunning:
            log("voice relay: audio configuration changed but engine still running; ignored")
        case .finish:
            log("voice relay: audio configuration changed and engine stopped " +
                (deviceAvailable ? "again after \(s.recoveries) recovery" : "(\(s.deviceName) is gone)") + "; finishing")
            engineStopped(s)
        case .recover:
            s.recoveries += 1
            log("voice relay: audio configuration changed and engine stopped; recovering on \(s.deviceName)")
            let result = recover(s, engine: engine)
            if VoiceRelayConfigChange.keepListening(after: result) { return }
            log("voice relay: recovery failed (\(result)); finishing")
            engineStopped(s)
        }
    }

    /// queue, engine stopped. Same request / task; only the tap and the engine are restarted. Never
    /// touches outputNode / mainMixerNode. On failure the tap may still be installed: the caller's
    /// engineStopped -> stopAudio removes it (s.engine / s.tapInstalled stay accurate throughout).
    private func recover(_ s: Session, engine: AVAudioEngine) -> VoiceRelayRecoveryResult {
        guard let request = s.request else { return .startFailed }
        let input = engine.inputNode
        if s.tapInstalled {
            input.removeTap(onBus: 0)
            s.tapInstalled = false
        }
        // The reconfiguration may have moved the unit back to the default input (which could be a
        // controller device with outputs): make sure it is still on our input-only device.
        guard let unit = input.audioUnit else { return .bindFailed }
        if Self.boundDevice(unit) != s.deviceID {
            let status = Self.bind(unit, to: s.deviceID)
            guard status == noErr else {
                log("voice relay: re-binding input to \(s.deviceName) failed status=\(status)")
                return .bindFailed
            }
            log("voice relay: re-bound input to \(s.deviceName)")
        }
        let format = input.outputFormat(forBus: 0)
        guard format.channelCount > 0, format.sampleRate > 0 else {
            log("voice relay: input format invalid after configuration change (\(format))")
            return .invalidFormat
        }
        input.installTap(onBus: 0, bufferSize: 1024, format: format) { buffer, _ in
            request.append(buffer)
        }
        s.tapInstalled = true
        do {
            try engine.start()
        } catch {
            log("voice relay: engine restart failed on \(s.deviceName): \(error.localizedDescription)")
            return .startFailed
        }
        log("voice relay: recovered, listening again on \(s.deviceName) " +
            "(\(format.channelCount) ch, \(Int(format.sampleRate)) Hz)")
        return .restarted
    }

    /// Device currently bound to the input unit, nil if it cannot be read.
    private static func boundDevice(_ unit: AudioUnit) -> AudioDeviceID? {
        var current = AudioDeviceID(0)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        let status = AudioUnitGetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                          &current, &size)
        return status == noErr ? current : nil
    }

    /// Binds the (stopped) input unit to `id`; a no-op when the unit already reports that device.
    private static func bind(_ unit: AudioUnit, to id: AudioDeviceID) -> OSStatus {
        if boundDevice(unit) == id { return noErr }
        var deviceID = id
        return AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                    &deviceID, UInt32(MemoryLayout<AudioDeviceID>.size))
    }

    private func handle(_ s: Session, result: SFSpeechRecognitionResult?, error: Error?) {
        guard session === s, !s.completed else { return }
        if let result {
            let text = result.bestTranscription.formattedString
            if !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && text != s.latestPartial {
                s.latestPartial = text
                if !s.ending { post(s, .speech) }
            }
            if result.isFinal {
                s.finalText = text
                complete(s)
                return
            }
        }
        if let error {
            let ns = error as NSError
            log("voice relay: recognition ended with error \(ns.domain) \(ns.code): \(ns.localizedDescription)")
            // "No speech detected" and friends: finish with whatever partial text there is.
            stopAudio(s)
            s.ending = true
            complete(s)
        }
    }

    private func engineStopped(_ s: Session) {
        guard session === s, !s.ending else { return }
        s.ending = true
        stopAudio(s)
        s.request?.endAudio()
        queue.asyncAfter(deadline: .now() + timing.finalResultWait) { [self] in
            if session === s && !s.completed { complete(s) }
        }
    }

    private func complete(_ s: Session, hintIfEmpty: String? = nil) {
        guard !s.completed else { return }
        s.completed = true
        let text = VoiceRelayTranscript.choose(final: s.finalText, latestPartial: s.latestPartial)
        teardown(s, reason: "complete")
        post(s, .finished(text: text, hint: text == nil ? (hintIfEmpty ?? VoiceRelayHint.nothingRecognized) : nil))
    }

    private func fail(_ s: Session, hint: String) {
        s.completed = true
        teardown(s, reason: "start failed")
        post(s, .startFailed(hint: hint))
    }

    /// Stops the engine and removes the tap: the input device is released.
    private func stopAudio(_ s: Session) {
        guard let engine = s.engine else { return }
        if engine.isRunning { engine.stop() }
        if s.tapInstalled {
            engine.inputNode.removeTap(onBus: 0)
            s.tapInstalled = false
        }
        s.engine = nil
    }

    private func teardown(_ s: Session, reason: String) {
        stopAudio(s)
        s.task?.cancel()
        s.task = nil
        s.request = nil
        if let o = s.configObserver { NotificationCenter.default.removeObserver(o) }
        s.configObserver = nil
        if session === s { session = nil }
    }

    private func post(_ s: Session, _ e: Event) {
        let id = s.id
        DispatchQueue.main.async { [weak self] in self?.onEvent?(id, e) }
    }
}

// MARK: - CoreAudio facts -> VoiceRelayDeviceChoice (queries only; nothing is opened here)

enum VoiceRelayAudioDevices {
    static func chooseInput() -> VoiceRelayInputDevice? {
        let devices = CoreAudioQuery.deviceIDs().map { id -> VoiceRelayInputDevice in
            let d = CoreAudioQuery.describe(id)
            return VoiceRelayInputDevice(id: d.id, name: d.name, inputChannels: d.inputChannels, outputChannels: d.outputChannels)
        }
        let choice = VoiceRelayDeviceChoice.choose(devices: devices, defaultInputID: CoreAudioQuery.defaultDevice(output: false))
        if let choice {
            log("voice relay: input device \(choice.name) (id \(choice.id), in=\(choice.inputChannels) out=\(choice.outputChannels))")
        }
        return choice
    }

    /// The bound input device still exists and still has input channels (query only).
    static func isPresent(_ id: AudioDeviceID) -> Bool {
        guard id != 0, CoreAudioQuery.deviceIDs().contains(id) else { return false }
        return CoreAudioQuery.describe(id).inputChannels > 0
    }
}
