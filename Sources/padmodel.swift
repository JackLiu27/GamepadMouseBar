import Foundation

// MARK: - Layered controller model (pure logic, Foundation only; unit tested by scripts/test-macos.sh)
//
//   Transport ─▶ Identity & dedup ─▶ Capabilities ─▶ Normalized input + Seats ─▶ Intents ─▶ Outputs
//
// The Windows port lives in windows/src/GamepadMouseBar.Core/PadModel.cs with the same rules and
// test vectors. See docs/architecture.md.
//
// DS5Dongle (Raspberry Pi Pico 2 W running awalol/DS5Dongle) is the first-class path: it presents the
// controller over USB with its 4-channel audio (HD haptics on channels 3/4) and the built-in mic.
// Until the hardware is tested it cannot be told apart from a plain wired DualSense, which has the
// same capabilities, so both are "wired-class" and labelled "有线 / DS5Dongle".

// MARK: Layer 1: transport

enum PadTransport: String, CaseIterable {
    case dongleUSB       // DS5Dongle (detected by product / manufacturer strings, see TransportClassifier)
    case usb             // plain wired DualSense (same capabilities as the dongle)
    case bluetooth
    case streamVirtual   // virtual pad created by a streaming host (Vibepollo / Sunshine on the PC)
    case xinput
    case gameController  // macOS GameController-only pad (Xbox, Joy-Con, …)

    var isWiredClass: Bool { self == .dongleUSB || self == .usb }

    /// Higher wins when the same physical controller shows up on two transports at once.
    var priority: Int {
        switch self {
        case .dongleUSB: return 5
        case .usb: return 4
        case .bluetooth: return 3
        case .gameController: return 2
        case .streamVirtual: return 1
        case .xinput: return 0
        }
    }

    func label(chinese: Bool) -> String {
        switch self {
        case .dongleUSB, .usb: return chinese ? "有线 / DS5Dongle" : "Wired / DS5Dongle"
        case .bluetooth: return chinese ? "蓝牙" : "Bluetooth"
        case .streamVirtual: return chinese ? "串流虚拟手柄" : "Stream (virtual)"
        case .xinput: return "XInput"
        case .gameController: return chinese ? "无线" : "Wireless"
        }
    }
}

enum PadFamily: String {
    case dualSenseEdge, dualSense, xbox, joyCon, other

    var isDualSense: Bool { self == .dualSense || self == .dualSenseEdge }
}

struct TransportClassifier {
    /// Strings that identify a DS5Dongle. 🧪 Unconfirmed until the Pico 2 W arrives: the firmware may
    /// keep Sony's strings, in which case it is indistinguishable from a wired DualSense (same
    /// capabilities, so nothing is lost). Extend this list after the first hardware log.
    static let dongleMarkers = ["ds5dongle", "ds5 dongle", "pico", "raspberry", "awalol"]
    /// Windows / IOKit device-path or product markers of virtual pads created by streaming hosts.
    static let virtualMarkers = ["vibepollo", "sunshine", "vhf", "virtual", "root#", "swd#", "vigem"]

    struct Input {
        var transportProperty: String = ""   // IOKit kIOHIDTransportKey ("USB", "Bluetooth", …)
        var devicePath: String = ""           // Windows HID path
        var product: String = ""
        var manufacturer: String = ""
        var isXInput = false
        var isGameControllerOnly = false
    }

    /// Returns the transport and whether it was confirmed by a hard signal (true) or inferred.
    static func classify(_ i: Input) -> (transport: PadTransport, confirmed: Bool) {
        if i.isXInput { return (.xinput, true) }
        if i.isGameControllerOnly { return (.gameController, true) }
        let strings = (i.product + " " + i.manufacturer).lowercased()
        let path = i.devicePath.lowercased()
        let transport = i.transportProperty.lowercased()
        if virtualMarkers.contains(where: { strings.contains($0) || path.contains($0) }) || transport.contains("virtual") {
            return (.streamVirtual, true)
        }
        if transport.contains("bluetooth") || path.contains("00001124-0000-1000-8000-00805f9b34fb") || path.contains("bthenum") {
            return (.bluetooth, true)
        }
        let wired = transport.contains("usb") || path.contains("&mi_") || path.contains("usb#")
        if wired {
            if dongleMarkers.contains(where: { strings.contains($0) }) { return (.dongleUSB, false) }
            return (.usb, true)
        }
        if !path.isEmpty {
            // A Windows HID path that is neither Bluetooth nor a USB composite function: in this
            // setup that is the streamed virtual DualSense.
            return (.streamVirtual, false)
        }
        return (.usb, false)
    }
}

