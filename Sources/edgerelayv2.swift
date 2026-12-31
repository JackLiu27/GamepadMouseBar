import Foundation

// MARK: - Edge Relay v2: pure logic (Foundation only, unit tested by scripts/test-macos.sh)
//
// protocol/edge-relay.json is the single source of truth for every constant below; the macOS and
// Windows unit tests load it and fail if anything here drifts.
//
//   - Heartbeat: in stream passthrough with a valid relay config the Mac sends `ping` every 2 s on
//     the UDP flow it already uses for the relay. A level-2 PC answers with a signed `pc_status`
//     (controllers, mouse_mode, service_state, version, hid_err, ping_seq); a level-1 PC answers
//     with its old `pong` (seq 0). EdgeRelayPeerHealth turns that into the console line and HUD.
//   - type_text_ack: the PC acks every type_text copy it receives; the Mac skips the remaining
//     copies of an acked chunk and, if the PC is known to speak level 2, says so when one is never
//     acked (EdgeRelayTextAckTracker).
//   - Emergency remote mouse: when the PC lost its (virtual) controller, Fn + L3 held 1 s turns
//     the local controller into a remote mouse over the relay (EmergencyChord,
//     EmergencyRemoteMouse). The PC only injects while it has 0 controllers.

enum EdgeRelaySpec {
    static let wireVersion = 1
    static let protocolLevel = 2
    static let port: UInt16 = EdgeRelayConfig.defaultPort
    static let timestampWindowSeconds: Double = EdgeRelayReplayWindow.defaultMaxAgeSec
    static let replayWindowEntries = EdgeRelayReplayWindow.capacity
    static let maxPacketBytes = 8192

    static let pingInterval: Double = 2.0
    static let noResponseAfter: Double = 6.0
    static let controllersZeroAlertAfter: Double = 3.0
    static let skewHintAfterPackets = 2
    static let textAckWait: Double = 1.0

    static let remoteMoveInterval: Double = 0.010
    static let remoteKeepaliveInterval: Double = 0.5
    static let remoteButtonReleaseTimeout: Double = 2.0
    static let remoteSessionTimeout: Double = 10.0
    static let maxMoveDelta = 500
    static let maxScrollDelta = 1200
}

// MARK: - pc_status

/// SYSTEM input service state as the PC reports it.
enum EdgeRelayServiceState: String, CaseIterable {
    case ok
    case degraded
    case notInstalled = "not_installed"
}

struct EdgeRelayPCStatus: Equatable {
    let controllers: Int
    let mouseMode: Bool
    /// Raw wire value (an unknown value from a newer PC is kept and shown as-is).
    let serviceState: String
    let version: String
    let hidError: Int?
    let remoteAccepted: Bool
    let sender: String
    let pcTimestamp: Double
    let pingSeq: UInt64?

    init?(_ p: EdgeRelayPacket) {
        guard p.type == .pcStatus, let c = p.controllers, let m = p.mouseMode,
              let s = p.serviceState, let v = p.appVersion else { return nil }
        controllers = max(0, c)
        mouseMode = m
        serviceState = s
        version = v
        hidError = p.hidError
        remoteAccepted = p.remote ?? false
        sender = p.sender ?? ""
        pcTimestamp = p.timestamp
        pingSeq = p.pingSeq
    }

    var service: EdgeRelayServiceState? { EdgeRelayServiceState(rawValue: serviceState) }
}

// MARK: - Heartbeat schedule

struct EdgeRelayHeartbeat {
    let interval: Double
    private(set) var running = false
    private var nextAt: Double = 0

    init(interval: Double = EdgeRelaySpec.pingInterval) {
        self.interval = interval
    }

    /// One sample per tick. `active`: stream passthrough + relay enabled + valid config. Returns
    /// true when a ping is due now (immediately when the heartbeat starts, then every `interval`).
    mutating func update(active: Bool, now: Double) -> Bool {
        guard active else {
            running = false
            return false
        }
        if !running {
            running = true
            nextAt = now + interval
            return true
        }
        guard now >= nextAt else { return false }
        // A stalled main thread / sleep never produces a burst of catch-up pings.
        nextAt = max(nextAt + interval, now + interval * 0.5)
        return true
    }
}

