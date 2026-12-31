import Foundation

// Pure (Foundation-only) hardening logic, unit-tested by Tests/macos/main.swift (P0-6, P0-9,
// P0-10, P0-12 of the audit):
//  - DisplayClamp: cursor clamping that never indexes an empty display list (TV off / HDMI hotplug).
//  - AXTrustCache: AXIsProcessTrusted() at most every 0.5 s, invalidated on activation / wake.
//  - WakeRecovery: what to reset on sleep / wake / screen wake / display changes, coalesced.
//  - EdgeRelayLink: the Edge Relay UDP connection lifecycle (ready / waiting / failed / path
//    change / wake), stale callbacks of an older connection ignored.
//  - MouseModeToggle: one long press always does what the user expects (P0-12 double-press quirk).
//  - LogRotationPolicy: 5 MB cap, one backup GamepadMouseBar.log.1 (same as Windows).
//  - VoicePermissionPolicy: Microphone / Speech Recognition while streaming (never hang waiting
//    for a prompt nobody on the couch can answer).
//  - StallWatchdog: rate-limited "main loop stalled" log lines.
// The AppKit / AX / Network / AVFAudio glue lives in main.swift, wakerecovery.swift,
// edgerelaynet.swift, logwriter.swift and voicerelay.swift.

// MARK: - Display clamping (P0-6 e)

/// One display in global (CGDisplayBounds) coordinates. Plain Doubles: no CoreGraphics here.
struct DisplayRect: Equatable {
    var x: Double
    var y: Double
    var width: Double
    var height: Double

    var minX: Double { x }
    var minY: Double { y }
    var maxX: Double { x + width }
    var maxY: Double { y + height }

    /// A display the cursor can live on (a display that is mid-reconfiguration can report 0 x 0).
    var isUsable: Bool {
        x.isFinite && y.isFinite && width.isFinite && height.isFinite && width >= 1 && height >= 1
    }
}

enum DisplayClamp {
    /// Clamps (x, y) into the display that contains it, else into the nearest display. With no
    /// usable display at all the point is returned unchanged (never an out-of-bounds index).
    static func clamp(x: Double, y: Double, displays: [DisplayRect]) -> (x: Double, y: Double) {
        guard x.isFinite, y.isFinite else { return (x, y) }
        var best: DisplayRect? = nil
        var bestDistance = Double.infinity
        for d in displays where d.isUsable {
            let cx = min(max(x, d.minX), d.maxX - 1)
            let cy = min(max(y, d.minY), d.maxY - 1)
            let distance = hypot(x - cx, y - cy)
            if distance < bestDistance { bestDistance = distance; best = d }
            if distance == 0 { break }
        }
        guard let b = best else { return (x, y) }
        return (min(max(x, b.minX), b.maxX - 1), min(max(y, b.minY), b.maxY - 1))
    }

    /// The display list to clamp against: the current one if it has a usable display, else the
    /// last known good one (the TV powering off between the two CGGetActiveDisplayList queries,
    /// or a headless moment during an HDMI hotplug), else nothing (point unchanged).
    static func effective(current: [DisplayRect], lastGood: [DisplayRect]) -> [DisplayRect] {
        if current.contains(where: { $0.isUsable }) { return current }
        return lastGood.filter { $0.isUsable }
    }
}

// MARK: - Accessibility trust cache (P0-9)

/// AXIsProcessTrusted() is an IPC-backed check; the 144 Hz loop used to call it up to twice per
/// tick (~288 calls/s). The cache answers from the last probe for `interval` seconds and is
/// invalidated on app activation, wake and permission-recovery events so a change is still seen
/// promptly. A clock that runs backwards also forces a probe.
struct AXTrustCache {
    static let defaultInterval: Double = 0.5

    let interval: Double
    private(set) var value: Bool? = nil
    private(set) var probedAt: Double = 0
    private(set) var probes = 0
    private var invalidated = true

    init(interval: Double = AXTrustCache.defaultInterval) {
        self.interval = interval
    }

    func needsProbe(now: Double) -> Bool {
        guard value != nil, !invalidated else { return true }
        return now < probedAt || now - probedAt >= interval
    }

