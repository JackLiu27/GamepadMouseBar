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

    var defaultsKey: String { "fnShortcut.\(rawValue)" }
}

enum FnShortcutStore {
    static func path(for slot: FnShortcutSlot) -> String? {
        let value = UserDefaults.standard.string(forKey: slot.defaultsKey)?.trimmingCharacters(in: .whitespacesAndNewlines)
        return (value?.isEmpty == false) ? value : nil
    }

    static func setPath(_ path: String?, for slot: FnShortcutSlot) {
        if let path, !path.isEmpty {
            UserDefaults.standard.set(path, forKey: slot.defaultsKey)
        } else {
            UserDefaults.standard.removeObject(forKey: slot.defaultsKey)
        }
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
    static func bringToFront(url: URL, running: NSRunningApplication?) {
        if let running {
            running.unhide()
            unminimizeAndRaise(pid: running.processIdentifier)
            if #available(macOS 14.0, *) {
                NSApp.yieldActivation(to: running)
                _ = running.activate(from: .current, options: [.activateAllWindows])
            }
            _ = running.activate(options: [.activateAllWindows])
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
            app.unhide()
            unminimizeAndRaise(pid: app.processIdentifier)
            if #available(macOS 14.0, *) {
                NSApp.yieldActivation(to: app)
                _ = app.activate(from: .current, options: [.activateAllWindows])
            }
            _ = app.activate(options: [.activateAllWindows])
        }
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

    static func unminimizeAndRaise(pid: pid_t) {
        let axApp = AXUIElementCreateApplication(pid)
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

    var fnComboSuppressing: Bool {
        fnHeldAny && isActive && !streamPassthrough && !builtinKeyboardVisible
    }

    func handleFnShortcuts() {
        let down = currentFnSlotButtons()
        defer { fnSlotWasDown = down }
        guard fnComboSuppressing else { return }
        for slot in FnShortcutSlot.allCases {
            let pressed = down[slot] ?? false
            let was = fnSlotWasDown[slot] ?? false
            if pressed && !was {
                launchFnShortcut(slot)
            }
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
        FeedbackManager.shared.playThock()
        DynamicIslandToast.shared.showApp(name)
    }

    func addFnShortcutMenuItems() {
        let root = NSMenuItem(title: "Fn Shortcuts", action: nil, keyEquivalent: "")
        let sub = NSMenu()
        for slot in FnShortcutSlot.allCases {
            let item = NSMenuItem(title: "\(slot.menuLabel)  \(FnShortcutStore.displayName(for: slot))", action: nil, keyEquivalent: "")
            let slotMenu = NSMenu()
            let choose = NSMenuItem(title: "Choose Application…", action: #selector(chooseFnShortcut(_:)), keyEquivalent: "")
            choose.target = self
            choose.representedObject = slot.rawValue
            slotMenu.addItem(choose)
            let clear = NSMenuItem(title: "Clear", action: #selector(clearFnShortcut(_:)), keyEquivalent: "")
            clear.target = self
            clear.representedObject = slot.rawValue
            clear.isEnabled = FnShortcutStore.path(for: slot) != nil
            slotMenu.addItem(clear)
            item.submenu = slotMenu
            sub.addItem(item)
        }
        root.submenu = sub
        menu.addItem(root)
    }

    @objc func chooseFnShortcut(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let slot = FnShortcutSlot(rawValue: raw) else { return }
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

    @objc func clearFnShortcut(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String, let slot = FnShortcutSlot(rawValue: raw) else { return }
        FnShortcutStore.setPath(nil, for: slot)
        log("fn shortcut \(slot.rawValue) cleared")
    }
}