/// Send times of the last pings by seq (lives on the relay queue): pc_status echoes ping_seq, a
/// legacy pong does not (then the oldest outstanding ping is used).
struct EdgeRelayPingClock {
    private var outstanding: [(seq: UInt64, at: Double)] = []

    mutating func noteSent(seq: UInt64, at: Double) {
        outstanding.append((seq, at))
        if outstanding.count > 16 { outstanding.removeFirst(outstanding.count - 16) }
    }

    /// RTT in ms for `pingSeq` (nil = the oldest outstanding ping); answered pings are forgotten.
    mutating func rtt(pingSeq: UInt64?, now: Double) -> Double? {
        let index: Int?
        if let seq = pingSeq { index = outstanding.lastIndex(where: { $0.seq == seq }) } else { index = outstanding.isEmpty ? nil : 0 }
        guard let i = index else { return nil }
        let ms = max(0, (now - outstanding[i].at) * 1000)
        outstanding.removeSubrange(0...i)
        return ms
    }

    mutating func reset() { outstanding.removeAll() }
}

// MARK: - Reachability state machine

enum EdgeRelayPeerState: Equatable {
    /// Not heartbeating (not streaming, relay off / not configured).
    case idle
    /// Pinging, nothing heard yet (< noResponseAfter).
    case waiting
    /// pc_status within noResponseAfter.
    case online
    /// Only legacy pongs: an older PC app (no pc_status, no emergency mouse).
    case onlineLegacy
    /// Replies arrive, but their timestamps are outside ±30 s: the clocks disagree.
    case clockSkew
    /// Nothing for noResponseAfter while pinging.
    case noResponse
}

struct EdgeRelayPeerHealth {
    var noResponseAfter: Double = EdgeRelaySpec.noResponseAfter
    var zeroAlertAfter: Double = EdgeRelaySpec.controllersZeroAlertAfter
    var skewWindow: Double = EdgeRelaySpec.timestampWindowSeconds

    private(set) var active = false
    private var activeSince: Double = 0
    private(set) var lastStatus: EdgeRelayPCStatus?
    private(set) var lastStatusAt: Double?
    private(set) var lastPongAt: Double?
    private(set) var lastSkewAt: Double?
    private(set) var skewSeconds: Double?
    private var skewPackets = 0
    /// RTT of the last answered ping, milliseconds.
    private(set) var rttMs: Double?
    /// Since when the PC (online) reports 0 controllers.
    private(set) var zeroSince: Double?
    /// A pc_status was seen since launch / the last config change: the PC speaks level 2 (acks,
    /// emergency mouse). Survives a stream ending.
    private(set) var supportsV2 = false

    /// What the last stream ended with (the console is only visible off-stream).
    private(set) var lastSession: (state: EdgeRelayPeerState, status: EdgeRelayPCStatus?, rttMs: Double?, skew: Double?)?

    /// Heartbeat started / stopped. Stopping forgets the live state (a stale "online" must never
    /// be shown for a later stream), but keeps `supportsV2` and a summary for the console.
    mutating func setActive(_ on: Bool, now: Double) {
        guard on != active else { return }
        if active && !on {
            lastSession = (state(now: now), lastStatus, rttMs, skewSeconds)
        }
        active = on
        activeSince = now
        lastStatus = nil
        lastStatusAt = nil
        lastPongAt = nil
        lastSkewAt = nil
        skewSeconds = nil
        skewPackets = 0
        rttMs = nil
        zeroSince = nil
    }

    /// Relay config changed (other PC / secret): forget everything.
    mutating func resetPeer(now: Double) {
        let was = active
        active = false
        setActive(was, now: now)
        supportsV2 = false
        lastSession = nil
    }

    /// A verified pc_status. `macNow` is the Mac wall clock (seconds since 1970) for the skew check,
    /// `now` the monotonic clock the rest of the machine runs on. `rttMs`: measured by the sender
    /// from the echoed ping_seq (nil when unknown).
    mutating func notePCStatus(_ s: EdgeRelayPCStatus, rttMs: Double?, macNow: Double, now: Double) {
        supportsV2 = true
        guard active else { return }
        let skew = s.pcTimestamp - macNow
        if abs(skew) > skewWindow {
            noteSkew(skew, now: now)
            return
        }
        skewPackets = 0
        skewSeconds = nil
        lastSkewAt = nil
        if let r = rttMs, r.isFinite, r >= 0 { self.rttMs = r }
        lastStatus = s
        lastStatusAt = now
        if s.controllers == 0 {
            if zeroSince == nil { zeroSince = now }
        } else {
            zeroSince = nil
        }
    }

