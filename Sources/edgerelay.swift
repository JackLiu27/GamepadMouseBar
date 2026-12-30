import Foundation

// MARK: - Edge Relay: pure logic (Foundation only, unit tested by scripts/test-macos.sh)
//
// Wire format v1: canonical JSON + "\n" + lowercase-hex HMAC-SHA256.
// The HMAC covers the canonical JSON bytes (UTF-8, no trailing newline).
// Canonical JSON: keys sorted alphabetically, no extra whitespace, optional fields omitted when nil.

enum EdgeRelayPacketType: String, CaseIterable {
    case voiceDown = "voice_down"
    case voiceUp = "voice_up"
    case toggleMode = "toggle_mode"
    case fnSlot = "fn_slot"
    case ping = "ping"
    case pong = "pong"
}

struct EdgeRelayPacket {
    let version: Int
    let type: EdgeRelayPacketType
    let slot: String?
    let timestamp: Double
    let sequence: UInt64
    let sender: String?

    init(type: EdgeRelayPacketType, slot: String? = nil, timestamp: Double, sequence: UInt64, sender: String? = nil) {
        self.version = 1
        self.type = type
        self.slot = slot
        self.timestamp = timestamp
        self.sequence = sequence
        self.sender = sender
    }

    init(version: Int, type: EdgeRelayPacketType, slot: String?, timestamp: Double, sequence: UInt64, sender: String?) {
        self.version = version
        self.type = type
        self.slot = slot
        self.timestamp = timestamp
        self.sequence = sequence
        self.sender = sender
    }
}

// MARK: - Config

struct EdgeRelayConfig {
    var enabled: Bool
    var targetHost: String
    var port: UInt16
    var secret: String

    static let defaultPort: UInt16 = 47891

    static func load() -> EdgeRelayConfig {
        let d = UserDefaults.standard
        let rawPort = d.integer(forKey: SettingsSchema.edgeRelayPort)
        let port = rawPort > 0 && rawPort <= Int(UInt16.max) ? UInt16(rawPort) : defaultPort
        return EdgeRelayConfig(
            enabled: d.bool(forKey: SettingsSchema.edgeRelayEnabled),
            targetHost: (d.string(forKey: SettingsSchema.edgeRelayTargetHost) ?? "").trimmingCharacters(in: .whitespacesAndNewlines),
            port: port,
            secret: (d.string(forKey: SettingsSchema.edgeRelaySecret) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        )
    }

    static func save(_ config: EdgeRelayConfig) {
        let d = UserDefaults.standard
        d.set(config.enabled, forKey: SettingsSchema.edgeRelayEnabled)
        d.set(config.targetHost, forKey: SettingsSchema.edgeRelayTargetHost)
        d.set(Int(config.port), forKey: SettingsSchema.edgeRelayPort)
        d.set(config.secret, forKey: SettingsSchema.edgeRelaySecret)
    }

    var isValid: Bool {
        enabled && !targetHost.isEmpty && !secret.isEmpty
    }
}

// MARK: - Packet encoding / decoding

enum EdgeRelayCodec {
    static func canonicalJSON(_ packet: EdgeRelayPacket) -> String {
        var parts: [(String, String)] = []
        if let sender = packet.sender {
            parts.append(("sender", "\"\(escapeJSON(sender))\""))
        }
        parts.append(("seq", "\(packet.sequence)"))
        if let slot = packet.slot {
            parts.append(("slot", "\"\(escapeJSON(slot))\""))
        }
        parts.append(("ts", formatTimestamp(packet.timestamp)))
        parts.append(("type", "\"\(packet.type.rawValue)\""))
        parts.append(("v", "\(packet.version)"))
        let body = parts.map { "\"\($0.0)\":\($0.1)" }.joined(separator: ",")
        return "{\(body)}"
    }

    static func formatTimestamp(_ ts: Double) -> String {
        String(format: "%.3f", ts)
    }

    static func escapeJSON(_ s: String) -> String {
        var result = ""
        for c in s {
            switch c {
            case "\"": result += "\\\""
            case "\\": result += "\\\\"
            case "\n": result += "\\n"
            case "\r": result += "\\r"
            case "\t": result += "\\t"
            default: result.append(c)
            }
        }
        return result
    }

    static func encode(_ packet: EdgeRelayPacket, hmac: String) -> Data {
        let json = canonicalJSON(packet)
        let wire = json + "\n" + hmac
        return Data(wire.utf8)
    }

    static func split(_ data: Data) -> (json: String, hmac: String)? {
        guard let str = String(data: data, encoding: .utf8) else { return nil }
        guard let idx = str.lastIndex(of: "\n") else { return nil }
        let json = String(str[str.startIndex..<idx])
        let hmac = String(str[str.index(after: idx)...])
        guard !json.isEmpty, !hmac.isEmpty else { return nil }
        return (json, hmac)
    }

