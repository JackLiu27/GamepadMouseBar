import Foundation

// Dual-zone cursor feel shared with the Windows port:
// precision mag^2.1, then an outer-rim cruise boost for crossing a 4K TV.

enum CursorFeel {
    static let deadzone = 0.09
    static let smoothTau = 0.012
    static let precisionExponent = 2.1
    static let cruiseEngage = 0.85
    static let cruiseRelease = 0.78
    static let cruiseHold = 0.120
    static let cruiseRamp = 0.350
    static let cruiseMaxBoost = 1.6
    static let edgeBoostChoices: [Double] = [1.0, 1.3, 1.6, 2.0, 2.4]
    static let edgeBoostKey = "cursorEdgeBoost"

    static func loadEdgeBoost() -> Double {
        let stored = UserDefaults.standard.object(forKey: edgeBoostKey) as? Double ?? cruiseMaxBoost
        return normalizeEdgeBoost(stored)
    }

    static func saveEdgeBoost(_ value: Double) {
        UserDefaults.standard.set(normalizeEdgeBoost(value), forKey: edgeBoostKey)
    }

    static func normalizeEdgeBoost(_ value: Double) -> Double {
        guard value.isFinite else { return cruiseMaxBoost }
        return edgeBoostChoices.min(by: { abs($0 - value) < abs($1 - value) }) ?? cruiseMaxBoost
    }

    static func edgeBoostLabel(_ value: Double) -> String {
        let v = normalizeEdgeBoost(value)
        if abs(v - 1.0) < 0.001 { return "Off (1.0×)" }
        if abs(v - 1.6) < 0.001 { return "1.6× (Default)" }
        return String(format: "%.1f×", v)
    }
    static let cruiseDecay = 0.080
    static let reverseDot = 0.5

    static func precisionCurve(_ t: Double) -> Double {
        pow(min(1, max(0, t)), precisionExponent)
    }

    static func smooth(_ previous: Double, _ raw: Double, dt: Double) -> Double {
        let alpha = 1 - exp(-dt / smoothTau)
        return previous + (raw - previous) * alpha
    }

    static func easeInOut(_ t: Double) -> Double {
        let x = min(1, max(0, t))
        return x * x * (3 - 2 * x)
    }
}

final class CruiseBoost {
    private(set) var multiplier = 1.0
    private var rimSince: CFTimeInterval?
    private var lastUx = 0.0
    private var lastUy = 0.0
    private var hasDir = false

    func reset() {
        multiplier = 1.0
        rimSince = nil
        hasDir = false
    }

    func update(magnitude: Double, ux: Double, uy: Double, dt: Double, now: CFTimeInterval, maxBoost: Double = CursorFeel.cruiseMaxBoost) -> Double {
        let cap = CursorFeel.normalizeEdgeBoost(maxBoost)
        if cap <= 1.0 || !magnitude.isFinite || !ux.isFinite || !uy.isFinite || !dt.isFinite {
            reset()
            return 1.0
        }
        if hasDir && magnitude > CursorFeel.deadzone {
            let dot = ux * lastUx + uy * lastUy
            if dot < CursorFeel.reverseDot { reset() }
        }

        if magnitude >= CursorFeel.cruiseEngage {
            if rimSince == nil { rimSince = now }
            let held = now - (rimSince ?? now)
            if held >= CursorFeel.cruiseHold {
                let t = min(1, (held - CursorFeel.cruiseHold) / CursorFeel.cruiseRamp)
                multiplier = 1 + (cap - 1) * CursorFeel.easeInOut(t)
            }
        } else {
            rimSince = nil
            if magnitude < CursorFeel.cruiseRelease && multiplier > 1 {
                let drop = (multiplier - 1) * min(1, dt / CursorFeel.cruiseDecay)
                multiplier = max(1, multiplier - drop)
            }
        }

        if magnitude > CursorFeel.deadzone {
            lastUx = ux
            lastUy = uy
            hasDir = true
        } else {
            hasDir = false
        }
        return multiplier
    }
}
