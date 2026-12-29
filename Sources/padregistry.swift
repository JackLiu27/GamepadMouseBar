import Cocoa
import GameController

// MARK: - Per-controller model on macOS: transport, identity, dedup, capabilities
//
// Layer glue between GameController / IOKit (transport) and SeatManager (seats). Main thread.

final class PadRegistry {
    struct Entry {
        let id: String
        let key: String
        let family: PadFamily
        let transport: PadTransport
        let transportConfirmed: Bool
        var capabilities: PadCapabilities
    }

    let identities = IdentityResolver()
    private(set) var entries: [String: Entry] = [:]
    /// Sources hidden because the same controller is also visible on a better transport.
    private(set) var shadows: Set<String> = []
    private var lastSummary: [String: String] = [:]

    static var chinese: Bool { Locale.preferredLanguages.first?.hasPrefix("zh") ?? false }

    func entry(_ id: String?) -> Entry? {
        guard let id else { return nil }
        return entries[id]
    }

    static func family(_ c: GCController, hidEdge: Bool) -> PadFamily {
        let names = (c.productCategory + " " + (c.vendorName ?? "")).lowercased()
        if gcDualSenseProfile(c) != nil {
            return hidEdge || names.contains("edge") ? .dualSenseEdge : .dualSense
        }
        if names.contains("xbox") { return .xbox }
        if names.contains("joy-con") || names.contains("joycon") || names.contains("switch") { return .joyCon }
        return .other
    }

    /// Returns the ids that left (their held state must be released by the caller).
    @discardableResult
    func update(controllers: [GCController], now: Double) -> [String] {
        let hid = DualSenseHIDTouchReader.shared
        let audio = ControllerAudioManager.shared
        let live = Set(controllers.map { gcPadID($0) })
        let departed = entries.keys.filter { !live.contains($0) }
        for id in departed {
            identities.depart(id: id, now: now)
            entries.removeValue(forKey: id)
            lastSummary.removeValue(forKey: id)
        }

        var wiredPads: [(id: String, locationID: UInt32)] = []
        var sources: [SourceDedup.Source] = []
        for c in controllers {
            let id = gcPadID(c)
            let info = hid.info(padID: id)
            let fam = Self.family(c, hidEdge: info?.isEdge ?? false)
            let cls: (transport: PadTransport, confirmed: Bool)
            if let info {
                cls = TransportClassifier.classify(.init(transportProperty: info.transport, product: info.product, manufacturer: info.manufacturer))
            } else if fam.isDualSense {
                // Not paired with its HID device yet: GameController alone cannot tell the transport.
                cls = (.bluetooth, false)
            } else {
                cls = (.gameController, true)
            }
            let key = identities.resolve(id: id, mac: info?.mac, serial: info?.serial, family: fam,
                                         transport: cls.transport, fallback: c.productCategory, now: now)
            if cls.transport.isWiredClass, let info { wiredPads.append((id: id, locationID: info.locationID)) }
            sources.append(SourceDedup.Source(id: id, key: key, transport: cls.transport))

            var o = PadObservations()
            o.sawEdgeBits = info?.sawEdgeBits ?? false
            o.sawTouch = info?.sawTouch ?? false
            if let d = audio.device(for: id) {
                o.hapticAudioOutput = audio.hapticsReady(padID: id)
                o.micInput = d.inputChannels > 0
            }
            o.batteryReported = c.battery != nil
            o.hidLive = hid.isLive(padID: id)
            o.hasGameControllerHaptics = c.haptics != nil
            let caps = PadCapabilities.derive(family: fam, transport: cls.transport, observed: o)
            entries[id] = Entry(id: id, key: key, family: caps.family, transport: cls.transport,
                                transportConfirmed: cls.confirmed, capabilities: caps)
        }
        audio.pair(wiredPads)
        shadows = Set(sources.map { $0.id }).subtracting(SourceDedup.active(sources))

        for line in identities.drainLog() { log("identity: " + line) }
        for (id, e) in entries {
            let summary = describe(e, chinese: false).joined(separator: "; ")
            if lastSummary[id] != summary {
                lastSummary[id] = summary
                let inferred = e.transportConfirmed ? "" : " (inferred)"
                let shadow = shadows.contains(id) ? " SHADOW (same controller on a better transport)" : ""
                log("capabilities \(id) [\(e.key)] \(e.family.rawValue) via \(e.transport.rawValue)\(inferred)\(shadow): \(summary)")
            }
        }
        return departed
    }

