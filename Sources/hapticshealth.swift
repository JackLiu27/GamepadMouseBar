import Foundation

// MARK: - HD haptics resilience policy (pure, unit-tested; mirrored in windows/.../HapticsHealth.cs)
//
// Audio haptics on the DualSense only play while the controller is in audio-haptics mode. Any
// host output report with valid_flag0 bit1 (UseRumbleNotHaptics) switches it to rumble
// emulation, and channels 3/4 are then silently ignored: the audio output keeps running and
// nothing errors. macOS itself (System Settings "Identify Controller", GameController / Dictation
// device handling), stream clients and other apps can send such reports at any time. So the
// enable report (DualSenseHapticsReport.enableAudioHapticsUSB) is re-asserted, not sent once:
// on state-change events right away, otherwise at most once per `refreshInterval` before a pulse.

/// Why the DualSense audio-haptics mode report is (re)sent.
enum HapticsAssertReason: String {
    case initial            // first pulse on this pad
    case outputReopened     // the audio output was (re)opened or restarted after idle
    case dictationStarted   // mic opened (firmware toggles the controller mic)
    case dictationEnded     // macOS may send its own reports around the end of Dictation
    case passthroughEnded   // a stream client (Nightjar etc.) owned the controller
    case recovery           // explicit recovery request / controller reconnect
    case idleGap            // first pulse after an idle gap
    case refresh            // periodic re-assert while pulses keep coming
    case notice             // unconfirmed hint (e.g. a spurious DictationIM exit notification)

    /// State-change events bypass the refresh throttle (only `eventFloor` applies).
    var isEvent: Bool {
        switch self {
        case .outputReopened, .dictationStarted, .dictationEnded, .passthroughEnded, .recovery: return true
        case .initial, .idleGap, .refresh, .notice: return false
        }
    }
}

/// Decides when to (re)send the audio-haptics enable report for one pad. Times in seconds.
struct HapticsModeKeeper {
    /// Non-event re-asserts at most once per second, so rapid clicks never spam HID reports.
    static let refreshInterval: Double = 1.0
    /// A pulse after this much silence counts as an idle gap.
    static let idleGap: Double = 3.0
    /// Never two reports within 100 ms, even for events.
    static let eventFloor: Double = 0.1

    private(set) var lastAssertAt: Double?
    private(set) var lastAttemptAt: Double?
    private(set) var lastPulseAt: Double?
    private(set) var pendingEvent: HapticsAssertReason?
    private(set) var pendingNotice = false

    var hasAsserted: Bool { lastAssertAt != nil }

    /// Marks that something happened which may have knocked the pad out of audio-haptics mode.
    mutating func note(_ reason: HapticsAssertReason) {
        if reason.isEvent { pendingEvent = reason } else if reason == .notice { pendingNotice = true }
    }

    /// Pure decision. `forPulse`: an HD pulse is about to play (else a standalone re-assert).
    func decide(now: Double, forPulse: Bool) -> HapticsAssertReason? {
        if let attempt = lastAttemptAt {
            let since = now - attempt
            if since < Self.eventFloor { return nil }
            // A failed write is retried at most once per refreshInterval.
            if lastAssertAt != attempt && since < Self.refreshInterval { return nil }
        }
        guard let asserted = lastAssertAt else { return forPulse ? .initial : nil }
        if let e = pendingEvent { return e }
        guard now - asserted >= Self.refreshInterval else { return nil }
        if forPulse {
            if let p = lastPulseAt, now - p < Self.idleGap { return .refresh }
            return .idleGap
        }
        return pendingNotice ? .notice : nil
    }

    /// Call right before an HD pulse; send the report when non-nil, then call `asserted`.
    mutating func beforePulse(now: Double) -> HapticsAssertReason? {
        let r = decide(now: now, forPulse: true)
        lastPulseAt = now
        return r
    }

    /// Standalone re-assert (delayed after Dictation / passthrough end). Never the first report.
    func standalone(now: Double) -> HapticsAssertReason? { decide(now: now, forPulse: false) }

    mutating func asserted(now: Double, ok: Bool) {
        lastAttemptAt = now
        guard ok else { return }
        lastAssertAt = now
        pendingEvent = nil
        pendingNotice = false
    }

    mutating func reset() { self = HapticsModeKeeper() }
}

/// Exponential retry backoff for an output that failed to open / recover. A failure never disables
/// HD haptics for good while the device is still present.
struct HapticsRetryBackoff {
    static let baseDelay: Double = 1.0
    static let maxDelay: Double = 30.0

    private(set) var failures = 0
    private(set) var retryAt: Double = 0

    func canAttempt(now: Double) -> Bool { failures == 0 || now >= retryAt }

    @discardableResult
    mutating func failed(now: Double) -> Double {
        failures += 1
        let delay = min(Self.maxDelay, Self.baseDelay * pow(2, Double(failures - 1)))
        retryAt = now + delay
        return delay
    }