    /// A verified legacy pong (level-1 PC). Its seq is always 0, so it never passes a replay
    /// window: only its timestamp is checked, and it carries nothing but "reachable".
    mutating func notePong(pcTimestamp: Double, rttMs: Double?, macNow: Double, now: Double) {
        guard active else { return }
        let skew = pcTimestamp - macNow
        if abs(skew) > skewWindow {
            noteSkew(skew, now: now)
            return
        }
        lastPongAt = now
        if let r = rttMs, r.isFinite, r >= 0 { self.rttMs = r }
    }

    private mutating func noteSkew(_ skew: Double, now: Double) {
        skewPackets += 1
        if skewPackets >= EdgeRelaySpec.skewHintAfterPackets {
            skewSeconds = skew
            lastSkewAt = now
        }
    }

    func state(now: Double) -> EdgeRelayPeerState {
        guard active else { return .idle }
        if let t = lastStatusAt, now - t <= noResponseAfter { return .online }
        if let t = lastPongAt, now - t <= noResponseAfter { return .onlineLegacy }
        if let t = lastSkewAt, now - t <= noResponseAfter { return .clockSkew }
        return now - activeSince < noResponseAfter ? .waiting : .noResponse
    }

    /// The PC is reachable (pc_status fresh) but has had no controller for > zeroAlertAfter.
    func controllersLost(now: Double) -> Bool {
        guard state(now: now) == .online, let z = zeroSince else { return false }
        return now - z > zeroAlertAfter
    }

    /// Fresh pc_status with at least one controller.
    func controllersPresent(now: Double) -> Bool {
        state(now: now) == .online && (lastStatus?.controllers ?? 0) > 0
    }

    /// Console "Edge Relay" status line (off-stream: standby plus what the last stream saw).
    func consoleText(now: Double, chinese zh: Bool) -> String {
        let st = state(now: now)
        if st == .idle {
            let standby = zh ? "待命（串流时检测 PC）" : "Standby (PC checked while streaming)"
            guard let last = lastSession, last.state != .idle, last.state != .waiting else { return standby }
            return standby + (zh ? " · 上次串流：" : " · last stream: ")
                + Self.describe(last.state, status: last.status, rttMs: last.rttMs, skew: last.skew, chinese: zh)
        }
        return Self.describe(st, status: lastStatus, rttMs: rttMs, skew: skewSeconds, chinese: zh)
    }

    static func describe(_ st: EdgeRelayPeerState, status: EdgeRelayPCStatus?, rttMs: Double?, skew: Double?,
                         chinese zh: Bool) -> String {
        let latency: String = rttMs.map { zh ? " · 延迟 \(Int($0.rounded())) ms" : " · \(Int($0.rounded())) ms" } ?? ""
        switch st {
        case .idle:
            return zh ? "待命" : "Standby"
        case .waiting:
            return zh ? "正在连接 PC…" : "Contacting PC…"
        case .noResponse:
            return zh ? "PC 无响应（检查 IP / 密钥 / 防火墙）" : "PC not responding (check IP / secret / firewall)"
        case .clockSkew:
            let n = String(format: "%.0f", abs(skew ?? 0))
            return zh ? "Mac 与 PC 时钟相差 \(n) 秒，请同步时间" : "Mac and PC clocks differ by \(n) s; sync the time"
        case .onlineLegacy:
            return (zh ? "已连接 · PC 在线（旧版 PC 程序）" : "Connected · PC online (older PC app)") + latency
        case .online:
            guard let s = status else { return zh ? "已连接" : "Connected" }
            var text: String
            if s.controllers == 0 {
                text = zh ? "PC 手柄未连接！" : "PC has no controller!"
                if let e = s.hidError, e != 0 { text += " (err=\(e))" }
            } else {
                text = zh ? "已连接 · PC 在线 · \(s.controllers) 只手柄" : "Connected · PC online · \(s.controllers) pad\(s.controllers == 1 ? "" : "s")"
            }
            text += latency
            if s.service == .degraded { text += zh ? " · 输入服务异常" : " · input service degraded" }
            if s.service == .notInstalled { text += zh ? " · 未装安全桌面服务" : " · no secure-desktop service" }
            return text
        }
    }

}

