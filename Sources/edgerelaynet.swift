import Foundation
import CryptoKit
import Network
import QuartzCore

// MARK: - Edge Relay: network integration (CryptoKit + Network.framework)
// This file is NOT compiled by test-macos.sh (it uses frameworks beyond Foundation).

enum EdgeRelayHMACCompute {
    static func compute(json: String, secret: String) -> String {
        let key = SymmetricKey(data: Data(secret.utf8))
        let mac = HMAC<SHA256>.authenticationCode(for: Data(json.utf8), using: key)
        return mac.map { String(format: "%02x", $0) }.joined()
    }

    static func verify(json: String, claimedHex: String, secret: String) -> Bool {
        let expected = compute(json: json, secret: secret)
        return EdgeRelayHMAC.constantTimeEqualHex(expected, claimedHex)
    }
}

/// Threads (P0-10): the public API is called on the main thread. Everything that touches the
/// network or a callback lives on `queue`: the NWConnection, its generation / lifecycle
/// (EdgeRelayLink, hardeninglogic.swift), the effective config, `sequence`, the error-log throttle
/// and the NWPathMonitor. The main thread keeps only a config snapshot (isActive, cheap every tick)
/// and the type_text pacing. The last-send status for the console is behind `statusLock`.
/// NWConnection state callbacks carry the generation they were created with, so a late callback
/// of a replaced connection can never tear down the current one.
final class EdgeRelaySender {
    private let queue = DispatchQueue(label: "io.github.jackliu27.GamepadMouseBar.edgeRelay", qos: .userInteractive)

    // Main thread only.
    private var mainConfig: EdgeRelayConfig
    private var textCounter: UInt64 = 0
    private var nextTextSlot: CFTimeInterval = 0
    private let textSession = String(UInt64.random(in: 0...UInt64.max), radix: 36)

    // `queue` only.
    private var config: EdgeRelayConfig
    private var connection: NWConnection?
    private var link = EdgeRelayLink()
    private var sequence: UInt64 = 0
    private var lastErrorLog: CFTimeInterval = 0
    private let errorLogInterval: CFTimeInterval = 10.0
    private var pathMonitor: NWPathMonitor?
    /// Host.current().localizedName can block on name resolution: computed lazily on `queue`
    /// (warmed up right after init), never on the main thread / startup path.
    private lazy var senderID: String = {
        let host = Host.current().localizedName ?? "mac"
        let session = String(UInt32.random(in: 0...UInt32.max), radix: 16)
        return "\(host)#\(session)"
    }()

    // `statusLock`.
    private let statusLock = NSLock()
    private var lastSendType: String = ""
    private var lastSendTime: Date? = nil
    private var lastSendError: String = ""

    init() {
        let c = EdgeRelayConfig.load()
        self.mainConfig = c
        self.config = c
        queue.async { [self] in
            _ = senderID
            startPathMonitor()
        }
    }

    /// Main thread.
    func reloadConfig() {
        let newConfig = EdgeRelayConfig.load()
        mainConfig = newConfig
        queue.async { [self] in
            let moved = newConfig.targetHost != config.targetHost || newConfig.port != config.port
            config = newConfig
            if moved { apply(link.handle(.configChanged, now: CACurrentMediaTime()), reason: "config changed") }
        }
    }

    /// Main thread (every tick): cheap, no queue hop.
    var isActive: Bool { mainConfig.isValid }

    /// Main thread: drop the connection now; the next packet builds a fresh one (wake, network change).
    func refresh(reason: String) {
        queue.async { [self] in
            apply(link.handle(.wake, now: CACurrentMediaTime()), reason: reason)
        }
    }

    /// Any thread (console).
    var lastSendDescription: String {
        statusLock.lock()
        let type = lastSendType, time = lastSendTime, error = lastSendError
        statusLock.unlock()
        guard let t = time else { return "" }
        let ago = Int(Date().timeIntervalSince(t))
        let timeStr = ago < 60 ? "\(ago)s ago" : "\(ago / 60)m ago"
        if error.isEmpty {
            return "\(type) · \(timeStr)"
        }
        return "\(type) · \(timeStr) · \(error)"
    }

    /// Main thread.
    func send(_ type: EdgeRelayPacketType, slot: String? = nil) {
        transmit(label: type.rawValue) { seq, ts, sender in
            EdgeRelayPacket(type: type, slot: slot, timestamp: ts, sequence: seq, sender: sender)
        }
    }

    /// Mac speech relay HUD state on the PC (main thread).
    func sendVoiceStatus(_ state: EdgeRelayVoiceState, preview: String? = nil, reason: String? = nil) {
        transmit(label: "voice_status \(state.rawValue)") { seq, ts, sender in
            EdgeRelaySpeech.voiceStatusPacket(state, preview: preview, reason: reason, timestamp: ts, sequence: seq, sender: sender)
        }
    }

