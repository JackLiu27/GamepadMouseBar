import Cocoa
import GameController
import ApplicationServices
import QuartzCore
import Security

// GamepadMouseBar — 手柄控制 Mac 桌面（只读读取手柄，不独占 HID）
// 左摇杆=移动鼠标，右摇杆=滚动，A/Cross=左键，B/Circle=右键，X/Square=浏览器返回(⌘[)，△/Y=屏幕键盘，十字键=上下翻页/左右调音量
// Nightjar / Moonlight 在前台时自动暂停

let pauseBundleIDs: Set<String> = [
    "io.github.ramazankara.nightjar.macos",
    "com.moonlight-stream.Moonlight",
    "tv.parsec.www",
    "com.valvesoftware.SteamLink17",
    "com.valvesoftware.steamlink",
]
let streamClientNames: [String] = [
    "nightjar", "moonlight", "parsec", "steam link", "steamlink",
]

func isStreamingClient(bundleID: String?, name: String?, executable: String? = nil) -> Bool {
    if let id = bundleID?.lowercased(), !id.isEmpty {
        if pauseBundleIDs.contains(where: { $0.lowercased() == id }) { return true }
        if streamClientNames.contains(where: { id.contains($0.replacingOccurrences(of: " ", with: "")) || id.contains($0) }) {
            return true
        }
    }
    let haystack = [name, executable].compactMap { $0?.lowercased() }.joined(separator: " ")
    return streamClientNames.contains { haystack.contains($0) }
}
let logURL = LogWriter.defaultURL

/// Thread-safe, never blocks the caller on file I/O: the line is timestamped now and appended by
/// LogWriter's serial background queue (logwriter.swift), with 5 MB rotation to .log.1.
func log(_ s: String) {
    LogWriter.shared.append(s)
}

/// Last words for an Objective-C exception nothing caught (the crash report itself only says
/// "abort() called"): CoreFoundation calls this right before it terminates the process. First
/// drains what log() still has queued (bounded wait; a no-op if the exception was raised on the
/// log queue itself, so it cannot deadlock), then writes with plain POSIX calls, no LogWriter.
/// abort() follows, and GMBCrashGuard's SIGABRT handler adds its own one-line marker.
func installUncaughtExceptionLogger() {
    NSSetUncaughtExceptionHandler { exception in
        LogWriter.shared.flush(timeout: 0.5)
        let f = DateFormatter(); f.dateFormat = "yyyy-MM-dd HH:mm:ss"
        let stack = exception.callStackSymbols.prefix(16).joined(separator: "\n    ")
        let line = "\(f.string(from: Date())) FATAL uncaught NSException \(exception.name.rawValue): " +
            "\(exception.reason ?? "-") (thread \(Thread.isMainThread ? "main" : "background"))\n    \(stack)\n"
        logURL.path.withCString { path in
            let fd = open(path, O_WRONLY | O_APPEND | O_CREAT, 0o644)
            guard fd >= 0 else { return }
            var bytes = Array(line.utf8)
            _ = write(fd, &bytes, bytes.count)
            close(fd)
        }
    }
}

