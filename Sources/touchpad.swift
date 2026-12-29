import Cocoa
import GameController
import QuartzCore

// MARK: - PS5 DualSense Touchpad (Crisp Direct MacBook Feel at 144Hz)
//
// Features:
// - True physical mm/s coordinate space (DualSense pad: 52.0 mm × 23.0 mm)
// - Direct 1:1 raw delta output — zero low-pass lag, zero exponential tail, stops dead on the exact frame
// - Crisp C1-smooth MacBook acceleration curve (7.2->9.8 slow, 9.8->24.0 glide, 24.0->46.0 fast flick)
// - valueChangedHandler exact packet timestamping (real sensor dt)
// - Live menu bar sensitivity preset persisted in UserDefaults (Fine / Standard / Fast)
// - 1-finger tap -> Left Click; 2-finger tap -> Right Click
// - Physical touchpad click -> Left Click / Click-and-Drag (or Right Click when 2 fingers are on pad)
// - 2-finger vertical scroll -> pixel-level natural scrolling + smooth 144Hz exponential inertia (instant brake on touch)
// - 2-finger horizontal swipe -> Browser Back (⌘[, swipe right) / Forward (⌘], swipe left) with strict axis lock

enum TouchpadSensitivityPreset: String, CaseIterable {
    case fine = "fine"
    case standard = "standard"
    case fast = "fast"

    static let defaultsKey = SettingsSchema.touchpadSensitivity   // v2: "touchpadSensitivityPreset" (migrated)

    var menuTitle: String {
        switch self {
        case .fine: return "Fine (Mac feel)"
        case .standard: return "Standard"
        case .fast: return "Fast"
        }
    }

    var scale: Double {
        switch self {
        case .fine: return 1.0
        case .standard: return 1.3
        case .fast: return 1.65
        }
    }

    static func load() -> TouchpadSensitivityPreset {
        if let raw = UserDefaults.standard.string(forKey: defaultsKey),
           let p = TouchpadSensitivityPreset(rawValue: raw) {
            return p
        }
        return .fine
    }

    func save() {
        UserDefaults.standard.set(rawValue, forKey: Self.defaultsKey)
    }
}

struct TouchpadSample {
    let x: Double
    let y: Double
    let time: CFTimeInterval
    var newContact: Bool = false   // hardware says this is the first frame of a new finger contact (HID touch id)
}

enum TouchpadAxisLock {
    case undecided
    case vertical
    case horizontal
}

struct TouchpadOutput {
    var dx: Double = 0
    var dy: Double = 0
    var leftButtonDown: Bool = false
    var rightButtonDown: Bool = false
    var tapLeftClick: Bool = false
    var tapRightClick: Bool = false
}

struct TouchpadState {
    // Physical dimensions of PS5 DualSense touchpad: 52.0 mm wide × 23.0 mm tall
    // Normalized GCController axes span -1.0 ... +1.0 (length 2.0)
    static let halfWidthMm: Double = 26.0
    static let halfHeightMm: Double = 11.5
    static let aspectY: Double = 23.0 / 52.0

    // Hooked DualSense controller for exact packet arrival timestamps
    var hookedControllerID: ObjectIdentifier? = nil
    var primarySamples: [TouchpadSample] = []

    // Finger contact tracking with 2-tick zero-crossing grace (~13.8ms at 144Hz)
    var p1Active = false
    var p2Active = false
    var p1ZeroTicks = 0
    var p2ZeroTicks = 0
    var p1LastX: Double = 0, p1LastY: Double = 0
    var p2LastX: Double = 0, p2LastY: Double = 0
    var p1HasAnchor = false
    var p2HasAnchor = false
    var lastSampleTime: CFTimeInterval = 0

    // v16 click anti-jitter: touchdown breakout deadzone (tap-to-click)
    var p1StartX: Double = 0, p1StartY: Double = 0
    var p1MoveUnlocked: Bool = false
    static let touchdownDeadzoneMm: Double = 0.75

    // v16 click anti-jitter: physical touchpad press / release lock
    var clickFreezeUntil: TimeInterval = 0
    var clickDragUnlocked: Bool = false
    var clickOriginX: Double = 0, clickOriginY: Double = 0
    var hasClickOrigin: Bool = false

