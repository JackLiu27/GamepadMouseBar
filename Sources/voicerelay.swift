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
//   - taps only with a format that matches the HARDWARE input format after the re-bind
//     (VoiceRelayTapFormat: the node's client format can still be the previous default device's,
//     e.g. 44.1 kHz vs the DualSense's 48 kHz, and installTap raises on that mismatch);
//   - makes every AVFAudio / Speech call that can raise an NSException through GMBAudioGuard
//     (Sources/objc): engine.inputNode, inputNode.audioUnit, the input / output formats,
//     installTap, removeTap, start, stop, SFSpeechRecognizer creation / isAvailable, the request,
//     recognitionTask, endAudio, cancel, and request.append on the tap thread (TapSink). An
//     exception ends the voice session cleanly and sends voice_status error; it can never take the
//     process (controller mouse, haptics) down;
//   - never changes the system default input / output, never activates the app or opens a window.
// ControllerAudioManager's passthrough gate (audiohaptics.swift) stays untouched: it still owns
// (and keeps closed) every AUHAL output to the controller during stream passthrough.
//
// Threads: the main thread (144 Hz tick) only posts start / finish / cancel here and receives
// results back through `onEvent` on the main queue. Permission requests, engine start / stop and
// recognition callbacks run on `queue`; the tap block only meters and appends buffers (guarded,
// in tap order; a fault is handed to `queue` once).
//
// Permissions (VoicePermissionPolicy, hardeninglogic.swift): sessions only run while a stream is
// fullscreen, where nobody can click a system prompt. A permission that was never asked is
// requested (the prompt waits on the Mac desktop) and the session ends at once with a clear
// "首次使用需在 Mac 桌面允许…" hint instead of hanging in awaitingPermission. Remote dictation users
// are also asked ahead of time on the desktop (launch / stream end, prerequestPermissionsIfNeeded).

final class VoiceRelayController {
    enum Event {
        /// New non-empty partial text (feeds the silence timer and the PC live caption). Only while
        /// listening: results that arrive after finish (endAudio) are not posted.
        case speech(String)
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
        /// engine.inputNode, read once through the guard (re-reading it is not free: it can
        /// re-create the AUHAL unit) and reused by recovery / stopAudio.
        var input: AVAudioInputNode?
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
        /// Set when AVFAudio raised mid-session: the PC hint if nothing was recognized.
        var faultHint: String?
        var meter: CaptureMeter?
        var tapSampleRate: Double = 0
        var sink: TapSink?
        var recognizer: SFSpeechRecognizer?
        /// On-device or server (VoiceRelayRecognitionPolicy); switchedToServer after a fallback.
        var mode: VoiceRelayRecognitionMode = .server
        var switchedToServer = false
        /// Bumped when the task is replaced: callbacks of the cancelled task are ignored.
        var taskGeneration = 0
        var lastErrorCode: Int?
        var heardSound = false
        let startedAt = CACurrentMediaTime()
        init(id: Int) { self.id = id }
    }

    /// Tap thread -> session end: buffer count, frames and peak level, so a "No speech detected"
    /// can be told apart (silence / no buffers vs. real sound) from the log alone.
    final class CaptureMeter {
        private let lock = NSLock()
        private var buffers = 0
        private var frames = 0
        private var peak: Float = 0

        func add(_ buffer: AVAudioPCMBuffer) {
            let n = Int(buffer.frameLength)
            var p: Float = 0
            if let data = buffer.floatChannelData {
                let stride = buffer.stride
                for c in 0..<Int(buffer.format.channelCount) {
                    let ch = data[c]
                    for i in 0..<n { p = max(p, abs(ch[i * stride])) }
                }
            }
            lock.lock(); defer { lock.unlock() }
            buffers += 1
            frames += n
            peak = max(peak, p)
        }

        func summary(sampleRate: Double) -> String {
            lock.lock(); defer { lock.unlock() }
            return VoiceRelayCaptureLevel.summary(buffers: buffers, frames: frames, sampleRate: sampleRate, peak: peak)
        }

