import Cocoa
import QuartzCore

// MARK: - Dynamic Island 模式提示（不抢焦点、点击穿透）

enum IslandToastKind {
    case mouseOn
    case gamepad
    case voice
    case app(String)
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
        let text = NSAttributedString(string: title, attributes: attrs)
        let textSize = text.size()
        let textOrigin = NSPoint(
            x: badge.maxX + 12 * scale,
            y: pill.midY - textSize.height / 2
        )
        text.draw(at: textOrigin)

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
    private let fadeOut: CFTimeInterval = 0.25

    private enum Phase { case idle, fadeIn, hold, fadeOut }

    func showMode(mouseOn: Bool) {
        show(mouseOn ? .mouseOn : .gamepad)
    }

    func showVoice() {
        show(.voice)
    }

    func showApp(_ name: String) {
        show(.app(name))
    }

    /// HUD on / off (console › Feedback). Schema key "hud.enabled", default on.
    var enabled: Bool {
        get { UserDefaults.standard.object(forKey: SettingsSchema.hud) as? Bool ?? true }
        set { UserDefaults.standard.set(newValue, forKey: SettingsSchema.hud) }
    }

    private func show(_ kind: IslandToastKind) {
        guard enabled else { return }
        let present: () -> Void = { [weak self] in
            self?.present(kind)
        }
        if Thread.isMainThread { present() } else { DispatchQueue.main.async { present() } }
    }

    private func present(_ kind: IslandToastKind) {
        holdWork?.cancel()
        animTimer?.invalidate()

        let screen = NSScreen.main ?? NSScreen.screens.first
        guard let screen else { return }
        let scale = max(1.0, max(screen.frame.width / 1920.0, screen.frame.height / 1080.0))
        let titleWidth: CGFloat
        if case .app(let name) = kind {
            titleWidth = max(286, 120 + CGFloat(name.count) * 11)
        } else {
            titleWidth = 286
        }
        let pillW = titleWidth * scale
        let pillH = 50 * scale
        let padX = 18 * scale
        let padY = 16 * scale
        let width = pillW + padX * 2
        let height = pillH + padY * 2
        let top = screen.visibleFrame.maxY
        let x = screen.frame.midX - width / 2
        let y = top - 30 * scale - pillH - padY
        restFrame = NSRect(x: x, y: y, width: width, height: height)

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
                let work = DispatchWorkItem { [weak self] in
                    guard let self else { return }
                    self.phase = .fadeOut
                    self.phaseStart = CACurrentMediaTime()
                }
                holdWork = work
                DispatchQueue.main.asyncAfter(deadline: .now() + hold, execute: work)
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