// MARK: - HUD decisions for the relay (one persistent slot, transient notices)

enum EdgeRelayHUDText {
    static func controllersLost(hidError: Int?, chinese zh: Bool) -> String {
        let err = (hidError ?? 0) != 0 ? " (err=\(hidError!))" : ""
        return zh ? "PC 手柄未连接\(err) · 按住 Fn+L3 1 秒开启应急遥控鼠标"
                  : "PC lost its controller\(err) · hold Fn+L3 1 s for the emergency remote mouse"
    }

    static func emergencyOn(chinese zh: Bool) -> String {
        zh ? "应急遥控鼠标：开 · 左摇杆移动 ✕左键 ○右键 △回车 ←Esc →Tab ↑Win"
           : "Emergency remote mouse: ON · L-stick move, ✕ left ○ right △ Enter ← Esc → Tab ↑ Win"
    }

    static func emergencyOff(chinese zh: Bool) -> String { zh ? "应急遥控鼠标：关" : "Emergency remote mouse: OFF" }
    static func emergencyAutoOff(chinese zh: Bool) -> String {
        zh ? "PC 手柄已恢复 · 应急遥控鼠标已关闭" : "PC controller is back · emergency remote mouse off"
    }
    static func emergencyRefusedController(chinese zh: Bool) -> String {
        zh ? "PC 已有手柄，无需应急遥控鼠标" : "The PC has a controller; emergency mouse not needed"
    }
    static func emergencyRefusedLegacy(chinese zh: Bool) -> String {
        zh ? "PC 程序版本过旧，不支持应急遥控鼠标" : "PC app is too old for the emergency remote mouse"
    }
    static func emergencyRefusedUnreachable(chinese zh: Bool) -> String {
        zh ? "PC 无响应，应急遥控鼠标不可用" : "PC not responding; emergency remote mouse unavailable"
    }
    static func noAck(chinese zh: Bool) -> String { zh ? "PC 未确认输入（文字可能丢失）" : "PC did not confirm the text (it may be lost)" }
    static func clockSkew(seconds: Double, chinese zh: Bool) -> String {
        let n = String(format: "%.0f", abs(seconds))
        return zh ? "Mac 与 PC 时钟相差 \(n) 秒，Edge Relay 失效，请同步时间"
                  : "Mac and PC clocks differ by \(n) s; Edge Relay is blocked, sync the time"
    }
}

/// Which persistent relay alert should be up (nil = none) and what transient notices to show.
/// Persistent: emergency ON (mapping hint) > controllers lost (chord hint) > clock skew.
enum EdgeRelayAlertPolicy {
    static func persistent(emergencyActive: Bool, health: EdgeRelayPeerHealth, now: Double, chinese zh: Bool) -> String? {
        if emergencyActive { return EdgeRelayHUDText.emergencyOn(chinese: zh) }
        if health.controllersLost(now: now) {
            return EdgeRelayHUDText.controllersLost(hidError: health.lastStatus?.hidError, chinese: zh)
        }
        if health.state(now: now) == .clockSkew, let s = health.skewSeconds {
            return EdgeRelayHUDText.clockSkew(seconds: s, chinese: zh)
        }
        return nil
    }
}

// MARK: - type_text ack tracking

struct EdgeRelayTextAckTracker {
    private var pending: [String: Double] = [:]   // msg_id -> deadline (monotonic)
    private var acked: [String] = []               // recent acked ids (bounded)
    private let maxAcked = 128

    /// A chunk was planned: its last copy goes out at `lastCopyAt`; it is "unacked" after
    /// lastCopyAt + ackWait.
    mutating func register(msgId: String, lastCopyAt: Double, ackWait: Double = EdgeRelaySpec.textAckWait) {
        pending[msgId] = lastCopyAt + ackWait
    }

    /// A type_text_ack arrived. Returns true for the first ack of a pending id.
    @discardableResult
    mutating func noteAck(msgId: String) -> Bool {
        if !acked.contains(msgId) {
            acked.append(msgId)
            if acked.count > maxAcked { acked.removeFirst(acked.count - maxAcked) }
        }
        return pending.removeValue(forKey: msgId) != nil
    }

