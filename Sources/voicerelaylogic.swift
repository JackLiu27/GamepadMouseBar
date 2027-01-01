import Foundation

// MARK: - Mac speech relay: pure logic (Foundation only, unit tested by scripts/test-macos.sh)
//
// While a stream client (Nightjar) is frontmost, the PC can't hear the controller mic (Vibepollo
// does not forward it). So the Mac records the DualSense Edge mic itself, recognizes zh-CN with
// SFSpeechRecognizer (voicerelay.swift) and sends the text over Edge Relay (type_text) for the PC
// to type at its caret; voice_status drives the PC HUD.
//
// Triggers in stream passthrough (same hybrid as local Dictation, dictation.swift
// handleVoiceTypingButton):
//   - Left Back Paddle / mic (mute) button:
//       hold >= 0.35 s = push-to-talk: listening starts on press, the release finishes it;
//       tap  <  0.35 s = tap-to-toggle: keeps listening; the next press finishes it.
//   - Create held 2 s: toggles (start tap-to-toggle listening / finish). A short Create press does
//     nothing on the Mac (it belongs to the stream, never ⌘W while streaming). Fn + Create (Edge
//     firmware) and Create + Options never count.
//   - The user decides when dictation ends (PR #24, Jack's rule): push-to-talk listens for as long
//     as the button is held, tap-to-toggle until the next press, whatever the pauses or the length.
//     There is NO silence / initial-silence auto-stop. The only other ends: leaving stream
//     passthrough (cancel: nothing is typed) and the forgotten-mic safety cap maxDuration (10 min,
//     protocol/edge-relay.json "timeouts"). Apple's ~60 s recognition task limit is handled below
//     the machine by seamless task rollover (voicerelay.swift, VoiceRolloverPolicy) and pauses by
//     the transcript accumulator (voicetranscript.swift): the session itself never notices them.
//   - A button already down when passthrough begins is not a fresh press.
// The same machine drives local dictation on the Mac desktop (VoiceLocalEngine.speech): `passthrough`
// then means "local voice input is available" (Mouse Mode active, Accessibility trusted).
// All times are injected (seconds, any monotonic clock).

enum VoiceRelayTrigger: String, CaseIterable {
    case leftPaddle = "left-paddle"
    case mic = "mic"
    case create = "create-long"
}

enum VoiceRelayFinishReason: String, Equatable {
    case pushToTalkRelease = "ptt-release"
    case toggleStop = "toggle-stop"
    /// The forgotten-mic safety cap (VoiceRelayTiming.maxDuration, 10 min).
    case maxDuration = "max-duration"
}

enum VoiceRelayCommand: Equatable {
    /// Start capture + recognition now and send voice_status listening.
    case start(VoiceRelayTrigger)
    /// endAudio, voice_status processing, wait for the final result (<= finalResultWait), then
    /// type_text + voice_status done. Call `finishCompleted` when that is over.
    case finish(VoiceRelayFinishReason)
    /// Stop capture + recognition right away; nothing is typed.
    case cancel(String)
}

/// Which remote voice behaviour the Left Back Paddle has in stream passthrough.
enum VoiceRelayMode: String, CaseIterable {
    /// Default: the Mac recognizes speech and sends type_text (mic button and Create 2 s too).
    case remoteDictation = "remote-dictation"
    /// Opt-out / fallback: the old voice_down / voice_up (PC opens Windows Voice Typing, Win + H).
    /// Only useful when the stream forwards the microphone. Mic button and Create are not relayed.
    case windowsVoiceTyping = "win-h"

    static func from(_ raw: String?) -> VoiceRelayMode {
        raw.flatMap(VoiceRelayMode.init(rawValue:)) ?? .remoteDictation
    }
}

extension SettingsSchema {
    /// VoiceRelayMode raw value; missing / unknown = remote dictation.
    static let edgeRelayVoiceMode = "edgeRelay.voiceMode"
}

struct VoiceRelayTiming {
    var holdThreshold: Double = 0.35
    var createHoldSeconds: Double = 2.0
    /// Forgotten-mic safety cap for both modes (a toggle session nobody stops, a paddle stuck under
    /// something). Never a silence timeout: pauses never end a session.
    var maxDuration: Double = 600.0
    /// After endAudio: wait this long for isFinal, then use the latest non-empty partial.
    var finalResultWait: Double = 1.5
    /// The app normally reports `finishCompleted`; the machine frees itself after this anyway.
    var finishingSafety: Double = 4.0
}