    /// Records a probe result. Returns true when the value changed (or is the first one).
    @discardableResult
    mutating func record(_ trusted: Bool, now: Double) -> Bool {
        let changed = value != trusted
        value = trusted
        probedAt = now
        probes += 1
        invalidated = false
        return changed
    }

    /// The next `current` call probes again, whatever the age of the cached value.
    mutating func invalidate() {
        invalidated = true
    }

    /// The cached value, probing through `probe` when it is stale / invalidated.
    mutating func current(now: Double, probe: () -> Bool) -> (trusted: Bool, probed: Bool, changed: Bool) {
        if needsProbe(now: now) {
            let t = probe()
            let changed = record(t, now: now)
            return (t, true, changed)
        }
        return (value ?? false, false, false)
    }
}

// MARK: - Sleep / wake / display recovery (P0-10)

enum WakeEvent: String, Equatable {
    case willSleep = "system will sleep"
    case didWake = "system did wake"
    case screensDidWake = "screens did wake"
    case screenParametersChanged = "screen parameters changed"
}

/// What the app does for one wake-type event (wakerecovery.swift acts on it).
struct WakeRecoveryPlan: Equatable {
    /// Release held virtual mouse buttons, spend held gestures (a paddle / Options held across the
    /// sleep must not fire a mode toggle on wake), reset repeat gates.
    var releaseInput = false
    /// Drop the virtual cursor / sub-pixel state and refresh the cached display list.
    var resetCursor = false
    /// Cancel a running voice relay session (the mic / recognizer do not survive sleep).
    var cancelVoice = false
    /// Re-probe Accessibility trust right away.
    var invalidateTrust = false
    /// Re-read GameController pads, re-pair HID, request HD haptics recovery.
    var recheckControllers = false
    /// Rebuild the Edge Relay UDP connection on the next packet.
    var refreshRelay = false
    /// Re-check the frontmost app (stream passthrough state).
    var recheckFrontApp = false
    /// Run `WakeRecovery.followUp()` after this many seconds (devices re-enumerate late).
    var followUpAfter: Double? = nil
    var logLine: String? = nil
}

/// Coalesces the burst of notifications a wake produces (didWake, screensDidWake and several
/// screen-parameter changes arrive within a few seconds) into one full recovery plus one follow-up.
struct WakeRecovery {
    /// A second didWake / a screensDidWake within this window of a full recovery adds nothing.
    static let coalesceWindow: Double = 5.0
    /// Controllers / HID / CoreAudio devices often come back a few seconds after the wake.
    static let followUpDelay: Double = 3.0
    /// Screen-parameter changes are cheap to handle but noisy: log at most once per this window.
    static let parametersLogWindow: Double = 2.0

    private(set) var asleep = false
    private(set) var lastFullAt: Double? = nil
    private(set) var lastScreensAt: Double? = nil
    private(set) var lastParametersLogAt: Double? = nil
    private(set) var fullRecoveries = 0

    private func within(_ t: Double?, _ window: Double, _ now: Double) -> Bool {
        guard let t else { return false }
        return now >= t && now - t < window
    }

    /// nil = nothing to do (coalesced duplicate).
    mutating func handle(_ event: WakeEvent, now: Double) -> WakeRecoveryPlan? {
        var p = WakeRecoveryPlan()
        switch event {
        case .willSleep:
            asleep = true
            p.releaseInput = true
            p.resetCursor = true
            p.cancelVoice = true
            p.logLine = "power: system will sleep; released buttons, voice relay cancelled"
            return p
        case .didWake:
            // A duplicate didWake without a sleep in between adds nothing.
            if !asleep && within(lastFullAt, Self.coalesceWindow, now) { return nil }
            asleep = false
            lastFullAt = now
            fullRecoveries += 1
            p.releaseInput = true
            p.resetCursor = true
            p.cancelVoice = true
            p.invalidateTrust = true
            p.recheckControllers = true
            p.refreshRelay = true
            p.recheckFrontApp = true
            p.followUpAfter = Self.followUpDelay
            p.logLine = "power: system did wake; recovering input, controllers, HD haptics, Accessibility check, Edge Relay"
            return p
        case .screensDidWake:
            if within(lastFullAt, Self.coalesceWindow, now) || within(lastScreensAt, Self.coalesceWindow, now) { return nil }
            lastScreensAt = now
            // Display sleep only (the Mac stayed awake): the TV / HDMI audio route may have
            // changed, Accessibility may have been toggled meanwhile; the network did not move.
            p.releaseInput = true
            p.resetCursor = true
            p.invalidateTrust = true
            p.recheckControllers = true
            p.recheckFrontApp = true
            p.logLine = "power: screens did wake; recovering input, controllers, HD haptics, Accessibility check"
            return p
        case .screenParametersChanged:
            p.resetCursor = true
            if !within(lastParametersLogAt, Self.parametersLogWindow, now) {
                lastParametersLogAt = now
                p.logLine = "display: screen parameters changed; display list refreshed"
            }
            return p
        }
    }

