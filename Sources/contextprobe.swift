import Cocoa
import ApplicationServices
import QuartzCore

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

/// Lobby vs. live stream for the front stream client (StreamScreenClassifier, edgerelayv2.swift).
/// Off the main thread: one CGWindowList + CGDisplayBounds read every 0.5 s on its own serial
/// queue, only while a target is set (Nightjar frontmost in stream passthrough); Nightjar's
/// settings.json (window_mode) is re-read every 10 s at most. Main only reads the cached snapshot.
final class StreamScreenProbe {
    struct Target: Equatable {
        var pid: pid_t
        var bundleID: String
    }

    struct Snapshot {
        var pid: pid_t = 0
        var observation: StreamScreenObservation?
        /// CACurrentMediaTime of the reading.
        var at: Double?
        /// Nightjar's window_mode allows the lobby gate (a stream covers the display).
        var streamCoversDisplay = true
        var windowMode: String?
    }

    static let interval: Double = 0.5
    static let settingsRefresh: Double = 10
    static var nightjarSettingsURL: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/Nightjar/settings.json")
    }

    private let queue = DispatchQueue(label: "gamepadmousebar.streamscreen", qos: .utility)
    private let lock = NSLock()
    private var target: Target?
    private var current = Snapshot()
    private var timer: DispatchSourceTimer?
    private var settingsReadAt: Double = -.infinity
    private var windowMode: String?

    var snapshot: Snapshot {
        lock.lock(); defer { lock.unlock() }
        return current
    }

    func start() {
        guard timer == nil else { return }
        let t = DispatchSource.makeTimerSource(flags: [], queue: queue)
        t.schedule(deadline: .now() + Self.interval, repeating: Self.interval, leeway: .milliseconds(50))
        t.setEventHandler { [weak self] in self?.poll() }
        t.resume()
        timer = t
    }

    /// nil = nothing to watch. Cheap; call from the main loop. A new target polls at once.
    func update(target newTarget: Target?) {
        lock.lock()
        let changed = newTarget != target
        target = newTarget
        if changed { current = Snapshot(pid: newTarget?.pid ?? 0) }
        lock.unlock()
        if changed && newTarget != nil { queue.async { [weak self] in self?.poll() } }
    }

    private func poll() {
        lock.lock()
        let t = target
        lock.unlock()
        guard let t else { return }

        let now = CACurrentMediaTime()
        if now - settingsReadAt >= Self.settingsRefresh {
            settingsReadAt = now
            windowMode = (try? Data(contentsOf: Self.nightjarSettingsURL)).flatMap { StreamScreenClassifier.windowMode(settingsJSON: $0) }
        }
        let windows: [StreamWindowInfo]? = ContextProbe.onScreenWindows()?.compactMap { info -> StreamWindowInfo? in
            guard let pid = info[kCGWindowOwnerPID as String] as? pid_t,
                  let b = info[kCGWindowBounds as String] as? [String: Any],
                  let x = (b["X"] as? NSNumber)?.doubleValue, let y = (b["Y"] as? NSNumber)?.doubleValue,
                  let w = (b["Width"] as? NSNumber)?.doubleValue, let h = (b["Height"] as? NSNumber)?.doubleValue
            else { return nil }
            let layer = (info[kCGWindowLayer as String] as? NSNumber)?.intValue ?? 0
            return StreamWindowInfo(ownerPID: pid, layer: layer, x: x, y: y, width: w, height: h,
                                    title: info[kCGWindowName as String] as? String)
        }
        let observation = StreamScreenClassifier.classify(pid: t.pid, windows: windows, displays: Self.displays())

        lock.lock()
        // Drop the result if the target changed while we were probing.
        if target == t {
            current = Snapshot(pid: t.pid, observation: observation, at: now,
                               streamCoversDisplay: StreamScreenClassifier.streamCoversDisplay(windowMode: windowMode),
                               windowMode: windowMode)
        }
        lock.unlock()
    }

    /// Active displays in global CG coordinates (the space kCGWindowBounds uses).
    static func displays() -> [StreamDisplayRect] {
        var count: UInt32 = 0
        guard CGGetActiveDisplayList(0, nil, &count) == .success, count > 0 else { return [] }
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(count))
        guard CGGetActiveDisplayList(count, &ids, &count) == .success else { return [] }
        return ids.prefix(Int(count)).map { id -> StreamDisplayRect in
            let r = CGDisplayBounds(id)
            return StreamDisplayRect(x: Double(r.origin.x), y: Double(r.origin.y), width: Double(r.width), height: Double(r.height))
        }
    }
}
