import Cocoa
import GameController

// MARK: - Control Console glue (macOS): content, actions, controller navigation, open gesture
//
// Create + Options held 0.6 s on any controller toggles the console (never while a stream is in
// front). While it is open the controller drives the console only: no mouse, clicks or shortcuts,
// exactly like the on-screen keyboard, and everything is released / re-synced when it closes.

extension AppDelegate {
    var consoleChinese: Bool { PadRegistry.chinese }

    // MARK: Open / close

    func openConsole(byPad padID: String?) {
        guard !streamPassthrough else { return }
        if builtinKeyboardVisible { hideBuiltinKeyboard(reason: "console") }
        releaseButtons()
        consoleCtl = ConsoleController()
        consoleEditorPadID = padID
        consolePrevMask = padMaskByID
        consoleGates = [:]
        rebuildConsole()
        console.show(activate: padID == nil)
        FeedbackManager.shared.play(.modeChange, haptic: false)
        log("console: opened by \(padID.map { "controller \($0)" } ?? "menu")")
    }

    func closeConsole(reason: String) {
        guard console.isOpen else { return }
        console.hide()
        consoleCtl.pickerSlot = nil
        // Buttons still held from the console must not fire anything once it is gone.
        kbMouseGuard = true
        kbMouseGuardUntil = CACurrentMediaTime() + 0.15
        resyncButtonEdges()
        log("console: closed (\(reason))")
    }

    @objc func openConsoleFromMenu() { openConsole(byPad: nil) }

    /// Treat every button that is down right now as "already handled".
    func resyncButtonEdges() {
        for c in controllers {
            let id = controllerID(c)
            optionsWasByID[id] = c.extendedGamepad?.buttonMenu.isPressed == true
            optionsDownByID[id] = nil
            optionsLongByID[id] = true
            _ = rightPaddleHold.update(id, down: DualSenseHIDTouchReader.shared.extras(for: c).rightPaddle,
                                       blocked: true, now: Date().timeIntervalSinceReferenceDate)
        }
        resetCursorShoulders()
        yWasDown = yPressed()
        backWasDown = squarePressed()
        var anyLeft = false, anyMic = false
        for c in mouseControllers {
            let e = DualSenseHIDTouchReader.shared.extras(for: c)
            anyLeft = anyLeft || e.leftPaddle
            anyMic = anyMic || e.mic
        }
        leftPaddleWasDown = anyLeft
        micWasDown = anyMic
        fnSlotWasDown = currentFnSlotButtons()
    }

    // MARK: Gesture (every tick)

    /// Returns true when the gesture is being held on some pad (its Create / Options are spent).
    @discardableResult
    func checkConsoleGesture(now: CFTimeInterval) -> Bool {
        var live = Set<String>()
        var holding = false
        for c in controllers {
            let id = controllerID(c)
            if padRegistry.shadows.contains(id) { continue }
            live.insert(id)
            let m = padMaskByID[id] ?? 0
            let create = m & PadButtons.create != 0, options = m & PadButtons.options != 0
            if consoleGesture.update(padID: id, create: create, options: options, now: now) {
                if console.isOpen { closeConsole(reason: "Create + Options") }
                else if !streamPassthrough { openConsole(byPad: id) }
            }
            if consoleGesture.isHolding(id) {
                holding = true
                optionsLongByID[id] = true   // neither Options short (fullscreen) nor long (mode)
            }
        }
        consoleGesture.keepOnly(live)
        consoleGestureHolding = holding
        if holding { createCanceled = true }   // neither ⌘W nor the Create dictation hold
        return holding
    }

    // MARK: Controller navigation (while open)

