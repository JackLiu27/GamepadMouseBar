import Foundation
import GameController
import IOKit
import IOKit.hid
import QuartzCore

// MARK: - DualSense passive HID touch reader (hardware-exact finger contact)
//
// GameController's touchpadPrimary only exposes x/y and reports (0, 0) on lift, so a quick
// lift + re-touch (clutching) can look like one continuous touch and the cursor snaps back.
// The DualSense input report itself carries, for each of the 2 touch slots:
//   - contact byte: bit7 = 1 -> finger NOT touching, bit7 = 0 -> touching; bits0-6 = touch id (increments on every new touch)
//   - 12-bit X (0..1919), 12-bit Y (0..1079, top = 0)
// We open the controller NON-EXCLUSIVELY (kIOHIDOptionsTypeNone, never seize) and only listen.

struct HidTouchEvent {
    let slot: Int
    let active: Bool
    let touchID: Int
    let x: Double      // normalized like GCController: -1 (left) ... +1 (right)
    let y: Double      // normalized like GCController: +1 (top) ... -1 (bottom)
    let time: CFTimeInterval
}

final class DualSenseHIDTouchReader {
    static let shared = DualSenseHIDTouchReader()

    private var manager: IOHIDManager?
    private var buffers: [UnsafeMutablePointer<UInt8>] = []
    private var devices: [(device: IOHIDDevice, bluetooth: Bool, productID: Int)] = []
    private var extrasByDevice: [ObjectIdentifier: (mic: Bool, leftPaddle: Bool, rightPaddle: Bool, fnLeft: Bool, fnRight: Bool)] = [:]
    private var eventsByDevice: [ObjectIdentifier: [HidTouchEvent]] = [:]
    private let deviceLock = NSLock()
    private let rumbleQueue = DispatchQueue(label: "gamepadmousebar.dualsense.rumble")
    private(set) var deviceCount = 0
    private(set) var lastReportTime: CFTimeInterval = 0
    private var events: [HidTouchEvent] = []
    private var lastActiveByDevice: [ObjectIdentifier: [Bool]] = [:]
    private var lastIDByDevice: [ObjectIdentifier: [Int]] = [:]
    private var lastXByDevice: [ObjectIdentifier: [Double]] = [:]
    private var lastYByDevice: [ObjectIdentifier: [Double]] = [:]
    var rumbleDevice: IOHIDDevice?
    private var started = false
    private var loggedFirstReport = false
    private(set) var micPressed = false
    private(set) var leftPaddle = false
    private(set) var rightPaddle = false
    private(set) var fnLeft = false
    private(set) var fnRight = false

    /// HID reports arrive continuously (~60-250 Hz) while the controller is connected.
    var isLive: Bool { deviceCount > 0 && lastReportTime > 0 && (CACurrentMediaTime() - lastReportTime) < 0.5 }

    func start() {
        guard !started else { return }
        started = true
        let mgr = IOHIDManagerCreate(kCFAllocatorDefault, IOOptionBits(kIOHIDOptionsTypeNone))
        let matches: [[String: Any]] = [
            [kIOHIDVendorIDKey: 0x054C, kIOHIDProductIDKey: 0x0CE6],   // DualSense
            [kIOHIDVendorIDKey: 0x054C, kIOHIDProductIDKey: 0x0DF2],   // DualSense Edge
        ]
        IOHIDManagerSetDeviceMatchingMultiple(mgr, matches as CFArray)
        let ctx = Unmanaged.passUnretained(self).toOpaque()
        IOHIDManagerRegisterDeviceMatchingCallback(mgr, { context, _, _, device in
            guard let context = context else { return }
            Unmanaged<DualSenseHIDTouchReader>.fromOpaque(context).takeUnretainedValue().deviceAdded(device)
        }, ctx)
        IOHIDManagerRegisterDeviceRemovalCallback(mgr, { context, _, _, device in
            guard let context = context else { return }
            let me = Unmanaged<DualSenseHIDTouchReader>.fromOpaque(context).takeUnretainedValue()
            me.deviceCount = max(0, me.deviceCount - 1)
            me.deviceLock.lock()
            me.devices.removeAll { $0.device === device }
            let key = ObjectIdentifier(device)
            me.extrasByDevice.removeValue(forKey: key)
            me.eventsByDevice.removeValue(forKey: key)
            me.lastActiveByDevice.removeValue(forKey: key)
            me.lastIDByDevice.removeValue(forKey: key)
            me.lastXByDevice.removeValue(forKey: key)
            me.lastYByDevice.removeValue(forKey: key)
            me.deviceLock.unlock()
            log("hid touch: DualSense removed (devices=\(me.deviceCount))")
        }, ctx)
        IOHIDManagerScheduleWithRunLoop(mgr, CFRunLoopGetMain(), CFRunLoopMode.commonModes.rawValue)
        let rc = IOHIDManagerOpen(mgr, IOOptionBits(kIOHIDOptionsTypeNone))   // non-exclusive
        manager = mgr
        log("hid touch: passive reader started (non-exclusive), open rc=\(rc)")
    }