    // Gesture session (from first finger down until all fingers lift)
    var gestureActive = false
    var gestureStartTime: CFTimeInterval = 0
    var gestureMaxFingers = 0
    var gestureTravel1Mm: Double = 0
    var gestureTravel2Mm: Double = 0
    var gestureHadPhysicalClick = false
    var gestureHadScrollOrSwipe = false

    // Physical touchpad button
    var physicalBtnWasDown = false
    var physicalClickIsRight = false

    // 2-finger midpoint scroll & swipe
    var twoFingerAnchored = false
    var lastMidX: Double = 0, lastMidY: Double = 0
    var twoFingerSumX: Double = 0, twoFingerSumY: Double = 0
    var axisLock: TouchpadAxisLock = .undecided
    var twoFingerSwipeFired = false

    // Smooth 144Hz pixel scroll + inertia
    var scrollVelY: Double = 0      // px/s rolling velocity while fingers on pad
    var inertiaVelY: Double = 0     // px/s coasting velocity after fingers lift
    var tpScrollAccY: Double = 0    // sub-pixel accumulator
    var wasVerticalScrolling = false

    // Hardware-exact contact tracking via passive DualSense HID reports (touch-active bit + touch id)
    var hidSlotActive = [false, false]
    var hidSlotID = [-1, -1]
    var hidSlotX = [0.0, 0.0]
    var hidSlotY = [0.0, 0.0]
    var hidFingerSlot = -1          // slot currently driving the 1-finger cursor
    var hidWasLive = false
    var hidPendingTaps: [TouchpadOutput] = []   // taps decided inside the HID event replay
}

@inline(__always)
private func smoothstep(_ edge0: Double, _ edge1: Double, _ x: Double) -> Double {
    let t = max(0.0, min(1.0, (x - edge0) / (edge1 - edge0)))
    return t * t * (3.0 - 2.0 * t)
}

/// Crisp C1-smooth Apple MacBook pointer acceleration curve (pt per physical mm).
/// - Slow precision (0 - 18 mm/s):  7.2 -> 9.8 pt/mm  (crisp, effortless menu bar hits, never sluggish)
/// - Normal glide (18 - 75 mm/s):   9.8 -> 24.0 pt/mm (natural MacBook glide)
/// - Fast flick (75 - 200+ mm/s):  24.0 -> 46.0 pt/mm (full-screen 4K TV swipe, smoothly clamped)
@inline(__always)
private func touchpadGainPtPerMm(_ speedMmPerSec: Double) -> Double {
    let slowZone = 7.2 + 2.6 * smoothstep(0.0, 18.0, speedMmPerSec)
    let glideZone = 14.2 * smoothstep(18.0, 75.0, speedMmPerSec)
    let flickZone = 22.0 * smoothstep(75.0, 200.0, speedMmPerSec)
    return slowZone + glideZone + flickZone
}

extension AppDelegate {
    func resetTouchpadMotionPipeline() {
        tp.primarySamples.removeAll(keepingCapacity: true)
        tp.p1MoveUnlocked = false
    }

    func resetTouchpadState() {
        tp.p1Active = false
        tp.p2Active = false
        tp.p1ZeroTicks = 0
        tp.p2ZeroTicks = 0
        tp.p1HasAnchor = false
        tp.p2HasAnchor = false
        resetTouchpadMotionPipeline()
        tp.gestureActive = false
        tp.gestureMaxFingers = 0
        tp.gestureTravel1Mm = 0
        tp.gestureTravel2Mm = 0
        tp.gestureHadPhysicalClick = false
        tp.gestureHadScrollOrSwipe = false
        tp.physicalBtnWasDown = false
        tp.physicalClickIsRight = false
        tp.p1MoveUnlocked = false
        tp.p1StartX = 0
        tp.p1StartY = 0
        tp.clickFreezeUntil = 0
        tp.clickDragUnlocked = false
        tp.hasClickOrigin = false
        tp.twoFingerAnchored = false
        tp.twoFingerSumX = 0
        tp.twoFingerSumY = 0
        tp.axisLock = .undecided
        tp.twoFingerSwipeFired = false
        tp.scrollVelY = 0
        tp.inertiaVelY = 0
        tp.tpScrollAccY = 0
        tp.wasVerticalScrolling = false
    }