    /// The second pass `followUpAfter` seconds after a wake.
    func followUp() -> WakeRecoveryPlan {
        var p = WakeRecoveryPlan()
        p.invalidateTrust = true
        p.recheckControllers = true
        p.recheckFrontApp = true
        p.logLine = "power: wake follow-up; controllers / HD haptics / Accessibility re-checked"
        return p
    }
}

// MARK: - Edge Relay connection lifecycle (P0-10)

enum EdgeRelayLinkPhase: Equatable {
    /// No connection; the next packet creates one.
    case idle
    /// Created, not ready yet (setup / preparing).
    case connecting
    case ready
    /// NWConnection .waiting: no usable path right now (Wi-Fi switch, cable out, wake).
    case waiting
}

enum EdgeRelayLinkEvent: Equatable {
    /// A packet is about to be sent.
    case send
    case ready(generation: Int)
    case waiting(generation: Int)
    case failed(generation: Int)
    case cancelled(generation: Int)
    /// NWPathMonitor update; `signature` = status + interfaces (equal signatures = no change).
    case pathChanged(signature: String)
    case wake
    case configChanged
}

enum EdgeRelayLinkAction: Equatable {
    case none
    /// Start a new connection tagged `generation` (no connection exists).
    case create(generation: Int)
    /// Cancel the current connection and start a new one tagged `generation`.
    case recreate(generation: Int)
    /// Cancel the current connection; the next packet creates a new one.
    case tearDown
}

/// Every NWConnection gets a generation; state callbacks carry it, so a late callback of an old
/// (cancelled / replaced) connection can never tear down the current one. A connection stuck in
/// .waiting is rebuilt on the next packet (at most every `waitingRecreateInterval`, so the 3 x
/// 40 ms type_text copies do not churn sockets). Path changes, wake and config changes tear the
/// connection down: UDP "connections" stay bound to the old interface / source address otherwise.
struct EdgeRelayLink {
    static let waitingRecreateInterval: Double = 2.0

    private(set) var phase: EdgeRelayLinkPhase = .idle
    private(set) var generation = 0
    private(set) var createdAt: Double = 0
    private(set) var pathSignature: String? = nil

    mutating func handle(_ event: EdgeRelayLinkEvent, now: Double) -> EdgeRelayLinkAction {
        switch event {
        case .send:
            switch phase {
            case .idle:
                return start(now: now, replacing: false)
            case .waiting:
                if now < createdAt || now - createdAt >= Self.waitingRecreateInterval {
                    return start(now: now, replacing: true)
                }
                return .none
            case .connecting, .ready:
                return .none
            }
        case .ready(let g):
            guard isCurrent(g) else { return .none }
            phase = .ready
            return .none
        case .waiting(let g):
            guard isCurrent(g) else { return .none }
            phase = .waiting
            return .none
        case .failed(let g):
            guard isCurrent(g) else { return .none }
            phase = .idle
            return .tearDown
        case .cancelled(let g):
            guard isCurrent(g) else { return .none }
            phase = .idle
            return .none
        case .pathChanged(let signature):
            let previous = pathSignature
            pathSignature = signature
            // The first update (monitor start) and repeats of the same path are not changes.
            guard let previous, previous != signature else { return .none }
            return dropConnection()
        case .wake, .configChanged:
            return dropConnection()
        }
    }

    private func isCurrent(_ g: Int) -> Bool { g == generation && phase != .idle }

