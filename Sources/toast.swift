import Cocoa
import QuartzCore

// MARK: - Dynamic Island 模式提示（不抢焦点、点击穿透）

enum IslandToastKind {
    case mouseOn
    case gamepad
    case voice
    case app(String)
    /// Persistent safety warning (Accessibility lost, PC lost its controller, emergency mouse on):
    /// amber, stays until cleared.
    case alert(String)
    /// Short informational / failure notice (Edge Relay, Dictation): blue, held a bit longer.
    case notice(String)
    /// Local dictation (the same speech pipeline as remote dictation): listening with the live
    /// two-line caption, processing, done, error. Updated in place (no re-fade) while it is up.
    case voiceStatus(VoiceIslandSpec)
}

final class DynamicIslandPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

final class DynamicIslandToastView: NSView {
    var kind: IslandToastKind = .mouseOn { didSet { needsDisplay = true } }
    var scale: CGFloat = 1

    override var isOpaque: Bool { false }

    override func draw(_ dirtyRect: NSRect) {
        let pill = bounds.insetBy(dx: 18 * scale, dy: 16 * scale)
        let radius = pill.height / 2
        let path = NSBezierPath(roundedRect: pill, xRadius: radius, yRadius: radius)
        NSColor(calibratedRed: 14 / 255, green: 17 / 255, blue: 23 / 255, alpha: 0.92).setFill()
        path.fill()

        let accent: NSColor
        let title: String
        let symbol: String
        switch kind {
        case .mouseOn:
            accent = NSColor(calibratedRed: 96 / 255, green: 165 / 255, blue: 250 / 255, alpha: 1)
            title = "Mouse Mode"
            symbol = "computermouse.fill"
        case .gamepad:
            accent = NSColor(calibratedRed: 52 / 255, green: 211 / 255, blue: 153 / 255, alpha: 1)
            title = "Gamepad Mode"
            symbol = "gamecontroller.fill"
        case .voice:
            accent = NSColor(calibratedRed: 96 / 255, green: 165 / 255, blue: 250 / 255, alpha: 1)
            title = "Voice Typing"
            symbol = "mic.fill"
        case .app(let name):
            accent = NSColor(calibratedRed: 96 / 255, green: 165 / 255, blue: 250 / 255, alpha: 1)
            title = name
            symbol = "app.fill"
        case .alert(let text):
            accent = NSColor(calibratedRed: 251 / 255, green: 191 / 255, blue: 36 / 255, alpha: 1)
            title = text
            symbol = "exclamationmark.triangle.fill"
        case .notice(let text):
            accent = NSColor(calibratedRed: 96 / 255, green: 165 / 255, blue: 250 / 255, alpha: 1)
            title = text
            symbol = "info.circle.fill"
        case .voiceStatus(let spec):
            title = spec.title
            switch spec.style {
            case .listening:
                accent = NSColor(calibratedRed: 96 / 255, green: 165 / 255, blue: 250 / 255, alpha: 1)
                symbol = "mic.fill"
            case .processing:
                accent = NSColor(calibratedRed: 148 / 255, green: 163 / 255, blue: 184 / 255, alpha: 1)
                symbol = "waveform"
            case .done:
                accent = NSColor(calibratedRed: 52 / 255, green: 211 / 255, blue: 153 / 255, alpha: 1)
                symbol = "checkmark"
            case .error:
                accent = NSColor(calibratedRed: 251 / 255, green: 191 / 255, blue: 36 / 255, alpha: 1)
                symbol = "exclamationmark.triangle.fill"
            }
        }

        let badgeSize = max(22, pill.height * 0.62)
        let badge = NSRect(
            x: pill.minX + 10 * scale,
            y: pill.midY - badgeSize / 2,
            width: badgeSize,
            height: badgeSize
        )
        accent.withAlphaComponent(0.20).setFill()
        NSBezierPath(ovalIn: badge).fill()

        if let image = tintedSymbol(symbol, color: accent, pointSize: 12 * scale) {
            let icon = NSRect(
                x: badge.midX - image.size.width / 2,
                y: badge.midY - image.size.height / 2,
                width: image.size.width,
                height: image.size.height
            )
            image.draw(in: icon)
        }

        let font = NSFont.systemFont(ofSize: max(15, 17 * scale), weight: .medium)
        let attrs: [NSAttributedString.Key: Any] = [
            .font: font,
            .foregroundColor: NSColor(calibratedWhite: 0.98, alpha: 1),
        ]
        if case .voiceStatus(let spec) = kind, let caption = spec.caption {
            // Live caption: the latest words, at most two lines (older words scroll out as "…").
            let dim = spec.style == .processing
            let capAttrs: [NSAttributedString.Key: Any] = [
                .font: font,
                .foregroundColor: NSColor(calibratedWhite: 0.98, alpha: dim ? 0.62 : 1),
            ]
            let box = NSRect(x: badge.maxX + 12 * scale, y: pill.minY + 8 * scale,
                             width: max(40, pill.maxX - 30 * scale - (badge.maxX + 12 * scale)),
                             height: max(20, pill.height - 16 * scale))
            let lineH = ceil(font.ascender - font.descender + font.leading)
            let shown = Self.captionTail(caption, attrs: capAttrs, width: box.width, maxHeight: lineH * 2)
            let text = NSAttributedString(string: shown, attributes: capAttrs)
            let h = ceil(text.boundingRect(with: NSSize(width: box.width, height: .greatestFiniteMagnitude),
                                           options: [.usesLineFragmentOrigin, .usesFontLeading], context: nil).height)
            text.draw(with: NSRect(x: box.minX, y: pill.midY - h / 2, width: box.width, height: h),
                      options: [.usesLineFragmentOrigin, .usesFontLeading], context: nil)
        } else {
            let text = NSAttributedString(string: title, attributes: attrs)
            let textSize = text.size()
            let textOrigin = NSPoint(
                x: badge.maxX + 12 * scale,
                y: pill.midY - textSize.height / 2
            )
            text.draw(at: textOrigin)
        }

        if case .mouseOn = kind {
            let tagFont = NSFont.systemFont(ofSize: max(10, 11 * scale), weight: .medium)
            let tagText = NSAttributedString(string: "ON", attributes: [
                .font: tagFont,
                .foregroundColor: NSColor(calibratedWhite: 0.98, alpha: 1),
            ])
            let tagW = 28 * scale
            let tagH = 18 * scale
            let tag = NSRect(x: pill.maxX - 16 * scale - tagW, y: pill.midY - tagH / 2, width: tagW, height: tagH)
            accent.withAlphaComponent(0.22).setFill()
            NSBezierPath(roundedRect: tag, xRadius: tagH / 2, yRadius: tagH / 2).fill()
            let tagSize = tagText.size()
            tagText.draw(at: NSPoint(x: tag.midX - tagSize.width / 2, y: tag.midY - tagSize.height / 2))
        } else {
            let dot = max(6, 7 * scale)
            let dotRect = NSRect(x: pill.maxX - 16 * scale - dot, y: pill.midY - dot / 2, width: dot, height: dot)
            accent.setFill()
            NSBezierPath(ovalIn: dotRect).fill()
        }
    }