    func isAcked(_ msgId: String) -> Bool { acked.contains(msgId) }

    /// Ids whose deadline passed without an ack (removed). `pcSupportsAcks`: a pc_status was seen —
    /// an older PC never acks, so then nothing is reported (and nothing is kept).
    mutating func expire(now: Double, pcSupportsAcks: Bool) -> [String] {
        let due = pending.filter { now >= $0.value }.map { $0.key }.sorted()
        for id in due { pending.removeValue(forKey: id) }
        return pcSupportsAcks ? due : []
    }

    var pendingCount: Int { pending.count }
}

// MARK: - Emergency remote mouse: allowlist and clamping (same rules as the PC)

enum EdgeRelayRemoteButton: String, CaseIterable {
    case left, right, middle
}

enum EdgeRelayRemote {
    /// The ONLY keys the PC will ever press for the emergency mouse.
    static let allowedKeys: [String] = ["escape", "enter", "tab", "win", "alt_tab"]

    static func isAllowedKey(_ key: String) -> Bool { allowedKeys.contains(key) }

    static func clampMove(_ v: Int) -> Int { min(EdgeRelaySpec.maxMoveDelta, max(-EdgeRelaySpec.maxMoveDelta, v)) }
    static func clampScroll(_ v: Int) -> Int { min(EdgeRelaySpec.maxScrollDelta, max(-EdgeRelaySpec.maxScrollDelta, v)) }
}

enum EdgeRelayRemoteEvent: Equatable {
    case mode(Bool)
    case move(dx: Int, dy: Int)
    case scroll(dx: Int, dy: Int)
    case click(EdgeRelayRemoteButton, down: Bool)
    case key(String)

    func packet(timestamp: Double, sequence: UInt64, sender: String?) -> EdgeRelayPacket {
        switch self {
        case .mode(let on):
            var p = EdgeRelayPacket(type: .remoteMode, timestamp: timestamp, sequence: sequence, sender: sender)
            p.enabled = on
            return p
        case .move(let dx, let dy):
            var p = EdgeRelayPacket(type: .remoteMove, timestamp: timestamp, sequence: sequence, sender: sender)
            p.dx = EdgeRelayRemote.clampMove(dx)
            p.dy = EdgeRelayRemote.clampMove(dy)
            return p
        case .scroll(let dx, let dy):
            var p = EdgeRelayPacket(type: .remoteScroll, timestamp: timestamp, sequence: sequence, sender: sender)
            p.dx = EdgeRelayRemote.clampScroll(dx)
            p.dy = EdgeRelayRemote.clampScroll(dy)
            return p
        case .click(let b, let down):
            var p = EdgeRelayPacket(type: .remoteClick, timestamp: timestamp, sequence: sequence, sender: sender)
            p.button = b.rawValue
            p.down = down
            return p
        case .key(let k):
            var p = EdgeRelayPacket(type: .remoteKey, timestamp: timestamp, sequence: sequence, sender: sender)
            p.key = k
            return p
        }
    }

    var label: String {
        switch self {
        case .mode(let on): return "remote_mode \(on ? "on" : "off")"
        case .move: return "remote_move"
        case .scroll: return "remote_scroll"
        case .click(let b, let d): return "remote_click \(b.rawValue) \(d ? "down" : "up")"
        case .key(let k): return "remote_key \(k)"
        }
    }
}

// MARK: - Emergency chord: Fn + L3 held 1 s (stream passthrough only)
//
// Why it does not collide with anything (checked against the code):
//   - Fn + △ ○ ✕ □ / Fn + Create / Fn + Options belong to the Edge firmware (FnGuard holds them
//     back); Fn + D-pad is fn_slot (Quick Launch). L3 is not an Edge Fn combo.
//   - L1 + R1 + L3 + R3 held = return to desktop: any of L1 / R1 / R3 down blocks this chord, and
//     this chord never needs them.
//   - Paddles (voice, toggle_mode), mic, Create (voice relay) and Create + Options (console) are
//     not part of it. Nightjar sees a 1 s L3 click on the PC's (absent) virtual pad, which is
//     harmless; with a pad present the Mac refuses to enter the mode anyway.
//   - The hold (1 s, fires once while still held, needs a fresh press) avoids accidental triggers.

enum EmergencyChordSpec {
    static let holdSeconds: Double = 1.0
}

