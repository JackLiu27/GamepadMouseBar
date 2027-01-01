import Cocoa
import ApplicationServices
import GameController
import QuartzCore

// MARK: - Hang / sleep-wake hardening: AppDelegate glue (P0-9, P0-10, P0-12)
//
// The decisions are pure and unit tested (hardeninglogic.swift): AXTrustCache, WakeRecovery,
// StallWatchdog, VoicePermissionPolicy. This file only wires them to AppKit / AX notifications.
// Nothing here opens a window, activates the app or touches the controller's audio output: HD
// haptics recovery goes through ControllerAudioManager.requestHapticsRecovery, which does no
// device I/O while a stream client is frontmost (stream passthrough stays untouched).

extension AppDelegate {
    // MARK: Launch

    /// applicationDidFinishLaunching, before the loop starts.
    func setUpHardening() {
        // Bounded AX messages process-wide: an unresponsive front app can no longer hold the
        // main thread for the ~6 s system default.
        AXTimeouts.installProcessDefault()

        // App Nap / timer coalescing would throttle the 144 Hz loop while the app is in the
        // background (it always is: LSUIElement agent). AllowingIdleSystemSleep: the Mac mini may
        // still idle-sleep as before (.userInitiated alone would disable idle sleep).
        latencyActivity = ProcessInfo.processInfo.beginActivity(
            options: [.userInitiatedAllowingIdleSystemSleep, .latencyCritical],
            reason: "GamepadMouseBar 144 Hz controller cursor loop")

        let wc = NSWorkspace.shared.notificationCenter
        wc.addObserver(self, selector: #selector(systemWillSleep(_:)), name: NSWorkspace.willSleepNotification, object: nil)
        wc.addObserver(self, selector: #selector(systemDidWake(_:)), name: NSWorkspace.didWakeNotification, object: nil)
        wc.addObserver(self, selector: #selector(screensDidWake(_:)), name: NSWorkspace.screensDidWakeNotification, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(screenParametersChanged(_:)),
                                               name: NSApplication.didChangeScreenParametersNotification, object: nil)
        let initial = activeDisplayRects()
        if initial.contains(where: { $0.isUsable }) { lastGoodDisplays = initial }
    }

    // MARK: Accessibility trust (cached)

    /// AXIsProcessTrusted() through AXTrustCache: at most one real check per 0.5 s, immediately
    /// after an invalidation (app activation, wake). A change seen here runs the PR #18 health
    /// state machine right away (lost -> release buttons + HUD; regained -> clear).
    @discardableResult
    func accessibilityTrusted(now: CFTimeInterval = CACurrentMediaTime()) -> Bool {
        let r = axTrustCache.current(now: now) { AXIsProcessTrusted() }
        guard r.probed else { return r.trusted }
        trusted = r.trusted
        if r.trusted != lastTrusted {
            log("accessibility trusted=\(r.trusted)")
            lastTrusted = r.trusted
            if axHealth.state != .unknown { applyAccessibilityHealth() }
        }
        return r.trusted
    }

    /// Re-check on the next accessibilityTrusted() call (front app changed, wake, Settings closed).
    func invalidateAccessibilityTrust() {
        axTrustCache.invalidate()
    }

    // MARK: Stall watchdog

    /// Every tick, with the raw (unclamped) interval since the previous tick.
    func noteTickInterval(_ gap: CFTimeInterval, now: CFTimeInterval) {
        if let line = stallWatchdog.note(gap: gap, now: now) { log(line) }
    }

    /// Housekeeping (0.25 s): stalls still pending get their line once the interval passed.
    func flushStallWatchdog(now: CFTimeInterval) {
        if let line = stallWatchdog.flush(now: now) { log(line) }
    }

    // MARK: Sleep / wake / displays

    @objc func systemWillSleep(_ n: Notification) { handleWakeEvent(.willSleep) }
    @objc func systemDidWake(_ n: Notification) { handleWakeEvent(.didWake) }
    @objc func screensDidWake(_ n: Notification) { handleWakeEvent(.screensDidWake) }
    @objc func screenParametersChanged(_ n: Notification) { handleWakeEvent(.screenParametersChanged) }

    func handleWakeEvent(_ event: WakeEvent) {
        guard let plan = wakeRecovery.handle(event, now: CACurrentMediaTime()) else { return }
        runWakePlan(plan, source: event.rawValue)
    }

    func runWakePlan(_ plan: WakeRecoveryPlan, source: String) {
        if let line = plan.logLine { log(line) }
        if plan.cancelVoice {
            updateVoiceRelay(active: false)
            updateLocalVoice(available: false, leftPaddle: false, mic: false)
        }
        if plan.releaseInput {
            releaseButtons()
            spendHeldInput()
            resetCursorDpadGates()
            cursorDpadNeedsRepress = true
            resetCursorShoulders()
        }
        if plan.resetCursor {
            virtualCursor = nil
            fx = 0; fy = 0
            deltaAccX = 0; deltaAccY = 0
            smoothLX = 0; smoothLY = 0
            let displays = activeDisplayRects()
            if displays.contains(where: { $0.isUsable }) { lastGoodDisplays = displays }
            refreshProbeEnvironment()
            // The keyboard panel's screen is gone (TV off): hide it rather than leave it nowhere.
            if NSScreen.screens.isEmpty && builtinKeyboardVisible { hideBuiltinKeyboard(reason: "no display") }
        }
        if plan.recheckFrontApp {
            let front = NSWorkspace.shared.frontmostApplication
            frontID = front?.bundleIdentifier
            frontName = front?.localizedName
            updatePause()
        }
        if plan.invalidateTrust {
            invalidateAccessibilityTrust()
            accessibilityTrusted()
            applyAccessibilityHealth()
        }
        if plan.recheckControllers {
            // GC list, HID pairing, seats, and an HD haptics recovery (no device I/O while a
            // stream is frontmost: ControllerAudioManager's passthrough gate decides).
            controllersChanged()
            let hid = DualSenseHIDTouchReader.shared
            log("\(source): hid devices=\(hid.deviceCount) live=\(hid.isLive); controllers=\(controllers.count)")
        }
        if plan.refreshRelay { edgeRelay.refresh(reason: source) }
        if let delay = plan.followUpAfter {
            DispatchQueue.main.asyncAfter(deadline: .now() + delay) { [weak self] in
                guard let self else { return }
                self.runWakePlan(self.wakeRecovery.followUp(), source: "wake follow-up")
            }
        }
    }

    /// Whatever is held right now is spent: a paddle / Options / Create held across the sleep (or
    /// read stale on wake) must not fire a mode toggle, fullscreen or ⌘W when the pad reports again.
    func spendHeldInput() {
        let hid = DualSenseHIDTouchReader.shared
        let now = Date().timeIntervalSinceReferenceDate
        var relayRight = false
        for c in controllers {
            let right = hid.extras(for: c).rightPaddle
            _ = rightPaddleHold.update(controllerID(c), down: right, blocked: true, now: now)
            if !padRegistry.shadows.contains(controllerID(c)) { relayRight = relayRight || right }
        }
        _ = relayRightHold.update("relay", down: relayRight, blocked: true, now: now)
        for id in optionsDownByID.keys { optionsLongByID[id] = true }
        createCanceled = true
        chordStart = nil
    }

    // MARK: Voice relay permissions (P0-12)

    /// Launch (+ a few seconds) and when a stream ends: if the remote dictation relay is in use
    /// and Microphone / Speech Recognition were never asked, ask now, on the desktop, where the
    /// controller drives the cursor and can click the system prompt. Never while streaming.
    func considerVoicePermissionPrerequest(reason: String) {
        guard !streamPassthrough else { return }
        voiceRelay.prerequestPermissionsIfNeeded(relayConfigured: edgeRelay.isActive,
                                                 remoteDictation: remoteDictationEnabled,
                                                 reason: reason)
    }
}