struct VoiceRelayMachine {
    enum Mode: Equatable { case pushToTalk, tapToggle }
    enum Phase: Equatable {
        case idle
        case listening(Mode)
        case finishing
    }

    let timing: VoiceRelayTiming
    private(set) var phase: Phase = .idle
    private(set) var sessionSource: VoiceRelayTrigger? = nil
    private var sessionStart: Double = 0
    private var pressDownAt: Double = 0
    /// The starting press is still down (its release decides PTT vs tap).
    private var pressHeld = false
    private var lastSpeechAt: Double? = nil
    private var finishingSince: Double = 0
    private var was: [VoiceRelayTrigger: Bool] = [:]
    private var createHold: HoldGesture
    private var active = false

    init(timing: VoiceRelayTiming = VoiceRelayTiming()) {
        self.timing = timing
        self.createHold = HoldGesture(holdSeconds: timing.createHoldSeconds)
    }

    var isListening: Bool { if case .listening = phase { return true }; return false }
    var isBusy: Bool { phase != .idle }

    /// One sample per main-loop tick.
    /// - Parameters:
    ///   - passthrough: a stream client is frontmost and remote dictation is enabled / configured.
    ///   - leftPaddle, mic: raw button state merged over the relayed pads.
    ///   - create: Create is down; `createBlocked`: Fn or Options held with it (the press is spent).
    mutating func update(passthrough: Bool, leftPaddle: Bool, mic: Bool, create: Bool,
                         createBlocked: Bool = false, now: Double) -> [VoiceRelayCommand] {
        var out: [VoiceRelayCommand] = []
        guard passthrough else {
            if active {
                active = false
                if phase != .idle { out.append(.cancel("stream passthrough ended")) }
                resetSession()
                was = [:]
                createHold.reset()
            }
            return out
        }
        let down: [VoiceRelayTrigger: Bool] = [.leftPaddle: leftPaddle, .mic: mic]
        if !active {
            // Passthrough just began: whatever is already held is spent, not a fresh press.
            active = true
            was = down
            _ = createHold.update("create", down: create, blocked: true, now: now)
            return out
        }

        if phase == .finishing, now - finishingSince >= timing.finishingSafety {
            resetSession()
        }

        for trigger in [VoiceRelayTrigger.leftPaddle, .mic] {
            let isDown = down[trigger] ?? false
            let wasDown = was[trigger] ?? false
            if isDown && !wasDown { out += press(trigger, now: now) }
            if !isDown && wasDown { out += release(trigger, now: now) }
        }
        was = down

        if createHold.update("create", down: create, blocked: createBlocked, now: now) {
            out += toggleFromCreate(now: now)
        }

        out += checkTimers(now: now)
        return out
    }

    /// A partial / final transcription with new non-empty text arrived: speech was heard
    /// (diagnostics only: silence never ends a session).
    mutating func noteSpeech(now: Double) {
        if isListening { lastSpeechAt = now }
    }

    /// Seconds since the last speech (nil: nothing heard yet this session, or not listening).
    func silence(now: Double) -> Double? {
        guard isListening, let heard = lastSpeechAt else { return nil }
        return now - heard
    }

    /// A toggle trigger outside `update` (local dictation: Create held 2 s is timed by the caller,
    /// which also owns the short-press ⌘W): idle -> start tap-to-toggle, listening -> finish.
    /// Ignored until `update` has seen the context active (it seeds the held buttons and owns the
    /// cancel when the context ends).
    mutating func toggle(_ trigger: VoiceRelayTrigger, now: Double) -> [VoiceRelayCommand] {
        guard active else { return [] }
        switch phase {
        case .idle:
            phase = .listening(.tapToggle)
            sessionSource = trigger
            sessionStart = now
            pressHeld = false
            lastSpeechAt = nil
            return [.start(trigger)]
        case .listening:
            return beginFinish(.toggleStop, now: now)
        case .finishing:
            return []
        }
    }