    func handleConsoleNav(now: CFTimeInterval) {
        for c in controllers {
            let id = controllerID(c)
            if padRegistry.shadows.contains(id) { continue }
            let m = padMaskByID[id] ?? 0
            let prev = consolePrevMask[id] ?? m
            consolePrevMask[id] = m
            let rising = m & ~prev
            var gates = consoleGates[id] ?? Array(repeating: RepeatGate(), count: 6)
            var stickH = 0, stickV = 0, scroll = 0
            if let g = c.extendedGamepad {
                stickH = hysteresis(Double(g.leftThumbstick.xAxis.value), consoleStick[id]?.h ?? 0)
                stickV = hysteresis(Double(g.leftThumbstick.yAxis.value), consoleStick[id]?.v ?? 0)
                scroll = hysteresis(Double(g.rightThumbstick.yAxis.value), consoleStick[id]?.s ?? 0)
            }
            consoleStick[id] = (stickH, stickV, scroll)
            let dirs: [(Bool, ConsoleInput)] = [
                (m & PadButtons.up != 0 || stickV == 1, .up),
                (m & PadButtons.down != 0 || stickV == -1, .down),
                (m & PadButtons.left != 0 || stickH == -1, .left),
                (m & PadButtons.right != 0 || stickH == 1, .right),
                (scroll == 1, .scrollUp),
                (scroll == -1, .scrollDown),
            ]
            var events: [ConsoleInput] = []
            for i in dirs.indices {
                if gates[i].update(dirs[i].0, now: now, delay: 0.34, interval: 0.11) { events.append(dirs[i].1) }
            }
            consoleGates[id] = gates
            if rising & PadButtons.l1 != 0 { events.append(.tabPrev) }
            if rising & PadButtons.r1 != 0 { events.append(.tabNext) }
            if rising & PadButtons.cross != 0 { events.append(.confirm) }
            if rising & PadButtons.circle != 0 { events.append(.back) }
            if rising & PadButtons.options != 0 && m & PadButtons.create == 0 { events.append(.close) }
            for e in events {
                consoleInput(e, padID: id)
                if !console.isOpen { return }
            }
        }
    }

    func consoleInput(_ input: ConsoleInput, padID: String?) {
        let model = console.model
        let outcome = consoleCtl.handle(input, items: model.items, editorPadID: padID,
                                        editorIsPrimary: padID.map { mouseModes.isPrimary($0) } ?? true,
                                        chinese: consoleChinese)
        switch outcome {
        case .none: break
        case .moved:
            model.focusID = consoleCtl.navigator.focusID
            model.message = ""
            FeedbackManager.shared.play(.tick, haptic: false)
        case .tabChanged:
            model.message = ""
            rebuildConsole()
            FeedbackManager.shared.play(.tick, haptic: false)
        case .activate(let id):
            model.message = ""
            performConsoleAction(id, editorPadID: padID)
        case .denied(let why):
            model.message = why
            FeedbackManager.shared.play(.click, haptic: false)
        case .closePicker:
            rebuildConsole()
        case .close:
            closeConsole(reason: "controller")
        }
    }

    // MARK: Content

    func consoleStatus() -> AppStatus {
        if !trusted { return .needsPermission }
        if let p = pausedByApp { return .streaming(p) }
        if !enabled { return .pausedManually }
        if controllers.isEmpty { return .noController }
        let seats = controllers.compactMap { c -> Int? in
            let id = controllerID(c)
            return mouseModes.isEnabled(id) ? mouseModes.seatNumber(id) : nil
        }.sorted()
        return seats.isEmpty ? .gamepadMode : .active(mouseSeats: seats)
    }