    private func deviceAdded(_ device: IOHIDDevice) {
        let usagePage = (IOHIDDeviceGetProperty(device, kIOHIDPrimaryUsagePageKey as CFString) as? Int) ?? 0
        let usage = (IOHIDDeviceGetProperty(device, kIOHIDPrimaryUsageKey as CFString) as? Int) ?? 0
        // Only the gamepad interface (Generic Desktop / Game Pad or Joystick)
        guard usagePage == 0x01 && (usage == 0x05 || usage == 0x04) else { return }
        let buf = UnsafeMutablePointer<UInt8>.allocate(capacity: 128)
        buffers.append(buf)
        let ctx = Unmanaged.passUnretained(self).toOpaque()
        IOHIDDeviceRegisterInputReportCallback(device, buf, 128, { context, _, sender, _, reportID, report, length in
            guard let context = context else { return }
            let hidDevice = unsafeBitCast(sender, to: IOHIDDevice.self)
            Unmanaged<DualSenseHIDTouchReader>.fromOpaque(context).takeUnretainedValue()
                .handleReport(device: hidDevice, reportID: reportID, report: report, length: length)
        }, ctx)
        deviceCount += 1
        let transport = (IOHIDDeviceGetProperty(device, kIOHIDTransportKey as CFString) as? String) ?? "?"
        let bluetooth = transport.localizedCaseInsensitiveContains("bluetooth")
        let productID = (IOHIDDeviceGetProperty(device, kIOHIDProductIDKey as CFString) as? Int) ?? 0
        deviceLock.lock()
        devices.append((device, bluetooth, productID))
        deviceLock.unlock()
        log("hid touch: DualSense attached (\(transport)), devices=\(deviceCount)")
    }

    func pulseMouseOn() {
        runRumble([(38, 230, 95), (65, 0, 0), (52, 255, 155)])
    }

    func pulseGamepadMode() {
        runRumble([(75, 225, 215)])
    }

    func pulseThock() {
        runRumble([(32, 255, 85)])
    }

    func pulseClick() {
        runRumble([(24, 185, 40)])
    }

    func pulseStop() {
        rumbleQueue.async { [weak self] in self?.writeRumble(right: 0, left: 0) }
    }

    private func runRumble(_ steps: [(Int, UInt8, UInt8)]) {
        rumbleQueue.async { [weak self] in
            guard let self else { return }
            for (ms, right, left) in steps {
                self.writeRumble(right: right, left: left)
                usleep(useconds_t(ms * 1000))
            }
            self.writeRumble(right: 0, left: 0)
        }
    }