    /// The app finished the session (text sent, or nothing recognized): ready for the next press.
    mutating func finishCompleted() {
        if phase == .finishing { resetSession() }
    }

    /// The app could not start (permissions, no mic, recognizer unavailable): back to idle. The
    /// release of the press that tried is ignored.
    mutating func startFailed() {
        resetSession()
    }

    /// The app ended the session on its own (recognizer error / final result while still
    /// listening, or the normal end after `.finish`): back to idle from any phase.
    mutating func sessionEnded() {
        resetSession()
    }

    // MARK: private

    private mutating func press(_ trigger: VoiceRelayTrigger, now: Double) -> [VoiceRelayCommand] {
        switch phase {
        case .idle:
            phase = .listening(.pushToTalk)
            sessionSource = trigger
            sessionStart = now
            pressDownAt = now
            pressHeld = true
            lastSpeechAt = nil
            return [.start(trigger)]
        case .listening:
            // Second press (tap-to-toggle, or another button while a PTT hold runs) stops.
            return beginFinish(.toggleStop, now: now)
        case .finishing:
            return []
        }
    }

    private mutating func release(_ trigger: VoiceRelayTrigger, now: Double) -> [VoiceRelayCommand] {
        guard pressHeld, trigger == sessionSource, case .listening(.pushToTalk) = phase else { return [] }
        pressHeld = false
        if now - pressDownAt >= timing.holdThreshold {
            return beginFinish(.pushToTalkRelease, now: now)
        }
        phase = .listening(.tapToggle)
        return []
    }

    private mutating func toggleFromCreate(now: Double) -> [VoiceRelayCommand] {
        toggle(.create, now: now)
    }

    /// Only the safety cap: silence never ends a session, in either mode.
    private mutating func checkTimers(now: Double) -> [VoiceRelayCommand] {
        guard isListening else { return [] }
        if now - sessionStart >= timing.maxDuration {
            return beginFinish(.maxDuration, now: now)
        }
        return []
    }

    private mutating func beginFinish(_ reason: VoiceRelayFinishReason, now: Double) -> [VoiceRelayCommand] {
        phase = .finishing
        finishingSince = now
        pressHeld = false
        return [.finish(reason)]
    }

    private mutating func resetSession() {
        phase = .idle
        sessionSource = nil
        pressHeld = false
        lastSpeechAt = nil
    }
}

// MARK: - On-device vs. server recognition (pure decision; voicerelay.swift acts on it)
//
// On-device recognition (SFSpeechRecognizer.supportsOnDeviceRecognition, e.g. zh-CN on Apple
// Silicon once the Dictation language is downloaded) saves the network round trip and works when
// Apple's servers are slow. It must never make zh-CN worse, so:
//   - it is used only when the recognizer reports support, and not during a server cool-down;
//   - an on-device task that fails while the session is still listening, before anything was
//     recognized, is switched to a server task on the same live audio (once per session);
//   - an on-device session that ends with no text although sound was captured, or with a real
//     (non "no speech" / cancel) error, counts as a failure: the next sessions use the server for
//     30 minutes, after a second failure for the rest of the app run.

enum VoiceRelayRecognitionMode: String, Equatable {
    case onDevice = "on-device"
    case server
}

struct VoiceRelayRecognitionPolicy {
    static let cooldown: Double = 30 * 60
    /// kAFAssistantErrorDomain 1110 "No speech detected"; 301 / 216: the request was cancelled.
    static let benignErrorCodes: Set<Int> = [1110, 301, 216]

    private(set) var onDeviceFailures = 0
    private(set) var serverUntil: Double = -Double.infinity

    func choose(supportsOnDevice: Bool, now: Double) -> VoiceRelayRecognitionMode {
        supportsOnDevice && now >= serverUntil ? .onDevice : .server
    }

    /// Switch a live on-device session to a server task now?
    static func shouldSwitchToServer(mode: VoiceRelayRecognitionMode, listening: Bool, hasText: Bool,
                                     alreadySwitched: Bool, errorCode: Int?) -> Bool {
        guard mode == .onDevice, listening, !hasText, !alreadySwitched else { return false }
        // 301 / 216: we cancelled it. 1110 "No speech detected": a silent pause (sessions no longer
        // stop on silence, so this is routine), nothing to blame on-device for; the task rolls over.
        if let code = errorCode, code == 301 || code == 216 || code == 1110 { return false }
        return true
    }