    func rebuildConsole() {
        let model = console.model
        model.tab = consoleCtl.navigator.tab
        model.status = SlimMenu.status(consoleStatus(), chinese: consoleChinese)
        var sections = consoleSections()
        // Rows are numbered across sections so up / down crosses section boundaries naturally.
        var row = 0
        for s in sections.indices {
            let sectionRows = Array(Set(sections[s].cells.map { $0.row })).sorted()
            var map: [Int: Int] = [:]
            for r in sectionRows { map[r] = row; row += 1 }
            for c in sections[s].cells.indices { sections[s].cells[c].row = map[sections[s].cells[c].row] ?? row }
        }
        model.sections = sections
        model.pickerTitle = consoleCtl.pickerSlot.map { slot in
            (consoleChinese ? "为 " : "App for ") + (FnShortcutSlot(rawValue: slot)?.menuLabel ?? slot) + (consoleChinese ? " 选择应用" : "")
        }
        consoleCtl.navigator.sync(model.items)
        model.focusID = consoleCtl.navigator.focusID
        model.onActivate = { [weak self] id in
            guard let self else { return }
            self.consoleCtl.navigator.focus(id)
            self.console.model.focusID = id
            self.performConsoleAction(id, editorPadID: nil)
        }
        model.onSelectTab = { [weak self] t in
            guard let self, self.consoleCtl.pickerSlot == nil else { return }
            self.consoleCtl.navigator.select(t)
            self.rebuildConsole()
        }
        model.onClose = { [weak self] in self?.closeConsole(reason: "Esc") }
    }

    func consoleSections() -> [ConsoleSection] {
        let zh = consoleChinese
        if consoleCtl.pickerSlot != nil { return pickerSections() }
        switch consoleCtl.navigator.tab {
        case .overview: return overviewSections(zh)
        case .pointer: return pointerSections(zh)
        case .voice: return voiceSections(zh)
        case .launch: return launchSections(zh)
        case .feedback: return feedbackSections(zh)
        case .help: return helpSections(zh)
        }
    }

