import Cocoa
import Carbon

// MARK: - Built-in floating on-screen keyboard (never steals focus)

final class FloatingKeyboardPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

final class GrabBarView: NSView {
    override var mouseDownCanMoveWindow: Bool { true }
    override func draw(_ dirtyRect: NSRect) {
        let w: CGFloat = 44, h: CGFloat = 4
        let r = NSRect(x: (bounds.width - w) / 2, y: (bounds.height - h) / 2 + 1, width: w, height: h)
        NSColor.white.withAlphaComponent(0.35).setFill()
        NSBezierPath(roundedRect: r, xRadius: 2, yRadius: 2).fill()
    }
}

final class KeyCapView: NSView {
    enum Kind { case normal, special, accent, close }
    var baseLabel: String
    var shiftedLabel: String?
    var kind: Kind
    var keyCode: CGKeyCode
    var isLetter: Bool
    var shifted = false
    var latched = false
    var action: ((KeyCapView) -> Void)?
    var onActivate: ((KeyCapView) -> Void)?
    var hover = false { didSet { needsDisplay = true } }
    var pressed = false { didSet { needsDisplay = true } }
    var flash = false { didSet { needsDisplay = true } }
    var selected = false { didSet { needsDisplay = true } }

    init(label: String, shifted: String? = nil, kind: Kind = .normal, code: CGKeyCode = 0, letter: Bool = false, action: ((KeyCapView) -> Void)?) {
        self.baseLabel = label; self.shiftedLabel = shifted; self.kind = kind
        self.keyCode = code; self.isLetter = letter; self.action = action
        super.init(frame: .zero)
    }
    required init?(coder: NSCoder) { fatalError() }

    override var mouseDownCanMoveWindow: Bool { false }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        trackingAreas.forEach { removeTrackingArea($0) }
        addTrackingArea(NSTrackingArea(rect: bounds, options: [.mouseEnteredAndExited, .activeAlways, .inVisibleRect], owner: self, userInfo: nil))
    }
    override func mouseEntered(with e: NSEvent) { hover = true }
    override func mouseExited(with e: NSEvent) { hover = false; pressed = false }
    override func mouseDown(with e: NSEvent) { pressed = true }
    override func mouseDragged(with e: NSEvent) {
        pressed = bounds.contains(convert(e.locationInWindow, from: nil))
    }
    override func mouseUp(with e: NSEvent) {
        let inside = bounds.contains(convert(e.locationInWindow, from: nil))
        pressed = false
        if inside { onActivate?(self); action?(self) }
    }

    var displayLabel: String {
        if shifted, let s = shiftedLabel { return s }
        if shifted && isLetter { return baseLabel.uppercased() }
        return baseLabel
    }

    override func draw(_ dirtyRect: NSRect) {
        let r = bounds.insetBy(dx: 0.5, dy: 0.5)
        let path = NSBezierPath(roundedRect: r, xRadius: 9, yRadius: 9)
        let charcoal = NSColor(calibratedRed: 0.19, green: 0.21, blue: 0.26, alpha: 0.96)
        var fill: NSColor
        if latched || flash {
            fill = NSColor.systemBlue.withAlphaComponent(0.95)
        } else {
            switch kind {
            case .normal:  fill = charcoal
            case .special: fill = NSColor(calibratedRed: 0.15, green: 0.16, blue: 0.20, alpha: 0.96)
            case .accent:  fill = NSColor(calibratedRed: 0.16, green: 0.18, blue: 0.23, alpha: 0.96)
            case .close:   fill = NSColor(calibratedRed: 0.36, green: 0.14, blue: 0.16, alpha: 0.96)
            }
            if pressed { fill = NSColor(calibratedRed: 0.36, green: 0.42, blue: 0.54, alpha: 0.98) }
            else if hover { fill = NSColor(calibratedRed: 0.27, green: 0.30, blue: 0.37, alpha: 0.97) }
        }
        if selected && !(latched || flash) {
            // vivid blue-tinted fill so the focused key pops on a TV
            fill = NSColor(calibratedRed: 0.16, green: 0.42, blue: 0.78, alpha: pressed ? 0.98 : 0.92)
        }
        fill.setFill(); path.fill()
        NSColor.white.withAlphaComponent(selected ? 0.55 : (hover ? 0.30 : 0.16)).setStroke()
        path.lineWidth = 1; path.stroke()
        let hl = NSBezierPath()
        hl.move(to: NSPoint(x: r.minX + 9, y: r.maxY - 1))
        hl.line(to: NSPoint(x: r.maxX - 9, y: r.maxY - 1))
        NSColor.white.withAlphaComponent(0.10).setStroke(); hl.lineWidth = 1; hl.stroke()

        let label = displayLabel
        let size: CGFloat = label.count > 2 ? 15 : 20
        let attrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: size, weight: .semibold),
            .foregroundColor: NSColor.white
        ]
        let s = NSAttributedString(string: label, attributes: attrs)
        let sz = s.size()
        s.draw(at: NSPoint(x: (bounds.width - sz.width) / 2, y: (bounds.height - sz.height) / 2))
    }
}

