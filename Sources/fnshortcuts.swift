import Cocoa
import UniformTypeIdentifiers

// MARK: - DualSense Edge Fn + 十字键应用启动器
// Fn + △/○/✕/□ 留给手柄自己的配置切换，这里不拦截。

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

extension AppDelegate {
    var fnHeld: Bool {
        let hid = DualSenseHIDTouchReader.shared
        return hid.fnLeft || hid.fnRight
    }

    var fnComboSuppressing: Bool {
        fnHeld && isActive && !streamPassthrough && !builtinKeyboardVisible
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
        for c in controllers {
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
        guard let path = FnShortcutStore.path(for: slot) else {
            log("fn shortcut: \(slot.rawValue) is not set")
            return
        }
        let url = URL(fileURLWithPath: path)
        let name = FnShortcutStore.displayName(for: slot)
        if let bundleID = Bundle(url: url)?.bundleIdentifier,
           let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first {
            running.activate(options: [.activateIgnoringOtherApps, .activateAllWindows])
            log("fn shortcut: activated \(name) via \(slot.menuLabel)")
        } else {
            let config = NSWorkspace.OpenConfiguration()
            config.activates = true
            NSWorkspace.shared.openApplication(at: url, configuration: config) { _, error in
                if let error {
                    log("fn shortcut: failed to launch \(path) (\(error.localizedDescription))")
                }
            }
            log("fn shortcut: launched \(name) via \(slot.menuLabel)")
        }
        FeedbackManager.shared.play(.click)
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