// MARK: Layer 2: identity & dedup

enum PadIdentity {
    /// "a0:ab:51:12:34:56" / "A0AB51123456" / "a0-ab-51-12-34-56" -> "a0ab51123456"; nil unless 12 hex digits.
    static func normalizeMAC(_ raw: String?) -> String? {
        guard let raw else { return nil }
        let hex = raw.lowercased().filter { $0.isHexDigit }
        guard hex.count == 12, hex != "000000000000", hex != "ffffffffffff" else { return nil }
        return hex
    }

    /// DualSense feature report 0x09 (pairing info): bytes 1...6 hold the MAC, least significant first.
    static func macFromPairingReport(_ report: [UInt8]) -> String? {
        guard report.count >= 7, report[0] == 0x09 else { return nil }
        let bytes = report[1...6].reversed()
        return normalizeMAC(bytes.map { String(format: "%02x", $0) }.joined())
    }

    /// Identity priority: MAC (same on Bluetooth and USB / DS5Dongle) > serial > model fallback.
    static func stableKey(mac: String?, serial: String?, family: PadFamily, fallback: String) -> String {
        if let m = normalizeMAC(mac) { return "mac:" + m }
        if let m = normalizeMAC(serial) { return "mac:" + m }   // Bluetooth HID serial is usually the MAC
        if let s = serial?.trimmingCharacters(in: .whitespacesAndNewlines), !s.isEmpty { return "serial:" + s.lowercased() }
        return "model:" + family.rawValue + ":" + fallback
    }

    static func hasHardIdentity(_ key: String) -> Bool { key.hasPrefix("mac:") || key.hasPrefix("serial:") }
}

/// Keeps one identity per physical controller across reconnects and transport switches.
/// Documented fallback when the MAC is unavailable: a pad without a hard identity inherits the key
/// of the one recently departed controller of the same family (within `grace`), provided exactly
/// one such controller departed and no other unidentified pad of that family is connected.
final class IdentityResolver {
    static let grace: Double = 30

    struct Departed { let key: String; let family: PadFamily; let transport: PadTransport; let at: Double }

    private var keys: [String: String] = [:]
    private var families: [String: PadFamily] = [:]
    private var transports: [String: PadTransport] = [:]
    private var departed: [Departed] = []
    private(set) var log: [String] = []

    /// Called every update for every connected source.
    @discardableResult
    func resolve(id: String, mac: String?, serial: String?, family: PadFamily, transport: PadTransport,
                 fallback: String, now: Double) -> String {
        departed.removeAll { now - $0.at > Self.grace }
        let proposed = PadIdentity.stableKey(mac: mac, serial: serial, family: family, fallback: fallback)
        if let existing = keys[id] {
            // A hard identity that shows up later replaces an inherited / model key.
            if PadIdentity.hasHardIdentity(proposed) && existing != proposed {
                keys[id] = proposed
                note("\(id): identity refined \(existing) -> \(proposed)")
            }
            transports[id] = transport
            families[id] = family
            return keys[id]!
        }
        var key = proposed
        if !PadIdentity.hasHardIdentity(proposed) {
            let candidates = departed.filter { $0.family == family }
            let otherUnidentified = keys.contains { entry in
                entry.key != id && families[entry.key] == family && !PadIdentity.hasHardIdentity(entry.value)
            }
            if candidates.count == 1 && !otherUnidentified {
                key = candidates[0].key
                note("\(id): no MAC, inherited \(key) from the \(family.rawValue) that left \(candidates[0].transport.rawValue)")
            }
        }
        if let d = departed.first(where: { $0.key == key }), d.transport != transport {
            note("\(id): \(key) switched \(d.transport.rawValue) -> \(transport.rawValue)")
        }
        departed.removeAll { $0.key == key }
        keys[id] = key
        families[id] = family
        transports[id] = transport
        return key
    }

    func depart(id: String, now: Double) {
        guard let key = keys.removeValue(forKey: id) else { return }
        let family = families.removeValue(forKey: id) ?? .other
        let transport = transports.removeValue(forKey: id) ?? .usb
        departed.removeAll { $0.key == key }
        departed.append(Departed(key: key, family: family, transport: transport, at: now))
    }