    /// Mac speech relay: types `text` on the PC (main thread). Chunks of <= 900 UTF-8 bytes, each
    /// sent 3 times 40 ms apart with the SAME msg_id but a NEW seq and fresh ts per copy (the PC
    /// replay window needs strictly increasing seq; its msg_id dedup types each chunk once). Every
    /// copy of chunk i goes before chunk i + 1, and a second utterance queues behind the first.
    func sendTypeText(_ text: String) {
        guard mainConfig.isValid else { return }
        textCounter += 1
        let plan = EdgeRelaySpeech.plan(text: text, baseID: "\(textSession)-\(textCounter)")
        guard !plan.isEmpty else { return }
        let now = CACurrentMediaTime()
        let base = max(now, nextTextSlot)
        nextTextSlot = base + Double(plan.count) * EdgeRelaySpeech.copySpacing
        for item in plan {
            let due = base + item.delay - now
            let fire: () -> Void = { [weak self] in
                self?.transmit(label: "type_text") { seq, ts, sender in
                    EdgeRelaySpeech.typeTextPacket(item, timestamp: ts, sequence: seq, sender: sender)
                }
            }
            if due <= 0.0005 { fire() } else { DispatchQueue.main.asyncAfter(deadline: .now() + due, execute: fire) }
        }
    }

    /// Main thread: stamps the send status and hands the packet to `queue`, where seq is assigned
    /// in FIFO order (strictly increasing in send order), signed and sent.
    private func transmit(label: String, _ build: @escaping (UInt64, Double, String) -> EdgeRelayPacket) {
        guard mainConfig.isValid else { return }
        statusLock.lock()
        lastSendType = label
        lastSendTime = Date()
        lastSendError = ""
        statusLock.unlock()
        queue.async { [self] in
            guard config.isValid else { return }
            sequence += 1
            let packet = build(sequence, Date().timeIntervalSince1970, senderID)
            let json = EdgeRelayCodec.canonicalJSON(packet)
            let hmac = EdgeRelayHMACCompute.compute(json: json, secret: config.secret)
            let data = EdgeRelayCodec.encode(packet, hmac: hmac)
            apply(link.handle(.send, now: CACurrentMediaTime()), reason: "send")
            connection?.send(content: data, completion: .contentProcessed { [weak self] error in
                // `queue` (the connection runs on it).
                guard let self, let error else { return }
                self.statusLock.lock()
                self.lastSendError = error.localizedDescription
                self.statusLock.unlock()
                self.logError("relay send failed: \(error.localizedDescription)")
            })
        }
    }

    // MARK: queue

    private func apply(_ action: EdgeRelayLinkAction, reason: String) {
        switch action {
        case .none:
            return
        case .create(let generation):
            makeConnection(generation: generation)
        case .recreate(let generation):
            log("edgeRelay: connection still waiting for a network path; rebuilding (\(reason))")
            cancelConnection()
            makeConnection(generation: generation)
        case .tearDown:
            if connection != nil { log("edgeRelay: connection dropped (\(reason)); the next packet reconnects") }
            cancelConnection()
        }
    }

    private func makeConnection(generation: Int) {
        let host = NWEndpoint.Host(config.targetHost)
        let port = NWEndpoint.Port(rawValue: config.port) ?? NWEndpoint.Port(rawValue: EdgeRelayConfig.defaultPort)!
        let conn = NWConnection(host: host, port: port, using: .udp)
        conn.stateUpdateHandler = { [weak self] state in
            self?.connectionState(state, generation: generation)   // on `queue`
        }
        connection = conn
        conn.start(queue: queue)
    }

    private func cancelConnection() {
        guard let conn = connection else { return }
        connection = nil
        conn.stateUpdateHandler = nil
        conn.cancel()
    }

    private func connectionState(_ state: NWConnection.State, generation: Int) {
        let now = CACurrentMediaTime()
        switch state {
        case .ready:
            _ = link.handle(.ready(generation: generation), now: now)
        case .waiting(let error):
            if link.generation == generation { logError("relay connection waiting: \(error.localizedDescription)") }
            _ = link.handle(.waiting(generation: generation), now: now)
        case .failed(let error):
            if link.generation == generation { logError("relay connection failed: \(error.localizedDescription)") }
            apply(link.handle(.failed(generation: generation), now: now), reason: "failed")
        case .cancelled:
            _ = link.handle(.cancelled(generation: generation), now: now)
        case .setup, .preparing:
            break
        @unknown default:
            break
        }
    }

    private func startPathMonitor() {
        guard pathMonitor == nil else { return }
        let monitor = NWPathMonitor()
        monitor.pathUpdateHandler = { [weak self] path in
            guard let self else { return }   // on `queue`
            let signature = "\(path.status) " + path.availableInterfaces.map { "\($0.name)" }.joined(separator: ",")
            self.apply(self.link.handle(.pathChanged(signature: signature), now: CACurrentMediaTime()),
                       reason: "network path changed: \(signature)")
        }
        monitor.start(queue: queue)
        pathMonitor = monitor
    }

    private func logError(_ msg: String) {
        let now = CACurrentMediaTime()
        guard now - lastErrorLog >= errorLogInterval else { return }
        lastErrorLog = now
        log("edgeRelay: \(msg)")
    }
}
