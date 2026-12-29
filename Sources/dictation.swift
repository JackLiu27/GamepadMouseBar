import Cocoa
import ApplicationServices
import Carbon

// MARK: - macOS Dictation
//
// Dedicated Voice Typing buttons use hybrid Push-to-Talk + Tap-to-Toggle:
// press starts immediately; a hold >= 350ms stops on release; a quick tap stays
// hands-free until the next press. Create 2s hold remains a start/stop toggle.
// AX "Start Dictation" only starts. Stop prefers "Stop Dictation" / DictationIM Done / Return,
// and falls back to the system Dictation hotkey. Escape is last because it can drop the tail.
//
// Dictation follows the active keyboard input source. An optional preferred source can be
// selected before start and restored after stop. Default is Follow Current.

enum DictationInputSourceStore {
    static let key = "dictationInputSourceID"
    static let followCurrent = ""

    static func load() -> String {
        UserDefaults.standard.string(forKey: key)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? followCurrent
    }

    static func save(_ id: String) {
        if id.isEmpty {
            UserDefaults.standard.removeObject(forKey: key)
        } else {
            UserDefaults.standard.set(id, forKey: key)
        }
    }
}

struct DictationInputSourceChoice {
    let id: String
    let name: String
}

enum DictationInputSources {
    static func enabledChoices() -> [DictationInputSourceChoice] {
        let filter: [String: Any] = [
            kTISPropertyInputSourceIsEnabled as String: true,
            kTISPropertyInputSourceIsSelectCapable as String: true,
        ]
        guard let list = TISCreateInputSourceList(filter as CFDictionary, false)?.takeRetainedValue() as? [TISInputSource] else {
            return []
        }
        var seen = Set<String>()
        var choices: [DictationInputSourceChoice] = []
        for source in list {
            let category = stringProperty(source, kTISPropertyInputSourceCategory) ?? ""
            let type = stringProperty(source, kTISPropertyInputSourceType) ?? ""
            let keyboard = category == (kTISCategoryKeyboardInputSource as String)
            let mode = type == (kTISTypeKeyboardInputMode as String)
            guard keyboard || mode else { continue }
            let id = stringProperty(source, kTISPropertyInputSourceID) ?? ""
            guard !id.isEmpty, !seen.contains(id) else { continue }
            seen.insert(id)
            let name = stringProperty(source, kTISPropertyLocalizedName) ?? id
            choices.append(DictationInputSourceChoice(id: id, name: name))
        }
        return choices
    }

    static func currentID() -> String? {
        guard let source = TISCopyCurrentKeyboardInputSource()?.takeRetainedValue() else { return nil }
        return stringProperty(source, kTISPropertyInputSourceID)
    }

    static func displayName(for id: String) -> String {
        if id.isEmpty { return "Follow Current" }
        return enabledChoices().first(where: { $0.id == id })?.name ?? id
    }

    @discardableResult
    static func select(id: String) -> Bool {
        guard !id.isEmpty else { return false }
        let filter = [kTISPropertyInputSourceID as String: id] as CFDictionary
        guard let list = TISCreateInputSourceList(filter, true)?.takeRetainedValue() as? [TISInputSource],
              let source = list.first else { return false }
        return TISSelectInputSource(source) == noErr
    }

    static func stringProperty(_ source: TISInputSource, _ key: CFString) -> String? {
        guard let raw = TISGetInputSourceProperty(source, key) else { return nil }
        return Unmanaged<CFString>.fromOpaque(raw).takeUnretainedValue() as String
    }
}

extension AppDelegate {
    func observeDictationState() {
        let center = DistributedNotificationCenter.default()
        center.addObserver(self, selector: #selector(dictationStartedListening(_:)),
                           name: NSNotification.Name("DictationIMNotificationStartedListening"), object: nil)
        center.addObserver(self, selector: #selector(dictationExited(_:)),
                           name: NSNotification.Name("DictationIMNotificationDidExitDictationMode"), object: nil)
        center.addObserver(self, selector: #selector(dictationListeningChanged(_:)),
                           name: NSNotification.Name("DictationIMNotificationListeningStateChanged"), object: nil)
    }

