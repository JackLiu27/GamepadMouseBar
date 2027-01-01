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
    /// Mac speech relay: recognized text for the PC to type at its caret (`text`, `msg_id`).
    case typeText = "type_text"
    /// Mac speech relay state for the PC HUD (`state`, optional `preview` / `reason`).
    case voiceStatus = "voice_status"
    // Protocol level 2 (Edge Relay v2, protocol/edge-relay.json). A level-1 peer decodes these as
    // unknown and drops them (never an error), so old / new Mac and PC stay compatible.
    /// PC -> Mac, the reply to a ping: controllers, mouse_mode, service_state, version, ...
    case pcStatus = "pc_status"
    /// PC -> Mac: one type_text chunk (`msg_id`) arrived; the Mac stops retransmitting it.
    case typeTextAck = "type_text_ack"
    /// Mac -> PC: emergency remote mouse on / off (`enabled`), repeated as keepalive.
    case remoteMode = "remote_mode"
    /// Mac -> PC: relative pointer move (`dx`, `dy`, pixels).
    case remoteMove = "remote_move"
    /// Mac -> PC: mouse button (`button` left / right / middle, `down`).
    case remoteClick = "remote_click"
    /// Mac -> PC: wheel (`dx`, `dy`, WHEEL_DELTA units; dy > 0 scrolls up).
    case remoteScroll = "remote_scroll"
    /// Mac -> PC: one allowlisted key tap (`key`, EdgeRelayRemote.allowedKeys).
    case remoteKey = "remote_key"
}

/// voice_status `state` values. `partial` (protocol level 3): the live transcript while listening;
/// a PC that does not know it ignores it (unknown state: nothing shown).
enum EdgeRelayVoiceState: String, CaseIterable {
    case listening, partial, processing, done, error
}

struct EdgeRelayPacket {
    let version: Int
    let type: EdgeRelayPacketType
    let slot: String?
    let timestamp: Double
    let sequence: UInt64
    let sender: String?
    /// type_text: the text (at most EdgeRelaySpeech.maxTextBytes UTF-8 bytes per packet).
    let text: String?
    /// type_text: shared by the retransmits of one chunk (each has its own seq / ts).
    let msgId: String?
    /// voice_status: EdgeRelayVoiceState raw value.
    let state: String?
    /// voice_status: optional short preview / error hint (EdgeRelaySpeech.maxStatusChars).
    let preview: String?
    let reason: String?

    // Level-2 fields (all optional on the wire; set after init). Wire keys in canonicalJSON.
    /// remote_click: left / right / middle.
    var button: String? = nil
    /// pc_status: usable controllers on the PC.
    var controllers: Int? = nil
    /// remote_click: press / release.
    var down: Bool? = nil
    /// remote_move (pixels) / remote_scroll (WHEEL_DELTA units).
    var dx: Int? = nil
    var dy: Int? = nil
    /// remote_mode.
    var enabled: Bool? = nil
    /// pc_status: last HID open error while no pad is present (1167 = device not connected).
    var hidError: Int? = nil
    /// remote_key: EdgeRelayRemote.allowedKeys.
    var key: String? = nil
    /// pc_status: PC Mouse Mode.
    var mouseMode: Bool? = nil
    /// pc_status: seq of the ping it answers (RTT).
    var pingSeq: UInt64? = nil
    /// pc_status: emergency remote input accepted for this sender right now.
    var remote: Bool? = nil
    /// pc_status: ok / degraded / not_installed.
    var serviceState: String? = nil
    /// voice_status (level 3): the voice session id (increasing per sender), so the PC drops late
    /// updates of an older session and starts a new one even when its listening packet was lost.
    var session: Int? = nil
    /// type_text_ack: accepted / duplicate / rejected.
    var status: String? = nil
    /// pc_status: PC app version (wire key "version"; `version` above is the wire version "v").
    var appVersion: String? = nil

    init(type: EdgeRelayPacketType, slot: String? = nil, timestamp: Double, sequence: UInt64, sender: String? = nil,
         text: String? = nil, msgId: String? = nil, state: String? = nil, preview: String? = nil, reason: String? = nil) {
        self.init(version: 1, type: type, slot: slot, timestamp: timestamp, sequence: sequence, sender: sender,
                  text: text, msgId: msgId, state: state, preview: preview, reason: reason)
    }