    /// The one DualSense that feeds the touchpad gesture engine, so contacts from two pads never
    /// mix: the current owner while it is touching, else the mouse-mode DualSense being touched,
    /// else the current owner, else the first mouse-mode DualSense.
    func activeDualSense() -> GCDualSenseGamepad? {
        var first: GCDualSenseGamepad? = nil
        var owner: GCDualSenseGamepad? = nil
        var touched: GCDualSenseGamepad? = nil
        for c in mouseControllers {
            guard let ds = gcDualSenseProfile(c) else { continue }
            if first == nil { first = ds }
            let touching = (padMaskByID[controllerID(c)] ?? 0) & PadButtons.touching != 0
            if ObjectIdentifier(ds) == tp.hookedControllerID {
                owner = ds
                if touching { return ds }
            }
            if touching && touched == nil { touched = ds }
        }
        return touched ?? owner ?? first
    }

    func hookDualSenseTouchpadIfNeeded(_ ds: GCDualSenseGamepad) {
        let id = ObjectIdentifier(ds)
        guard tp.hookedControllerID != id else { return }
        tp.hookedControllerID = id
        ds.controller?.handlerQueue = .main
        ds.touchpadPrimary.valueChangedHandler = { [weak self, weak ds] _, xValue, yValue in
            guard let self = self, let ds = ds else { return }
            guard self.isActive, self.trusted, !self.builtinKeyboardVisible else { return }
            // A pad that lost touchpad ownership keeps its handler; ignore it.
            guard self.tp.hookedControllerID == ObjectIdentifier(ds) else { return }
            // Ignore (0, 0) lift events immediately so they never enter the motion pipeline
            if xValue == 0.0 && yValue == 0.0 { return }
            // Hardware HID contact reader is authoritative when live (GC samples are only the fallback)
            if DualSenseHIDTouchReader.shared.isLive(for: ds.controller) { return }
            let sample = TouchpadSample(x: Double(xValue), y: Double(yValue), time: CACurrentMediaTime())
            if self.tp.primarySamples.count >= 16 {
                self.tp.primarySamples.removeFirst(self.tp.primarySamples.count - 15)
            }
            self.tp.primarySamples.append(sample)
        }
    }