/// Async-signal-safe one-line marker for SIGABRT / SIGSEGV / SIGBUS / SIGILL / SIGTRAP (Swift
/// traps), then the default crash (GMBCrashGuard.m). The path is copied into a static buffer now.
func installCrashSignalLogger() {
    let ok = logURL.path.withCString { GMBInstallCrashSignalHandlers($0) }
    if !ok { log("crash guard: signal handlers NOT installed") }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    var statusItem: NSStatusItem!
    let menu = NSMenu()
    var loopTimer: DispatchSourceTimer?
    var lastTick: CFTimeInterval = 0
    var lastHousekeeping: CFTimeInterval = 0
    var trusted = false
    var enabled = true
    var pausedByApp: String? = nil
    var frontID: String? = nil
    var frontName: String? = nil

    // mouse state
    var fx: Double = 0, fy: Double = 0          // sub-pixel remainder
    var leftDown = false, rightDown = false
    var scrollAccX: Double = 0, scrollAccY: Double = 0
    var controllers: [GCController] = []
    /// 1P / 2P seats and per-controller mouse mode (controllerlock.swift).
    let mouseModes = SeatManager()
    /// Transport / identity / dedup / capabilities per controller (padregistry.swift).
    let padRegistry = PadRegistry()
    // Control Console (console.swift, consoleapp.swift)
    let console = ConsoleWindowController(model: ConsoleViewModel(chinese: PadRegistry.chinese))
    var consoleCtl = ConsoleController()
    var consoleGesture = ConsoleGesture()
    var consoleGestureHolding = false
    var consolePrevMask: [String: UInt32] = [:]
    var consoleGates: [String: [RepeatGate]] = [:]
    var consoleStick: [String: (h: Int, v: Int, s: Int)] = [:]
    var consoleEditorPadID: String? = nil
    var consolePickerApps: [(name: String, path: String)] = []
    var consoleRefreshAt: CFTimeInterval = 0
    var mouseControllers: [GCController] {
        controllers.filter { mouseModes.isEnabled(controllerID($0)) }
    }
    /// Per controller: every held control (GameController buttons + paired HID extras).
    var padMaskByID: [String: UInt32] = [:]
    /// Per controller: Fn guard, so Edge native Fn + △○✕□ never reaches GamepadMouseBar.
    var fnGuards: [String: FnGuard] = [:]
    /// The controller whose button / touch went down most recently: feedback goes there.
    var lastInputPadID: String? = nil
    var lastSeatSummary = ""
    let contextProbe = ContextProbe()
    var probeDisplaySizes: [CGSize] = []
    var probeAltTabPIDs: [pid_t] = []
    /// Dictation start / stop flows running on keyInjectionQueue. Presses are ignored meanwhile.
    var dictationFlowsInFlight = 0
    var optionsWasByID: [String: Bool] = [:]
    var optionsDownByID: [String: Date] = [:]
    var optionsLongByID: [String: Bool] = [:]
    /// Right Back Paddle: hold 0.5 s (PaddleHold.modeToggleSeconds) to toggle this pad's mouse mode.
    var rightPaddleHold = HoldGesture()
    var lastTrusted: Bool? = nil
    /// Accessibility trust state machine (healthlogic.swift): warning HUD / icon / buzz / release.
    var axHealth = AccessibilityHealth()
    var lastLoggedPause: String? = "__init__"
    /// Last display layout with a usable display (clampToDisplays fallback while the TV is off).
    var lastGoodDisplays: [DisplayRect] = []
    /// AXIsProcessTrusted() cache (hardeninglogic.swift): at most every 0.5 s, invalidated on
    /// app activation / wake.
    var axTrustCache = AXTrustCache()
    /// Sleep / wake / display change coalescing (hardeninglogic.swift, wakerecovery.swift).
    var wakeRecovery = WakeRecovery()
    var stallWatchdog = StallWatchdog()
    /// ProcessInfo activity that keeps App Nap from throttling the 144 Hz loop.
    var latencyActivity: NSObjectProtocol? = nil
    /// Pending built-in keyboard show (the input anchor is read off the main thread).
    var kbShowRequest = 0
    var kbShowPending = false
    var voicePermissionWasStreaming = false

    // 返回桌面组合键：L1+R1+L3+R3 长按 0.8s
    var chordStart: Date? = nil
    var chordFired = false
    var chordCooldownUntil = Date.distantPast
    let chordHold = 0.8
    let chordCooldown = 1.5

    // △ / Y：切换屏幕辅助功能键盘
    var yWasDown = false
    var lastKeyboardToggle = Date.distantPast
    var keyboardToggleBusy = false
    let keyboardDebounce = 0.35

    // 内置悬浮屏幕键盘
    var keyboardPanel: FloatingKeyboardPanel? = nil
    var keyboardKeys: [KeyCapView] = []
    var shiftKey: KeyCapView? = nil
    var cmdKey: KeyCapView? = nil
    var langKey: KeyCapView? = nil
    var kbShift = false
    var kbCmd = false
    var kbUserMoved = false
    var kbProgrammaticMove = false

    // 手柄直接操作键盘
    var keyboardRows: [[KeyCapView]] = []
    var focusRing: FocusRingView? = nil
    var kbSelRow = 2
    var kbSelCol = 5
    var kbHasSelection = false
    var kbAnimToken = 0
    var kbDirGates: [RepeatGate] = [RepeatGate(), RepeatGate(), RepeatGate(), RepeatGate()]
    var kbStickH = 0
    var kbStickV = 0
    var kbDeleteGate = RepeatGate()
    var kbSpaceGate = RepeatGate()
    var kbPrevCross = false, kbPrevCircle = false, kbPrevL1 = false, kbPrevL2 = false
    var kbPrevR2 = false, kbPrevOptions = false, kbPrevR3 = false
    var kbAtTop = false
    var kbMouseGuard = false
    var kbMouseGuardUntil: CFTimeInterval = 0

    // 鼠标模式：□ / X = 浏览器返回（⌘[）。键盘模式下 □ 仍是删除，两者互不影响
    var backWasDown = false
    var backLastFire = Date.distantPast
    let backDebounce = 0.2

    // 鼠标模式：十字键（上/下 = Page Up / Page Down，左/右 = 音量减 / 音量加）
    var cursorDpadUpGate = RepeatGate()
    var cursorDpadDownGate = RepeatGate()
    var cursorDpadLeftGate = RepeatGate()
    var cursorDpadRightGate = RepeatGate()

    // AltTab 面板打开时：十字键 = 方向键选窗口，✕ = 回车确认，○ = Esc 关闭
    var altTabPanelCache = false
    var altTabPanelCheckedAt: CFTimeInterval = -1
    var altTabCrossWasDown = false
    var altTabCircleWasDown = false
    var altTabWasOpen = false
    var altTabButtonGuard = false      // ✕/○ 在 AltTab 中用过或 AltTab 刚关闭时仍按着：松开前不当鼠标键

    // 全屏看视频时：十字键 左/右 = 快退/快进（←/→），上/下 = 音量加/减
    enum CursorDpadMode { case normal, altTab, fullscreenVideo }
    var lastDpadMode: CursorDpadMode = .normal
    var cursorDpadNeedsRepress = false   // 模式切换时十字键还按着：等全部松开后才重新响应
    var fullscreenVideoCache = false
    var fullscreenVideoCheckedAt: CFTimeInterval = -1
    var fullscreenVideoBundle = ""
    static let fullscreenVideoBundleIDs: Set<String> = [
        // 浏览器
        "com.google.Chrome", "com.google.Chrome.canary", "com.apple.Safari", "company.thebrowser.Browser",
        "com.microsoft.edgemac", "org.mozilla.firefox", "com.brave.Browser", "com.operasoftware.Opera",
        "com.vivaldi.Vivaldi",
        // 视频播放器
        "com.colliderli.iina", "org.videolan.vlc", "com.apple.QuickTimePlayerX", "com.apple.TV",
        "com.firecore.infuse", "tv.plex.desktop", "io.mpv",
    ]

    // 鼠标模式：L1 / R1 单独短按松手（最小化 / 调度中心）；与 L1+R1+L3+R3 返回桌面组合键不冲突
    var l1WasDown = false, r1WasDown = false
    var l1DownAt: Date? = nil, r1DownAt: Date? = nil
    var l1Canceled = false, r1Canceled = false
    var l1LastFire = Date.distantPast, r1LastFire = Date.distantPast
    let shoulderTapMax = 0.45

    // 鼠标模式：触控板两侧小按键
    // 左小键 Create/Share = 短按 ⌘W 关窗口/标签，长按(>=0.55s) ⌘Q 退出前台应用
    // 右小键 Options = 全屏切换（进全屏 ⌃⌘F；退全屏先 Esc，0.22s 后仍是原生全屏再 ⌃⌘F）
    var createWasDown = false
    var createDownAt: Date? = nil
    var createLongFired = false
    var createCanceled = false
    let createLongHold = 2.0
    let optionsLongHold = 2.0
    var optionsDownAt: Date? = nil
    var optionsLongFired = false
    var micWasDown = false
    var leftPaddleWasDown = false
    var rightPaddleWasDown = false
    var micPTTStarted = false
    var leftPaddlePTTStarted = false
    var micPTTDownAt: Date? = nil
    var leftPaddlePTTDownAt: Date? = nil
    var fnSlotWasDown: [FnShortcutSlot: Bool] = [:]
    var manualOverrideActive = false
    var lastPausedByApp: String? = nil
    var optionsWasDown = false
    var optionsLastFire = Date.distantPast
    let optionsDebounce = 0.4
    let shoulderDebounce = 0.2

    // 鼠标模式：L2 = 显示桌面切换，R2 = 播放/暂停（模拟扳机，带迟滞）
    var l2Engaged = false, r2Engaged = false
    var l2LastFire = Date.distantPast, r2LastFire = Date.distantPast
    let triggerEngage: Float = 0.55
    let triggerRelease: Float = 0.25
    let l2Debounce = 0.35
    let r2Debounce = 0.30

    // PS5 DualSense 触控板状态与灵敏度档位
    var tp = TouchpadState()
    var touchpadPreset: TouchpadSensitivityPreset = TouchpadSensitivityPreset.load()
    var virtualCursor: CGPoint? = nil
    var deltaAccX: Double = 0, deltaAccY: Double = 0
    var smoothLX: Double = 0, smoothLY: Double = 0
    var responseCurve = CursorFeel.loadCurve()
    var cursorSpeed = CursorFeel.loadSpeed()
    /// Real start / stop transitions re-assert the DualSense audio-haptics mode (dictationTransition).
    var dictationActive = false {
        didSet { if oldValue != dictationActive { dictationTransition(active: dictationActive) } }
    }
    /// DictationStartCheck: the latest start attempt and the latest one DictationIM confirmed.
    var dictationStartAttempt = 0
    var dictationStartConfirmed = 0
    var dictationPreviousInputSourceID: String? = nil
    var dictationPreferredInputSourceID = DictationInputSourceStore.load()
    var lastDictationToggleAt = Date.distantPast
    let dictationToggleDebounce = 0.40
    let edgeRelay = EdgeRelaySender()
    var relayLeftWas = false
    /// Same 0.5 s hold for the Edge Relay toggle_mode packet (merged over every relayed pad).
    var relayRightHold = HoldGesture()
    var relayFnSlotWas: [FnShortcutSlot: Bool] = [:]
    var relayWasStreamPassthrough = false
    /// Edge Relay v2 (edgerelayv2.swift, edgerelayapp.swift): Fn + L3 emergency remote mouse and
    /// the relay's own persistent HUD pill.
    var emergencyChord = EmergencyChord()
    var emergencyMouse = EmergencyRemoteMouse()
    var emergencyLastTick: CFTimeInterval = 0
    var relayAlertShown: String? = nil
    /// Lobby vs. live stream of the front stream client (the relay's "PC lost its controller" HUD
    /// waits for a live stream; edgerelayv2.swift StreamScreenTracker, contextprobe.swift probe).
    let streamScreenProbe = StreamScreenProbe()
    var streamScreen = StreamScreenTracker()
    var streamScreenTarget: StreamScreenProbe.Target? = nil
    var streamScreenTargetAt: CFTimeInterval = -1
    var relayNoticeAt: [String: CFTimeInterval] = [:]
    /// Mac speech relay (voicerelaylogic.swift, voicerelay.swift, voicerelayapp.swift): in stream
    /// passthrough the Mac records the controller mic, recognizes zh-CN and sends type_text.
    var voiceRelayMachine = VoiceRelayMachine()
    let voiceRelay = VoiceRelayController()
    var voiceRelayMode = VoiceRelayMode.remoteDictation
    var voiceRelaySessionID = 0
    var voiceRelayPreview = VoiceRelayPreviewThrottle()
    /// Re-sends listening to the PC while a remote session is quiet (PC pill 35 s safety).
    var voiceRelayKeepalive = VoiceRelayKeepalive()
    /// Local dictation on the desktop through the same speech pipeline (voicerelayapp.swift):
    /// same hybrid machine, caption on the Mac pill, text typed into the focused app.
    var localVoiceMachine = VoiceRelayMachine()
    var localVoicePreview = VoiceRelayPreviewThrottle()
    /// Re-shows the local listening pill every 5 s without updates (same rule as the PC pill).
    var localVoiceKeepalive = VoiceRelayKeepalive()
    var localVoiceEngine = VoiceLocalEngine.speech
    /// The latest accumulated transcript of the local session (the processing pill keeps it).
    var localVoiceCaption: String? = nil
    /// The current voice session (voiceRelaySessionID) is a local one: its events go to the Mac pill.
    var voiceSessionIsLocal = false

    // 144Hz 调参（PC 手感）
    let leftDeadzone = 0.09
    let rightDeadzone = 0.12
    let maxCursorSpeed = 1850.0   // logical px/s at full tilt and Wide curve
    let maxScrollSpeed = 1100.0   // px/s

    func applicationDidFinishLaunching(_ n: Notification) {
        NSApp.setActivationPolicy(.accessory)
        releaseAllModifierKeys(reason: "launch")
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        menu.delegate = self
        statusItem.menu = menu
        // AX messaging timeout, App Nap opt-out, sleep / wake / display observers (wakerecovery.swift).
        setUpHardening()

        // Launched while a stream client is already frontmost: hold off the controller's audio /
        // haptics before anything (controllersChanged, the first pulse) could open or poke them.
        // updatePause below confirms it (idempotent).
        let launchFront = NSWorkspace.shared.frontmostApplication
        if isStreamingClient(bundleID: launchFront?.bundleIdentifier, name: launchFront?.localizedName) {
            ControllerAudioManager.shared.setStreamPassthrough(true)
            FeedbackManager.shared.setStreamPassthrough(true)
        }

        GCController.shouldMonitorBackgroundEvents = true
        NotificationCenter.default.addObserver(self, selector: #selector(controllersChanged), name: .GCControllerDidConnect, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(controllersChanged), name: .GCControllerDidDisconnect, object: nil)
        GCController.startWirelessControllerDiscovery(completionHandler: nil)
        DualSenseHIDTouchReader.shared.start()
        FeedbackManager.shared.padProvider = { [weak self] in self?.feedbackPad() }
        FeedbackManager.shared.capabilitiesProvider = { [weak self] id in self?.padRegistry.entry(id)?.capabilities }
        ControllerAudioManager.shared.onDevicesChanged = { [weak self] in
            guard let self else { return }
            self.refreshPads(now: CACurrentMediaTime())
        }
        ControllerAudioManager.shared.start()
        contextProbe.onAltTabChange = { visible in log("alttab panel \(visible ? "open" : "closed")") }
        contextProbe.start()
        streamScreenProbe.start()
        refreshProbeEnvironment()
        controllersChanged()
        observeDictationState()
        edgeRelay.reloadConfig()
        setUpVoiceRelay()

        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(appActivated(_:)), name: NSWorkspace.didActivateApplicationNotification, object: nil)
        let front = NSWorkspace.shared.frontmostApplication
        frontID = front?.bundleIdentifier
        frontName = front?.localizedName
        updatePause()

        // The system prompt at most once per AccessibilityPromptPolicy.cooldown: with KeepAlive a
        // crash loop would otherwise re-open it every few seconds.
        var t = AXIsProcessTrusted()
        if !t {
            let defaults = UserDefaults.standard
            let last = defaults.object(forKey: AccessibilityPromptPolicy.defaultsKey) as? Date
            if AccessibilityPromptPolicy.shouldPrompt(lastPromptAt: last, now: Date()) {
                defaults.set(Date(), forKey: AccessibilityPromptPolicy.defaultsKey)
                let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
                t = AXIsProcessTrustedWithOptions(opts)
            } else {
                log("accessibility: not trusted; system prompt skipped (shown less than \(Int(AccessibilityPromptPolicy.cooldown)) s ago)")
            }
        }
        log("launch; accessibility trusted=\(t); controllers=\(controllers.count); front=\(frontID ?? "-")")
        logCodeSignature()

        trusted = t
        lastTrusted = t
        axTrustCache.record(t, now: CACurrentMediaTime())
        applyAccessibilityHealth()
        lastTick = CACurrentMediaTime()
        let lt = DispatchSource.makeTimerSource(flags: [], queue: .main)
        lt.schedule(deadline: .now(), repeating: 1.0 / 144.0, leeway: .microseconds(500))
        lt.setEventHandler { [weak self] in self?.tick() }
        lt.resume()
        loopTimer = lt

        log("loop started: 144Hz DispatchSourceTimer (interval \(String(format: "%.0f", 1e6/144.0))µs, leeway 500µs)")
        updateIcon()
        // Remote dictation users: ask for Microphone / Speech Recognition on the desktop, not
        // later in the middle of a stream (no-op otherwise; see VoicePermissionPolicy).
        DispatchQueue.main.asyncAfter(deadline: .now() + 5) { [weak self] in
            self?.considerVoicePermissionPrerequest(reason: "launch")
        }
    }

    func applicationWillTerminate(_ n: Notification) {
        exitEmergencyMouse(reason: "quit", notice: nil)
        releaseButtons()
        log("quit")
        LogWriter.shared.flush()
    }

    @objc func controllersChanged() {
        controllers = GCController.controllers()
        // GameController pokes a (re)connected pad with its own output reports.
        ControllerAudioManager.shared.requestHapticsRecovery(source: "controllers changed")
        refreshPads(now: CACurrentMediaTime())
        if let ds = activeDualSense() { hookDualSenseTouchpadIfNeeded(ds) } else { tp.hookedControllerID = nil }
        let dsCount = controllers.filter { ($0.extendedGamepad as? GCDualSenseGamepad) != nil || ($0.physicalInputProfile as? GCDualSenseGamepad) != nil }.count
        let tpInfo = dsCount > 0 ? " (DualSense touchpad ready: \(dsCount))" : ""
        syncFeedback()
        log("controllers: " + controllers.map { "\($0.vendorName ?? "?")[\($0.productCategory)]" }.joined(separator: ", ") + tpInfo)
    }

    @objc func appActivated(_ n: Notification) {
        let app = n.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
        frontID = app?.bundleIdentifier
        frontName = app?.localizedName
        // Coming back from System Settings (or any app switch): re-check Accessibility promptly.
        invalidateAccessibilityTrust()
        updatePause()
    }

    func updatePause() {
        if isStreamingClient(bundleID: frontID, name: frontName) {
            pausedByApp = frontName ?? frontID
            // Streaming clients own the controller. Drop any manual override so Options / paddles
            // cannot wake macOS GamepadMouseBar while Nightjar or another stream is frontmost.
            if manualOverrideActive {
                manualOverrideActive = false
                log("cleared mode override because a streaming client is frontmost")
            }
        } else {
            pausedByApp = nil
        }
        if lastLoggedPause != pausedByApp {
            log(pausedByApp == nil ? "active (front=\(frontID ?? frontName ?? "-"))" : "stream passthrough for \(pausedByApp!)")
            lastLoggedPause = pausedByApp
        }
        syncStreamPassthroughOutputs()
        // Hide / re-show the Accessibility warning HUD with the stream (no-op before the launch check).
        if axHealth.state != .unknown { applyAccessibilityHealth() }
        // Stream left mid-session: stop listening right away (the tick may not reach the relay).
        if !streamPassthrough {
            updateVoiceRelay(active: false)
            exitEmergencyMouse(reason: "stream passthrough ended", notice: nil)
        } else {
            // A stream came to the front during local dictation: nothing is typed into it.
            updateLocalVoice(available: false, leftPaddle: false, mic: false)
        }
        if pausedByApp != nil || !enabled { releaseButtons(); hideBuiltinKeyboard(reason: pausedByApp != nil ? "auto-pause" : "disabled") }
        // The console never stays over a stream.
        if pausedByApp != nil { closeConsole(reason: "stream in front") }
        // Back on the desktop after a stream: a voice permission prompt can be answered now.
        if voicePermissionWasStreaming && !streamPassthrough {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.0) { [weak self] in
                self?.considerVoicePermissionPrerequest(reason: "stream ended")
            }
        }
        voicePermissionWasStreaming = streamPassthrough
        syncFeedback()
        updateIcon()
    }

    /// The stream client needs exclusive use of the controller's USB audio device (controller audio
    /// / HD haptics): release our AUHAL output, cancel delayed re-asserts and stop all feedback the
    /// moment it is frontmost (also at launch). Idempotent, so it runs on every updatePause. On
    /// leaving, ControllerAudioManager re-asserts audio-haptics mode (.passthroughEnded), since the
    /// stream client may have left the pad in rumble emulation.
    func syncStreamPassthroughOutputs() {
        ControllerAudioManager.shared.setStreamPassthrough(streamPassthrough)
        FeedbackManager.shared.setStreamPassthrough(streamPassthrough)
    }

    /// True while a remote-streaming client is frontmost. All controller overrides are suppressed.
    var streamPassthrough: Bool { pausedByApp != nil }

    var isActive: Bool { enabled && !streamPassthrough && mouseModes.anyEnabled }

    func controllerID(_ c: GCController) -> String { gcPadID(c) }

    func controller(forID id: String?) -> GCController? {
        guard let id else { return nil }
        return controllers.first { controllerID($0) == id }
    }

    // MARK: - Per-controller state (HID pairing, seats, Fn guard, feedback target)

    func gcLooksLikeEdge(_ c: GCController) -> Bool {
        (c.vendorName ?? "").localizedCaseInsensitiveContains("edge")
            || c.productCategory.localizedCaseInsensitiveContains("edge")
    }

    func isEdgePad(_ c: GCController) -> Bool {
        DualSenseHIDTouchReader.shared.isEdge(padID: controllerID(c)) || (gcDualSenseProfile(c) != nil && gcLooksLikeEdge(c))
    }

    /// GameController view of the held buttons, in PadButtons bits.
    func gcButtonMask(_ c: GCController) -> UInt32 {
        var m: UInt32 = 0
        if let g = c.extendedGamepad {
            if g.buttonA.isPressed { m |= PadButtons.cross }
            if g.buttonB.isPressed { m |= PadButtons.circle }
            if g.buttonX.isPressed { m |= PadButtons.square }
            if g.buttonY.isPressed { m |= PadButtons.triangle }
            if g.leftShoulder.isPressed { m |= PadButtons.l1 }
            if g.rightShoulder.isPressed { m |= PadButtons.r1 }
            if g.leftThumbstickButton?.isPressed == true { m |= PadButtons.l3 }
            if g.rightThumbstickButton?.isPressed == true { m |= PadButtons.r3 }
            if g.dpad.up.isPressed { m |= PadButtons.up }
            if g.dpad.down.isPressed { m |= PadButtons.down }
            if g.dpad.left.isPressed { m |= PadButtons.left }
            if g.dpad.right.isPressed { m |= PadButtons.right }
            if g.buttonMenu.isPressed { m |= PadButtons.options }
            if g.buttonOptions?.isPressed == true { m |= PadButtons.create }
            if let ds = g as? GCDualSenseGamepad {
                if ds.touchpadButton.isPressed { m |= PadButtons.touchpadClick }
                if ds.touchpadPrimary.xAxis.value != 0 || ds.touchpadPrimary.yAxis.value != 0
                    || ds.touchpadSecondary.xAxis.value != 0 || ds.touchpadSecondary.yAxis.value != 0 {
                    m |= PadButtons.touching
                }
            }
        } else if let mg = c.microGamepad {
            if mg.buttonA.isPressed { m |= PadButtons.cross }
            if mg.buttonX.isPressed { m |= PadButtons.square }
            if mg.dpad.up.isPressed { m |= PadButtons.up }
            if mg.dpad.down.isPressed { m |= PadButtons.down }
            if mg.dpad.left.isPressed { m |= PadButtons.left }
            if mg.dpad.right.isPressed { m |= PadButtons.right }
        }
        return m
    }

    /// Identity that survives a reconnect: the HID serial (Bluetooth address) of a paired
    /// DualSense, otherwise the model. Two identical non-HID pads get "#2" from SeatManager.
    func seatStableKey(_ c: GCController) -> String {
        let id = controllerID(c)
        if let serial = DualSenseHIDTouchReader.shared.serial(padID: id) { return "hid:" + serial.lowercased() }
        if gcDualSenseProfile(c) != nil { return "ds:" + (isEdgePad(c) ? "edge" : "ds") + ":" + c.productCategory }
        return "gc:" + c.productCategory + ":" + (c.vendorName ?? "?")
    }

    func seatRank(_ c: GCController) -> Int {
        if gcDualSenseProfile(c) == nil { return 0 }
        return isEdgePad(c) ? 2 : 1
    }

    /// Once per tick and on connect / disconnect: pair DualSenses with their HID devices,
    /// update every pad's button mask and Fn guard, and run the seat rules.
    func refreshPads(now: CFTimeInterval) {
        let hid = DualSenseHIDTouchReader.shared
        var gcMasks: [String: UInt32] = [:]
        var bindPads: [HIDBindingPad] = []
        for c in controllers {
            let id = controllerID(c)
            let m = gcButtonMask(c)
            gcMasks[id] = m
            if gcDualSenseProfile(c) != nil {
                bindPads.append(HIDBindingPad(id: id, wantsEdge: gcLooksLikeEdge(c), mask: m & PadButtons.comparable))
            }
        }
        hid.updateBindings(bindPads)
        // Transport -> identity / dedup -> capabilities (padmodel.swift, padregistry.swift).
        releaseForSourceChange(padRegistry.update(controllers: controllers, now: now))

        var live = Set<String>()
        var seatPads: [SeatPad] = []
        for c in controllers {
            let id = controllerID(c)
            live.insert(id)
            let full = (gcMasks[id] ?? 0) | hid.extrasMask(padID: id)
            let previous = padMaskByID[id] ?? 0
            if full & ~previous != 0 { lastInputPadID = id }
            padMaskByID[id] = full
            var g = fnGuards[id] ?? FnGuard()
            _ = g.filter(full, fnHeld: full & PadButtons.fn != 0)
            fnGuards[id] = g
            // A shadow (same controller also visible on a better transport) holds no seat.
            if padRegistry.shadows.contains(id) { continue }
            seatPads.append(SeatPad(id: id, stableKey: padRegistry.entry(id)?.key ?? seatStableKey(c), rank: seatRank(c)))
        }
        padMaskByID = padMaskByID.filter { live.contains($0.key) }
        fnGuards = fnGuards.filter { live.contains($0.key) }
        if let last = lastInputPadID, !live.contains(last) { lastInputPadID = nil }

        let wasActive = isActive
        mouseModes.sync(seatPads, now: now)
        let summary = controllers.map { c -> String in
            let id = controllerID(c)
            let seat = mouseModes.seatNumber(id).map { "\($0)P" } ?? "?"
            return "\(seat) \(c.productCategory)=\(mouseModes.isEnabled(id) ? "mouse" : "gamepad")"
        }.joined(separator: ", ")
        if summary != lastSeatSummary {
            lastSeatSummary = summary
            log("seats: " + (summary.isEmpty ? "none" : summary))
            if wasActive != isActive {
                if !isActive { releaseButtons(); hideBuiltinKeyboard(reason: "seat change") }
                updateIcon()
            }
        }
    }

    /// Fn (FnL or FnR) is held on this controller's paired Edge.
    func fnHeld(_ c: GCController) -> Bool {
        (padMaskByID[controllerID(c)] ?? 0) & PadButtons.fn != 0
    }

    /// This button went down during an Fn hold and is held back until released.
    func fnBlocked(_ c: GCController, _ bit: UInt32) -> Bool {
        fnGuards[controllerID(c)]?.isHeldBack(bit) ?? false
    }

    /// Feedback target: the pad that pressed something last, if it is driving the mouse.
    func feedbackPad() -> GCController? {
        let mouse = mouseControllers
        if let id = lastInputPadID, let c = mouse.first(where: { controllerID($0) == id }) { return c }
        return mouse.first
    }

    /// Main-thread facts the context probe needs (NSScreen / NSRunningApplication stay on main).
    func refreshProbeEnvironment() {
        probeDisplaySizes = NSScreen.screens.map { $0.frame.size }
        probeAltTabPIDs = NSRunningApplication.runningApplications(withBundleIdentifier: "com.lwouis.alt-tab-macos").map { $0.processIdentifier }
    }

    func updateContextProbe() {
        guard isActive, trusted, !controllers.isEmpty, let front = NSWorkspace.shared.frontmostApplication else {
            contextProbe.update(target: nil)
            return
        }
        let bid = front.bundleIdentifier ?? ""
        contextProbe.update(target: ContextProbe.Target(
            frontPID: front.processIdentifier,
            frontBundleID: bid,
            watchFullscreen: AppDelegate.fullscreenVideoBundleIDs.contains(bid),
            displaySizes: probeDisplaySizes,
            altTabPIDs: probeAltTabPIDs))
    }

    func updateIcon() {
        guard let button = statusItem?.button else { return }
        // Before the first trust check (launch) axHealth.warning is false: no warning flash.
        if MenuBarIconState.resolve(trusted: !axHealth.warning, active: isActive) == .warning {
            let text = AccessibilityAlertText.title(axHealth.reason ?? .lost, chinese: PadRegistry.chinese)
            let base = NSImage(systemSymbolName: "exclamationmark.triangle.fill", accessibilityDescription: text)
            let img = base?.withSymbolConfiguration(NSImage.SymbolConfiguration(paletteColors: [.systemYellow])) ?? base
            img?.isTemplate = false
            button.image = img
            button.appearsDisabled = false
            button.alphaValue = 1.0
            button.toolTip = text
            return
        }
        let name = isActive ? "cursorarrow.motionlines" : "cursorarrow"
        let img = NSImage(systemSymbolName: name, accessibilityDescription: "Gamepad mouse")
            ?? NSImage(systemSymbolName: isActive ? "computermouse.fill" : "computermouse", accessibilityDescription: "Gamepad mouse")
        img?.isTemplate = true
        button.image = img
        button.appearsDisabled = !isActive
        button.alphaValue = isActive ? 1.0 : 0.45
        button.toolTip = nil
    }

    // MARK: - Accessibility health (P0-4 / P0-12)

    /// Pad that gets the "permission lost" buzz: the usual feedback pad, else any controller
    /// (with mouse mode off the cursor pads list is empty, but Jack still holds a controller).
    func accessibilityAlertPad() -> GCController? { feedbackPad() ?? controllers.first }

    /// Runs the AccessibilityHealth state machine on the current `trusted` value. Called at launch,
    /// on every 0.25 s housekeeping poll and when the stream passthrough state changes. Repeated
    /// calls in the same state do nothing.
    func applyAccessibilityHealth() {
        let pad = accessibilityAlertPad()
        let a = axHealth.update(trusted: trusted, streamPassthrough: streamPassthrough,
                                padAvailable: pad != nil, buttonsHeld: leftDown || rightDown)
        if a.isEmpty { return }
        if let line = a.logLine { log(line) }
        if a.releaseButtons { releaseButtons() }
        if a.flushStuckInput { flushStuckMouseButtons(); releaseAllModifierKeys(reason: "accessibility restored") }
        if a.hideAlert { DynamicIslandToast.shared.clearPersistentAlert() }
        if let reason = a.showAlert {
            DynamicIslandToast.shared.showPersistentAlert(AccessibilityAlertText.title(reason, chinese: PadRegistry.chinese))
        }
        if a.buzz {
            FeedbackManager.shared.playAccessibilityAlert(pad: pad)
            log("accessibility: warning buzz on \(pad.map { controllerID($0) } ?? "-")")
        }
        if a.updateIcon { updateIcon() }
    }

    /// After Accessibility comes back: a mouse-up we posted while untrusted may have been dropped,
    /// leaving the window server mid-drag. One stray up per button is harmless otherwise.
    func flushStuckMouseButtons() {
        let p = CGEvent(source: nil)?.location ?? .zero
        post(.leftMouseUp, p, .left)
        post(.rightMouseUp, p, .right)
        leftDown = false; rightDown = false
    }

    /// Launch log: is this build signed with the stable local identity (Accessibility survives
    /// updates) or ad-hoc (every update resets it)?
    func logCodeSignature() {
        var codeRef: SecCode?
        var staticRef: SecStaticCode?
        var requirementRef: SecRequirement?
        var textRef: CFString?
        guard SecCodeCopySelf(SecCSFlags(), &codeRef) == errSecSuccess, let code = codeRef,
              SecCodeCopyStaticCode(code, SecCSFlags(), &staticRef) == errSecSuccess, let staticCode = staticRef else {
            log("code signature: unavailable")
            return
        }
        let status = SecCodeCopyDesignatedRequirement(staticCode, SecCSFlags(), &requirementRef)
        guard status == errSecSuccess, let requirement = requirementRef,
              SecRequirementCopyString(requirement, SecCSFlags(), &textRef) == errSecSuccess, let text = textRef else {
            log("code signature: no designated requirement (status \(status); unsigned build?)")
            return
        }
        let dr = text as String
        switch SigningPolicy.classify(requirement: dr) {
        case .stable(let cn):
            log("code signature: stable local identity \"\(cn)\"; Accessibility survives updates (\(dr))")
        case .adhoc:
            log("code signature: ad-hoc (\(dr)); every update resets Accessibility. Run scripts/setup-local-signing.sh once, then reinstall")
        case .other:
            log("code signature: \(dr)")
        }
    }

    /// Slim menu bar: status, Open Control Console, Pause / Resume, Quit. Everything else lives in
    /// the console (consoleapp.swift).
    func menuNeedsUpdate(_ menu: NSMenu) {
        buildSlimMenu()
    }

    @objc func toggle() {
        if streamPassthrough {
            log("ignored menu toggle while streaming client is frontmost")
            return
        }
        enabled.toggle()
        if !enabled {
            manualOverrideActive = false
            releaseButtons()
            hideBuiltinKeyboard(reason: "manual disable")
        }
        log("manual enabled=\(enabled)")
        announceModeChange(mouseOn: isActive)
        updateIcon()
        syncFeedback()
    }
    @objc func quit() { releaseButtons(); NSApp.terminate(nil) }
    @objc func openAccessibility() {
        NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!)
    }

    // 圆形死区 + 曲线，返回单位方向 × 速度系数（0...1）
    func radial(_ x: Double, _ y: Double, deadzone: Double, curve: (Double) -> Double) -> (Double, Double, Double) {
        let r = hypot(x, y)
        if r <= deadzone || r == 0 { return (0, 0, 0) }
        let t = min(1.0, (r - deadzone) / (1.0 - deadzone))
        let f = curve(t)
        let n = min(r, 1.0) / r   // 方向归一化（r>1 时按 1 处理）
        return (x / r * n, y / r * n, f)
    }
    func leftCurve(_ t: Double) -> Double { CursorFeel.response(t, curve: responseCurve) }
    func rightCurve(_ t: Double) -> Double { pow(t, 2.0) }

    /// Active display bounds right now (empty while the TV is off / mid HDMI hotplug). The count
    /// can change between the two CGGetActiveDisplayList calls, so only what the second call
    /// actually filled in is used.
    func activeDisplayRects() -> [DisplayRect] {
        var n: UInt32 = 0
        guard CGGetActiveDisplayList(0, nil, &n) == .success, n > 0 else { return [] }
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(n))
        guard CGGetActiveDisplayList(n, &ids, &n) == .success else { return [] }
        return ids.prefix(min(Int(n), ids.count)).map { id -> DisplayRect in
            let b = CGDisplayBounds(id)
            return DisplayRect(x: Double(b.minX), y: Double(b.minY), width: Double(b.width), height: Double(b.height))
        }
    }

    /// Clamps into the display under (or nearest to) the point. No display at all (TV powered
    /// off between queries): the last known good layout, else the point unchanged. Never traps.
    func clampToDisplays(_ p: CGPoint) -> CGPoint {
        let current = activeDisplayRects()
        if current.contains(where: { $0.isUsable }) { lastGoodDisplays = current }
        let displays = DisplayClamp.effective(current: current, lastGood: lastGoodDisplays)
        let c = DisplayClamp.clamp(x: Double(p.x), y: Double(p.y), displays: displays)
        return CGPoint(x: c.x, y: c.y)
    }

    func post(_ type: CGEventType, _ p: CGPoint, _ button: CGMouseButton = .left, dx: Double = 0, dy: Double = 0) {
        guard let e = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: p, mouseButton: button) else { return }
        e.setIntegerValueField(.mouseEventDeltaX, value: Int64(dx.rounded()))
        e.setIntegerValueField(.mouseEventDeltaY, value: Int64(dy.rounded()))
        e.post(tap: .cghidEventTap)
    }

    // MARK: - 鼠标模式：□ / X = 浏览器返回（⌘[）

    func squarePressed() -> Bool {
        for c in mouseControllers {
            if let g = c.extendedGamepad, g.buttonX.isPressed, !fnBlocked(c, PadButtons.square) { return true }
        }
        return false
    }

    func checkBrowserBack() {
        let down = squarePressed()
        let wasDown = backWasDown
        backWasDown = down
        guard down, !wasDown else { return }                       // 只在按下瞬间触发一次，按住不连发
        guard isActive, trusted, !controllers.isEmpty else { return }
        guard !builtinKeyboardVisible else { return }              // 键盘模式：□ = 删除，由 handleKeyboardNav 处理
        guard !kbMouseGuard else { return }                        // 刚关闭键盘、按键还没全部松开时忽略
        let now = Date()
        guard now.timeIntervalSince(backLastFire) >= backDebounce else { return }
        backLastFire = now
        sendBrowserBack()
    }

    func sendBrowserBack(source: String = "□/X") {
        sendKeyCode(33, flags: .maskCommand)   // ⌘[
        FeedbackManager.shared.play(.click, haptic: false)
        log("browser back: ⌘[ (\(source)) front=\(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-")")
    }

    func sendBrowserForward(source: String = "touchpad") {
        sendKeyCode(30, flags: .maskCommand)   // ⌘]
        FeedbackManager.shared.play(.click, haptic: false)
        log("browser forward: ⌘] (\(source)) front=\(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-")")
    }

    // MARK: - 鼠标模式：十字键（上/下 = Page Up / Page Down，左/右 = 音量减 / 音量加）

    func resetCursorDpadGates() {
        cursorDpadUpGate.active = false
        cursorDpadDownGate.active = false
        cursorDpadLeftGate.active = false
        cursorDpadRightGate.active = false
    }

    /// 发送一次按键（可带修饰键）。
    /// 旧写法只在 keyDown/keyUp 上设置 flags，macOS 会把 ⌘/⌥/⌃/⇧ 留在「一直按住」状态，
    /// 之后所有点击都变成 ⌘+点击、窗口拖不动。这里模拟真实键盘：
    /// 修饰键按下(flagsChanged) → 按键按下 → 按键松开 → 修饰键松开(flagsChanged, flags=[])。
    func sendKeyCode(_ code: CGKeyCode, flags: CGEventFlags = []) {
        // The stroke needs ~10-20 ms of usleep gaps; never block the 144 Hz main loop with it.
        keyInjectionQueue.async { postKeyStrokeSync(code, flags: flags) }
    }

    /// Synchronous variant for code that already runs on keyInjectionQueue.
    func postKeyStroke(_ code: CGKeyCode, flags: CGEventFlags = []) {
        postKeyStrokeSync(code, flags: flags)
    }

    /// 启动时兜底：释放可能被旧版本卡住的修饰键
    func releaseAllModifierKeys(reason: String) {
        let before = CGEventSource.flagsState(.combinedSessionState)
        let src = CGEventSource(stateID: .hidSystemState)
        for k: CGKeyCode in [55, 54, 58, 61, 59, 62, 56, 60] {
            if let e = CGEvent(keyboardEventSource: src, virtualKey: k, keyDown: false) {
                e.type = .flagsChanged
                e.flags = []
                e.post(tap: .cghidEventTap)
            }
        }
        usleep(50_000)
        let after = CGEventSource.flagsState(.combinedSessionState)
        func d(_ f: CGEventFlags) -> String { "cmd=\(f.contains(.maskCommand)) opt=\(f.contains(.maskAlternate)) ctrl=\(f.contains(.maskControl)) shift=\(f.contains(.maskShift))" }
        log("modifier release (\(reason)): before \(d(before)) -> after \(d(after))")
    }

    func sendMediaKey(_ key: Int32) {
        // NX_KEYTYPE_SOUND_UP = 0, NX_KEYTYPE_SOUND_DOWN = 1
        func post(_ keyDown: Bool) {
            let flagsRaw: UInt = keyDown ? 0xA00 : 0xB00
            let data1 = Int((key << 16) | (keyDown ? (0xA << 8) : (0xB << 8)))
            if let ev = NSEvent.otherEvent(
                with: .systemDefined,
                location: .zero,
                modifierFlags: NSEvent.ModifierFlags(rawValue: flagsRaw),
                timestamp: 0,
                windowNumber: 0,
                context: nil,
                subtype: 8,
                data1: data1,
                data2: -1
            ) {
                ev.cgEvent?.post(tap: .cghidEventTap)
            }
        }
        post(true)
        post(false)
    }

    func handleCursorDpad(now: CFTimeInterval) {
        var up = false, down = false, left = false, right = false
        for c in mouseControllers {
            if let g = c.extendedGamepad {
                if g.dpad.up.isPressed { up = true }
                if g.dpad.down.isPressed { down = true }
                if g.dpad.left.isPressed { left = true }
                if g.dpad.right.isPressed { right = true }
            }
        }
        // 优先级：AltTab 面板 > 全屏视频 > 普通鼠标模式（屏幕键盘优先级最高，但键盘打开时根本不会走到这里）
        let altTab = isAltTabPanelVisible(now: now)
        let fsVideo = altTab ? false : isFullscreenVideoMode(now: now)
        let mode: CursorDpadMode = altTab ? .altTab : (fsVideo ? .fullscreenVideo : .normal)
        if mode != lastDpadMode {
            // 模式切换：清掉连发计时；如果此刻十字键还按着，必须先全部松开才按新模式响应，
            // 避免按住不放跨进/退出全屏时突然翻页、调音量或快进
            resetCursorDpadGates()
            if up || down || left || right { cursorDpadNeedsRepress = true }
            lastDpadMode = mode
            switch mode {
            case .fullscreenVideo: log("dpad mode -> fullscreenVideo (\(fullscreenVideoBundle))")
            case .altTab: log("dpad mode -> altTab")
            case .normal: log("dpad mode -> normal")
            }
        }
        if cursorDpadNeedsRepress {
            if up || down || left || right { return }
            cursorDpadNeedsRepress = false
        }
        switch mode {
        case .altTab:
            if cursorDpadUpGate.update(up, now: now, delay: 0.36, interval: 0.11) { sendKeyCode(126); FeedbackManager.shared.play(.tick, haptic: false) }       // ↑
            if cursorDpadDownGate.update(down, now: now, delay: 0.36, interval: 0.11) { sendKeyCode(125); FeedbackManager.shared.play(.tick, haptic: false) }   // ↓
            if cursorDpadLeftGate.update(left, now: now, delay: 0.34, interval: 0.09) { sendKeyCode(123); FeedbackManager.shared.play(.tick, haptic: false) }   // ←
            if cursorDpadRightGate.update(right, now: now, delay: 0.34, interval: 0.09) { sendKeyCode(124); FeedbackManager.shared.play(.tick, haptic: false) } // →
        case .fullscreenVideo:
            if cursorDpadUpGate.update(up, now: now, delay: 0.34, interval: 0.09) { sendMediaKey(0); FeedbackManager.shared.play(.tick, haptic: false) }        // 音量加
            if cursorDpadDownGate.update(down, now: now, delay: 0.34, interval: 0.09) { sendMediaKey(1); FeedbackManager.shared.play(.tick, haptic: false) }    // 音量减
            if cursorDpadLeftGate.update(left, now: now, delay: 0.36, interval: 0.12) { sendKeyCode(123); FeedbackManager.shared.play(.tick, haptic: false) }   // ← 快退
            if cursorDpadRightGate.update(right, now: now, delay: 0.36, interval: 0.12) { sendKeyCode(124); FeedbackManager.shared.play(.tick, haptic: false) } // → 快进
        case .normal:
            if cursorDpadUpGate.update(up, now: now, delay: 0.36, interval: 0.11) { sendKeyCode(116); FeedbackManager.shared.play(.tick, haptic: false) }       // PageUp
            if cursorDpadDownGate.update(down, now: now, delay: 0.36, interval: 0.11) { sendKeyCode(121); FeedbackManager.shared.play(.tick, haptic: false) }   // PageDown
            if cursorDpadLeftGate.update(left, now: now, delay: 0.34, interval: 0.09) { sendMediaKey(1); FeedbackManager.shared.play(.tick, haptic: false) }    // 音量减
            if cursorDpadRightGate.update(right, now: now, delay: 0.34, interval: 0.09) { sendMediaKey(0); FeedbackManager.shared.play(.tick, haptic: false) }  // 音量加
        }
    }

    /// 前台是否是浏览器/播放器且其窗口处于全屏（ContextProbe 在后台约每 100ms 检测一次）。
    /// 先看辅助功能 AXFullScreen（macOS 原生全屏和浏览器 HTML5 全屏都会置位），
    /// 再兜底看窗口列表里该进程有没有铺满整个显示器的普通层窗口。主线程只读缓存。
    func isFullscreenVideoMode(now: CFTimeInterval) -> Bool {
        let snap = contextProbe.snapshot
        fullscreenVideoCheckedAt = now
        fullscreenVideoCache = snap.fullscreenVideo
        if snap.fullscreenVideo { fullscreenVideoBundle = snap.fullscreenBundle }
        return snap.fullscreenVideo
    }

    /// AltTab 切换面板是否正在屏幕上（ContextProbe 在后台约每 50ms 查一次窗口列表）。
    /// 面板是 AltTab 进程的大窗口（实测约 906×595，layer 101）；关闭后不在 onScreen 列表里，菜单栏图标也不会匹配尺寸。
    func isAltTabPanelVisible(now: CFTimeInterval) -> Bool {
        altTabPanelCheckedAt = now
        altTabPanelCache = contextProbe.snapshot.altTabVisible
        return altTabPanelCache
    }

    // MARK: - 鼠标模式：L1 / R1 单独短按 + L2 / R2 扳机

    struct ShoulderSnapshot {
        var l1 = false, r1 = false, l3 = false, r3 = false
        var l2: Float = 0, r2: Float = 0
    }

    func readShoulders() -> ShoulderSnapshot {
        var s = ShoulderSnapshot()
        for c in mouseControllers {
            guard let g = c.extendedGamepad else { continue }
            if g.leftShoulder.isPressed { s.l1 = true }
            if g.rightShoulder.isPressed { s.r1 = true }
            if g.leftThumbstickButton?.isPressed == true { s.l3 = true }
            if g.rightThumbstickButton?.isPressed == true { s.r3 = true }
            s.l2 = max(s.l2, g.leftTrigger.value)
            s.r2 = max(s.r2, g.rightTrigger.value)
        }
        return s
    }

    /// 键盘打开、刚关闭键盘按键未松开、Nightjar/Moonlight 暂停或无权限时：同步按键状态但不触发
    func resetCursorShoulders() {
        let s = readShoulders()
        l1WasDown = s.l1; r1WasDown = s.r1
        l1DownAt = nil; r1DownAt = nil
        l1Canceled = true; r1Canceled = true
        l2Engaged = s.l2 >= triggerRelease
        r2Engaged = s.r2 >= triggerRelease
        let side = readSideButtons()
        createWasDown = side.create
        createDownAt = nil
        createLongFired = false
        createCanceled = true      // 已经按着的 Create 松开前不算短按/长按
        optionsWasDown = side.options
    }

    func readSideButtons() -> (create: Bool, options: Bool) {
        var create = false, options = false
        for c in mouseControllers {
            guard let g = c.extendedGamepad else { continue }
            if g.buttonOptions?.isPressed == true, !fnBlocked(c, PadButtons.create) { create = true }   // DualSense 左小键 Create
            if g.buttonMenu.isPressed, !fnBlocked(c, PadButtons.options) { options = true }             // DualSense 右小键 Options
        }
        return (create, options)
    }

    /// 鼠标模式：Create / Options 小按键。只在 tick() 的鼠标模式分支里调用
    /// （屏幕键盘打开、键盘刚关闭保护期、暂停、无权限时不会调用），不影响键盘模式里 Options = 回车。
    func handleCursorSideButtons() {
        let s = readSideButtons()
        let now = Date()

        // Create：短按松手 ⌘W。长按 2.0s 由 checkSymmetricControls 触发听写，短按保持不变。
        if s.create && !createWasDown {
            createDownAt = now
            createLongFired = false
            createCanceled = false
        }
        // Fn + Create belongs to the Edge firmware, Create + Options to the console: neither ⌘W nor
        // the Dictation hold.
        if s.create && (consoleGestureHolding || mouseControllers.contains(where: { fnHeld($0) })) { createCanceled = true }
        if s.create && !createCanceled && !createLongFired, let t = createDownAt,
           now.timeIntervalSince(t) >= createLongHold {
            createLongFired = true
            if localSpeechEnabled {
                toggleLocalVoice(source: .create)
            } else {
                toggleMacDictation(source: "create-long")
            }
        }
        if !s.create && createWasDown {
            if !createCanceled && !createLongFired, let t = createDownAt,
               now.timeIntervalSince(t) < createLongHold {
                sendKeyCode(13, flags: .maskCommand)   // ⌘W
                FeedbackManager.shared.play(.confirm)
                log("close window: ⌘W (Create short) front=\(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-")")
            }
            createDownAt = nil
            createLongFired = false
            createCanceled = false
        }
        createWasDown = s.create
    }

    /// 左右对称：左侧听写，右侧切换鼠标/手柄模式。Options 短按仍切换全屏。
    func checkSymmetricControls() {
        let hid = DualSenseHIDTouchReader.shared
        let side = readSideButtons()
        let now = Date()

        if lastPausedByApp != nil && pausedByApp == nil && manualOverrideActive {
            manualOverrideActive = false
            log("cleared mode override after streaming app exit")
        }
        lastPausedByApp = pausedByApp

        var anyLeft = false, anyMic = false, anyRight = false
        for c in mouseControllers {
            let e = hid.extras(for: c)
            anyLeft = anyLeft || e.leftPaddle
            anyMic = anyMic || e.mic
            anyRight = anyRight || e.rightPaddle
        }
        if streamPassthrough {
            if edgeRelay.isActive {
                var relayLeft = false, relayRight = false, relayMic = false
                var relayCreate = false, relayCreateBlocked = false
                for c in controllers {
                    if padRegistry.shadows.contains(controllerID(c)) { continue }
                    let e = hid.extras(for: c)
                    relayLeft = relayLeft || e.leftPaddle
                    relayRight = relayRight || e.rightPaddle
                    relayMic = relayMic || e.mic
                    if c.extendedGamepad?.buttonOptions?.isPressed == true {   // DualSense Create
                        relayCreate = true
                        // Fn + Create is the Edge firmware's, Create + Options the console's.
                        if fnHeld(c) || c.extendedGamepad?.buttonMenu.isPressed == true { relayCreateBlocked = true }
                    }
                }
                let remote = remoteDictationEnabled
                let relayNow = now.timeIntervalSinceReferenceDate
                if !relayWasStreamPassthrough {
                    relayLeftWas = relayLeft
                    // A paddle already down when passthrough began is spent, not a fresh hold.
                    _ = relayRightHold.update("relay", down: relayRight, blocked: true, now: relayNow)
                } else if !remote {
                    // Opt-out (edgeRelay.voiceMode = win-h): the PC opens Windows Voice Typing.
                    // Remote dictation (default) never sends these, or Win + H would open too.
                    if relayLeft && !relayLeftWas {
                        edgeRelay.send(.voiceDown)
                        log("edgeRelay: sent voice_down (left-paddle)")
                    }
                    if !relayLeft && relayLeftWas {
                        edgeRelay.send(.voiceUp)
                        log("edgeRelay: sent voice_up (left-paddle)")
                    }
                }
                if relayWasStreamPassthrough {
                    // Hold 0.5 s, then send once while still held. The PC runs toggle_mode
                    // immediately: the hold is only ever timed here.
                    if relayRightHold.update("relay", down: relayRight, now: relayNow) {
                        edgeRelay.send(.toggleMode)
                        log("edgeRelay: sent toggle_mode (right-paddle held \(PaddleHold.modeToggleSeconds) s)")
                    }
                }
                relayLeftWas = relayLeft
                // Seeds itself on its first active sample (held buttons are not fresh presses).
                updateVoiceRelay(active: remote, leftPaddle: relayLeft, mic: relayMic,
                                 create: relayCreate, createBlocked: relayCreateBlocked)
            } else {
                updateVoiceRelay(active: false)
            }
            updateLocalVoice(available: false, leftPaddle: false, mic: false)
            relayWasStreamPassthrough = true
            leftPaddleWasDown = anyLeft
            micWasDown = anyMic
            leftPaddlePTTStarted = false
            micPTTStarted = false
            leftPaddlePTTDownAt = nil
            micPTTDownAt = nil
            rightPaddleWasDown = anyRight
            // The stream owns the pad: a local right-paddle hold in progress is spent, so leaving
            // passthrough with the paddle still down never toggles.
            for c in controllers {
                _ = rightPaddleHold.update(controllerID(c), down: hid.extras(for: c).rightPaddle,
                                           blocked: true, now: now.timeIntervalSinceReferenceDate)
            }
            optionsWasDown = side.options
            optionsDownAt = nil
            optionsLongFired = false
            return
        }
        if relayWasStreamPassthrough { relayRightHold.reset() }
        relayWasStreamPassthrough = false
        updateVoiceRelay(active: false)

        let voiceLeft = anyLeft, voiceMic = anyMic
        if localSpeechEnabled {
            // Same hybrid PTT / tap-to-toggle as streaming, on the same speech pipeline.
            updateLocalVoice(available: isActive && accessibilityTrusted(), leftPaddle: voiceLeft, mic: voiceMic)
            leftPaddleWasDown = voiceLeft
            micWasDown = voiceMic
            leftPaddlePTTStarted = false
            micPTTStarted = false
            leftPaddlePTTDownAt = nil
            micPTTDownAt = nil
        } else {
            updateLocalVoice(available: false, leftPaddle: false, mic: false)
            handleVoiceTypingButton(down: voiceLeft, wasDown: &leftPaddleWasDown,
                                    startedSession: &leftPaddlePTTStarted, downAt: &leftPaddlePTTDownAt,
                                    source: "left-paddle")
            handleVoiceTypingButton(down: voiceMic, wasDown: &micWasDown,
                                    startedSession: &micPTTStarted, downAt: &micPTTDownAt,
                                    source: "mic")
        }

        let liveIDs = Set(controllers.map { controllerID($0) })
        optionsWasByID = optionsWasByID.filter { liveIDs.contains($0.key) }
        optionsDownByID = optionsDownByID.filter { liveIDs.contains($0.key) }
        optionsLongByID = optionsLongByID.filter { liveIDs.contains($0.key) }
        rightPaddleHold.keepOnly(liveIDs)

        for c in controllers {
            let id = controllerID(c)
            let extras = hid.extras(for: c)
            // Anti-accidental-touch: fires once when the hold reaches 0.5 s (still held); a
            // shorter press is ignored without any feedback.
            if rightPaddleHold.update(id, down: extras.rightPaddle, now: now.timeIntervalSinceReferenceDate) {
                toggleControllerMouseMode(id, source: "right-paddle-hold")
            }

            let optionsDown = c.extendedGamepad?.buttonMenu.isPressed == true
            let optWas = optionsWasByID[id] ?? false
            if builtinKeyboardVisible {
                optionsWasByID[id] = optionsDown
                optionsDownByID[id] = nil
                optionsLongByID[id] = false
                continue
            }
            if optionsDown && !optWas {
                optionsDownByID[id] = now
                optionsLongByID[id] = false
            }
            // Fn + Options belongs to the Edge firmware, Create + Options to the console: the press
            // is spent (no short, no long).
            if optionsDown && (fnHeld(c) || fnBlocked(c, PadButtons.options) || consoleGesture.isHolding(id)) { optionsLongByID[id] = true }
            if optionsDown && optionsLongByID[id] != true, let t = optionsDownByID[id],
               now.timeIntervalSince(t) >= optionsLongHold {
                optionsLongByID[id] = true
                toggleControllerMouseMode(id, source: "options-long")
            }
            if !optionsDown && optWas {
                if optionsLongByID[id] != true, let t = optionsDownByID[id],
                   now.timeIntervalSince(t) < optionsLongHold,
                   mouseModes.isEnabled(id), isActive, !builtinKeyboardVisible,
                   now.timeIntervalSince(optionsLastFire) >= optionsDebounce {
                    optionsLastFire = now
                    FeedbackManager.shared.play(.confirm, haptic: false)
                    toggleFrontmostFullscreen()
                }
                optionsDownByID[id] = nil
                optionsLongByID[id] = false
            }
            optionsWasByID[id] = optionsDown
        }
        _ = side
    }

    /// Right Back Paddle hold / Options long press. One press always does what the user expects
    /// (MouseModeToggle): mouse mode effectively off for this pad (global switch paused OR the
    /// pad's flag off) -> on; effectively on -> this pad off. Other pads keep their flags.
    func toggleControllerMouseMode(_ id: String, source: String) {
        let decision = MouseModeToggle.decide(streamPassthrough: streamPassthrough, globalEnabled: enabled,
                                              padEnabled: mouseModes.isEnabled(id))
        let turningOn: Bool
        switch decision {
        case .ignoreStreaming:
            log("ignored mode toggle via \(source) while streaming client is frontmost")
            return
        case .turnOn:
            guard mouseModes.setEnabled(id, true) != nil else {
                log("ignored mode toggle via \(source): controller \(id) has no seat")
                return
            }
            let wasPaused = !enabled
            enabled = true
            manualOverrideActive = true
            turningOn = true
            log("controller \(id) mouse mode on via \(source)" + (wasPaused ? " (global pause lifted)" : ""))
        case .turnOff:
            guard mouseModes.setEnabled(id, false) != nil else {
                log("ignored mode toggle via \(source): controller \(id) has no seat")
                return
            }
            turningOn = false
            if !mouseModes.anyEnabled {
                manualOverrideActive = false
                releaseButtons()
                hideBuiltinKeyboard(reason: "mode toggle")
                log("controller \(id) mouse mode off via \(source); no mouse controllers remain")
            } else {
                log("controller \(id) mouse mode off via \(source)")
            }
        }
        // The pad that toggled feels it, nobody else. The toast says what this pad now is.
        announceModeChange(mouseOn: turningOn, pad: controller(forID: id))
        updateIcon()
        syncFeedback()
    }

    func toggleMouseMode(source: String) {
        if streamPassthrough {
            log("ignored mode toggle via \(source) while streaming client is frontmost")
            return
        }
        if isActive {
            manualOverrideActive = false
            enabled = false
            releaseButtons()
            hideBuiltinKeyboard(reason: "mode toggle")
            log("manual toggle via \(source) -> paused")
        } else {
            enabled = true
            manualOverrideActive = true
            log("manual toggle via \(source) -> active")
        }
        announceModeChange(mouseOn: isActive)
        updateIcon()
        syncFeedback()
    }

    func announceModeChange(mouseOn: Bool, pad: GCController? = nil) {
        // Never chime or vibrate while a stream owns the controller (defence in depth: every caller
        // already returns early in stream passthrough).
        guard !streamPassthrough else { return }
        DynamicIslandToast.shared.showMode(mouseOn: mouseOn)
        FeedbackManager.shared.playModeSwitch(mouseOn: mouseOn, pad: pad)
    }

    func quitFrontmostApp() {
        let front = NSWorkspace.shared.frontmostApplication
        let bid = front?.bundleIdentifier ?? "-"
        if bid == "com.apple.finder" || bid == Bundle.main.bundleIdentifier || bid == "com.apple.loginwindow" {
            log("quit app: skipped ⌘Q (Create long) front=\(bid)")
            return
        }
        sendKeyCode(12, flags: .maskCommand)   // ⌘Q
        log("quit app: ⌘Q (Create long) front=\(bid)")
    }

    /// Options 短按：前台窗口全屏 → Esc（0.22s 后仍是原生全屏再 ⌃⌘F）；否则 ⌃⌘F 进入全屏。
    /// AX / 窗口列表查询（各带 0.2s 超时）和按键都在 keyInjectionQueue 上执行，不阻塞主循环。
    func toggleFrontmostFullscreen() {
        guard let front = NSWorkspace.shared.frontmostApplication else { return }
        let pid = front.processIdentifier
        let bid = front.bundleIdentifier ?? "-"
        let sizes = NSScreen.screens.map { $0.frame.size }
        keyInjectionQueue.async {
            if AXProbe.windowIsFullscreen(pid: pid, displaySizes: sizes, axOnly: false) {
                postKeyStrokeSync(53)   // Esc：退出网页视频 / 播放器的全屏
                log("fullscreen toggle: Esc (Options) front=\(bid)")
                keyInjectionQueue.asyncAfter(deadline: .now() + 0.22) {
                    if AXProbe.windowIsFullscreen(pid: pid, displaySizes: sizes, axOnly: true) {
                        postKeyStrokeSync(3, flags: [.maskControl, .maskCommand])   // ⌃⌘F 退出 macOS 原生全屏
                        log("fullscreen toggle: still native fullscreen, ⌃⌘F (Options) front=\(bid)")
                    }
                }
            } else {
                postKeyStrokeSync(3, flags: [.maskControl, .maskCommand])   // ⌃⌘F 进入全屏
                log("fullscreen toggle: ⌃⌘F enter (Options) front=\(bid)")
            }
        }
    }

    func handleCursorShoulders() {
        let s = readShoulders()
        let now = Date()

        // L1
        if s.l1 && !l1WasDown {
            l1DownAt = now
            l1Canceled = s.r1 || s.l3 || s.r3
        }
        if s.l1 && (s.r1 || s.l3 || s.r3) { l1Canceled = true }
        if !s.l1 && l1WasDown {
            if !l1Canceled, let t = l1DownAt, now.timeIntervalSince(t) < shoulderTapMax,
               now.timeIntervalSince(l1LastFire) >= shoulderDebounce {
                l1LastFire = now
                FeedbackManager.shared.play(.confirm)
                minimizeFocusedWindow()
            }
            l1DownAt = nil
            l1Canceled = false
        }
        l1WasDown = s.l1

        // R1
        if s.r1 && !r1WasDown {
            r1DownAt = now
            r1Canceled = s.l1 || s.l3 || s.r3
        }
        if s.r1 && (s.l1 || s.l3 || s.r3) { r1Canceled = true }
        if !s.r1 && r1WasDown {
            if !r1Canceled, let t = r1DownAt, now.timeIntervalSince(t) < shoulderTapMax,
               now.timeIntervalSince(r1LastFire) >= shoulderDebounce {
                r1LastFire = now
                FeedbackManager.shared.play(.modeChange)
                toggleAltTab()
            }
            r1DownAt = nil
            r1Canceled = false
        }
        r1WasDown = s.r1

        // L2（显示桌面切换）
        if !l2Engaged && s.l2 > triggerEngage {
            l2Engaged = true
            if now.timeIntervalSince(l2LastFire) >= l2Debounce {
                l2LastFire = now
                FeedbackManager.shared.play(.confirm)
                toggleShowDesktop()
            }
        } else if l2Engaged && s.l2 < triggerRelease {
            l2Engaged = false
        }

        // R2（播放/暂停）
        if !r2Engaged && s.r2 > triggerEngage {
            r2Engaged = true
            if now.timeIntervalSince(r2LastFire) >= r2Debounce {
                r2LastFire = now
                sendMediaKey(16)  // NX_KEYTYPE_PLAY
                FeedbackManager.shared.play(.click, haptic: false)
                log("play/pause: R2 front=\(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-")")
            }
        } else if r2Engaged && s.r2 < triggerRelease {
            r2Engaged = false
        }
    }

    func minimizeFocusedWindow() {
        sendKeyCode(46, flags: .maskCommand)   // ⌘M
        log("minimize: ⌘M (L1) front=\(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-")")
    }

    /// R1：弹出 / 切换 AltTab 窗口切换器（⌥⇥）。AltTab 已设为松开 ⌥ 不选中，面板会一直停留，
    /// 可用触控板 / ✕ 点选窗口（含已最小化的窗口），或按 R1 继续切换、○ / Esc 关闭。
    func toggleAltTab() {
        let altTabID = "com.lwouis.alt-tab-macos"
        let running = NSWorkspace.shared.runningApplications.contains { $0.bundleIdentifier == altTabID }
        if running {
            sendAltTabShortcut()
            log("alttab: ⌥⇥ (R1) front=\(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-")")
            return
        }
        let url = URL(fileURLWithPath: "/Applications/AltTab.app")
        guard FileManager.default.fileExists(atPath: url.path) else {
            toggleMissionControl()
            log("alttab: not installed, fell back to Mission Control (R1)")
            return
        }
        let cfg = NSWorkspace.OpenConfiguration()
        cfg.activates = false
        NSWorkspace.shared.openApplication(at: url, configuration: cfg) { _, err in
            if let err = err { log("alttab: launch failed \(err.localizedDescription)") }
        }
        log("alttab: not running, launching AltTab (R1)")
        // give AltTab time to register its global ⌥⇥ hotkey before sending it
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { [weak self] in
            self?.sendAltTabShortcut()
            log("alttab: ⌥⇥ after launch (R1)")
        }
    }

    func sendAltTabShortcut() {
        keyInjectionQueue.async {
            let src = CGEventSource(stateID: .hidSystemState)
            let optKey: CGKeyCode = 58   // left Option
            let tabKey: CGKeyCode = 48
            let optDown = CGEvent(keyboardEventSource: src, virtualKey: optKey, keyDown: true)
            optDown?.type = .flagsChanged
            optDown?.flags = .maskAlternate
            let tabDown = CGEvent(keyboardEventSource: src, virtualKey: tabKey, keyDown: true)
            tabDown?.flags = .maskAlternate
            let tabUp = CGEvent(keyboardEventSource: src, virtualKey: tabKey, keyDown: false)
            tabUp?.flags = .maskAlternate
            let optUp = CGEvent(keyboardEventSource: src, virtualKey: optKey, keyDown: false)
            optUp?.type = .flagsChanged
            optUp?.flags = []
            optDown?.post(tap: .cghidEventTap)
            usleep(4_000)
            tabDown?.post(tap: .cghidEventTap)
            usleep(8_000)
            tabUp?.post(tap: .cghidEventTap)
            usleep(30_000)
            optUp?.post(tap: .cghidEventTap)          // 同步松开 ⌥，不会因为异步延迟丢失
            // 兜底：若 ⌥ 仍处于按下状态，再补一次左右 Option 的松开（排在本序列之后执行）
            keyInjectionQueue.asyncAfter(deadline: .now() + 0.15) {
                if CGEventSource.flagsState(.combinedSessionState).contains(.maskAlternate) {
                    for k: CGKeyCode in [58, 61] {
                        if let e = CGEvent(keyboardEventSource: src, virtualKey: k, keyDown: false) {
                            e.type = .flagsChanged; e.flags = []; e.post(tap: .cghidEventTap)
                        }
                    }
                    log("alttab: option still held, released")
                }
            }
        }
    }

    func toggleMissionControl() {
        let url = URL(fileURLWithPath: "/System/Applications/Mission Control.app")
        if FileManager.default.fileExists(atPath: url.path) {
            NSWorkspace.shared.openApplication(at: url, configuration: NSWorkspace.OpenConfiguration()) { _, err in
                if let err = err { log("mission control: open failed \(err.localizedDescription)") }
            }
            log("mission control: opened Mission Control.app (R1)")
        } else {
            sendKeyCode(126, flags: .maskControl)   // ⌃↑
            log("mission control: ⌃↑ fallback (R1)")
        }
    }

    static let coreDockHandle: UnsafeMutableRawPointer? = dlopen("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", RTLD_NOW)
    static let coreDockSendNotification: (@convention(c) (CFString, UnsafeMutableRawPointer?) -> Int32)? = {
        guard let h = AppDelegate.coreDockHandle ?? dlopen(nil, RTLD_NOW), let p = dlsym(h, "CoreDockSendNotification") else { return nil }
        return unsafeBitCast(p, to: (@convention(c) (CFString, UnsafeMutableRawPointer?) -> Int32).self)
    }()

    func toggleShowDesktop() {
        if let f = AppDelegate.coreDockSendNotification {
            let rc = f("com.apple.showdesktop.awake" as CFString, nil)
            log("show desktop: CoreDockSendNotification rc=\(rc) (L2)")
        } else {
            sendKeyCode(103)   // F11
            log("show desktop: F11 fallback (L2)")
        }
    }

    func releaseButtons() {
        let p = CGEvent(source: nil)?.location ?? .zero
        if leftDown { post(.leftMouseUp, p, .left); leftDown = false }
        if rightDown { post(.rightMouseUp, p, .right); rightDown = false }
        scrollAccX = 0; scrollAccY = 0
        resetTouchpadState()
    }


    /// Only 1P or a controller in mouse mode can send everyone back to the desktop; a 2P playing
    /// in the stream cannot.
    func chordPressed() -> Bool {
        for c in controllers where mouseModes.isPrimary(controllerID(c)) || mouseModes.isEnabled(controllerID(c)) {
            guard let g = c.extendedGamepad,
                  let l3 = g.leftThumbstickButton, let r3 = g.rightThumbstickButton else { continue }
            if g.leftShoulder.isPressed && g.rightShoulder.isPressed && l3.isPressed && r3.isPressed { return true }
        }
        return false
    }

    func checkReturnChord() {
        let now = Date()
        guard chordPressed() else { chordStart = nil; chordFired = false; return }
        if chordStart == nil { chordStart = now }
        guard !chordFired, now >= chordCooldownUntil,
              now.timeIntervalSince(chordStart!) >= chordHold else { return }
        chordFired = true
        chordCooldownUntil = now.addingTimeInterval(chordCooldown)
        returnToDesktop()
    }

    func returnToDesktop() {
        guard let front = NSWorkspace.shared.frontmostApplication,
              isStreamingClient(bundleID: front.bundleIdentifier, name: front.localizedName, executable: front.executableURL?.lastPathComponent) else {
            log("return chord held, but front is \(NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "-") — ignored")
            return
        }
        releaseButtons()
        let id = front.bundleIdentifier ?? front.localizedName ?? "stream"
        let hidden = front.hide()
        let finder = NSWorkspace.shared.runningApplications.first { $0.bundleIdentifier == "com.apple.finder" }
        var activated = false
        if let finder = finder {
            if #available(macOS 14.0, *) { activated = finder.activate(from: front) }
            if !activated { activated = finder.activate(options: [.activateIgnoringOtherApps]) }
        }
        log("return chord: hid \(id)=\(hidden), activated Finder=\(activated)")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) { [weak self] in
            guard let self = self else { return }
            let front = NSWorkspace.shared.frontmostApplication
            self.frontID = front?.bundleIdentifier
            self.frontName = front?.localizedName
            self.updatePause()
            log("after return chord: front=\(self.frontID ?? "-")")
        }
    }


    // MARK: - 屏幕键盘（△ / Y）

    func yPressed() -> Bool {
        for c in mouseControllers {
            if let g = c.extendedGamepad, g.buttonY.isPressed, !fnBlocked(c, PadButtons.triangle) { return true }
        }
        return false
    }

    func checkKeyboardButton() {
        let down = yPressed()
        defer { yWasDown = down }
        guard down, !yWasDown else { return }          // 只在按下瞬间触发
        guard isActive else { return }                 // Nightjar / Moonlight 前台或手动关闭时不触发
        let now = Date()
        guard now.timeIntervalSince(lastKeyboardToggle) >= keyboardDebounce else { return }
        lastKeyboardToggle = now
        toggleOnScreenKeyboard(source: "△/Y")
    }

    @objc func menuToggleKeyboard() { toggleOnScreenKeyboard(source: "menu") }

    static let vkPath = "/System/Library/PrivateFrameworks/UniversalAccess.framework/Versions/A/Frameworks/UniversalAccessCore.framework/Versions/A/UniversalAccessCore"
    static let vkHandle: UnsafeMutableRawPointer? = dlopen(vkPath, RTLD_NOW)

    func keyboardIsOn() -> Bool {
        typealias F = @convention(c) () -> Bool
        guard let h = AppDelegate.vkHandle, let p = dlsym(h, "UAVirtualKeyboardIsEnabled") else { return false }
        return unsafeBitCast(p, to: F.self)()
    }


    // 内置键盘：即时显示/隐藏，不再打开系统设置
    func toggleOnScreenKeyboard(source: String) {
        if builtinKeyboardVisible {
            hideBuiltinKeyboard(reason: source)
        } else if kbShowPending {
            // Second press while the input anchor is still being read: the user changed their mind.
            cancelPendingKeyboardShow()
            log("builtin keyboard: pending show cancelled (\(source))")
        } else {
            guard isActive || source == "test" || source == "menu" else { return }
            showBuiltinKeyboard(source: source)
        }
    }

    func axAttr(_ el: AXUIElement, _ name: String) -> AnyObject? {
        var v: AnyObject?
        return AXUIElementCopyAttributeValue(el, name as CFString, &v) == .success ? v : nil
    }
    func axString(_ el: AXUIElement, _ name: String) -> String? { axAttr(el, name) as? String }
    func axChildren(_ el: AXUIElement) -> [AXUIElement] {
        (axAttr(el, kAXChildrenAttribute) as? [AXUIElement]) ?? []
    }
    func axDescendants(_ root: AXUIElement, depth: Int = 0) -> [AXUIElement] {
        if depth > 25 { return [] }
        var out: [AXUIElement] = []
        for c in axChildren(root) { out.append(c); out.append(contentsOf: axDescendants(c, depth: depth + 1)) }
        return out
    }

    func settingsApp() -> AXUIElement? {
        guard let app = NSWorkspace.shared.runningApplications.first(where: { $0.bundleIdentifier == "com.apple.systempreferences" }) else { return nil }
        let el = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(el, AXTimeouts.messaging)
        return el
    }

    func settingsElements() -> [AXUIElement] {
        guard let app = settingsApp(), let wins = axAttr(app, kAXWindowsAttribute) as? [AXUIElement] else { return [] }
        var out: [AXUIElement] = []
        for w in wins { out.append(w); out.append(contentsOf: axDescendants(w)) }
        return out
    }

    func axInt(_ el: AXUIElement, _ name: String) -> Int {
        if let n = axAttr(el, name) as? NSNumber { return n.intValue }
        return -1
    }

    func isKeyboardSwitch(_ e: AXUIElement) -> Bool {
        guard axString(e, kAXRoleAttribute) == "AXCheckBox" else { return false }
        // macOS 27：该开关的 AXTitle / AXDescription 为空，只能靠 AXIdentifier 识别
        if axString(e, kAXIdentifierAttribute) == "AX_VIRTUAL_KEYBOARD" { return true }
        let names = [axString(e, kAXTitleAttribute) ?? "", axString(e, kAXDescriptionAttribute) ?? ""]
        return names.contains { $0.contains("Accessibility Keyboard") || $0.contains("辅助功能键盘") || $0.contains("輔助使用鍵盤") }
    }


    // MARK: - 屏幕键盘位置（避免挡住输入处）

    struct InputAnchor { var rect: CGRect?; var source: String }

    static func axPoint(_ el: AXUIElement, _ name: String) -> CGPoint? {
        guard let v = AXProbe.attr(el, name), CFGetTypeID(v) == AXValueGetTypeID() else { return nil }
        var p = CGPoint.zero
        return AXValueGetValue(v as! AXValue, .cgPoint, &p) ? p : nil
    }
    static func axSize(_ el: AXUIElement, _ name: String) -> CGSize? {
        guard let v = AXProbe.attr(el, name), CFGetTypeID(v) == AXValueGetTypeID() else { return nil }
        var p = CGSize.zero
        return AXValueGetValue(v as! AXValue, .cgSize, &p) ? p : nil
    }

    /// Any thread (showBuiltinKeyboard calls it on axWorkQueue). Every AX message is bounded by
    /// the 0.25 s messaging timeout, so a hung front app costs at most ~1 s here, never the loop.
    static func captureInputAnchor() -> InputAnchor {
        let sys = AXUIElementCreateSystemWide()
        AXUIElementSetMessagingTimeout(sys, AXTimeouts.messaging)
        if let f = AXProbe.attr(sys, kAXFocusedUIElementAttribute), CFGetTypeID(f) == AXUIElementGetTypeID() {
            let fe = f as! AXUIElement
            AXUIElementSetMessagingTimeout(fe, AXTimeouts.messaging)
            if let p = axPoint(fe, kAXPositionAttribute), let sz = axSize(fe, kAXSizeAttribute), sz.width > 0, sz.height > 0, sz.height < 2000 {
                let role = (AXProbe.attr(fe, kAXRoleAttribute) as? String) ?? "?"
                return InputAnchor(rect: CGRect(origin: p, size: sz), source: "focused \(role)")
            }
            // 文本框拿不到自身 frame 时，尝试用光标范围
        }
        let m = CGEvent(source: nil)?.location ?? .zero
        return InputAnchor(rect: CGRect(x: m.x, y: m.y, width: 1, height: 1), source: "mouse")
    }

    func tick() {
        let now = CACurrentMediaTime()
        // dt is clamped for the cursor feel, which hides stalls: the watchdog sees the raw gap.
        noteTickInterval(now - lastTick, now: now)
        let dt = min(0.05, max(0.001, now - lastTick))
        lastTick = now
        refreshPads(now: now)

        if now - lastHousekeeping >= 0.25 {
            lastHousekeeping = now
            // safety: re-check frontmost app (in case a notification was missed)
            let front = NSWorkspace.shared.frontmostApplication
            if front?.bundleIdentifier != frontID || front?.localizedName != frontName {
                frontID = front?.bundleIdentifier
                frontName = front?.localizedName
                updatePause()
            }
            // Cached (AXTrustCache, 0.5 s; invalidated on activation / wake): logs a change and
            // feeds the health state machine exactly as the old per-poll check did.
            accessibilityTrusted(now: now)
            applyAccessibilityHealth()
            flushStallWatchdog(now: now)
            refreshProbeEnvironment()
            refreshVoiceRelayMode()
        }
        updateContextProbe()

        // Control Console: Create + Options 0.6 s toggles it; while open the pads drive only the console.
        checkConsoleGesture(now: now)
        if console.isOpen {
            if streamPassthrough {
                closeConsole(reason: "stream in front")
            } else {
                handleConsoleNav(now: now)
                if console.isOpen && now >= consoleRefreshAt && consoleCtl.pickerSlot == nil {
                    consoleRefreshAt = now + 0.5
                    rebuildConsole()
                }
                virtualCursor = nil; deltaAccX = 0; deltaAccY = 0; fx = 0; fy = 0
                smoothLX = 0; smoothLY = 0
                resetTouchpadState()
                resetCursorDpadGates()
                cursorDpadNeedsRepress = true
                resetCursorShoulders()
                syncFeedback()
                return
            }
        }
        checkReturnChord()
        checkSymmetricControls()
        updateEdgeRelayV2(now: now)
        handleFnShortcuts()
        checkKeyboardButton()
        checkBrowserBack()
        syncFeedback()
        guard isActive, trusted, !controllers.isEmpty else {
            // Lost Accessibility mid-drag: never leave a virtual left / right button held down.
            if !trusted && (leftDown || rightDown) { releaseButtons() }
            virtualCursor = nil; deltaAccX = 0; deltaAccY = 0
            smoothLX = 0; smoothLY = 0
            resetTouchpadState()
            resetCursorDpadGates()
            cursorDpadNeedsRepress = true
            resetCursorShoulders()
            return
        }

        // 键盘打开时：手柄直接操作键盘，暂停鼠标移动、点击与触控板
        if builtinKeyboardVisible {
            handleKeyboardNav(now: now)
            fx = 0; fy = 0; scrollAccX = 0; scrollAccY = 0
            virtualCursor = nil; deltaAccX = 0; deltaAccY = 0
            resetTouchpadState()
            resetCursorDpadGates()
            cursorDpadNeedsRepress = true
            resetCursorShoulders()
            return
        }
        if mouseGuardActive(now: now) { releaseButtons(); resetCursorDpadGates(); cursorDpadNeedsRepress = true; resetCursorShoulders(); return }

        // 鼠标模式十字键：上/下翻页，左/右调系统音量。按住 Fn 时十字键改走应用启动器。
        if fnComboSuppressing {
            resetCursorDpadGates()
            cursorDpadNeedsRepress = true
        } else {
            handleCursorDpad(now: now)
        }

        // 鼠标模式 L1/R1 单独短按、L2/R2 扳机
        handleCursorShoulders()
        handleCursorSideButtons()

        var lx = 0.0, ly = 0.0, lf = 0.0, rx = 0.0, ry = 0.0, rf = 0.0
        var bestL = 0.0, bestR = 0.0
        var a = false, b = false
        var rawLX = 0.0, rawLY = 0.0
        for c in mouseControllers {
            if let g = c.extendedGamepad {
                let x = Double(g.leftThumbstick.xAxis.value), y = Double(g.leftThumbstick.yAxis.value)
                if hypot(x, y) > hypot(rawLX, rawLY) { rawLX = x; rawLY = y }
                let sx = Double(g.rightThumbstick.xAxis.value), sy = Double(g.rightThumbstick.yAxis.value)
                let (vx, vy, sf) = radial(sx, sy, deadzone: rightDeadzone, curve: rightCurve)
                if hypot(sx, sy) > bestR { bestR = hypot(sx, sy); rx = vx * sf; ry = vy * sf; rf = sf }
                // Fn + ✕/○ belongs to the Edge firmware.
                if g.buttonA.isPressed && !fnBlocked(c, PadButtons.cross) { a = true }
                if g.buttonB.isPressed && !fnBlocked(c, PadButtons.circle) { b = true }
            } else if let m = c.microGamepad {
                // 单只 Joy-Con 等：用方向区当鼠标，A/X 左键
                let x = Double(m.dpad.xAxis.value), y = Double(m.dpad.yAxis.value)
                if hypot(x, y) > hypot(rawLX, rawLY) { rawLX = x; rawLY = y }
                if m.buttonA.isPressed { a = true }
                if m.buttonX.isPressed { b = true }
            }
        }
        smoothLX = CursorFeel.smooth(smoothLX, rawLX, dt: dt)
        smoothLY = CursorFeel.smooth(smoothLY, rawLY, dt: dt)
        let (ux, uy, f) = radial(smoothLX, smoothLY, deadzone: leftDeadzone, curve: leftCurve)
        bestL = hypot(smoothLX, smoothLY)
        lx = ux * f; ly = uy * f; lf = f
        _ = lf; _ = rf

        // PS5 DualSense 触控板（与摇杆无缝共存，无需切换模式）
        let tpOut = processTouchpad(now: now, dt: dt)

        let sysP = CGEvent(source: nil)?.location ?? .zero
        let cursorIdle = (!tp.p1Active && lx == 0 && ly == 0 && tpOut.dx == 0 && tpOut.dy == 0)
        if virtualCursor == nil
            || (cursorIdle && hypot(sysP.x - virtualCursor!.x, sysP.y - virtualCursor!.y) > 1.5)
            || hypot(sysP.x - virtualCursor!.x, sysP.y - virtualCursor!.y) > 60.0 {
            virtualCursor = sysP
            deltaAccX = 0; deltaAccY = 0
        }
        var p = virtualCursor!

        // AltTab 面板打开时：✕ = 回车确认切换，○ = Esc 关闭（不当鼠标键）；触控板轻点/按压仍是鼠标点击
        let altTabOpen = isAltTabPanelVisible(now: now)
        if altTabOpen {
            if a && !altTabCrossWasDown {
                sendKeyCode(36)   // Return
                FeedbackManager.shared.play(.confirm)
                altTabButtonGuard = true
                log("alttab: ✕ -> Return (confirm)")
            }
            if b && !altTabCircleWasDown {
                sendKeyCode(53)   // Escape
                altTabButtonGuard = true
                FeedbackManager.shared.play(.click, haptic: false)
                log("alttab: ○ -> Esc (close)")
            }
        }
        altTabCrossWasDown = a
        altTabCircleWasDown = b
        if altTabWasOpen && !altTabOpen && (a || b) { altTabButtonGuard = true }
        altTabWasOpen = altTabOpen   // AltTab 刚关闭（或被选中关闭）时 ✕/○ 仍按着
        if altTabButtonGuard && !a && !b { altTabButtonGuard = false }
        let suppressPadButtons = altTabOpen || altTabButtonGuard

        // 统一物理按键状态（A/✕ 与 触控板物理按压、B/○ 与 双指按压）
        let wantLeft = (a && !suppressPadButtons) || tpOut.leftButtonDown
        let wantRight = (b && !suppressPadButtons) || tpOut.rightButtonDown
        if wantLeft && !leftDown { post(.leftMouseDown, p, .left); leftDown = true; FeedbackManager.shared.play(.click) }
        if !wantLeft && leftDown { post(.leftMouseUp, p, .left); leftDown = false }
        if wantRight && !rightDown { post(.rightMouseDown, p, .right); rightDown = true; FeedbackManager.shared.play(.click, haptic: false) }
        if !wantRight && rightDown { post(.rightMouseUp, p, .right); rightDown = false }

        // 合并左摇杆与触控板的光标位移（按住左键或触控板时自动发 leftMouseDragged）
        var stickDx = 0.0, stickDy = 0.0
        let speed = maxCursorSpeed * CursorFeel.normalizeSpeed(cursorSpeed)
        if lx != 0 || ly != 0 {
            fx += lx * speed * dt; fy += -ly * speed * dt
            stickDx = fx.rounded(.towardZero); stickDy = fy.rounded(.towardZero)
            fx -= stickDx; fy -= stickDy
        } else { fx = 0; fy = 0 }

        let pointerMul = CursorFeel.normalizeSpeed(cursorSpeed)
        let totalDx = stickDx + tpOut.dx * pointerMul
        let totalDy = stickDy + tpOut.dy * pointerMul
        if totalDx != 0 || totalDy != 0 {
            let target = clampToDisplays(CGPoint(x: p.x + totalDx, y: p.y + totalDy))
            let adx = target.x - p.x, ady = target.y - p.y
            p = target
            virtualCursor = target
            if adx != 0 || ady != 0 {
                deltaAccX += adx; deltaAccY += ady
                let idx = deltaAccX.rounded(.towardZero); let idy = deltaAccY.rounded(.towardZero)
                deltaAccX -= idx; deltaAccY -= idy
                let type: CGEventType = leftDown ? .leftMouseDragged : (rightDown ? .rightMouseDragged : .mouseMoved)
                post(type, p, leftDown ? .left : (rightDown ? .right : .left), dx: idx, dy: idy)
            }
        }

        // 触控板轻点（单指左键 / 双指右键）
        if tpOut.tapLeftClick && !leftDown {
            post(.leftMouseDown, p, .left)
            post(.leftMouseUp, p, .left)
            FeedbackManager.shared.play(.click)
        }
        if tpOut.tapRightClick && !rightDown {
            post(.rightMouseDown, p, .right)
            post(.rightMouseUp, p, .right)
            FeedbackManager.shared.play(.click, haptic: false)
        }

        if rx != 0 || ry != 0 {
            tp.inertiaVelY = 0; tp.tpScrollAccY = 0     // 右摇杆接管滚动时立刻刹停触控板惯性
            let scrollSpeed = maxScrollSpeed * CursorFeel.normalizeSpeed(cursorSpeed)
            scrollAccY += ry * scrollSpeed * dt      // 右摇杆向上 = 向上滚动
            scrollAccX += -rx * scrollSpeed * dt
            let sy = Int32(scrollAccY.rounded(.towardZero)), sx = Int32(scrollAccX.rounded(.towardZero))
            if sy != 0 || sx != 0 {
                scrollAccY -= Double(sy); scrollAccX -= Double(sx)
                CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 2, wheel1: sy, wheel2: sx, wheel3: 0)?.post(tap: .cghidEventTap)
            }
        } else { scrollAccX = 0; scrollAccY = 0 }
    }
}

