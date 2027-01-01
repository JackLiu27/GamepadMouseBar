import Cocoa
import GameController
import CoreHaptics
import AVFoundation

// MARK: - GamepadMouseBar 操作反馈：DualSense 微震动 + 主机风格轻音效
//
// 重要：只有 GamepadMouseBar 处于「活动」状态（enabled 且前台不是 Nightjar / Moonlight）时才会
// 驱动手柄震动。一旦暂停让权（Nightjar 在前台、手动关闭），立即停止触觉引擎，
// 把 DualSense 的震动完全交给 Nightjar / 游戏。

enum FeedbackKind: String { case click, tick, modeChange, confirm }
enum FeedbackMode: String { case cursor, keyboard, altTab, fullscreenVideo }

final class FeedbackManager {
    static let shared = FeedbackManager()

    static let hapticsKey = "feedback.haptics"
    static let soundsKey = "feedback.sounds"

    private(set) var hapticsOn = true
    private(set) var soundsOn = true
    private var modeOnChime: AVAudioPlayer?
    private var modeOffChime: AVAudioPlayer?
    private var delayedStop: DispatchWorkItem?

    /// true = 让权中（Nightjar / Moonlight 前台或手动关闭），不碰手柄
    private var yielded = true
    /// Stream passthrough (Nightjar etc. frontmost): a hard stop. Unlike `yielded`, nothing lifts
    /// it (not playModeSwitch, not an engine reset): no HD haptics, HID rumble or CoreHaptics.
    private(set) var streamPassthrough = false
    private var mode: FeedbackMode = .cursor
    private var controllers: [GCController] = []

    /// Which controller "triggered" a feedback call that did not name one: AppDelegate returns
    /// the pad whose button / touch went down most recently. Feedback never goes to another pad.
    var padProvider: (() -> GCController?)?
    /// Capability model of a pad (PadRegistry), used to pick the renderer per pad.
    var capabilitiesProvider: ((String) -> PadCapabilities?)?

    // CoreHaptics: one engine per controller, so 2P's feedback stays on 2P.
    private final class EngineSlot {
        let engine: CHHapticEngine
        weak var controller: GCController?
        var running = false
        init(engine: CHHapticEngine, controller: GCController) {
            self.engine = engine
            self.controller = controller
        }
    }
    private var engines: [ObjectIdentifier: EngineSlot] = [:]
    private var engineFailedAt: [ObjectIdentifier: CFTimeInterval] = [:]
    private var lastHapticErrorLog: CFTimeInterval = -100
    private var lastTickAt: CFTimeInterval = -1
    private let tickMinGap: CFTimeInterval = 0.035

    // 音效
    private var players: [FeedbackKind: [AVAudioPlayer]] = [:]
    private var playerIdx: [FeedbackKind: Int] = [:]
    private var lastSoundTickAt: CFTimeInterval = -1

    private init() {
        let d = UserDefaults.standard
        d.register(defaults: [Self.hapticsKey: true, Self.soundsKey: true])
        hapticsOn = d.bool(forKey: Self.hapticsKey)
        soundsOn = d.bool(forKey: Self.soundsKey)
        prepareSounds()
        modeOnChime = try? AVAudioPlayer(data: Self.wav([(587, 0.060, 0.9, 0.008), (880, 0.070, 0.9, 0.008)], decay: 0.020, gap: 0.008))
        modeOffChime = try? AVAudioPlayer(data: Self.wav([(784, 0.060, 0.9, 0.008), (523, 0.080, 0.9, 0.008)], decay: 0.022, gap: 0.008))
        modeOnChime?.volume = 0.28
        modeOffChime?.volume = 0.28
        modeOnChime?.prepareToPlay()
        modeOffChime?.prepareToPlay()
        log("feedback v23: haptics=\(hapticsOn) sounds=\(soundsOn) coreHapticsSupported=\(CHHapticEngine.capabilitiesForHardware().supportsHaptics)")
    }

    // MARK: 菜单开关

    func setHaptics(_ on: Bool) {
        hapticsOn = on; UserDefaults.standard.set(on, forKey: Self.hapticsKey)
        if !on { stopEngines() }
        log("feedback: haptics=\(on)")
    }
    func setSounds(_ on: Bool) {
        soundsOn = on; UserDefaults.standard.set(on, forKey: Self.soundsKey)
        log("feedback: sounds=\(on)")
    }

    // MARK: Stream passthrough