    init(version: Int, type: EdgeRelayPacketType, slot: String?, timestamp: Double, sequence: UInt64, sender: String?,
         text: String? = nil, msgId: String? = nil, state: String? = nil, preview: String? = nil, reason: String? = nil) {
        self.version = version
        self.type = type
        self.slot = slot
        self.timestamp = timestamp
        self.sequence = sequence
        self.sender = sender
        self.text = text
        self.msgId = msgId
        self.state = state
        self.preview = preview
        self.reason = reason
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
        // Keys in byte order (protocol/edge-relay.json): button controllers down dx dy enabled
        // hid_err key mouse_mode msg_id ping_seq preview reason remote sender seq service_state
        // session slot state status text ts type v version. Level-1 packets set none of the level-2
        // fields, so they encode exactly as before.
        var parts: [(String, String)] = []
        func str(_ key: String, _ value: String?) {
            if let value { parts.append((key, "\"\(escapeJSON(value))\"")) }
        }
        func int(_ key: String, _ value: Int?) {
            if let value { parts.append((key, "\(value)")) }
        }
        func bool(_ key: String, _ value: Bool?) {
            if let value { parts.append((key, value ? "true" : "false")) }
        }
        str("button", packet.button)
        int("controllers", packet.controllers)
        bool("down", packet.down)
        int("dx", packet.dx)
        int("dy", packet.dy)
        bool("enabled", packet.enabled)
        int("hid_err", packet.hidError)
        str("key", packet.key)
        bool("mouse_mode", packet.mouseMode)
        str("msg_id", packet.msgId)
        if let p = packet.pingSeq { parts.append(("ping_seq", "\(p)")) }
        str("preview", packet.preview)
        str("reason", packet.reason)
        bool("remote", packet.remote)
        str("sender", packet.sender)
        parts.append(("seq", "\(packet.sequence)"))
        str("service_state", packet.serviceState)
        int("session", packet.session)
        str("slot", packet.slot)
        str("state", packet.state)
        str("status", packet.status)
        str("text", packet.text)
        parts.append(("ts", formatTimestamp(packet.timestamp)))
        parts.append(("type", "\"\(packet.type.rawValue)\""))
        parts.append(("v", "\(packet.version)"))
        str("version", packet.appVersion)
        let body = parts.map { "\"\($0.0)\":\($0.1)" }.joined(separator: ",")
        return "{\(body)}"
    }

    static func formatTimestamp(_ ts: Double) -> String {
        String(format: "%.3f", ts)
    }