    /// Session over. `heardSound`: the capture meter saw a real signal (peak above -50 dBFS).
    mutating func noteOutcome(mode: VoiceRelayRecognitionMode, gotText: Bool, errorCode: Int?,
                              heardSound: Bool, now: Double) {
        guard mode == .onDevice else { return }
        if gotText {
            onDeviceFailures = 0
            return
        }
        let realError = errorCode.map { !Self.benignErrorCodes.contains($0) } ?? false
        guard realError || heardSound else { return }   // silence: nothing to blame on-device for
        onDeviceFailures += 1
        serverUntil = onDeviceFailures >= 2 ? Double.infinity : now + Self.cooldown
    }
}

// MARK: - Live caption on the PC HUD ("一边说一边看到字"; pure, voicerelayapp.swift sends)
//
// While listening, every new partial transcript is offered here; what comes out is sent as
// voice_status state=partial (+ session) and shown by the PC as a two-line live caption in its
// Dynamic Island HUD. The Mac draws NOTHING itself in stream passthrough (the Mac screen shows the
// PC's stream, so the PC pill is the only one on the TV: never two overlapping pills).
// Design: the caption is a preview only. The text is still typed exactly once, as one clean
// type_text of the final transcript after the release (no backspace rewriting in the PC field:
// that breaks IMEs, autocomplete in Start / Search / browsers and the undo history).
//   - at most one update per livePreviewMinInterval (0.15 s, ~6.7 / s), only when the text changed;
//   - a change inside the interval is held and sent when the interval is over (poll, every tick),
//     replaced by any newer one meanwhile (the latest text always arrives, nothing queues up);
//   - stop() at finish / cancel / end: nothing pending is sent afterwards, so no partial can follow
//     processing / done / error; begin() at the next start.

struct VoiceRelayPreviewThrottle {
    let minInterval: Double
    private(set) var lastSent: String? = nil
    private var lastSentAt: Double = -Double.infinity
    private var pending: String? = nil
    private(set) var stopped = true

    init(minInterval: Double = EdgeRelaySpeech.livePreviewMinInterval) {
        self.minInterval = minInterval
    }

    /// A session starts listening: updates flow again, nothing was sent yet.
    mutating func begin() {
        lastSent = nil
        lastSentAt = -Double.infinity
        pending = nil
        stopped = false
    }

    /// The session is finishing or over: drop anything pending; nothing is sent until `begin`.
    mutating func stop() {
        pending = nil
        stopped = true
    }

    var hasPending: Bool { pending != nil }

    /// A new partial transcript. Returns the wire text to send now, or nil (stopped, empty,
    /// unchanged, or throttled: then `poll` sends it once the interval is over).
    mutating func offer(_ text: String, now: Double) -> String? {
        guard !stopped, let t = EdgeRelaySpeech.livePreview(text) else { return nil }
        if t == lastSent {
            pending = nil
            return nil
        }
        if now - lastSentAt >= minInterval { return mark(t, now: now) }
        pending = t
        return nil
    }

    /// Every main-loop tick: the held update, once the interval is over.
    mutating func poll(now: Double) -> String? {
        guard !stopped, let t = pending, now - lastSentAt >= minInterval else { return nil }
        pending = nil
        if t == lastSent { return nil }
        return mark(t, now: now)
    }

    private mutating func mark(_ t: String, now: Double) -> String {
        lastSent = t
        lastSentAt = now
        pending = nil
        return t
    }
}

// MARK: - Final transcript choice (single recognition task; sessions use VoiceTranscriptAccumulator)

enum VoiceRelayTranscript {
    /// Text to type: the final result if it arrived, else the latest non-empty partial. Trimmed;
    /// nil when there is nothing to type.
    static func choose(final: String?, latestPartial: String?) -> String? {
        for candidate in [final, latestPartial] {
            if let t = candidate?.trimmingCharacters(in: .whitespacesAndNewlines), !t.isEmpty { return t }
        }
        return nil
    }
}

// MARK: - Capture device choice (CoreAudio facts in, device out; no CoreAudio here)

struct VoiceRelayInputDevice: Equatable {
    let id: UInt32
    let name: String
    let inputChannels: Int
    let outputChannels: Int
}

