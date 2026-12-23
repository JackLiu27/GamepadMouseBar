import Cocoa
import GameController
import QuartzCore

// MARK: - Controller-driven keyboard navigation (PS5 style)

/// Focus ring that glides smoothly between keys
final class FocusRingView: NSView {
    override var mouseDownCanMoveWindow: Bool { false }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    override func draw(_ dirtyRect: NSRect) {
        let r = bounds.insetBy(dx: 2.5, dy: 2.5)
        let path = NSBezierPath(roundedRect: r, xRadius: 11, yRadius: 11)
        NSColor(calibratedRed: 0.25, green: 0.60, blue: 1.0, alpha: 0.38).setFill()
        path.fill()
        // soft outer glow
        let outer = NSBezierPath(roundedRect: bounds.insetBy(dx: 1, dy: 1), xRadius: 12.5, yRadius: 12.5)
        NSColor(calibratedRed: 0.40, green: 0.75, blue: 1.0, alpha: 0.70).setStroke()
        outer.lineWidth = 2.5; outer.stroke()
        NSColor.white.setStroke()
        path.lineWidth = 3; path.stroke()
    }
}

/// Controller shortcut legend shown at the bottom of the keyboard
final class LegendView: NSView {
    override var mouseDownCanMoveWindow: Bool { true }
    override func draw(_ dirtyRect: NSRect) {
        let line = NSBezierPath()
        line.move(to: NSPoint(x: 14, y: bounds.maxY - 0.5))
        line.line(to: NSPoint(x: bounds.maxX - 14, y: bounds.maxY - 0.5))
        NSColor.white.withAlphaComponent(0.10).setStroke(); line.lineWidth = 1; line.stroke()

        let items: [(String, String)] = [
            ("Stick / D-Pad", "Move"), ("✕/A", "Type"), ("□/X", "Delete"), ("R1", "Space"),
            ("L1", "Shift"), ("L2", "Input"), ("R2/Options", "Enter"), ("R3", "Flip"), ("○/△", "Close"),
        ]
        let textAttrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: 12.5, weight: .regular),
            .foregroundColor: NSColor.white.withAlphaComponent(0.88)]
        let badgeFont = NSFont.systemFont(ofSize: 12, weight: .semibold)
        let badgeAttrs: [NSAttributedString.Key: Any] = [.font: badgeFont, .foregroundColor: NSColor.white.withAlphaComponent(0.95)]
        let sep = NSAttributedString(string: "  ·  ", attributes: textAttrs)

        var parts: [(NSAttributedString, CGFloat, Bool)] = []   // (string, badge width or 0, isBadge)
        var total: CGFloat = 0
        for (i, it) in items.enumerated() {
            let b = NSAttributedString(string: it.0, attributes: badgeAttrs)
            let bw = b.size().width + 12
            let t = NSAttributedString(string: " " + it.1, attributes: textAttrs)
            parts.append((b, bw, true)); parts.append((t, 0, false))
            total += bw + t.size().width
            if i < items.count - 1 { parts.append((sep, 0, false)); total += sep.size().width }
        }
        var x = (bounds.width - total) / 2
        let midY = (bounds.height - 1) / 2
        for (s, bw, isBadge) in parts {
            let sz = s.size()
            if isBadge {
                let r = NSRect(x: x, y: midY - 9.5, width: bw, height: 19)
                NSColor.white.withAlphaComponent(0.18).setFill()
                NSBezierPath(roundedRect: r, xRadius: 6, yRadius: 6).fill()
                s.draw(at: NSPoint(x: x + 6, y: midY - sz.height / 2))
                x += bw
            } else {
                s.draw(at: NSPoint(x: x, y: midY - sz.height / 2))
                x += sz.width
            }
        }
    }
}

/// Direction / hold-to-repeat helper with hysteresis and auto-repeat
struct RepeatGate {
    var active = false
    var nextFire: CFTimeInterval = 0
    /// returns true when this frame should fire once
    mutating func update(_ on: Bool, now: CFTimeInterval, delay: CFTimeInterval = 0.28, interval: CFTimeInterval = 0.085) -> Bool {
        if on && !active { active = true; nextFire = now + delay; return true }
        if on && active && now >= nextFire { nextFire = now + interval; return true }
        if !on { active = false }
        return false
    }
}

