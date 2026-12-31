import Cocoa
import ApplicationServices
import Carbon

// MARK: - macOS Dictation
//
// Dedicated Voice Typing buttons use hybrid Push-to-Talk + Tap-to-Toggle:
// press starts immediately; a hold >= 350ms stops on release; a quick tap stays
// hands-free until the next press. Create 2s hold remains a start/stop toggle.
// AX "Start Dictation" only starts. Stop prefers "Stop Dictation" / DictationIM Done / Return,
// and falls back to the system Dictation hotkey. State queries never open a menu; start / stop
// flows run on keyInjectionQueue so the 144 Hz main loop never waits on AX timeouts or usleep.
//
// Dictation follows the active keyboard input source. An optional preferred source can be
// selected before start and restored after stop. Default is Follow Current.

enum DictationInputSourceStore {
    static let key = SettingsSchema.voiceInputSource   // v2: "dictationInputSourceID" (migrated)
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
        dictationStartConfirmed = dictationStartAttempt
        log("voice typing: DictationIM started listening")
    }

    @objc func dictationExited(_ notification: Notification) {
        let wasActive = dictationActive
        dictationActive = false
        restoreDictationInputSource(reason: "dictation-exit")
        if wasActive {
            log("voice typing: DictationIM exited")
        } else {
            // macOS posts this often while Dictation is not active: treat it as a cheap, throttled
            // hint rather than a real end (the real transition is handled by dictationTransition).
            ControllerAudioManager.shared.noteHapticsNotice()
        }
    }

    /// Real Dictation start / stop (dictationActive changed). The mic opening and macOS's own
    /// Dictation device handling can leave the DualSense in rumble emulation, where HD haptics are
    /// silently ignored: re-assert audio-haptics mode now and again shortly after, without blocking.
    func dictationTransition(active: Bool) {
        ControllerAudioManager.shared.noteHapticsEvent(active ? .dictationStarted : .dictationEnded,
                                                       reassertAfter: [0.4, 1.5])
    }

    @objc func dictationListeningChanged(_ notification: Notification) {
        let raw = notification.userInfo?["DictationIMNotificationListeningStateValueKey"]
        let listening: Bool
        if let n = raw as? Int { listening = n != 0 }
        else if let n = raw as? NSNumber { listening = n.intValue != 0 }
        else { return }
        dictationActive = listening
        if listening { dictationStartConfirmed = dictationStartAttempt }
        // Listening can pause inside one session. Only an exit or a confirmed stop restores the
        // previous input source, so a Chinese session is never switched away from Chinese midway.
    }

    func toggleMacDictation(source: String) {
        guard isActive, accessibilityTrusted() else { return }
        let now = Date()
        guard now.timeIntervalSince(lastDictationToggleAt) >= dictationToggleDebounce else { return }
        guard dictationFlowsInFlight == 0 else {
            log("voice typing: \(source) ignored, previous start/stop still running")
            return
        }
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
        guard isActive, accessibilityTrusted() else {
            startedSession = false
            downAt = nil
            return
        }
        if rising {
            guard dictationFlowsInFlight == 0 else {
                log("voice typing: \(source) press ignored, previous start/stop still running")
                startedSession = false
                downAt = nil
                return
            }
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

    /// Start runs on keyInjectionQueue: the AX menu press can take up to 0.35 s and the hotkey
    /// fallback needs usleep gaps. Order with other key strokes is kept (serial queue).
    func startMacDictation(source: String) {
        let switched = applyPreferredDictationInputSource()
        dictationActive = true
        dictationStartAttempt += 1
        let attempt = dictationStartAttempt
        let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier
        dictationFlowsInFlight += 1
        // Never leave dictationActive stuck at true when Dictation did not actually start.
        DispatchQueue.main.asyncAfter(deadline: .now() + DictationStartCheck.verifyAfter) { [weak self] in
            self?.verifyDictationStarted(attempt: attempt, source: source)
        }
        // A just-selected input source needs a moment before Dictation picks up its language.
        keyInjectionQueue.asyncAfter(deadline: .now() + (switched ? 0.08 : 0)) { [weak self] in
            guard let self else { return }
            if let pid, self.pressDictationMenuItem(pid: pid, wantStop: false) {
                log("voice typing: AX Start Dictation (\(source))")
            } else {
                let tap = self.dictationHotkeyTap()
                self.postModifierDoubleTap(keyCode: tap.keyCode, flag: tap.flag)
                log("voice typing: start double-tap \(tap.name) (\(source))")
            }
            DispatchQueue.main.async { self.dictationFlowsInFlight -= 1 }
        }
        FeedbackManager.shared.playVoiceOn()
        DynamicIslandToast.shared.showVoice()
    }

    /// Main thread, DictationStartCheck.verifyAfter after a start.
    func verifyDictationStarted(attempt: Int, source: String) {
        guard DictationStartCheck.shouldReset(attempt: attempt, currentAttempt: dictationStartAttempt,
                                              confirmedAttempt: dictationStartConfirmed,
                                              stillMarkedActive: dictationActive,
                                              windowVisible: contextProbe.snapshot.dictationWindowVisible,
                                              flowsInFlight: dictationFlowsInFlight) else { return }
        dictationActive = false
        restoreDictationInputSource(reason: "start-not-confirmed")
        log("voice typing: Dictation did not start within \(DictationStartCheck.verifyAfter) s (\(source)); state reset, the next press starts again")
        DynamicIslandToast.shared.showNotice(PadRegistry.chinese ? "听写未启动，请再按一次" : "Dictation did not start; press again")
    }

    /// Stop prefers AX "Stop Dictation", then DictationIM Done, then Return, then the hotkey.
    /// The whole chain (with its waits) runs on keyInjectionQueue; the result comes back to main.
    func stopMacDictation(source: String) {
        dictationStartAttempt += 1   // a pending start check is moot now
        dictationStartConfirmed = dictationStartAttempt
        let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier
        let doneAppPID = dictationIMProcessID()
        dictationFlowsInFlight += 1
        keyInjectionQueue.async { [weak self] in
            guard let self else { return }
            if let pid, self.pressDictationMenuItem(pid: pid, wantStop: true) {
                log("voice typing: AX Stop Dictation (\(source))")
            } else if let doneAppPID, self.clickDictationDoneButton(pid: doneAppPID) {
                log("voice typing: DictationIM Done (\(source))")
            } else {
                postKeyStrokeSync(36) // Return commits Dictation on current macOS
                log("voice typing: stop Return (\(source))")
            }
            usleep(120_000)
            if self.dictationStillRunningAfterStop(pid: pid) {
                let tap = self.dictationHotkeyTap()
                self.postModifierDoubleTap(keyCode: tap.keyCode, flag: tap.flag)
                log("voice typing: stop fallback double-tap \(tap.name) (\(source))")
                usleep(120_000)
            }
            if self.dictationStillRunningAfterStop(pid: pid) {
                postKeyStrokeSync(36)
                usleep(60_000)
                log("voice typing: stop retry Return (\(source))")
            }
            let still = self.dictationStillRunningAfterStop(pid: pid)
            DispatchQueue.main.async {
                self.dictationFlowsInFlight -= 1
                if still {
                    self.dictationActive = true
                    log("voice typing: Dictation still active after stop attempts (\(source))")
                } else {
                    self.dictationActive = false
                    self.restoreDictationInputSource(reason: "toggle-stop")
                    log("voice typing: Dictation stopped (\(source))")
                }
            }
        }
        FeedbackManager.shared.playVoiceOff()
        DynamicIslandToast.shared.showVoice()
    }

    /// State query. Never opens a menu (that is what used to misfire the Edit menu): it uses the
    /// DictationIM notifications plus the background DictationIM window probe.
    func isMacDictationActive() -> Bool {
        if dictationActive { return true }
        return contextProbe.snapshot.dictationWindowVisible
    }

    /// After a stop command (on keyInjectionQueue). Read-only: window list + a menu scan that
    /// does not open any menu.
    func dictationStillRunningAfterStop(pid: pid_t?) -> Bool {
        if dictationIMHasVisibleWindow() { return true }
        if let pid, dictationMenuItemExists(pid: pid, wantStop: true) { return true }
        return false
    }

    /// Returns true when an input source switch was made (and will be restored on stop / exit).
    @discardableResult
    func applyPreferredDictationInputSource() -> Bool {
        let preferred = dictationPreferredInputSourceID
        let current = DictationInputSources.currentID()
        guard DictationInputSourcePolicy.shouldSwitch(current: current, preferred: preferred) else { return false }
        // If an earlier session never restored, keep the user's original source as the target.
        let restoreTo = dictationPreviousInputSourceID ?? current
        if DictationInputSources.select(id: preferred) {
            dictationPreviousInputSourceID = restoreTo
            log("voice typing: input source \(current ?? "-") -> \(preferred)")
            return true
        }
        log("voice typing: failed to select input source \(preferred)")
        return false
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

    func isEditMenuTitle(_ title: String) -> Bool {
        title == "Edit" || title == "编辑" || title == "編輯"
    }

    func dictationMenuRoots(pid: pid_t) -> (items: [AXUIElement], edit: AXUIElement?) {
        let appEl = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(appEl, 0.35)
        guard let menuBar = axElement(axAttr(appEl, kAXMenuBarAttribute)) else { return ([], nil) }
        let topItems = axChildren(menuBar)
        let editItem = topItems.first { isEditMenuTitle(axString($0, kAXTitleAttribute) ?? "") }
        return (topItems, editItem)
    }

    /// Read-only scan of the menu bar (menus stay closed).
    func dictationMenuItemExists(pid: pid_t, wantStop: Bool) -> Bool {
        findClosedDictationMenuItem(pid: pid, wantStop: wantStop) != nil
    }

    func findClosedDictationMenuItem(pid: pid_t, wantStop: Bool) -> AXUIElement? {
        let roots = dictationMenuRoots(pid: pid)
        if let editItem = roots.edit, let found = findDictationMenuItem(in: editItem, depth: 0, wantStop: wantStop) {
            return found
        }
        for item in roots.items {
            if let found = findDictationMenuItem(in: item, depth: 0, wantStop: wantStop) { return found }
        }
        return nil
    }

    /// Actually start / stop through the frontmost app's menu. Only this path may open the Edit
    /// menu (some apps populate it lazily), and it always closes it again without sending Esc to
    /// the app (Esc could cancel Dictation or leave fullscreen video).
    func pressDictationMenuItem(pid: pid_t, wantStop: Bool) -> Bool {
        if let found = findClosedDictationMenuItem(pid: pid, wantStop: wantStop) {
            return pressMenuItem(found)
        }
        guard let editItem = dictationMenuRoots(pid: pid).edit else { return false }
        _ = AXUIElementPerformAction(editItem, kAXPressAction as CFString)
        usleep(40_000)
        if let found = findDictationMenuItem(in: editItem, depth: 0, wantStop: wantStop) {
            return pressMenuItem(found)   // choosing an item closes the menu
        }
        closeOpenedMenu(editItem)
        return false
    }

    func closeOpenedMenu(_ menuBarItem: AXUIElement) {
        for menu in axChildren(menuBarItem) {
            _ = AXUIElementPerformAction(menu, kAXCancelAction as CFString)
        }
        usleep(20_000)
        if let selected = axAttr(menuBarItem, kAXSelectedAttribute) as? Bool, selected {
            _ = AXUIElementPerformAction(menuBarItem, kAXPressAction as CFString)   // toggles it closed
        }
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

    /// Main thread: NSWorkspace is only queried here.
    func dictationIMProcessID() -> pid_t? {
        let apps = NSWorkspace.shared.runningApplications
        let app = apps.first(where: {
            ($0.bundleIdentifier ?? "").localizedCaseInsensitiveContains("inputmethod") &&
            (($0.localizedName ?? "").localizedCaseInsensitiveContains("Dictation") ||
             ($0.bundleIdentifier ?? "").localizedCaseInsensitiveContains("ironwood"))
        }) ?? apps.first(where: { ($0.localizedName ?? "") == "DictationIM" })
        return app?.processIdentifier
    }

    func clickDictationDoneButton(pid: pid_t) -> Bool {
        let appEl = AXUIElementCreateApplication(pid)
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
}