enum VoiceRelayDeviceChoice {
    /// Device to record from, or nil (then nothing is recorded).
    ///  1. A device whose name contains "DualSense" with input channels and NO output channels:
    ///     the DS5Dongle exposes the mic as its own input-only device, so recording never touches
    ///     the 4-channel speaker / HD haptics output the stream client owns.
    ///  2. Otherwise the system default input, if it has input channels and is not a controller
    ///     device that also has outputs (binding AUHAL input to a combined DualSense device would
    ///     start IO on the device whose output Nightjar is playing HD haptics on).
    static func choose(devices: [VoiceRelayInputDevice], defaultInputID: UInt32) -> VoiceRelayInputDevice? {
        let dualSense = devices.filter {
            $0.name.lowercased().contains("dualsense") && $0.inputChannels > 0 && $0.outputChannels == 0
        }
        if let best = dualSense.first(where: { $0.name.lowercased().contains("edge") }) ?? dualSense.first {
            return best
        }
        guard defaultInputID != 0, let def = devices.first(where: { $0.id == defaultInputID }), def.inputChannels > 0 else {
            return nil
        }
        if def.outputChannels > 0 && ControllerAudio.isController(name: def.name, manufacturer: "", uid: "") { return nil }
        return def
    }
}

// MARK: - AVAudioEngineConfigurationChange handling (pure decision; voicerelay.swift acts on it)
//
// Binding the input unit to the input-only DualSense device (kAudioOutputUnitProperty_CurrentDevice)
// can make AVAudioEngine post a configuration change asynchronously right after start(). Finishing
// the session on every such notification ended dictation before the user could speak (log:
// "audio configuration changed; finishing" then "1110 No speech detected"). So:
//   - stale / completed / ending sessions ignore it;
//   - an engine that is still running ignores it;
//   - a stopped engine gets ONE clean recovery per session (tap reinstalled with the fresh native
//     format on the same recognition request, engine restarted);
//   - the session finishes (endAudio, type what was recognized) only when the device is gone, the
//     recovery budget is used up, or the recovery itself fails.

enum VoiceRelayConfigChangeDecision: Equatable {
    /// Not the current live session (replaced, completed, finish / cancel in progress): do nothing.
    case ignoreStale
    /// The engine is still running: log only, keep listening.
    case ignoreStillRunning
    /// The engine stopped: try the one allowed recovery.
    case recover
    /// Give up: finish the session with whatever was recognized.
    case finish
}

enum VoiceRelayRecoveryResult: Equatable {
    case restarted
    /// The input node reports no channels / no sample rate after the change.
    case invalidFormat
    /// The input unit no longer reported our device and re-binding it failed.
    case bindFailed
    /// engine.start() threw.
    case startFailed
    /// AVFAudio raised an NSException (caught by GMBAudioGuard) while reinstalling the tap / restarting.
    case audioException
}

enum VoiceRelayConfigChange {
    static let maxRecoveries = 1

    static func decide(sessionCurrent: Bool, ending: Bool, completed: Bool, engineRunning: Bool,
                       deviceAvailable: Bool, recoveriesUsed: Int) -> VoiceRelayConfigChangeDecision {
        guard sessionCurrent, !ending, !completed else { return .ignoreStale }
        if engineRunning { return .ignoreStillRunning }
        guard deviceAvailable, recoveriesUsed < maxRecoveries else { return .finish }
        return .recover
    }

    /// true = keep listening; false = finish the session.
    static func keepListening(after result: VoiceRelayRecoveryResult) -> Bool {
        result == .restarted
    }
}