extension AppDelegate {

    // MARK: Layout

    func buildKeyboardIfNeeded() {
        if keyboardPanel != nil { return }
        let W: CGFloat = 920, H: CGFloat = 306
        let legendH: CGFloat = 28
        let p = FloatingKeyboardPanel(contentRect: NSRect(x: 0, y: 0, width: W, height: H),
                                      styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        p.isFloatingPanel = true
        p.level = .statusBar
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        p.hidesOnDeactivate = false
        p.becomesKeyOnlyIfNeeded = true
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.isMovableByWindowBackground = true
        p.appearance = NSAppearance(named: .darkAqua)
        p.isReleasedWhenClosed = false
        p.animationBehavior = .none

        let fx = NSVisualEffectView(frame: NSRect(x: 0, y: 0, width: W, height: H))
        fx.material = .hudWindow
        fx.blendingMode = .behindWindow
        fx.state = .active
        fx.appearance = NSAppearance(named: .darkAqua)
        fx.wantsLayer = true
        // High-opacity dark slate backing so bright (e.g. white) pages never wash out the keys
        fx.layer?.backgroundColor = NSColor(calibratedRed: 0.08, green: 0.09, blue: 0.12, alpha: 0.92).cgColor
        fx.layer?.cornerRadius = 16
        fx.layer?.masksToBounds = true
        fx.layer?.borderWidth = 1
        fx.layer?.borderColor = NSColor.white.withAlphaComponent(0.14).cgColor
        fx.autoresizingMask = [.width, .height]
        p.contentView = fx

        let pad: CGFloat = 12, gap: CGFloat = 5, grabH: CGFloat = 12
        let grab = GrabBarView(frame: NSRect(x: 0, y: H - grabH - 2, width: W, height: grabH))
        fx.addSubview(grab)

        let top = H - grabH - 2
        let bottom = legendH + 4
        let rowH = (top - bottom - gap * 4) / 5

        typealias K = (String, String?, KeyCapView.Kind, CGKeyCode, Bool, CGFloat)
        func ch(_ s: String, _ sh: String?, _ code: CGKeyCode, letter: Bool = false, w: CGFloat = 1) -> K { (s, sh, .normal, code, letter, w) }
        func sp(_ s: String, _ code: CGKeyCode, w: CGFloat = 1.5) -> K { (s, nil, .special, code, false, w) }
        func ac(_ s: String, w: CGFloat = 1.5) -> K { (s, nil, .accent, 0, false, w) }

        let rows: [[K]] = [
            [ sp("esc", 53, w: 1.3), ch("`", "~", 50), ch("1", "!", 18), ch("2", "@", 19), ch("3", "#", 20), ch("4", "$", 21),
              ch("5", "%", 23), ch("6", "^", 22), ch("7", "&", 26), ch("8", "*", 28), ch("9", "(", 25), ch("0", ")", 29),
              ch("-", "_", 27), ch("=", "+", 24), sp("⌫ delete", 51, w: 2.0) ],
            [ sp("tab ⇥", 48, w: 1.5), ch("q", nil, 12, letter: true), ch("w", nil, 13, letter: true), ch("e", nil, 14, letter: true),
              ch("r", nil, 15, letter: true), ch("t", nil, 17, letter: true), ch("y", nil, 16, letter: true), ch("u", nil, 32, letter: true),
              ch("i", nil, 34, letter: true), ch("o", nil, 31, letter: true), ch("p", nil, 35, letter: true),
              ch("[", "{", 33), ch("]", "}", 30), ch("\\", "|", 42) ],
            [ ac("🌐", w: 1.5), ch("a", nil, 0, letter: true), ch("s", nil, 1, letter: true), ch("d", nil, 2, letter: true),
              ch("f", nil, 3, letter: true), ch("g", nil, 5, letter: true), ch("h", nil, 4, letter: true), ch("j", nil, 38, letter: true),
              ch("k", nil, 40, letter: true), ch("l", nil, 37, letter: true), ch(";", ":", 41), ch("'", "\"", 39), sp("⏎ return", 36, w: 2.2) ],
            [ ac("⇧ shift", w: 2.2), ch("z", nil, 6, letter: true), ch("x", nil, 7, letter: true), ch("c", nil, 8, letter: true),
              ch("v", nil, 9, letter: true), ch("b", nil, 11, letter: true), ch("n", nil, 45, letter: true), ch("m", nil, 46, letter: true),
              ch(",", "<", 43), ch(".", ">", 47), ch("/", "?", 44), sp("↑", 126, w: 1.2) ],
            [ ac("⌘ cmd", w: 1.6), ("space", nil, .normal, 49, false, 7.4), sp("←", 123, w: 1.2), sp("↓", 125, w: 1.2),
              sp("→", 124, w: 1.2), ("✕ close", nil, .close, 0, false, 1.7) ],
        ]

        keyboardKeys = []
        keyboardRows = []
        for (ri, row) in rows.enumerated() {
            let total = row.reduce(CGFloat(0)) { $0 + $1.5 }
            let unit = (W - pad * 2 - gap * CGFloat(row.count - 1)) / total
            var x = pad
            let y = top - CGFloat(ri + 1) * rowH - CGFloat(ri) * gap
            for k in row {
                let w = unit * k.5
                let cap = KeyCapView(label: k.0, shifted: k.1, kind: k.2, code: k.3, letter: k.4) { [weak self] cap in self?.keyTapped(cap) }
                cap.onActivate = { [weak self] cap in self?.syncSelection(to: cap) }
                cap.frame = NSRect(x: x, y: y, width: w, height: rowH)
                fx.addSubview(cap)
                keyboardKeys.append(cap)
                if keyboardRows.count <= ri { keyboardRows.append([]) }
                keyboardRows[ri].append(cap)
                switch k.0 {
                case "⇧ shift": shiftKey = cap
                case "⌘ cmd": cmdKey = cap
                case "🌐": langKey = cap
                default: break
                }
                x += w + gap
            }
        }
        // focus ring that glides over the keys
        let ring = FocusRingView(frame: .zero)
        ring.isHidden = true
        fx.addSubview(ring)
        focusRing = ring
        // controller shortcut legend at the bottom
        let legend = LegendView(frame: NSRect(x: 0, y: 0, width: W, height: legendH))
        fx.addSubview(legend)

        keyboardPanel = p

        // remember when the user drags the panel manually
        NotificationCenter.default.addObserver(forName: NSWindow.didMoveNotification, object: p, queue: .main) { [weak self] _ in
            guard let self = self else { return }
            if !self.kbProgrammaticMove { self.kbUserMoved = true }
        }
    }

    // MARK: Key handling

    func keyTapped(_ cap: KeyCapView) {
        switch cap.baseLabel {
        case "✕ close":
            hideBuiltinKeyboard(reason: "close key")
        case "⇧ shift":
            kbShift.toggle(); refreshModifierKeys(); log("keyboard: shift \(kbShift ? "on" : "off")")
        case "⌘ cmd":
            kbCmd.toggle(); refreshModifierKeys(); log("keyboard: cmd \(kbCmd ? "on" : "off")")
        case "🌐":
            toggleInputLanguage(cap)
        default:
            sendKey(cap.keyCode, label: cap.displayLabel); consumeOneShotModifiers()
        }
    }

    func consumeOneShotModifiers() {
        if kbShift { kbShift = false }
        if kbCmd { kbCmd = false }
        refreshModifierKeys()
    }

    func refreshModifierKeys() {
        shiftKey?.latched = kbShift
        cmdKey?.latched = kbCmd
        for k in keyboardKeys { k.shifted = kbShift }
    }

    func sendKey(_ code: CGKeyCode, label: String) {
        guard AXIsProcessTrusted() else { log("keyboard: key '\(label)' ignored, accessibility not trusted"); return }
        var flags: CGEventFlags = []
        if kbShift { flags.insert(.maskShift) }
        if kbCmd { flags.insert(.maskCommand) }
        let src = CGEventSource(stateID: .hidSystemState)
        let down = CGEvent(keyboardEventSource: src, virtualKey: code, keyDown: true)
        let up = CGEvent(keyboardEventSource: src, virtualKey: code, keyDown: false)
        down?.flags = flags
        up?.flags = flags
        down?.post(tap: .cghidEventTap)
        usleep(8_000)
        up?.post(tap: .cghidEventTap)
        log("keyboard: key '\(label)' code=\(code) flags=\(flags.rawValue) front=\(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-")")
    }

    func inputSourceID(_ s: TISInputSource) -> String {
        guard let p = TISGetInputSourceProperty(s, kTISPropertyInputSourceID) else { return "?" }
        return Unmanaged<CFString>.fromOpaque(p).takeUnretainedValue() as String
    }

    func toggleInputLanguage(_ cap: KeyCapView) {
        // cycle through the enabled, selectable keyboard input sources (e.g. ABC ⇄ Pinyin)
        let filter: [String: Any] = [
            kTISPropertyInputSourceCategory as String: kTISCategoryKeyboardInputSource as Any,
            kTISPropertyInputSourceIsSelectCapable as String: true,
            kTISPropertyInputSourceIsEnabled as String: true,
        ]
        var switched = false
        if let arr = TISCreateInputSourceList(filter as CFDictionary, false)?.takeRetainedValue() as? [TISInputSource], arr.count > 1,
           let cur = TISCopyCurrentKeyboardInputSource()?.takeRetainedValue() {
            let curID = inputSourceID(cur)
            let idx = arr.firstIndex { inputSourceID($0) == curID } ?? -1
            let next = arr[(idx + 1) % arr.count]
            let r = TISSelectInputSource(next)
            switched = (r == noErr)
            log("keyboard: input source \(curID) -> \(inputSourceID(next)) result=\(r)")
        }
        if !switched {
            // only one input source, or switching failed: send Ctrl+Space (the default "Select next input source" shortcut)
            let src = CGEventSource(stateID: .hidSystemState)
            let dd = CGEvent(keyboardEventSource: src, virtualKey: 49, keyDown: true)
            let uu = CGEvent(keyboardEventSource: src, virtualKey: 49, keyDown: false)
            dd?.flags = .maskControl; uu?.flags = .maskControl
            dd?.post(tap: .cghidEventTap); uu?.post(tap: .cghidEventTap)
            log("keyboard: input source fallback Ctrl+Space")
        }
        cap.flash = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.18) { cap.flash = false }
    }