    func processTouchpad(now: CFTimeInterval, dt: Double) -> TouchpadOutput {
        var out = TouchpadOutput()
        guard let ds = activeDualSense() else {
            tp.hookedControllerID = nil
            if tp.gestureActive || tp.inertiaVelY != 0 || tp.physicalBtnWasDown || !tp.primarySamples.isEmpty {
                resetTouchpadState()
            }
            return out
        }

        if let previous = tp.hookedControllerID, previous != ObjectIdentifier(ds) {
            // Touchpad ownership moved to another pad: start clean, like Windows TouchOwner.
            resetTouchpadState()
            tp.primarySamples.removeAll(keepingCapacity: true)
            tp.hidSlotActive = [false, false]
            tp.hidFingerSlot = -1
        }
        hookDualSenseTouchpadIfNeeded(ds)

        let samples = tp.primarySamples
        if !samples.isEmpty {
            tp.primarySamples.removeAll(keepingCapacity: true)
        }

        var raw1X = Double(ds.touchpadPrimary.xAxis.value)
        var raw1Y = Double(ds.touchpadPrimary.yAxis.value)
        var raw2X = Double(ds.touchpadSecondary.xAxis.value)
        var raw2Y = Double(ds.touchpadSecondary.yAxis.value)
        let btnDown = ds.touchpadButton.isPressed

        let hid = DualSenseHIDTouchReader.shared
        hid.start()
        let hidLive = hid.isLive(for: ds.controller)
        if hidLive != tp.hidWasLive {
            tp.hidWasLive = hidLive
            log(hidLive ? "touchpad: using hardware HID contact detection (touch-active bit + touch id)" : "touchpad: HID reports not live, falling back to GameController axes")
            resetTouchpadState()
            tp.hidSlotActive = [false, false]
            tp.hidFingerSlot = -1
        }

        var nonZeroSamples = samples.filter { $0.x != 0.0 || $0.y != 0.0 }
        var raw1NowDown = (raw1X != 0.0 || raw1Y != 0.0)
        var raw2Touch = (raw2X != 0.0 || raw2Y != 0.0)

        if hidLive {
            // Replay every hardware contact event in order (lift / new touch id / move), so even a
            // lift + re-touch inside one 144Hz tick is seen exactly.
            var batch: [TouchpadSample] = []
            for e in hid.drain(for: ds.controller) {
                let sl = e.slot
                let wasActive = tp.hidSlotActive[sl]
                let isNewContact = e.active && (!wasActive || e.touchID != tp.hidSlotID[sl])
                tp.hidSlotActive[sl] = e.active
                if e.active {
                    tp.hidSlotID[sl] = e.touchID
                    tp.hidSlotX[sl] = e.x
                    tp.hidSlotY[sl] = e.y
                }
                let activeSlots = (0..<2).filter { tp.hidSlotActive[$0] }

                if tp.hidFingerSlot == sl && (!e.active || isNewContact) {
                    // the cursor finger lifted (or its slot got a brand-new touch without a lift report)
                    hidEndCursorFinger(at: e.time, btnDown: btnDown)
                }
                if activeSlots.count >= 2 {
                    // two fingers: cursor tracking stops; 2-finger logic below uses latest positions
                    if tp.hidFingerSlot >= 0 { tp.hidFingerSlot = -1; tp.p1HasAnchor = false }
                    batch.removeAll(keepingCapacity: true)
                    if !tp.gestureActive {
                        tp.gestureActive = true
                        tp.gestureStartTime = e.time
                        tp.gestureMaxFingers = 2
                        tp.gestureTravel1Mm = 0
                        tp.gestureTravel2Mm = 0
                        tp.gestureHadPhysicalClick = btnDown
                        tp.gestureHadScrollOrSwipe = false
                    }
                    tp.gestureMaxFingers = max(tp.gestureMaxFingers, 2)
                    tp.inertiaVelY = 0
                    tp.tpScrollAccY = 0
                    continue
                }
                if e.active && tp.hidFingerSlot < 0 && activeSlots.count == 1 && !(tp.gestureActive && tp.gestureMaxFingers >= 2) {
                    // exactly one finger on the pad -> it drives the cursor; fresh anchor, zero delta
                    let fs = activeSlots[0]
                    tp.hidFingerSlot = fs
                    // keep earlier samples of this tick (movement before a lift) — the newContact flag re-anchors
                    batch.append(TouchpadSample(x: tp.hidSlotX[fs], y: tp.hidSlotY[fs], time: e.time, newContact: true))
                    if !tp.gestureActive {
                        tp.gestureActive = true
                        tp.gestureStartTime = e.time
                        tp.gestureMaxFingers = 1
                        tp.gestureTravel1Mm = 0
                        tp.gestureTravel2Mm = 0
                        tp.gestureHadPhysicalClick = btnDown
                        tp.gestureHadScrollOrSwipe = false
                        tp.scrollVelY = 0
                        tp.wasVerticalScrolling = false
                        virtualCursor = nil
                    }
                    tp.inertiaVelY = 0
                    tp.tpScrollAccY = 0
                } else if e.active && tp.hidFingerSlot == sl && !isNewContact {
                    batch.append(TouchpadSample(x: e.x, y: e.y, time: e.time))
                }
            }
            nonZeroSamples = batch
            let slots = (0..<2).filter { tp.hidSlotActive[$0] }
            tp.p1Active = slots.count >= 1
            tp.p2Active = slots.count >= 2
            raw1NowDown = tp.hidFingerSlot >= 0
            if slots.count >= 1 { raw1X = tp.hidSlotX[slots[0]]; raw1Y = tp.hidSlotY[slots[0]] }
            if raw1NowDown { raw1X = tp.hidSlotX[tp.hidFingerSlot]; raw1Y = tp.hidSlotY[tp.hidFingerSlot] }
            raw2Touch = slots.count >= 2
            if raw2Touch { raw2X = tp.hidSlotX[slots[1]]; raw2Y = tp.hidSlotY[slots[1]] }
            if slots.isEmpty { tp.p1HasAnchor = false; tp.p2HasAnchor = false }
        } else {
            let raw1Touch = raw1NowDown || !nonZeroSamples.isEmpty

            // Update finger 1 active state with 2-tick zero-crossing grace
            if raw1Touch {
                tp.p1Active = true
                tp.p1ZeroTicks = 0
            } else if tp.p1Active {
                tp.p1ZeroTicks += 1
                if tp.p1ZeroTicks >= 2 {
                    tp.p1Active = false
                    tp.p1HasAnchor = false
                    tp.p1ZeroTicks = 0
                }
            }

            // Update finger 2 active state with 2-tick zero-crossing grace
            if raw2Touch {
                tp.p2Active = true
                tp.p2ZeroTicks = 0
            } else if tp.p2Active {
                tp.p2ZeroTicks += 1
                if tp.p2ZeroTicks >= 2 {
                    tp.p2Active = false
                    tp.p2HasAnchor = false
                    tp.p2ZeroTicks = 0
                }
            }
        }

        let fingerCount = (tp.p1Active ? 1 : 0) + (tp.p2Active ? 1 : 0)

        // Instant inertia brake the moment any finger touches down
        if fingerCount > 0 && tp.inertiaVelY != 0 {
            tp.inertiaVelY = 0
            tp.tpScrollAccY = 0
        }

        // Physical touchpad button handling (supports left click-and-drag and 2-finger right click)
        if btnDown && !tp.physicalBtnWasDown {
            tp.physicalClickIsRight = (fingerCount >= 2)
            tp.gestureHadPhysicalClick = true
            tp.inertiaVelY = 0
            tp.tpScrollAccY = 0
            // v16: lock the cursor for 120ms on press; drag only starts past the click deadzone
            tp.clickFreezeUntil = now + 0.12
            tp.clickDragUnlocked = false
            tp.hasClickOrigin = false
        }
        if !btnDown && tp.physicalBtnWasDown {
            tp.physicalClickIsRight = false
            // v16: 75ms release freeze (mechanical spring-back), then resume from wherever the finger is
            tp.clickFreezeUntil = now + 0.075
            tp.clickDragUnlocked = false
            tp.hasClickOrigin = false
            tp.p1HasAnchor = false
        }
        tp.physicalBtnWasDown = btnDown

        if btnDown {
            if tp.physicalClickIsRight { out.rightButtonDown = true }
            else { out.leftButtonDown = true }
        }

        // Start a new gesture session on first finger down
        if fingerCount > 0 && !tp.gestureActive {
            tp.gestureActive = true
            tp.gestureStartTime = now
            tp.gestureMaxFingers = fingerCount
            tp.gestureTravel1Mm = 0
            tp.gestureTravel2Mm = 0
            tp.gestureHadPhysicalClick = btnDown
            tp.gestureHadScrollOrSwipe = false
            resetTouchpadMotionPipeline()
            tp.lastSampleTime = now
            tp.scrollVelY = 0
            tp.wasVerticalScrolling = false
            virtualCursor = nil
        } else if fingerCount > 0 {
            if fingerCount > tp.gestureMaxFingers {
                tp.gestureMaxFingers = fingerCount
            }
            if btnDown { tp.gestureHadPhysicalClick = true }
        }

        // Track finger 2 physical travel (for 2-finger tap detection)
        if raw2Touch {
            if tp.p2HasAnchor {
                let dxMm = (raw2X - tp.p2LastX) * TouchpadState.halfWidthMm
                let dyMm = (raw2Y - tp.p2LastY) * TouchpadState.halfHeightMm
                let distMm = hypot(dxMm, dyMm)
                if distMm <= 10.0 {
                    tp.gestureTravel2Mm += distMm
                }
            }
            tp.p2LastX = raw2X
            tp.p2LastY = raw2Y
            tp.p2HasAnchor = true
        }

        // MARK: 2-Finger Gestures (Scroll + Horizontal Back/Forward Swipe)
        if tp.p1Active && tp.p2Active {
            // Keep finger 1 anchor & travel updated for 2-finger tap detection
            if raw1NowDown {
                if tp.p1HasAnchor {
                    let dxMm = (raw1X - tp.p1LastX) * TouchpadState.halfWidthMm
                    let dyMm = (raw1Y - tp.p1LastY) * TouchpadState.halfHeightMm
                    let distMm = hypot(dxMm, dyMm)
                    if distMm <= 10.0 {
                        tp.gestureTravel1Mm += distMm
                    }
                }
                tp.p1LastX = raw1X
                tp.p1LastY = raw1Y
                tp.p1HasAnchor = true
            }

            if raw1NowDown && raw2Touch {
                let midX = 0.5 * (raw1X + raw2X)
                let midY = 0.5 * (raw1Y + raw2Y)
                if !tp.twoFingerAnchored {
                    tp.twoFingerAnchored = true
                    tp.lastMidX = midX
                    tp.lastMidY = midY
                    tp.twoFingerSumX = 0
                    tp.twoFingerSumY = 0
                    tp.axisLock = .undecided
                    tp.twoFingerSwipeFired = false
                    tp.scrollVelY = 0
                } else {
                    let mdx = midX - tp.lastMidX
                    let mdy = (midY - tp.lastMidY) * TouchpadState.aspectY
                    tp.lastMidX = midX
                    tp.lastMidY = midY

                    let mdist = hypot(mdx, mdy)
                    if mdist <= 0.35 {
                        tp.twoFingerSumX += mdx
                        tp.twoFingerSumY += mdy

                        if tp.axisLock == .undecided {
                            let ax = abs(tp.twoFingerSumX)
                            let ay = abs(tp.twoFingerSumY)
                            let total = hypot(ax, ay)
                            if total >= 0.025 {
                                if ax > ay * 1.4 {
                                    tp.axisLock = .horizontal
                                } else if ay >= ax * 1.15 || total >= 0.045 {
                                    tp.axisLock = (ay >= ax) ? .vertical : .horizontal
                                }
                            }
                        }

                        switch tp.axisLock {
                        case .vertical:
                            tp.gestureHadScrollOrSwipe = true
                            tp.wasVerticalScrolling = true
                            if abs(mdy) >= 0.0008 {
                                // Natural scrolling: fingers up (+mdy) -> content up (wheel1 < 0)
                                let speed = abs(mdy) / dt
                                let boost = 1.0 + min(0.55, speed * 0.22)
                                let px = -mdy * 920.0 * boost
                                let instVel = px / dt
                                tp.scrollVelY = 0.38 * instVel + 0.62 * tp.scrollVelY
                                tp.tpScrollAccY += px
                                let sy = Int32(tp.tpScrollAccY.rounded(.towardZero))
                                if sy != 0 {
                                    tp.tpScrollAccY -= Double(sy)
                                    CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 2, wheel1: sy, wheel2: 0, wheel3: 0)?.post(tap: .cghidEventTap)
                                }
                            } else {
                                // Fingers paused on pad: decay rolling velocity quickly so lifting after pause doesn't coast
                                tp.scrollVelY *= pow(0.001, dt)
                            }

                        case .horizontal:
                            tp.gestureHadScrollOrSwipe = true
                            if !tp.twoFingerSwipeFired && abs(tp.twoFingerSumX) >= 0.18 {
                                tp.twoFingerSwipeFired = true
                                if tp.twoFingerSumX > 0 {
                                    // Natural MacBook trackpad: 2-finger swipe right -> Back (⌘[)
                                    sendBrowserBack(source: "touchpad 2f-right")
                                } else {
                                    // Natural MacBook trackpad: 2-finger swipe left -> Forward (⌘])
                                    sendBrowserForward(source: "touchpad 2f-left")
                                }
                            }

                        case .undecided:
                            break
                        }
                    }
                }
            }
            // Suppress cursor movement during 2-finger contact
            resetTouchpadMotionPipeline()
            return out
        }