// MARK: - Tap format (pure decision; voicerelay.swift reads the formats and acts on it)
//
// Crash 2026-12-31 00:57:19 (SIGABRT, uncaught 'com.apple.coreaudio.avfaudio'): "Failed to create
// tap due to format mismatch, <2 ch, 44100 Hz>" while the hardware was "2 ch, 48000 Hz". The tap
// format came from inputNode.outputFormat(forBus: 0), the node's CLIENT format. AVAudioEngine
// derives it from the device the input node was created on (the system default input), and the
// relay then re-binds the unit to the DualSense with kAudioOutputUnitProperty_CurrentDevice;
// AVAudioEngine re-syncs the client format only asynchronously, and during a default-input
// change / CADefaultDeviceAggregate rebuild that re-sync can leave the old 44.1 kHz format behind.
// installTap on the input node requires the tap rate to equal the HARDWARE rate, so a stale (but
// perfectly "valid") client format crashes. format: nil does not help: nil means "the bus's
// current output format", i.e. the same stale client format.
//
// Policy: tap only once the formats agree (device side of the AUHAL, AVFAudio's hardware format
// and the node's client format), re-checking briefly while they settle; if they never agree, tap
// with AVFAudio's hardware format (the one installTap is validated against). Unusable formats
// (0 ch, 0 Hz, NaN, absurd values) never reach installTap.

struct VoiceRelayFormatFacts: Equatable {
    let sampleRate: Double
    let channels: Int

    /// What SFSpeech / AVAudioEngine can sensibly record: 8 kHz ... 384 kHz, 1 ... 64 channels.
    var isUsable: Bool {
        sampleRate.isFinite && sampleRate >= 8_000 && sampleRate <= 384_000 && channels >= 1 && channels <= 64
    }

    func matches(_ other: VoiceRelayFormatFacts) -> Bool {
        channels == other.channels && abs(sampleRate - other.sampleRate) < 0.5
    }

    var summary: String {
        let rate = sampleRate.isFinite ? "\(Int(sampleRate.rounded()))" : "\(sampleRate)"
        return "\(channels) ch \(rate) Hz"
    }
}

enum VoiceRelayTapFormatDecision: Equatable {
    /// Formats agree: tap with the node's own output (client) format.
    case useClient
    /// They never agreed: tap with this (AVFAudio hardware) format.
    case useHardware(VoiceRelayFormatFacts)
    /// Not settled yet: check again after `VoiceRelayTapFormat.settleInterval`.
    case wait
    /// No usable hardware format: do not tap (session start fails / recovery fails).
    case invalid
}

enum VoiceRelayTapFormat {
    /// Re-check every 50 ms, at most 6 times (<= 0.3 s added, only when the formats disagree).
    static let settleInterval: Double = 0.05
    static let maxWaits = 6

    /// - Parameters:
    ///   - device: the AUHAL's device-side input format (nil when it could not be read).
    ///   - hardware: inputNode.inputFormat(forBus: 0), what installTap validates against.
    ///   - client: inputNode.outputFormat(forBus: 0).
    ///   - canWait: another settle check is allowed.
    static func decide(device: VoiceRelayFormatFacts?, hardware: VoiceRelayFormatFacts,
                       client: VoiceRelayFormatFacts, canWait: Bool) -> VoiceRelayTapFormatDecision {
        let deviceAgrees = device.map { !$0.isUsable || $0.matches(hardware) } ?? true
        if hardware.isUsable && client.isUsable && client.matches(hardware) && deviceAgrees {
            return .useClient
        }
        if canWait { return .wait }
        return hardware.isUsable ? .useHardware(hardware) : .invalid
    }
}

// MARK: - AVFAudio exceptions (caught by Sources/objc/GMBAudioGuard.m) -> what the session does

enum VoiceRelayAudioCall: String, Equatable, CaseIterable {
    case installTap = "installTap"
    case removeTap = "removeTap"
    case engineStart = "engine.start"
    case engineStop = "engine.stop"
    /// engine.inputNode (creates the AUHAL input unit; raises during device switches).
    case inputNode = "engine.inputNode"
    /// inputNode.audioUnit.
    case audioUnit = "inputNode.audioUnit"
    /// inputFormat(forBus:) / outputFormat(forBus:).
    case formats = "inputNode.formats"
    /// SFSpeechRecognizer(locale:) / SFSpeechRecognizer() / isAvailable.
    case recognizer = "SFSpeechRecognizer"
    /// SFSpeechAudioBufferRecognitionRequest creation / configuration.
    case request = "SFSpeechAudioBufferRecognitionRequest"
    /// recognizer.recognitionTask(with:resultHandler:).
    case recognitionTask = "recognitionTask"
    /// request.append(_:) on the tap thread.
    case append = "request.append"
    /// request.endAudio().
    case endAudio = "request.endAudio"
    /// task.cancel().
    case taskCancel = "task.cancel"
}