    func key(for id: String) -> String? { keys[id] }

    /// Departed transport for `key` (used to detect a Bluetooth <-> wired switch).
    func departedTransport(for key: String) -> PadTransport? { departed.first { $0.key == key }?.transport }

    func drainLog() -> [String] { defer { log.removeAll() }; return log }

    private func note(_ s: String) { log.append(s) }
}

/// When one physical controller is visible on two transports at once (e.g. Bluetooth and a cable /
/// DS5Dongle), only the best source is used; the others are shadows.
enum SourceDedup {
    struct Source: Equatable { let id: String; let key: String; let transport: PadTransport }

    /// Returns the ids to use, in the original order. Only hard identities (MAC / serial) are
    /// merged: two pads that merely share a model key (e.g. a stale and a fresh Vibepollo virtual
    /// DualSense, neither with a MAC) are different sources and both stay visible.
    static func active(_ sources: [Source]) -> [String] {
        var best: [String: Source] = [:]
        for s in sources where PadIdentity.hasHardIdentity(s.key) {
            if let b = best[s.key], b.transport.priority >= s.transport.priority { continue }
            best[s.key] = s
        }
        let keep = Set(best.values.map { $0.id })
        return sources.filter { !PadIdentity.hasHardIdentity($0.key) || keep.contains($0.id) }.map { $0.id }
    }
}

// MARK: Layer 3: capabilities

enum CapabilityReason: String {
    case needsWired, notEdge, edgeNotForwarded, notDualSense, streamUntested, streamDependsOnHost, noAudioDevice,
         notReported, notImplemented

    func text(chinese: Bool) -> String {
        switch self {
        case .needsWired: return chinese ? "需要 DS5Dongle 或 USB 有线连接" : "Requires DS5Dongle or a wired USB connection"
        case .notEdge: return chinese ? "仅 DualSense Edge 支持" : "DualSense Edge only"
        case .edgeNotForwarded:
            return chinese ? "当前连接显示为普通 DualSense（0x0CE6），收不到 Edge 的 Fn / 背键：需要 DS5Dongle 或 USB 有线连接的 Edge"
                : "This connection shows a standard DualSense (0x0CE6) without Edge Fn / back paddles: requires DS5Dongle or a wired USB Edge"
        case .notDualSense: return chinese ? "此手柄不支持" : "Not available on this controller"
        case .streamUntested: return chinese ? "串流虚拟手柄：待实测" : "Streamed virtual pad: not tested yet"
        case .streamDependsOnHost: return chinese ? "取决于串流主机是否转发" : "Depends on the streaming host"
        case .noAudioDevice: return chinese ? "未找到手柄的音频设备" : "Controller audio device not found"
        case .notReported: return chinese ? "手柄未上报" : "Not reported by the controller"
        case .notImplemented: return chinese ? "暂不支持" : "Not supported yet"
        }
    }
}

enum CapabilityLevel: Equatable {
    case confirmed
    case inferred
    case unavailable(CapabilityReason)

    var usable: Bool { if case .unavailable = self { return false } else { return true } }
}

enum CapabilityKind: String, CaseIterable {
    case buttons, touchpad, edgeExtras, micButton, audioHaptics, builtInMic, battery, hidRumble, coreHaptics

    func title(chinese: Bool) -> String {
        switch self {
        case .buttons: return chinese ? "按键与摇杆" : "Buttons & sticks"
        case .touchpad: return chinese ? "触控板" : "Touchpad"
        case .edgeExtras: return chinese ? "背键与 Fn" : "Back paddles & Fn"
        case .micButton: return chinese ? "麦克风键" : "Mic button"
        case .audioHaptics: return chinese ? "HD 触感（四声道音频）" : "HD haptics (4-channel audio)"
        case .builtInMic: return chinese ? "手柄麦克风" : "Built-in microphone"
        case .battery: return chinese ? "电量" : "Battery"
        case .hidRumble: return chinese ? "震动" : "Rumble"
        case .coreHaptics: return chinese ? "系统触感" : "System haptics"
        }
    }
}