    static func decode(_ json: String) -> EdgeRelayPacket? {
        guard let data = json.data(using: .utf8),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        guard let v = obj["v"] as? Int, v == 1 else { return nil }
        guard let typeStr = obj["type"] as? String,
              let type = EdgeRelayPacketType(rawValue: typeStr) else { return nil }
        guard let ts = obj["ts"] as? Double else { return nil }
        let seq: UInt64
        if let n = obj["seq"] as? Int { seq = UInt64(n) }
        else if let n = obj["seq"] as? Double { seq = UInt64(n) }
        else { return nil }
        let slot = obj["slot"] as? String
        let sender = obj["sender"] as? String
        return EdgeRelayPacket(version: v, type: type, slot: slot, timestamp: ts, sequence: seq, sender: sender)
    }
}

// MARK: - HMAC helpers (hex utilities and constant-time comparison)

enum EdgeRelayHMAC {
    static func hexEncode(_ bytes: [UInt8]) -> String {
        bytes.map { String(format: "%02x", $0) }.joined()
    }

    static func hexDecode(_ hex: String) -> [UInt8]? {
        let chars = Array(hex)
        guard chars.count % 2 == 0, chars.count > 0 else { return nil }
        var bytes: [UInt8] = []
        bytes.reserveCapacity(chars.count / 2)
        for i in stride(from: 0, to: chars.count, by: 2) {
            let pair = String(chars[i]) + String(chars[i + 1])
            guard let b = UInt8(pair, radix: 16) else { return nil }
            bytes.append(b)
        }
        return bytes
    }

    static func constantTimeEqual(_ a: [UInt8], _ b: [UInt8]) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<a.count { diff |= a[i] ^ b[i] }
        return diff == 0
    }

    static func constantTimeEqualHex(_ a: String, _ b: String) -> Bool {
        let aLower = a.lowercased()
        let bLower = b.lowercased()
        guard aLower.count == bLower.count else { return false }
        let aBytes = Array(aLower.utf8)
        let bBytes = Array(bLower.utf8)
        var diff: UInt8 = 0
        for i in 0..<aBytes.count { diff |= aBytes[i] ^ bBytes[i] }
        return diff == 0
    }
}

// MARK: - Private IP validation

enum EdgeRelayNetwork {
    static func isPrivateIP(_ address: String) -> Bool {
        let addr: String
        if let pct = address.firstIndex(of: "%") {
            addr = String(address[address.startIndex..<pct])
        } else {
            addr = address
        }

        let ipv4Parts = addr.split(separator: ".").compactMap { UInt8($0) }
        if ipv4Parts.count == 4 {
            let a = ipv4Parts[0], b = ipv4Parts[1]
            if a == 10 { return true }
            if a == 172 && (16...31).contains(b) { return true }
            if a == 192 && b == 168 { return true }
            if a == 127 { return true }
            if a == 169 && b == 254 { return true }
            if a == 100 && (64...127).contains(b) { return true }
            return false
        }

        let lower = addr.lowercased()
        if lower == "::1" { return true }
        if lower.hasPrefix("fe80") { return true }
        if lower.hasPrefix("fc") || lower.hasPrefix("fd") { return true }
        if lower.hasPrefix("::ffff:") {
            return isPrivateIP(String(lower.dropFirst(7)))
        }
        return false
    }
}

// MARK: - Replay protection

struct EdgeRelayReplayWindow {
    let maxAgeSec: Double
    private var entries: [String: (seq: UInt64, lastSeen: Double)] = [:]
    private let maxEntries = 64

    init(maxAgeSec: Double = 30.0) {
        self.maxAgeSec = maxAgeSec
    }

    enum Result {
        case ok
        case timestampTooOld
        case timestampTooNew
        case sequenceReplay
    }

    mutating func check(sender: String, timestamp: Double, sequence: UInt64, now: Double) -> Result {
        let age = now - timestamp
        if age > maxAgeSec { return .timestampTooOld }
        if age < -maxAgeSec { return .timestampTooNew }

        let key = sender.isEmpty ? "_default" : sender
        if let prev = entries[key], sequence <= prev.seq {
            return .sequenceReplay
        }
        entries[key] = (seq: sequence, lastSeen: now)
        if entries.count > maxEntries { evict(now: now) }
        return .ok
    }

    private mutating func evict(now: Double) {
        entries = entries.filter { now - $0.value.lastSeen <= maxAgeSec * 4 }
        if entries.count > maxEntries {
            let sorted = entries.sorted { $0.value.lastSeen < $1.value.lastSeen }
            let drop = entries.count - maxEntries
            for i in 0..<drop { entries.removeValue(forKey: sorted[i].key) }
        }
    }

    mutating func reset() {
        entries.removeAll()
    }
}

// MARK: - Cross-platform test vector

enum EdgeRelayTestVector {
    static let secret = "test-shared-secret-2024"
    static let packet = EdgeRelayPacket(
        type: .fnSlot,
        slot: "up",
        timestamp: 1735500000.000,
        sequence: 42,
        sender: "mac-mini"
    )
    static let canonicalJSON = "{\"sender\":\"mac-mini\",\"seq\":42,\"slot\":\"up\",\"ts\":1735500000.000,\"type\":\"fn_slot\",\"v\":1}"
    static let hmacHex = "4fb6f10c06cd69de0e29af3cd8aa9334612bd8a3402dd7dfd8db8ebb2466cb1b"
}

// MARK: - Settings schema extension

extension SettingsSchema {
    static let edgeRelayEnabled = "edgeRelay.enabled"
    static let edgeRelayTargetHost = "edgeRelay.targetHost"
    static let edgeRelayPort = "edgeRelay.port"
    static let edgeRelaySecret = "edgeRelay.secret"
}
