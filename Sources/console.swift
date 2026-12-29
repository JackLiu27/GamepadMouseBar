import Cocoa
import SwiftUI

// MARK: - Control Console (macOS): SwiftUI in a non-activating NSPanel
//
// Rendering only. Content (sections / cells) is built by AppDelegate (consoleapp.swift), focus and
// permissions come from ConsoleController (consolemodel.swift). Opened by a controller the panel
// never takes focus from the frontmost app; opened from the menu bar it becomes key normally.

enum ConsoleCellKind: Equatable {
    case toggle(Bool)
    case chip(Bool)      // selected
    case action
    case info
    case slot
}

enum ConsoleSectionStyle { case cards, chips, cross, lines }

struct ConsoleCell: Identifiable, Equatable {
    let id: String
    var title: String
    var detail: String = ""
    var kind: ConsoleCellKind = .action
    var scope: ConsoleScope = .global
    var available = true
    var reason = ""
    var row = 0
    var column = 0

    var item: ConsoleItem {
        ConsoleItem(id: id, row: row, column: column, scope: kind == .info ? .readOnly : scope, available: available)
    }
}

struct ConsoleSection: Identifiable, Equatable {
    let id: String
    var title: String
    var style: ConsoleSectionStyle = .cards
    var cells: [ConsoleCell]
}

final class ConsoleViewModel: ObservableObject {
    @Published var tab: ConsoleTab = .overview
    @Published var sections: [ConsoleSection] = []
    @Published var focusID: String? = nil
    @Published var status = ""
    @Published var message = ""
    @Published var pickerTitle: String? = nil
    let chinese: Bool

    /// Mouse / trackpad on the Mac itself (full rights).
    var onActivate: ((String) -> Void)?
    var onSelectTab: ((ConsoleTab) -> Void)?
    var onClose: (() -> Void)?

    init(chinese: Bool) { self.chinese = chinese }

    var items: [ConsoleItem] { sections.flatMap { $0.cells.map { $0.item } } }
}

/// 10-foot sizes (points; 1080p logical TV, scaled by macOS on 4K): 40 / 26 / 24 / 20.
enum ConsoleStyle {
    static let title = Font.system(size: 40, weight: .semibold, design: .rounded)
    static let tab = Font.system(size: 26, weight: .medium, design: .rounded)
    static let body = Font.system(size: 24, weight: .medium, design: .rounded)
    static let caption = Font.system(size: 20, weight: .regular, design: .rounded)
    static let accent = Color(red: 0.42, green: 0.66, blue: 1.0)
    static let warn = Color(red: 1.0, green: 0.72, blue: 0.38)
    static let size = CGSize(width: 1240, height: 800)
}

struct ObsidianGlass: NSViewRepresentable {
    func makeNSView(context: Context) -> NSVisualEffectView {
        let v = NSVisualEffectView()
        v.material = .hudWindow
        v.blendingMode = .behindWindow
        v.state = .active
        v.appearance = NSAppearance(named: .darkAqua)
        return v
    }
    func updateNSView(_ nsView: NSVisualEffectView, context: Context) {}
}

struct ConsoleRootView: View {
    @ObservedObject var model: ConsoleViewModel

    var body: some View {
        ZStack {
            ObsidianGlass()
            Color.black.opacity(0.38)
            VStack(alignment: .leading, spacing: 22) {
                header
                tabBar
                content
                footer
            }
            .padding(.horizontal, 44)
            .padding(.vertical, 36)
        }
        .clipShape(RoundedRectangle(cornerRadius: 30, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 30, style: .continuous).stroke(Color.white.opacity(0.10), lineWidth: 1))
        .frame(width: ConsoleStyle.size.width, height: ConsoleStyle.size.height)
        .preferredColorScheme(.dark)
    }

    private var header: some View {
        HStack(alignment: .firstTextBaseline) {
            Text(model.pickerTitle ?? "GamepadMouseBar")
                .font(ConsoleStyle.title)
                .foregroundColor(.white)
            Spacer()
            Text(model.status)
                .font(ConsoleStyle.caption)
                .foregroundColor(.white.opacity(0.7))
        }
    }