extension AppDelegate {

    // MARK: Focus

    func keyCenter(_ r: Int, _ c: Int) -> KeyCapView { keyboardRows[r][c] }

    func selectKey(row: Int, col: Int, animated: Bool) {
        guard !keyboardRows.isEmpty else { return }
        kbSelRow = max(0, min(row, keyboardRows.count - 1))
        kbSelCol = max(0, min(col, keyboardRows[kbSelRow].count - 1))
        for k in keyboardKeys { k.selected = false }
        let cap = keyboardRows[kbSelRow][kbSelCol]
        cap.selected = true
        guard let ring = focusRing else { return }
        let target = cap.frame.insetBy(dx: -3, dy: -3)
        if animated && !ring.isHidden {
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.07
                ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                ctx.allowsImplicitAnimation = true
                ring.animator().frame = target
            }
        } else {
            ring.frame = target
        }
        ring.isHidden = false
    }

    func moveHorizontal(_ d: Int) {
        let n = keyboardRows[kbSelRow].count
        selectKey(row: kbSelRow, col: (kbSelCol + d + n) % n, animated: true)
    }

    func moveVertical(_ d: Int) {
        let nr = kbSelRow + d
        guard nr >= 0 && nr < keyboardRows.count else { return }   // no wrap-around vertically
        let cx = keyboardRows[kbSelRow][kbSelCol].frame.midX
        var best = 0; var bestD = CGFloat.infinity
        for (i, k) in keyboardRows[nr].enumerated() {
            let dist = abs(k.frame.midX - cx)
            if dist < bestD - 0.5 { bestD = dist; best = i }
        }
        selectKey(row: nr, col: best, animated: true)
    }

    func pulse(_ cap: KeyCapView?) {
        guard let cap = cap else { return }
        cap.pressed = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.09) { cap.pressed = false }
    }

    func cap(named label: String) -> KeyCapView? { keyboardKeys.first { $0.baseLabel == label } }

    func resetNavState() {
        kbDirGates = [RepeatGate(), RepeatGate(), RepeatGate(), RepeatGate()]
        kbStickH = 0; kbStickV = 0
        kbDeleteGate = RepeatGate(); kbSpaceGate = RepeatGate()
        // buttons already held when opening don't count as new presses (e.g. Triangle just opened the keyboard)
        let s = readPadState()
        kbPrevCross = s.cross; kbPrevCircle = s.circle; kbPrevL1 = s.l1; kbPrevL2 = s.l2
        kbPrevR2 = s.r2; kbPrevOptions = s.options
        kbPrevR3 = s.r3
    }

    // MARK: Read controller

    struct PadState {
        var lx: Double = 0, ly: Double = 0
        var up = false, down = false, left = false, right = false
        var cross = false, circle = false, square = false
        var l1 = false, r1 = false, l2 = false, r2 = false, options = false, r3 = false
    }

    func readPadState() -> PadState {
        var s = PadState()
        var best = 0.0
        for c in controllers {
            if let g = c.extendedGamepad {
                let x = Double(g.leftThumbstick.xAxis.value), y = Double(g.leftThumbstick.yAxis.value)
                if hypot(x, y) > best { best = hypot(x, y); s.lx = x; s.ly = y }
                if g.dpad.up.isPressed { s.up = true }
                if g.dpad.down.isPressed { s.down = true }
                if g.dpad.left.isPressed { s.left = true }
                if g.dpad.right.isPressed { s.right = true }
                if g.buttonA.isPressed { s.cross = true }
                if g.buttonB.isPressed { s.circle = true }
                if g.buttonX.isPressed { s.square = true }
                if g.leftShoulder.isPressed { s.l1 = true }
                if g.rightShoulder.isPressed { s.r1 = true }
                if g.leftTrigger.value > 0.5 { s.l2 = true }
                if g.rightTrigger.value > 0.5 { s.r2 = true }
                if g.buttonMenu.isPressed { s.options = true }
                if g.rightThumbstickButton?.isPressed == true { s.r3 = true }
            } else if let m = c.microGamepad {
                if m.dpad.up.isPressed { s.up = true }
                if m.dpad.down.isPressed { s.down = true }
                if m.dpad.left.isPressed { s.left = true }
                if m.dpad.right.isPressed { s.right = true }
                if m.buttonA.isPressed { s.cross = true }
                if m.buttonX.isPressed { s.square = true }
            }
        }
        return s
    }

    /// Hysteresis: engaged above 0.52, released only below 0.35
    func hysteresis(_ v: Double, _ cur: Int) -> Int {
        let engage = 0.52, release = 0.35
        if cur == 0 {
            if v > engage { return 1 }
            if v < -engage { return -1 }
            return 0
        }
        if cur == 1 { return v < release ? (v < -engage ? -1 : 0) : 1 }
        return v > -release ? (v > engage ? 1 : 0) : -1
    }

    // MARK: Per-frame handling (while the keyboard is open)

    func handleKeyboardNav(now: CFTimeInterval) {
        guard builtinKeyboardVisible, !keyboardRows.isEmpty else { return }
        let s = readPadState()

        kbStickH = hysteresis(s.lx, kbStickH)
        kbStickV = hysteresis(s.ly, kbStickV)
        let left  = s.left  || kbStickH == -1
        let right = s.right || kbStickH == 1
        let up    = s.up    || kbStickV == 1
        let down  = s.down  || kbStickV == -1
        // opposite directions held together cancel out
        let dirs = [left && !right, right && !left, up && !down, down && !up]
        for i in 0..<4 where kbDirGates[i].update(dirs[i], now: now) {
            switch i {
            case 0: moveHorizontal(-1)
            case 1: moveHorizontal(1)
            case 2: moveVertical(-1)
            default: moveVertical(1)
            }
        }

        // Cross / A: type the selected key
        if s.cross && !kbPrevCross {
            let cap = keyboardRows[kbSelRow][kbSelCol]
            pulse(cap)
            if cap !== shiftKey { shiftKey?.selected = false }
            keyTapped(cap)
        }
        kbPrevCross = s.cross

        // Square / X: delete (hold to repeat)
        if kbDeleteGate.update(s.square, now: now, delay: 0.38, interval: 0.07) {
            pulse(cap(named: "⌫ delete"))
            sendKey(51, label: "⌫ (□)")
        }
        // R1: space (hold to repeat)
        if kbSpaceGate.update(s.r1, now: now, delay: 0.38, interval: 0.09) {
            pulse(cap(named: "space"))
            sendKey(49, label: "space (R1)"); consumeOneShotModifiers()
        }
        // L1：Shift
        if s.l1 && !kbPrevL1 { kbShift.toggle(); refreshModifierKeys(); pulse(shiftKey); log("keyboard: shift \(kbShift ? "on" : "off") (L1)") }
        kbPrevL1 = s.l1
        // L2: cycle input sources
        if s.l2 && !kbPrevL2, let lk = langKey { toggleInputLanguage(lk) }
        kbPrevL2 = s.l2
        // R2 / Options: return
        if (s.r2 && !kbPrevR2) || (s.options && !kbPrevOptions) {
            pulse(cap(named: "⏎ return"))
            sendKey(36, label: "return (R2/Options)"); consumeOneShotModifiers()
        }
        kbPrevR2 = s.r2; kbPrevOptions = s.options

        // R3: flip the keyboard between bottom-center and top-center
        if s.r3 && !kbPrevR3 { flipKeyboardPosition() }
        kbPrevR3 = s.r3

        // Circle / B: close (Triangle / Y is handled by checkKeyboardButton)
        if s.circle && !kbPrevCircle {
            kbPrevCircle = true
            hideBuiltinKeyboard(reason: "○/B")
            return
        }
        kbPrevCircle = s.circle
    }

    /// After the keyboard closes: wait until all controller buttons are released and 150 ms have passed before mouse buttons resume, to avoid stray clicks
    func mouseGuardActive(now: CFTimeInterval) -> Bool {
        guard kbMouseGuard else { return false }
        let s = readPadState()
        let anyDown = s.cross || s.circle || s.square || s.l1 || s.r1 || yPressed()
        if !anyDown && now >= kbMouseGuardUntil { kbMouseGuard = false; return false }
        return true
    }
}