    @objc func dictationStartedListening(_ notification: Notification) {
        dictationActive = true
        log("voice typing: DictationIM started listening")
    }

    @objc func dictationExited(_ notification: Notification) {
        dictationActive = false
        restoreDictationInputSource(reason: "dictation-exit")
        log("voice typing: DictationIM exited")
    }

    @objc func dictationListeningChanged(_ notification: Notification) {
        let raw = notification.userInfo?["DictationIMNotificationListeningStateValueKey"]
        let listening: Bool
        if let n = raw as? Int { listening = n != 0 }
        else if let n = raw as? NSNumber { listening = n.intValue != 0 }
        else { return }
        dictationActive = listening
        if !listening {
            restoreDictationInputSource(reason: "listening-stopped")
        }
    }

    func toggleMacDictation(source: String) {
        guard isActive, AXIsProcessTrusted() else { return }
        let now = Date()
        guard now.timeIntervalSince(lastDictationToggleAt) >= dictationToggleDebounce else { return }
        lastDictationToggleAt = now

        if isMacDictationActive() {
            stopMacDictation(source: source)
        } else {
            startMacDictation(source: source)
        }
    }

    /// Hybrid PTT + tap-to-toggle for the dedicated Voice Typing button.
    func handleVoiceTypingButton(down: Bool, wasDown: inout Bool, startedSession: inout Bool, downAt: inout Date?, source: String) {
        let rising = down && !wasDown
        let falling = !down && wasDown
        wasDown = down
        guard isActive, AXIsProcessTrusted() else {
            startedSession = false
            downAt = nil
            return
        }
        if rising {
            if isMacDictationActive() {
                stopMacDictation(source: source)
                startedSession = false
                downAt = nil
            } else {
                startMacDictation(source: source)
                startedSession = true
                downAt = Date()
            }
            lastDictationToggleAt = Date()
        } else if falling {
            defer {
                startedSession = false
                downAt = nil
            }
            guard startedSession, let pressedAt = downAt else { return }
            if Date().timeIntervalSince(pressedAt) >= 0.35 {
                stopMacDictation(source: source + "-ptt")
                lastDictationToggleAt = Date()
            } else {
                log("voice typing: tap-to-toggle keep listening (\(source))")
            }
        }
    }

    func startMacDictation(source: String) {
        applyPreferredDictationInputSource()
        if pressDictationMenuItem(wantStop: false) {
            dictationActive = true
            log("voice typing: AX Start Dictation (\(source))")
        } else {
            let tap = dictationHotkeyTap()
            postModifierDoubleTap(keyCode: tap.keyCode, flag: tap.flag)
            dictationActive = true
            log("voice typing: start double-tap \(tap.name) (\(source))")
        }
        FeedbackManager.shared.playThock()
        DynamicIslandToast.shared.showVoice()
    }

    func stopMacDictation(source: String) {
        if pressDictationMenuItem(wantStop: true) {
            log("voice typing: AX Stop Dictation (\(source))")
        } else if clickDictationDoneButton() {
            log("voice typing: DictationIM Done (\(source))")
        } else {
            sendKeyCode(36) // Return commits Dictation on current macOS
            log("voice typing: stop Return (\(source))")
        }
        usleep(120_000)
        if dictationStillRunningAfterStop() {
            let tap = dictationHotkeyTap()
            postModifierDoubleTap(keyCode: tap.keyCode, flag: tap.flag)
            log("voice typing: stop fallback double-tap \(tap.name) (\(source))")
            usleep(120_000)
        }
        if dictationStillRunningAfterStop() {
            sendKeyCode(36)
            usleep(60_000)
            log("voice typing: stop retry Return (\(source))")
        }
        if dictationStillRunningAfterStop() {
            dictationActive = true
            log("voice typing: Dictation still active after stop attempts (\(source))")
        } else {
            dictationActive = false
            restoreDictationInputSource(reason: "toggle-stop")
            log("voice typing: Dictation stopped (\(source))")
        }
        FeedbackManager.shared.playThock()
        DynamicIslandToast.shared.showVoice()
    }