    private func writeRumble(right: UInt8, left: UInt8) {
        deviceLock.lock()
        let snapshot = devices
        deviceLock.unlock()
        let targets: [(device: IOHIDDevice, bluetooth: Bool, productID: Int)]
        if let rumbleDevice {
            targets = snapshot.filter { $0.device === rumbleDevice }
        } else if let first = snapshot.first {
            targets = [first]
        } else {
            targets = []
        }
        for entry in targets {
            if entry.bluetooth {
                var bt = [UInt8](repeating: 0, count: 78)
                bt[0] = 0x31
                bt[1] = 0x02
                // Common block starts at byte 2 for this working Bluetooth framing.
                bt[2] = 0x03 // valid_flag0: rumble motors
                bt[3] = 0x40 // valid_flag1: vibration attenuation enable
                bt[4] = right
                bt[5] = left
                bt[38] = 0x00 // motor_power_reduction: full power
                bt[40] = 0x04 // valid_flag2: COMPATIBLE_VIBRATION2
                let crc = Self.btCrc(bt, length: 74)
                bt[74] = UInt8(crc & 0xFF)
                bt[75] = UInt8((crc >> 8) & 0xFF)
                bt[76] = UInt8((crc >> 16) & 0xFF)
                bt[77] = UInt8((crc >> 24) & 0xFF)
                bt.withUnsafeBufferPointer { buf in
                    _ = IOHIDDeviceSetReport(entry.device, kIOHIDReportTypeOutput, 0x31, buf.baseAddress!, buf.count)
                }
            } else {
                var usb = [UInt8](repeating: 0, count: 63)
                usb[0] = 0x02
                usb[1] = 0x03
                usb[2] = 0x40 // valid_flag1: vibration attenuation enable
                usb[3] = right
                usb[4] = left
                usb[37] = 0x00 // motor_power_reduction: full power
                usb[39] = 0x04 // valid_flag2: COMPATIBLE_VIBRATION2
                usb.withUnsafeBufferPointer { buf in
                    _ = IOHIDDeviceSetReport(entry.device, kIOHIDReportTypeOutput, 0x02, buf.baseAddress!, buf.count)
                }
            }
        }
    }

    private static func btCrc(_ report: [UInt8], length: Int) -> UInt32 {
        var crc: UInt32 = 0xFFFFFFFF
        crc = crcStep(crc, 0xA2)
        for i in 0..<length { crc = crcStep(crc, report[i]) }
        return crc ^ 0xFFFFFFFF
    }

    private static func crcStep(_ crc: UInt32, _ byte: UInt8) -> UInt32 {
        var c = crc ^ UInt32(byte)
        for _ in 0..<8 {
            c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320 : (c >> 1)
        }
        return c
    }

    func extras(for controller: GCController) -> (mic: Bool, leftPaddle: Bool, rightPaddle: Bool, fnLeft: Bool, fnRight: Bool) {
        guard let device = hidDevice(for: controller) else {
            return (micPressed, leftPaddle, rightPaddle, fnLeft, fnRight)
        }
        return extrasByDevice[ObjectIdentifier(device)] ?? (false, false, false, false, false)
    }

    func hidDevice(for controller: GCController) -> IOHIDDevice? {
        deviceLock.lock()
        let snapshot = devices
        deviceLock.unlock()
        guard !snapshot.isEmpty else { return nil }
        let wantsEdge = (controller.vendorName ?? "").localizedCaseInsensitiveContains("edge")
            || (controller.productCategory).localizedCaseInsensitiveContains("edge")
        let matched = snapshot.filter { wantsEdge ? $0.productID == 0x0DF2 : $0.productID == 0x0CE6 }
        if matched.count == 1 { return matched[0].device }
        if snapshot.count == 1 { return snapshot[0].device }
        let duals = controllersMatchingDualSense()
        if let idx = duals.firstIndex(where: { $0 === controller }), idx < snapshot.count {
            return snapshot[idx].device
        }
        return matched.first?.device ?? snapshot.first?.device
    }

    private func controllersMatchingDualSense() -> [GCController] {
        GCController.controllers().filter {
            ($0.extendedGamepad as? GCDualSenseGamepad) != nil || ($0.physicalInputProfile as? GCDualSenseGamepad) != nil
        }
    }