    /// Same bytes as Windows (EdgeRelayCodec.EscapeJson): \" \\ \n \r \t, every other control
    /// character below U+0020 as \u00xx (lowercase hex), everything else (CJK, emoji, "/") raw UTF-8.
    /// Walks Unicode scalars, not Characters: "\r\n" or a quote followed by a combining mark is one
    /// Character and would otherwise slip through unescaped. Strings without control characters
    /// (every legacy sender / slot) escape exactly as before.
    static func escapeJSON(_ s: String) -> String {
        var result = ""
        result.unicodeScalars.reserveCapacity(s.unicodeScalars.count)
        for u in s.unicodeScalars {
            switch u {
            case "\"": result += "\\\""
            case "\\": result += "\\\\"
            case "\n": result += "\\n"
            case "\r": result += "\\r"
            case "\t": result += "\\t"
            default:
                if u.value < 0x20 {
                    let hex = String(u.value, radix: 16)
                    result += "\\u00" + (hex.count < 2 ? "0" + hex : hex)
                } else {
                    result.unicodeScalars.append(u)
                }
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
        return decode(object: obj)
    }

    /// Unknown types, a wrong wire version or a type missing its required fields give nil (the
    /// packet is ignored). An optional field of the wrong JSON type is treated as absent (same
    /// rule as Windows, protocol/edge-relay.json "non_string_optional_fields").
    static func decode(object obj: [String: Any]) -> EdgeRelayPacket? {
        guard let v = obj["v"] as? Int, v == 1 else { return nil }
        guard let typeStr = obj["type"] as? String,
              let type = EdgeRelayPacketType(rawValue: typeStr) else { return nil }
        guard let ts = obj["ts"] as? Double, ts.isFinite else { return nil }
        let seq: UInt64
        if let n = obj["seq"] as? Int, n >= 0 { seq = UInt64(n) }
        else if let n = obj["seq"] as? Double, n.isFinite, n >= 0, n < 1.8e19 { seq = UInt64(n) }
        else { return nil }
        let slot = obj["slot"] as? String
        let sender = obj["sender"] as? String
        let text = obj["text"] as? String
        let msgId = obj["msg_id"] as? String
        let state = obj["state"] as? String
        var p = EdgeRelayPacket(version: v, type: type, slot: slot, timestamp: ts, sequence: seq, sender: sender,
                                text: text, msgId: msgId, state: state,
                                preview: obj["preview"] as? String, reason: obj["reason"] as? String)
        func int(_ key: String) -> Int? {
            // JSON booleans bridge to NSNumber too: only real numbers count.
            guard let n = obj[key] as? NSNumber, !isBool(n) else { return nil }
            return obj[key] as? Int
        }
        func bool(_ key: String) -> Bool? {
            guard let n = obj[key] as? NSNumber, isBool(n) else { return nil }
            return n.boolValue
        }
        p.button = obj["button"] as? String
        p.controllers = int("controllers")
        p.down = bool("down")
        p.dx = int("dx")
        p.dy = int("dy")
        p.enabled = bool("enabled")
        p.hidError = int("hid_err")
        p.key = obj["key"] as? String
        p.mouseMode = bool("mouse_mode")
        if let n = int("ping_seq"), n >= 0 { p.pingSeq = UInt64(n) }
        p.remote = bool("remote")
        p.serviceState = obj["service_state"] as? String
        p.session = int("session")
        p.status = obj["status"] as? String
        p.appVersion = obj["version"] as? String
        guard hasRequiredFields(p) else { return nil }
        return p
    }

    /// protocol/edge-relay.json "messages[].required".
    static func hasRequiredFields(_ p: EdgeRelayPacket) -> Bool {
        switch p.type {
        case .voiceDown, .voiceUp, .toggleMode, .ping, .pong: return true
        case .fnSlot: return true   // v1 never required slot on decode; the PC ignores a slot-less fn_slot
        case .typeText: return p.text != nil && !(p.msgId ?? "").isEmpty
        case .voiceStatus: return !(p.state ?? "").isEmpty
        case .pcStatus: return p.controllers != nil && p.mouseMode != nil && p.serviceState != nil && p.appVersion != nil
        case .typeTextAck: return !(p.msgId ?? "").isEmpty
        case .remoteMode: return p.enabled != nil
        case .remoteMove, .remoteScroll: return p.dx != nil && p.dy != nil
        case .remoteClick: return p.button != nil && p.down != nil
        case .remoteKey: return p.key != nil
        }
    }

    /// CFBoolean-backed NSNumber (JSON true / false) vs. a real number.
    private static func isBool(_ n: NSNumber) -> Bool {
        CFGetTypeID(n) == CFBooleanGetTypeID()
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
    /// Senders remembered (protocol/edge-relay.json "replay_window_entries").
    static let capacity = 64
    /// |ts − now| limit (protocol/edge-relay.json "timestamp_window_seconds").
    static let defaultMaxAgeSec: Double = 30.0
    private let maxEntries = EdgeRelayReplayWindow.capacity

    init(maxAgeSec: Double = EdgeRelayReplayWindow.defaultMaxAgeSec) {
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

// MARK: - Speech relay: type_text chunking and retransmit plan

enum EdgeRelaySpeech {
    /// Text bytes per type_text packet (UTF-8): one datagram stays well below a Wi-Fi MTU-ish size
    /// even with JSON escaping, and far below the 64 KB UDP limit.
    static let maxTextBytes = 900
    /// Each chunk is sent this many times in total (original + 2 retransmits) ...
    static let copies = 3
    /// ... this far apart. Every copy is a fresh packet (new seq, fresh ts) with the same msg_id:
    /// the PC replay window needs a strictly increasing seq, the PC msg_id dedup types it once.
    static let copySpacing: Double = 0.040
    /// voice_status preview / reason are cut to this many Characters.
    static let maxStatusChars = 120
    /// voice_status partial: the live transcript is at most this many UTF-8 bytes (a whole 30 s
    /// dictation fits; the datagram stays far below max_packet_bytes even fully escaped).
    static let maxLivePreviewBytes = 1200
    /// A changed live transcript is sent at most this often (~6.7 updates per second).
    static let livePreviewMinInterval: Double = 0.15
    /// A too-long transcript loses its head in steps of this many Characters, so the PC's line
    /// wrap (greedy from the start) re-flows only now and then instead of on every word.
    static let livePreviewHeadStep = 32

    /// Splits `text` into chunks of at most `maxBytes` UTF-8 bytes on Character (grapheme)
    /// boundaries. A single Character larger than `maxBytes` (pathological combining-mark stacks)
    /// is split on Unicode scalar boundaries instead. Empty text gives no chunks.
    static func chunks(_ text: String, maxBytes: Int = maxTextBytes) -> [String] {
        precondition(maxBytes >= 4, "a chunk must hold one scalar")
        var result: [String] = []
        var current = ""
        var currentBytes = 0
        func flush() {
            if !current.isEmpty { result.append(current) }
            current = ""
            currentBytes = 0
        }
        for ch in text {
            let n = String(ch).utf8.count
            if n > maxBytes {
                flush()
                for u in ch.unicodeScalars {
                    let un = String(u).utf8.count
                    if currentBytes + un > maxBytes { flush() }
                    current.unicodeScalars.append(u)
                    currentBytes += un
                }
                flush()
                continue
            }
            if currentBytes + n > maxBytes { flush() }
            current.append(ch)
            currentBytes += n
        }
        flush()
        return result
    }

    /// msg_id of chunk `index` of `count`: the base id alone for a single chunk, "<id>-<index>" otherwise.
    static func chunkMessageID(base: String, index: Int, count: Int) -> String {
        count <= 1 ? base : "\(base)-\(index)"
    }

    struct PlannedSend: Equatable {
        let delay: Double
        let text: String
        let msgId: String
        let copy: Int
    }

    /// Every datagram for one utterance, in send order: chunk i's copies all go out before chunk
    /// i + 1's first copy, so chunks are typed in order. The caller builds each packet when it is
    /// due (EdgeRelaySender: seq += 1, fresh ts).
    static func plan(text: String, baseID: String, maxBytes: Int = maxTextBytes,
                     copies: Int = copies, spacing: Double = copySpacing) -> [PlannedSend] {
        let parts = chunks(text, maxBytes: maxBytes)
        var out: [PlannedSend] = []
        for (i, part) in parts.enumerated() {
            let id = chunkMessageID(base: baseID, index: i, count: parts.count)
            for c in 0..<max(1, copies) {
                out.append(PlannedSend(delay: Double(out.count) * spacing, text: part, msgId: id, copy: c))
            }
        }
        return out
    }

    /// Cuts a voice_status preview / reason to `maxStatusChars` Characters ("…" appended).
    static func clip(_ s: String?, max: Int = maxStatusChars) -> String? {
        guard let s else { return nil }
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.isEmpty { return nil }
        return t.count <= max ? t : String(t.prefix(max)) + "…"
    }

    /// voice_status partial text: one line (newline / tab / CR -> one space, other control characters
    /// dropped), trimmed, at most `maxBytes` UTF-8 bytes. Longer text keeps its TAIL: "…" + the
    /// latest words, cut on a Character (grapheme) boundary at a multiple of livePreviewHeadStep.
    /// nil when nothing is left.
    static func livePreview(_ s: String?, maxBytes: Int = maxLivePreviewBytes) -> String? {
        guard let s else { return nil }
        var scalars = String.UnicodeScalarView()
        var lastWasSpace = false
        for u in s.unicodeScalars {
            let v = u.value
            if v == 0x0A || v == 0x09 || v == 0x0D {
                if !lastWasSpace { scalars.append(" ") }
                lastWasSpace = true
                continue
            }
            if v < 0x20 || v == 0x7F || (v >= 0x80 && v <= 0x9F) { continue }
            scalars.append(u)
            lastWasSpace = u == " "
        }
        let clean = String(scalars).trimmingCharacters(in: .whitespacesAndNewlines)
        if clean.isEmpty { return nil }
        if clean.utf8.count <= maxBytes { return clean }
        let ellipsis = "…"
        let budget = maxBytes - ellipsis.utf8.count
        guard budget > 0 else { return nil }
        let chars = Array(clean)
        // suffixBytes[k] = UTF-8 bytes of chars[k...]
        var suffixBytes = [Int](repeating: 0, count: chars.count + 1)
        for i in stride(from: chars.count - 1, through: 0, by: -1) {
            suffixBytes[i] = suffixBytes[i + 1] + String(chars[i]).utf8.count
        }
        func tail(from k: Int) -> String? {
            let t = String(chars[k...]).trimmingCharacters(in: .whitespaces)
            return t.isEmpty ? nil : ellipsis + t
        }
        let step = max(1, livePreviewHeadStep)
        var k = step
        while k < chars.count {
            if suffixBytes[k] <= budget { return tail(from: k) }
            k += step
        }
        // Pathological (a few huge Characters): the smallest exact cut that fits.
        for j in 1..<chars.count where suffixBytes[j] <= budget { return tail(from: j) }
        return nil
    }

    /// Builds the packet for one planned send (pure; the sender supplies seq / ts / sender).
    static func typeTextPacket(_ s: PlannedSend, timestamp: Double, sequence: UInt64, sender: String?) -> EdgeRelayPacket {
        EdgeRelayPacket(type: .typeText, timestamp: timestamp, sequence: sequence, sender: sender, text: s.text, msgId: s.msgId)
    }

    /// `session`: the Mac voice session id (level 3; older PCs ignore the field). `partial` carries
    /// the live transcript (`livePreview`), every other state a short clipped preview / reason.
    static func voiceStatusPacket(_ state: EdgeRelayVoiceState, preview: String? = nil, reason: String? = nil,
                                  session: Int? = nil,
                                  timestamp: Double, sequence: UInt64, sender: String?) -> EdgeRelayPacket {
        var p = EdgeRelayPacket(type: .voiceStatus, timestamp: timestamp, sequence: sequence, sender: sender,
                                state: state.rawValue, preview: state == .partial ? livePreview(preview) : clip(preview),
                                reason: clip(reason))
        p.session = session
        return p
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

/// Same constants as windows/src/GamepadMouseBar.Core/EdgeRelay.cs EdgeRelaySpeechTestVector.
enum EdgeRelaySpeechTestVector {
    static let secret = EdgeRelayTestVector.secret
    static let typeTextText = "你好，世界！Hi \"GMB\" \\ 1\n2\t3\u{1}😀"
    static let typeText = EdgeRelayPacket(type: .typeText, timestamp: 1735500000.250, sequence: 43, sender: "mac-mini",
                                          text: typeTextText, msgId: "a1b2c3-0")
    static let typeTextCanonicalJSON = "{\"msg_id\":\"a1b2c3-0\",\"sender\":\"mac-mini\",\"seq\":43,\"text\":\"你好，世界！Hi \\\"GMB\\\" \\\\ 1\\n2\\t3\\u0001😀\",\"ts\":1735500000.250,\"type\":\"type_text\",\"v\":1}"
    static let typeTextHmacHex = "8b1d1cf7c206b95ea06eb265f71cd414a6765e12ab7771256ad3e458060562ac"

    static let voiceStatus = EdgeRelayPacket(type: .voiceStatus, timestamp: 1735500000.500, sequence: 44, sender: "mac-mini",
                                             state: "done", preview: "已输入：你好")
    static let voiceStatusCanonicalJSON = "{\"preview\":\"已输入：你好\",\"sender\":\"mac-mini\",\"seq\":44,\"state\":\"done\",\"ts\":1735500000.500,\"type\":\"voice_status\",\"v\":1}"
    static let voiceStatusHmacHex = "5f43e6dc196980ca5557bc6690755bc31bf440181ff135a3c1ca5eabb04a4b2e"
}

// MARK: - Settings schema extension

extension SettingsSchema {
    static let edgeRelayEnabled = "edgeRelay.enabled"
    static let edgeRelayTargetHost = "edgeRelay.targetHost"
    static let edgeRelayPort = "edgeRelay.port"
    static let edgeRelaySecret = "edgeRelay.secret"
}