    private mutating func start(now: Double, replacing: Bool) -> EdgeRelayLinkAction {
        generation += 1
        phase = .connecting
        createdAt = now
        return replacing ? .recreate(generation: generation) : .create(generation: generation)
    }

    private mutating func dropConnection() -> EdgeRelayLinkAction {
        guard phase != .idle else { return .none }
        phase = .idle
        return .tearDown
    }
}

// MARK: - Per-controller mouse mode toggle (P0-12)

enum MouseModeToggleDecision: Equatable {
    /// A stream client owns the controller: no local mode changes.
    case ignoreStreaming
    /// Mouse mode is effectively off for this pad: global enabled = true AND this pad's flag on.
    case turnOn
    /// Mouse mode is effectively on for this pad: this pad's flag off (others keep theirs).
    case turnOff
}

/// Right Back Paddle hold / Options long press. "Effectively active" = the global switch is on
/// AND this pad's seat flag is on. The old code flipped only the pad flag, so with the global
/// switch off (menu Pause) and the flag already on the first press turned the pad OFF (toast
/// "Gamepad Mode") and only the second press turned mouse mode on.
enum MouseModeToggle {
    static func decide(streamPassthrough: Bool, globalEnabled: Bool, padEnabled: Bool) -> MouseModeToggleDecision {
        if streamPassthrough { return .ignoreStreaming }
        return globalEnabled && padEnabled ? .turnOff : .turnOn
    }
}

// MARK: - Log rotation (P0-9; same policy as windows/src/GamepadMouseBar.Core/RotatingLogFile.cs)

enum LogRotationPolicy {
    /// GamepadMouseBar.log -> GamepadMouseBar.log.1 (one backup) once it would exceed 5 MB.
    static let appMaxBytes: Int64 = 5 * 1024 * 1024
    /// After a failed rotation, append this much more before trying again.
    static let retryAfterBytes: Int64 = 64 * 1024

    static func shouldRotate(currentBytes: Int64, appendBytes: Int64, maxBytes: Int64) -> Bool {
        maxBytes > 0 && currentBytes > 0 && currentBytes + appendBytes > maxBytes
    }

    /// "…/GamepadMouseBar.log" -> "…/GamepadMouseBar.log.1".
    static func backupPath(_ logPath: String) -> String { logPath + ".1" }
}

// MARK: - Voice relay permissions (P0-12)

enum VoicePermissionStatus: Equatable {
    case notDetermined
    case authorized
    case denied
    case restricted

    var isDecidedNo: Bool { self == .denied || self == .restricted }
}

/// What a voice relay session start does about Microphone / Speech Recognition permission.
struct VoicePermissionPlan: Equatable {
    /// Ask for these now (the system prompt appears on the Mac desktop).
    var requestSpeech = false
    var requestMic = false
    /// Wait for the answers (bounded by VoicePermissionPolicy.requestTimeout), then decide again.
    var wait = false
    /// End the session right away with this voice_status error reason (shown on the PC HUD).
    var failHint: String? = nil

    var proceed: Bool { !requestSpeech && !requestMic && !wait && failHint == nil }
}

enum VoicePermissionPolicy {
    /// A session that does wait for a prompt gives up after this long (never hangs forever).
    static let requestTimeout: Double = 20
    /// Pre-request at launch / after a stream at most this often (KeepAlive restarts).
    static let prerequestCooldown: Double = 3600
    static let prerequestDefaultsKey = "voiceRelay.lastPermissionPrerequestAt"

    /// - streamPassthrough: a stream client is fullscreen; the cursor is paused, so nobody on the
    ///   couch can click a system prompt now. The prompt is still requested (it waits on the Mac
    ///   desktop), but the session ends at once with a clear HUD hint instead of hanging.
    static func decide(speech: VoicePermissionStatus, mic: VoicePermissionStatus,
                       streamPassthrough: Bool) -> VoicePermissionPlan {
        var plan = VoicePermissionPlan()
        if speech == .authorized && mic == .authorized { return plan }
        plan.requestSpeech = speech == .notDetermined
        plan.requestMic = mic == .notDetermined
        if speech.isDecidedNo || mic.isDecidedNo {
            // Only System Settings can fix this; still ask for the undetermined one meanwhile.
            plan.failHint = deniedHint(speechOK: speech == .authorized, micOK: mic == .authorized)
            return plan
        }
        if streamPassthrough {
            plan.failHint = firstUseHint(speech: plan.requestSpeech, mic: plan.requestMic)
        } else {
            plan.wait = true
        }
        return plan
    }

