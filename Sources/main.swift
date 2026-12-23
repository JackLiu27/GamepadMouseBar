import Cocoa
import GameController
import ApplicationServices
import QuartzCore

// GamepadMouseBar — control the macOS desktop with a game controller (read-only controller access, never seizes the HID device)
// Left stick = move cursor, right stick = scroll, A/Cross = left click, B/Circle = right click
// Automatically pauses while Nightjar / Moonlight is frontmost
// Triangle / Y toggles the built-in floating on-screen keyboard (controller-navigated, PS5 style)

let pauseBundleIDs: Set<String> = [
    "io.github.ramazankara.nightjar.macos",
    "com.moonlight-stream.Moonlight",
]
let logURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/GamepadMouseBar.log")

func log(_ s: String) {
    let f = DateFormatter(); f.dateFormat = "yyyy-MM-dd HH:mm:ss"
    let line = "\(f.string(from: Date())) \(s)\n"
    if let d = line.data(using: .utf8) {
        if let h = try? FileHandle(forWritingTo: logURL) { h.seekToEndOfFile(); h.write(d); try? h.close() }
        else { try? d.write(to: logURL) }
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    var statusItem: NSStatusItem!
    let menu = NSMenu()
    var loopTimer: DispatchSourceTimer?
    var lastTick: CFTimeInterval = 0
    var lastHousekeeping: CFTimeInterval = 0
    var trusted = false
    var enabled = true
    var pausedByApp: String? = nil
    var frontID: String? = nil

    // mouse state
    var fx: Double = 0, fy: Double = 0          // sub-pixel remainder
    var leftDown = false, rightDown = false
    var scrollAccX: Double = 0, scrollAccY: Double = 0
    var controllers: [GCController] = []
    var lastTrusted: Bool? = nil
    var lastLoggedPause: String? = "__init__"

    // Return-to-desktop chord: hold L1+R1+L3+R3 for 0.8 s
    var chordStart: Date? = nil
    var chordFired = false
    var chordCooldownUntil = Date.distantPast
    let chordHold = 0.8
    let chordCooldown = 1.5

    // Triangle / Y: toggle the built-in on-screen keyboard
    var yWasDown = false
    var lastKeyboardToggle = Date.distantPast
    let keyboardDebounce = 0.35

    // Built-in floating on-screen keyboard
    var keyboardPanel: FloatingKeyboardPanel? = nil
    var keyboardKeys: [KeyCapView] = []
    var shiftKey: KeyCapView? = nil
    var cmdKey: KeyCapView? = nil
    var langKey: KeyCapView? = nil
    var kbShift = false
    var kbCmd = false
    var kbUserMoved = false
    var kbProgrammaticMove = false

    // Controller-driven keyboard navigation
    var keyboardRows: [[KeyCapView]] = []
    var focusRing: FocusRingView? = nil
    var kbSelRow = 2
    var kbSelCol = 5
    var kbHasSelection = false
    var kbAnimToken = 0
    var kbDirGates: [RepeatGate] = [RepeatGate(), RepeatGate(), RepeatGate(), RepeatGate()]
    var kbStickH = 0
    var kbStickV = 0
    var kbDeleteGate = RepeatGate()
    var kbSpaceGate = RepeatGate()
    var kbPrevCross = false, kbPrevCircle = false, kbPrevL1 = false, kbPrevL2 = false
    var kbPrevR2 = false, kbPrevOptions = false, kbPrevR3 = false
    var kbAtTop = false
    var kbMouseGuard = false
    var kbMouseGuardUntil: CFTimeInterval = 0

    // 144 Hz tuning (PC-like feel)
    let leftDeadzone = 0.09
    let rightDeadzone = 0.12
    let maxCursorSpeed = 1350.0   // px/s
    let maxScrollSpeed = 1100.0   // px/s

    func applicationDidFinishLaunching(_ n: Notification) {
        NSApp.setActivationPolicy(.accessory)
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        menu.delegate = self
        statusItem.menu = menu

        GCController.shouldMonitorBackgroundEvents = true
        NotificationCenter.default.addObserver(self, selector: #selector(controllersChanged), name: .GCControllerDidConnect, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(controllersChanged), name: .GCControllerDidDisconnect, object: nil)
        GCController.startWirelessControllerDiscovery(completionHandler: nil)
        controllersChanged()

        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(appActivated(_:)), name: NSWorkspace.didActivateApplicationNotification, object: nil)
        frontID = NSWorkspace.shared.frontmostApplication?.bundleIdentifier
        updatePause()

        let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        let t = AXIsProcessTrustedWithOptions(opts)
        log("launch; accessibility trusted=\(t); controllers=\(controllers.count); front=\(frontID ?? "-")")

        trusted = t
        lastTick = CACurrentMediaTime()
        let lt = DispatchSource.makeTimerSource(flags: [], queue: .main)
        lt.schedule(deadline: .now(), repeating: 1.0 / 144.0, leeway: .microseconds(500))
        lt.setEventHandler { [weak self] in self?.tick() }
        lt.resume()
        loopTimer = lt
        log("loop started: 144Hz DispatchSourceTimer (interval \(String(format: "%.0f", 1e6/144.0))µs, leeway 500µs)")
        updateIcon()
    }

    @objc func controllersChanged() {
        controllers = GCController.controllers()
        log("controllers: " + controllers.map { "\($0.vendorName ?? "?")[\($0.productCategory)]" }.joined(separator: ", "))
    }

    @objc func appActivated(_ n: Notification) {
        let app = n.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
        frontID = app?.bundleIdentifier
        updatePause()
    }

    func updatePause() {
        if let id = frontID, pauseBundleIDs.contains(id) { pausedByApp = id } else { pausedByApp = nil }
        if lastLoggedPause != pausedByApp {
            log(pausedByApp == nil ? "active (front=\(frontID ?? "-"))" : "paused for \(pausedByApp!)")
            lastLoggedPause = pausedByApp
        }
        if pausedByApp != nil || !enabled { releaseButtons(); hideBuiltinKeyboard(reason: pausedByApp != nil ? "auto-pause" : "disabled") }
        updateIcon()
    }

    var isActive: Bool { enabled && pausedByApp == nil }

    func updateIcon() {
        let name = isActive ? "cursorarrow.motionlines" : "cursorarrow"
        let img = NSImage(systemSymbolName: name, accessibilityDescription: "Gamepad mouse")
            ?? NSImage(systemSymbolName: isActive ? "computermouse.fill" : "computermouse", accessibilityDescription: "Gamepad mouse")
        img?.isTemplate = true
        statusItem.button?.image = img
        statusItem.button?.appearsDisabled = !isActive
        statusItem.button?.alphaValue = isActive ? 1.0 : 0.45
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let st: String
        if !enabled { st = "Status: Paused manually" }
        else if let p = pausedByApp { st = "Status: Auto-paused (\(p.contains("nightjar") ? "Nightjar" : "Moonlight") is frontmost)" }
        else { st = "Status: Active" }
        let s = NSMenuItem(title: st, action: nil, keyEquivalent: ""); s.isEnabled = false; menu.addItem(s)
        let trusted = AXIsProcessTrusted()
        let perm = NSMenuItem(title: trusted ? "Accessibility: Allowed" : "Accessibility: Not allowed (click to open Settings)",
                              action: trusted ? nil : #selector(openAccessibility), keyEquivalent: "")
        perm.target = self; perm.isEnabled = !trusted ? true : false
        menu.addItem(perm)
        let c = NSMenuItem(title: controllers.count == 1 ? "Controllers connected: 1" : "Controllers connected: \(controllers.count)", action: nil, keyEquivalent: ""); c.isEnabled = false; menu.addItem(c)
        menu.addItem(.separator())
        let hint = NSMenuItem(title: "Left stick = Cursor · Right stick = Scroll · A/✕ = Left click · B/○ = Right click", action: nil, keyEquivalent: ""); hint.isEnabled = false; menu.addItem(hint)
        let hint2 = NSMenuItem(title: "Auto-pauses while Nightjar / Moonlight is frontmost", action: nil, keyEquivalent: ""); hint2.isEnabled = false; menu.addItem(hint2)
        let hint3 = NSMenuItem(title: "Hold L1+R1+L3+R3 for 0.8 s: return to desktop", action: nil, keyEquivalent: ""); hint3.isEnabled = false; menu.addItem(hint3)
        let hint4 = NSMenuItem(title: "△/Y = On-screen keyboard · while open: Stick/D-Pad = Move · ✕/A = Type · R3 = Flip top/bottom", action: nil, keyEquivalent: ""); hint4.isEnabled = false; menu.addItem(hint4)
        menu.addItem(.separator())
        let kb = NSMenuItem(title: "Toggle On-Screen Keyboard (△ / Y)", action: #selector(menuToggleKeyboard), keyEquivalent: "")
        kb.target = self
        kb.state = builtinKeyboardVisible ? .on : .off
        menu.addItem(kb)
        menu.addItem(.separator())
        let tg = NSMenuItem(title: enabled ? "Pause Gamepad Mouse" : "Resume Gamepad Mouse", action: #selector(toggle), keyEquivalent: ""); tg.target = self; menu.addItem(tg)
        let q = NSMenuItem(title: "Quit GamepadMouseBar", action: #selector(quit), keyEquivalent: "q"); q.target = self; menu.addItem(q)
    }

    @objc func toggle() { enabled.toggle(); if !enabled { releaseButtons(); hideBuiltinKeyboard(reason: "manual disable") }; log("manual enabled=\(enabled)"); updateIcon() }
    @objc func quit() { releaseButtons(); NSApp.terminate(nil) }
    @objc func openAccessibility() {
        NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!)
    }

    // Circular dead zone + response curve; returns the unit direction × speed factor (0...1)
    func radial(_ x: Double, _ y: Double, deadzone: Double, curve: (Double) -> Double) -> (Double, Double, Double) {
        let r = hypot(x, y)
        if r <= deadzone || r == 0 { return (0, 0, 0) }
        let t = min(1.0, (r - deadzone) / (1.0 - deadzone))
        let f = curve(t)
        let n = min(r, 1.0) / r   // normalize direction (treat r > 1 as 1)
        return (x / r * n, y / r * n, f)
    }
    func leftCurve(_ t: Double) -> Double { 0.12 * t + 0.88 * pow(t, 2.35) }
    func rightCurve(_ t: Double) -> Double { pow(t, 2.0) }

    func clampToDisplays(_ p: CGPoint) -> CGPoint {
        var n: UInt32 = 0
        CGGetActiveDisplayList(0, nil, &n)
        if n == 0 { return p }
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(n))
        CGGetActiveDisplayList(n, &ids, &n)
        let bounds = ids.prefix(Int(n)).map { CGDisplayBounds($0) }
        // the display containing (or nearest to) the point
        var best = bounds[0]; var bestD = Double.infinity
        for b in bounds {
            let cx = min(max(p.x, b.minX), b.maxX - 1), cy = min(max(p.y, b.minY), b.maxY - 1)
            let d = hypot(p.x - cx, p.y - cy)
            if d < bestD { bestD = d; best = b }
            if d == 0 { break }
        }
        return CGPoint(x: min(max(p.x, best.minX), best.maxX - 1), y: min(max(p.y, best.minY), best.maxY - 1))
    }

    func post(_ type: CGEventType, _ p: CGPoint, _ button: CGMouseButton = .left, dx: Double = 0, dy: Double = 0) {
        guard let e = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: p, mouseButton: button) else { return }
        e.setIntegerValueField(.mouseEventDeltaX, value: Int64(dx.rounded()))
        e.setIntegerValueField(.mouseEventDeltaY, value: Int64(dy.rounded()))
        e.post(tap: .cghidEventTap)
    }

    func releaseButtons() {
        let p = CGEvent(source: nil)?.location ?? .zero
        if leftDown { post(.leftMouseUp, p, .left); leftDown = false }
        if rightDown { post(.rightMouseUp, p, .right); rightDown = false }
        scrollAccX = 0; scrollAccY = 0
    }


    func chordPressed() -> Bool {
        for c in controllers {
            guard let g = c.extendedGamepad,
                  let l3 = g.leftThumbstickButton, let r3 = g.rightThumbstickButton else { continue }
            if g.leftShoulder.isPressed && g.rightShoulder.isPressed && l3.isPressed && r3.isPressed { return true }
        }
        return false
    }

    func checkReturnChord() {
        let now = Date()
        guard chordPressed() else { chordStart = nil; chordFired = false; return }
        if chordStart == nil { chordStart = now }
        guard !chordFired, now >= chordCooldownUntil,
              now.timeIntervalSince(chordStart!) >= chordHold else { return }
        chordFired = true
        chordCooldownUntil = now.addingTimeInterval(chordCooldown)
        returnToDesktop()
    }

    func returnToDesktop() {
        guard let front = NSWorkspace.shared.frontmostApplication,
              let id = front.bundleIdentifier, pauseBundleIDs.contains(id) else {
            log("return chord held, but front is \(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-") — ignored")
            return
        }
        releaseButtons()
        let hidden = front.hide()
        let finder = NSWorkspace.shared.runningApplications.first { $0.bundleIdentifier == "com.apple.finder" }
        var activated = false
        if let finder = finder {
            if #available(macOS 14.0, *) { activated = finder.activate(from: front) }
            if !activated { activated = finder.activate(options: [.activateIgnoringOtherApps]) }
        }
        log("return chord: hid \(id)=\(hidden), activated Finder=\(activated)")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) { [weak self] in
            guard let self = self else { return }
            self.frontID = NSWorkspace.shared.frontmostApplication?.bundleIdentifier
            self.updatePause()
            log("after return chord: front=\(self.frontID ?? "-")")
        }
    }


    // MARK: - On-screen keyboard (Triangle / Y)

    func yPressed() -> Bool {
        for c in controllers {
            if let g = c.extendedGamepad, g.buttonY.isPressed { return true }
        }
        return false
    }

    func checkKeyboardButton() {
        let down = yPressed()
        defer { yWasDown = down }
        guard down, !yWasDown else { return }          // trigger only on the press edge
        guard isActive else { return }                 // ignore while Nightjar / Moonlight is frontmost or manually disabled
        let now = Date()
        guard now.timeIntervalSince(lastKeyboardToggle) >= keyboardDebounce else { return }
        lastKeyboardToggle = now
        toggleOnScreenKeyboard(source: "△/Y")
    }

    @objc func menuToggleKeyboard() { toggleOnScreenKeyboard(source: "menu") }

    // Built-in keyboard: shows/hides instantly, no System Settings involved
    func toggleOnScreenKeyboard(source: String) {
        if builtinKeyboardVisible {
            hideBuiltinKeyboard(reason: source)
        } else {
            guard isActive || source == "menu" else { return }
            showBuiltinKeyboard(source: source)
        }
    }

    func axAttr(_ el: AXUIElement, _ name: String) -> AnyObject? {
        var v: AnyObject?
        return AXUIElementCopyAttributeValue(el, name as CFString, &v) == .success ? v : nil
    }
    func axString(_ el: AXUIElement, _ name: String) -> String? { axAttr(el, name) as? String }

    // MARK: - On-screen keyboard placement (avoid covering the text being typed)

    struct InputAnchor { var rect: CGRect?; var source: String }

    func axPoint(_ el: AXUIElement, _ name: String) -> CGPoint? {
        guard let v = axAttr(el, name), CFGetTypeID(v) == AXValueGetTypeID() else { return nil }
        var p = CGPoint.zero
        return AXValueGetValue(v as! AXValue, .cgPoint, &p) ? p : nil
    }
    func axSize(_ el: AXUIElement, _ name: String) -> CGSize? {
        guard let v = axAttr(el, name), CFGetTypeID(v) == AXValueGetTypeID() else { return nil }
        var p = CGSize.zero
        return AXValueGetValue(v as! AXValue, .cgSize, &p) ? p : nil
    }

    func captureInputAnchor() -> InputAnchor {
        let sys = AXUIElementCreateSystemWide()
        if let f = axAttr(sys, kAXFocusedUIElementAttribute), CFGetTypeID(f) == AXUIElementGetTypeID() {
            let fe = f as! AXUIElement
            if let p = axPoint(fe, kAXPositionAttribute), let sz = axSize(fe, kAXSizeAttribute), sz.width > 0, sz.height > 0, sz.height < 2000 {
                return InputAnchor(rect: CGRect(origin: p, size: sz), source: "focused \(axString(fe, kAXRoleAttribute) ?? "?")")
            }
            // if the focused element exposes no usable frame, fall back to the mouse pointer
        }
        let m = CGEvent(source: nil)?.location ?? .zero
        return InputAnchor(rect: CGRect(x: m.x, y: m.y, width: 1, height: 1), source: "mouse")
    }

    func tick() {
        let now = CACurrentMediaTime()
        let dt = min(0.05, max(0.001, now - lastTick))
        lastTick = now

        if now - lastHousekeeping >= 0.25 {
            lastHousekeeping = now
            // safety: re-check frontmost app (in case a notification was missed)
            let f = NSWorkspace.shared.frontmostApplication?.bundleIdentifier
            if f != frontID { frontID = f; updatePause() }
            let tr = AXIsProcessTrusted()
            trusted = tr
            if tr != lastTrusted { log("accessibility trusted=\(tr)"); lastTrusted = tr }
        }
        checkReturnChord()
        checkKeyboardButton()
        guard isActive, trusted, !controllers.isEmpty else { return }

        // while the keyboard is open: the controller drives the keyboard; cursor movement and clicks are suspended
        if builtinKeyboardVisible {
            handleKeyboardNav(now: now)
            fx = 0; fy = 0; scrollAccX = 0; scrollAccY = 0
            return
        }
        if mouseGuardActive(now: now) { releaseButtons(); return }

        var lx = 0.0, ly = 0.0, lf = 0.0, rx = 0.0, ry = 0.0, rf = 0.0
        var bestL = 0.0, bestR = 0.0
        var a = false, b = false
        for c in controllers {
            if let g = c.extendedGamepad {
                let x = Double(g.leftThumbstick.xAxis.value), y = Double(g.leftThumbstick.yAxis.value)
                let (ux, uy, f) = radial(x, y, deadzone: leftDeadzone, curve: leftCurve)
                if hypot(x, y) > bestL { bestL = hypot(x, y); lx = ux * f; ly = uy * f; lf = f }
                let sx = Double(g.rightThumbstick.xAxis.value), sy = Double(g.rightThumbstick.yAxis.value)
                let (vx, vy, sf) = radial(sx, sy, deadzone: rightDeadzone, curve: rightCurve)
                if hypot(sx, sy) > bestR { bestR = hypot(sx, sy); rx = vx * sf; ry = vy * sf; rf = sf }
                if g.buttonA.isPressed { a = true }
                if g.buttonB.isPressed { b = true }
            } else if let m = c.microGamepad {
                // single Joy-Con etc.: the directional pad moves the cursor, A/X = left click
                let x = Double(m.dpad.xAxis.value), y = Double(m.dpad.yAxis.value)
                let (ux, uy, f) = radial(x, y, deadzone: leftDeadzone, curve: leftCurve)
                if hypot(x, y) > bestL { bestL = hypot(x, y); lx = ux * f; ly = uy * f; lf = f }
                if m.buttonA.isPressed { a = true }
                if m.buttonX.isPressed { b = true }
            }
        }
        _ = lf; _ = rf

        var p = CGEvent(source: nil)?.location ?? .zero
        if lx != 0 || ly != 0 {
            fx += lx * maxCursorSpeed * dt; fy += -ly * maxCursorSpeed * dt
            let dx = fx.rounded(.towardZero), dy = fy.rounded(.towardZero)
            fx -= dx; fy -= dy
            if dx != 0 || dy != 0 {
                let target = clampToDisplays(CGPoint(x: p.x + dx, y: p.y + dy))
                let adx = target.x - p.x, ady = target.y - p.y
                p = target
                if adx != 0 || ady != 0 {
                    let type: CGEventType = leftDown ? .leftMouseDragged : (rightDown ? .rightMouseDragged : .mouseMoved)
                    post(type, p, leftDown ? .left : (rightDown ? .right : .left), dx: adx, dy: ady)
                }
            }
        } else { fx = 0; fy = 0 }

        if a && !leftDown { post(.leftMouseDown, p, .left); leftDown = true }
        if !a && leftDown { post(.leftMouseUp, p, .left); leftDown = false }
        if b && !rightDown { post(.rightMouseDown, p, .right); rightDown = true }
        if !b && rightDown { post(.rightMouseUp, p, .right); rightDown = false }

        if rx != 0 || ry != 0 {
            scrollAccY += ry * maxScrollSpeed * dt      // right stick up = scroll up
            scrollAccX += -rx * maxScrollSpeed * dt
            let sy = Int32(scrollAccY.rounded(.towardZero)), sx = Int32(scrollAccX.rounded(.towardZero))
            if sy != 0 || sx != 0 {
                scrollAccY -= Double(sy); scrollAccX -= Double(sx)
                CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 2, wheel1: sy, wheel2: sx, wheel3: 0)?.post(tap: .cghidEventTap)
            }
        } else { scrollAccX = 0; scrollAccY = 0 }
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.run()