        // Transition out of 2-finger contact -> launch inertia if we were vertical scrolling
        if tp.twoFingerAnchored {
            tp.twoFingerAnchored = false
            if tp.wasVerticalScrolling && abs(tp.scrollVelY) > 120.0 {
                tp.inertiaVelY = max(-4200.0, min(4200.0, tp.scrollVelY))
            }
            tp.scrollVelY = 0
            tp.wasVerticalScrolling = false
        }

        // MARK: 1-Finger Cursor Movement (direct 1:1 raw delta, zero tail, stops on a dime)
        if tp.gestureMaxFingers == 1 && ((fingerCount == 1 && tp.p1Active) || (hidLive && fingerCount == 0 && !nonZeroSamples.isEmpty)) {
            var batch = nonZeroSamples
            if batch.isEmpty && raw1NowDown && fingerCount == 1 {
                if !tp.p1HasAnchor || raw1X != tp.p1LastX || raw1Y != tp.p1LastY {
                    batch.append(TouchpadSample(x: raw1X, y: raw1Y, time: now))
                }
            }

            let presetScale = touchpadPreset.scale
            for s in batch {
                if s.newContact || !tp.p1HasAnchor {
                    // first frame of a new hardware contact: anchor only, never emit a delta (no snap-back on clutch)
                    tp.p1LastX = s.x
                    tp.p1LastY = s.y
                    tp.p1HasAnchor = true
                    tp.lastSampleTime = s.time
                    // v16: new 1-finger contact -> restart touchdown deadzone from this point
                    tp.p1StartX = s.x
                    tp.p1StartY = s.y
                    tp.p1MoveUnlocked = false
                    if btnDown && !tp.hasClickOrigin {
                        // finger landed while the pad is already pressed: capture click origin here
                        tp.clickOriginX = s.x
                        tp.clickOriginY = s.y
                        tp.hasClickOrigin = true
                    }
                    continue
                }

                // v16 physical click press / release anti-jitter
                if btnDown {
                    if !tp.hasClickOrigin {
                        tp.clickOriginX = s.x
                        tp.clickOriginY = s.y
                        tp.hasClickOrigin = true
                        tp.p1LastX = s.x
                        tp.p1LastY = s.y
                        tp.lastSampleTime = s.time
                        continue
                    }
                    if !tp.clickDragUnlocked {
                        let dragMm = hypot((s.x - tp.clickOriginX) * TouchpadState.halfWidthMm,
                                           (s.y - tp.clickOriginY) * TouchpadState.halfHeightMm)
                        if dragMm < 1.6 || (now < tp.clickFreezeUntil && dragMm < 2.2) {
                            tp.p1LastX = s.x
                            tp.p1LastY = s.y
                            tp.lastSampleTime = s.time
                            continue
                        }
                        // intentional click-and-drag: start smoothly from here, zero jump
                        tp.clickDragUnlocked = true
                        tp.p1MoveUnlocked = true
                        tp.p1LastX = s.x
                        tp.p1LastY = s.y
                        tp.lastSampleTime = s.time
                        continue
                    }
                } else if now < tp.clickFreezeUntil {
                    // release freeze: ignore spring-back twitch
                    tp.p1LastX = s.x
                    tp.p1LastY = s.y
                    tp.lastSampleTime = s.time
                    continue
                }

                // v16 touchdown breakout deadzone (keeps tap-to-click from nudging the cursor)
                if !tp.p1MoveUnlocked {
                    let fromStartMm = hypot((s.x - tp.p1StartX) * TouchpadState.halfWidthMm,
                                            (s.y - tp.p1StartY) * TouchpadState.halfHeightMm)
                    tp.gestureTravel1Mm = max(tp.gestureTravel1Mm, fromStartMm)
                    if fromStartMm < TouchpadState.touchdownDeadzoneMm {
                        tp.p1LastX = s.x
                        tp.p1LastY = s.y
                        tp.lastSampleTime = s.time
                        continue
                    }
                    // broke out of the deadzone: start moving from here, zero jump
                    tp.p1MoveUnlocked = true
                    tp.p1LastX = s.x
                    tp.p1LastY = s.y
                    tp.lastSampleTime = s.time
                    continue
                }

                let dxMm = (s.x - tp.p1LastX) * TouchpadState.halfWidthMm
                let dyMm = -(s.y - tp.p1LastY) * TouchpadState.halfHeightMm   // screen +Y is down, DualSense +Y is up
                let distMm = hypot(dxMm, dyMm)

                // Safety net: a single-report jump faster than any real finger swipe (> 10 mm, or
                // > 3 mm right after a pause in reports) is a lift + re-touch -> re-anchor, no jump.
                let gapSinceLast = s.time - tp.lastSampleTime
                if distMm > 10.0 || (distMm > 3.0 && gapSinceLast > 0.03) {
                    // Guard against single-packet coordinate jump (e.g. finger swap / missed lift)
                    tp.p1LastX = s.x
                    tp.p1LastY = s.y
                    tp.lastSampleTime = s.time
                    continue
                }

                tp.p1LastX = s.x
                tp.p1LastY = s.y
                tp.gestureTravel1Mm += distMm

                let sensorDt = min(0.04, max(0.004, s.time - tp.lastSampleTime))
                tp.lastSampleTime = s.time

                // Ignore only sub-LSB stationary floor noise (< 0.015mm); all real movement outputs 1:1 immediately
                if distMm >= 0.015 {
                    let speedMmPerSec = distMm / sensorDt
                    let gain = touchpadGainPtPerMm(speedMmPerSec) * presetScale
                    out.dx += dxMm * gain
                    out.dy += dyMm * gain
                }
            }
        }