    private func handleReport(device: IOHIDDevice, reportID: UInt32, report: UnsafeMutablePointer<UInt8>, length: CFIndex) {
        guard length > 0 else { return }
        let b = UnsafeBufferPointer(start: report, count: length)
        let hasID = (b[0] == UInt8(truncatingIfNeeded: reportID))
        let base = hasID ? 1 : 0
        var off: Int
        switch reportID {
        case 0x01:
            // USB full report (touch counter at payload 32). Short BT 0x01 reports (10 bytes) carry no touch data.
            guard length >= base + 40 else { return }
            off = base + 32
        case 0x31:
            // Bluetooth full report: payload starts after 1 header byte
            guard length >= base + 41 else { return }
            off = base + 33
        default:
            return
        }
        let buttons2Index: Int
        switch reportID {
        case 0x01: buttons2Index = base + 9
        case 0x31: buttons2Index = base + 10
        default: buttons2Index = -1
        }
        if buttons2Index >= 0 && buttons2Index < length {
            let b2 = b[buttons2Index]
            let extras = (
                mic: (b2 & 0x04) != 0,
                leftPaddle: (b2 & 0x40) != 0,
                rightPaddle: (b2 & 0x80) != 0,
                fnLeft: (b2 & 0x10) != 0,
                fnRight: (b2 & 0x20) != 0
            )
            extrasByDevice[ObjectIdentifier(device)] = extras
            micPressed = extrasByDevice.values.contains { $0.mic }
            fnLeft = extrasByDevice.values.contains { $0.fnLeft }
            fnRight = extrasByDevice.values.contains { $0.fnRight }
            leftPaddle = extrasByDevice.values.contains { $0.leftPaddle }
            rightPaddle = extrasByDevice.values.contains { $0.rightPaddle }
        }
        let now = CACurrentMediaTime()
        lastReportTime = now
        if !loggedFirstReport {
            loggedFirstReport = true
            log("hid touch: first report id=0x\(String(reportID, radix: 16)) len=\(length) touchOffset=\(off)")
        }
        for slot in 0..<2 {
            let o = off + slot * 4
            guard o + 3 < length else { break }
            let c = b[o]
            let rawX = Int(b[o + 1]) | ((Int(b[o + 2]) & 0x0F) << 8)
            let rawY = (Int(b[o + 2]) >> 4) | (Int(b[o + 3]) << 4)
            let active = (c & 0x80) == 0 && !(c == 0 && rawX == 0 && rawY == 0)
            let tid = Int(c & 0x7F)
            let nx = Double(rawX) / 1919.0 * 2.0 - 1.0
            let ny = 1.0 - Double(rawY) / 1079.0 * 2.0
            let key = ObjectIdentifier(device)
            var lastActive = lastActiveByDevice[key] ?? [false, false]
            var lastID = lastIDByDevice[key] ?? [-1, -1]
            var lastX = lastXByDevice[key] ?? [Double.nan, Double.nan]
            var lastY = lastYByDevice[key] ?? [Double.nan, Double.nan]
            if active != lastActive[slot] || (active && tid != lastID[slot]) ||
                (active && (nx != lastX[slot] || ny != lastY[slot])) {
                if events.count >= 256 { events.removeFirst(events.count - 255) }
                let event = HidTouchEvent(slot: slot, active: active, touchID: tid, x: nx, y: ny, time: now)
                events.append(event)
                var bucket = eventsByDevice[key] ?? []
                if bucket.count >= 256 { bucket.removeFirst(bucket.count - 255) }
                bucket.append(event)
                eventsByDevice[key] = bucket
            }
            lastActive[slot] = active
            lastID[slot] = tid
            if active { lastX[slot] = nx; lastY[slot] = ny }
            lastActiveByDevice[key] = lastActive
            lastIDByDevice[key] = lastID
            lastXByDevice[key] = lastX
            lastYByDevice[key] = lastY
        }
    }

    func drain() -> [HidTouchEvent] {
        if events.isEmpty { return [] }
        let e = events
        events.removeAll(keepingCapacity: true)
        eventsByDevice.removeAll(keepingCapacity: true)
        return e
    }

    func drain(for controller: GCController?) -> [HidTouchEvent] {
        guard let controller, let device = hidDevice(for: controller) else { return drain() }
        let key = ObjectIdentifier(device)
        let bucket = eventsByDevice[key] ?? []
        eventsByDevice[key] = []
        events.removeAll { ev in bucket.contains { $0.time == ev.time && $0.slot == ev.slot && $0.touchID == ev.touchID } }
        return bucket
    }
}