    func tintedSymbol(_ name: String, color: NSColor, pointSize: CGFloat) -> NSImage? {
        let config = NSImage.SymbolConfiguration(pointSize: pointSize, weight: .semibold)
        guard let base = NSImage(systemSymbolName: name, accessibilityDescription: nil)?
            .withSymbolConfiguration(config) else { return nil }
        let size = base.size
        let image = NSImage(size: size, flipped: false) { rect in
            base.draw(in: rect)
            color.set()
            rect.fill(using: .sourceAtop)
            return true
        }
        image.isTemplate = false
        return image
    }

    /// The tail of `text` that fits `maxHeight` when wrapped to `width` ("…" + the latest words).
    static func captionTail(_ text: String, attrs: [NSAttributedString.Key: Any], width: CGFloat, maxHeight: CGFloat) -> String {
        func fits(_ s: String) -> Bool {
            let r = NSAttributedString(string: s, attributes: attrs)
                .boundingRect(with: NSSize(width: width, height: .greatestFiniteMagnitude), options: [.usesLineFragmentOrigin, .usesFontLeading], context: nil)
            return ceil(r.height) <= maxHeight + 0.5
        }
        if fits(text) { return text }
        let chars = Array(text)
        var lo = 1, hi = chars.count
        while lo < hi {
            let mid = (lo + hi + 1) / 2
            if fits("…" + String(chars.suffix(mid))) { lo = mid } else { hi = mid - 1 }
        }
        return "…" + String(chars.suffix(lo)).trimmingCharacters(in: .whitespaces)
    }

