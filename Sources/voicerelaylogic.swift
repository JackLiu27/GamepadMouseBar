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
//   - Tap-to-toggle auto-finishes after 2.5 s of silence once speech was heard; every session is
//     capped at 30 s. Leaving stream passthrough cancels the session (nothing is typed).
//   - A button already down when passthrough begins is not a fresh press.
// All times are injected (seconds, any monotonic clock).

enum VoiceRelayTrigger: String, CaseIterable {
    case leftPaddle = "left-paddle"
    case mic = "mic"
    case create = "create-long"
}

enum VoiceRelayFinishReason: String, Equatable {
    case pushToTalkRelease = "ptt-release"
    case toggleStop = "toggle-stop"
    case silence = "silence"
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
    var silenceTimeout: Double = 2.5
    var maxDuration: Double = 30.0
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

    /// A partial / final transcription with new non-empty text arrived: speech was heard.
    mutating func noteSpeech(now: Double) {
        if isListening { lastSpeechAt = now }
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
        switch phase {
        case .idle:
            phase = .listening(.tapToggle)
            sessionSource = .create
            sessionStart = now
            pressHeld = false
            lastSpeechAt = nil
            return [.start(.create)]
        case .listening:
            return beginFinish(.toggleStop, now: now)
        case .finishing:
            return []
        }
    }

    private mutating func checkTimers(now: Double) -> [VoiceRelayCommand] {
        guard case .listening(let mode) = phase else { return [] }
        if now - sessionStart >= timing.maxDuration {
            return beginFinish(.maxDuration, now: now)
        }
        // Silence only ends a hands-free session: a PTT hold lasts as long as the button is down.
        if mode == .tapToggle, let heard = lastSpeechAt, now - heard >= timing.silenceTimeout {
            return beginFinish(.silence, now: now)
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

// MARK: - Final transcript choice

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

// MARK: - User-facing hints (sent as voice_status reason, shown on the PC HUD)

enum VoiceRelayHint {
    static let permissions = "请在 Mac 授权麦克风与语音识别"
    static let microphone = "请在 Mac 授权麦克风"
    static let speech = "请在 Mac 授权语音识别"
    static let recognizerUnavailable = "Mac 语音识别暂不可用"
    static let noInputDevice = "Mac 未找到可用麦克风"
    static let audioStartFailed = "Mac 麦克风启动失败"
    static let nothingRecognized = "未识别到语音"
    static let cancelled = "语音输入已取消"
}