    func describe(_ e: Entry, chinese: Bool) -> [String] {
        e.capabilities.describe(chinese: chinese).map { ($0.usable ? "✓ " : "✕ ") + $0.text }
    }
}

extension AppDelegate {
    /// A controller left (Bluetooth <-> DS5Dongle / USB switch, sleep, unplug): release whatever it
    /// may have been holding so nothing sticks while the same controller comes back elsewhere.
    func releaseForSourceChange(_ departed: [String]) {
        guard !departed.isEmpty else { return }
        releaseButtons()
        if leftPaddlePTTStarted || micPTTStarted {
            stopMacDictation(source: "controller-switch")
        }
        leftPaddlePTTStarted = false
        micPTTStarted = false
        leftPaddlePTTDownAt = nil
        micPTTDownAt = nil
        leftPaddleWasDown = false
        micWasDown = false
        createDownAt = nil
        createCanceled = true
        log("released held buttons / touch / dictation for departed controller(s) \(departed.joined(separator: ","))")
    }

    /// Menu: one submenu per controller with its seat, transport and capability lines.
    func addControllerMenuItems() {
        let chinese = PadRegistry.chinese
        let root = NSMenuItem(title: chinese ? "手柄与能力" : "Controllers & Capabilities", action: nil, keyEquivalent: "")
        let sub = NSMenu()
        if controllers.isEmpty {
            let none = NSMenuItem(title: chinese ? "没有手柄" : "No controller", action: nil, keyEquivalent: "")
            none.isEnabled = false
            sub.addItem(none)
        }
        for c in controllers {
            let id = controllerID(c)
            guard let e = padRegistry.entry(id) else { continue }
            let seat = mouseModes.seatNumber(id).map { "\($0)P" } ?? "–"
            let mode = mouseModes.isEnabled(id) ? (chinese ? "鼠标" : "Mouse") : (chinese ? "手柄" : "Gamepad")
            var title = "\(seat) · \(c.productCategory) · \(e.transport.label(chinese: chinese)) · \(mode)"
            if padRegistry.shadows.contains(id) { title += chinese ? "（重复连接，已忽略）" : " (duplicate, ignored)" }
            let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
            let caps = NSMenu()
            for line in e.capabilities.describe(chinese: chinese) {
                let li = NSMenuItem(title: line.text, action: nil, keyEquivalent: "")
                li.isEnabled = false
                li.state = line.usable ? .on : .off
                caps.addItem(li)
            }
            if e.capabilities.level(.builtInMic).usable {
                caps.addItem(.separator())
                let mic = NSMenuItem(title: chinese ? "听写麦克风：在「键盘 › 听写」里选择手柄麦克风…" : "Dictation mic: choose the controller in Keyboard › Dictation…",
                                     action: #selector(openDictationMicSettings), keyEquivalent: "")
                mic.target = self
                caps.addItem(mic)
            }
            item.submenu = caps
            sub.addItem(item)
        }
        sub.addItem(.separator())
        let keep = NSMenuItem(title: chinese ? "插入手柄时保持电视 / AirPods 为音频设备" : "Keep TV / AirPods as Audio Device When a Controller Plugs In",
                              action: #selector(toggleKeepAudioDefaults), keyEquivalent: "")
        keep.target = self
        keep.state = ControllerAudioManager.shared.keepDefaults ? .on : .off
        sub.addItem(keep)
        root.submenu = sub
        menu.addItem(root)
    }

    @objc func toggleKeepAudioDefaults() {
        ControllerAudioManager.shared.keepDefaults.toggle()
    }

    /// macOS has no public API to pick the Dictation microphone without changing the system default
    /// input, so the controller mic is chosen by the user in Keyboard › Dictation › Microphone source.
    @objc func openDictationMicSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.Keyboard-Settings.extension") {
            NSWorkspace.shared.open(url)
        }
    }
}