    private func overviewSections(_ zh: Bool) -> [ConsoleSection] {
        var cards: [ConsoleCell] = []
        let pads = controllers.filter { !padRegistry.shadows.contains(controllerID($0)) }
        for (i, c) in pads.enumerated() {
            let id = controllerID(c)
            let e = padRegistry.entry(id)
            let seat = mouseModes.seatNumber(id).map { "\($0)P" } ?? "–"
            var lines: [String] = []
            var connection = e?.transport.label(chinese: zh) ?? ""
            if let level = c.battery?.batteryLevel, level > 0 { connection += " · 🔋 \(Int(level * 100))%" }
            lines.append(connection)
            if let caps = e?.capabilities {
                let tags = caps.describe(chinese: zh).filter { $0.usable && $0.kind != .buttons }.map { $0.kind.title(chinese: zh) }
                if !tags.isEmpty { lines.append(tags.joined(separator: " · ")) }
            }
            var cell = ConsoleCell(id: "pad.\(id)", title: "\(seat)  \(c.productCategory)",
                                   detail: lines.joined(separator: "\n"),
                                   kind: .toggle(mouseModes.isEnabled(id)), scope: .pad(id), row: i / 2, column: i % 2)
            if let caps = e?.capabilities, case .unavailable(let r) = caps.level(.edgeExtras),
               r == .edgeNotForwarded || r == .streamDependsOnHost {
                cell.detail += "\n" + (zh ? "Fn / 背键：" : "Fn / paddles: ") + r.text(chinese: zh)
            }
            cards.append(cell)
        }
        if cards.isEmpty {
            cards.append(ConsoleCell(id: "pads.none", title: zh ? "没有手柄" : "No controller",
                                     detail: zh ? "连接 DualSense / Xbox / Joy-Con 后会出现在这里" : "Connect a controller and it appears here", kind: .info))
        }
        let wired = pads.contains { padRegistry.entry(controllerID($0))?.transport.isWiredClass == true }
        let dongle = ConsoleCell(id: "dongle",
                                 title: zh ? "DS5Dongle / 有线" : "DS5Dongle / wired",
                                 detail: wired ? (zh ? "已连接：HD 触感与手柄麦克风可用" : "Connected: HD haptics and controller mic available")
                                               : CapabilityReason.needsWired.text(chinese: zh),
                                 kind: .info, row: 100)
        var status: [ConsoleCell] = [
            ConsoleCell(id: "pause", title: enabled ? (zh ? "暂停全部" : "Pause all") : (zh ? "恢复" : "Resume"),
                        detail: SlimMenu.status(consoleStatus(), chinese: zh), kind: .action, row: 0, column: 0),
        ]
        if !trusted {
            status.append(ConsoleCell(id: "perm.open", title: zh ? "打开设置" : "Open Settings",
                                      detail: zh ? "需要「辅助功能」权限：系统设置 › 隐私与安全性 › 辅助功能，打开 GamepadMouseBar"
                                                 : "Accessibility permission needed: System Settings › Privacy & Security › Accessibility",
                                      kind: .action, row: 0, column: 1))
        }
        let relayConfig = EdgeRelayConfig.load()
        let relayStatus: String
        if !relayConfig.enabled { relayStatus = zh ? "已关闭" : "Off" }
        else if !relayConfig.isValid { relayStatus = zh ? "配置不完整" : "Config incomplete" }
        // Real PC reachability from the pc_status heartbeat (edgerelayv2.swift), never just "the
        // last local send did not fail". Off-stream it shows what the last stream saw.
        else if edgeRelay.isActive { relayStatus = edgeRelay.health.consoleText(now: CACurrentMediaTime(), chinese: zh) }
        else { relayStatus = zh ? "已启用" : "Enabled" }
        let maskedSecret: String
        if relayConfig.secret.isEmpty { maskedSecret = zh ? "未设置" : "not set" }
        else if relayConfig.secret.count <= 4 { maskedSecret = "••••" }
        else { maskedSecret = String(relayConfig.secret.prefix(4)) + "••••" }
        var relay = [
            ConsoleCell(id: "relay.toggle", title: zh ? "Edge 按键中继" : "Edge button relay",
                        detail: relayStatus, kind: .toggle(relayConfig.enabled), row: 0, column: 0),
        ]
        if relayConfig.enabled {
            relay.append(ConsoleCell(id: "relay.info", title: zh ? "目标" : "Target",
                        detail: (relayConfig.targetHost.isEmpty ? (zh ? "未设置" : "not set") : relayConfig.targetHost)
                            + ":" + String(relayConfig.port) + " · " + (zh ? "密钥：" : "Secret: ") + maskedSecret,
                        kind: .info, row: 1, column: 0))
            let lastSendInfo = edgeRelay.lastSendDescription
            if !lastSendInfo.isEmpty {
                relay.append(ConsoleCell(id: "relay.last", title: zh ? "上次发送" : "Last sent",
                            detail: lastSendInfo, kind: .info, row: 2, column: 0))
            }
            relay.append(ConsoleCell(id: "relay.emergency", title: zh ? "应急遥控鼠标" : "Emergency remote mouse",
                        detail: zh ? "PC 手柄丢失时，串流中按住 Fn+L3 1 秒开关：左摇杆移动、右摇杆滚动、✕左键 ○右键 □中键、△回车、←Esc →Tab ↑Win ↓Alt+Tab"
                                   : "If the PC loses its controller, hold Fn+L3 1 s while streaming: L-stick moves, R-stick scrolls, ✕ left ○ right □ middle, △ Enter, ← Esc → Tab ↑ Win ↓ Alt+Tab",
                        kind: .info, row: 3, column: 0))
        }
        return [
            ConsoleSection(id: "pads", title: zh ? "手柄（✕ 切换该手柄的鼠标模式）" : "Controllers (✕ toggles that controller's mouse mode)", cells: cards),
            ConsoleSection(id: "dongle", title: "", cells: [dongle]),
            ConsoleSection(id: "relay", title: zh ? "串流中继" : "Stream relay", cells: relay),
            ConsoleSection(id: "status", title: zh ? "状态" : "Status", cells: status),
        ]
    }