    /// Unscaled pill width for a title: badge + gaps + text + end dot, at least the classic 286.
    static func pillWidth(forTitle title: String) -> CGFloat {
        let font = NSFont.systemFont(ofSize: 17, weight: .medium)
        let w = NSAttributedString(string: title, attributes: [.font: font]).size().width
        return max(286, ceil(w) + 110)
    }
}

final class DynamicIslandToast {
    static let shared = DynamicIslandToast()

    private var panel: DynamicIslandPanel?
    private var view: DynamicIslandToastView?
    private var animTimer: Timer?
    private var holdWork: DispatchWorkItem?
    private var phaseStart: CFTimeInterval = 0
    private var phase: Phase = .idle
    private var restFrame = NSRect.zero
    private let fadeIn: CFTimeInterval = 0.20
    private let hold: TimeInterval = 1.5
    private let noticeHold: TimeInterval = 3.5
    private var currentHold: TimeInterval = 1.5
    private let fadeOut: CFTimeInterval = 0.25

    private enum Phase { case idle, fadeIn, hold, fadeOut }

    /// The persistent alert, if one is up. Normal toasts still show (briefly) over it; when their
    /// hold ends the alert comes back instead of fading out. Only clearPersistentAlert() hides it.
    private var persistentKind: IslandToastKind?
    /// The kind on screen right now is the persistent alert (no auto-dismiss).
    private var showingPersistent = false
    private var screenObserver: NSObjectProtocol?

