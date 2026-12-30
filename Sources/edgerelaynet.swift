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

final class EdgeRelaySender {
    private var connection: NWConnection?
    private let queue = DispatchQueue(label: "io.github.jackliu27.GamepadMouseBar.edgeRelay", qos: .userInteractive)
    private var config: EdgeRelayConfig
    private var sequence: UInt64 = 0
    private var lastErrorLog: CFTimeInterval = 0
    private let errorLogInterval: CFTimeInterval = 10.0
    private let senderID: String = {
        let host = Host.current().localizedName ?? "mac"
        let session = String(UInt32.random(in: 0...UInt32.max), radix: 16)
        return "\(host)#\(session)"
    }()
    private(set) var lastSendType: String = ""
    private(set) var lastSendTime: Date? = nil
    private(set) var lastSendError: String = ""

    init() {
        self.config = EdgeRelayConfig.load()
    }

    func reloadConfig() {
        let newConfig = EdgeRelayConfig.load()
        if newConfig.targetHost != config.targetHost || newConfig.port != config.port {
            tearDown()
        }
        config = newConfig
    }

    var isActive: Bool { config.isValid }

    var lastSendDescription: String {
        guard let t = lastSendTime else { return "" }
        let ago = Int(Date().timeIntervalSince(t))
        let timeStr = ago < 60 ? "\(ago)s ago" : "\(ago / 60)m ago"
        if lastSendError.isEmpty {
            return "\(lastSendType) · \(timeStr)"
        }
        return "\(lastSendType) · \(timeStr) · \(lastSendError)"
    }

    func send(_ type: EdgeRelayPacketType, slot: String? = nil) {
        guard config.isValid else { return }
        sequence += 1
        let packet = EdgeRelayPacket(
            type: type,
            slot: slot,
            timestamp: Date().timeIntervalSince1970,
            sequence: sequence,
            sender: senderID
        )
        let json = EdgeRelayCodec.canonicalJSON(packet)
        let hmac = EdgeRelayHMACCompute.compute(json: json, secret: config.secret)
        let data = EdgeRelayCodec.encode(packet, hmac: hmac)

        lastSendType = type.rawValue
        lastSendTime = Date()
        lastSendError = ""

        ensureConnection()
        connection?.send(content: data, completion: .contentProcessed { [weak self] error in
            if let error {
                self?.lastSendError = error.localizedDescription
                self?.logError("relay send failed: \(error.localizedDescription)")
            }
        })
    }

    private func ensureConnection() {
        guard connection == nil else { return }
        let host = NWEndpoint.Host(config.targetHost)
        let port = NWEndpoint.Port(rawValue: config.port) ?? NWEndpoint.Port(rawValue: EdgeRelayConfig.defaultPort)!
        let conn = NWConnection(host: host, port: port, using: .udp)
        conn.stateUpdateHandler = { [weak self] state in
            if case .failed(let error) = state {
                self?.logError("relay connection failed: \(error.localizedDescription)")
                self?.tearDown()
            }
        }
        conn.start(queue: queue)
        connection = conn
    }

    func tearDown() {
        connection?.cancel()
        connection = nil
    }

    private func logError(_ msg: String) {
        let now = CACurrentMediaTime()
        guard now - lastErrorLog >= errorLogInterval else { return }
        lastErrorLog = now
        log("edgeRelay: \(msg)")
    }
}