    private func pointerSections(_ zh: Bool) -> [ConsoleSection] {
        let speeds = CursorFeel.speeds.enumerated().map { i, v in
            ConsoleCell(id: "speed.\(v)", title: abs(v - 1.0) < 0.001 ? (zh ? "1.0× Mac 基准" : "1.0× Mac baseline") : String(format: "%g×", v),
                        kind: .chip(abs(CursorFeel.normalizeSpeed(cursorSpeed) - v) < 0.001), column: i)
        }
        let presets = TouchpadSensitivityPreset.allCases.enumerated().map { i, p in
            ConsoleCell(id: "tp.\(p.rawValue)", title: p.menuTitle, kind: .chip(p == touchpadPreset), column: i)
        }
        let curve = ConsoleCell(id: "curve", title: (zh ? "响应曲线：" : "Response curve: ") + CursorFeel.label(responseCurve),
                                detail: zh ? "与 Mac 一致 · 已锁定" : "Same as Mac · locked", kind: .info)
        return [
            ConsoleSection(id: "speed", title: zh ? "光标速度" : "Cursor speed", style: .chips, cells: speeds),
            ConsoleSection(id: "tp", title: zh ? "触控板灵敏度" : "Touchpad sensitivity", style: .chips, cells: presets),
            ConsoleSection(id: "adv", title: zh ? "高级" : "Advanced", cells: [curve]),
        ]
    }

    private func voiceSections(_ zh: Bool) -> [ConsoleSection] {
        let info = [
            ConsoleCell(id: "voice.ptt", title: zh ? "左背键 / 麦克风键" : "Left paddle / Mic button",
                        detail: zh ? "按住说话，松手结束；短按开始，再按停止" : "Hold to talk; tap to start, tap again to stop", kind: .info, row: 0, column: 0),
            ConsoleCell(id: "voice.create", title: zh ? "Create 按住 2 秒" : "Hold Create 2 s",
                        detail: zh ? "开始 / 停止听写" : "Start / stop Dictation", kind: .info, row: 0, column: 1),
        ]
        var sources = [ConsoleCell(id: "src.", title: zh ? "跟随当前输入法" : "Follow current",
                                   kind: .chip(dictationPreferredInputSourceID.isEmpty), row: 0, column: 0)]
        for (i, choice) in DictationInputSources.enabledChoices().prefix(9).enumerated() {
            sources.append(ConsoleCell(id: "src.\(choice.id)", title: choice.name,
                                       kind: .chip(choice.id == dictationPreferredInputSourceID), row: (i + 1) / 3, column: (i + 1) % 3))
        }
        let micPad = controllers.first { padRegistry.entry(controllerID($0))?.capabilities.level(.builtInMic).usable == true }
        let mic = ConsoleCell(id: "mic.settings", title: zh ? "手柄麦克风" : "Controller microphone",
                              detail: zh ? "在「键盘 › 听写 › 麦克风来源」中选择手柄（不改系统默认输入）"
                                         : "Choose it in Keyboard › Dictation › Microphone source (the default input is not changed)",
                              kind: .action, available: micPad != nil, reason: CapabilityReason.needsWired.text(chinese: zh))
        return [
            ConsoleSection(id: "voice", title: zh ? "触发方式" : "Triggers", cells: info),
            ConsoleSection(id: "src", title: zh ? "听写语言 / 输入法" : "Dictation language / input source", cells: sources),
            ConsoleSection(id: "mic", title: "", cells: [mic]),
        ]
    }