        // MARK: All Fingers Lifted -> Tap-to-Click Detection & Inertia Coast
        if fingerCount == 0 {
            if tp.gestureActive {
                let dur = now - tp.gestureStartTime
                if !tp.gestureHadPhysicalClick && !tp.gestureHadScrollOrSwipe {
                    if tp.gestureMaxFingers == 1 && dur < 0.20 && tp.gestureTravel1Mm < 1.3 {
                        out.tapLeftClick = true
                    } else if tp.gestureMaxFingers == 2 && dur < 0.24 && tp.gestureTravel1Mm < 1.6 && tp.gestureTravel2Mm < 1.6 {
                        out.tapRightClick = true
                    }
                }
                tp.gestureActive = false
                tp.gestureMaxFingers = 0
                tp.gestureTravel1Mm = 0
                tp.gestureTravel2Mm = 0
                tp.gestureHadPhysicalClick = false
                tp.gestureHadScrollOrSwipe = false
                resetTouchpadMotionPipeline()
            }

            // Smooth 144Hz exponential scroll inertia (~0.45-0.55s silky glide)
            if abs(tp.inertiaVelY) > 35.0 {
                tp.tpScrollAccY += tp.inertiaVelY * dt
                let sy = Int32(tp.tpScrollAccY.rounded(.towardZero))
                if sy != 0 {
                    tp.tpScrollAccY -= Double(sy)
                    CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 2, wheel1: sy, wheel2: 0, wheel3: 0)?.post(tap: .cghidEventTap)
                }
                tp.inertiaVelY *= pow(0.015, dt)
            } else if tp.inertiaVelY != 0 {
                tp.inertiaVelY = 0
                tp.tpScrollAccY = 0
            }
        }

        if !tp.hidPendingTaps.isEmpty {
            for t in tp.hidPendingTaps {
                if t.tapLeftClick { out.tapLeftClick = true }
                if t.tapRightClick { out.tapRightClick = true }
            }
            tp.hidPendingTaps.removeAll(keepingCapacity: true)
        }

        return out
    }

    /// Hardware lift of the cursor finger (HID path). If no finger remains on the pad, finish the
    /// gesture here so a lift + re-touch inside one tick still gets correct tap detection.
    func hidEndCursorFinger(at time: CFTimeInterval, btnDown: Bool) {
        tp.hidFingerSlot = -1
        let remaining = tp.hidSlotActive.filter { $0 }.count
        guard remaining == 0, tp.gestureActive else { return }
        let dur = time - tp.gestureStartTime
        if !tp.gestureHadPhysicalClick && !tp.gestureHadScrollOrSwipe && !btnDown {
            var t = TouchpadOutput()
            if tp.gestureMaxFingers == 1 && dur < 0.20 && tp.gestureTravel1Mm < 1.3 {
                t.tapLeftClick = true
                tp.hidPendingTaps.append(t)
            } else if tp.gestureMaxFingers == 2 && dur < 0.24 && tp.gestureTravel1Mm < 1.6 && tp.gestureTravel2Mm < 1.6 {
                t.tapRightClick = true
                tp.hidPendingTaps.append(t)
            }
        }
        tp.gestureActive = false
        // keep gestureMaxFingers so movement samples of this tick (before the lift) are still applied below
        tp.gestureTravel1Mm = 0
        tp.gestureTravel2Mm = 0
        tp.gestureHadPhysicalClick = false
        tp.gestureHadScrollOrSwipe = false
    }
}
