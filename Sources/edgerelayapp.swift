import Cocoa
import GameController
import QuartzCore

// MARK: - Edge Relay v2: AppDelegate wiring (heartbeat, PC health HUD, emergency remote mouse)
//
// Main thread, once per tick (tick() right after checkSymmetricControls). Every decision is in
// edgerelayv2.swift (pure, unit tested); this file only reads the controllers, forwards events to
// EdgeRelaySender and shows HUD pills. Nothing here activates the app, opens a window, plays a
// sound or touches the controller's audio / haptics (the stream client owns them).

extension AppDelegate {
    /// Stream passthrough with a valid relay config: heartbeat, chord, emergency mouse and alerts run.
    var edgeRelayArmed: Bool { streamPassthrough && edgeRelay.isActive }

    func updateEdgeRelayV2(now: CFTimeInterval) {
        let armed = edgeRelayArmed
        edgeRelay.heartbeatTick(active: armed, now: now)
        let sample = relayedPadSample()

        if emergencyChord.update(mask: sample.mask, armed: armed, now: now) {
            toggleEmergencyMouse(sample: sample, now: now)
        }

        if emergencyMouse.active {
            if !armed {
                exitEmergencyMouse(reason: streamPassthrough ? "relay disabled" : "stream passthrough ended", notice: nil)
            } else if edgeRelay.health.controllersPresent(now: now) {
                // Vibepollo recovered: never fight the PC's (virtual) controller.
                exitEmergencyMouse(reason: "the PC has a controller again",
                                   notice: EdgeRelayHUDText.emergencyAutoOff(chinese: PadRegistry.chinese))
            } else {
                let dt = emergencyLastTick > 0 ? now - emergencyLastTick : 1.0 / 144.0
                edgeRelay.sendRemote(emergencyMouse.update(sample, dt: dt, now: now))
            }
        }
        emergencyLastTick = now

        let unacked = edgeRelay.expireUnackedText(now: now)
        if !unacked.isEmpty {
            log("edgeRelay: type_text not acked by the PC: \(unacked.joined(separator: ", "))")
            relayNotice(EdgeRelayHUDText.noAck(chinese: PadRegistry.chinese), key: "noack", now: now)
        }
        updateStreamScreen(now: now)
        syncRelayAlert(now: now)
    }

    /// Fn + L3 held 1 s: on (only if the PC is reachable, speaks v2 and has no controller) / off.
    private func toggleEmergencyMouse(sample: EmergencyPadSample, now: CFTimeInterval) {
        let zh = PadRegistry.chinese
        if emergencyMouse.active {
            exitEmergencyMouse(reason: "Fn + L3", notice: EdgeRelayHUDText.emergencyOff(chinese: zh))
            return
        }
        let health = edgeRelay.health
        switch health.state(now: now) {
        case .online:
            if (health.lastStatus?.controllers ?? 0) > 0 {
                log("edgeRelay: emergency remote mouse refused: the PC reports \(health.lastStatus?.controllers ?? 0) controller(s)")
                relayNotice(EdgeRelayHUDText.emergencyRefusedController(chinese: zh), key: "refuse", now: now, interval: 2)
                return
            }
        case .onlineLegacy:
            log("edgeRelay: emergency remote mouse refused: the PC app is too old (no pc_status)")
            relayNotice(EdgeRelayHUDText.emergencyRefusedLegacy(chinese: zh), key: "refuse", now: now, interval: 2)
            return
        case .idle, .waiting, .noResponse, .clockSkew:
            log("edgeRelay: emergency remote mouse refused: PC state \(health.state(now: now))")
            relayNotice(EdgeRelayHUDText.emergencyRefusedUnreachable(chinese: zh), key: "refuse", now: now, interval: 2)
            return
        }
        emergencyMouse.tuning.curve = responseCurve
        emergencyMouse.tuning.pointerSpeed = 1600.0 * CursorFeel.normalizeSpeed(cursorSpeed)
        edgeRelay.sendRemote(emergencyMouse.enter(sample: sample, now: now))
        emergencyLastTick = now
        log("edgeRelay: emergency remote mouse ON (Fn + L3; PC has no controller" +
            (health.lastStatus?.hidError.map { ", hid_err=\($0)" } ?? "") + ")")
    }

