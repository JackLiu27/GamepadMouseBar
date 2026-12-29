import Cocoa
import ApplicationServices

// MARK: - macOS Dictation
//
// Mac mini 没有 Apple 键盘时，系统听写快捷键通常是连按两下 Control，而不是 Fn。
// 现代 macOS 还会忽略合成的 Fn CGEvent。因此优先点前台应用菜单栏里的
// Start Dictation / 开始听写，找不到菜单项时再按系统 Symbolic Hotkey 164 发送真实修饰键双击。

extension AppDelegate {
    func startMacDictation(source: String) {
        guard isActive, AXIsProcessTrusted() else { return }
        if pressDictationMenuItem() {
            log("voice typing: AX dictation menu (\(source))")
        } else {
            let tap = dictationHotkeyTap()
            postModifierDoubleTap(keyCode: tap.keyCode, flag: tap.flag)
            log("voice typing: double-tap \(tap.name) (\(source))")
        }
        FeedbackManager.shared.play(.confirm, haptic: false)
        DynamicIslandToast.shared.showVoice()
    }

    /// 在前台应用菜单栏里查找 Start/Stop Dictation 并 AXPress。
    func pressDictationMenuItem() -> Bool {
        guard let app = NSWorkspace.shared.frontmostApplication else { return false }
        let appEl = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(appEl, 0.35)
        guard let menuBar = axElement(axAttr(appEl, kAXMenuBarAttribute)) else { return false }

        let topItems = axChildren(menuBar)
        let editItem = topItems.first { item in
            let title = axString(item, kAXTitleAttribute) ?? ""
            return title == "Edit" || title == "编辑" || title == "編輯"
        }

        if let editItem, let found = findDictationMenuItem(in: editItem, depth: 0) {
            return pressMenuItem(found)
        }
        for item in topItems {
            if let found = findDictationMenuItem(in: item, depth: 0) {
                return pressMenuItem(found)
            }
        }

        // 有些应用要先展开 Edit 菜单，子项才会出现在 AX 树里。
        if let editItem {
            _ = AXUIElementPerformAction(editItem, kAXPressAction as CFString)
            usleep(40_000)
            if let found = findDictationMenuItem(in: editItem, depth: 0) {
                return pressMenuItem(found)
            }
            sendKeyCode(53) // Esc：收起刚才展开的菜单
        }
        return false
    }

    func findDictationMenuItem(in root: AXUIElement, depth: Int) -> AXUIElement? {
        if depth > 6 { return nil }
        let title = axString(root, kAXTitleAttribute) ?? ""
        if isDictationMenuTitle(title) { return root }
        for child in axChildren(root) {
            if let found = findDictationMenuItem(in: child, depth: depth + 1) { return found }
        }
        return nil
    }

    func isDictationMenuTitle(_ title: String) -> Bool {
        let needles = [
            "Start Dictation", "Stop Dictation",
            "开始听写", "停止听写",
            "開始聽寫", "停止聽寫",
        ]
        return needles.contains { title.localizedCaseInsensitiveContains($0) }
    }

    func pressMenuItem(_ item: AXUIElement) -> Bool {
        AXUIElementPerformAction(item, kAXPressAction as CFString) == .success
    }

    func axElement(_ value: AnyObject?) -> AXUIElement? {
        guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }

    /// 读取 com.apple.symbolichotkeys 的听写快捷键 164。
    func dictationHotkeyTap() -> (keyCode: CGKeyCode, flag: CGEventFlags, name: String) {
        let fallback = (CGKeyCode(59), CGEventFlags.maskControl, "Control")
        guard let raw = CFPreferencesCopyAppValue("AppleSymbolicHotKeys" as CFString, "com.apple.symbolichotkeys" as CFString) else {
            return fallback
        }
        let hotkeys = raw as? [String: Any] ?? [:]
        let entry = (hotkeys["164"] as? [String: Any]) ?? [:]
        let value = (entry["value"] as? [String: Any]) ?? [:]
        let parameters = value["parameters"] as? [Any] ?? []
        let first = intFromPlist(parameters.first)
        switch first {
        case 262144:    return (59, .maskControl, "Control")     // 0x40000
        case 524288:    return (58, .maskAlternate, "Option")    // 0x80000
        case 1048576:   return (55, .maskCommand, "Command")     // 0x100000
        case 8388608:   return (63, .maskSecondaryFn, "Fn")      // 0x800000
        default:
            if parameters.contains(where: { intFromPlist($0) == 63 }) {
                return (63, .maskSecondaryFn, "Fn")
            }
            return fallback
        }
    }

    func intFromPlist(_ value: Any?) -> Int? {
        if let n = value as? Int { return n }
        if let n = value as? Int64 { return Int(n) }
        if let n = value as? NSNumber { return n.intValue }
        return nil
    }

    /// 修饰键必须走 flagsChanged，连按两下，中间间隔 60ms。
    func postModifierDoubleTap(keyCode: CGKeyCode, flag: CGEventFlags) {
        postModifierTap(keyCode: keyCode, flag: flag)
        usleep(60_000)
        postModifierTap(keyCode: keyCode, flag: flag)
    }

    func postModifierTap(keyCode: CGKeyCode, flag: CGEventFlags) {
        let src = CGEventSource(stateID: .hidSystemState)
        if let down = CGEvent(keyboardEventSource: src, virtualKey: keyCode, keyDown: true) {
            down.type = .flagsChanged
            down.flags = flag
            down.post(tap: .cghidEventTap)
        }
        usleep(12_000)
        if let up = CGEvent(keyboardEventSource: src, virtualKey: keyCode, keyDown: false) {
            up.type = .flagsChanged
            up.flags = []
            up.post(tap: .cghidEventTap)
        }
    }
}
