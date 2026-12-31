import Cocoa
import ApplicationServices

// MARK: - Off-main-thread work
//
// The 144 Hz loop runs on the main queue, so nothing there may block. Two serial queues:
//   - keyInjectionQueue: every synthetic key stroke (they need usleep gaps between modifier /
//     key events) and the Dictation start/stop flows (AX menu presses with timeouts). Serial, so
//     key strokes keep their order.
//   - ContextProbe: periodic AltTab-panel / fullscreen-video / DictationIM-window detection
//     (CGWindowList + AX queries with timeouts). Main only reads the cached snapshot.

let keyInjectionQueue = DispatchQueue(label: "gamepadmousebar.keys", qos: .userInteractive)

/// AX work that used to run on the main thread (keyboard input anchor, Fn shortcut unminimize /
/// raise). Serial, so an Fn launch's AX steps keep their order.
let axWorkQueue = DispatchQueue(label: "gamepadmousebar.ax", qos: .userInitiated)

enum AXTimeouts {
    /// Seconds an AX message may wait for an unresponsive app (the system default is ~6 s).
    static let messaging: Float = 0.25

    /// Setting the timeout on the system-wide element sets the default for every AX element this
    /// process creates afterwards (per-element calls below stay as belt and braces). Call once at
    /// launch, before any AX work.
    static func installProcessDefault() {
        let status = AXUIElementSetMessagingTimeout(AXUIElementCreateSystemWide(), messaging)
        log("accessibility: AX messaging timeout \(messaging) s (status \(status.rawValue))")
    }
}

/// Posts one key stroke with real modifier flagsChanged events. Blocks for ~10-20 ms, so call it
/// on keyInjectionQueue (AppDelegate.sendKeyCode does that).
func postKeyStrokeSync(_ code: CGKeyCode, flags: CGEventFlags = []) {
    let src = CGEventSource(stateID: .hidSystemState)
    let mods: [(CGEventFlags, CGKeyCode)] = [(.maskControl, 59), (.maskAlternate, 58), (.maskShift, 56), (.maskCommand, 55)]
    let wanted = mods.filter { flags.contains($0.0) }
    var held: CGEventFlags = []
    for (f, k) in wanted {
        held.insert(f)
        if let e = CGEvent(keyboardEventSource: src, virtualKey: k, keyDown: true) {
            e.type = .flagsChanged
            e.flags = held
            e.post(tap: .cghidEventTap)
        }
        usleep(4_000)
    }
    let down = CGEvent(keyboardEventSource: src, virtualKey: code, keyDown: true)
    let up = CGEvent(keyboardEventSource: src, virtualKey: code, keyDown: false)
    down?.flags = held
    up?.flags = held
    down?.post(tap: .cghidEventTap)
    usleep(8_000)
    up?.post(tap: .cghidEventTap)
    if !wanted.isEmpty {
        usleep(4_000)
        for (f, k) in wanted.reversed() {
            held.remove(f)
            if let e = CGEvent(keyboardEventSource: src, virtualKey: k, keyDown: false) {
                e.type = .flagsChanged
                e.flags = held
                e.post(tap: .cghidEventTap)
            }
            usleep(2_000)
        }
    }
}

enum AXProbe {
    static func attr(_ el: AXUIElement, _ name: String) -> AnyObject? {
        var v: AnyObject?
        return AXUIElementCopyAttributeValue(el, name as CFString, &v) == .success ? v : nil
    }

    /// Focused window of `pid` has AXFullScreen, or (unless axOnly) an on-screen layer-0 window
    /// of that process covers a whole display.
    static func windowIsFullscreen(pid: pid_t, displaySizes: [CGSize], axOnly: Bool,
                                   windowList: [[String: Any]]? = nil) -> Bool {
        let appEl = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(appEl, 0.2)
        if let w = attr(appEl, kAXFocusedWindowAttribute), CFGetTypeID(w) == AXUIElementGetTypeID() {
            let win = w as! AXUIElement
            if let fs = attr(win, "AXFullScreen"), CFGetTypeID(fs) == CFBooleanGetTypeID(), CFBooleanGetValue((fs as! CFBoolean)) {
                return true
            }
        }
        if axOnly { return false }
        guard let list = windowList ?? ContextProbe.onScreenWindows() else { return false }
        for info in list {
            guard let owner = info[kCGWindowOwnerPID as String] as? pid_t, owner == pid else { continue }
            guard let layer = (info[kCGWindowLayer as String] as? NSNumber)?.intValue, layer == 0 else { continue }
            guard let b = info[kCGWindowBounds as String] as? [String: Any],
                  let ww = (b["Width"] as? NSNumber)?.doubleValue,
                  let hh = (b["Height"] as? NSNumber)?.doubleValue else { continue }
            if displaySizes.contains(where: { abs(ww - Double($0.width)) <= 2 && abs(hh - Double($0.height)) <= 2 }) {
                return true
            }
        }
        return false
    }
}

