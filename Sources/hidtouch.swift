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
//
// Every HID device is paired with exactly one GCController by HIDBinder (padlogic.swift).
// Extras (Edge paddles / Fn / mic), touch events and rumble are only ever routed through that
// pairing: an Xbox pad, a Joy-Con or an unpaired DualSense never inherits another pad's HID data.

struct HidTouchEvent {
    let slot: Int
    let active: Bool
    let touchID: Int
    let x: Double      // normalized like GCController: -1 (left) ... +1 (right)
    let y: Double      // normalized like GCController: +1 (top) ... -1 (bottom)
    let time: CFTimeInterval
}

/// Per-connection id for a GCController. Shared by AppDelegate and the HID reader.
func gcPadID(_ c: GCController) -> String {
    String(UInt(bitPattern: ObjectIdentifier(c)))
}

func gcDualSenseProfile(_ c: GCController) -> GCDualSenseGamepad? {
    (c.extendedGamepad as? GCDualSenseGamepad) ?? (c.physicalInputProfile as? GCDualSenseGamepad)
}

enum RumblePattern {
    case mouseOn, gamepadMode, thock, click, voiceOn, voiceOff, appLaunch

    /// (milliseconds, right/high-frequency motor, left/low-frequency motor)
    var steps: [(Int, UInt8, UInt8)] {
        switch self {
        case .mouseOn: return [(38, 230, 95), (65, 0, 0), (52, 255, 155)]
        case .gamepadMode: return [(75, 225, 215)]
        case .thock: return [(32, 255, 85)]
        case .click: return [(24, 185, 40)]
        case .voiceOn: return [(28, 220, 60)]
        case .voiceOff: return [(30, 160, 50)]
        case .appLaunch: return [(32, 255, 85)]
        }
    }
}

final class DualSenseHIDTouchReader {
    static let shared = DualSenseHIDTouchReader()

    static let liveWindow: CFTimeInterval = 0.5
    /// HID-only buttons (paddles / mic / Fn) older than this read as released. Full reports
    /// arrive every few ms while the pad is awake, so 1 s only ever trips on a pad that went quiet.
    static let extrasStaleWindow: CFTimeInterval = 1.0
    /// Touch events older than this are dropped instead of replayed (a pad that was not the
    /// touchpad owner for a while must not replay stale contacts).
    static let eventMaxAge: CFTimeInterval = 0.25
    static let reportBufferSize = 128

    final class Device {
        let device: IOHIDDevice
        let key: String
        let bluetooth: Bool
        let productID: Int
        let serial: String
        let transportName: String
        let product: String
        let manufacturer: String
        let locationID: UInt32
        /// Bluetooth address: the HID serial on Bluetooth, feature report 0x09 on USB / DS5Dongle.
        var mac: String?
        let buffer: UnsafeMutablePointer<UInt8>
        var lastReportTime: CFTimeInterval = 0
        var mask: UInt32 = 0
        var sawEdgeBits = false
        var sawTouch = false
        var lastActive: [Bool] = [false, false]
        var lastID: [Int] = [-1, -1]
        var lastX: [Double] = [Double.nan, Double.nan]
        var lastY: [Double] = [Double.nan, Double.nan]
        var events: [HidTouchEvent] = []

        var isEdge: Bool { productID == 0x0DF2 }

