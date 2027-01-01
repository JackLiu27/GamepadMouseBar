import Foundation
import CryptoKit
import Network
import QuartzCore

// MARK: - Edge Relay: network integration (CryptoKit + Network.framework)
// This file is NOT compiled by test-macos.sh (it uses frameworks beyond Foundation). Every decision
// it makes lives in edgerelay.swift / edgerelayv2.swift (pure, unit tested).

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

/// A verified reply from the PC (delivered on the main queue).
enum EdgeRelayReply {
    case pcStatus(EdgeRelayPCStatus, rttMs: Double?, macNow: Double)
    case pong(pcTimestamp: Double, rttMs: Double?, macNow: Double)
    case textAck(msgId: String, status: String?)
}

/// Threads (P0-10): the public API is called on the main thread. Everything that touches the
/// network or a callback lives on `queue`: the NWConnection, its generation / lifecycle
/// (EdgeRelayLink, hardeninglogic.swift), the effective config, `sequence`, the reply replay
/// window and ping clock, the error-log throttle and the NWPathMonitor. The main thread keeps a
/// config snapshot (isActive, cheap every tick), the type_text pacing, the heartbeat schedule and
/// the PC health / ack state (edgerelayv2.swift). The last-send status for the console is behind
/// `statusLock`. NWConnection state callbacks carry the generation they were created with, so a
/// late callback of a replaced connection can never tear down the current one.
///
/// Replies (Edge Relay v2): the PC answers on the same UDP flow (it replies to the datagram's
/// source endpoint), so no port is opened on the Mac and NAT / the macOS firewall see an outgoing
/// flow. Only datagrams of that flow are read, each verified (HMAC, timestamp, replay) before use.
final class EdgeRelaySender {
    private let queue = DispatchQueue(label: "io.github.jackliu27.GamepadMouseBar.edgeRelay", qos: .userInteractive)

    // Main thread only.
    private var mainConfig: EdgeRelayConfig
    private var textCounter: UInt64 = 0
    private var nextTextSlot: CFTimeInterval = 0
    private let textSession = String(UInt64.random(in: 0...UInt64.max), radix: 36)
    private var heartbeat = EdgeRelayHeartbeat()
    private(set) var health = EdgeRelayPeerHealth()
    private var acks = EdgeRelayTextAckTracker()

