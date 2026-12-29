import Foundation

// Instantaneous nonlinear stick response, matching the Windows port.
// No time-based charge-up: full tilt is immediately fast.

enum CursorFeel {
    static let deadzone = 0.09
    static let smoothTau = 0.007
    static let defaultCurve = "wide"
    static let curveKey = "responseCurve"
    static let curves = ["balanced", "wide", "extraWide", "linear"]

    static func loadCurve() -> String {
        normalizeCurve(UserDefaults.standard.string(forKey: curveKey))
    }

    static func saveCurve(_ value: String) {
        UserDefaults.standard.set(normalizeCurve(value), forKey: curveKey)
    }

    static func normalizeCurve(_ value: String?) -> String {
        switch value?.lowercased() {
        case "balanced": return "balanced"
        case "extrawide", "extra-wide", "extraWide": return "extraWide"
        case "linear": return "linear"
        default: return defaultCurve
        }
    }

    static func exponent(_ curve: String) -> Double {
        switch normalizeCurve(curve) {
        case "balanced": return 2.0
        case "extraWide": return 3.4
        case "linear": return 1.0
        default: return 2.8
        }
    }

    static func label(_ curve: String) -> String {
        switch normalizeCurve(curve) {
        case "balanced": return "Balanced"
        case "extraWide": return "Extra Wide"
        case "linear": return "Linear"
        default: return "Wide (Default)"
        }
    }

    static func response(_ t: Double, curve: String) -> Double {
        pow(min(1, max(0, t)), exponent(curve))
    }

    static func smooth(_ previous: Double, _ raw: Double, dt: Double) -> Double {
        let p = previous.isFinite ? previous : 0
        let r = raw.isFinite ? raw : 0
        guard dt.isFinite, dt > 0 else { return r }
        let alpha = 1 - exp(-dt / smoothTau)
        let next = p + (r - p) * alpha
        return next.isFinite ? next : r
    }
}