    // MARK: Show / hide / placement

    func showBuiltinKeyboard(source: String) {
        buildKeyboardIfNeeded()
        guard let p = keyboardPanel else { return }
        kbAnimToken += 1
        kbShift = false; kbCmd = false; refreshModifierKeys()
        let anchor = captureInputAnchor()
        positionBuiltinKeyboard(anchor: anchor)
        // focus: remember the last selected key; the first open starts on G
        if !kbHasSelection { kbSelRow = 2; kbSelCol = 5; kbHasSelection = true }
        selectKey(row: kbSelRow, col: kbSelCol, animated: false)
        resetNavState()
        releaseButtons()
        kbMouseGuard = false

        let target = p.frame
        var start = target
        start.origin.y += (target.midY > (NSScreen.main?.frame.midY ?? 0)) ? 14 : -14   // slide in from the nearest edge
        kbProgrammaticMove = true
        p.setFrame(start, display: false)
        p.alphaValue = 0
        p.orderFrontRegardless()
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.12
            ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
            p.animator().alphaValue = 1
            p.animator().setFrame(target, display: true)
        }, completionHandler: { [weak self] in self?.kbProgrammaticMove = false })
        kbUserMoved = false
        log("builtin keyboard: shown (\(source)) frame=\(Int(target.minX)),\(Int(target.minY)) \(Int(target.width))x\(Int(target.height)) key=\(p.isKeyWindow) focus=\(keyboardRows[kbSelRow][kbSelCol].baseLabel) controller-nav=on")
    }

    func hideBuiltinKeyboard(reason: String) {
        guard let p = keyboardPanel, p.isVisible else { return }
        kbAnimToken += 1
        let token = kbAnimToken
        kbShift = false; kbCmd = false
        kbMouseGuard = true
        kbMouseGuardUntil = CACurrentMediaTime() + 0.15
        let shown = p.frame
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.09
            ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
            p.animator().alphaValue = 0
        }, completionHandler: { [weak self] in
            guard let self = self, self.kbAnimToken == token else { return }
            p.orderOut(nil)
            p.alphaValue = 1
            self.kbProgrammaticMove = true
            p.setFrame(shown, display: false)
            self.kbProgrammaticMove = false
        })
        log("builtin keyboard: hidden (\(reason)); mouse mode resumes")
    }

    func syncSelection(to cap: KeyCapView) {
        for (r, row) in keyboardRows.enumerated() {
            if let c = row.firstIndex(where: { $0 === cap }) { selectKey(row: r, col: c, animated: true); return }
        }
    }

    var builtinKeyboardVisible: Bool { keyboardPanel?.isVisible ?? false }

    /// Bottom-center / top-center origins on a screen, ~10 pt from the Dock / menu bar.
    func keyboardEdgeOrigins(on screen: NSScreen, size kb: CGSize) -> (x: CGFloat, bottom: CGFloat, top: CGFloat) {
        let vf = screen.visibleFrame
        return ((vf.midX - kb.width / 2).rounded(), vf.minY + 10, vf.maxY - kb.height - 10)
    }

    func positionBuiltinKeyboard(anchor: InputAnchor) {
        guard let p = keyboardPanel else { return }
        let kb = p.frame.size
        // Pick the screen that contains the focused field / pointer (AX coordinates -> Cocoa coordinates, flipped on the primary screen height)
        let primaryH = NSScreen.screens.first?.frame.height ?? 0
        var screen = NSScreen.main ?? NSScreen.screens[0]
        var anchorCocoa: CGRect? = nil
        if let r = anchor.rect {
            let c = CGRect(x: r.minX, y: primaryH - r.maxY, width: r.width, height: r.height)
            anchorCocoa = c
            let mid = CGPoint(x: c.midX, y: c.midY)
            if let s = NSScreen.screens.first(where: { $0.frame.contains(mid) }) { screen = s }
        }
        let e = keyboardEdgeOrigins(on: screen, size: kb)
        let bottomRect = CGRect(x: e.x, y: e.bottom, width: kb.width, height: kb.height)
        let topRect = CGRect(x: e.x, y: e.top, width: kb.width, height: kb.height)

        // Prefer the edge with no overlap with the focused input frame (or the pointer);
        // if both overlap or neither does, pick the edge farthest from the input's center.
        var placeTop = false
        if let c = anchorCocoa {
            let pad: CGFloat = 8
            let hitsBottom = bottomRect.insetBy(dx: -pad, dy: -pad).intersects(c)
            let hitsTop = topRect.insetBy(dx: -pad, dy: -pad).intersects(c)
            if hitsBottom != hitsTop {
                placeTop = hitsBottom
            } else {
                placeTop = abs(c.midY - topRect.midY) > abs(c.midY - bottomRect.midY)
            }
        }
        kbAtTop = placeTop
        kbProgrammaticMove = true
        p.setFrameOrigin(NSPoint(x: e.x, y: placeTop ? e.top : e.bottom))
        kbProgrammaticMove = false
        let a = anchorCocoa.map { "\(Int($0.minX)),\(Int($0.minY)) \(Int($0.width))x\(Int($0.height))" } ?? "-"
        log("builtin keyboard position: \(anchor.source) cocoaRect=\(a) -> \(placeTop ? "top" : "bottom")-center origin=\(Int(e.x)),\(Int(placeTop ? e.top : e.bottom))")
    }

    /// R3: smoothly glide the panel between bottom-center and top-center (~140 ms ease-out).
    func flipKeyboardPosition() {
        guard let p = keyboardPanel, p.isVisible else { return }
        let kb = p.frame.size
        let center = CGPoint(x: p.frame.midX, y: p.frame.midY)
        let screen = NSScreen.screens.first(where: { $0.frame.contains(center) }) ?? NSScreen.main ?? NSScreen.screens[0]
        // derive the current edge from the actual position (the panel may have been dragged)
        kbAtTop = center.y > screen.frame.midY
        kbAtTop.toggle()
        let e = keyboardEdgeOrigins(on: screen, size: kb)
        var target = p.frame
        target.origin = NSPoint(x: e.x, y: kbAtTop ? e.top : e.bottom)
        kbProgrammaticMove = true
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.14
            ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
            p.animator().setFrame(target, display: true)
        }, completionHandler: { [weak self] in self?.kbProgrammaticMove = false })
        log("builtin keyboard: R3 flip -> \(kbAtTop ? "top" : "bottom")-center")
    }
}
