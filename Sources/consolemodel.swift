import Foundation

// MARK: - Control Console: pure logic (Foundation only, unit tested by scripts/test-macos.sh)
//
// Shared rules with windows/src/GamepadMouseBar.Core/ConsoleModel.cs: tabs, focus navigation,
// who may edit what (1P global, 2P only its own pad), the Create + Options open gesture, the slim
// menu bar / tray, and the unified settings schema with its v2 migration.

enum ConsoleTab: Int, CaseIterable {
    case overview, pointer, voice, launch, feedback, help

    func title(chinese: Bool) -> String {
        switch self {
        case .overview: return chinese ? "概览" : "Overview"
        case .pointer: return chinese ? "指针" : "Pointer"
        case .voice: return chinese ? "语音" : "Voice"
        case .launch: return chinese ? "快捷启动" : "Quick Launch"
        case .feedback: return chinese ? "反馈" : "Feedback"
        case .help: return chinese ? "按键与帮助" : "Keys & Help"
        }
    }
}

enum ConsoleScope: Equatable {
    case global          // only 1P (or the mouse / keyboard user)
    case pad(String)     // that pad itself, or 1P
    case readOnly        // information only
}

/// A focusable thing in the console. Cards / chips are laid out on a grid of rows and columns.
struct ConsoleItem: Equatable {
    let id: String
    let row: Int
    let column: Int
    var scope: ConsoleScope = .global
    /// False when the feature is unavailable on this connection (still focusable, to read why).
    var available: Bool = true
}

enum NavDirection { case up, down, left, right }

enum ConsolePermission {
    /// `editorPadID` nil = mouse / keyboard on the Mac or PC itself (full rights).
    static func canEdit(_ item: ConsoleItem, editorPadID: String?, editorIsPrimary: Bool) -> Bool {
        switch item.scope {
        case .readOnly: return false
        case .global: return editorPadID == nil || editorIsPrimary
        case .pad(let id): return editorPadID == nil || editorIsPrimary || editorPadID == id
        }
    }

    static func denial(_ item: ConsoleItem, chinese: Bool) -> String {
        switch item.scope {
        case .readOnly: return ""
        case .global: return chinese ? "只有 1P 可以修改全局设置" : "Only 1P can change global settings"
        case .pad: return chinese ? "只能修改自己的手柄" : "You can only change your own controller"
        }
    }
}

/// Focus on a grid of items. Moving picks the nearest item in that direction (row distance first
/// for up / down, column distance first for left / right); nothing in that direction = stay.
struct ConsoleNavigator {
    private(set) var tab: ConsoleTab = .overview
    private(set) var focusID: String? = nil

    func focused(_ items: [ConsoleItem]) -> ConsoleItem? {
        items.first { $0.id == focusID }
    }

    /// Keep the focus when it still exists, else the first item (reading order).
    mutating func sync(_ items: [ConsoleItem]) {
        if let id = focusID, items.contains(where: { $0.id == id }) { return }
        focusID = items.sorted { ($0.row, $0.column) < ($1.row, $1.column) }.first?.id
    }

    mutating func focus(_ id: String) { focusID = id }

    @discardableResult
    mutating func move(_ dir: NavDirection, _ items: [ConsoleItem]) -> Bool {
        guard let cur = focused(items) else { sync(items); return focusID != nil }
        let candidates: [(item: ConsoleItem, primary: Int, secondary: Int)] = items.compactMap { it in
            guard it.id != cur.id else { return nil }
            let dr = it.row - cur.row, dc = it.column - cur.column
            switch dir {
            case .up: return dr < 0 ? (it, -dr, abs(dc)) : nil
            case .down: return dr > 0 ? (it, dr, abs(dc)) : nil
            case .left: return dr == 0 && dc < 0 ? (it, -dc, 0) : nil
            case .right: return dr == 0 && dc > 0 ? (it, dc, 0) : nil
            }
        }
        guard let best = candidates.min(by: {
            ($0.primary, $0.secondary, $0.item.column) < ($1.primary, $1.secondary, $1.item.column)
        }) else { return false }
        focusID = best.item.id
        return true
    }

    /// L1 / R1. Wraps around; focus restarts at the top of the new tab.
    mutating func switchTab(_ delta: Int) {
        let all = ConsoleTab.allCases
        let i = ((tab.rawValue + delta) % all.count + all.count) % all.count
        tab = all[i]
        focusID = nil
    }

    mutating func select(_ t: ConsoleTab) {
        if t != tab { tab = t; focusID = nil }
    }
}

enum ConsoleInput {
    case up, down, left, right, confirm, back, tabPrev, tabNext, scrollUp, scrollDown, close
}

enum ConsoleOutcome: Equatable {
    case none, moved, tabChanged, activate(String), denied(String), closePicker, close
}

/// Controller input -> console action. The app supplies the items of the visible page (or of the
/// app picker while one is open) and performs `activate`.
struct ConsoleController {
    var navigator = ConsoleNavigator()
    /// The Fn slot whose app picker is open, if any.
    var pickerSlot: String? = nil