final class ContextProbe {
    struct Target: Equatable {
        var frontPID: pid_t
        var frontBundleID: String
        /// Front app is a browser / player whose fullscreen state matters for the d-pad.
        var watchFullscreen: Bool
        var displaySizes: [CGSize]
        var altTabPIDs: [pid_t]
    }

    struct Snapshot {
        var altTabVisible = false
        var fullscreenVideo = false
        var fullscreenBundle = ""
        var dictationWindowVisible = false
    }

    static let interval: Double = 0.05

    private let queue = DispatchQueue(label: "gamepadmousebar.context", qos: .userInitiated)
    private let lock = NSLock()
    private var target: Target?
    private var current = Snapshot()
    private var timer: DispatchSourceTimer?
    private var polls = 0

    /// Called on the main queue when the AltTab panel opens or closes.
    var onAltTabChange: ((Bool) -> Void)?

    var snapshot: Snapshot {
        lock.lock(); defer { lock.unlock() }
        return current
    }

    func start() {
        guard timer == nil else { return }
        let t = DispatchSource.makeTimerSource(flags: [], queue: queue)
        t.schedule(deadline: .now() + Self.interval, repeating: Self.interval, leeway: .milliseconds(5))
        t.setEventHandler { [weak self] in self?.poll() }
        t.resume()
        timer = t
    }

    /// nil = nothing to watch (inactive). Cheap; call from the main loop.
    func update(target newTarget: Target?) {
        lock.lock()
        if newTarget == nil && target != nil {
            let wasAltTab = current.altTabVisible
            current = Snapshot()
            lock.unlock()
            if wasAltTab { DispatchQueue.main.async { [weak self] in self?.onAltTabChange?(false) } }
            lock.lock()
        }
        target = newTarget
        lock.unlock()
    }

    static func onScreenWindows() -> [[String: Any]]? {
        CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]]
    }

    private func poll() {
        lock.lock()
        let t = target
        var s = current
        lock.unlock()
        guard let t else { return }
        polls += 1

        let checkFullscreen = polls % 2 == 0          // ~100 ms, like the old main-thread cache
        let checkDictation = polls % 5 == 0           // ~250 ms
        let needList = !t.altTabPIDs.isEmpty || (checkFullscreen && t.watchFullscreen) || checkDictation
        let list = needList ? Self.onScreenWindows() : nil

        var altTab = false
        if !t.altTabPIDs.isEmpty, let list {
            let pids = Set(t.altTabPIDs)
            for w in list {
                guard let pid = w[kCGWindowOwnerPID as String] as? pid_t, pids.contains(pid) else { continue }
                guard let b = w[kCGWindowBounds as String] as? [String: Any],
                      let width = (b["Width"] as? NSNumber)?.doubleValue,
                      let height = (b["Height"] as? NSNumber)?.doubleValue else { continue }
                let alpha = (w[kCGWindowAlpha as String] as? NSNumber)?.doubleValue ?? 1
                if width > 200 && height > 120 && alpha > 0.05 { altTab = true; break }
            }
        }
        let altTabChanged = altTab != s.altTabVisible
        s.altTabVisible = altTab

        if checkFullscreen {
            if t.watchFullscreen {
                let fs = AXProbe.windowIsFullscreen(pid: t.frontPID, displaySizes: t.displaySizes, axOnly: false, windowList: list)
                s.fullscreenVideo = fs
                if fs { s.fullscreenBundle = t.frontBundleID }
            } else {
                s.fullscreenVideo = false
            }
        }
        if checkDictation, let list {
            s.dictationWindowVisible = list.contains { window in
                let owner = (window[kCGWindowOwnerName as String] as? String) ?? ""
                return owner == "DictationIM" || owner.localizedCaseInsensitiveContains("Dictation")
            }
        }

        lock.lock()
        // Drop the result if the main loop went idle while we were probing.
        if target != nil { current = s }
        lock.unlock()
        if altTabChanged {
            DispatchQueue.main.async { [weak self] in self?.onAltTabChange?(altTab) }
        }
    }
}