        /// A real signal was captured (peak above -50 dBFS): "nothing recognized" was not silence.
        var heardSound: Bool {
            lock.lock(); defer { lock.unlock() }
            return VoiceRelayCaptureLevel.dbfs(peak: peak) > -50
        }
    }
    /// Tap thread: meters and appends each buffer, in order, through the guarded append. After the
    /// first exception it stops appending and reports once (onFault -> `queue`). The request and
    /// meter stay valid after teardown, so a buffer still in flight at removeTap is harmless.
    final class TapSink {
        /// Swapped (under `lock`) when an on-device task is replaced by a server task mid-session.
        private var request: SFSpeechAudioBufferRecognitionRequest
        private let meter: CaptureMeter
        private let onFault: (NSException) -> Void
        private let lock = NSLock()
        private var faulted = false

        init(request: SFSpeechAudioBufferRecognitionRequest, meter: CaptureMeter, onFault: @escaping (NSException) -> Void) {
            self.request = request
            self.meter = meter
            self.onFault = onFault
        }

        func consume(_ buffer: AVAudioPCMBuffer) {
            meter.add(buffer)
            lock.lock()
            let dead = faulted
            let target = request
            lock.unlock()
            if dead { return }
            guard let exc = GMBSpeechRequestAppend(target, buffer) else { return }
            lock.lock()
            let first = !faulted
            faulted = true
            lock.unlock()
            if first { onFault(exc) }
        }

        /// Later buffers go to `newRequest` (queue; the tap thread picks it up on its next buffer).
        func replace(_ newRequest: SFSpeechAudioBufferRecognitionRequest) {
            lock.lock()
            request = newRequest
            lock.unlock()
        }
    }

    private var session: Session?
    private var zhRecognizer: SFSpeechRecognizer?
    private var fallbackRecognizer: SFSpeechRecognizer?
    /// queue only.
    private var recognitionPolicy = VoiceRelayRecognitionPolicy()
    /// A permission prompt is up (requested by us, answer pending). Waiters run when it is answered.
    private var permissionRequestInFlight = false
    private var permissionRequestStartedAt: CFTimeInterval = 0
    private var permissionWaiters: [() -> Void] = []
    /// An unanswered prompt older than this no longer blocks a new request (its callback may
    /// never come if the prompt went away some other way).
    private let permissionInFlightStale: CFTimeInterval = 120

    // MARK: Main-thread API

