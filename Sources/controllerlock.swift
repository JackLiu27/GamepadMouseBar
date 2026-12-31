import Foundation

// MARK: - Seats: 1P / 2P assignment and per-controller mouse mode
//
// Pure logic (Foundation only) so scripts/test-macos.sh can unit test it. The Windows port
// (windows/src/GamepadMouseBar.Core/ControllerLock.cs, ControllerMouseModes) follows the same rules
// and the same test vectors. Rules:
//   1. The 1P ("primary") starts with mouse mode ON; every other controller joins OFF.
//   2. Each controller toggles only its own flag. Turning one on is additive; 2P never steals 1P.
//   3. A controller that drops out and returns within `reconnectGrace` keeps its last setting.
//   4. The primary is remembered by stable identity. When it returns (even after the grace
//      period) while others stayed connected, it regains mouse mode.
//   5. Election prefers a remembered primary, then DualSense Edge, then DualSense, then
//      connection order. A better candidate that shows up within `settleWindow` of an election
//      takes over (pads that reconnect together in random order, e.g. over a stream).
//   6. Fallback: if exactly one controller is connected, nobody has mouse mode on and the user
//      did not switch that one off, it is switched on after `settleWindow`.
//   7. After everyone left (stream exit) the returning 1P is always back in mouse mode, and a pad
//      that has produced input always outranks one that has not (stale virtual pads).

/// One controller as the seat manager sees it.
struct SeatPad: Equatable {
    /// Per-connection id (changes on reconnect on macOS).
    let id: String
    /// Identity that survives reconnects when the platform can tell (HID serial / device path).
    /// Falls back to a model string. Empty means "use id".
    let stableKey: String
    /// 2 = DualSense Edge, 1 = DualSense, 0 = anything else.
    let rank: Int
    /// The pad has produced real input. Only used pads can be elected primary.
    var used: Bool = true
}

final class SeatManager {
    static let reconnectGrace: Double = 30
    static let settleWindow: Double = 2.0

    private(set) var connected: [String] = []
    private var enabled: [String: Bool] = [:]
    private var keyOf: [String: String] = [:]
    private var rankOf: [String: Int] = [:]
    private var usedOf: [String: Bool] = [:]
    private var arrivedAt: [String: Double] = [:]
    private var userTouched: Set<String> = []
    private var userOff: Set<String> = []
    private var dropped: [String: (on: Bool, userOff: Bool, at: Double)] = [:]
    private(set) var primaryKey: String? = nil
    private var rememberedKey: String? = nil
    private var electedAt: Double = -1000
    private var lastDepartureAt: Double = -1000

    var anyEnabled: Bool { connected.contains { enabled[$0] == true } }

    var primaryID: String? {
        guard let primaryKey else { return nil }
        return connected.first { keyOf[$0] == primaryKey }
    }

    func isEnabled(_ id: String?) -> Bool {
        guard let id else { return false }
        return enabled[id] == true
    }

    func isPrimary(_ id: String?) -> Bool {
        guard let id, let primaryKey else { return false }
        return keyOf[id] == primaryKey
    }

    /// 1 for the primary, then 2, 3, … in connection order. nil when not connected.
    func seatNumber(_ id: String?) -> Int? {
        guard let id, connected.contains(id) else { return nil }
        if isPrimary(id) { return 1 }
        var n = primaryID == nil ? 1 : 2
        for other in connected where !isPrimary(other) {
            if other == id { return n }
            n += 1
        }
        return nil
    }

    /// Flips this pad's flag and returns the new state.
    @discardableResult
    func toggle(_ id: String?) -> Bool {
        guard let id, enabled[id] != nil else { return false }
        return setEnabled(id, !(enabled[id] ?? false)) ?? false
    }

    /// Sets this pad's flag (a user action, like toggle). Returns the new state, nil when the pad
    /// is not connected. Other pads are never touched (turning one on is additive).
    @discardableResult
    func setEnabled(_ id: String?, _ on: Bool) -> Bool? {
        guard let id, enabled[id] != nil else { return nil }
        enabled[id] = on
        userTouched.insert(id)
        if on { userOff.remove(id) } else { userOff.insert(id) }
        return on
    }