    func exitEmergencyMouse(reason: String, notice: String?) {
        guard emergencyMouse.active else { return }
        // Button-ups first, then remote_mode off (the PC also releases on its own after 2 s).
        edgeRelay.sendRemote(emergencyMouse.exit())
        log("edgeRelay: emergency remote mouse OFF (\(reason))")
        if let notice { DynamicIslandToast.shared.showNotice(notice) }
    }

    /// Merged buttons (GC | HID extras) and the strongest sticks over the relayed pads (shadows of
    /// a pad seen on two transports excluded), the same set the relay paddles use.
    func relayedPadSample() -> EmergencyPadSample {
        var s = EmergencyPadSample.neutral
        var bestL = 0.0, bestR = 0.0
        for c in controllers {
            let id = controllerID(c)
            if padRegistry.shadows.contains(id) { continue }
            s.mask |= padMaskByID[id] ?? 0
            guard let g = c.extendedGamepad else { continue }
            let lx = Double(g.leftThumbstick.xAxis.value), ly = Double(g.leftThumbstick.yAxis.value)
            let rx = Double(g.rightThumbstick.xAxis.value), ry = Double(g.rightThumbstick.yAxis.value)
            let l = hypot(lx, ly), r = hypot(rx, ry)
            if l > bestL { bestL = l; s.lx = lx; s.ly = ly }
            if r > bestR { bestR = r; s.rx = rx; s.ry = ry }
        }
        return s
    }

    /// Lobby / live stream of the front stream client. The probe target (front pid) is refreshed every
    /// 0.25 s; the window list itself is read off the main thread (StreamScreenProbe). Logs the first
    /// reading of each passthrough session and every change.
    private func updateStreamScreen(now: CFTimeInterval) {
        let passthrough = streamPassthrough
        let geometry = passthrough && StreamScreenClassifier.usesWindowGeometry(bundleID: frontID, name: frontName)
        if geometry != (streamScreenTarget != nil) || now - streamScreenTargetAt >= 0.25 {
            streamScreenTargetAt = now
            let front = geometry ? NSWorkspace.shared.frontmostApplication : nil
            streamScreenTarget = front.map { StreamScreenProbe.Target(pid: $0.processIdentifier, bundleID: $0.bundleIdentifier ?? "") }
            streamScreenProbe.update(target: streamScreenTarget)
        }
        let snap = streamScreenProbe.snapshot
        let mine = streamScreenTarget != nil && snap.pid == streamScreenTarget?.pid
        let gated = mine && snap.streamCoversDisplay
        var client = pausedByApp ?? "stream client"
        if mine && !snap.streamCoversDisplay { client += " (window_mode \(snap.windowMode ?? "?"))" }
        if let line = streamScreen.update(active: passthrough, gated: gated,
                                          observation: mine ? snap.observation : nil,
                                          observedAt: mine ? snap.at : nil, client: client, now: now) {
            log(line)
        }
    }

    /// One persistent relay pill (emergency on > PC lost its controller > clock skew). Never touches
    /// another owner's alert (Accessibility): it only clears what it showed itself.
    private func syncRelayAlert(now: CFTimeInterval) {
        let desired = edgeRelayArmed
            ? EdgeRelayAlertPolicy.persistent(emergencyActive: emergencyMouse.active, health: edgeRelay.health,
                                              now: now, chinese: PadRegistry.chinese,
                                              liveStreamSince: streamScreen.screen == .stream ? streamScreen.streamSince : nil)
            : nil
        if let text = desired {
            if relayAlertShown != text || DynamicIslandToast.shared.persistentAlertText != text {
                if relayAlertShown != text { log("edgeRelay: HUD \(text)") }
                relayAlertShown = text
                DynamicIslandToast.shared.showPersistentAlert(text)
            }
        } else if let shown = relayAlertShown {
            relayAlertShown = nil
            DynamicIslandToast.shared.clearPersistentAlert(ifText: shown)
        }
    }

    /// Brief notice, at most once per `interval` per key (a failure is shown, never spammed).
    func relayNotice(_ text: String, key: String, now: CFTimeInterval, interval: CFTimeInterval = 10) {
        if let last = relayNoticeAt[key], now - last < interval { return }
        relayNoticeAt[key] = now
        DynamicIslandToast.shared.showNotice(text)
    }
}