/// Single instance (P0-5): flock on ~/Library/Caches/GamepadMouseBar/instance.lock, taken before any
/// controller / event setup and held (fd never closed, O_CLOEXEC so no child inherits it) for the
/// process lifetime. The kernel releases it when the holder dies, so a stale file never blocks.
/// A holder that is still exiting is waited for (SingleInstancePolicy.waitBudget); a live one makes
/// this copy exit(0), so the LaunchAgent's KeepAlive (SuccessfulExit = false) does not respawn it.
func acquireSingleInstanceLockOrExit() -> Int32 {
    let url = SingleInstancePolicy.lockURL(home: FileManager.default.homeDirectoryForCurrentUser)
    try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
    var openErrno: Int32 = 0
    let fd = url.path.withCString { path -> Int32 in
        let r = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0o644)
        if r < 0 { openErrno = errno }
        return r
    }
    func holderPID() -> String {
        guard let s = try? String(contentsOf: url, encoding: .utf8), let pid = SingleInstancePolicy.parsePID(s) else { return "?" }
        return String(pid)
    }
    func tryLock() -> InstanceLockAttempt {
        if fd < 0 { return .failed(errno: openErrno) }
        if flock(fd, LOCK_EX | LOCK_NB) == 0 { return .acquired }
        let e = errno
        return (e == EWOULDBLOCK || e == EAGAIN) ? .heldByOther : .failed(errno: e)
    }
    let start = Date()
    var waited = false
    var attempt = tryLock()
    var decision = SingleInstancePolicy.decide(attempt, elapsed: 0)
    while case .retry(let after) = decision {
        if !waited {
            waited = true
            log("single instance: lock held by pid \(holderPID()); waiting up to \(SingleInstancePolicy.waitBudget) s for it to exit")
        }
        usleep(UInt32(after * 1_000_000))
        attempt = tryLock()
        decision = SingleInstancePolicy.decide(attempt, elapsed: Date().timeIntervalSince(start))
    }
    switch decision {
    case .run(let locked):
        if locked {
            let line = "\(getpid())\n"
            _ = ftruncate(fd, 0)
            _ = line.withCString { pwrite(fd, $0, strlen($0), 0) }
            if waited { log("single instance: previous instance exited; lock acquired (pid \(getpid()))") }
            let me = getpid()
            let others = NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? SigningPolicy.bundleID)
                .filter { $0.processIdentifier != me && !$0.isTerminated }
            if !others.isEmpty {
                // An older build without the lock (or one that is exiting). Not fatal: exiting
                // here could leave no instance at all if that copy is on its way out.
                log("single instance: warning: other copies running without the lock: pids \(others.map { String($0.processIdentifier) }.joined(separator: ", "))")
            }
        } else {
            let e: Int32
            if case .failed(let code) = attempt { e = code } else { e = 0 }
            log("single instance: could not lock \(url.path) (errno \(e): \(String(cString: strerror(e)))); running unguarded")
        }
        return fd
    case .retry:
        return fd   // unreachable: the loop above only ends on .run / .exitDuplicate
    case .exitDuplicate:
        log("single instance: GamepadMouseBar is already running (pid \(holderPID())); this copy (pid \(getpid())) exits with status 0")
        LogWriter.shared.flush()
        exit(0)
    }
}

// Crash last words first, so even a crash during startup leaves a line in the log.
installUncaughtExceptionLogger()
installCrashSignalLogger()

/// Never closed: closing it would release the lock.
let instanceLockFD = acquireSingleInstanceLockOrExit()

// Unified settings schema 3 (consolemodel.swift). Runs before AppDelegate reads any setting.
let migratedKeys = SettingsSchema.migrate(get: { UserDefaults.standard.object(forKey: $0) },
                                          set: { UserDefaults.standard.set($1, forKey: $0) })
if !migratedKeys.isEmpty { log("settings: migrated to schema \(SettingsSchema.version): \(migratedKeys.joined(separator: ", "))") }

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.run()