/// What has actually been seen on this pad. Observations can only upgrade a capability.
struct PadObservations: Equatable {
    var sawEdgeBits = false
    var sawTouch = false
    var hapticAudioOutput = false   // its own audio device has >= 4 output channels and is bound
    var micInput = false            // its own audio device has an input stream
    var batteryReported = false
    var hidLive = false             // HID reports arrive (rumble output reports can be written)
    var hasGameControllerHaptics = false
}

struct PadCapabilities: Equatable {
    let transport: PadTransport
    let family: PadFamily
    private(set) var levels: [CapabilityKind: CapabilityLevel] = [:]

    func level(_ kind: CapabilityKind) -> CapabilityLevel { levels[kind] ?? .unavailable(.notImplemented) }

    static func derive(family rawFamily: PadFamily, transport: PadTransport, observed o: PadObservations) -> PadCapabilities {
        // A "plain" DualSense that reports Edge bits is an Edge (some stacks report the 0CE6 PID).
        let family: PadFamily = (rawFamily == .dualSense && o.sawEdgeBits) ? .dualSenseEdge : rawFamily
        var c = PadCapabilities(transport: transport, family: family)
        let ds = family.isDualSense
        let stream = transport == .streamVirtual
        let wired = transport.isWiredClass

        c.levels[.buttons] = .confirmed
        c.levels[.touchpad] = !ds ? .unavailable(.notDualSense)
            : o.sawTouch ? .confirmed : stream ? .inferred : .confirmed
        // A streamed pad that reports as a plain DualSense (Vibepollo 0x0CE6) may be an Edge whose Fn /
        // paddle bits are simply not forwarded: say so instead of "Edge only".
        c.levels[.edgeExtras] = family != .dualSenseEdge ? .unavailable(stream && ds ? .edgeNotForwarded : .notEdge)
            : o.sawEdgeBits ? .confirmed : stream ? .unavailable(.streamDependsOnHost) : .inferred
        c.levels[.micButton] = !ds ? .unavailable(.notDualSense) : stream ? .inferred : .confirmed

        // HD haptics / mic need the controller's own audio device (wired-class today). The stream
        // case stays an observation away from "inferred": if a virtual pad ever brings an audio
        // endpoint, live testing will show it here instead of being ruled out in code.
        if !ds {
            c.levels[.audioHaptics] = .unavailable(.notDualSense)
            c.levels[.builtInMic] = .unavailable(.notDualSense)
        } else if o.hapticAudioOutput {
            c.levels[.audioHaptics] = wired ? .confirmed : .inferred
        } else {
            c.levels[.audioHaptics] = .unavailable(wired ? .noAudioDevice : stream ? .streamUntested : .needsWired)
        }
        if ds {
            c.levels[.builtInMic] = o.micInput ? (wired ? .confirmed : .inferred)
                : .unavailable(wired ? .noAudioDevice : stream ? .streamUntested : .needsWired)
        }

        c.levels[.battery] = o.batteryReported ? .confirmed
            : (ds && !stream) || transport == .gameController ? .inferred : .unavailable(.notReported)
        c.levels[.hidRumble] = !ds ? .unavailable(.notDualSense)
            : o.hidLive ? (stream ? .inferred : .confirmed) : .unavailable(.notReported)
        c.levels[.coreHaptics] = o.hasGameControllerHaptics ? .confirmed : .unavailable(.notReported)
        return c
    }

    private init(transport: PadTransport, family: PadFamily) {
        self.transport = transport
        self.family = family
    }

    /// One human-readable line per capability, e.g. "HD 触感（四声道音频）: 需要 DS5Dongle 或 USB 有线连接".
    func describe(chinese: Bool) -> [(kind: CapabilityKind, text: String, usable: Bool)] {
        CapabilityKind.allCases.compactMap { kind in
            if kind == .coreHaptics && family.isDualSense { return nil }   // DualSense uses HID / audio
            let lvl = level(kind)
            let title = kind.title(chinese: chinese)
            switch lvl {
            case .confirmed: return (kind, title, true)
            case .inferred: return (kind, title + (chinese ? "（推定）" : " (assumed)"), true)
            case .unavailable(let r): return (kind, title + ": " + r.text(chinese: chinese), false)
            }
        }
    }
}

// MARK: Layers 5-6: intents and feedback renderer selection

enum FeedbackIntent: String {
    case click, tick, confirm, modeChange, mouseOn, gamepadMode, thock, voiceOn, voiceOff, appLaunch
}