    private func launchSections(_ zh: Bool) -> [ConsoleSection] {
        let pos: [FnShortcutSlot: (Int, Int)] = [.up: (0, 1), .left: (1, 0), .right: (1, 2), .down: (2, 1)]
        let slots = FnShortcutSlot.allCases.map { slot -> ConsoleCell in
            let p = pos[slot] ?? (0, 0)
            return ConsoleCell(id: "slot.\(slot.rawValue)", title: slot.menuLabel, detail: FnShortcutStore.displayName(for: slot),
                               kind: .slot, row: p.0, column: p.1)
        }
        var notes: [ConsoleCell] = []
        let mousePads = mouseControllers.compactMap { padRegistry.entry(controllerID($0)) }
        if !mousePads.isEmpty && !mousePads.contains(where: { $0.capabilities.level(.edgeExtras).usable }) {
            let reason: CapabilityReason
            if case .unavailable(let r) = mousePads[0].capabilities.level(.edgeExtras) { reason = r } else { reason = .notEdge }
            notes.append(ConsoleCell(id: "fn.note", title: zh ? "Fn 键当前不可用" : "Fn is not available right now",
                                     detail: reason.text(chinese: zh), kind: .info))
        }
        var result = [ConsoleSection(id: "slots", title: zh ? "Fn + 方向键（✕ 选择应用）" : "Fn + D-pad (✕ picks an app)", style: .cross, cells: slots)]
        if !notes.isEmpty { result.append(ConsoleSection(id: "fn", title: "", cells: notes)) }
        return result
    }

    private func pickerSections() -> [ConsoleSection] {
        let zh = consoleChinese
        var cells = [ConsoleCell(id: "pick.clear", title: zh ? "清空此槽位" : "Clear this slot", kind: .action, row: 0, column: 0),
                     ConsoleCell(id: "pick.browse", title: zh ? "浏览…" : "Browse…", kind: .action, row: 0, column: 1)]
        for (i, app) in consolePickerApps.enumerated() {
            cells.append(ConsoleCell(id: "pick.\(app.path)", title: app.name, kind: .action, row: 1 + i / 2, column: i % 2))
        }
        return [ConsoleSection(id: "picker", title: "", cells: cells)]
    }

    private func feedbackSections(_ zh: Bool) -> [ConsoleSection] {
        let fb = FeedbackManager.shared
        let hdPads = controllers.filter { padRegistry.entry(controllerID($0))?.capabilities.level(.audioHaptics).usable == true }
        let toggles = [
            ConsoleCell(id: "fb.haptics", title: zh ? "触感" : "Haptics", kind: .toggle(fb.hapticsOn), row: 0, column: 0),
            ConsoleCell(id: "fb.sounds", title: zh ? "声音" : "Sounds", kind: .toggle(fb.soundsOn), row: 0, column: 1),
            ConsoleCell(id: "fb.hud", title: "HUD", detail: zh ? "屏幕顶部的状态提示" : "Status pill at the top of the screen",
                        kind: .toggle(DynamicIslandToast.shared.enabled), row: 1, column: 0),
            ConsoleCell(id: "audio.keep", title: zh ? "保持电视 / AirPods 为音频设备" : "Keep TV / AirPods as audio device",
                        detail: zh ? "插入 DS5Dongle 时不让 macOS 切走默认音频" : "Do not let macOS switch default audio to the DS5Dongle",
                        kind: .toggle(ControllerAudioManager.shared.keepDefaults), row: 1, column: 1),
        ]
        let hd = ConsoleCell(id: "fb.hd", title: zh ? "HD 触感（四声道音频）" : "HD haptics (4-channel audio)",
                             detail: hdPads.isEmpty ? "" : (zh ? "已启用：" : "Active: ") + hdPads.map { $0.productCategory }.joined(separator: ", "),
                             kind: .info, available: !hdPads.isEmpty, reason: CapabilityReason.needsWired.text(chinese: zh), row: 0, column: 0)
        let test = ConsoleCell(id: "fb.test", title: zh ? "试一下" : "Try it", kind: .action, scope: .global, row: 0, column: 1)
        return [
            ConsoleSection(id: "fb", title: zh ? "反馈" : "Feedback", cells: toggles),
            ConsoleSection(id: "hd", title: "", cells: [hd, test]),
        ]
    }