    func sync(_ pads: [SeatPad], now: Double) {
        // Dedupe ids; make duplicate stable keys unique in list order.
        var next: [SeatPad] = []
        var seenIDs = Set<String>()
        var keyCount: [String: Int] = [:]
        for p in pads where !p.id.isEmpty && seenIDs.insert(p.id).inserted {
            var key = p.stableKey.isEmpty ? p.id : p.stableKey
            let n = (keyCount[key] ?? 0) + 1
            keyCount[key] = n
            if n > 1 { key += "#\(n)" }
            next.append(SeatPad(id: p.id, stableKey: key, rank: p.rank, used: p.used))
        }

        dropped = dropped.filter { now - $0.value.at <= SeatManager.reconnectGrace }
        let nextIDs = Set(next.map { $0.id })
        let departed = connected.filter { !nextIDs.contains($0) }
        let arrivals = next.filter { enabled[$0.id] == nil }
        let wasEmpty = connected.isEmpty
        var events = Set<String>()

        if !departed.isEmpty && departed.count == connected.count && arrivals.count == departed.count
            && arrivals.allSatisfy({ dropped[$0.stableKey] == nil && $0.stableKey != primaryKey }) {
            // Every pad was replaced in one step: same pads under new ids (source switch).
            let ordered = arrivals.enumerated().sorted {
                $0.element.rank != $1.element.rank ? $0.element.rank > $1.element.rank : $0.offset < $1.offset
            }.map { $0.element }
            let oldOrder = departed.sorted { isPrimary($0) && !isPrimary($1) }
            for (old, new) in zip(oldOrder, ordered) {
                enabled[new.id] = enabled[old] ?? false
                if userOff.contains(old) { userOff.insert(new.id) }
                if userTouched.contains(old) { userTouched.insert(new.id) }
                if keyOf[old] == primaryKey { primaryKey = new.stableKey }
                keyOf[new.id] = new.stableKey
                rankOf[new.id] = new.rank
                usedOf[new.id] = new.used
                arrivedAt[new.id] = arrivedAt[old] ?? now
            }
            for old in departed { forget(old) }
            connected = next.map { $0.id }
            evaluate(now: now, events: events)
            return
        }

        for id in departed {
            if let key = keyOf[id] {
                dropped[key] = (enabled[id] ?? false, userOff.contains(id), now)
            }
            forget(id)
            lastDepartureAt = now
        }

        // Identity / capability refinements for pads that stay connected.
        for p in next where enabled[p.id] != nil {
            if keyOf[p.id] != p.stableKey {
                let old = keyOf[p.id]
                keyOf[p.id] = p.stableKey
                if old != nil && old == primaryKey {
                    primaryKey = p.stableKey
                } else if !userTouched.contains(p.id) {
                    if let d = dropped.removeValue(forKey: p.stableKey) {
                        enabled[p.id] = d.on
                        if d.userOff { userOff.insert(p.id) }
                    } else if p.stableKey == primaryKey {
                        enabled[p.id] = true
                    }
                    events.insert(p.id)
                }
            }
            if rankOf[p.id] != p.rank { rankOf[p.id] = p.rank; events.insert(p.id) }
            if usedOf[p.id] != p.used { usedOf[p.id] = p.used; events.insert(p.id) }
        }

        let primaryReturning = arrivals.contains { $0.stableKey == primaryKey }
        if wasEmpty && !arrivals.isEmpty && !primaryReturning && primaryKey != nil {
            // Everyone had left and the old primary is not among the newcomers: elect again,
            // but let the old primary take over if it shows up within the settle window.
            rememberedKey = primaryKey
            primaryKey = nil
        }

        for p in arrivals {
            keyOf[p.id] = p.stableKey
            rankOf[p.id] = p.rank
            usedOf[p.id] = p.used
            arrivedAt[p.id] = now
            if let d = dropped.removeValue(forKey: p.stableKey) {
                enabled[p.id] = d.on
                if d.userOff { userOff.insert(p.id) }
            } else {
                enabled[p.id] = p.stableKey == primaryKey
            }
            // Everyone had left (stream exit) and 1P is back: 1P always returns in mouse mode.
            if wasEmpty && p.stableKey == primaryKey {
                enabled[p.id] = true
                userOff.remove(p.id)
            }
            events.insert(p.id)
        }

        connected = next.map { $0.id }
        evaluate(now: now, events: events)
    }

    // MARK: - Private

    private func forget(_ id: String) {
        enabled.removeValue(forKey: id)
        keyOf.removeValue(forKey: id)
        rankOf.removeValue(forKey: id)
        usedOf.removeValue(forKey: id)
        arrivedAt.removeValue(forKey: id)
        userTouched.remove(id)
        userOff.remove(id)
    }

    /// A pad that has produced input always outranks one that has not (a stale / neutral-only
    /// virtual pad must never keep 1P from the live one), then remembered 1P, then Edge > DualSense.
    private func score(_ id: String) -> Int {
        let used = usedOf[id] == true ? 8 : 0
        let remembered = (rememberedKey != nil && keyOf[id] == rememberedKey) ? 4 : 0
        return used + remembered + (rankOf[id] ?? 0)
    }

    private func evaluate(now: Double, events: Set<String>) {
        if primaryKey == nil {
            var best: String? = nil
            for id in connected where usedOf[id] == true {
                if best == nil || score(id) > score(best!) { best = id }
            }
            if let best {
                primaryKey = keyOf[best]
                enabled[best] = true
                electedAt = now
            }
        } else if let pid = primaryID {
            var best: String? = nil
            for c in connected where c != pid && usedOf[c] == true && !userTouched.contains(c) && score(c) > score(pid) {
                if best == nil || score(c) > score(best!) { best = c }
            }
            if let c = best {
                var took = false
                if now - electedAt <= Self.settleWindow && !userTouched.contains(pid) {
                    // Arrived together: hand 1P over completely.
                    enabled[pid] = false
                    enabled[c] = true
                    took = true
                } else if events.contains(c) && !userOff.contains(c) {
                    // Arrived later: 1P moves over, the current pad keeps its setting (additive).
                    enabled[c] = true
                    took = true
                }
                if took {
                    primaryKey = keyOf[c]
                    if keyOf[c] == rememberedKey { rememberedKey = nil }
                }
            }
        }

        if connected.count == 1, let only = connected.first, enabled[only] != true,
           !userOff.contains(only),
           now - max(arrivedAt[only] ?? now, lastDepartureAt) >= Self.settleWindow {
            enabled[only] = true
        }
    }
}