        init(device: IOHIDDevice, bluetooth: Bool, productID: Int, serial: String,
             transportName: String, product: String, manufacturer: String, locationID: UInt32) {
            self.device = device
            self.key = String(UInt(bitPattern: ObjectIdentifier(device)))
            self.bluetooth = bluetooth
            self.productID = productID
            self.serial = serial
            self.transportName = transportName
            self.product = product
            self.manufacturer = manufacturer
            self.locationID = locationID
            self.buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: DualSenseHIDTouchReader.reportBufferSize)
            self.buffer.initialize(repeating: 0, count: DualSenseHIDTouchReader.reportBufferSize)
        }
    }

    private var manager: IOHIDManager?
    // Mutated on the main run loop only; the rumble queue reads Device objects it captured.
    private var devices: [Device] = []
    private let deviceLock = NSLock()
    private let rumbleQueue = DispatchQueue(label: "gamepadmousebar.dualsense.rumble")
    private let coalescer = RumbleCoalescer()
    private var binder = HIDBinder()
    private var started = false
    private var loggedFirstReport = false

    var deviceCount: Int {
        deviceLock.lock(); defer { deviceLock.unlock() }
        return devices.count
    }

    /// Any HID device delivered a full report recently.
    var isLive: Bool {
        let now = CACurrentMediaTime()
        deviceLock.lock(); defer { deviceLock.unlock() }
        return devices.contains { $0.lastReportTime > 0 && now - $0.lastReportTime < Self.liveWindow }
    }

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
            Unmanaged<DualSenseHIDTouchReader>.fromOpaque(context).takeUnretainedValue().deviceRemoved(device)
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
        if record(for: device) != nil { return }
        let transport = (IOHIDDeviceGetProperty(device, kIOHIDTransportKey as CFString) as? String) ?? "?"
        let bluetooth = transport.localizedCaseInsensitiveContains("bluetooth")
        let productID = (IOHIDDeviceGetProperty(device, kIOHIDProductIDKey as CFString) as? Int) ?? 0
        let serial = ((IOHIDDeviceGetProperty(device, kIOHIDSerialNumberKey as CFString) as? String) ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let product = (IOHIDDeviceGetProperty(device, kIOHIDProductKey as CFString) as? String) ?? ""
        let manufacturer = (IOHIDDeviceGetProperty(device, kIOHIDManufacturerKey as CFString) as? String) ?? ""
        let location = (IOHIDDeviceGetProperty(device, kIOHIDLocationIDKey as CFString) as? Int) ?? 0
        let rec = Device(device: device, bluetooth: bluetooth, productID: productID, serial: serial,
                         transportName: transport, product: product, manufacturer: manufacturer,
                         locationID: UInt32(truncatingIfNeeded: location))
        rec.mac = PadIdentity.normalizeMAC(serial) ?? (bluetooth ? nil : Self.readPairingMAC(device))
        let ctx = Unmanaged.passUnretained(self).toOpaque()
        IOHIDDeviceRegisterInputReportCallback(device, rec.buffer, CFIndex(Self.reportBufferSize), { context, _, sender, _, reportID, report, length in
            guard let context = context, sender != nil else { return }
            let hidDevice = unsafeBitCast(sender, to: IOHIDDevice.self)
            Unmanaged<DualSenseHIDTouchReader>.fromOpaque(context).takeUnretainedValue()
                .handleReport(device: hidDevice, reportID: reportID, report: report, length: length)
        }, ctx)
        deviceLock.lock()
        devices.append(rec)
        let count = devices.count
        deviceLock.unlock()
        let cls = TransportClassifier.classify(.init(transportProperty: transport, product: product, manufacturer: manufacturer))
        let pidHex = String(productID, radix: 16)
        let locationHex = String(rec.locationID, radix: 16)
        let productText = product.isEmpty ? "-" : product
        let makerText = manufacturer.isEmpty ? "-" : manufacturer
        let macText = rec.mac == nil ? "unknown" : "yes"
        let classText = cls.transport.rawValue + (cls.confirmed ? "" : " (inferred)")
        log("hid touch: DualSense attached (\(transport), pid=0x\(pidHex), product=\(productText), manufacturer=\(makerText), location=0x\(locationHex), mac=\(macText), class=\(classText)), devices=\(count)")
    }

    /// DualSense feature report 0x09 (pairing info) carries the Bluetooth address. Read once, shared
    /// (never seized), and only on USB: on Bluetooth the HID serial already is the address.
    private static func readPairingMAC(_ device: IOHIDDevice) -> String? {
        var buf = [UInt8](repeating: 0, count: 64)
        buf[0] = 0x09
        var length = CFIndex(buf.count)
        let rc = buf.withUnsafeMutableBufferPointer { ptr -> IOReturn in
            IOHIDDeviceGetReport(device, kIOHIDReportTypeFeature, 0x09, ptr.baseAddress!, &length)
        }
        guard rc == kIOReturnSuccess, length >= 6 else { return nil }
        var bytes = Array(buf.prefix(Int(length)))
        if bytes.first != 0x09 { bytes.insert(0x09, at: 0) }   // some stacks strip the report id
        return PadIdentity.macFromPairingReport(bytes)
    }

    /// Transport-level facts about the HID device paired with `padID` (for identity / capabilities).
    struct PadHIDInfo {
        let transport: String
        let product: String
        let manufacturer: String
        let locationID: UInt32
        let mac: String?
        let serial: String
        let isEdge: Bool
        let sawEdgeBits: Bool
        let sawTouch: Bool
    }

    func info(padID: String) -> PadHIDInfo? {
        guard let d = device(forPadID: padID) else { return nil }
        return PadHIDInfo(transport: d.transportName, product: d.product, manufacturer: d.manufacturer,
                          locationID: d.locationID, mac: d.mac, serial: d.serial, isEdge: d.isEdge,
                          sawEdgeBits: d.sawEdgeBits, sawTouch: d.sawTouch)
    }

    private func deviceRemoved(_ device: IOHIDDevice) {
        guard let rec = record(for: device) else { return }
        // Unregister before freeing the report buffer the callback writes into.
        IOHIDDeviceRegisterInputReportCallback(device, rec.buffer, CFIndex(Self.reportBufferSize), nil, nil)
        deviceLock.lock()
        devices.removeAll { $0 === rec }
        let count = devices.count
        deviceLock.unlock()
        coalescer.cancel(target: rec.key)
        rec.buffer.deinitialize(count: Self.reportBufferSize)
        rec.buffer.deallocate()
        log("hid touch: DualSense removed (devices=\(count))")
    }

    private func record(for device: IOHIDDevice) -> Device? {
        deviceLock.lock(); defer { deviceLock.unlock() }
        return devices.first { $0.device === device }
    }

    private func snapshot() -> [Device] {
        deviceLock.lock(); defer { deviceLock.unlock() }
        return devices
    }

    // MARK: Pairing with GameController

    /// Called once per tick on the main thread with every DualSense GCController.
    func updateBindings(_ pads: [HIDBindingPad]) {
        let devs = snapshot().map { HIDBindingDevice(key: $0.key, isEdge: $0.isEdge, mask: $0.mask & PadButtons.comparable) }
        let newly = binder.update(pads: pads, devices: devs)
        for id in newly {
            if let key = binder.device(for: id), let d = snapshot().first(where: { $0.key == key }) {
                log("hid touch: paired controller \(id) with \(d.isEdge ? "Edge" : "DualSense") HID device (\(d.bluetooth ? "bluetooth" : "usb"))")
            }
        }
    }

    private func device(forPadID id: String?) -> Device? {
        guard let id, let key = binder.device(for: id) else { return nil }
        return snapshot().first { $0.key == key }
    }

    func isBound(padID: String) -> Bool { device(forPadID: padID) != nil }

    func isEdge(padID: String) -> Bool { device(forPadID: padID)?.isEdge ?? false }

    func serial(padID: String) -> String? {
        guard let s = device(forPadID: padID)?.serial, !s.isEmpty else { return nil }
        return s
    }

    /// The paired HID device delivered a full report recently.
    func isLive(padID: String?) -> Bool {
        guard let d = device(forPadID: padID) else { return false }
        return d.lastReportTime > 0 && CACurrentMediaTime() - d.lastReportTime < Self.liveWindow
    }

    func isLive(for controller: GCController?) -> Bool {
        guard let controller else { return false }
        return isLive(padID: gcPadID(controller))
    }

    /// HID-only extras (mic / paddles / Fn) of the paired device, as PadButtons bits. 0 once the
    /// device has stopped delivering full reports (extrasStaleWindow): `mask` is only refreshed by
    /// full reports, so a pad that went quiet (sleep, BT short-report mode, wake while GC still
    /// lists the controller) must not keep a paddle / mic / Fn "held" forever.
    func extrasMask(padID: String) -> UInt32 {
        guard let d = device(forPadID: padID) else { return 0 }
        guard d.lastReportTime > 0, CACurrentMediaTime() - d.lastReportTime < Self.extrasStaleWindow else { return 0 }
        return d.mask & (PadButtons.mic | PadButtons.leftPaddle | PadButtons.rightPaddle | PadButtons.fn)
    }

    func extras(for controller: GCController) -> (mic: Bool, leftPaddle: Bool, rightPaddle: Bool, fnLeft: Bool, fnRight: Bool) {
        let m = extrasMask(padID: gcPadID(controller))
        return (m & PadButtons.mic != 0, m & PadButtons.leftPaddle != 0, m & PadButtons.rightPaddle != 0,
                m & PadButtons.fnLeft != 0, m & PadButtons.fnRight != 0)
    }

    /// Touch events of the paired device since the last drain. Unpaired pads get none.
    func drain(for controller: GCController?) -> [HidTouchEvent] {
        guard let controller, let d = device(forPadID: gcPadID(controller)) else { return [] }
        if d.events.isEmpty { return [] }
        let cutoff = CACurrentMediaTime() - Self.eventMaxAge
        let out = d.events.filter { $0.time >= cutoff }
        d.events.removeAll(keepingCapacity: true)
        return out
    }

    // MARK: Rumble (per pad, latest wins)

    /// Plays `pattern` on the HID device paired with `padID`. Returns false when that pad has no
    /// live HID device, so the caller can fall back to CoreHaptics on the same controller.
    @discardableResult
    func pulse(_ pattern: RumblePattern, padID: String?) -> Bool {
        // Stream passthrough: handled (suppressed), so the caller never falls back to CoreHaptics.
        if coalescer.isSuspended { return true }
        guard isLive(padID: padID), let d = device(forPadID: padID) else { return false }
        guard let token = coalescer.begin(target: d.key, isClick: pattern == .click, now: CACurrentMediaTime()) else {
            return true   // throttled click (or passthrough began): handled, just not played
        }
        let steps = pattern.steps
        rumbleQueue.async { [weak self] in
            guard let self else { return }
            var motorsOn = false
            // Superseded: a newer pattern takes over. Superseded by stream passthrough: no newer
            // pattern will, so only stop motors this pattern left spinning (no mode report).
            func abandon() {
                if motorsOn && self.coalescer.isSuspended { DualSenseHIDTouchReader.writeRumble(d, right: 0, left: 0) }
            }
            for (ms, right, left) in steps {
                guard self.coalescer.isCurrent(token) else { return abandon() }
                DualSenseHIDTouchReader.writeRumble(d, right: right, left: left)
                motorsOn = right != 0 || left != 0
                var remaining = ms
                while remaining > 0 {
                    let slice = min(remaining, 5)
                    usleep(useconds_t(slice * 1000))
                    remaining -= slice
                    if !self.coalescer.isCurrent(token) { return abandon() }
                }
            }
            if self.coalescer.isCurrent(token) {
                DualSenseHIDTouchReader.writeRumble(d, right: 0, left: 0)
                DualSenseHIDTouchReader.writeEnableAudioHaptics(d)
            }
        }
        return true
    }

    /// Stream passthrough: refuse new rumble and supersede running patterns on every pad. A pattern
    /// cut short writes one motors-off report (within ~5 ms) and never the audio-haptics mode report.
    func setRumbleSuspended(_ suspended: Bool) {
        guard coalescer.isSuspended != suspended else { return }
        coalescer.setSuspended(suspended)
    }

    func stopRumble(padID: String?) {
        guard !coalescer.isSuspended, let d = device(forPadID: padID) else { return }
        coalescer.cancel(target: d.key)
        rumbleQueue.async {
            DualSenseHIDTouchReader.writeRumble(d, right: 0, left: 0)
            DualSenseHIDTouchReader.writeEnableAudioHaptics(d)
        }
    }

    private static func writeRumble(_ entry: Device, right: UInt8, left: UInt8) {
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
            let crc = btCrc(bt, length: 74)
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

    @discardableResult
    private static func writeEnableAudioHaptics(_ entry: Device) -> Bool {
        guard !entry.bluetooth else { return false }
        let report = DualSenseHapticsReport.enableAudioHapticsUSB()
        let rc: IOReturn = report.withUnsafeBufferPointer { buf in
            IOHIDDeviceSetReport(entry.device, kIOHIDReportTypeOutput, 0x02, buf.baseAddress!, buf.count)
        }
        if rc != kIOReturnSuccess {
            log("hid touch: enableAudioHaptics failed rc=\(rc)")
        }
        return rc == kIOReturnSuccess
    }

    @discardableResult
    func enableAudioHaptics(padID: String?) -> Bool {
        guard !coalescer.isSuspended else { return false }   // stream passthrough owns the pad
        guard let d = device(forPadID: padID), !d.bluetooth else { return false }
        return Self.writeEnableAudioHaptics(d)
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

    // MARK: Reports

    private func handleReport(device: IOHIDDevice, reportID: UInt32, report: UnsafeMutablePointer<UInt8>, length: CFIndex) {
        guard length > 0, let rec = record(for: device) else { return }
        let b = UnsafeBufferPointer(start: report, count: length)
        let hasID = (b[0] == UInt8(truncatingIfNeeded: reportID))
        let base = hasID ? 1 : 0
        let off: Int
        let buttonsIndex: Int
        switch reportID {
        case 0x01:
            // USB full report (touch counter at payload 32). Short BT 0x01 reports (10 bytes) carry no touch data.
            guard length >= base + 40 else { return }
            off = base + 32
            buttonsIndex = base + 7
        case 0x31:
            // Bluetooth full report: payload starts after 1 header byte
            guard length >= base + 41 else { return }
            off = base + 33
            buttonsIndex = base + 8
        default:
            return
        }
        let now = CACurrentMediaTime()
        rec.lastReportTime = now
        if !loggedFirstReport {
            loggedFirstReport = true
            log("hid touch: first report id=0x\(String(reportID, radix: 16)) len=\(length) touchOffset=\(off)")
        }
        var touching = false
        for slot in 0..<2 {
            let o = off + slot * 4
            guard o + 3 < length else { break }
            let c = b[o]
            let rawX = Int(b[o + 1]) | ((Int(b[o + 2]) & 0x0F) << 8)
            let rawY = (Int(b[o + 2]) >> 4) | (Int(b[o + 3]) << 4)
            let active = (c & 0x80) == 0 && !(c == 0 && rawX == 0 && rawY == 0)
            if active { touching = true }
            let tid = Int(c & 0x7F)
            let nx = Double(rawX) / 1919.0 * 2.0 - 1.0
            let ny = 1.0 - Double(rawY) / 1079.0 * 2.0
            if active != rec.lastActive[slot] || (active && tid != rec.lastID[slot]) ||
                (active && (nx != rec.lastX[slot] || ny != rec.lastY[slot])) {
                if rec.events.count >= 256 { rec.events.removeFirst(rec.events.count - 255) }
                rec.events.append(HidTouchEvent(slot: slot, active: active, touchID: tid, x: nx, y: ny, time: now))
            }
            rec.lastActive[slot] = active
            rec.lastID[slot] = tid
            if active { rec.lastX[slot] = nx; rec.lastY[slot] = ny }
        }
        if buttonsIndex + 2 < length {
            rec.mask = PadButtons.fromHID(b0: b[buttonsIndex], b1: b[buttonsIndex + 1], b2: b[buttonsIndex + 2], touching: touching)
            if rec.mask & (PadButtons.leftPaddle | PadButtons.rightPaddle | PadButtons.fn) != 0 { rec.sawEdgeBits = true }
            if touching { rec.sawTouch = true }
        }
    }
}