    private func helpSections(_ zh: Bool) -> [ConsoleSection] {
        let map: [(String, String)] = zh ? [
            ("左摇杆 / 右摇杆", "移动光标 / 滚动"), ("✕ / ○", "左键 / 右键"), ("□ / △", "浏览器返回 / 屏幕键盘"),
            ("十字键", "翻页 · 音量；全屏视频：快退快进 · 音量"), ("L1 / R1", "最小化 / 窗口切换"), ("L2 / R2", "显示桌面 / 播放暂停"),
            ("Create 短按 / Options 短按", "⌘W / 全屏切换"), ("Options 按住 2 秒 · 右背键按住 0.5 秒", "切换此手柄的鼠标模式"),
            ("Create + Options 0.6 秒", "打开 / 关闭控制台"), ("L1 + R1 + L3 + R3 0.8 秒", "离开串流回到桌面（仅 1P / 鼠标模式手柄）"),
        ] : [
            ("Left / right stick", "Move cursor / scroll"), ("✕ / ○", "Left / right click"), ("□ / △", "Browser back / keyboard"),
            ("D-pad", "Page · volume; fullscreen video: seek · volume"), ("L1 / R1", "Minimize / window switcher"), ("L2 / R2", "Show desktop / play-pause"),
            ("Create / Options tap", "⌘W / fullscreen"), ("Options hold 2 s · right paddle hold 0.5 s", "Toggle this controller's mouse mode"),
            ("Create + Options 0.6 s", "Open / close the console"), ("L1 + R1 + L3 + R3 0.8 s", "Leave the stream (1P / mouse-mode pads only)"),
        ]
        let lines = map.enumerated().map { i, kv in
            ConsoleCell(id: "help.\(i)", title: kv.0, detail: kv.1, kind: .info, row: i / 2, column: i % 2)
        }
        let version = (Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String) ?? "dev"
        let actions = [
            ConsoleCell(id: "help.keyboard", title: zh ? "屏幕键盘" : "On-screen keyboard", kind: .action, row: 0, column: 0),
            ConsoleCell(id: "help.log", title: zh ? "打开日志" : "Open log", detail: "GamepadMouseBar \(version)", kind: .action, row: 0, column: 1),
        ]
        return [
            ConsoleSection(id: "map", title: zh ? "按键" : "Controls", cells: lines),
            ConsoleSection(id: "tools", title: "", cells: actions),
        ]
    }

    // MARK: Actions