/// Where the session was when the exception was caught.
enum VoiceRelayFaultPhase: Equatable {
    /// begin: before the session was listening.
    case starting
    /// Recovery after a configuration change: the session was listening.
    case recovering
    /// The session was listening (tap thread append, recognizer callbacks).
    case listening
    /// stopAudio / teardown, or the defensive removeTap before an install.
    case cleanup
}

enum VoiceRelayFaultOutcome: Equatable {
    /// Tear down, send startFailed -> voice_status error with VoiceRelayHint.audioFault.
    case failStart
    /// Finish: type what was recognized so far, else voice_status error with VoiceRelayHint.audioFault.
    case finishSession
    /// Log only and carry on (the session is ending anyway / nothing was changed).
    case logOnly
}

struct VoiceRelayAudioFault: Equatable {
    let call: VoiceRelayAudioCall
    let name: String
    let reason: String

    var logLine: String {
        let r = reason.trimmingCharacters(in: .whitespacesAndNewlines)
        return "voice relay: AVFAudio exception in \(call.rawValue) caught: \(name.isEmpty ? "-" : name): \(r.isEmpty ? "-" : r)"
    }

    /// removeTap / stop failing changes nothing the session depends on (it is ending, or the
    /// removal was only defensive): log. installTap / start failing means no audio: end it.
    /// endAudio / task.cancel failing: the session is ending already (the final-result timer or
    /// teardown completes it). Anything else while listening: no more audio, finish with what was
    /// recognized so far.
    static func outcome(call: VoiceRelayAudioCall, phase: VoiceRelayFaultPhase) -> VoiceRelayFaultOutcome {
        switch (call, phase) {
        case (_, .cleanup), (.removeTap, _), (.engineStop, _), (.endAudio, _), (.taskCancel, _): return .logOnly
        case (_, .starting): return .failStart
        case (_, .recovering), (_, .listening): return .finishSession
        }
    }
}

// MARK: - Capture level (diagnostics: "No speech detected" with silence vs. with sound)

enum VoiceRelayCaptureLevel {
    /// Peak sample magnitude (linear, 1.0 = full scale) -> dBFS, floored at -160.
    static func dbfs(peak: Float) -> Double {
        guard peak.isFinite, peak > 0 else { return -160 }
        return max(-160, 20 * log10(Double(peak)))
    }

    /// One log line for the end of a session.
    static func summary(buffers: Int, frames: Int, sampleRate: Double, peak: Float) -> String {
        guard buffers > 0 else { return "no audio buffers captured" }
        let seconds = sampleRate > 0 ? Double(frames) / sampleRate : 0
        let db = dbfs(peak: peak)
        let note = db < -60 ? " (silent: mic muted / no signal?)" : ""
        return String(format: "captured %ld buffers (%.1f s), peak %.0f dBFS", buffers, seconds, db) + note
    }
}

// MARK: - User-facing hints (sent as voice_status reason, shown on the PC HUD)

enum VoiceRelayHint {
    static let permissions = "请在 Mac 授权麦克风与语音识别"
    static let microphone = "请在 Mac 授权麦克风"
    static let speech = "请在 Mac 授权语音识别"
    static let recognizerUnavailable = "Mac 语音识别暂不可用"
    static let noInputDevice = "Mac 未找到可用麦克风"
    static let audioStartFailed = "Mac 麦克风启动失败"
    /// AVFAudio raised an exception (caught): the session was stopped, the app keeps running.
    static let audioFault = "Mac 音频异常，已停止语音输入"
    static let nothingRecognized = "未识别到语音"
    static let cancelled = "语音输入已取消"
    /// The recognizer keeps failing right after every (re)start (VoiceTaskFailureBudget).
    static let recognizerFailing = "Mac 语音识别连续失败，已停止"
    /// Permission never asked yet while a stream is fullscreen: the prompt waits on the Mac desktop.
    static let firstUsePermissions = "首次使用需在 Mac 桌面允许麦克风与语音识别权限"
    static let firstUseMicrophone = "首次使用需在 Mac 桌面允许麦克风权限"
    static let firstUseSpeech = "首次使用需在 Mac 桌面允许语音识别权限"
}
