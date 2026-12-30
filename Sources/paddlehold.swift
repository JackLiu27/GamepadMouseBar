import Foundation

// MARK: - Hold-to-fire gesture (pure, Foundation only; unit tested by scripts/test-macos.sh)
//
// The DualSense Edge Right Back Paddle toggles Mouse / Gamepad Mode. It sits right under the
// fingers that grip the pad, so a plain press switched modes by accident. It now has to be held
// continuously for `PaddleHold.modeToggleSeconds` (0.5 s):
//   - fires ONCE, the moment the hold reaches 0.5 s, while the paddle is still down;
//   - staying down does not fire again; the paddle has to be released and held again;
//   - a release before 0.5 s does nothing at all (no toast, no chime, no haptic).
// The same gesture drives the local toggle and the Edge Relay `toggle_mode` packet (the PC runs a
// received toggle_mode immediately, so the delay is never applied twice). The Windows port has
// the same rules in windows/src/GamepadMouseBar.Core/HoldGesture.cs.

enum PaddleHold {
    /// Continuous hold that turns a Right Back Paddle press into a mode toggle.
    static let modeToggleSeconds: Double = 0.5
}

struct HoldGesture {
    let holdSeconds: Double
    private var downAt: [String: Double] = [:]
    private var spent: Set<String> = []

    init(holdSeconds: Double = PaddleHold.modeToggleSeconds) {
        self.holdSeconds = holdSeconds
    }

    /// Feed one sample for `id`. Returns true exactly once per press: on the first sample where the
    /// button has been down for at least `holdSeconds`.
    /// - Parameter blocked: another feature owns the button right now (console open, stream
    ///   passthrough, a press that was already down when tracking began). The whole press is spent.
    mutating func update(_ id: String, down: Bool, blocked: Bool = false, now: Double) -> Bool {
        guard down else {
            downAt[id] = nil
            spent.remove(id)
            return false
        }
        let start = downAt[id] ?? now
        downAt[id] = start
        if blocked { spent.insert(id) }
        if spent.contains(id) || now - start < holdSeconds { return false }
        spent.insert(id)
        return true
    }

    /// True while `id` is down and its press has not fired or been spent yet.
    func isPending(_ id: String) -> Bool { downAt[id] != nil && !spent.contains(id) }

    /// Forget pads that left.
    mutating func keepOnly(_ liveIDs: Set<String>) {
        downAt = downAt.filter { liveIDs.contains($0.key) }
        spent = spent.filter { liveIDs.contains($0) }
    }

    mutating func reset() {
        downAt.removeAll()
        spent.removeAll()
    }
}
