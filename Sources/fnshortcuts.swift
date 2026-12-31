import Cocoa
import UniformTypeIdentifiers
import ApplicationServices

// MARK: - DualSense Edge Fn + 十字键应用启动器
// Fn + △/○/✕/□ 留给手柄自己的配置切换：按住 Fn 时这些键（以及 Options / Create）由 FnGuard 屏蔽，
// 单按 FnL / FnR 在 macOS 上没有任何默认动作。

enum FnShortcutSlot: String, CaseIterable {
    case up, down, left, right

    var menuLabel: String {
        switch self {
        case .up: return "Fn + ↑"
        case .down: return "Fn + ↓"
        case .left: return "Fn + ←"
        case .right: return "Fn + →"
        }
    }

}

/// Schema 3: one "fnShortcuts" dictionary { up, down, left, right } like the Windows config.json.
enum FnShortcutStore {
    static func all() -> [String: String] {
        (UserDefaults.standard.dictionary(forKey: SettingsSchema.fnShortcuts) as? [String: String]) ?? [:]
    }

    static func path(for slot: FnShortcutSlot) -> String? {
        let value = all()[slot.rawValue]?.trimmingCharacters(in: .whitespacesAndNewlines)
        return (value?.isEmpty == false) ? value : nil
    }

    static func setPath(_ path: String?, for slot: FnShortcutSlot) {
        var slots = all()
        if let path, !path.isEmpty { slots[slot.rawValue] = path } else { slots.removeValue(forKey: slot.rawValue) }
        UserDefaults.standard.set(slots, forKey: SettingsSchema.fnShortcuts)
    }

    static func displayName(for slot: FnShortcutSlot) -> String {
        guard let path = path(for: slot) else { return "Not Set" }
        let url = URL(fileURLWithPath: path)
        if let bundle = Bundle(url: url),
           let name = (bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String)
            ?? (bundle.object(forInfoDictionaryKey: "CFBundleName") as? String),
           !name.isEmpty {
            return name
        }
        let name = FileManager.default.displayName(atPath: path)
        return name.hasSuffix(".app") ? String(name.dropLast(4)) : name
    }
}

enum FnAppActivator {
    /// Bring a running app to the front: unhide, unminimize, raise, then activate.
    /// GamepadMouseBar is an LSUIElement agent, so a plain `activate` is often ignored
    /// on modern macOS unless we also reopen through NSWorkspace and raise AX windows.
    /// Main thread. The AX unminimize / raise runs on axWorkQueue (bounded by the 0.25 s AX
    /// messaging timeout): a hung target app can never freeze the 144 Hz loop. Activation follows
    /// on the main thread once the windows are raised, so the order is unchanged.
    static func bringToFront(url: URL, running: NSRunningApplication?) {
        if let running {
            running.unhide()
            let pid = running.processIdentifier
            axWorkQueue.async {
                unminimizeAndRaise(pid: pid)
                DispatchQueue.main.async { activate(running) }
            }
        }

        let config = NSWorkspace.OpenConfiguration()
        config.activates = true
        config.createsNewApplicationInstance = false
        config.promptsUserIfNeeded = false
        NSWorkspace.shared.openApplication(at: url, configuration: config) { app, error in
            if let error {
                log("fn shortcut: openApplication failed \(url.path) (\(error.localizedDescription))")
                return
            }
            guard let app else { return }
            let pid = app.processIdentifier
            axWorkQueue.async {
                unminimizeAndRaise(pid: pid)
                DispatchQueue.main.async {
                    app.unhide()
                    activate(app)
                }
            }
        }
    }

    /// Main thread.
    private static func activate(_ app: NSRunningApplication) {
        guard !app.isTerminated else { return }
        if #available(macOS 14.0, *) {
            NSApp.yieldActivation(to: app)
            _ = app.activate(from: .current, options: [.activateAllWindows])
        }
        _ = app.activate(options: [.activateAllWindows])
    }

    static func runningApplication(for url: URL) -> NSRunningApplication? {
        if let bundleID = Bundle(url: url)?.bundleIdentifier,
           let match = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first(where: { !$0.isTerminated }) {
            return match
        }
        let target = url.resolvingSymlinksInPath().standardizedFileURL
        return NSWorkspace.shared.runningApplications.first { app in
            guard let appURL = app.bundleURL?.resolvingSymlinksInPath().standardizedFileURL else { return false }
            return appURL == target && !app.isTerminated
        }
    }

    /// axWorkQueue. Every AX message is bounded by AXTimeouts.messaging.
    static func unminimizeAndRaise(pid: pid_t) {
        let axApp = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(axApp, AXTimeouts.messaging)
        var value: CFTypeRef?
        let status = AXUIElementCopyAttributeValue(axApp, kAXWindowsAttribute as CFString, &value)
        guard status == .success, let windows = value as? [AXUIElement] else { return }
        for window in windows {
            var minimized: CFTypeRef?
            if AXUIElementCopyAttributeValue(window, kAXMinimizedAttribute as CFString, &minimized) == .success,
               let flag = minimized as? Bool, flag {
                AXUIElementSetAttributeValue(window, kAXMinimizedAttribute as CFString, kCFBooleanFalse)
            }
            AXUIElementPerformAction(window, kAXRaiseAction as CFString)
        }
        AXUIElementSetAttributeValue(axApp, kAXFrontmostAttribute as CFString, kCFBooleanTrue)
    }
}