enum FeedbackRenderer: String {
    case audioHaptics, hidRumble, coreHaptics, none
}

enum FeedbackRouting {
    /// Best renderer this pad can use right now. `audioReady`: its audio-haptics output is open.
    static func renderer(for caps: PadCapabilities?, hapticsOn: Bool, audioReady: Bool) -> FeedbackRenderer {
        guard hapticsOn, let caps else { return .none }
        if caps.level(.audioHaptics).usable && audioReady { return .audioHaptics }
        if caps.level(.hidRumble).usable { return .hidRumble }
        if caps.level(.coreHaptics).usable { return .coreHaptics }
        return .none
    }
}

// MARK: HD haptics waveform (channels 3/4 of the controller's own 4-channel audio device)

enum HapticWaveform {
    static let sampleRate: Double = 48_000
    static let maxDuration: Double = 0.200

    struct Pulse {
        let freq: Double
        let harmonicFreq: Double
        let harmonicDuration: Double
        let tau: Double
        let amp: Double
        let duration: Double
        let attackRamp: Double
    }

    struct Spec {
        let pulses: [Pulse]
        let totalDuration: Double
    }

    static func spec(_ intent: FeedbackIntent) -> Spec {
        switch intent {
        case .mouseOn:
            let p1 = Pulse(freq: 140, harmonicFreq: 280, harmonicDuration: 0.010, tau: 0.035, amp: 0.88, duration: 0.035, attackRamp: 0.002)
            let p2 = Pulse(freq: 150, harmonicFreq: 300, harmonicDuration: 0.010, tau: 0.030, amp: 0.93, duration: 0.035, attackRamp: 0.002)
            return Spec(pulses: [p1, p2], totalDuration: 0.130)
        case .gamepadMode:
            let p = Pulse(freq: 110, harmonicFreq: 220, harmonicDuration: 0.008, tau: 0.040, amp: 0.90, duration: 0.045, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.045)
        case .voiceOn:
            let p = Pulse(freq: 155, harmonicFreq: 310, harmonicDuration: 0.010, tau: 0.028, amp: 0.85, duration: 0.030, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.030)
        case .voiceOff:
            let p = Pulse(freq: 130, harmonicFreq: 260, harmonicDuration: 0.008, tau: 0.035, amp: 0.70, duration: 0.035, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.035)
        case .appLaunch:
            let p = Pulse(freq: 145, harmonicFreq: 290, harmonicDuration: 0.010, tau: 0.030, amp: 0.88, duration: 0.035, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.035)
        case .click:
            let p = Pulse(freq: 145, harmonicFreq: 290, harmonicDuration: 0.010, tau: 0.025, amp: 0.88, duration: 0.035, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.035)
        case .confirm:
            let p = Pulse(freq: 140, harmonicFreq: 280, harmonicDuration: 0.010, tau: 0.032, amp: 0.90, duration: 0.040, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.040)
        case .tick:
            let p = Pulse(freq: 150, harmonicFreq: 300, harmonicDuration: 0.008, tau: 0.020, amp: 0.70, duration: 0.025, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.025)
        case .modeChange:
            let p1 = Pulse(freq: 145, harmonicFreq: 290, harmonicDuration: 0.008, tau: 0.025, amp: 0.85, duration: 0.025, attackRamp: 0.002)
            let p2 = Pulse(freq: 150, harmonicFreq: 300, harmonicDuration: 0.008, tau: 0.025, amp: 0.80, duration: 0.025, attackRamp: 0.002)
            return Spec(pulses: [p1, p2], totalDuration: 0.090)
        case .thock:
            let p = Pulse(freq: 140, harmonicFreq: 280, harmonicDuration: 0.010, tau: 0.032, amp: 0.88, duration: 0.038, attackRamp: 0.002)
            return Spec(pulses: [p], totalDuration: 0.038)
        }
    }