    mutating func handle(_ input: ConsoleInput, items: [ConsoleItem], editorPadID: String?,
                         editorIsPrimary: Bool, chinese: Bool) -> ConsoleOutcome {
        navigator.sync(items)
        switch input {
        case .up, .scrollUp: return navigator.move(.up, items) ? .moved : .none
        case .down, .scrollDown: return navigator.move(.down, items) ? .moved : .none
        case .left: return navigator.move(.left, items) ? .moved : .none
        case .right: return navigator.move(.right, items) ? .moved : .none
        case .tabPrev, .tabNext:
            if pickerSlot != nil { return .none }
            navigator.switchTab(input == .tabNext ? 1 : -1)
            return .tabChanged
        case .confirm:
            guard let item = navigator.focused(items) else { return .none }
            if item.scope == .readOnly || !item.available { return .none }
            guard ConsolePermission.canEdit(item, editorPadID: editorPadID, editorIsPrimary: editorIsPrimary) else {
                return .denied(ConsolePermission.denial(item, chinese: chinese))
            }
            return .activate(item.id)
        case .back:
            if pickerSlot != nil { pickerSlot = nil; return .closePicker }
            return .close
        case .close:
            pickerSlot = nil
            return .close
        }
    }
}

/// Create + Options held together for `hold` seconds toggles the console, once per hold, per pad.
struct ConsoleGesture {
    static let hold: Double = 0.6
    private var since: [String: Double] = [:]
    private var fired: Set<String> = []

    mutating func update(padID: String, create: Bool, options: Bool, now: Double) -> Bool {
        guard create && options else {
            since.removeValue(forKey: padID)
            fired.remove(padID)
            return false
        }
        let start = since[padID] ?? now
        since[padID] = start
        guard !fired.contains(padID), now - start >= Self.hold else { return false }
        fired.insert(padID)
        return true
    }

    func isHolding(_ padID: String) -> Bool { since[padID] != nil }

    mutating func keepOnly(_ ids: Set<String>) {
        since = since.filter { ids.contains($0.key) }
        fired = fired.filter { ids.contains($0) }
    }
}

// MARK: Slim menu bar / tray

enum AppStatus: Equatable {
    case active(mouseSeats: [Int]), gamepadMode, pausedManually, streaming(String), autoPaused(String),
         noController, needsPermission
}

enum SlimMenuEntry: Equatable {
    case status(String)
    case openConsole(String)
    case pauseResume(String)
    case quit(String)
}

enum SlimMenu {
    static func status(_ s: AppStatus, chinese: Bool) -> String {
        switch s {
        case .active(let seats):
            let who = seats.isEmpty ? "" : " · " + seats.map { "\($0)P" }.joined(separator: " ") + (chinese ? " 鼠标" : " mouse")
            return (chinese ? "● 活动中" : "● Active") + who
        case .gamepadMode: return chinese ? "○ 手柄模式" : "○ Gamepad mode"
        case .pausedManually: return chinese ? "‖ 已暂停" : "‖ Paused"
        case .streaming(let app): return (chinese ? "◐ 串流让权：" : "◐ Stream passthrough: ") + app
        case .autoPaused(let why): return (chinese ? "◐ 自动暂停：" : "◐ Auto-paused: ") + why
        case .noController: return chinese ? "○ 没有手柄" : "○ No controller"
        case .needsPermission: return chinese ? "⚠ 需要辅助功能权限" : "⚠ Accessibility permission needed"
        }
    }

    /// Exactly four entries: status, Open Control Console, Pause / Resume, Quit.
    static func entries(_ s: AppStatus, paused: Bool, chinese: Bool) -> [SlimMenuEntry] {
        [
            .status(status(s, chinese: chinese)),
            .openConsole(chinese ? "打开控制台…" : "Open Control Console…"),
            .pauseResume(paused ? (chinese ? "恢复" : "Resume") : (chinese ? "暂停" : "Pause")),
            .quit(chinese ? "退出" : "Quit"),
        ]
    }
}

// MARK: Unified settings schema (same key names as the Windows config.json, schema 3)

enum SettingsSchema {
    static let version = 3
    static let schemaVersion = "schemaVersion"
    static let cursorSpeed = "cursorSpeedMultiplier"
    static let responseCurve = "responseCurve"
    static let touchpadSensitivity = "touchpadSensitivity"
    static let haptics = "feedback.haptics"
    static let sounds = "feedback.sounds"
    static let hud = "hud.enabled"
    static let voiceInputSource = "voice.inputSource"
    static let fnShortcuts = "fnShortcuts"
    static let keepAudioDefaults = "audio.keepDefaults"

    /// v2.0.0 / v2.0.1 macOS keys -> schema 3. Old keys are left in place (a downgrade still works);
    /// a value already present under the new key always wins. Returns the keys that were written.
    @discardableResult
    static func migrate(get: (String) -> Any?, set: (String, Any) -> Void) -> [String] {
        if let v = get(schemaVersion) as? Int, v >= version { return [] }
        var written: [String] = []
        func copy(_ old: String, _ new: String) {
            guard get(new) == nil, let value = get(old) else { return }
            if let s = value as? String, s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return }
            set(new, value)
            written.append(new)
        }
        copy("touchpadSensitivityPreset", touchpadSensitivity)
        copy("dictationInputSourceID", voiceInputSource)
        if get(fnShortcuts) == nil {
            var slots: [String: String] = [:]
            for slot in ["up", "down", "left", "right"] {
                if let path = (get("fnShortcut." + slot) as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !path.isEmpty {
                    slots[slot] = path
                }
            }
            if !slots.isEmpty {
                set(fnShortcuts, slots)
                written.append(fnShortcuts)
            }
        }
        set(schemaVersion, version)
        written.append(schemaVersion)
        return written
    }
}