    mutating func succeeded() {
        failures = 0
        retryAt = 0
    }
}

/// At most one event per `interval`; counts what it suppressed (for concise, rate-limited logs).
struct HapticsRateGate {
    let interval: Double
    private(set) var last: Double?
    private(set) var suppressed = 0

    init(interval: Double) { self.interval = interval }

    /// True when allowed. `suppressedSinceLast` reports how many were dropped before this one.
    mutating func allow(now: Double) -> (allowed: Bool, suppressedSinceLast: Int) {
        if let last, now - last < interval {
            suppressed += 1
            return (false, 0)
        }
        last = now
        let s = suppressed
        suppressed = 0
        return (true, s)
    }
}

enum HapticsOutputFault: String {
    case deviceGone       // device no longer alive / not present
    case formatChanged    // channel count no longer matches the open stream
    case startFailed      // AudioOutputUnitStart / IAudioClient::Start failed
    case notRunning       // we think it runs, the unit says it does not
    case stalled          // running, but the render callback / buffer has not progressed
    case invalidated      // AUDCLNT_E_DEVICE_INVALIDATED or another stream error
}

/// Snapshot of an audio output, taken when a pulse is queued or shortly after.
struct HapticsOutputProbe {
    var deviceAlive = true
    var channelsMatch = true
    var startOK = true
    var claimedRunning = true
    /// kAudioOutputUnitProperty_IsRunning (macOS); nil when unknown.
    var reportedRunning: Bool? = nil
    /// Render-callback count (macOS) or frames consumed from the buffer (Windows) at queue time.
    var progressAtQueue: UInt64 = 0
    var progressNow: UInt64 = 0
    /// Seconds since the pulse was queued.
    var elapsed: Double = 0
}

/// Output watchdog: what is wrong with an output (nil when healthy), and the level rule.
enum HapticsOutputHealth {
    /// A running output that has not rendered anything for this long after a pulse is stalled.
    /// Generous: a USB output can take tens of ms to start from idle.
    static let stallWindow: Double = 0.35
    /// Volume set when the controller's own output was found muted / at zero.
    static let restoreVolume: Double = 0.5
    /// Mute / volume are re-checked at most this often.
    static let levelCheckInterval: Double = 5.0
    /// Auto-recoveries (reopen) per device at most this often; logs share the gate.
    static let recoveryInterval: Double = 2.0

    static func fault(_ p: HapticsOutputProbe) -> HapticsOutputFault? {
        if !p.deviceAlive { return .deviceGone }
        if !p.channelsMatch { return .formatChanged }
        if !p.startOK { return .startFailed }
        guard p.claimedRunning else { return nil }
        if p.reportedRunning == false { return .notRunning }
        if p.elapsed >= stallWindow && p.progressNow == p.progressAtQueue { return .stalled }
        return nil
    }

    /// Muted, or volume (0...1 scalar) effectively zero. nil values mean "no such control".
    static func levelNeedsRestore(muted: Bool?, volume: Double?) -> Bool {
        if muted == true { return true }
        if let v = volume, v <= 0.001 { return true }
        return false
    }
}

/// Stream passthrough suspension of everything that touches the controller's own outputs (the HD
/// haptics AUHAL on its USB audio device, the audio-haptics mode HID report). While a stream client
/// (Nightjar etc.) is frontmost it needs exclusive use of that USB audio device for controller audio
/// / HD haptics: opening it ourselves makes the client's AudioQueueStart fail (-66681).
///
/// Every transition bumps `generation`; delayed work (re-asserts, liveness checks) captures a token
/// and is dropped when the token is no longer current, so nothing scheduled before passthrough
/// fires during it, or after it (a fresh `.passthroughEnded` re-assert is scheduled instead).
struct HapticsPassthroughGate {
    enum Transition: Equatable { case entered, left }

    /// Re-assert delays (s) after leaving passthrough, on top of the immediate one.
    static let endedReassertDelays: [Double] = [0.4]

    private(set) var suspended = false
    private(set) var generation: UInt64 = 0

    /// Opening / starting the output, writing levels or HID mode reports is allowed.
    var allowsDeviceIO: Bool { !suspended }

    /// Idempotent: nil when `active` is already the current state (updatePause runs often).
    @discardableResult
    mutating func set(_ active: Bool) -> Transition? {
        guard active != suspended else { return nil }
        suspended = active
        generation &+= 1
        return active ? .entered : .left
    }

    /// Token for delayed work; nil while suspended (schedule nothing).
    func token() -> UInt64? { suspended ? nil : generation }

    /// Delayed work may run: not suspended and no transition since the token was taken.
    func isCurrent(_ token: UInt64) -> Bool { !suspended && token == generation }
}