struct EmergencyChord {
    private var hold = HoldGesture(holdSeconds: EmergencyChordSpec.holdSeconds)

    /// - Parameters:
    ///   - mask: merged PadButtons of the relayed pads (GC buttons | HID extras).
    ///   - armed: stream passthrough with the relay active (otherwise the press is spent).
    mutating func update(mask: UInt32, armed: Bool, now: Double) -> Bool {
        let fn = mask & PadButtons.fn != 0
        let l3 = mask & PadButtons.l3 != 0
        let blockers = mask & (PadButtons.l1 | PadButtons.r1 | PadButtons.r3) != 0
        return hold.update("emergency", down: fn && l3, blocked: !armed || blockers, now: now)
    }

    mutating func reset() { hold.reset() }
}

// MARK: - Emergency remote mouse: controller -> relay events

struct EmergencyPadSample: Equatable {
    /// Merged PadButtons (GC | HID extras).
    var mask: UInt32
    /// Sticks, GameController convention (x right +, y up +), -1 ... 1.
    var lx: Double, ly: Double, rx: Double, ry: Double

    static let neutral = EmergencyPadSample(mask: 0, lx: 0, ly: 0, rx: 0, ry: 0)
}

struct EmergencyRemoteTuning {
    var pointerDeadzone = CursorFeel.deadzone
    var scrollDeadzone = 0.12
    /// px/s at full tilt.
    var pointerSpeed = 1600.0
    /// WHEEL_DELTA units/s at full tilt (120 = one notch): 10 notches/s.
    var scrollSpeed = 1200.0
    var curve = CursorFeel.defaultCurve
    var sendInterval = EdgeRelaySpec.remoteMoveInterval
    var keepaliveInterval = EdgeRelaySpec.remoteKeepaliveInterval
}

struct EmergencyRemoteMouse {
    /// Button mapping (documented in README "Emergency remote mouse").
    static let buttonMap: [(UInt32, EdgeRelayRemoteButton)] = [
        (PadButtons.cross, .left), (PadButtons.circle, .right), (PadButtons.square, .middle),
    ]
    static let keyMap: [(UInt32, String)] = [
        (PadButtons.triangle, "enter"), (PadButtons.left, "escape"), (PadButtons.right, "tab"),
        (PadButtons.up, "win"), (PadButtons.down, "alt_tab"),
    ]
    /// Bits an Fn hold takes over (Edge firmware face combos, fn_slot D-pad).
    static let fnOwned: UInt32 = PadButtons.cross | PadButtons.circle | PadButtons.square | PadButtons.triangle | PadButtons.dpad

    var tuning = EmergencyRemoteTuning()
    private(set) var active = false
    private var accX = 0.0, accY = 0.0, scrollX = 0.0, scrollY = 0.0
    private var lastSendAt = -Double.infinity
    private var lastKeepaliveAt = -Double.infinity
    private(set) var buttonsDown: Set<EdgeRelayRemoteButton> = []
    private var prevMask: UInt32 = 0
    private var prevEffective: UInt32 = 0
    /// Pressed before entering / during an Fn hold: ignored until released.
    private var blocked: UInt32 = 0

    /// Enter: announces the mode. Whatever is held right now (the chord itself) is not a press.
    mutating func enter(sample: EmergencyPadSample, now: Double) -> [EdgeRelayRemoteEvent] {
        guard !active else { return [] }
        active = true
        accX = 0; accY = 0; scrollX = 0; scrollY = 0
        buttonsDown = []
        prevMask = sample.mask
        prevEffective = 0
        blocked = sample.mask
        lastSendAt = now
        lastKeepaliveAt = now
        return [.mode(true)]
    }

    /// Exit: every held button is released first, then the mode is turned off.
    mutating func exit() -> [EdgeRelayRemoteEvent] {
        guard active else { return [] }
        active = false
        var out: [EdgeRelayRemoteEvent] = []
        for b in EdgeRelayRemoteButton.allCases where buttonsDown.contains(b) {
            out.append(.click(b, down: false))
        }
        buttonsDown = []
        out.append(.mode(false))
        return out
    }