    /// `id` (chosen by the caller, unique per session) tags every event of this session.
    /// `streamPassthrough`: a stream client is fullscreen (always, for the relay) — nobody can
    /// answer a permission prompt now (VoicePermissionPolicy).
    func start(source: VoiceRelayTrigger, id: Int, streamPassthrough: Bool = true) {
        queue.async { [self] in
            if let old = session { teardown(old, reason: "replaced") }
            let s = Session(id: id)
            session = s
            log("voice relay: start (\(source.rawValue))")
            ensurePermissions(s, streaming: streamPassthrough) { [self] granted, hint in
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
            if let exc = GMBSpeechRequestEndAudio(request) { caught(exc, in: .endAudio, phase: .cleanup) }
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

    private static func speechPermission() -> VoicePermissionStatus {
        switch SFSpeechRecognizer.authorizationStatus() {
        case .authorized: return .authorized
        case .notDetermined: return .notDetermined
        case .denied: return .denied
        case .restricted: return .restricted
        @unknown default: return .denied
        }
    }

    private static func micPermission() -> VoicePermissionStatus {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized: return .authorized
        case .notDetermined: return .notDetermined
        case .denied: return .denied
        case .restricted: return .restricted
        @unknown default: return .denied
        }
    }

    /// Sessions run in stream passthrough (VoiceRelayMachine is only active there), so `streaming`
    /// is true in practice: a never-asked permission is requested and the session ends at once with
    /// the first-use hint. The wait path (desktop) is bounded by VoicePermissionPolicy.requestTimeout.
    private func ensurePermissions(_ s: Session, streaming: Bool, _ done: @escaping (Bool, String?) -> Void) {
        let speech = Self.speechPermission()
        let mic = Self.micPermission()
        let plan = VoicePermissionPolicy.decide(speech: speech, mic: mic, streamPassthrough: streaming)
        if plan.proceed { done(true, nil); return }
        if plan.requestSpeech || plan.requestMic {
            var waiter: (() -> Void)? = nil
            if plan.wait {
                waiter = { [self] in
                    guard session === s, s.awaitingPermission else { return }
                    s.awaitingPermission = false
                    ensurePermissions(s, streaming: streaming, done)
                }
            }
            requestPermissions(speech: plan.requestSpeech, mic: plan.requestMic,
                               reason: streaming ? "first use while streaming" : "session start",
                               then: waiter)
        }
        if let hint = plan.failHint {
            log("voice relay: permission not granted (speech=\(speech) mic=\(mic)); \(hint). " +
                "System Settings > Privacy & Security > Microphone / Speech Recognition > GamepadMouseBar")
            done(false, hint)
            return
        }
        guard plan.wait else { done(true, nil); return }
        s.awaitingPermission = true
        queue.asyncAfter(deadline: .now() + VoicePermissionPolicy.requestTimeout) { [self] in
            guard session === s, s.awaitingPermission else { return }
            s.awaitingPermission = false
            log("voice relay: permission prompt not answered within \(Int(VoicePermissionPolicy.requestTimeout)) s; giving up this session")
            done(false, VoicePermissionPolicy.firstUseHint(speech: Self.speechPermission() == .notDetermined,
                                                          mic: Self.micPermission() == .notDetermined))
        }
    }

    /// Asks for the undetermined permissions, one prompt after the other (speech, then mic). One
    /// request at a time: a second caller just waits for the answer of the one already showing.
    private func requestPermissions(speech: Bool, mic: Bool, reason: String, then: (() -> Void)?) {
        if let then { permissionWaiters.append(then) }
        let now = CACurrentMediaTime()
        if permissionRequestInFlight && now - permissionRequestStartedAt < permissionInFlightStale {
            log("voice relay: permission prompt already pending (\(reason))")
            return
        }
        permissionRequestInFlight = true
        permissionRequestStartedAt = now
        let finished: () -> Void = { [self] in
            permissionRequestInFlight = false
            let waiters = permissionWaiters
            permissionWaiters = []
            for w in waiters { w() }
        }
        let askMic: () -> Void = { [self] in
            guard mic, Self.micPermission() == .notDetermined else { finished(); return }
            log("voice relay: requesting microphone access (\(reason)); the prompt is on the Mac desktop")
            AVCaptureDevice.requestAccess(for: .audio) { [self] granted in
                queue.async {
                    log("voice relay: microphone access granted=\(granted)")
                    finished()
                }
            }
        }
        guard speech, Self.speechPermission() == .notDetermined else { askMic(); return }
        log("voice relay: requesting speech recognition authorization (\(reason)); the prompt is on the Mac desktop")
        SFSpeechRecognizer.requestAuthorization { [self] status in
            queue.async {
                log("voice relay: speech recognition authorization \(status.rawValue)")
                askMic()
            }
        }
    }

    /// Main thread API: on the desktop (never while streaming), for remote dictation users, ask for
    /// never-asked permissions ahead of time (VoicePermissionPolicy.shouldPrerequest; at most once
    /// per cooldown across restarts). The system prompt is the only UI; nothing waits on it.
    func prerequestPermissionsIfNeeded(relayConfigured: Bool, remoteDictation: Bool, reason: String) {
        queue.async { [self] in
            let speech = Self.speechPermission()
            let mic = Self.micPermission()
            let defaults = UserDefaults.standard
            let last = defaults.object(forKey: VoicePermissionPolicy.prerequestDefaultsKey) as? Date
            let inFlight = permissionRequestInFlight && CACurrentMediaTime() - permissionRequestStartedAt < permissionInFlightStale
            guard VoicePermissionPolicy.shouldPrerequest(speech: speech, mic: mic, relayConfigured: relayConfigured,
                                                         remoteDictation: remoteDictation, streamPassthrough: false,
                                                         requestInFlight: inFlight, lastAttemptAt: last, now: Date()) else { return }
            defaults.set(Date(), forKey: VoicePermissionPolicy.prerequestDefaultsKey)
            requestPermissions(speech: speech == .notDetermined, mic: mic == .notDetermined,
                               reason: "pre-request on the desktop (\(reason))", then: nil)
        }
    }

    // MARK: Session (queue)

    /// zh-CN whenever it is available; Locale.current only as the fallback (checked every session,
    /// so a briefly unavailable zh-CN recognizer is used again as soon as it is back).
    private func availableRecognizer() -> SFSpeechRecognizer? {
        if zhRecognizer == nil {
            zhRecognizer = makeRecognizer(Locale(identifier: "zh-CN"))
        }
        if let r = zhRecognizer, isAvailable(r) { return r }
        if fallbackRecognizer == nil {
            fallbackRecognizer = makeRecognizer(nil)   // Locale.current
        }
        if let r = fallbackRecognizer, isAvailable(r) {
            log("voice relay: zh-CN recognizer \(zhRecognizer == nil ? "not supported" : "unavailable"), falling back to \(r.locale.identifier)")
            return r
        }
        return nil
    }

    /// nil = unsupported locale, or Speech raised (logged; the session reports recognizerUnavailable).
    private func makeRecognizer(_ locale: Locale?) -> SFSpeechRecognizer? {
        var recognizer: SFSpeechRecognizer?
        if let exc = GMBSpeechRecognizerCreate(locale, recognitionQueue, &recognizer) {
            caught(exc, in: .recognizer, phase: .starting)
            return nil
        }
        return recognizer
    }

    private func isAvailable(_ recognizer: SFSpeechRecognizer) -> Bool {
        var available: ObjCBool = false
        if let exc = GMBSpeechRecognizerIsAvailable(recognizer, &available) {
            caught(exc, in: .recognizer, phase: .starting)
            return false
        }
        return available.boolValue
    }

    private func supportsOnDevice(_ recognizer: SFSpeechRecognizer) -> Bool {
        var supported: ObjCBool = false
        if let exc = GMBSpeechRecognizerSupportsOnDevice(recognizer, &supported) {
            caught(exc, in: .recognizer, phase: .cleanup)   // log only: then the server is used
            return false
        }
        return supported.boolValue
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
        s.engine = engine              // from here on stopAudio / teardown own it
        // Input unit only: outputNode / mainMixerNode are never touched.
        var inputNode: AVAudioInputNode?
        if let exc = GMBAudioEngineInputNode(engine, &inputNode) {
            if handleFault(s, exc, call: .inputNode, phase: .starting) { return }
        }
        guard let input = inputNode else {
            log("voice relay: engine has no input node")
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }
        s.input = input
        var unitRef: AudioUnit?
        if let exc = GMBAudioIONodeAudioUnit(input, &unitRef) {
            if handleFault(s, exc, call: .audioUnit, phase: .starting) { return }
        }
        guard let unit = unitRef else {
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
        tapWhenSettled(s, engine: engine, input: input, recognizer: recognizer, inputChannels: device.inputChannels, attempt: 0)
    }

    /// queue. The node's client format is re-synced to the newly bound device asynchronously:
    /// re-check every settleInterval (only while the formats disagree), then tap + start.
    private func tapWhenSettled(_ s: Session, engine: AVAudioEngine, input: AVAudioInputNode,
                                recognizer: SFSpeechRecognizer, inputChannels: Int, attempt: Int) {
        // finish / cancel / a new session while settling: teardown already released the engine.
        guard session === s, s.engine === engine, !s.ending, !s.completed else { return }
        let formats: InputFormats
        switch readFormats(of: input) {
        case .success(let f):
            formats = f
        case .failure(let exc):
            if handleFault(s, exc, call: .formats, phase: .starting) { return }
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }
        let waitedMs = Int((Double(attempt) * VoiceRelayTapFormat.settleInterval * 1000).rounded())
        let format: AVAudioFormat
        switch VoiceRelayTapFormat.decide(device: formats.device, hardware: formats.hardware, client: formats.client,
                                          canWait: attempt < VoiceRelayTapFormat.maxWaits) {
        case .wait:
            if attempt == 0 { log("voice relay: input format not settled on \(s.deviceName) (\(formats.summary)); re-checking") }
            queue.asyncAfter(deadline: .now() + VoiceRelayTapFormat.settleInterval) { [self] in
                tapWhenSettled(s, engine: engine, input: input, recognizer: recognizer, inputChannels: inputChannels, attempt: attempt + 1)
            }
            return
        case .useClient:
            if attempt > 0 { log("voice relay: input format settled after \(waitedMs) ms (\(formats.summary))") }
            format = formats.clientFormat
        case .useHardware(let hw):
            guard let f = Self.standardFormat(hw) else {
                log("voice relay: no PCM format for \(hw.summary) on \(s.deviceName)")
                fail(s, hint: VoiceRelayHint.audioStartFailed)
                return
            }
            log("voice relay: input format still disagrees after \(waitedMs) ms (\(formats.summary)); " +
                "tapping with the hardware format \(hw.summary)")
            format = f
        case .invalid:
            log("voice relay: input format invalid on \(s.deviceName) (\(formats.summary))")
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }

        // On-device when the recognizer supports it (and no recent on-device failure); the server
        // otherwise, and as the fallback (VoiceRelayRecognitionPolicy).
        let mode = recognitionPolicy.choose(supportsOnDevice: supportsOnDevice(recognizer), now: CACurrentMediaTime())
        s.mode = mode
        s.recognizer = recognizer
        var requestRef: SFSpeechAudioBufferRecognitionRequest?
        if let exc = GMBSpeechRequestCreate(true, mode == .onDevice, true, .dictation, &requestRef) {   // partial, on-device?, punctuation
            if handleFault(s, exc, call: .request, phase: .starting) { return }
        }
        guard let request = requestRef else {
            fail(s, hint: VoiceRelayHint.recognizerUnavailable)
            return
        }
        let meter = CaptureMeter()
        s.request = request
        s.meter = meter

        if let exc = installTap(s, on: input, format: format, request: request, meter: meter, phase: .starting) {
            if handleFault(s, exc, call: .installTap, phase: .starting) { return }
        }
        var startError: NSError?
        if let exc = GMBAudioEngineStart(engine, &startError) {
            if handleFault(s, exc, call: .engineStart, phase: .starting) { return }
        }
        if let startError {
            log("voice relay: engine start failed on \(s.deviceName): \(startError.localizedDescription)")
            fail(s, hint: VoiceRelayHint.audioStartFailed)
            return
        }
        let elapsedMs = Int(((CACurrentMediaTime() - s.startedAt) * 1000).rounded())
        log("voice relay: listening on \(s.deviceName) (in=\(inputChannels) ch, " +
            "\(Int(format.sampleRate)) Hz, locale \(recognizer.locale.identifier), \(mode.rawValue), \(elapsedMs) ms after start)")

        var taskRef: SFSpeechRecognitionTask?
        let generation = s.taskGeneration
        let taskExc = GMBSpeechRecognitionTaskStart(recognizer, request, { [weak self] result, error in
            self?.handle(s, generation: generation, result: result, error: error)   // on recognitionQueue (= queue)
        }, &taskRef)
        if let taskExc {
            if handleFault(s, taskExc, call: .recognitionTask, phase: .starting) { return }
        }
        guard let task = taskRef else {
            log("voice relay: recognitionTask returned nothing")
            fail(s, hint: VoiceRelayHint.recognizerUnavailable)
            return
        }
        s.task = task

        // Only now (engine running, task started): a configuration change posted asynchronously by
        // the device binding above must not end the session before the user has said anything.
        // Scoped to this engine, delivered on recognitionQueue (= queue), removed in teardown.
        s.configObserver = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange, object: engine, queue: recognitionQueue) { [weak self] _ in
            self?.configurationChanged(s, engine: engine)
        }
    }

    // MARK: Guarded AVFAudio calls (queue). GMBAudioGuard returns an NSException instead of raising.

    /// Logs a caught AVFAudio exception; the caller acts on the returned outcome.
    @discardableResult
    private func caught(_ exc: NSException, in call: VoiceRelayAudioCall, phase: VoiceRelayFaultPhase) -> VoiceRelayFaultOutcome {
        let fault = VoiceRelayAudioFault(call: call, name: exc.name.rawValue, reason: exc.reason ?? "")
        log(fault.logLine)
        return VoiceRelayAudioFault.outcome(call: call, phase: phase)
    }

    /// Logs the exception and applies VoiceRelayAudioFault.outcome. true = the session ends:
    /// .failStart tears it down now and sends startFailed (voice_status error, audioFault hint);
    /// .finishSession records the hint, the caller returns .audioException -> engineStopped, which
    /// types what was recognized so far or sends the hint.
    private func handleFault(_ s: Session, _ exc: NSException, call: VoiceRelayAudioCall,
                             phase: VoiceRelayFaultPhase) -> Bool {
        switch caught(exc, in: call, phase: phase) {
        case .logOnly:
            return false
        case .failStart:
            fail(s, hint: VoiceRelayHint.audioFault)
            return true
        case .finishSession:
            s.faultHint = VoiceRelayHint.audioFault
            return true
        }
    }

    /// Removes a tap this session still has on bus 0 (a second install on a bus raises), then
    /// installs. nil = installed (s.tapInstalled is true only then).
    private func installTap(_ s: Session, on input: AVAudioInputNode, format: AVAudioFormat,
                            request: SFSpeechAudioBufferRecognitionRequest, meter: CaptureMeter,
                            phase: VoiceRelayFaultPhase) -> NSException? {
        if s.tapInstalled {
            if let exc = GMBAudioNodeRemoveTap(input, 0) { caught(exc, in: .removeTap, phase: phase) }
            s.tapInstalled = false
        }
        // Tap thread: meter + guarded append only (SFSpeech accepts the device's native PCM
        // format), synchronously and in order. A raise there is caught in the Objective-C frame
        // and handed to `queue` once, where the session finishes with what was recognized.
        let sink = TapSink(request: request, meter: meter) { [weak self] exc in
            self?.queue.async { [weak self] in self?.tapFaulted(s, exc) }
        }
        s.sink = sink
        let block: AVAudioNodeTapBlock = { buffer, _ in sink.consume(buffer) }
        if let exc = GMBAudioNodeInstallTap(input, 0, 1024, format, block) { return exc }
        s.tapInstalled = true
        s.tapSampleRate = format.sampleRate
        return nil
    }

    /// queue. request.append raised on the tap thread: no more audio reaches the recognizer, so the
    /// session finishes now with what was recognized (else voice_status error audioFault).
    private func tapFaulted(_ s: Session, _ exc: NSException) {
        guard session === s, !s.ending, !s.completed else {
            caught(exc, in: .append, phase: .cleanup)
            return
        }
        if handleFault(s, exc, call: .append, phase: .listening) { engineStopped(s) }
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
        guard let request = s.request, let meter = s.meter else { return .startFailed }
        guard let input = s.input else { return .bindFailed }
        if s.tapInstalled {
            if let exc = GMBAudioNodeRemoveTap(input, 0) { caught(exc, in: .removeTap, phase: .recovering) }
            s.tapInstalled = false
        }
        // The reconfiguration may have moved the unit back to the default input (which could be a
        // controller device with outputs): make sure it is still on our input-only device.
        var unitRef: AudioUnit?
        if let exc = GMBAudioIONodeAudioUnit(input, &unitRef) {
            if handleFault(s, exc, call: .audioUnit, phase: .recovering) { return .audioException }
        }
        guard let unit = unitRef else { return .bindFailed }
        if Self.boundDevice(unit) != s.deviceID {
            let status = Self.bind(unit, to: s.deviceID)
            guard status == noErr else {
                log("voice relay: re-binding input to \(s.deviceName) failed status=\(status)")
                return .bindFailed
            }
            log("voice relay: re-bound input to \(s.deviceName)")
        }
        // The configuration change is AVAudioEngine's own re-sync, so no settle wait here; formats
        // that still disagree get the hardware format, unusable ones end the session.
        let formats: InputFormats
        switch readFormats(of: input) {
        case .success(let f):
            formats = f
        case .failure(let exc):
            if handleFault(s, exc, call: .formats, phase: .recovering) { return .audioException }
            return .invalidFormat
        }
        let format: AVAudioFormat
        switch VoiceRelayTapFormat.decide(device: formats.device, hardware: formats.hardware, client: formats.client,
                                          canWait: false) {
        case .useClient:
            format = formats.clientFormat
        case .useHardware(let hw):
            guard let f = Self.standardFormat(hw) else { return .invalidFormat }
            log("voice relay: input format disagrees after configuration change (\(formats.summary)); " +
                "tapping with the hardware format \(hw.summary)")
            format = f
        case .wait, .invalid:
            log("voice relay: input format invalid after configuration change (\(formats.summary))")
            return .invalidFormat
        }
        if let exc = installTap(s, on: input, format: format, request: request, meter: meter, phase: .recovering) {
            if handleFault(s, exc, call: .installTap, phase: .recovering) { return .audioException }
        }
        var startError: NSError?
        if let exc = GMBAudioEngineStart(engine, &startError) {
            if handleFault(s, exc, call: .engineStart, phase: .recovering) { return .audioException }
        }
        if let startError {
            log("voice relay: engine restart failed on \(s.deviceName): \(startError.localizedDescription)")
            return .startFailed
        }
        log("voice relay: recovered, listening again on \(s.deviceName) " +
            "(\(format.channelCount) ch, \(Int(format.sampleRate)) Hz)")
        return .restarted
    }

    // MARK: Formats

    private struct InputFormats {
        /// AUHAL input scope, element 1: the bound device's own format (nil if unreadable).
        let device: VoiceRelayFormatFacts?
        /// inputNode.inputFormat(forBus: 0): AVFAudio's hardware format (installTap checks this).
        let hardware: VoiceRelayFormatFacts
        /// inputNode.outputFormat(forBus: 0): the node's client format (what nil / a naive tap uses).
        let client: VoiceRelayFormatFacts
        let clientFormat: AVAudioFormat

        var summary: String {
            "device \(device?.summary ?? "?"), hardware \(hardware.summary), client \(client.summary)"
        }
    }

    private static func facts(_ f: AVAudioFormat) -> VoiceRelayFormatFacts {
        VoiceRelayFormatFacts(sampleRate: f.sampleRate, channels: Int(f.channelCount))
    }

    /// readFormats outcome (no Swift Error: NSException is not Sendable).
    private enum FormatsRead {
        case success(InputFormats)
        case failure(NSException)
    }

    /// The three formats, read through the guard (format queries raise while the device is
    /// switching). .failure = AVFAudio raised.
    private func readFormats(of input: AVAudioInputNode) -> FormatsRead {
        var device: VoiceRelayFormatFacts?
        var unitRef: AudioUnit?
        if let exc = GMBAudioIONodeAudioUnit(input, &unitRef) { return .failure(exc) }
        if let unit = unitRef {
            var asbd = AudioStreamBasicDescription()
            var size = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
            if AudioUnitGetProperty(unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 1, &asbd, &size) == noErr {
                device = VoiceRelayFormatFacts(sampleRate: asbd.mSampleRate, channels: Int(asbd.mChannelsPerFrame))
            }
        }
        var hardwareRef: AVAudioFormat?
        var clientRef: AVAudioFormat?
        if let exc = GMBAudioNodeFormats(input, 0, &hardwareRef, &clientRef) { return .failure(exc) }
        guard let hardware = hardwareRef, let client = clientRef else {
            return .failure(NSException(name: NSExceptionName("GMBNoFormat"),
                                        reason: "input node returned no format", userInfo: nil))
        }
        return .success(InputFormats(device: device, hardware: Self.facts(hardware), client: Self.facts(client),
                                     clientFormat: client))
    }

    /// Float32 deinterleaved at the hardware rate / channel count (the tap format AVFAudio expects).
    private static func standardFormat(_ hw: VoiceRelayFormatFacts) -> AVAudioFormat? {
        guard hw.isUsable else { return nil }
        return AVAudioFormat(standardFormatWithSampleRate: hw.sampleRate, channels: AVAudioChannelCount(hw.channels))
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

    private func handle(_ s: Session, generation: Int, result: SFSpeechRecognitionResult?, error: Error?) {
        guard session === s, !s.completed, generation == s.taskGeneration else { return }
        if let result {
            let text = result.bestTranscription.formattedString
            if !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && text != s.latestPartial {
                s.latestPartial = text
                if !s.ending { post(s, .speech(text)) }
            }
            if result.isFinal {
                s.finalText = text
                complete(s)
                return
            }
        }
        if let error {
            let ns = error as NSError
            log("voice relay: recognition ended with error \(ns.domain) \(ns.code): \(ns.localizedDescription) (\(s.mode.rawValue))")
            s.lastErrorCode = ns.code
            // On-device failed while we are still listening and nothing was recognized: carry on
            // with a server task on the same live audio (once per session).
            if VoiceRelayRecognitionPolicy.shouldSwitchToServer(mode: s.mode, listening: !s.ending && s.engine != nil,
                                                                 hasText: s.latestPartial != nil,
                                                                 alreadySwitched: s.switchedToServer, errorCode: ns.code),
               switchToServer(s) {
                return
            }
            // "No speech detected" and friends: finish with whatever partial text there is.
            stopAudio(s)
            s.ending = true
            complete(s)
        }
    }

    /// queue. Replaces the failed on-device task with a server task fed by the same tap. false =
    /// could not (the caller then finishes the session as before).
    private func switchToServer(_ s: Session) -> Bool {
        guard let recognizer = s.recognizer, let sink = s.sink else { return false }
        s.switchedToServer = true
        var requestRef: SFSpeechAudioBufferRecognitionRequest?
        if let exc = GMBSpeechRequestCreate(true, false, true, .dictation, &requestRef) {
            caught(exc, in: .request, phase: .cleanup)
            return false
        }
        guard let request = requestRef else { return false }
        s.taskGeneration += 1
        let generation = s.taskGeneration
        if let old = s.task, let exc = GMBSpeechTaskCancel(old) { caught(exc, in: .taskCancel, phase: .cleanup) }
        s.task = nil
        sink.replace(request)
        s.request = request
        var taskRef: SFSpeechRecognitionTask?
        if let exc = GMBSpeechRecognitionTaskStart(recognizer, request, { [weak self] result, error in
            self?.handle(s, generation: generation, result: result, error: error)
        }, &taskRef) {
            caught(exc, in: .recognitionTask, phase: .cleanup)
            return false
        }
        guard let task = taskRef else { return false }
        s.task = task
        s.mode = .server
        // The on-device attempt still counts against on-device for the next sessions.
        recognitionPolicy.noteOutcome(mode: .onDevice, gotText: false, errorCode: s.lastErrorCode, heardSound: true,
                                      now: CACurrentMediaTime())
        s.lastErrorCode = nil
        log("voice relay: on-device recognition failed; continuing on the server recognizer")
        return true
    }

    private func engineStopped(_ s: Session) {
        guard session === s, !s.ending else { return }
        s.ending = true
        stopAudio(s)
        if let request = s.request, let exc = GMBSpeechRequestEndAudio(request) { caught(exc, in: .endAudio, phase: .cleanup) }
        queue.asyncAfter(deadline: .now() + timing.finalResultWait) { [self] in
            if session === s && !s.completed { complete(s) }
        }
    }

    private func complete(_ s: Session, hintIfEmpty: String? = nil) {
        guard !s.completed else { return }
        s.completed = true
        let text = VoiceRelayTranscript.choose(final: s.finalText, latestPartial: s.latestPartial)
        teardown(s, reason: "complete")
        let before = recognitionPolicy.onDeviceFailures
        recognitionPolicy.noteOutcome(mode: s.mode, gotText: text != nil, errorCode: s.lastErrorCode,
                                      heardSound: s.heardSound, now: CACurrentMediaTime())
        if recognitionPolicy.onDeviceFailures > before {
            log("voice relay: on-device recognition gave no text (\(recognitionPolicy.onDeviceFailures) failure(s)); using the server recognizer for the next sessions")
        }
        let hint = hintIfEmpty ?? s.faultHint ?? VoiceRelayHint.nothingRecognized
        post(s, .finished(text: text, hint: text == nil ? hint : nil))
    }

    private func fail(_ s: Session, hint: String) {
        s.completed = true
        teardown(s, reason: "start failed")
        post(s, .startFailed(hint: hint))
    }

    /// Stops the engine and removes the tap: the input device is released. Both calls are guarded;
    /// an exception here is only logged (the session is ending either way) and the engine is
    /// dropped regardless, so the next session always starts from a fresh engine.
    private func stopAudio(_ s: Session) {
        guard let engine = s.engine else { return }
        if engine.isRunning, let exc = GMBAudioEngineStop(engine) { caught(exc, in: .engineStop, phase: .cleanup) }
        if s.tapInstalled {
            // The node read at begin (never `engine.inputNode` as an unguarded argument here).
            if let input = s.input, let exc = GMBAudioNodeRemoveTap(input, 0) { caught(exc, in: .removeTap, phase: .cleanup) }
            s.tapInstalled = false
        }
        s.engine = nil
        s.input = nil
        if let meter = s.meter {
            log("voice relay: \(meter.summary(sampleRate: s.tapSampleRate)) on \(s.deviceName)")
            s.heardSound = meter.heardSound
            s.meter = nil
        }
    }

    private func teardown(_ s: Session, reason: String) {
        stopAudio(s)
        if let task = s.task, let exc = GMBSpeechTaskCancel(task) { caught(exc, in: .taskCancel, phase: .cleanup) }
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
