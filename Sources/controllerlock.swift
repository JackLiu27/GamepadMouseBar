import Foundation

/// Per-controller mouse-mode flags. The first sole controller starts enabled.
/// Later controllers join muted and never change anyone else's flag.
final class ControllerMouseModes {
    private(set) var connected: [String] = []
    private var enabled: [String: Bool] = [:]

    var anyEnabled: Bool { connected.contains { isEnabled($0) } }

    func sync(_ ids: [String]) {
        var next: [String] = []
        var seen = Set<String>()
        for id in ids where !id.isEmpty && seen.insert(id).inserted {
            next.append(id)
        }

        let hadControllers = !connected.isEmpty
        let keep = Set(next)
        for id in enabled.keys where !keep.contains(id) {
            enabled.removeValue(forKey: id)
        }
        for id in next where enabled[id] == nil {
            if !hadControllers && connected.isEmpty && id == next[0] {
                enabled[id] = true
            } else if !hadControllers && id == next[0] {
                enabled[id] = true
            } else {
                enabled[id] = false
            }
        }
        connected = next
    }

    func isEnabled(_ id: String?) -> Bool {
        guard let id else { return false }
        return enabled[id] == true
    }

    @discardableResult
    func toggle(_ id: String?) -> Bool {
        guard let id, enabled[id] != nil else { return false }
        enabled[id] = !(enabled[id] ?? false)
        return enabled[id] ?? false
    }
}