    /// Idempotent. Entering stops every CoreHaptics engine right away (no 0.28 s grace for a mode
    /// chime: the stream owns the pad) and suspends HID rumble, cutting any running pattern short.
    func setStreamPassthrough(_ active: Bool) {
        guard active != streamPassthrough else { return }
        streamPassthrough = active
        DualSenseHIDTouchReader.shared.setRumbleSuspended(active)
        if active {
            delayedStop?.cancel()
            delayedStop = nil
            yielded = true
            stopEngines()
            log("feedback: stream passthrough; haptic engines stopped, HID rumble suspended")
        } else {
            log("feedback: stream passthrough ended; haptics resume when active")
        }
    }

    // MARK: 状态同步（每帧调用，开销极小）

    func sync(active: Bool, controllers: [GCController], mode newMode: FeedbackMode) {
        self.controllers = controllers
        let nowYielded = !active
        if nowYielded != yielded {
            yielded = nowYielded
            if yielded {
                // 模式切换的 哒-哒 / 嗡— 需要引擎再跑一小会儿，不能立刻让权掐断。
                delayedStop?.cancel()
                let work = DispatchWorkItem { [weak self] in
                    guard let self, self.yielded else { return }
                    self.stopEngines()
                }
                delayedStop = work
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.28, execute: work)
            } else {
                delayedStop?.cancel()
            }
        }
        if !engines.isEmpty {
            // 手柄断开：丢弃它的引擎，重连后再懒创建
            let live = Set(controllers.map { ObjectIdentifier($0) })
            for (key, slot) in engines where !live.contains(key) || slot.controller == nil {
                engines.removeValue(forKey: key)
            }
        }
        if newMode != mode {
            let old = mode
            mode = newMode
            if !yielded {
                play(.modeChange)
                log("feedback: mode \(old.rawValue) -> \(newMode.rawValue)")
            }
        }
    }

    // MARK: 触发反馈

    private func target(_ pad: GCController?) -> GCController? {
        if let pad { return pad }
        return padProvider?()
    }

    /// Intent -> renderer chosen per pad capability (FeedbackRouting): HD haptics on the pad's own
    /// 4-channel audio device (DS5Dongle / wired), else HID rumble on its DualSense, else CoreHaptics
    /// on that same controller, else nothing. Never another pad.
    private func playOn(_ pad: GCController?, intent: FeedbackIntent, haptics events: [CHHapticEvent], label: String) {
        guard !streamPassthrough, let c = target(pad) else { return }
        let id = gcPadID(c)
        let audio = ControllerAudioManager.shared
        let caps = capabilitiesProvider?(id)
        let renderer = caps == nil ? FeedbackRenderer.hidRumble
            : FeedbackRouting.renderer(for: caps, hapticsOn: true, audioReady: audio.hapticsReady(padID: id))
        if renderer == .audioHaptics && audio.play(intent, padID: id) { return }
        if renderer != .none || caps == nil {
            if DualSenseHIDTouchReader.shared.pulse(Self.rumble(for: intent), padID: id) { return }
        }
        if c.haptics != nil { playHapticEvents(events, on: c, label: label) }
    }

    private static func rumble(for intent: FeedbackIntent) -> RumblePattern {
        switch intent {
        case .mouseOn: return .mouseOn
        case .gamepadMode: return .gamepadMode
        case .voiceOn: return .voiceOn
        case .voiceOff: return .voiceOff
        case .appLaunch: return .appLaunch
        case .thock: return .thock
        case .click, .tick, .confirm, .modeChange: return .click
        }
    }

    private static func intent(for kind: FeedbackKind) -> FeedbackIntent {
        switch kind {
        case .click: return .click
        case .tick: return .tick
        case .modeChange: return .modeChange
        case .confirm: return .confirm
        }
    }

    /// 模式切换必须双向都有反馈：进入 Gamepad Mode 时引擎马上会让权，所以这里临时解除 yield。
    func playModeSwitch(mouseOn: Bool, pad: GCController? = nil) {
        guard !streamPassthrough else { return }
        delayedStop?.cancel()
        yielded = false
        if hapticsOn {
            if mouseOn {
                playOn(pad, intent: .mouseOn, haptics: [
                    transient(0, 1.0, 1.0), continuous(0, 0.038, 0.90, 0.92),
                    transient(0.103, 1.0, 1.0), continuous(0.103, 0.052, 1.0, 0.95),
                ], label: "mode-on")
            } else {
                playOn(pad, intent: .gamepadMode, haptics: [transient(0, 1.0, 0.90), continuous(0, 0.075, 0.95, 0.85)], label: "mode-off")
            }
        }
        if soundsOn {
            if let player = mouseOn ? modeOnChime : modeOffChime, let exc = GMBAudioPlayerRestart(player) {
                log("feedback: mode chime exception \(exc.name.rawValue): \(exc.reason ?? "-")")
            }
        }
    }

    /// "Accessibility permission lost": three soft settles (AccessibilityAlertHaptic). Plays even
    /// while yielded (mouse mode off), like playModeSwitch, but never in stream passthrough (the
    /// stream owns the pad) and only if haptics are on. No sound: a chime here could land on the
    /// controller / TV audio route the voice relay uses.
    func playAccessibilityAlert(pad: GCController?) {
        guard !streamPassthrough, hapticsOn, let pad else { return }
        for offset in AccessibilityAlertHaptic.pulseOffsets {
            let fire = { [weak self, weak pad] in
                guard let self, let pad, !self.streamPassthrough, self.hapticsOn else { return }
                self.delayedStop?.cancel()
                self.yielded = false
                self.playOn(pad, intent: AccessibilityAlertHaptic.intent,
                            haptics: [self.transient(0, 0.75, 0.6), self.continuous(0, 0.06, 0.6, 0.5)], label: "ax-alert")
            }
            if offset <= 0 { fire() } else { DispatchQueue.main.asyncAfter(deadline: .now() + offset, execute: fire) }
        }
    }

    func playVoiceOn(pad: GCController? = nil) {
        guard !yielded else { return }
        if hapticsOn {
            playOn(pad, intent: .voiceOn, haptics: [transient(0, 1.0, 1.0), continuous(0, 0.028, 0.85, 0.95)], label: "voiceOn")
        }
        if soundsOn { playSound(.confirm) }
    }

    func playVoiceOff(pad: GCController? = nil) {
        guard !yielded else { return }
        if hapticsOn {
            playOn(pad, intent: .voiceOff, haptics: [transient(0, 0.80, 0.85), continuous(0, 0.030, 0.70, 0.85)], label: "voiceOff")
        }
        if soundsOn { playSound(.confirm) }
    }

    /// Dictation start / done / error with the SAME table the PC plays for remote dictation
    /// (VoiceHapticPatterns, protocol/edge-relay.json "voice_haptics"): start = voiceOn, done =
    /// voiceOff, error / cancel = two voiceOff settles 0.12 s apart. Local dictation only: playOn
    /// never touches the pad in stream passthrough (the PC gives these taps there).
    func playVoiceCue(_ cue: VoiceHapticCue, pad: GCController? = nil) {
        guard !yielded else { return }
        if hapticsOn {
            for pulse in VoiceHapticPatterns.pulses(cue) {
                let fire = { [weak self] in
                    guard let self, !self.streamPassthrough, self.hapticsOn else { return }
                    let events = pulse.intent == .voiceOn
                        ? [self.transient(0, 1.0, 1.0), self.continuous(0, 0.028, 0.85, 0.95)]
                        : [self.transient(0, 0.80, 0.85), self.continuous(0, 0.030, 0.70, 0.85)]
                    self.playOn(pad, intent: pulse.intent, haptics: events, label: "voice-\(cue.rawValue)")
                }
                if pulse.offset <= 0 { fire() } else { DispatchQueue.main.asyncAfter(deadline: .now() + pulse.offset, execute: fire) }
            }
        }
        if soundsOn && cue != .error { playSound(.confirm) }
    }

    func playAppLaunch(pad: GCController? = nil) {
        guard !yielded else { return }
        if hapticsOn {
            playOn(pad, intent: .appLaunch, haptics: [transient(0, 1.0, 1.0), continuous(0, 0.032, 0.88, 0.95)], label: "appLaunch")
        }
        if soundsOn { playSound(.confirm) }
    }

    /// Legacy convenience: still used as a fallback for .thock intent.
    func playThock(pad: GCController? = nil) {
        guard !yielded else { return }
        if hapticsOn {
            playOn(pad, intent: .thock, haptics: [transient(0, 1.0, 1.0), continuous(0, 0.032, 0.88, 0.95)], label: "thock")
        }
        if soundsOn { playSound(.confirm) }
    }

    /// haptic=false：只播音效，不震动（v21 精简震动）
    func play(_ kind: FeedbackKind, haptic: Bool = true, pad: GCController? = nil) {
        guard !yielded else { return }
        let now = CACurrentMediaTime()
        if kind == .tick {
            if lastTickAt >= 0 && now - lastTickAt < tickMinGap { return }
            lastTickAt = now
        }
        if hapticsOn && haptic { playOn(pad, intent: Self.intent(for: kind), haptics: events(for: kind), label: kind.rawValue) }
        if soundsOn {
            if kind == .tick {
                if lastSoundTickAt < 0 || now - lastSoundTickAt >= tickMinGap { lastSoundTickAt = now; playSound(kind) }
            } else { playSound(kind) }
        }
    }

    // MARK: CoreHaptics

    private func ensureEngine(for c: GCController) -> EngineSlot? {
        guard !streamPassthrough else { return nil }
        let key = ObjectIdentifier(c)
        if let slot = engines[key], slot.controller != nil {
            if !slot.running {
                do { try slot.engine.start(); slot.running = true } catch { noteHapticError("restart", error); return nil }
            }
            return slot
        }
        let now = CACurrentMediaTime()
        if let failed = engineFailedAt[key], now - failed < 2.0 { return nil }    // 失败后稍等再试，避免刷日志
        guard let h = c.haptics else { return nil }
        guard let e = h.createEngine(withLocality: .default) else { engineFailedAt[key] = now; return nil }
        e.playsHapticsOnly = true
        e.isAutoShutdownEnabled = true
        let slot = EngineSlot(engine: e, controller: c)
        e.resetHandler = { [weak self, weak slot] in
            DispatchQueue.main.async {
                guard let self = self, let slot = slot, self.engines[key] === slot else { return }
                slot.running = false
                guard !self.yielded, !self.streamPassthrough, self.hapticsOn else { return }
                do { try slot.engine.start(); slot.running = true } catch { self.noteHapticError("reset-restart", error) }
            }
        }
        e.stoppedHandler = { [weak self, weak slot] reason in
            DispatchQueue.main.async {
                guard let self = self, let slot = slot, self.engines[key] === slot else { return }
                slot.running = false
                if reason == .gameControllerDisconnect || reason == .systemError {
                    self.engines.removeValue(forKey: key)
                }
            }
        }
        do { try e.start() } catch { noteHapticError("start", error); engineFailedAt[key] = now; return nil }
        slot.running = true
        engines[key] = slot
        engineFailedAt.removeValue(forKey: key)
        return slot
    }

    private func stopEngines() {
        for slot in engines.values {
            slot.engine.stop(completionHandler: nil)
            slot.running = false
        }
    }

    private func noteHapticError(_ where_: String, _ error: Error) {
        let now = CACurrentMediaTime()
        if now - lastHapticErrorLog >= 30 { lastHapticErrorLog = now; log("feedback: haptic engine \(where_) error: \(error.localizedDescription)") }
    }

    private func transient(_ t: TimeInterval, _ intensity: Float, _ sharpness: Float) -> CHHapticEvent {
        CHHapticEvent(eventType: .hapticTransient, parameters: [
            CHHapticEventParameter(parameterID: .hapticIntensity, value: intensity),
            CHHapticEventParameter(parameterID: .hapticSharpness, value: sharpness),
        ], relativeTime: t)
    }
    private func continuous(_ t: TimeInterval, _ dur: TimeInterval, _ intensity: Float, _ sharpness: Float) -> CHHapticEvent {
        CHHapticEvent(eventType: .hapticContinuous, parameters: [
            CHHapticEventParameter(parameterID: .hapticIntensity, value: intensity),
            CHHapticEventParameter(parameterID: .hapticSharpness, value: sharpness),
        ], relativeTime: t, duration: dur)
    }

    private func events(for kind: FeedbackKind) -> [CHHapticEvent] {
        switch kind {
        // v20: 更轻、更短促的微触感，全部只用 transient，没有任何 continuous 余震
        case .click:      return [transient(0, 0.85, 0.95), continuous(0, 0.024, 0.72, 0.90)]
        case .tick:       return [transient(0, 0.85, 0.90)]
        case .modeChange: return [transient(0, 1.0, 1.0), continuous(0, 0.038, 0.90, 0.92)]
        case .confirm:    return [transient(0, 0.85, 0.95), continuous(0, 0.024, 0.72, 0.90)]
        }
    }

    private func playHapticEvents(_ events: [CHHapticEvent], on c: GCController, label: String) {
        guard let slot = ensureEngine(for: c) else { return }
        do {
            let pattern = try CHHapticPattern(events: events, parameters: [])
            let player = try slot.engine.makePlayer(with: pattern)
            try player.start(atTime: CHHapticTimeImmediate)
        } catch {
            noteHapticError("play \(label)", error)
            slot.running = false
        }
    }

    // MARK: 轻音效（内存合成 WAV，AVAudioPlayer 播放，不改动系统音频会话 / 输出设备）

    private func playSound(_ kind: FeedbackKind) {
        guard var pool = players[kind], !pool.isEmpty else { return }
        let i = (playerIdx[kind] ?? 0) % pool.count
        playerIdx[kind] = i + 1
        let p = pool[i]
        // Guarded (GMBAudioGuard): an AVAudioPlayer raise on an output-device change only costs the click.
        if let exc = GMBAudioPlayerRestart(p) { log("feedback: sound \(kind) exception \(exc.name.rawValue): \(exc.reason ?? "-")") }
        pool[i] = p
    }

    private func prepareSounds() {
        let specs: [(FeedbackKind, Data)] = [
            (.click, Self.wav([(1900, 0.030, 1.0, 0.004)], decay: 0.007)),
            (.tick, Self.wav([(3300, 0.016, 0.8, 0.002)], decay: 0.0035)),
            (.modeChange, Self.wav([(1320, 0.045, 0.9, 0.004), (1980, 0.070, 0.9, 0.004)], decay: 0.018, gap: 0.012)),
            (.confirm, Self.wav([(520, 0.060, 0.9, 0.004), (260, 0.060, 0.5, 0.0)], decay: 0.020)),
        ]
        for (k, data) in specs {
            var pool: [AVAudioPlayer] = []
            for _ in 0..<3 {
                if let p = try? AVAudioPlayer(data: data) { p.volume = 0.25; p.prepareToPlay(); pool.append(p) }
            }
            players[k] = pool
        }
    }

    /// 合成 16-bit 单声道 WAV。tones: (频率 Hz, 时长 s, 振幅, 起音 s)；多段按顺序拼接（可重叠叠加用同起点不支持，简单顺序即可）
    static func wav(_ tones: [(Double, Double, Double, Double)], decay: Double, gap: Double = 0, rate: Int = 44100) -> Data {
        var samples: [Int16] = []
        for (idx, t) in tones.enumerated() {
            let (freq, dur, amp, attack) = t
            let n = Int(dur * Double(rate))
            let base = samples.count
            // 同起点叠加：confirm 的第二段与第一段叠加
            let overlay = (tones.count == 2 && idx == 1 && freq < 600)
            for i in 0..<n {
                let time = Double(i) / Double(rate)
                let env = min(1.0, attack > 0 ? time / attack : 1.0) * exp(-time / decay)
                let v = sin(2 * Double.pi * freq * time) * env * amp * 0.6
                if overlay {
                    let j = i
                    if j < samples.count { samples[j] = Int16(max(-32767, min(32767, Int(samples[j]) + Int(v * 32767)))) }
                } else {
                    samples.append(Int16(max(-32767, min(32767, Int(v * 32767)))))
                }
            }
            _ = base
            if gap > 0 && idx < tones.count - 1 { samples.append(contentsOf: [Int16](repeating: 0, count: Int(gap * Double(rate)))) }
        }
        var d = Data()
        func u32(_ v: UInt32) { var x = v.littleEndian; d.append(Data(bytes: &x, count: 4)) }
        func u16(_ v: UInt16) { var x = v.littleEndian; d.append(Data(bytes: &x, count: 2)) }
        let dataSize = UInt32(samples.count * 2)
        d.append("RIFF".data(using: .ascii)!); u32(36 + dataSize); d.append("WAVE".data(using: .ascii)!)
        d.append("fmt ".data(using: .ascii)!); u32(16); u16(1); u16(1); u32(UInt32(rate)); u32(UInt32(rate * 2)); u16(2); u16(16)
        d.append("data".data(using: .ascii)!); u32(dataSize)
        for s in samples { var x = s.littleEndian; d.append(Data(bytes: &x, count: 2)) }
        return d
    }
}

extension AppDelegate {
    /// 当前手柄鼠标模式（用于模式切换反馈）
    var feedbackMode: FeedbackMode {
        if builtinKeyboardVisible { return .keyboard }
        if altTabPanelCache { return .altTab }
        if fullscreenVideoCache && lastDpadMode == .fullscreenVideo { return .fullscreenVideo }
        return .cursor
    }

    func syncFeedback() {
        FeedbackManager.shared.sync(active: isActive && !controllers.isEmpty, controllers: controllers, mode: feedbackMode)
    }
}
