import Foundation

// MARK: - Pure controller logic (Foundation only, unit tested by scripts/test-macos.sh)

/// One bit per digital control, shared by the GameController and raw HID views of a DualSense
/// so the two can be compared.
enum PadButtons {
    static let cross: UInt32 = 1 << 0
    static let circle: UInt32 = 1 << 1
    static let square: UInt32 = 1 << 2
    static let triangle: UInt32 = 1 << 3
    static let l1: UInt32 = 1 << 4
    static let r1: UInt32 = 1 << 5
    static let l3: UInt32 = 1 << 6
    static let r3: UInt32 = 1 << 7
    static let up: UInt32 = 1 << 8
    static let down: UInt32 = 1 << 9
    static let left: UInt32 = 1 << 10
    static let right: UInt32 = 1 << 11
    static let options: UInt32 = 1 << 12
    static let create: UInt32 = 1 << 13
    static let touchpadClick: UInt32 = 1 << 14
    static let touching: UInt32 = 1 << 15
    // HID-only extras (never part of the GC/HID comparison)
    static let mic: UInt32 = 1 << 16
    static let leftPaddle: UInt32 = 1 << 17
    static let rightPaddle: UInt32 = 1 << 18
    static let fnLeft: UInt32 = 1 << 19
    static let fnRight: UInt32 = 1 << 20

    /// Bits both GameController and HID can see; used to pair a GCController with its HID device.
    static let comparable: UInt32 = (1 << 16) - 1
    static let dpad: UInt32 = up | down | left | right
    static let fn: UInt32 = fnLeft | fnRight

    /// DualSense input report button bytes (buttons[0..2]) plus touch state.
    static func fromHID(b0: UInt8, b1: UInt8, b2: UInt8, touching isTouching: Bool) -> UInt32 {
        var m: UInt32 = 0
        let hat = Int(b0 & 0x0F)
        if hat == 0 || hat == 1 || hat == 7 { m |= up }
        if hat == 1 || hat == 2 || hat == 3 { m |= right }
        if hat == 3 || hat == 4 || hat == 5 { m |= down }
        if hat == 5 || hat == 6 || hat == 7 { m |= left }
        if b0 & 0x10 != 0 { m |= square }
        if b0 & 0x20 != 0 { m |= cross }
        if b0 & 0x40 != 0 { m |= circle }
        if b0 & 0x80 != 0 { m |= triangle }
        if b1 & 0x01 != 0 { m |= l1 }
        if b1 & 0x02 != 0 { m |= r1 }
        if b1 & 0x10 != 0 { m |= create }
        if b1 & 0x20 != 0 { m |= options }
        if b1 & 0x40 != 0 { m |= l3 }
        if b1 & 0x80 != 0 { m |= r3 }
        if b2 & 0x02 != 0 { m |= touchpadClick }
        if b2 & 0x04 != 0 { m |= mic }
        if b2 & 0x10 != 0 { m |= fnLeft }
        if b2 & 0x20 != 0 { m |= fnRight }
        if b2 & 0x40 != 0 { m |= leftPaddle }
        if b2 & 0x80 != 0 { m |= rightPaddle }
        if isTouching { m |= touching }
        return m
    }
}

// MARK: - GameController <-> HID device pairing

struct HIDBindingPad: Equatable {
    let id: String
    /// GameController says this is a DualSense Edge (heuristic, may be wrong).
    let wantsEdge: Bool
    /// PadButtons.comparable bits currently held according to GameController.
    let mask: UInt32
}

struct HIDBindingDevice: Equatable {
    let key: String
    /// HID product id 0x0DF2.
    let isEdge: Bool
    /// PadButtons.comparable bits currently held according to the HID report.
    let mask: UInt32
}

/// Pairs DualSense GCControllers with their HID devices. Only DualSense pads may be passed in.
/// 1. one free pad and one free device of the same kind (Edge / plain) bind;
/// 2. one free pad and one free device left in total bind;
/// 3. otherwise a pad binds to the one device whose held buttons match it for `matchTicks`
///    consecutive updates (behavioural pairing, never enumeration order).
/// Unbound pads get no HID extras, touch or rumble rather than another pad's.
struct HIDBinder {
    static let matchTicks = 3

    private(set) var bindings: [String: String] = [:]   // pad id -> device key
    private var pending: [String: (device: String, count: Int)] = [:]

    func device(for padID: String) -> String? { bindings[padID] }

    func pad(for deviceKey: String) -> String? {
        bindings.first { $0.value == deviceKey }?.key
    }