    private var tabBar: some View {
        HStack(spacing: 10) {
            Text("L1").font(ConsoleStyle.caption).foregroundColor(.white.opacity(0.45))
            ForEach(ConsoleTab.allCases, id: \.rawValue) { t in
                Text(t.title(chinese: model.chinese))
                    .font(ConsoleStyle.tab)
                    .foregroundColor(t == model.tab ? Color.black : Color.white.opacity(0.78))
                    .padding(.horizontal, 18)
                    .padding(.vertical, 8)
                    .background(Capsule().fill(t == model.tab ? Color.white.opacity(0.92) : Color.white.opacity(0.06)))
                    .onTapGesture { model.onSelectTab?(t) }
            }
            Text("R1").font(ConsoleStyle.caption).foregroundColor(.white.opacity(0.45))
        }
        .opacity(model.pickerTitle == nil ? 1 : 0.35)
    }

    private var content: some View {
        ScrollViewReader { proxy in
            ScrollView(.vertical, showsIndicators: false) {
                VStack(alignment: .leading, spacing: 26) {
                    ForEach(model.sections) { section in
                        SectionView(section: section, focusID: model.focusID, chinese: model.chinese) { id in
                            model.onActivate?(id)
                        }
                    }
                }
                .padding(.vertical, 6)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .onChange(of: model.focusID) { id in
                guard let id else { return }
                withAnimation(.spring(response: 0.32, dampingFraction: 0.82)) { proxy.scrollTo(id, anchor: .center) }
            }
        }
    }

    private var footer: some View {
        HStack {
            Text(model.chinese ? "✕ 选择   ○ 返回 / 关闭   L1 / R1 切换分页   右摇杆 滚动   Options 关闭"
                               : "✕ Select   ○ Back / Close   L1 / R1 Tabs   Right stick Scroll   Options Close")
                .font(ConsoleStyle.caption)
                .foregroundColor(.white.opacity(0.5))
            Spacer()
            if !model.message.isEmpty {
                Text(model.message)
                    .font(ConsoleStyle.caption)
                    .foregroundColor(ConsoleStyle.warn)
            }
        }
    }
}

struct SectionView: View {
    let section: ConsoleSection
    let focusID: String?
    let chinese: Bool
    let activate: (String) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            if !section.title.isEmpty {
                Text(section.title)
                    .font(ConsoleStyle.caption)
                    .foregroundColor(.white.opacity(0.55))
            }
            switch section.style {
            case .chips:
                HStack(spacing: 12) {
                    ForEach(section.cells) { cell(for: $0, fill: false) }
                }
            case .cross:
                crossLayout
            case .lines:
                VStack(alignment: .leading, spacing: 10) {
                    ForEach(section.cells) { cell(for: $0, fill: true) }
                }
            case .cards:
                VStack(alignment: .leading, spacing: 14) {
                    ForEach(rows, id: \.self) { r in
                        HStack(alignment: .top, spacing: 14) {
                            ForEach(section.cells.filter { $0.row == r }) { cell(for: $0, fill: true) }
                        }
                    }
                }
            }
        }
    }

    private var rows: [Int] { Array(Set(section.cells.map { $0.row })).sorted() }

    private var crossLayout: some View {
        let byColumn: (Int, Int) -> ConsoleCell? = { r, c in section.cells.first { $0.row == r && $0.column == c } }
        let rowIDs = rows
        return VStack(spacing: 14) {
            ForEach(rowIDs, id: \.self) { r in
                HStack(spacing: 14) {
                    ForEach(0..<3, id: \.self) { c in
                        if let found = byColumn(r, c) {
                            cell(for: found, fill: true)
                        } else {
                            Color.clear.frame(maxWidth: .infinity, minHeight: 10)
                        }
                    }
                }
            }
        }
    }

    private func cell(for c: ConsoleCell, fill: Bool) -> some View {
        CellView(cell: c, focused: c.id == focusID, fill: fill)
            .id(c.id)
            .onTapGesture { activate(c.id) }
    }
}

struct CellView: View {
    let cell: ConsoleCell
    let focused: Bool
    let fill: Bool