    /// Same wording as before for permissions that were refused.
    static func deniedHint(speechOK: Bool, micOK: Bool) -> String {
        if !speechOK && !micOK { return VoiceRelayHint.permissions }
        return micOK ? VoiceRelayHint.speech : VoiceRelayHint.microphone
    }

    static func firstUseHint(speech: Bool, mic: Bool) -> String {
        switch (speech, mic) {
        case (true, false): return VoiceRelayHint.firstUseSpeech
        case (false, true): return VoiceRelayHint.firstUseMicrophone
        default: return VoiceRelayHint.firstUsePermissions
        }
    }

    /// Ask for the permissions ahead of time, on the desktop (where the controller drives the
    /// cursor and can click the prompt), only for users of the remote dictation relay.
    static func shouldPrerequest(speech: VoicePermissionStatus, mic: VoicePermissionStatus,
                                 relayConfigured: Bool, remoteDictation: Bool, streamPassthrough: Bool,
                                 requestInFlight: Bool, lastAttemptAt: Date?, now: Date) -> Bool {
        guard relayConfigured, remoteDictation, !streamPassthrough, !requestInFlight else { return false }
        guard speech == .notDetermined || mic == .notDetermined else { return false }
        guard let last = lastAttemptAt else { return true }
        let age = now.timeIntervalSince(last)
        return age < 0 || age >= prerequestCooldown
    }
}

// MARK: - Main loop stall watchdog (P0-9)

/// The tick clamps dt to 0.05 s, which hides stalls. Every tick reports its raw interval; stalls
/// over `threshold` are counted and logged at most once per `logInterval` (worst + count).
/// Gaps above `ignoreAbove` are sleep / suspension, not stalls.
struct StallWatchdog {
    static let threshold: Double = 0.1
    static let ignoreAbove: Double = 30
    static let logInterval: Double = 10

    private(set) var pending = 0
    private(set) var worst: Double = 0
    private(set) var total = 0
    private var lastLogAt: Double? = nil

    /// Returns a log line when one is due.
    mutating func note(gap: Double, now: Double) -> String? {
        guard gap.isFinite, gap > Self.threshold, gap < Self.ignoreAbove else { return nil }
        pending += 1
        total += 1
        worst = max(worst, gap)
        return flush(now: now)
    }

    /// Housekeeping: report stalls still pending once the interval has passed.
    mutating func flush(now: Double) -> String? {
        guard pending > 0 else { return nil }
        if let last = lastLogAt, now >= last, now - last < Self.logInterval { return nil }
        let line = "main loop stall: worst \(Int((worst * 1000).rounded())) ms, \(pending) stall(s) > \(Int(Self.threshold * 1000)) ms" +
            (lastLogAt == nil ? "" : " since the last report") + " (total \(total))"
        lastLogAt = now
        pending = 0
        worst = 0
        return line
    }
}

// MARK: - Local Dictation start verification (audit P1-2: "dictationActive stays true")
//
// startMacDictation sets dictationActive optimistically (so a quick second press stops instead of
// starting twice). If macOS Dictation never actually started (hotkey disabled, AX menu missing),
// nothing ever cleared the flag: the next press then ran the STOP chain, which posts Return into
// the front app. After `verifyAfter` the start is checked; with no DictationIM "started listening"
// for this attempt and no Dictation window, the flag is cleared and the user is told.

enum DictationStartCheck {
    static let verifyAfter: Double = 2.5

    /// - Parameters:
    ///   - attempt / currentAttempt: the start being verified vs. the latest start (a newer start
    ///     or a stop in between makes this check moot).
    ///   - confirmedAttempt: the latest attempt a DictationIM listening notification confirmed.
    static func shouldReset(attempt: Int, currentAttempt: Int, confirmedAttempt: Int,
                            stillMarkedActive: Bool, windowVisible: Bool, flowsInFlight: Int) -> Bool {
        attempt == currentAttempt && confirmedAttempt < attempt && stillMarkedActive && !windowVisible && flowsInFlight == 0
    }
}