    /// One sample per tick while active.
    mutating func update(_ s: EmergencyPadSample, dt: Double, now: Double) -> [EdgeRelayRemoteEvent] {
        guard active else { return [] }
        var out: [EdgeRelayRemoteEvent] = []
        let fnHeld = s.mask & PadButtons.fn != 0
        let rising = s.mask & ~prevMask
        if fnHeld { blocked |= rising & Self.fnOwned }
        blocked &= s.mask
        var effective = s.mask & ~blocked
        if fnHeld { effective &= ~Self.fnOwned }
        let fresh = effective & ~prevEffective
        prevEffective = effective
        prevMask = s.mask

        for (bit, button) in Self.buttonMap {
            let want = effective & bit != 0
            if want && !buttonsDown.contains(button) {
                buttonsDown.insert(button)
                out.append(.click(button, down: true))
            } else if !want && buttonsDown.contains(button) {
                buttonsDown.remove(button)
                out.append(.click(button, down: false))
            }
        }
        for (bit, key) in Self.keyMap where fresh & bit != 0 && EdgeRelayRemote.isAllowedKey(key) {
            out.append(.key(key))
        }

        let step = max(0, min(0.05, dt))
        let curve = tuning.curve
        let (pvx, pvy) = Self.velocity(s.lx, s.ly, deadzone: tuning.pointerDeadzone) { CursorFeel.response($0, curve: curve) }
        accX += pvx * tuning.pointerSpeed * step
        accY += -pvy * tuning.pointerSpeed * step     // stick up = screen up (dy < 0)
        let (svx, svy) = Self.velocity(s.rx, s.ry, deadzone: tuning.scrollDeadzone) { $0 * $0 }
        scrollX += svx * tuning.scrollSpeed * step
        scrollY += svy * tuning.scrollSpeed * step     // stick up = wheel up (dy > 0)
        if pvx == 0 && pvy == 0 { accX = Self.decay(accX); accY = Self.decay(accY) }
        if svx == 0 && svy == 0 { scrollX = Self.decay(scrollX); scrollY = Self.decay(scrollY) }

        if now - lastSendAt >= tuning.sendInterval {
            let mx = EdgeRelayRemote.clampMove(Int(accX.rounded(.towardZero)))
            let my = EdgeRelayRemote.clampMove(Int(accY.rounded(.towardZero)))
            let sx = EdgeRelayRemote.clampScroll(Int(scrollX.rounded(.towardZero)))
            let sy = EdgeRelayRemote.clampScroll(Int(scrollY.rounded(.towardZero)))
            if mx != 0 || my != 0 {
                out.append(.move(dx: mx, dy: my))
                accX -= Double(mx); accY -= Double(my)
            }
            if sx != 0 || sy != 0 {
                out.append(.scroll(dx: sx, dy: sy))
                scrollX -= Double(sx); scrollY -= Double(sy)
            }
            if mx != 0 || my != 0 || sx != 0 || sy != 0 { lastSendAt = now }
            // Accumulators never grow without bound (a stalled send / huge dt).
            accX = max(-2000, min(2000, accX)); accY = max(-2000, min(2000, accY))
            scrollX = max(-5000, min(5000, scrollX)); scrollY = max(-5000, min(5000, scrollY))
        }
        if now - lastKeepaliveAt >= tuning.keepaliveInterval {
            lastKeepaliveAt = now
            out.append(.mode(true))
            // Re-assert every button's state: the PC side is idempotent, so a lost / reordered
            // button-up (UDP) can never leave a button stuck for longer than one keepalive.
            for b in EdgeRelayRemoteButton.allCases { out.append(.click(b, down: buttonsDown.contains(b))) }
        }
        return out
    }

    /// Radial dead zone + curve -> (x, y) speed factor, -1 ... 1.
    static func velocity(_ x: Double, _ y: Double, deadzone: Double, curve: (Double) -> Double) -> (Double, Double) {
        guard x.isFinite, y.isFinite else { return (0, 0) }
        let r = (x * x + y * y).squareRoot()
        if r <= deadzone || r == 0 { return (0, 0) }
        let t = min(1.0, (r - deadzone) / (1.0 - deadzone))
        let f = curve(t)
        let n = min(r, 1.0) / r
        return (x / r * n * f, y / r * n * f)
    }

    /// Sub-pixel remainders fade out once the stick is released (no stray pixel later).
    private static func decay(_ v: Double) -> Double { abs(v) < 1 ? 0 : v }
}