    var body: some View {
        HStack(alignment: .center, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text(cell.title)
                    .font(ConsoleStyle.body)
                    .foregroundColor(isSelectedChip ? Color.black : Color.white)
                    .fixedSize(horizontal: false, vertical: true)
                if !cell.detail.isEmpty {
                    Text(cell.detail)
                        .font(ConsoleStyle.caption)
                        .foregroundColor(.white.opacity(0.62))
                        .fixedSize(horizontal: false, vertical: true)
                }
                if !cell.available && !cell.reason.isEmpty {
                    Text(cell.reason)
                        .font(ConsoleStyle.caption)
                        .foregroundColor(ConsoleStyle.warn)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            if fill { Spacer(minLength: 8) }
            accessory
        }
        .padding(.horizontal, horizontalPadding)
        .padding(.vertical, verticalPadding)
        .frame(maxWidth: fill ? .infinity : nil, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 18, style: .continuous).fill(background))
        .overlay(RoundedRectangle(cornerRadius: 18, style: .continuous)
            .stroke(focused ? ConsoleStyle.accent : Color.white.opacity(0.08), lineWidth: focused ? 3 : 1))
        .shadow(color: focused ? ConsoleStyle.accent.opacity(0.35) : Color.clear, radius: 14)
        .scaleEffect(focused ? 1.03 : 1.0)
        .opacity(cell.available ? 1 : 0.55)
        .animation(.spring(response: 0.32, dampingFraction: 0.82), value: focused)
    }

    private var background: Color {
        switch cell.kind {
        case .chip(true): return Color.white.opacity(0.88)
        default: return Color.white.opacity(focused ? 0.15 : 0.06)
        }
    }

    @ViewBuilder private var accessory: some View {
        switch cell.kind {
        case .toggle(let on):
            ZStack(alignment: on ? .trailing : .leading) {
                Capsule().fill(on ? ConsoleStyle.accent : Color.white.opacity(0.18)).frame(width: 64, height: 36)
                Circle().fill(Color.white).frame(width: 30, height: 30).padding(3)
            }
        case .chip(true):
            EmptyView()
        default:
            EmptyView()
        }
    }
}

extension CellView {
    var isChip: Bool {
        if case .chip = cell.kind { return true }
        return false
    }
    var horizontalPadding: CGFloat { isChip ? 20 : 24 }
    var verticalPadding: CGFloat { isChip ? 12 : 20 }

    /// Selected chips use dark text on the light pill.
    var isSelectedChip: Bool { cell.kind == .chip(true) }
}

final class ConsoleNSPanel: NSPanel {
    var onCancel: (() -> Void)?
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
    override func cancelOperation(_ sender: Any?) { onCancel?() }
}

final class ConsoleWindowController {
    let model: ConsoleViewModel
    private var panel: ConsoleNSPanel?

    init(model: ConsoleViewModel) { self.model = model }

    var isOpen: Bool { panel?.isVisible ?? false }

    func show(activate: Bool) {
        let p = panel ?? makePanel()
        panel = p
        let screen = NSScreen.screens.first { NSMouseInRect(NSEvent.mouseLocation, $0.frame, false) } ?? NSScreen.main
        if let f = screen?.visibleFrame {
            let size = ConsoleStyle.size
            p.setFrame(NSRect(x: f.midX - size.width / 2, y: f.midY - size.height / 2, width: size.width, height: size.height), display: true)
        }
        if activate {
            NSApp.activate(ignoringOtherApps: true)
            p.makeKeyAndOrderFront(nil)
        } else {
            // Opened by a controller: never take focus from the app in front.
            p.orderFrontRegardless()
        }
    }

    func hide() { panel?.orderOut(nil) }

    private func makePanel() -> ConsoleNSPanel {
        let p = ConsoleNSPanel(contentRect: NSRect(origin: .zero, size: ConsoleStyle.size),
                               styleMask: [.borderless, .nonactivatingPanel],
                               backing: .buffered, defer: false)
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.level = .floating
        p.hidesOnDeactivate = false
        p.isMovableByWindowBackground = true
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.onCancel = { [weak self] in self?.model.onClose?() }
        p.contentView = NSHostingView(rootView: ConsoleRootView(model: model))
        return p
    }
}