    /// Returns the ids of pads that got a new binding.
    @discardableResult
    mutating func update(pads: [HIDBindingPad], devices: [HIDBindingDevice]) -> [String] {
        let padIDs = Set(pads.map { $0.id })
        let deviceKeys = Set(devices.map { $0.key })
        bindings = bindings.filter { padIDs.contains($0.key) && deviceKeys.contains($0.value) }
        pending = pending.filter { padIDs.contains($0.key) && deviceKeys.contains($0.value.device) }

        var newly: [String] = []
        var changed = true
        while changed {
            changed = false
            let boundDevices = Set(bindings.values)
            let freePads = pads.filter { bindings[$0.id] == nil }
            let freeDevices = devices.filter { !boundDevices.contains($0.key) }
            if freePads.isEmpty || freeDevices.isEmpty { break }

            for edge in [true, false] {
                let p = freePads.filter { $0.wantsEdge == edge }
                let d = freeDevices.filter { $0.isEdge == edge }
                if p.count == 1 && d.count == 1 {
                    bindings[p[0].id] = d[0].key
                    pending[p[0].id] = nil
                    newly.append(p[0].id)
                    changed = true
                }
            }
            if changed { continue }

            if freePads.count == 1 && freeDevices.count == 1 {
                bindings[freePads[0].id] = freeDevices[0].key
                pending[freePads[0].id] = nil
                newly.append(freePads[0].id)
                changed = true
                continue
            }

            for p in freePads {
                let mask = p.mask & PadButtons.comparable
                guard mask != 0 else { continue }
                let matches = freeDevices.filter { ($0.mask & PadButtons.comparable) == mask }
                let rivals = freePads.filter { $0.id != p.id && ($0.mask & PadButtons.comparable) == mask }
                guard matches.count == 1, rivals.isEmpty else { pending[p.id] = nil; continue }
                let d = matches[0].key
                let count = (pending[p.id]?.device == d) ? (pending[p.id]!.count + 1) : 1
                if count >= Self.matchTicks {
                    bindings[p.id] = d
                    pending[p.id] = nil
                    newly.append(p.id)
                    changed = true
                    break
                }
                pending[p.id] = (d, count)
            }
        }
        return newly
    }
}

// MARK: - Fn guard (keep Edge native Fn + △○✕□ profile switching collision-free)

/// While Fn is held, a face button, Options or Create that goes down is held back until it is
/// released, even if Fn is let go first. Buttons that were already down when Fn went down are
/// not touched (their own gesture code cancels release actions). D-pad stays live for Fn slots.
struct FnGuard {
    static let guarded: UInt32 = PadButtons.cross | PadButtons.circle | PadButtons.square
        | PadButtons.triangle | PadButtons.options | PadButtons.create

    private var previous: UInt32 = 0
    private var latched: UInt32 = 0
    /// Something other than the d-pad was pressed during the current Fn hold.
    private(set) var comboUsed = false

    mutating func filter(_ mask: UInt32, fnHeld: Bool) -> UInt32 {
        let rising = mask & ~previous
        previous = mask
        if fnHeld {
            latched |= rising & Self.guarded
            if rising & ~(PadButtons.dpad | PadButtons.fn) != 0 { comboUsed = true }
        } else {
            comboUsed = false
        }
        latched &= mask
        return mask & ~latched
    }

    func isHeldBack(_ bit: UInt32) -> Bool { latched & bit != 0 }
}

// MARK: - Rumble coalescing ("latest wins")

/// Every rumble request bumps a per-target generation; a pattern that is no longer current
/// stops at its next step and never writes again. Click pulses closer than `clickMinGap` are
/// dropped. Thread-safe: requests come from the main thread, patterns run on a rumble queue.
final class RumbleCoalescer {
    static let clickMinGap: Double = 0.040

    struct Token: Equatable {
        let target: String
        let generation: UInt64
    }

    private let lock = NSLock()
    private var generations: [String: UInt64] = [:]
    private var lastClick: [String: Double] = [:]

    func begin(target: String, isClick: Bool, now: Double) -> Token? {
        lock.lock(); defer { lock.unlock() }
        if suspendedFlag { return nil }
        if isClick {
            if let last = lastClick[target], now - last < Self.clickMinGap { return nil }
            lastClick[target] = now
        }
        let g = (generations[target] ?? 0) &+ 1
        generations[target] = g
        return Token(target: target, generation: g)
    }

    func isCurrent(_ token: Token) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return generations[token.target] == token.generation
    }

    /// Supersedes whatever is running on `target` (used for an explicit stop).
    func cancel(target: String) {
        lock.lock(); defer { lock.unlock() }
        generations[target] = (generations[target] ?? 0) &+ 1
    }

    private var suspendedFlag = false

    /// Stream passthrough: the stream client owns the pads. No new pattern starts (`begin` returns
    /// nil) and every running one is superseded on all targets.
    var isSuspended: Bool {
        lock.lock(); defer { lock.unlock() }
        return suspendedFlag
    }

    func setSuspended(_ suspended: Bool) {
        lock.lock(); defer { lock.unlock() }
        suspendedFlag = suspended
        if suspended { for key in generations.keys { generations[key] = generations[key]! &+ 1 } }
    }
}

// MARK: - Dictation input source

enum DictationInputSourcePolicy {
    /// Whether to switch to the preferred input source before dictation starts.
    /// No switch when the current source is the same input method (method vs mode id) or a
    /// sibling mode of the same input method (e.g. two Simplified Chinese layouts), so a
    /// Chinese user is never bounced out of Chinese and back.
    static func shouldSwitch(current: String?, preferred: String) -> Bool {
        guard !preferred.isEmpty else { return false }
        guard let current, !current.isEmpty else { return true }
        if current == preferred { return false }
        if current.hasPrefix(preferred + ".") || preferred.hasPrefix(current + ".") { return false }
        let family = parent(current)
        if family.contains(".inputmethod."), family == parent(preferred) {
            return false
        }
        return true
    }

    private static func parent(_ id: String) -> String {
        guard let dot = id.lastIndex(of: ".") else { return id }
        return String(id[..<dot])
    }
}