    func isMacDictationActive() -> Bool {
        if dictationActive { return true }
        return isMacDictationSessionLive()
    }

    /// Live session check that does not trust the optimistic local flag alone.
    func isMacDictationSessionLive() -> Bool {
        if findDictationMenuItem(wantStop: true) != nil { return true }
        if dictationIMHasVisibleWindow() { return true }
        return false
    }

    /// After a stop command, ignore the optimistic flag so a successful stop is not toggled back on.
    func dictationStillRunningAfterStop() -> Bool {
        if dictationIMHasVisibleWindow() { return true }
        if findDictationMenuItem(wantStop: true) != nil { return true }
        return false
    }

    func applyPreferredDictationInputSource() {
        let preferred = dictationPreferredInputSourceID
        guard !preferred.isEmpty else { return }
        let current = DictationInputSources.currentID()
        guard current != preferred else { return }
        dictationPreviousInputSourceID = current
        if DictationInputSources.select(id: preferred) {
            usleep(80_000)
            log("voice typing: input source \(current ?? "-") -> \(preferred)")
        } else {
            dictationPreviousInputSourceID = nil
            log("voice typing: failed to select input source \(preferred)")
        }
    }

    func restoreDictationInputSource(reason: String) {
        guard let previous = dictationPreviousInputSourceID, !previous.isEmpty else { return }
        dictationPreviousInputSourceID = nil
        if DictationInputSources.select(id: previous) {
            log("voice typing: restored input source \(previous) (\(reason))")
        } else {
            log("voice typing: failed to restore input source \(previous) (\(reason))")
        }
    }

    /// Find Start or Stop Dictation in the frontmost app menu and AXPress it.
    func pressDictationMenuItem(wantStop: Bool) -> Bool {
        guard let found = findDictationMenuItem(wantStop: wantStop) else { return false }
        return pressMenuItem(found)
    }

    func findDictationMenuItem(wantStop: Bool) -> AXUIElement? {
        guard let app = NSWorkspace.shared.frontmostApplication else { return nil }
        let appEl = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(appEl, 0.35)
        guard let menuBar = axElement(axAttr(appEl, kAXMenuBarAttribute)) else { return nil }

        let topItems = axChildren(menuBar)
        let editItem = topItems.first { item in
            let title = axString(item, kAXTitleAttribute) ?? ""
            return title == "Edit" || title == "编辑" || title == "編輯"
        }

        if let editItem, let found = findDictationMenuItem(in: editItem, depth: 0, wantStop: wantStop) {
            return found
        }
        for item in topItems {
            if let found = findDictationMenuItem(in: item, depth: 0, wantStop: wantStop) {
                return found
            }
        }

        // Some apps only populate Edit children after the menu is opened.
        if let editItem {
            _ = AXUIElementPerformAction(editItem, kAXPressAction as CFString)
            usleep(40_000)
            if let found = findDictationMenuItem(in: editItem, depth: 0, wantStop: wantStop) {
                return found
            }
            // Esc would cancel an active Dictation session, so only dismiss the menu when idle.
            if !wantStop && !dictationActive {
                sendKeyCode(53)
            }
        }
        return nil
    }

    func findDictationMenuItem(in root: AXUIElement, depth: Int, wantStop: Bool) -> AXUIElement? {
        if depth > 6 { return nil }
        let title = axString(root, kAXTitleAttribute) ?? ""
        if isDictationMenuTitle(title, wantStop: wantStop) { return root }
        for child in axChildren(root) {
            if let found = findDictationMenuItem(in: child, depth: depth + 1, wantStop: wantStop) { return found }
        }
        return nil
    }