    private init() {
        // TV resolution / display changes: re-centre a persistent alert on the new main screen.
        screenObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main
        ) { [weak self] _ in
            guard let self, self.showingPersistent, let kind = self.persistentKind else { return }
            self.present(kind, persistent: true)
        }
    }

    func showMode(mouseOn: Bool) {
        show(mouseOn ? .mouseOn : .gamepad)
    }

    func showVoice() {
        show(.voice)
    }

    func showApp(_ name: String) {
        show(.app(name))
    }

    /// Local dictation pill (VoiceIslandHud). While a voice pill is up it is updated in place: the
    /// caption changing ~7 times a second never blinks; each update renews its hold (listening: 35 s,
    /// renewed by the 5 s keepalive). Off with the HUD setting, like the PC's voice pill.
    func showVoiceStatus(_ spec: VoiceIslandSpec) {
        guard enabled else { return }
        onMain { [weak self] in
            guard let self else { return }
            if let panel = self.panel, panel.isVisible, !self.showingPersistent,
               self.phase == .fadeIn || self.phase == .hold,
               case .voiceStatus? = self.view?.kind {
                self.updateInPlace(.voiceStatus(spec), holdFor: spec.hold)
            } else {
                self.present(.voiceStatus(spec), persistent: false)
            }
        }
    }

    /// HUD on / off (console › Feedback). Schema key "hud.enabled", default on.
    var enabled: Bool {
        get { UserDefaults.standard.object(forKey: SettingsSchema.hud) as? Bool ?? true }
        set { UserDefaults.standard.set(newValue, forKey: SettingsSchema.hud) }
    }

    private func show(_ kind: IslandToastKind) {
        guard enabled else { return }
        onMain { [weak self] in
            self?.present(kind, persistent: false)
        }
    }

    /// Brief notice (3.5 s), never activating, never blocking. Shown even with the HUD setting off:
    /// these report failures the user must see (relay not confirmed, Dictation did not start, ...).
    func showNotice(_ text: String) {
        onMain { [weak self] in
            self?.present(.notice(text), persistent: false)
        }
    }

    /// The text of the persistent alert, if one is set.
    var persistentAlertText: String? {
        if case .alert(let t)? = persistentKind { return t }
        return nil
    }

    /// Clears the persistent alert only if it is `text` (another owner's alert stays).
    func clearPersistentAlert(ifText text: String) {
        onMain { [weak self] in
            guard let self, case .alert(let current)? = self.persistentKind, current == text else { return }
            self.clearPersistentAlert()
        }
    }

    /// Safety alert that stays until clearPersistentAlert(). Shown even when the HUD setting is off:
    /// it is the only couch-visible sign that the cursor stopped working. Idempotent for the same text.
    func showPersistentAlert(_ text: String) {
        onMain { [weak self] in
            guard let self else { return }
            if self.showingPersistent, case .alert(let current)? = self.persistentKind, current == text,
               self.phase == .hold || self.phase == .fadeIn { return }
            self.persistentKind = .alert(text)
            self.present(.alert(text), persistent: true)
        }
    }

    /// Removes the persistent alert (fades it out if it is on screen). A normal toast that is
    /// showing right now finishes as usual.
    func clearPersistentAlert() {
        onMain { [weak self] in
            guard let self, self.persistentKind != nil else { return }
            self.persistentKind = nil
            if self.showingPersistent {
                self.showingPersistent = false
                self.holdWork?.cancel()
                if self.phase != .idle {
                    self.phase = .fadeOut
                    self.phaseStart = CACurrentMediaTime()
                    self.startTimer()
                }
            }
        }
    }

    var hasPersistentAlert: Bool { persistentKind != nil }

    private func onMain(_ work: @escaping () -> Void) {
        if Thread.isMainThread { work() } else { DispatchQueue.main.async { work() } }
    }

    private static func scale(of screen: NSScreen) -> CGFloat {
        max(1.0, max(screen.frame.width / 1920.0, screen.frame.height / 1080.0))
    }

    /// Resting frame of the pill for `kind` (top center of the screen).
    private func frame(for kind: IslandToastKind, on screen: NSScreen, scale: CGFloat) -> NSRect {
        let titleWidth: CGFloat
        var pillH = 50 * scale
        if case .app(let name) = kind {
            titleWidth = max(286, 120 + CGFloat(name.count) * 11)
        } else if case .alert(let text) = kind {
            titleWidth = DynamicIslandToastView.pillWidth(forTitle: text)
        } else if case .notice(let text) = kind {
            titleWidth = DynamicIslandToastView.pillWidth(forTitle: text)
        } else if case .voiceStatus(let spec) = kind {
            if spec.caption != nil {
                titleWidth = 760   // two-line caption: a wide, calm island
                pillH = 84 * scale
            } else {
                titleWidth = DynamicIslandToastView.pillWidth(forTitle: spec.title)
            }
        } else {
            titleWidth = 286
        }
        let pillW = min(titleWidth * scale, max(286, screen.frame.width - 80))
        let padX = 18 * scale
        let padY = 16 * scale
        let width = pillW + padX * 2
        let height = pillH + padY * 2
        let top = screen.visibleFrame.maxY
        let x = screen.frame.midX - width / 2
        // Same top edge for every pill: a taller caption grows downwards.
        let y = top - 30 * scale - 50 * scale - padY - (pillH - 50 * scale)
        return NSRect(x: x, y: y, width: width, height: height)
    }

    /// A voice pill is up: new content, same pill (no fade), hold renewed.
    private func updateInPlace(_ kind: IslandToastKind, holdFor seconds: TimeInterval) {
        guard let panel, let view, let screen = NSScreen.main ?? NSScreen.screens.first else {
            present(kind, persistent: false)
            return
        }
        currentHold = seconds
        view.kind = kind
        view.needsDisplay = true
        restFrame = frame(for: kind, on: screen, scale: view.scale)
        if phase == .hold {
            panel.setFrame(restFrame, display: true)
            holdWork?.cancel()
            scheduleHold()
        }
        // fadeIn: step() animates towards the new restFrame and schedules the hold when it is in.
    }

    private func scheduleHold() {
        let work = DispatchWorkItem { [weak self] in
            guard let self else { return }
            if let alert = self.persistentKind {
                // A normal toast covered the alert: bring the alert back instead of fading.
                self.present(alert, persistent: true)
                return
            }
            self.phase = .fadeOut
            self.phaseStart = CACurrentMediaTime()
            self.startTimer()
        }
        holdWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + currentHold, execute: work)
    }

    private func present(_ kind: IslandToastKind, persistent: Bool) {
        holdWork?.cancel()
        animTimer?.invalidate()
        showingPersistent = persistent
        if case .notice = kind {
            currentHold = noticeHold
        } else if case .voiceStatus(let spec) = kind {
            currentHold = spec.hold
        } else {
            currentHold = hold
        }

        let screen = NSScreen.main ?? NSScreen.screens.first
        guard let screen else { return }
        let scale = Self.scale(of: screen)
        restFrame = frame(for: kind, on: screen, scale: scale)

        let panel = ensurePanel()
        view?.scale = scale
        view?.kind = kind
        view?.needsDisplay = true
        panel.setFrame(restFrame.offsetBy(dx: 0, dy: 12 * scale), display: true)
        panel.alphaValue = 0
        panel.orderFrontRegardless()

        phase = .fadeIn
        phaseStart = CACurrentMediaTime()
        startTimer()
    }

    private func ensurePanel() -> DynamicIslandPanel {
        if let panel { return panel }
        let panel = DynamicIslandPanel(
            contentRect: NSRect(x: 0, y: 0, width: 320, height: 82),
            styleMask: [.nonactivatingPanel, .borderless],
            backing: .buffered,
            defer: false
        )
        panel.isFloatingPanel = true
        panel.level = .screenSaver
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.hidesOnDeactivate = false
        panel.becomesKeyOnlyIfNeeded = true
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.ignoresMouseEvents = true
        panel.isReleasedWhenClosed = false
        panel.animationBehavior = .none
        panel.appearance = NSAppearance(named: .darkAqua)

        let view = DynamicIslandToastView(frame: panel.contentView?.bounds ?? .zero)
        view.autoresizingMask = [.width, .height]
        panel.contentView = view
        self.panel = panel
        self.view = view
        return panel
    }

    private func startTimer() {
        animTimer?.invalidate()
        let timer = Timer(timeInterval: 1.0 / 60.0, repeats: true) { [weak self] _ in
            self?.step()
        }
        RunLoop.main.add(timer, forMode: .common)
        animTimer = timer
    }

    private func step() {
        guard let panel else { return }
        let now = CACurrentMediaTime()
        let scale = view?.scale ?? 1
        switch phase {
        case .fadeIn:
            let t = min(1, (now - phaseStart) / fadeIn)
            let e = 1 - pow(1 - t, 3)
            panel.alphaValue = CGFloat(e)
            panel.setFrame(restFrame.offsetBy(dx: 0, dy: 12 * scale * CGFloat(1 - e)), display: true)
            if t >= 1 {
                phase = .hold
                panel.alphaValue = 1
                panel.setFrame(restFrame, display: true)
                if showingPersistent {
                    // Persistent alert: no auto-dismiss and no 60 Hz timer while it just sits there.
                    animTimer?.invalidate()
                    animTimer = nil
                    return
                }
                // Nothing animates while it is held (a listening pill can be up for minutes): no
                // 60 Hz timer; the hold's end (scheduleHold) starts it again for the fade-out.
                animTimer?.invalidate()
                animTimer = nil
                scheduleHold()
            }
        case .hold:
            panel.alphaValue = 1
            panel.setFrame(restFrame, display: true)
        case .fadeOut:
            let t = min(1, (now - phaseStart) / fadeOut)
            let e = t * t * t
            panel.alphaValue = CGFloat(1 - e)
            panel.setFrame(restFrame.offsetBy(dx: 0, dy: 8 * scale * CGFloat(e)), display: true)
            if t >= 1 {
                animTimer?.invalidate()
                animTimer = nil
                phase = .idle
                panel.orderOut(nil)
            }
        case .idle:
            animTimer?.invalidate()
            animTimer = nil
        }
    }
}