    func performConsoleAction(_ id: String, editorPadID: String?) {
        let zh = consoleChinese
        if id.hasPrefix("pad.") {
            toggleControllerMouseMode(String(id.dropFirst(4)), source: "console")
        } else if id == "pause" {
            toggle()
        } else if id == "perm.open" {
            openAccessibility()
        } else if id.hasPrefix("speed."), let v = Double(id.dropFirst(6)) {
            cursorSpeed = CursorFeel.normalizeSpeed(v)
            CursorFeel.saveSpeed(cursorSpeed)
            log("cursor speed multiplier=\(cursorSpeed) (console)")
        } else if id.hasPrefix("tp."), let p = TouchpadSensitivityPreset(rawValue: String(id.dropFirst(3))) {
            touchpadPreset = p
            p.save()
        } else if id.hasPrefix("src.") {
            let source = String(id.dropFirst(4))
            dictationPreferredInputSourceID = source
            DictationInputSourceStore.save(source)
        } else if id == "mic.settings" {
            openDictationMicSettings()
        } else if id.hasPrefix("slot.") {
            consoleCtl.pickerSlot = String(id.dropFirst(5))
            consolePickerApps = Self.installedApps()
        } else if id == "pick.clear", let slot = consoleCtl.pickerSlot.flatMap(FnShortcutSlot.init(rawValue:)) {
            FnShortcutStore.setPath(nil, for: slot)
            consoleCtl.pickerSlot = nil
        } else if id == "pick.browse", let slot = consoleCtl.pickerSlot.flatMap(FnShortcutSlot.init(rawValue:)) {
            consoleCtl.pickerSlot = nil
            pickFnShortcutWithPanel(slot)
        } else if id.hasPrefix("pick."), let slot = consoleCtl.pickerSlot.flatMap(FnShortcutSlot.init(rawValue:)) {
            FnShortcutStore.setPath(String(id.dropFirst(5)), for: slot)
            log("fn shortcut \(slot.rawValue) = \(id.dropFirst(5)) (console)")
            consoleCtl.pickerSlot = nil
        } else if id == "relay.toggle" {
            var cfg = EdgeRelayConfig.load()
            cfg.enabled.toggle()
            EdgeRelayConfig.save(cfg)
            edgeRelay.reloadConfig()
            log("edgeRelay: \(cfg.enabled ? "enabled" : "disabled") (console)")
        } else if id == "fb.haptics" {
            FeedbackManager.shared.setHaptics(!FeedbackManager.shared.hapticsOn)
            if FeedbackManager.shared.hapticsOn { ControllerAudioManager.shared.requestHapticsRecovery(source: "console haptics on") }
        } else if id == "fb.sounds" {
            FeedbackManager.shared.setSounds(!FeedbackManager.shared.soundsOn)
        } else if id == "fb.hud" {
            DynamicIslandToast.shared.enabled.toggle()
        } else if id == "audio.keep" {
            ControllerAudioManager.shared.keepDefaults.toggle()
        } else if id == "fb.test" {
            FeedbackManager.shared.playModeSwitch(mouseOn: true, pad: controller(forID: editorPadID) ?? feedbackPad())
        } else if id == "help.keyboard" {
            closeConsole(reason: "keyboard")
            toggleOnScreenKeyboard(source: "menu")
            return
        } else if id == "help.log" {
            NSWorkspace.shared.open(logURL)
        }
        FeedbackManager.shared.play(.confirm, haptic: false)
        _ = zh
        if console.isOpen { rebuildConsole() }
    }

    /// Apps for the Fn slot picker (navigable with the controller).
    static func installedApps() -> [(name: String, path: String)] {
        let fm = FileManager.default
        let dirs = ["/Applications", "/System/Applications", fm.homeDirectoryForCurrentUser.appendingPathComponent("Applications").path]
        var seen = Set<String>()
        var apps: [(name: String, path: String)] = []
        for dir in dirs {
            guard let names = try? fm.contentsOfDirectory(atPath: dir) else { continue }
            for n in names where n.hasSuffix(".app") {
                let path = (dir as NSString).appendingPathComponent(n)
                let name = String(n.dropLast(4))
                if seen.insert(name.lowercased()).inserted { apps.append((name, path)) }
            }
        }
        return Array(apps.sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }.prefix(120))
    }

    // MARK: Slim menu bar

    func buildSlimMenu() {
        menu.removeAllItems()
        let zh = consoleChinese
        for entry in SlimMenu.entries(consoleStatus(), paused: !isActive, chinese: zh) {
            switch entry {
            case .status(let text):
                let it = NSMenuItem(title: text, action: trusted ? nil : #selector(openAccessibility), keyEquivalent: "")
                it.target = self
                it.isEnabled = !trusted
                menu.addItem(it)
                menu.addItem(.separator())
            case .openConsole(let text):
                let it = NSMenuItem(title: text, action: #selector(openConsoleFromMenu), keyEquivalent: ",")
                it.target = self
                menu.addItem(it)
            case .pauseResume(let text):
                let it = NSMenuItem(title: text, action: #selector(toggle), keyEquivalent: "")
                it.target = self
                menu.addItem(it)
                menu.addItem(.separator())
            case .quit(let text):
                let it = NSMenuItem(title: text, action: #selector(quit), keyEquivalent: "q")
                it.target = self
                menu.addItem(it)
            }
        }
    }
}