    // `queue` only.
    private var config: EdgeRelayConfig
    private var connection: NWConnection?
    private var link = EdgeRelayLink()
    private var sequence: UInt64 = 0
    private var lastErrorLog: CFTimeInterval = 0
    private let errorLogInterval: CFTimeInterval = 10.0
    private var pathMonitor: NWPathMonitor?
    private var replyReplay = EdgeRelayReplayWindow(maxAgeSec: EdgeRelaySpec.timestampWindowSeconds)
    private var pingClock = EdgeRelayPingClock()
    private var lastReplyDropLog: CFTimeInterval = 0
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
        let peerChanged = newConfig.targetHost != mainConfig.targetHost || newConfig.port != mainConfig.port
            || newConfig.secret != mainConfig.secret
        mainConfig = newConfig
        if peerChanged { health.resetPeer(now: CACurrentMediaTime()) }
        queue.async { [self] in
            let moved = newConfig.targetHost != config.targetHost || newConfig.port != config.port
            let rekeyed = newConfig.secret != config.secret
            config = newConfig
            if moved || rekeyed {
                replyReplay.reset()
                pingClock.reset()
            }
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
    func sendVoiceStatus(_ state: EdgeRelayVoiceState, preview: String? = nil, reason: String? = nil, session: Int? = nil) {
        transmit(label: "voice_status \(state.rawValue)") { seq, ts, sender in
            EdgeRelaySpeech.voiceStatusPacket(state, preview: preview, reason: reason, session: session,
                                              timestamp: ts, sequence: seq, sender: sender)
        }
    }

    /// Live caption (voice_status partial) for the PC HUD, main thread, already throttled
    /// (VoiceRelayPreviewThrottle). Sent once (a lost update is superseded by the next one or by
    /// done); not shown as "last sent" (up to ~7 per second).
    func sendVoicePreview(_ text: String, session: Int) {
        transmit(label: "voice_status partial", track: false) { seq, ts, sender in
            EdgeRelaySpeech.voiceStatusPacket(.partial, preview: text, session: session,
                                              timestamp: ts, sequence: seq, sender: sender)
        }
    }

    /// HUD keepalive while listening (VoiceRelayKeepalive, every 5 s without another update): the
    /// same listening of the same session again, sent once, not shown as "last sent". The PC keeps
    /// the caption, renews the pill's 35 s safety and never buzzes for it.
    func sendVoiceKeepalive(session: Int) {
        transmit(label: "voice_status listening (keepalive)", track: false) { seq, ts, sender in
            EdgeRelaySpeech.voiceStatusPacket(.listening, preview: nil, reason: nil, session: session,
                                              timestamp: ts, sequence: seq, sender: sender)
        }
    }

    /// Emergency remote mouse events (main thread). Not shown as "last sent" (60-100 Hz).
    func sendRemote(_ events: [EdgeRelayRemoteEvent]) {
        for event in events {
            transmit(label: event.label, track: false) { seq, ts, sender in
                event.packet(timestamp: ts, sequence: seq, sender: sender)
            }
        }
    }

    /// Main thread, every tick: heartbeat while `active` (stream passthrough + relay valid).
    func heartbeatTick(active: Bool, now: CFTimeInterval) {
        let on = active && mainConfig.isValid
        health.setActive(on, now: now)
        guard heartbeat.update(active: on, now: now) else { return }
        transmit(label: "ping", track: false, onSent: { [weak self] seq in
            self?.pingClock.noteSent(seq: seq, at: CACurrentMediaTime())   // `queue`
        }) { seq, ts, sender in
            EdgeRelayPacket(type: .ping, timestamp: ts, sequence: seq, sender: sender)
        }
    }

    /// Main thread: msg_ids of type_text chunks the PC never acked (only once the PC is known to
    /// ack, i.e. a pc_status was seen; an older PC never acks and nothing is reported).
    func expireUnackedText(now: CFTimeInterval) -> [String] {
        acks.expire(now: now, pcSupportsAcks: health.supportsV2)
    }

    /// Mac speech relay: types `text` on the PC (main thread). Chunks of <= 900 UTF-8 bytes, each
    /// sent 3 times 40 ms apart with the SAME msg_id but a NEW seq and fresh ts per copy (the PC
    /// replay window needs strictly increasing seq; its msg_id dedup types each chunk once). Every
    /// copy of chunk i goes before chunk i + 1, and a second utterance queues behind the first.
    /// A level-2 PC acks each copy: the remaining copies of an acked chunk are skipped.
    func sendTypeText(_ text: String) {
        guard mainConfig.isValid else { return }
        textCounter += 1
        let plan = EdgeRelaySpeech.plan(text: text, baseID: "\(textSession)-\(textCounter)")
        guard !plan.isEmpty else { return }
        let now = CACurrentMediaTime()
        let base = max(now, nextTextSlot)
        nextTextSlot = base + Double(plan.count) * EdgeRelaySpeech.copySpacing
        var lastCopyAt: [String: Double] = [:]
        for item in plan { lastCopyAt[item.msgId] = max(lastCopyAt[item.msgId] ?? 0, base + item.delay) }
        for (id, at) in lastCopyAt { acks.register(msgId: id, lastCopyAt: at) }
        for item in plan {
            let due = base + item.delay - now
            let fire: () -> Void = { [weak self] in
                guard let self else { return }
                // The PC already confirmed this chunk: the remaining copies are not needed.
                if item.copy > 0 && self.acks.isAcked(item.msgId) { return }
                self.transmit(label: "type_text") { seq, ts, sender in
                    EdgeRelaySpeech.typeTextPacket(item, timestamp: ts, sequence: seq, sender: sender)
                }
            }
            if due <= 0.0005 { fire() } else { DispatchQueue.main.asyncAfter(deadline: .now() + due, execute: fire) }
        }
    }

    /// Main thread: stamps the send status and hands the packet to `queue`, where seq is assigned
    /// in FIFO order (strictly increasing in send order), signed and sent.
    private func transmit(label: String, track: Bool = true, onSent: ((UInt64) -> Void)? = nil,
                          _ build: @escaping (UInt64, Double, String) -> EdgeRelayPacket) {
        guard mainConfig.isValid else { return }
        if track {
            statusLock.lock()
            lastSendType = label
            lastSendTime = Date()
            lastSendError = ""
            statusLock.unlock()
        }
        queue.async { [self] in
            guard config.isValid else { return }
            sequence += 1
            let packet = build(sequence, Date().timeIntervalSince1970, senderID)
            let json = EdgeRelayCodec.canonicalJSON(packet)
            let hmac = EdgeRelayHMACCompute.compute(json: json, secret: config.secret)
            let data = EdgeRelayCodec.encode(packet, hmac: hmac)
            apply(link.handle(.send, now: CACurrentMediaTime()), reason: "send")
            onSent?(sequence)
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

    // MARK: replies (main)

    private func deliver(_ reply: EdgeRelayReply) {
        let now = CACurrentMediaTime()
        switch reply {
        case .pcStatus(let status, let rtt, let macNow):
            let before = health.state(now: now)
            let hadController = health.lastStatus.map { $0.controllers > 0 }
            health.notePCStatus(status, rttMs: rtt, macNow: macNow, now: now)
            let after = health.state(now: now)
            let hasController = health.lastStatus.map { $0.controllers > 0 }
            if before != after || (hadController != nil && hasController != nil && hadController != hasController) {
                log("edgeRelay: PC \(status.sender) \(after == .online ? "online" : "\(after)") · controllers=\(status.controllers)"
                    + (status.hidError.map { " hid_err=\($0)" } ?? "") + " service=\(status.serviceState) version=\(status.version)")
            }
        case .pong(let ts, let rtt, let macNow):
            let before = health.state(now: now)
            health.notePong(pcTimestamp: ts, rttMs: rtt, macNow: macNow, now: now)
            if before != health.state(now: now) { log("edgeRelay: PC answered with a legacy pong (older PC app: no pc_status / emergency mouse)") }
        case .textAck(let msgId, let status):
            if acks.noteAck(msgId: msgId) { log("edgeRelay: type_text \(msgId) acked by the PC (\(status ?? "-"))") }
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
        receiveNext(conn)
    }

    /// `queue`. One outstanding receive per connection; re-armed after every datagram. A receive
    /// error (e.g. ICMP port unreachable while the PC app is closed) re-arms after a pause instead
    /// of ending the reply path for good.
    private func receiveNext(_ conn: NWConnection) {
        conn.receiveMessage { [weak self] data, _, _, error in
            guard let self, self.connection === conn else { return }   // replaced / cancelled
            if let data, !data.isEmpty { self.handleReply(data) }
            if let error {
                self.logError("relay receive: \(error.localizedDescription)")
                self.queue.asyncAfter(deadline: .now() + 0.5) { [weak self] in
                    guard let self, self.connection === conn else { return }
                    self.receiveNext(conn)
                }
                return
            }
            self.receiveNext(conn)
        }
    }

    /// `queue`: verify and decode one reply; anything that is not a valid level-2 reply (or a
    /// legacy pong) is dropped, with a throttled log line.
    private func handleReply(_ data: Data) {
        guard data.count <= EdgeRelaySpec.maxPacketBytes else { return dropReply("oversize reply (\(data.count) bytes)") }
        guard let parts = EdgeRelayCodec.split(data) else { return dropReply("malformed reply") }
        guard EdgeRelayHMACCompute.verify(json: parts.json, claimedHex: parts.hmac, secret: config.secret) else {
            return dropReply("reply HMAC mismatch (secret differs on the PC?)")
        }
        guard let packet = EdgeRelayCodec.decode(parts.json) else { return }   // unknown (newer) type: ignored
        let macNow = Date().timeIntervalSince1970
        let mono = CACurrentMediaTime()
        switch packet.type {
        case .pong:
            // Legacy PC: seq is always 0, so no replay window; health checks the timestamp.
            let rtt = pingClock.rtt(pingSeq: nil, now: mono)
            post(.pong(pcTimestamp: packet.timestamp, rttMs: rtt, macNow: macNow))
        case .pcStatus:
            guard let status = EdgeRelayPCStatus(packet) else { return }
            switch replyReplay.check(sender: packet.sender ?? "", timestamp: packet.timestamp, sequence: packet.sequence, now: macNow) {
            case .ok:
                post(.pcStatus(status, rttMs: pingClock.rtt(pingSeq: status.pingSeq, now: mono), macNow: macNow))
            case .timestampTooOld, .timestampTooNew:
                // Signed by the PC but outside ±30 s: only the skew is used (health ignores the data).
                post(.pcStatus(status, rttMs: nil, macNow: macNow))
            case .sequenceReplay:
                dropReply("replayed pc_status")
            }
        case .typeTextAck:
            guard let id = packet.msgId else { return }
            guard replyReplay.check(sender: packet.sender ?? "", timestamp: packet.timestamp, sequence: packet.sequence, now: macNow) == .ok else {
                return dropReply("type_text_ack outside the replay window")
            }
            post(.textAck(msgId: id, status: packet.status))
        default:
            dropReply("unexpected \(packet.type.rawValue) from the PC")
        }
    }

    private func post(_ reply: EdgeRelayReply) {
        DispatchQueue.main.async { [weak self] in self?.deliver(reply) }
    }

    private func dropReply(_ why: String) {
        let now = CACurrentMediaTime()
        guard now - lastReplyDropLog >= 60 else { return }
        lastReplyDropLog = now
        log("edgeRelay: dropped \(why)")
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
