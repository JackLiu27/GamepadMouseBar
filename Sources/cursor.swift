import Foundation

// Instantaneous nonlinear stick response, matching the Windows port.
// No time-based charge-up: full tilt is immediately fast.

enum CursorFeel {
    static let deadzone = 0.09
    static let smoothTau = 0.007
    static let defaultCurve = "wide"
    static let curveKey = "responseCurve"
    static let curves = ["balanced", "wide", "extraWide", "linear"]
    /// Jack's confirmed macOS feel is the locked 1.0x baseline on both platforms (Wide curve,
    /// 0.09 dead zone, 7 ms smoothing, 1850 pt/s). 1.1x is an optional "slightly faster" step.
    /// Speed only scales the output; the curve math above never changes.
    static let defaultSpeed = 1.0
    static let speedKey = "cursorSpeedMultiplier"
    static let speeds: [Double] = [0.5, 0.75, 1.0, 1.1, 1.25, 1.5, 2.0]
    static let minSpeed = 0.5
    static let maxSpeed = 2.0

    static func loadCurve() -> String {
        normalizeCurve(UserDefaults.standard.string(forKey: curveKey))
    }

    static func saveCurve(_ value: String) {
        UserDefaults.standard.set(normalizeCurve(value), forKey: curveKey)
    }

    static func loadSpeed() -> Double {
        normalizeSpeed(UserDefaults.standard.object(forKey: speedKey) as? Double)
    }

    static func saveSpeed(_ value: Double) {
        UserDefaults.standard.set(normalizeSpeed(value), forKey: speedKey)
    }

    static func normalizeSpeed(_ value: Double?) -> Double {
        guard let value, value.isFinite, value > 0 else { return defaultSpeed }
        if let match = speeds.first(where: { abs($0 - value) < 0.001 }) {
            return match
        }
        return min(maxSpeed, max(minSpeed, value))
    }

    static func speedLabel(_ value: Double) -> String {
        let speed = normalizeSpeed(value)
        if abs(speed - 1.0) < 0.001 { return "1.0x (Default)" }
        if abs(speed - 0.5) < 0.001 { return "0.5x" }
        if abs(speed - 0.75) < 0.001 { return "0.75x" }
        if abs(speed - 1.1) < 0.001 { return "1.1x" }
        if abs(speed - 1.25) < 0.001 { return "1.25x" }
        if abs(speed - 1.5) < 0.001 { return "1.5x" }
        if abs(speed - 2.0) < 0.001 { return "2.0x" }
        return String(format: "%gx", speed)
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