extension AppDelegate {
    /// FnL or FnR held on any mouse-mode controller's paired Edge (never another pad's HID).
    var fnHeldAny: Bool {
        mouseControllers.contains { fnHeld($0) }
    }

    var fnHeldAnyController: Bool {
        controllers.filter { !padRegistry.shadows.contains(controllerID($0)) }.contains { fnHeld($0) }
    }

    var fnComboSuppressing: Bool {
        fnHeldAny && isActive && !streamPassthrough && !builtinKeyboardVisible
    }

    func handleFnShortcuts() {
        let down = currentFnSlotButtons()
        defer { fnSlotWasDown = down }
        if fnComboSuppressing {
            for slot in FnShortcutSlot.allCases {
                let pressed = down[slot] ?? false
                let was = fnSlotWasDown[slot] ?? false
                if pressed && !was {
                    launchFnShortcut(slot)
                }
            }
            return
        }
        if streamPassthrough && fnHeldAnyController && edgeRelay.isActive {
            let relayDown = currentFnSlotButtonsAllControllers()
            for slot in FnShortcutSlot.allCases {
                let pressed = relayDown[slot] ?? false
                let was = relayFnSlotWas[slot] ?? false
                if pressed && !was {
                    edgeRelay.send(.fnSlot, slot: slot.rawValue)
                    log("edgeRelay: sent fn_slot \(slot.rawValue)")
                }
            }
            relayFnSlotWas = relayDown
        } else if !streamPassthrough {
            relayFnSlotWas = [:]
        }
    }

    func currentFnSlotButtons() -> [FnShortcutSlot: Bool] {
        var up = false, down = false, left = false, right = false
        for c in mouseControllers {
            guard let g = c.extendedGamepad else { continue }
            if g.dpad.up.isPressed { up = true }
            if g.dpad.down.isPressed { down = true }
            if g.dpad.left.isPressed { left = true }
            if g.dpad.right.isPressed { right = true }
        }
        return [
            .up: up, .down: down, .left: left, .right: right,
        ]
    }

    func currentFnSlotButtonsAllControllers() -> [FnShortcutSlot: Bool] {
        var up = false, down = false, left = false, right = false
        for c in controllers {
            if padRegistry.shadows.contains(controllerID(c)) { continue }
            guard let g = c.extendedGamepad else { continue }
            if g.dpad.up.isPressed { up = true }
            if g.dpad.down.isPressed { down = true }
            if g.dpad.left.isPressed { left = true }
            if g.dpad.right.isPressed { right = true }
        }
        return [
            .up: up, .down: down, .left: left, .right: right,
        ]
    }

    func launchFnShortcut(_ slot: FnShortcutSlot) {
        // Paused / stream in front: completely silent, nothing partially fires.
        guard isActive, !streamPassthrough else { return }
        guard let path = FnShortcutStore.path(for: slot) else {
            log("fn shortcut: \(slot.rawValue) is not set")
            return
        }
        let url = URL(fileURLWithPath: path)
        let name = FnShortcutStore.displayName(for: slot)
        let running = FnAppActivator.runningApplication(for: url)
        FnAppActivator.bringToFront(url: url, running: running)
        if running != nil {
            log("fn shortcut: focused \(name) via \(slot.menuLabel)")
        } else {
            log("fn shortcut: launched \(name) via \(slot.menuLabel)")
        }
        FeedbackManager.shared.playAppLaunch()
        DynamicIslandToast.shared.showApp(name)
    }

    /// Mouse users: pick any app with the standard open panel (console › Quick Launch › Browse…).
    func pickFnShortcutWithPanel(_ slot: FnShortcutSlot) {
        let panel = NSOpenPanel()
        panel.title = "Choose an app for \(slot.menuLabel)"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.treatsFilePackagesAsDirectories = false
        panel.directoryURL = URL(fileURLWithPath: "/Applications")
        panel.allowedContentTypes = [.application]
        panel.prompt = "Choose"
        NSApp.activate(ignoringOtherApps: true)
        if panel.runModal() == .OK, let url = panel.url {
            FnShortcutStore.setPath(url.path, for: slot)
            log("fn shortcut \(slot.rawValue) = \(url.path)")
        }
    }
}