    func isDictationMenuTitle(_ title: String, wantStop: Bool) -> Bool {
        let needles = wantStop
            ? ["Stop Dictation", "停止听写", "停止聽寫"]
            : ["Start Dictation", "开始听写", "開始聽寫"]
        return needles.contains { title.localizedCaseInsensitiveContains($0) }
    }

    func pressMenuItem(_ item: AXUIElement) -> Bool {
        AXUIElementPerformAction(item, kAXPressAction as CFString) == .success
    }

    func clickDictationDoneButton() -> Bool {
        guard let app = NSWorkspace.shared.runningApplications.first(where: {
            ($0.bundleIdentifier ?? "").localizedCaseInsensitiveContains("inputmethod") &&
            (($0.localizedName ?? "").localizedCaseInsensitiveContains("Dictation") ||
             ($0.bundleIdentifier ?? "").localizedCaseInsensitiveContains("ironwood"))
        }) ?? NSWorkspace.shared.runningApplications.first(where: { ($0.localizedName ?? "") == "DictationIM" })
        else { return false }

        let appEl = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(appEl, 0.25)
        if let windows = axAttr(appEl, kAXWindowsAttribute) as? [AXUIElement] {
            for window in windows {
                if pressDoneButton(in: window, depth: 0) { return true }
            }
        }
        return pressDoneButton(in: appEl, depth: 0)
    }

    func pressDoneButton(in root: AXUIElement, depth: Int) -> Bool {
        if depth > 6 { return false }
        let role = axString(root, kAXRoleAttribute) ?? ""
        let title = axString(root, kAXTitleAttribute) ?? ""
        if role == (kAXButtonRole as String) {
            let done = ["Done", "完成", "停止", "Stop"]
            if done.contains(where: { title.localizedCaseInsensitiveContains($0) }) {
                return pressMenuItem(root)
            }
        }
        for child in axChildren(root) {
            if pressDoneButton(in: child, depth: depth + 1) { return true }
        }
        return false
    }

    func dictationIMHasVisibleWindow() -> Bool {
        let options: CGWindowListOption = [.optionOnScreenOnly, .excludeDesktopElements]
        guard let info = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as? [[String: Any]] else { return false }
        return info.contains { window in
            let owner = (window[kCGWindowOwnerName as String] as? String) ?? ""
            return owner == "DictationIM" || owner.localizedCaseInsensitiveContains("Dictation")
        }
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

    func addDictationInputSourceMenuItems() {
        let current = DictationInputSources.displayName(for: dictationPreferredInputSourceID)
        let root = NSMenuItem(title: "Voice Typing Input Source: \(current)", action: nil, keyEquivalent: "")
        let sub = NSMenu()
        let follow = NSMenuItem(title: "Follow Current", action: #selector(selectDictationInputSource(_:)), keyEquivalent: "")
        follow.target = self
        follow.representedObject = DictationInputSourceStore.followCurrent
        follow.state = dictationPreferredInputSourceID.isEmpty ? .on : .off
        sub.addItem(follow)
        sub.addItem(.separator())
        for choice in DictationInputSources.enabledChoices() {
            let item = NSMenuItem(title: choice.name, action: #selector(selectDictationInputSource(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = choice.id
            item.state = choice.id == dictationPreferredInputSourceID ? .on : .off
            sub.addItem(item)
        }
        root.submenu = sub
        menu.addItem(root)
    }

    @objc func selectDictationInputSource(_ sender: NSMenuItem) {
        let id = (sender.representedObject as? String) ?? DictationInputSourceStore.followCurrent
        dictationPreferredInputSourceID = id
        DictationInputSourceStore.save(id)
        log("voice typing input source=\(id.isEmpty ? "follow-current" : id)")
    }
}