    private static func renderPulse(_ pulse: Pulse, rate: Double) -> [Float] {
        let n = Int((pulse.duration * rate).rounded())
        guard n > 0 else { return [] }
        var out = [Float](repeating: 0, count: n)
        let harmonicSamples = Int((pulse.harmonicDuration * rate).rounded())
        let attackSamples = Int((pulse.attackRamp * rate).rounded())
        for i in 0..<n {
            let t = Double(i) / rate
            let envelope = exp(-t / pulse.tau)
            let attack = attackSamples > 0 ? min(1.0, Double(i) / Double(attackSamples)) : 1.0
            var v = pulse.amp * attack * envelope * sin(2 * Double.pi * pulse.freq * t)
            if i < harmonicSamples {
                let harmonicEnv = exp(-t / (pulse.tau * 0.5))
                v += pulse.amp * 0.35 * attack * harmonicEnv * sin(2 * Double.pi * pulse.harmonicFreq * t)
            }
            let fade = min(1.0, Double(n - 1 - i) / (rate * 0.002))
            out[i] = Float(max(-1, min(1, v * fade)))
        }
        return out
    }

    static func synthesize(_ intent: FeedbackIntent, rate: Double = sampleRate) -> [Float] {
        let s = spec(intent)
        let totalSamples = Int((min(s.totalDuration, maxDuration) * rate).rounded())
        guard totalSamples > 0 else { return [] }
        var out = [Float](repeating: 0, count: totalSamples)
        var offset = 0
        for (idx, pulse) in s.pulses.enumerated() {
            let rendered = renderPulse(pulse, rate: rate)
            for (i, v) in rendered.enumerated() {
                let pos = offset + i
                if pos < totalSamples { out[pos] = Float(max(-1, min(1, Double(out[pos]) + Double(v)))) }
            }
            if idx < s.pulses.count - 1 {
                let gapStart = offset + rendered.count
                let nextOffset: Int
                if s.pulses.count == 2 {
                    let gap = s.totalDuration - s.pulses.map { $0.duration }.reduce(0, +)
                    nextOffset = gapStart + Int((gap * rate).rounded())
                } else {
                    nextOffset = gapStart
                }
                offset = min(nextOffset, totalSamples)
            }
        }
        return out
    }

    /// Interleaves `mono` into `channels`-channel frames; only `hapticChannels` carry signal
    /// (DualSense: channels 3/4 are the haptic actuators, 1/2 the speaker / headset and stay silent).
    static func interleave(_ mono: [Float], channels: Int, hapticChannels: [Int]) -> [Float] {
        guard channels > 0 else { return [] }
        var out = [Float](repeating: 0, count: mono.count * channels)
        for (i, v) in mono.enumerated() {
            for ch in hapticChannels where ch >= 0 && ch < channels { out[i * channels + ch] = v }
        }
        return out
    }

    /// Haptic channel indexes (0-based) for a device with `outputChannels`, or nil if it has no haptic pair.
    static func hapticChannels(outputChannels: Int) -> [Int]? { outputChannels >= 4 ? [2, 3] : nil }
}

// MARK: DualSense haptics-mode HID report

/// Builds the DualSense USB output report 0x02 that switches the controller between
/// audio-haptics mode and rumble-emulation mode. Pure value type, no I/O.
enum DualSenseHapticsReport {
    /// USB output report 0x02 size: 1 byte report ID + 47 byte common block, padded to 63.
    static let usbReportSize = 63

    /// USB report that re-enables audio-haptics mode (exits rumble emulation).
    /// Evidence: hid-playstation.c COMPATIBLE_VIBRATION = BIT(0), SDL "Enable rumble emulation"
    /// = 0x01, Rami Sabbagh's notes: "setting [0x01] by itself will allow rumble to gracefully
    /// terminate and then re-enable audio haptics". 0x02 alone DISABLES audio haptics.
    /// Common-block offsets (after the 0x02 report ID byte):
    ///   [0] valid_flag0 = 0x01: COMPATIBLE_VIBRATION (graceful rumble stop, re-enables haptics)
    ///   [2],[3] motor bytes = 0 (no rumble)
    /// valid_flag1 / MuteControl are NOT set: they control audio/mic muting and risk toggling
    /// the speaker or microphone mute state.
    static func enableAudioHapticsUSB() -> [UInt8] {
        var r = [UInt8](repeating: 0, count: usbReportSize)
        r[0] = 0x02  // report ID
        r[1] = 0x01  // valid_flag0: COMPATIBLE_VIBRATION only
        // r[3], r[4] = 0 (motor bytes already zero)
        return r
    }

    static func isEnableAudioHaptics(_ report: [UInt8]) -> Bool {
        guard report.count >= 5, report[0] == 0x02 else { return false }
        return report[1] == 0x01 && report[3] == 0 && report[4] == 0
    }

    static func isRumbleMode(_ report: [UInt8]) -> Bool {
        guard report.count >= 2, report[0] == 0x02 else { return false }
        return (report[1] & 0x03) == 0x03
    }
}

// MARK: Controller audio devices

struct ControllerAudioDevice: Equatable {
    let id: UInt32
    let uid: String
    let name: String
    let manufacturer: String
    let outputChannels: Int
    let inputChannels: Int
}

enum ControllerAudio {
    static let nameMarkers = ["dualsense", "wireless controller", "ds5", "pico"]

    static func isController(name: String, manufacturer: String, uid: String) -> Bool {
        let s = (name + " " + manufacturer + " " + uid).lowercased()
        return nameMarkers.contains { s.contains($0) } || (s.contains("sony") && s.contains("controller"))
    }

    /// Pairs wired-class pads with controller audio devices. A device whose UID contains the pad's
    /// USB location id (hex, as CoreAudio USB UIDs do) binds directly; when several devices share a
    /// location (DS5Dongle split speaker/mic), the one with >= 4 output channels wins.
    /// Otherwise a single remaining pad and a single remaining device bind 1:1. Ambiguity binds nothing.
    static func pair(pads: [(id: String, locationID: UInt32)], devices: [ControllerAudioDevice]) -> [String: ControllerAudioDevice] {
        var result: [String: ControllerAudioDevice] = [:]
        var freeDevices = devices
        var freePads: [(id: String, locationID: UInt32)] = []
        for p in pads {
            let hex = String(p.locationID, radix: 16).lowercased()
            if p.locationID != 0 {
                let matches = freeDevices.filter { $0.uid.lowercased().contains(hex) }
                if let best = matches.first(where: { $0.outputChannels >= 4 }) ?? matches.first {
                    result[p.id] = best
                    freeDevices.removeAll { $0.uid.lowercased().contains(hex) }
                } else {
                    freePads.append(p)
                }
            } else {
                freePads.append(p)
            }
        }
        if freePads.count == 1 && freeDevices.count == 1 { result[freePads[0].id] = freeDevices[0] }
        return result
    }

    /// Whether any device in `devices` shares the UID prefix of `device` and has input channels.
    /// UID format: "AppleUSBAudioEngine:Vendor:Product:LocationHex:N" — the prefix is everything
    /// before the final ":<N>".
    static func siblingHasInput(_ device: ControllerAudioDevice, in devices: [ControllerAudioDevice]) -> Bool {
        guard let prefixEnd = device.uid.lastIndex(of: ":") else { return false }
        let prefix = device.uid[device.uid.startIndex..<prefixEnd]
        return devices.contains { d in
            d.id != device.id && d.inputChannels > 0 && d.uid.hasPrefix(String(prefix) + ":")
        }
    }
}

// MARK: Audio route guard (never let a plugged-in controller take over the TV / AirPods)

/// macOS may make a newly plugged USB audio device (the DS5Dongle / a wired DualSense) the default
/// output or input. If that happens within `window` seconds of the device appearing, and
/// keepDefaults is on, restore the previous default. A choice the user makes later is respected.
struct AudioRouteGuard {
    static let window: Double = 5

    enum Direction { case output, input }

    var keepDefaults = true
    private(set) var lastNonControllerDefault: [Direction: UInt32] = [:]
    private var appearedAt: [UInt32: Double] = [:]
    private var controllerDevices: Set<UInt32> = []

    mutating func noteDefault(_ direction: Direction, device: UInt32, isController: Bool) {
        if !isController { lastNonControllerDefault[direction] = device }
    }

    mutating func deviceAppeared(_ device: UInt32, isController: Bool, now: Double) {
        guard isController else { return }
        controllerDevices.insert(device)
        appearedAt[device] = now
    }

    mutating func deviceDisappeared(_ device: UInt32) {
        controllerDevices.remove(device)
        appearedAt.removeValue(forKey: device)
    }

    /// The default changed to `device`. Returns the device to restore, or nil to leave it.
    mutating func defaultChanged(_ direction: Direction, to device: UInt32, now: Double) -> UInt32? {
        guard controllerDevices.contains(device) else {
            lastNonControllerDefault[direction] = device
            return nil
        }
        guard keepDefaults, let at = appearedAt[device], now - at <= Self.window,
              let previous = lastNonControllerDefault[direction], previous != device else { return nil }
        return previous
    }
}
