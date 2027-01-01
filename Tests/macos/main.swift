import Foundation

// Unit tests for the pure macOS logic (Foundation only). Run: bash scripts/test-macos.sh
// Compiled together with Sources/controllerlock.swift, Sources/padlogic.swift, Sources/cursor.swift.

var checks = 0
var failures = 0
var current = ""

func expect(_ condition: @autoclosure () -> Bool, _ message: String = "", line: UInt = #line) {
    checks += 1
    if !condition() {
        failures += 1
        print("  FAIL [\(current)] line \(line) \(message)")
    }
}

func test(_ name: String, _ body: () -> Void) {
    current = name
    body()
}

func pad(_ id: String, key: String? = nil, rank: Int = 0, used: Bool = true) -> SeatPad {
    SeatPad(id: id, stableKey: key ?? id, rank: rank, used: used)
}

// MARK: - SeatManager

test("first sole controller starts with mouse mode on") {
    let s = SeatManager()
    s.sync([pad("edge", rank: 2)], now: 0)
    expect(s.isEnabled("edge"))
    expect(s.anyEnabled)
    expect(s.isPrimary("edge"))
    expect(s.seatNumber("edge") == 1)
}

test("second controller joins muted; toggles are per pad and additive") {
    let s = SeatManager()
    s.sync([pad("edge", rank: 2)], now: 0)
    s.sync([pad("edge", rank: 2), pad("xbox")], now: 5)
    expect(s.isEnabled("edge"))
    expect(!s.isEnabled("xbox"))
    expect(s.seatNumber("xbox") == 2)
    expect(s.toggle("xbox") == true)
    expect(s.isEnabled("edge") && s.isEnabled("xbox"), "enabling 2P must not disable 1P")
    expect(s.toggle("xbox") == false)
    expect(s.isEnabled("edge"))
    expect(s.isPrimary("edge"), "2P never steals 1P")
}

test("launch with two controllers prefers the Edge over connection order") {
    let s = SeatManager()
    s.sync([pad("ds", rank: 1), pad("edge", rank: 2)], now: 0)
    expect(s.isEnabled("edge"))
    expect(!s.isEnabled("ds"))
    expect(s.isPrimary("edge"))
}

test("1P reconnects with a new id while 2P stays: 1P regains mouse mode (within grace)") {
    let s = SeatManager()
    s.sync([pad("a1", key: "hid:edge", rank: 2)], now: 0)
    s.sync([pad("a1", key: "hid:edge", rank: 2), pad("kid", key: "hid:kid", rank: 1)], now: 1)
    s.sync([pad("kid", key: "hid:kid", rank: 1)], now: 10)
    expect(!s.isEnabled("kid"), "fallback waits for the settle window")
    s.sync([pad("kid", key: "hid:kid", rank: 1), pad("a2", key: "hid:edge", rank: 2)], now: 11)
    expect(s.isEnabled("a2"))
    expect(s.isPrimary("a2"))
    expect(!s.isEnabled("kid"))
}

test("1P reconnects after the grace period while 2P stayed: 1P still regains mouse mode") {
    let s = SeatManager()
    s.sync([pad("a1", key: "hid:edge", rank: 2), pad("kid", key: "hid:kid", rank: 1)], now: 0)
    s.sync([pad("kid", key: "hid:kid", rank: 1)], now: 10)
    s.sync([pad("kid", key: "hid:kid", rank: 1)], now: 13)
    expect(s.isEnabled("kid"), "only one controller left and nobody on: fallback enables it")
    s.sync([pad("kid", key: "hid:kid", rank: 1), pad("a2", key: "hid:edge", rank: 2)], now: 200)
    expect(s.isEnabled("a2"))
    expect(s.isPrimary("a2"))
    expect(s.isEnabled("kid"), "additive: the pad that was on stays on")
}

test("1P that the user switched off stays off when it returns within grace") {
    let s = SeatManager()
    s.sync([pad("a1", key: "edge"), pad("kid", key: "kid")], now: 0)
    expect(s.toggle("a1") == false)
    s.sync([pad("kid", key: "kid")], now: 5)
    s.sync([pad("kid", key: "kid"), pad("a2", key: "edge")], now: 6)
    expect(!s.isEnabled("a2"))
}

test("fallback never re-enables a pad the user switched off") {
    let s = SeatManager()
    s.sync([pad("edge")], now: 0)
    expect(s.toggle("edge") == false)
    s.sync([pad("edge")], now: 100)
    expect(!s.isEnabled("edge"))
}

test("streaming: 2P arrives first, the remembered 1P right after, takes over within settle") {
    let s = SeatManager()
    s.sync([pad("p1", key: "path-edge", rank: 1), pad("p2", key: "path-kid", rank: 1)], now: 0)
    s.sync([], now: 10)                                    // stream session ends
    s.sync([pad("k", key: "path-kid", rank: 1)], now: 50)  // new session: kid's pad first
    s.sync([pad("k", key: "path-kid", rank: 1), pad("e", key: "path-edge", rank: 1)], now: 50.5)
    expect(s.isEnabled("e"), "previous 1P regains mouse mode")
    expect(s.isPrimary("e"))
    expect(!s.isEnabled("k"), "2P does not stay 1P")
}

test("streaming: lower-rank pad first, Edge within settle takes over") {
    let s = SeatManager()
    s.sync([pad("ds", rank: 1)], now: 0)
    s.sync([pad("ds", rank: 1), pad("edge", rank: 2)], now: 1)
    expect(s.isEnabled("edge") && s.isPrimary("edge"))
    expect(!s.isEnabled("ds"))
}

test("a pad the user already toggled is not switched off when the Edge arrives (additive)") {
    let s = SeatManager()
    s.sync([pad("ds", rank: 1)], now: 0)
    _ = s.toggle("ds"); _ = s.toggle("ds")
    s.sync([pad("ds", rank: 1), pad("edge", rank: 2)], now: 1)
    expect(s.isEnabled("ds"), "user's own choice is kept")
    expect(s.isEnabled("edge"))
    expect(s.isPrimary("edge"))
}

test("unused pads are not elected 1P") {
    let s = SeatManager()
    s.sync([pad("phantom", rank: 1, used: false)], now: 0)
    expect(!s.isEnabled("phantom"))
    expect(s.primaryKey == nil)
    s.sync([pad("phantom", rank: 1, used: false), pad("real", rank: 1, used: true)], now: 1)
    expect(s.isEnabled("real") && s.isPrimary("real"))
}

test("stable key refined after HID pairing: returning 1P recognised") {
    let s = SeatManager()
    s.sync([pad("a1", key: "ds:edge"), pad("kid", key: "kid")], now: 0)
    s.sync([pad("a1", key: "hid:aa"), pad("kid", key: "kid")], now: 0.1)   // primary key refined
    s.sync([pad("kid", key: "kid")], now: 5)
    s.sync([pad("kid", key: "kid"), pad("a2", key: "ds:edge")], now: 6)    // reconnect, not paired yet
    expect(!s.isEnabled("a2"))
    s.sync([pad("kid", key: "kid"), pad("a2", key: "hid:aa")], now: 6.1)   // paired: same identity
    expect(s.isEnabled("a2"))
    expect(s.isPrimary("a2"))
}

test("every pad replaced in one step keeps the first pad on (source switch)") {
    let s = SeatManager()
    s.sync([pad("p1"), pad("p2")], now: 0)
    s.sync([pad("x0"), pad("x1")], now: 0)
    expect(s.isEnabled("x0"))
    expect(!s.isEnabled("x1"))
    expect(s.isPrimary("x0"))
}

test("everyone drops out (stream exit) and returns: 1P always back in mouse mode, 2P keeps its setting") {
    let s = SeatManager()
    s.sync([pad("p1"), pad("p2")], now: 0)
    _ = s.toggle("p1"); _ = s.toggle("p2")
    s.sync([], now: 10)
    s.sync([pad("p1"), pad("p2")], now: 12)
    expect(s.isEnabled("p1"), "1P is forced back on after a full reconnect")
    expect(s.isEnabled("p2"))
}

test("duplicate stable keys stay distinct") {
    let s = SeatManager()
    s.sync([pad("a", key: "ds:ds"), pad("b", key: "ds:ds")], now: 0)
    expect(s.isEnabled("a"))
    expect(!s.isEnabled("b"))
    expect(s.connected.count == 2)
}

// MARK: - HIDBinder

test("Edge and plain DualSense bind by kind") {
    var b = HIDBinder()
    b.update(pads: [HIDBindingPad(id: "gcEdge", wantsEdge: true, mask: 0), HIDBindingPad(id: "gcDS", wantsEdge: false, mask: 0)],
             devices: [HIDBindingDevice(key: "hidDS", isEdge: false, mask: 0), HIDBindingDevice(key: "hidEdge", isEdge: true, mask: 0)])
    expect(b.device(for: "gcEdge") == "hidEdge")
    expect(b.device(for: "gcDS") == "hidDS")
}

test("sole DualSense binds even when GameController misreports Edge") {
    var b = HIDBinder()
    b.update(pads: [HIDBindingPad(id: "gc", wantsEdge: false, mask: 0)],
             devices: [HIDBindingDevice(key: "hidEdge", isEdge: true, mask: 0)])
    expect(b.device(for: "gc") == "hidEdge")
}

test("non-DualSense pads are never passed in, so an Xbox pad has no HID device") {
    var b = HIDBinder()
    b.update(pads: [HIDBindingPad(id: "gcEdge", wantsEdge: true, mask: 0)],
             devices: [HIDBindingDevice(key: "hidEdge", isEdge: true, mask: 0)])
    expect(b.device(for: "xbox") == nil)
    expect(b.pad(for: "hidEdge") == "gcEdge")
}

test("two plain DualSenses pair by matching buttons, not enumeration order") {
    var b = HIDBinder()
    let idle = [HIDBindingPad(id: "A", wantsEdge: false, mask: 0), HIDBindingPad(id: "B", wantsEdge: false, mask: 0)]
    let devIdle = [HIDBindingDevice(key: "d1", isEdge: false, mask: 0), HIDBindingDevice(key: "d2", isEdge: false, mask: 0)]
    b.update(pads: idle, devices: devIdle)
    expect(b.device(for: "A") == nil && b.device(for: "B") == nil, "ambiguous: no guess")
    let press = [HIDBindingPad(id: "A", wantsEdge: false, mask: 0), HIDBindingPad(id: "B", wantsEdge: false, mask: PadButtons.cross)]
    let devPress = [HIDBindingDevice(key: "d1", isEdge: false, mask: 0), HIDBindingDevice(key: "d2", isEdge: false, mask: PadButtons.cross)]
    b.update(pads: press, devices: devPress)
    b.update(pads: press, devices: devPress)
    expect(b.device(for: "B") == nil, "needs \(HIDBinder.matchTicks) consistent updates")
    b.update(pads: press, devices: devPress)
    expect(b.device(for: "B") == "d2")
    expect(b.device(for: "A") == "d1", "the remaining pair binds 1:1")
}

test("same buttons on both pads never binds") {
    var b = HIDBinder()
    let pads = [HIDBindingPad(id: "A", wantsEdge: false, mask: PadButtons.cross), HIDBindingPad(id: "B", wantsEdge: false, mask: PadButtons.cross)]
    let devs = [HIDBindingDevice(key: "d1", isEdge: false, mask: PadButtons.cross), HIDBindingDevice(key: "d2", isEdge: false, mask: PadButtons.cross)]
    for _ in 0..<10 { b.update(pads: pads, devices: devs) }
    expect(b.device(for: "A") == nil && b.device(for: "B") == nil)
}

test("binding disappears with its device") {
    var b = HIDBinder()
    b.update(pads: [HIDBindingPad(id: "gc", wantsEdge: true, mask: 0)], devices: [HIDBindingDevice(key: "h", isEdge: true, mask: 0)])
    expect(b.device(for: "gc") == "h")
    b.update(pads: [HIDBindingPad(id: "gc", wantsEdge: true, mask: 0)], devices: [])
    expect(b.device(for: "gc") == nil)
}

// MARK: - PadButtons

test("HID button bytes map like the Windows parser") {
    let m = PadButtons.fromHID(b0: 0x20 | 0x00, b1: 0x20, b2: 0x40 | 0x10, touching: true)
    expect(m & PadButtons.cross != 0)
    expect(m & PadButtons.up != 0, "hat 0 = up")
    expect(m & PadButtons.options != 0)
    expect(m & PadButtons.leftPaddle != 0)
    expect(m & PadButtons.fnLeft != 0)
    expect(m & PadButtons.touching != 0)
    expect(PadButtons.fromHID(b0: 0x08, b1: 0, b2: 0, touching: false) == 0, "hat 8 = released")
    expect(PadButtons.fromHID(b0: 0x08, b1: 0x10, b2: 0x04, touching: false) == PadButtons.create | PadButtons.mic)
}

// MARK: - FnGuard

test("Fn + triangle is held back until the triangle is released, even if Fn lets go first") {
    var g = FnGuard()
    let fn = PadButtons.fnRight
    let tri = PadButtons.triangle
    expect(g.filter(fn, fnHeld: true) == fn)
    expect(g.filter(fn | tri, fnHeld: true) & tri == 0)
    expect(g.comboUsed)
    expect(g.filter(tri, fnHeld: false) & tri == 0, "Fn released first: still held back")
    expect(g.filter(0, fnHeld: false) == 0)
    expect(g.filter(tri, fnHeld: false) == tri, "a fresh press works again")
}

test("Fn guard covers face buttons, Options and Create but leaves the d-pad for Fn slots") {
    var g = FnGuard()
    let fn = PadButtons.fnLeft
    _ = g.filter(fn, fnHeld: true)
    let out = g.filter(fn | PadButtons.cross | PadButtons.circle | PadButtons.square | PadButtons.options | PadButtons.create | PadButtons.up, fnHeld: true)
    expect(out & (PadButtons.cross | PadButtons.circle | PadButtons.square | PadButtons.options | PadButtons.create) == 0)
    expect(out & PadButtons.up != 0)
}

test("button held before Fn is not touched; d-pad alone is not a used combo") {
    var g = FnGuard()
    _ = g.filter(PadButtons.cross, fnHeld: false)
    expect(g.filter(PadButtons.cross | PadButtons.fnLeft, fnHeld: true) & PadButtons.cross != 0)
    var h = FnGuard()
    _ = h.filter(PadButtons.fnLeft, fnHeld: true)
    _ = h.filter(PadButtons.fnLeft | PadButtons.down, fnHeld: true)
    expect(!h.comboUsed)
}

// MARK: - RumbleCoalescer

test("rumble: the latest request wins, older patterns stop") {
    let c = RumbleCoalescer()
    let t1 = c.begin(target: "pad", isClick: false, now: 0)!
    expect(c.isCurrent(t1))
    let t2 = c.begin(target: "pad", isClick: false, now: 0.01)!
    expect(!c.isCurrent(t1))
    expect(c.isCurrent(t2))
    c.cancel(target: "pad")
    expect(!c.isCurrent(t2))
}

test("rumble: click pulses closer than 40 ms are dropped, per target") {
    let c = RumbleCoalescer()
    expect(c.begin(target: "a", isClick: true, now: 1.000) != nil)
    expect(c.begin(target: "a", isClick: true, now: 1.020) == nil)
    expect(c.begin(target: "b", isClick: true, now: 1.020) != nil, "other pad is independent")
    expect(c.begin(target: "a", isClick: true, now: 1.041) != nil)
    let mode = c.begin(target: "b", isClick: false, now: 1.021)!
    expect(c.begin(target: "a", isClick: false, now: 1.022) != nil)
    expect(c.isCurrent(mode), "a request on pad a never cancels pad b")
}

// MARK: - Dictation input source policy

test("dictation input source: switch only when needed, never bounce out of Chinese") {
    let pinyin = "com.apple.inputmethod.SCIM.ITABC"
    expect(!DictationInputSourcePolicy.shouldSwitch(current: pinyin, preferred: pinyin))
    expect(!DictationInputSourcePolicy.shouldSwitch(current: pinyin, preferred: "com.apple.inputmethod.SCIM"))
    expect(!DictationInputSourcePolicy.shouldSwitch(current: "com.apple.inputmethod.SCIM.Shuangpin", preferred: pinyin))
    expect(DictationInputSourcePolicy.shouldSwitch(current: "com.apple.keylayout.ABC", preferred: pinyin))
    expect(DictationInputSourcePolicy.shouldSwitch(current: "com.apple.inputmethod.TCIM.Pinyin", preferred: pinyin))
    expect(DictationInputSourcePolicy.shouldSwitch(current: "com.apple.inputmethod.TCIM", preferred: "com.apple.inputmethod.SCIM"))
    expect(!DictationInputSourcePolicy.shouldSwitch(current: "com.apple.keylayout.ABC", preferred: ""))
    expect(DictationInputSourcePolicy.shouldSwitch(current: nil, preferred: pinyin))
}

// MARK: - CursorFeel (locked baseline)

test("cursor feel: 1.0x Wide baseline is locked, 1.1x step, 0.5x-2.0x range") {
    expect(CursorFeel.defaultSpeed == 1.0)
    expect(CursorFeel.defaultCurve == "wide")
    expect(CursorFeel.deadzone == 0.09)
    expect(CursorFeel.smoothTau == 0.007)
    expect(CursorFeel.exponent("wide") == 2.8)
    expect(CursorFeel.exponent("balanced") == 2.0)
    expect(CursorFeel.exponent("extraWide") == 3.4)
    expect(abs(CursorFeel.response(0.5, curve: "wide") - pow(0.5, 2.8)) < 1e-12)
    expect(CursorFeel.response(1.0, curve: "wide") == 1.0)
    expect(CursorFeel.speeds == [0.5, 0.75, 1.0, 1.1, 1.25, 1.5, 2.0])
    expect(CursorFeel.normalizeSpeed(1.1) == 1.1)
    expect(CursorFeel.normalizeSpeed(3.0) == 2.0)
    expect(CursorFeel.normalizeSpeed(0.3) == 0.5)
    expect(CursorFeel.normalizeSpeed(nil) == 1.0)
    expect(CursorFeel.normalizeSpeed(-1) == 1.0)
    expect(CursorFeel.speedLabel(1.1) == "1.1x")
    expect(CursorFeel.speedLabel(1.0) == "1.0x (Default)")
    let next = CursorFeel.smooth(0, 1, dt: 0.007)
    expect(next > 0.6 && next < 0.65, "one tau step ~ 63%")
}


// MARK: - Milestone 2: layered controller model

test("transport: Bluetooth, wired, DS5Dongle markers, stream virtual, XInput") {
    typealias I = TransportClassifier.Input
    expect(TransportClassifier.classify(I(transportProperty: "Bluetooth")).transport == .bluetooth)
    expect(TransportClassifier.classify(I(transportProperty: "USB", product: "DualSense Wireless Controller")) == (.usb, true))
    let dongle = TransportClassifier.classify(I(transportProperty: "USB", product: "DS5Dongle", manufacturer: "awalol"))
    expect(dongle.transport == .dongleUSB && !dongle.confirmed, "dongle detection stays 'inferred' until hardware confirms")
    expect(TransportClassifier.classify(I(devicePath: #"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#9&1"#)).transport == .bluetooth)
    expect(TransportClassifier.classify(I(devicePath: #"\\?\hid#vid_054c&pid_0ce6&mi_03#8&1"#)).transport == .usb)
    expect(TransportClassifier.classify(I(devicePath: #"\\?\hid#vid_054c&pid_0ce6#1&2"#)).transport == .streamVirtual)
    expect(TransportClassifier.classify(I(product: "Vibepollo DualSense")).transport == .streamVirtual)
    expect(TransportClassifier.classify(I(isXInput: true)).transport == .xinput)
    expect(PadTransport.usb.label(chinese: true) == "有线 / DS5Dongle")
    expect(PadTransport.dongleUSB.label(chinese: false) == "Wired / DS5Dongle")
    expect(PadTransport.dongleUSB.isWiredClass && PadTransport.usb.isWiredClass && !PadTransport.bluetooth.isWiredClass)
}

test("identity: MAC normalisation, pairing report, key priority") {
    expect(PadIdentity.normalizeMAC("A0:AB:51:12:34:56") == "a0ab51123456")
    expect(PadIdentity.normalizeMAC("a0-ab-51-12-34-56") == "a0ab51123456")
    expect(PadIdentity.normalizeMAC("00:00:00:00:00:00") == nil)
    expect(PadIdentity.normalizeMAC("1234") == nil)
    let report: [UInt8] = [0x09, 0x56, 0x34, 0x12, 0x51, 0xAB, 0xA0, 0x08, 0x25]
    expect(PadIdentity.macFromPairingReport(report) == "a0ab51123456", "LSB first")
    expect(PadIdentity.macFromPairingReport([0x05, 1, 2, 3, 4, 5, 6]) == nil)
    expect(PadIdentity.stableKey(mac: nil, serial: "a0-ab-51-12-34-56", family: .dualSenseEdge, fallback: "x") == "mac:a0ab51123456")
    expect(PadIdentity.stableKey(mac: "A0AB51123456", serial: "zzz", family: .dualSense, fallback: "x") == "mac:a0ab51123456")
    expect(PadIdentity.stableKey(mac: nil, serial: "SN42", family: .dualSense, fallback: "x") == "serial:sn42")
    expect(PadIdentity.stableKey(mac: nil, serial: nil, family: .xbox, fallback: "Xbox") == "model:xbox:Xbox")
}

test("identity: Bluetooth -> DS5Dongle switch keeps the same key (MAC on both)") {
    let r = IdentityResolver()
    let bt = r.resolve(id: "gc1", mac: nil, serial: "a0:ab:51:12:34:56", family: .dualSenseEdge, transport: .bluetooth, fallback: "Edge", now: 0)
    r.depart(id: "gc1", now: 5)
    let usb = r.resolve(id: "gc2", mac: "a0ab51123456", serial: nil, family: .dualSenseEdge, transport: .dongleUSB, fallback: "Edge", now: 6)
    expect(bt == usb)
    expect(r.drainLog().contains { $0.contains("switched bluetooth -> dongleUSB") })
}

test("identity fallback without MAC: the one departed pad of that family is inherited") {
    let r = IdentityResolver()
    let edge = r.resolve(id: "gc1", mac: nil, serial: "a0ab51123456", family: .dualSenseEdge, transport: .bluetooth, fallback: "Edge", now: 0)
    r.depart(id: "gc1", now: 1)
    let usb = r.resolve(id: "gc2", mac: nil, serial: nil, family: .dualSenseEdge, transport: .usb, fallback: "Edge", now: 2)
    expect(usb == edge, "no MAC yet: inherits within grace")
    let late = IdentityResolver()
    _ = late.resolve(id: "a", mac: nil, serial: "a0ab51123456", family: .dualSense, transport: .bluetooth, fallback: "DS", now: 0)
    late.depart(id: "a", now: 1)
    expect(late.resolve(id: "b", mac: nil, serial: nil, family: .dualSense, transport: .usb, fallback: "DS", now: 100) == "model:dualSense:DS", "grace expired")
    let two = IdentityResolver()
    _ = two.resolve(id: "a", mac: nil, serial: "a0ab51123456", family: .dualSense, transport: .bluetooth, fallback: "DS", now: 0)
    _ = two.resolve(id: "b", mac: nil, serial: "b0ab51123456", family: .dualSense, transport: .bluetooth, fallback: "DS", now: 0)
    two.depart(id: "a", now: 1); two.depart(id: "b", now: 1)
    expect(two.resolve(id: "c", mac: nil, serial: nil, family: .dualSense, transport: .usb, fallback: "DS", now: 2) == "model:dualSense:DS", "ambiguous: no guess")
}

test("identity: a MAC that shows up later refines the key") {
    let r = IdentityResolver()
    expect(r.resolve(id: "gc", mac: nil, serial: nil, family: .dualSense, transport: .usb, fallback: "DS", now: 0) == "model:dualSense:DS")
    expect(r.resolve(id: "gc", mac: "a0ab51123456", serial: nil, family: .dualSense, transport: .usb, fallback: "DS", now: 1) == "mac:a0ab51123456")
}

test("seat survives a Bluetooth -> wired switch through the identity key") {
    let r = IdentityResolver()
    let seats = SeatManager()
    let k1 = r.resolve(id: "bt", mac: nil, serial: "a0ab51123456", family: .dualSenseEdge, transport: .bluetooth, fallback: "E", now: 0)
    let k2 = r.resolve(id: "kid", mac: nil, serial: "b0ab51123456", family: .dualSense, transport: .bluetooth, fallback: "D", now: 0)
    seats.sync([SeatPad(id: "bt", stableKey: k1, rank: 2), SeatPad(id: "kid", stableKey: k2, rank: 1)], now: 0)
    expect(seats.toggle("kid") == true)
    r.depart(id: "bt", now: 3)
    seats.sync([SeatPad(id: "kid", stableKey: k2, rank: 1)], now: 3)
    let k3 = r.resolve(id: "usb", mac: "a0ab51123456", serial: nil, family: .dualSenseEdge, transport: .dongleUSB, fallback: "E", now: 4)
    seats.sync([SeatPad(id: "kid", stableKey: k2, rank: 1), SeatPad(id: "usb", stableKey: k3, rank: 2)], now: 4)
    expect(seats.isPrimary("usb") && seats.isEnabled("usb"), "1P seat and mouse mode kept")
    expect(seats.isEnabled("kid"))
}

test("dedup: same controller on Bluetooth and wired at once uses the wired source") {
    let active = SourceDedup.active([
        SourceDedup.Source(id: "bt", key: "mac:1", transport: .bluetooth),
        SourceDedup.Source(id: "kid", key: "mac:2", transport: .bluetooth),
        SourceDedup.Source(id: "usb", key: "mac:1", transport: .dongleUSB),
    ])
    expect(active == ["kid", "usb"])
}

test("capabilities: wired-class Edge with audio is full power") {
    var o = PadObservations()
    o.sawEdgeBits = true; o.sawTouch = true; o.hapticAudioOutput = true; o.micInput = true; o.hidLive = true
    let c = PadCapabilities.derive(family: .dualSenseEdge, transport: .dongleUSB, observed: o)
    expect(c.level(.audioHaptics) == .confirmed)
    expect(c.level(.builtInMic) == .confirmed)
    expect(c.level(.edgeExtras) == .confirmed)
    expect(c.level(.hidRumble) == .confirmed)
}

test("capabilities: Bluetooth degrades gracefully with a clear reason") {
    var o = PadObservations(); o.hidLive = true
    let c = PadCapabilities.derive(family: .dualSenseEdge, transport: .bluetooth, observed: o)
    expect(c.level(.audioHaptics) == .unavailable(.needsWired))
    expect(c.level(.builtInMic) == .unavailable(.needsWired))
    expect(c.level(.edgeExtras) == .inferred)
    expect(c.level(.hidRumble) == .confirmed)
    let lines = c.describe(chinese: true)
    expect(lines.contains { $0.kind == .audioHaptics && !$0.usable && $0.text.contains("需要 DS5Dongle 或 USB 有线连接") })
    expect(c.describe(chinese: false).contains { $0.text.contains("Requires DS5Dongle or a wired USB connection") })
}

test("capabilities: stream virtual pad stays extensible, wired without audio says why") {
    let s = PadCapabilities.derive(family: .dualSense, transport: .streamVirtual, observed: PadObservations())
    expect(s.level(.audioHaptics) == .unavailable(.streamUntested))
    var seen = PadObservations(); seen.hapticAudioOutput = true
    expect(PadCapabilities.derive(family: .dualSense, transport: .streamVirtual, observed: seen).level(.audioHaptics) == .inferred,
           "an observed audio endpoint upgrades the stream case instead of being ruled out")
    expect(PadCapabilities.derive(family: .dualSense, transport: .usb, observed: PadObservations()).level(.audioHaptics) == .unavailable(.noAudioDevice))
    var edgeBits = PadObservations(); edgeBits.sawEdgeBits = true
    expect(PadCapabilities.derive(family: .dualSense, transport: .streamVirtual, observed: edgeBits).family == .dualSenseEdge)
    let vibepollo = PadCapabilities.derive(family: .dualSense, transport: .streamVirtual, observed: PadObservations())
    expect(vibepollo.level(.edgeExtras) == .unavailable(.edgeNotForwarded), "0x0CE6 stream pad: Fn / paddles not forwarded")
    expect(vibepollo.describe(chinese: true).contains { $0.kind == .edgeExtras && !$0.usable && $0.text.contains("需要 DS5Dongle 或 USB 有线连接的 Edge") })
    expect(PadCapabilities.derive(family: .dualSense, transport: .bluetooth, observed: PadObservations()).level(.edgeExtras) == .unavailable(.notEdge),
           "a local plain DualSense is simply not an Edge")
    let xbox = PadCapabilities.derive(family: .xbox, transport: .gameController, observed: PadObservations())
    expect(xbox.level(.touchpad) == .unavailable(.notDualSense))
    expect(xbox.level(.edgeExtras) == .unavailable(.notEdge))
}

test("renderer selection: audio haptics > HID rumble > CoreHaptics > none") {
    var o = PadObservations(); o.hapticAudioOutput = true; o.hidLive = true
    let wired = PadCapabilities.derive(family: .dualSense, transport: .usb, observed: o)
    expect(FeedbackRouting.renderer(for: wired, hapticsOn: true, audioReady: true) == .audioHaptics)
    expect(FeedbackRouting.renderer(for: wired, hapticsOn: true, audioReady: false) == .hidRumble)
    expect(FeedbackRouting.renderer(for: wired, hapticsOn: false, audioReady: true) == .none)
    var bo = PadObservations(); bo.hidLive = true
    let bt = PadCapabilities.derive(family: .dualSense, transport: .bluetooth, observed: bo)
    expect(FeedbackRouting.renderer(for: bt, hapticsOn: true, audioReady: true) == .hidRumble)
    var go = PadObservations(); go.hasGameControllerHaptics = true
    let xbox = PadCapabilities.derive(family: .xbox, transport: .gameController, observed: go)
    expect(FeedbackRouting.renderer(for: xbox, hapticsOn: true, audioReady: false) == .coreHaptics)
    let joycon = PadCapabilities.derive(family: .joyCon, transport: .gameController, observed: PadObservations())
    expect(FeedbackRouting.renderer(for: joycon, hapticsOn: true, audioReady: false) == .none)
    expect(FeedbackRouting.renderer(for: nil, hapticsOn: true, audioReady: true) == .none)
}

let allHapticIntents: [FeedbackIntent] = [.click, .tick, .confirm, .modeChange, .mouseOn, .gamepadMode, .thock, .voiceOn, .voiceOff, .appLaunch]
/// Full-strength intents (voiceOff is the deliberately softer settle, tick the light detent).
let mainHapticIntents: [FeedbackIntent] = [.mouseOn, .gamepadMode, .voiceOn, .appLaunch, .confirm, .click, .thock, .modeChange]

/// Strongest DFT bin between 40 and 400 Hz (1 Hz steps).
func dominantFrequency(_ w: [Float], rate: Double) -> Int {
    var best = 0, bestMag = -1.0
    for f in 40...400 {
        var re = 0.0, im = 0.0
        for (i, v) in w.enumerated() {
            let ph = 2 * Double.pi * Double(f) * Double(i) / rate
            re += Double(v) * cos(ph); im += Double(v) * sin(ph)
        }
        let mag = re * re + im * im
        if mag > bestMag { bestMag = mag; best = f }
    }
    return best
}

test("HD haptics waveform: Q弹 pulses in [-1,1] on channels 3/4, correct durations") {
    for intent in allHapticIntents {
        let w = HapticWaveform.synthesize(intent)
        expect(!w.isEmpty, "\(intent) not empty")
        expect(Double(w.count) <= HapticWaveform.maxDuration * HapticWaveform.sampleRate, "\(intent) <= maxDuration")
        expect(w.allSatisfy { abs($0) <= 1 }, "\(intent) samples in [-1,1]")
        expect(abs(w.last ?? 1) < 0.05, "\(intent) ends near zero")
        let peak = w.map { abs($0) }.max() ?? 0
        expect(peak >= 0.5, "\(intent) has sufficient amplitude (peak=\(peak))")
    }
    let frames = HapticWaveform.interleave([0.5, -0.25], channels: 4, hapticChannels: [2, 3])
    expect(frames == [0, 0, 0.5, 0.5, 0, 0, -0.25, -0.25])
    expect(HapticWaveform.hapticChannels(outputChannels: 4) == [2, 3])
    expect(HapticWaveform.hapticChannels(outputChannels: 2) == nil)
}

test("HD haptics waveform: Q spec (75-95 Hz body, 190-240 Hz snap 8-12 ms, sub-ms attack, loud)") {
    for intent in allHapticIntents {
        let s = HapticWaveform.spec(intent)
        expect(s.totalDuration <= HapticWaveform.maxDuration, "\(intent) total <= max")
        for p in s.pulses {
            expect((75...95).contains(p.freq), "\(intent) fundamental \(p.freq) in 75-95 Hz")
            expect((190...240).contains(p.harmonicFreq), "\(intent) snap \(p.harmonicFreq) in 190-240 Hz")
            expect((0.008...0.012).contains(p.harmonicDuration), "\(intent) snap 8-12 ms")
            expect((0.0005...0.0008).contains(p.attackRamp), "\(intent) attack 0.5-0.8 ms")
            expect(p.offset + p.duration <= s.totalDuration + 1e-9, "\(intent) pulse inside total")
        }
    }
    for intent in mainHapticIntents {
        expect((HapticWaveform.spec(intent).pulses.map { $0.amp }.max() ?? 0) >= 0.95, "\(intent) amplitude >= 0.95")
    }
}

test("HD haptics waveform: starts at 0, fast attack, clean fade, no hard clip, smooth") {
    let rate = HapticWaveform.sampleRate
    for intent in allHapticIntents {
        let w = HapticWaveform.synthesize(intent)
        let peak = w.map { abs($0) }.max() ?? 0
        expect(w[0] == 0, "\(intent) starts at 0")
        expect(abs(w[w.count - 1]) < 1e-4, "\(intent) ends at 0")
        let fade = Int(0.002 * rate)
        expect((w.suffix(fade).map { abs($0) }.max() ?? 1) < 0.1 * peak, "\(intent) clean fade-out")
        let half = w.firstIndex { abs($0) >= 0.5 * peak } ?? w.count
        expect(Double(half) < 0.003 * rate, "\(intent) reaches half peak within 3 ms")
        expect(peak < 1, "\(intent) soft saturation never hard-clips")
        var maxStep: Float = 0
        for i in 1..<w.count { maxStep = max(maxStep, abs(w[i] - w[i - 1])) }
        expect(maxStep < 0.2, "\(intent) smooth (max step \(maxStep))")
    }
}

test("HD haptics waveform: main intents loud with a low (75-95 Hz) dominant fundamental") {
    for intent in mainHapticIntents {
        let w = HapticWaveform.synthesize(intent)
        expect((w.map { abs($0) }.max() ?? 0) >= 0.9, "\(intent) peak >= 0.9")
        let f = dominantFrequency(w, rate: HapticWaveform.sampleRate)
        expect((70...105).contains(f), "\(intent) dominant \(f) Hz")
    }
    for intent in [FeedbackIntent.voiceOff, .tick] {
        let f = dominantFrequency(HapticWaveform.synthesize(intent), rate: HapticWaveform.sampleRate)
        expect((70...105).contains(f), "\(intent) dominant \(f) Hz")
    }
}

test("HD haptics waveform: all 10 intents distinct and in character") {
    let waves = allHapticIntents.map { HapticWaveform.synthesize($0) }
    for a in 0..<waves.count {
        for b in (a + 1)..<waves.count {
            let x = waves[a], y = waves[b]
            var diff = 0.0, energy = 0.0
            for i in 0..<max(x.count, y.count) {
                let u = i < x.count ? Double(x[i]) : 0, v = i < y.count ? Double(y[i]) : 0
                diff += (u - v) * (u - v); energy += u * u + v * v
            }
            expect(diff / energy > 0.05, "\(allHapticIntents[a]) vs \(allHapticIntents[b]) distinct")
        }
    }
    let gm = HapticWaveform.spec(.gamepadMode)
    expect(gm.pulses.count == 1, "gamepadMode single thump")
    expect(allHapticIntents.allSatisfy { i in HapticWaveform.spec(i).pulses.allSatisfy { $0.freq >= gm.pulses[0].freq } }, "gamepadMode deepest")
    let on = HapticWaveform.spec(.mouseOn)
    expect(on.pulses.count == 2 && on.pulses[1].freq > on.pulses[0].freq, "mouseOn rising double tap")
    let w = HapticWaveform.synthesize(.mouseOn)
    func ms(_ s: Double) -> Int { Int(s * HapticWaveform.sampleRate) }
    expect((w[ms(0.045)..<ms(0.058)].map { abs($0) }.max() ?? 1) < 0.05, "mouseOn silent gap")
    expect((w[ms(0.062)..<ms(0.075)].map { abs($0) }.max() ?? 0) > 0.9, "mouseOn strong second tap")
    let mc = HapticWaveform.spec(.modeChange)
    expect(mc.pulses.count == 2 && mc.pulses[1].offset >= mc.pulses[0].duration + 0.015, "modeChange two separate parts")
    let tick = HapticWaveform.spec(.tick)
    expect(allHapticIntents.filter { $0 != .tick }.allSatisfy { HapticWaveform.spec($0).totalDuration > tick.totalDuration }, "tick shortest")
    let peak = { (i: FeedbackIntent) in HapticWaveform.synthesize(i).map { abs($0) }.max() ?? 0 }
    expect(peak(.tick) < peak(.click), "tick lighter than click")
    let von = HapticWaveform.spec(.voiceOn).pulses[0], voff = HapticWaveform.spec(.voiceOff).pulses[0]
    expect(von.amp > voff.amp && von.freq > voff.freq && von.harmonicMix > voff.harmonicMix, "voiceOn brighter than voiceOff")
    expect(voff.bendTau > von.bendTau, "voiceOff settles downward more slowly")
    expect(peak(.voiceOff) < peak(.voiceOn), "voiceOff softer")
}

test("HD haptics waveform: constants and synthesis identical to Windows (PadModel.cs)") {
    expect(HapticWaveform.drive == 1.8 && HapticWaveform.tailFade == 0.003)
    expect(HapticWaveform.spec(.click).pulses[0] == HapticWaveform.Pulse(offset: 0, freq: 90, bend: 0.30, bendTau: 0.005, harmonicFreq: 225, harmonicDuration: 0.008, harmonicMix: 0.50, tau: 0.010, amp: 0.95, duration: 0.030, attackRamp: 0.0005), "click matches Windows")
    expect(HapticWaveform.spec(.confirm).pulses[0] == HapticWaveform.Pulse(offset: 0, freq: 85, bend: 0.30, bendTau: 0.006, harmonicFreq: 215, harmonicDuration: 0.012, harmonicMix: 0.45, tau: 0.016, amp: 1.00, duration: 0.042, attackRamp: 0.0006), "confirm matches Windows")
    expect(HapticWaveform.spec(.gamepadMode).pulses[0] == HapticWaveform.Pulse(offset: 0, freq: 75, bend: 0.25, bendTau: 0.008, harmonicFreq: 190, harmonicDuration: 0.008, harmonicMix: 0.30, tau: 0.022, amp: 1.00, duration: 0.060, attackRamp: 0.0008), "gamepadMode matches Windows")
    expect(HapticWaveform.spec(.mouseOn).pulses[1] == HapticWaveform.Pulse(offset: 0.062, freq: 92, bend: 0.35, bendTau: 0.006, harmonicFreq: 230, harmonicDuration: 0.010, harmonicMix: 0.50, tau: 0.016, amp: 1.00, duration: 0.046, attackRamp: 0.0006), "mouseOn matches Windows")
    // Same goldens as HdHapticsTests.Waveform_ParametersMatch_macOS.
    let golden: [(FeedbackIntent, Int, Double)] = [
        (.mouseOn, 5184, 640.1703), (.gamepadMode, 2880, 502.6289), (.voiceOn, 1728, 252.8891),
        (.voiceOff, 2208, 305.3975), (.appLaunch, 2688, 354.4434), (.click, 1440, 214.4660),
        (.confirm, 2016, 354.5395), (.tick, 960, 94.1683), (.modeChange, 4176, 451.7999), (.thock, 1824, 307.9117),
    ]
    for (intent, samples, energy) in golden {
        let w = HapticWaveform.synthesize(intent)
        let e = w.reduce(0.0) { $0 + Double($1) * Double($1) }
        expect(w.count == samples && abs(e - energy) < 0.01, "\(intent) n=\(w.count) energy=\(e)")
    }
}

func assertedKeeper(at t: Double) -> HapticsModeKeeper {
    var k = HapticsModeKeeper()
    expect(k.beforePulse(now: t) == .initial)
    k.asserted(now: t, ok: true)
    return k
}

test("haptics mode keeper: initial, throttled rapid clicks, idle gap") {
    var k = HapticsModeKeeper()
    expect(k.standalone(now: 0) == nil, "standalone never sends the first report")
    expect(k.beforePulse(now: 0) == .initial)
    k.asserted(now: 0, ok: true)
    expect(k.hasAsserted)
    var r = assertedKeeper(at: 10)
    var reports = 0
    var t = 10.05
    while t < 13 {   // 20 clicks per second for 3 s
        if r.beforePulse(now: t) != nil { reports += 1; r.asserted(now: t, ok: true) }
        t += 0.05
    }
    expect((2...3).contains(reports), "rapid clicks re-assert at most ~1/s (\(reports))")
    var c = assertedKeeper(at: 0)
    _ = c.beforePulse(now: 0.5)
    expect(c.beforePulse(now: 1.2) == .refresh)
    var g = assertedKeeper(at: 0)
    expect(g.beforePulse(now: 0.5) == nil)
    expect(g.beforePulse(now: 0.5 + HapticsModeKeeper.idleGap + 0.1) == .idleGap)
}

test("haptics mode keeper: dictation end / passthrough exit / reopen bypass the throttle") {
    var k = assertedKeeper(at: 10)
    expect(k.beforePulse(now: 10.3) == nil)
    k.note(.dictationEnded)
    expect(k.standalone(now: 10.05) == nil, "never within 100 ms of the last report")
    expect(k.standalone(now: 10.4) == .dictationEnded)
    k.asserted(now: 10.4, ok: true)
    expect(k.standalone(now: 10.5) == nil, "satisfied")
    expect(k.beforePulse(now: 10.6) == nil, "next pulse inside the throttle sends nothing")
    var p = assertedKeeper(at: 0)
    p.note(.passthroughEnded)
    expect(p.beforePulse(now: 0.2) == .passthroughEnded)
    p.asserted(now: 0.2, ok: true)
    p.note(.outputReopened)
    expect(p.beforePulse(now: 0.4) == .outputReopened)
    expect(HapticsAssertReason.recovery.isEvent && HapticsAssertReason.dictationStarted.isEvent)
    expect(!HapticsAssertReason.refresh.isEvent && !HapticsAssertReason.notice.isEvent && !HapticsAssertReason.idleGap.isEvent)
}

test("haptics mode keeper: spurious notices throttled, failed writes retried 1/s") {
    var n = assertedKeeper(at: 0)
    n.note(.notice)
    expect(n.standalone(now: 0.5) == nil, "notice throttled")
    expect(n.standalone(now: 1.1) == .notice)
    n.asserted(now: 1.1, ok: true)
    expect(n.standalone(now: 5) == nil, "notice consumed")
    var f = assertedKeeper(at: 0)
    f.note(.dictationEnded)
    expect(f.standalone(now: 0.5) == .dictationEnded)
    f.asserted(now: 0.5, ok: false)
    expect(f.standalone(now: 0.9) == nil, "failed write not retried within 1 s")
    expect(f.standalone(now: 1.6) == .dictationEnded, "event kept pending after a failure")
    var i = HapticsModeKeeper()
    _ = i.beforePulse(now: 0)
    i.asserted(now: 0, ok: false)
    expect(i.beforePulse(now: 0.5) == nil)
    expect(i.beforePulse(now: 1.2) == .initial)
}

test("haptics retry backoff, rate gate, output watchdog, level rule") {
    var b = HapticsRetryBackoff()
    expect(b.canAttempt(now: 0))
    expect(b.failed(now: 0) == 1)
    expect(!b.canAttempt(now: 0.5) && b.canAttempt(now: 1.0))
    expect(b.failed(now: 1) == 2 && b.failed(now: 3) == 4)
    for _ in 0..<10 { b.failed(now: 10) }
    expect(b.retryAt - 10 == HapticsRetryBackoff.maxDelay, "backoff capped")
    b.succeeded()
    expect(b.canAttempt(now: 10) && b.failures == 0)

    var gate = HapticsRateGate(interval: 2)
    expect(gate.allow(now: 0) == (true, 0))
    expect(!gate.allow(now: 0.5).allowed && !gate.allow(now: 1.5).allowed)
    expect(gate.allow(now: 2.1) == (true, 2))

    expect(HapticsOutputHealth.fault(HapticsOutputProbe()) == nil)
    var p = HapticsOutputProbe(); p.deviceAlive = false
    expect(HapticsOutputHealth.fault(p) == .deviceGone)
    p = HapticsOutputProbe(); p.channelsMatch = false
    expect(HapticsOutputHealth.fault(p) == .formatChanged)
    p = HapticsOutputProbe(); p.startOK = false
    expect(HapticsOutputHealth.fault(p) == .startFailed)
    p = HapticsOutputProbe(); p.reportedRunning = false
    expect(HapticsOutputHealth.fault(p) == .notRunning)
    p = HapticsOutputProbe(); p.progressAtQueue = 7; p.progressNow = 7; p.elapsed = 0.4
    expect(HapticsOutputHealth.fault(p) == .stalled, "running, no render callbacks for 0.4 s")
    p.elapsed = 0.1
    expect(HapticsOutputHealth.fault(p) == nil, "inside the stall window")
    p.elapsed = 0.4; p.progressNow = 30
    expect(HapticsOutputHealth.fault(p) == nil, "callbacks advanced")
    p.progressNow = 7; p.claimedRunning = false; p.elapsed = 5
    expect(HapticsOutputHealth.fault(p) == nil, "idle-stopped output is not a stall")

    expect(HapticsOutputHealth.levelNeedsRestore(muted: true, volume: 0.8))
    expect(HapticsOutputHealth.levelNeedsRestore(muted: false, volume: 0))
    expect(!HapticsOutputHealth.levelNeedsRestore(muted: false, volume: 0.3))
    expect(!HapticsOutputHealth.levelNeedsRestore(muted: nil, volume: nil))
    // Same constants as windows/src/GamepadMouseBar.Core/HapticsHealth.cs.
    expect(HapticsModeKeeper.refreshInterval == 1.0 && HapticsModeKeeper.idleGap == 3.0 && HapticsModeKeeper.eventFloor == 0.1)
    expect(HapticsOutputHealth.stallWindow == 0.35 && HapticsOutputHealth.recoveryInterval == 2.0)
    expect(HapticsAssertReason.dictationEnded.rawValue == "dictationEnded")
}

test("controller audio devices: detection and pairing by USB location") {
    expect(ControllerAudio.isController(name: "DualSense Wireless Controller", manufacturer: "Sony Interactive Entertainment", uid: ""))
    expect(!ControllerAudio.isController(name: "LG TV", manufacturer: "LG", uid: "HDMI"))
    expect(!ControllerAudio.isController(name: "AirPods Pro", manufacturer: "Apple", uid: ""))
    let a = ControllerAudioDevice(id: 10, uid: "AppleUSBAudioEngine:Sony:DualSense:14200000:1,2", name: "DualSense", manufacturer: "Sony", outputChannels: 4, inputChannels: 2)
    let b = ControllerAudioDevice(id: 11, uid: "AppleUSBAudioEngine:Sony:DualSense:14300000:1,2", name: "DualSense", manufacturer: "Sony", outputChannels: 4, inputChannels: 2)
    let byLocation = ControllerAudio.pair(pads: [(id: "p1", locationID: 0x1430_0000), (id: "p2", locationID: 0x1420_0000)], devices: [a, b])
    expect(byLocation["p1"]?.id == 11 && byLocation["p2"]?.id == 10)
    expect(ControllerAudio.pair(pads: [(id: "p", locationID: 0)], devices: [a])["p"]?.id == 10, "single pad + single device")
    expect(ControllerAudio.pair(pads: [(id: "p", locationID: 0), (id: "q", locationID: 0)], devices: [a, b]).isEmpty, "ambiguous: nothing")
}

test("audio route guard: restore the TV when macOS auto-switches to the controller") {
    var g = AudioRouteGuard()
    g.noteDefault(.output, device: 1, isController: false)      // TV
    g.noteDefault(.input, device: 2, isController: false)       // AirPods
    g.deviceAppeared(50, isController: true, now: 100)
    expect(g.defaultChanged(.output, to: 50, now: 101) == 1)
    expect(g.defaultChanged(.input, to: 50, now: 101.5) == 2)
    expect(g.defaultChanged(.output, to: 50, now: 120) == nil, "a later manual choice is respected")
    expect(g.defaultChanged(.output, to: 3, now: 121) == nil, "switching to another normal device is fine")
    var off = AudioRouteGuard(); off.keepDefaults = false
    off.noteDefault(.output, device: 1, isController: false)
    off.deviceAppeared(50, isController: true, now: 0)
    expect(off.defaultChanged(.output, to: 50, now: 1) == nil, "audio.keepDefaults off")
    var fresh = AudioRouteGuard()
    fresh.deviceAppeared(50, isController: true, now: 0)
    expect(fresh.defaultChanged(.output, to: 50, now: 1) == nil, "nothing known to restore")
}


// MARK: - Milestone 3: Control Console

func grid(_ cells: [(String, Int, Int)]) -> [ConsoleItem] { cells.map { ConsoleItem(id: $0.0, row: $0.1, column: $0.2) } }

test("console navigation: grid moves, nearest neighbour, stays at edges") {
    let items = grid([("a", 0, 0), ("b", 0, 1), ("c", 1, 0), ("d", 1, 1), ("e", 2, 0)])
    var n = ConsoleNavigator()
    n.sync(items)
    expect(n.focusID == "a")
    expect(n.move(.right, items) && n.focusID == "b")
    expect(n.move(.down, items) && n.focusID == "d")
    expect(n.move(.down, items) && n.focusID == "e", "nearest row first, then column")
    expect(!n.move(.down, items) && n.focusID == "e", "bottom edge: stay")
    expect(!n.move(.left, items))
    expect(n.move(.up, items) && n.focusID == "c")
}

test("console navigation: quick-launch cross") {
    let cross = grid([("up", 0, 1), ("left", 1, 0), ("right", 1, 2), ("down", 2, 1)])
    var n = ConsoleNavigator()
    n.sync(cross)
    expect(n.focusID == "up")
    expect(n.move(.down, cross) && n.focusID == "left", "tie goes to the lower column")
    expect(n.move(.right, cross) && n.focusID == "right")
    expect(n.move(.down, cross) && n.focusID == "down")
    expect(n.move(.up, cross) && n.focusID == "left")
}

test("console tabs: L1 / R1 wrap, focus resets") {
    var n = ConsoleNavigator()
    n.focus("x")
    n.switchTab(-1)
    expect(n.tab == .help && n.focusID == nil)
    n.switchTab(1)
    expect(n.tab == .overview)
    expect(ConsoleTab.allCases.map { $0.title(chinese: true) } == ["概览", "指针", "语音", "快捷启动", "反馈", "按键与帮助"])
}

test("console permissions: 1P edits everything, 2P only its own pad") {
    let global = ConsoleItem(id: "speed", row: 0, column: 0, scope: .global)
    let p2 = ConsoleItem(id: "mode.kid", row: 0, column: 0, scope: .pad("kid"))
    let p1 = ConsoleItem(id: "mode.edge", row: 0, column: 0, scope: .pad("edge"))
    expect(ConsolePermission.canEdit(global, editorPadID: "edge", editorIsPrimary: true))
    expect(!ConsolePermission.canEdit(global, editorPadID: "kid", editorIsPrimary: false))
    expect(ConsolePermission.canEdit(p2, editorPadID: "kid", editorIsPrimary: false))
    expect(!ConsolePermission.canEdit(p1, editorPadID: "kid", editorIsPrimary: false))
    expect(ConsolePermission.canEdit(p2, editorPadID: "edge", editorIsPrimary: true))
    expect(ConsolePermission.canEdit(global, editorPadID: nil, editorIsPrimary: false), "mouse / keyboard user")
    expect(!ConsolePermission.canEdit(ConsoleItem(id: "i", row: 0, column: 0, scope: .readOnly), editorPadID: nil, editorIsPrimary: true))
}

test("console controller: confirm / deny / unavailable / back closes picker then console") {
    var c = ConsoleController()
    let items = [ConsoleItem(id: "speed", row: 0, column: 0, scope: .global),
                 ConsoleItem(id: "hd", row: 1, column: 0, scope: .global, available: false)]
    expect(c.handle(.confirm, items: items, editorPadID: "edge", editorIsPrimary: true, chinese: true) == .activate("speed"))
    if case .denied(let why) = c.handle(.confirm, items: items, editorPadID: "kid", editorIsPrimary: false, chinese: true) {
        expect(why.contains("1P"))
    } else { expect(false, "2P must be denied a global setting") }
    _ = c.handle(.down, items: items, editorPadID: nil, editorIsPrimary: false, chinese: false)
    expect(c.handle(.confirm, items: items, editorPadID: nil, editorIsPrimary: false, chinese: false) == .none, "unavailable: visible, not activatable")
    c.pickerSlot = "up"
    expect(c.handle(.tabNext, items: items, editorPadID: nil, editorIsPrimary: false, chinese: false) == .none, "no tab switch inside the picker")
    expect(c.handle(.back, items: items, editorPadID: nil, editorIsPrimary: false, chinese: false) == .closePicker)
    expect(c.handle(.back, items: items, editorPadID: nil, editorIsPrimary: false, chinese: false) == .close)
    expect(c.handle(.tabNext, items: items, editorPadID: nil, editorIsPrimary: false, chinese: false) == .tabChanged)
}

test("console gesture: Create + Options 0.6 s fires once per hold, per pad") {
    var g = ConsoleGesture()
    expect(!g.update(padID: "a", create: true, options: true, now: 0))
    expect(!g.update(padID: "a", create: true, options: true, now: 0.59))
    expect(g.update(padID: "a", create: true, options: true, now: 0.6))
    expect(!g.update(padID: "a", create: true, options: true, now: 2.0), "once per hold")
    expect(!g.update(padID: "a", create: false, options: true, now: 2.1))
    expect(!g.update(padID: "a", create: true, options: true, now: 2.2))
    expect(g.update(padID: "a", create: true, options: true, now: 2.81))
    expect(!g.update(padID: "b", create: true, options: false, now: 5))
}

test("slim menu: status + open console + pause/resume + quit") {
    let m = SlimMenu.entries(.active(mouseSeats: [1, 2]), paused: false, chinese: true)
    expect(m.count == 4)
    expect(m[0] == .status("● 活动中 · 1P 2P 鼠标"))
    expect(m[1] == .openConsole("打开控制台…"))
    expect(m[2] == .pauseResume("暂停"))
    expect(m[3] == .quit("退出"))
    expect(SlimMenu.entries(.pausedManually, paused: true, chinese: false)[2] == .pauseResume("Resume"))
    expect(SlimMenu.status(.streaming("Nightjar"), chinese: true) == "◐ 串流让权：Nightjar")
    expect(SlimMenu.status(.needsPermission, chinese: false).contains("Accessibility"))
}

test("settings migration v2 -> schema 3 keeps values and old keys") {
    var store: [String: Any] = [
        "touchpadSensitivityPreset": "fast", "dictationInputSourceID": "com.apple.inputmethod.SCIM.ITABC",
        "fnShortcut.up": "/Applications/Nightjar.app", "fnShortcut.left": "  ", "cursorSpeedMultiplier": 1.1,
        "feedback.haptics": false,
    ]
    let written = SettingsSchema.migrate(get: { store[$0] }, set: { store[$0] = $1 })
    expect(store["touchpadSensitivity"] as? String == "fast")
    expect(store["voice.inputSource"] as? String == "com.apple.inputmethod.SCIM.ITABC")
    expect((store["fnShortcuts"] as? [String: String]) == ["up": "/Applications/Nightjar.app"])
    expect(store["schemaVersion"] as? Int == 3)
    expect(store["touchpadSensitivityPreset"] as? String == "fast", "old key kept for a downgrade")
    expect(store["cursorSpeedMultiplier"] as? Double == 1.1 && store["feedback.haptics"] as? Bool == false)
    expect(written.contains("touchpadSensitivity"))
    expect(SettingsSchema.migrate(get: { store[$0] }, set: { store[$0] = $1 }).isEmpty, "idempotent")
    var newer: [String: Any] = ["touchpadSensitivity": "fine", "touchpadSensitivityPreset": "fast"]
    _ = SettingsSchema.migrate(get: { newer[$0] }, set: { newer[$0] = $1 })
    expect(newer["touchpadSensitivity"] as? String == "fine", "a value under the new key wins")
}


// MARK: - Stream exit / re-entry regression (shared rules with windows StreamReconnectTests)

test("dedup never merges pads that only share a model key (stale + fresh virtual pad)") {
    let active = SourceDedup.active([
        SourceDedup.Source(id: "stale", key: "model:dualSense:DualSense", transport: .streamVirtual),
        SourceDedup.Source(id: "fresh", key: "model:dualSense:DualSense", transport: .streamVirtual),
    ])
    expect(active == ["stale", "fresh"])
}

test("a pad that delivers input takes 1P from one that never did") {
    let s = SeatManager()
    s.sync([pad("stale", key: "k", rank: 1, used: false)], now: 0)
    s.sync([pad("stale", key: "k", rank: 1, used: false)], now: 3)
    expect(s.isEnabled("stale"), "sole pad fallback")
    s.sync([pad("stale", key: "k", rank: 1, used: false), pad("live", key: "k#2", rank: 1, used: false)], now: 4)
    s.sync([pad("stale", key: "k", rank: 1, used: false), pad("live", key: "k#2", rank: 1, used: true)], now: 9)
    expect(s.isEnabled("live") && s.isPrimary("live"))
}

test("stream exit and re-entry: 1P is back in mouse mode even if it was switched off") {
    let s = SeatManager()
    s.sync([pad("a", key: "model:dualSense:DualSense", rank: 1)], now: 0)
    expect(s.toggle("a") == false)
    s.sync([], now: 5)
    s.sync([pad("b", key: "model:dualSense:DualSense", rank: 1)], now: 30)
    expect(s.isEnabled("b") && s.isPrimary("b"))
}

// MARK: - DualSense haptics-mode enable report

test("enableAudioHapticsUSB report: size, report ID, and flag bytes") {
    let r = DualSenseHapticsReport.enableAudioHapticsUSB()
    expect(r.count == 63, "USB report is 63 bytes")
    expect(r[0] == 0x02, "report ID")
    expect(r[1] == 0x01, "valid_flag0: COMPATIBLE_VIBRATION only (re-enables audio haptics)")
    expect(r[2] == 0x00, "valid_flag1: not set (no mute control)")
    expect(r[3] == 0 && r[4] == 0, "rumble motors zero")
    expect(r[10] == 0x00, "MuteControl: not touched")
    for i in 2..<r.count where i != 0 && i != 1 {
        if i == 3 || i == 4 { continue }
        expect(r[i] == 0, "byte[\(i)] should be zero")
    }
}

test("isEnableAudioHaptics recognises the enable report and rejects rumble") {
    let enable = DualSenseHapticsReport.enableAudioHapticsUSB()
    expect(DualSenseHapticsReport.isEnableAudioHaptics(enable))
    expect(!DualSenseHapticsReport.isRumbleMode(enable))
    var rumble = [UInt8](repeating: 0, count: 63)
    rumble[0] = 0x02; rumble[1] = 0x03
    expect(!DualSenseHapticsReport.isEnableAudioHaptics(rumble))
    expect(DualSenseHapticsReport.isRumbleMode(rumble))
}

test("isEnableAudioHaptics rejects short / wrong-id / wrong-flag reports") {
    expect(!DualSenseHapticsReport.isEnableAudioHaptics([]))
    expect(!DualSenseHapticsReport.isEnableAudioHaptics([0x02]))
    expect(!DualSenseHapticsReport.isEnableAudioHaptics([0x02, 0x01, 0x00, 0x00]))
    expect(!DualSenseHapticsReport.isEnableAudioHaptics([0x31, 0x01, 0x00, 0x00, 0x00]))
    var wrongFlag = DualSenseHapticsReport.enableAudioHapticsUSB()
    wrongFlag[1] = 0x02
    expect(!DualSenseHapticsReport.isEnableAudioHaptics(wrongFlag), "0x02 alone disables haptics, not enables")
    wrongFlag[1] = 0x03
    expect(!DualSenseHapticsReport.isEnableAudioHaptics(wrongFlag), "0x03 is rumble mode")
    var withMotor = DualSenseHapticsReport.enableAudioHapticsUSB()
    withMotor[3] = 0x40
    expect(!DualSenseHapticsReport.isEnableAudioHaptics(withMotor), "motor bytes must be zero")
}

// MARK: - Split CoreAudio pairing (DS5Dongle speaker + mic at same USB location)

test("split pairing: output device (4 ch) wins over mic-only sibling") {
    let speaker = ControllerAudioDevice(id: 101, uid: "AppleUSBAudioEngine:DS5Dongle:14710000:1", name: "DS5Dongle", manufacturer: "awalol", outputChannels: 4, inputChannels: 0)
    let mic = ControllerAudioDevice(id: 102, uid: "AppleUSBAudioEngine:DS5Dongle:14710000:2", name: "DS5Dongle", manufacturer: "awalol", outputChannels: 0, inputChannels: 2)
    let pads: [(id: String, locationID: UInt32)] = [("edge", 0x14710000)]
    let result = ControllerAudio.pair(pads: pads, devices: [mic, speaker])
    expect(result["edge"]?.id == 101, "must pick the 4-channel output device, not the mic")
}

test("split pairing: sibling mic device does not pair with a second pad") {
    let speaker = ControllerAudioDevice(id: 101, uid: "AppleUSBAudioEngine:DS5Dongle:14710000:1", name: "DS5Dongle", manufacturer: "awalol", outputChannels: 4, inputChannels: 0)
    let mic = ControllerAudioDevice(id: 102, uid: "AppleUSBAudioEngine:DS5Dongle:14710000:2", name: "DS5Dongle", manufacturer: "awalol", outputChannels: 0, inputChannels: 2)
    let pads: [(id: String, locationID: UInt32)] = [("edge", 0x14710000), ("ds", 0x14720000)]
    let result = ControllerAudio.pair(pads: pads, devices: [mic, speaker])
    expect(result["edge"]?.id == 101)
    expect(result["ds"] == nil, "mic sibling must not pair with another pad")
}

test("original single-device pairing still works") {
    let d = ControllerAudioDevice(id: 200, uid: "AppleUSBAudioEngine:Sony:14720000:1", name: "DualSense", manufacturer: "Sony", outputChannels: 4, inputChannels: 2)
    let result = ControllerAudio.pair(pads: [("ds", 0x14720000)], devices: [d])
    expect(result["ds"]?.id == 200)
}

test("1:1 fallback pairing unchanged when no location match") {
    let d = ControllerAudioDevice(id: 300, uid: "AppleUSBAudioEngine:Sony:DEADBEEF:1", name: "DualSense", manufacturer: "Sony", outputChannels: 4, inputChannels: 2)
    let result = ControllerAudio.pair(pads: [("pad1", 0)], devices: [d])
    expect(result["pad1"]?.id == 300, "single pad + single device = 1:1 fallback")
}

// MARK: - Split CoreAudio mic detection (sibling input at same USB location)

test("siblingHasInput detects mic-only sibling at same USB location") {
    let speaker = ControllerAudioDevice(id: 101, uid: "AppleUSBAudioEngine:Sony Interactive Entertainment:DualSense Edge Wireless Controller:3100000:1", name: "DualSense Edge", manufacturer: "Sony", outputChannels: 4, inputChannels: 0)
    let mic = ControllerAudioDevice(id: 102, uid: "AppleUSBAudioEngine:Sony Interactive Entertainment:DualSense Edge Wireless Controller:3100000:2", name: "DualSense Edge", manufacturer: "Sony", outputChannels: 0, inputChannels: 2)
    let unrelated = ControllerAudioDevice(id: 200, uid: "AppleUSBAudioEngine:Other:31000001:1", name: "Other", manufacturer: "Other", outputChannels: 2, inputChannels: 1)
    expect(ControllerAudio.siblingHasInput(speaker, in: [speaker, mic]))
    expect(!ControllerAudio.siblingHasInput(speaker, in: [speaker]), "no mic sibling → false")
    expect(!ControllerAudio.siblingHasInput(speaker, in: [speaker, unrelated]), "31000001 must not match 3100000")
}

test("siblingHasInput does not match device with itself") {
    let combo = ControllerAudioDevice(id: 300, uid: "AppleUSBAudioEngine:Sony:DualSense:14200000:1", name: "DS", manufacturer: "Sony", outputChannels: 4, inputChannels: 2)
    expect(!ControllerAudio.siblingHasInput(combo, in: [combo]), "same device is not a sibling")
}

// MARK: - Edge Relay: canonical JSON

test("EdgeRelayCodec canonicalJSON produces sorted keys") {
    let p = EdgeRelayPacket(type: .fnSlot, slot: "up", timestamp: 1735500000.000, sequence: 42, sender: "mac-mini")
    let json = EdgeRelayCodec.canonicalJSON(p)
    expect(json == EdgeRelayTestVector.canonicalJSON, "canonical JSON mismatch: \(json)")
}

test("EdgeRelayCodec canonicalJSON omits null slot and sender") {
    let p = EdgeRelayPacket(type: .toggleMode, timestamp: 1000.000, sequence: 1)
    let json = EdgeRelayCodec.canonicalJSON(p)
    expect(!json.contains("slot"), "slot should be absent")
    expect(!json.contains("sender"), "sender should be absent")
    expect(json == "{\"seq\":1,\"ts\":1000.000,\"type\":\"toggle_mode\",\"v\":1}", "minimal JSON: \(json)")
}

test("EdgeRelayCodec canonicalJSON timestamp always has 3 decimals") {
    let p = EdgeRelayPacket(type: .ping, timestamp: 1000.0, sequence: 0)
    let json = EdgeRelayCodec.canonicalJSON(p)
    expect(json.contains("1000.000"), "should have 3 decimals: \(json)")
}

// MARK: - Edge Relay: encode / decode round trip

test("EdgeRelayCodec round trip encode/split/decode") {
    let original = EdgeRelayPacket(type: .voiceDown, timestamp: 1735500001.123, sequence: 7, sender: "test")
    let json = EdgeRelayCodec.canonicalJSON(original)
    let hmac = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789"
    let wire = EdgeRelayCodec.encode(original, hmac: hmac)
    guard let split = EdgeRelayCodec.split(wire) else { expect(false, "split failed"); return }
    expect(split.json == json, "json mismatch")
    expect(split.hmac == hmac, "hmac mismatch")
    guard let decoded = EdgeRelayCodec.decode(split.json) else { expect(false, "decode failed"); return }
    expect(decoded.type == .voiceDown)
    expect(decoded.sequence == 7)
    expect(decoded.sender == "test")
    expect(abs(decoded.timestamp - 1735500001.123) < 0.001)
}

test("EdgeRelayCodec decode rejects unknown version") {
    let json = "{\"v\":2,\"type\":\"ping\",\"ts\":1000.000,\"seq\":1}"
    expect(EdgeRelayCodec.decode(json) == nil, "should reject v2")
}

test("EdgeRelayCodec decode rejects unknown type") {
    let json = "{\"v\":1,\"type\":\"explode\",\"ts\":1000.000,\"seq\":1}"
    expect(EdgeRelayCodec.decode(json) == nil, "should reject unknown type")
}

// MARK: - Edge Relay: HMAC hex helpers

test("EdgeRelayHMAC hex round trip") {
    let bytes: [UInt8] = [0x00, 0xAB, 0xFF, 0x12]
    let hex = EdgeRelayHMAC.hexEncode(bytes)
    expect(hex == "00abff12", "hex encode: \(hex)")
    guard let decoded = EdgeRelayHMAC.hexDecode(hex) else { expect(false, "hex decode failed"); return }
    expect(decoded == bytes, "round trip failed")
}

test("EdgeRelayHMAC hexDecode rejects odd length") {
    expect(EdgeRelayHMAC.hexDecode("abc") == nil)
}

test("EdgeRelayHMAC constantTimeEqual works") {
    expect(EdgeRelayHMAC.constantTimeEqual([1, 2, 3], [1, 2, 3]))
    expect(!EdgeRelayHMAC.constantTimeEqual([1, 2, 3], [1, 2, 4]))
    expect(!EdgeRelayHMAC.constantTimeEqual([1, 2], [1, 2, 3]))
}

test("EdgeRelayHMAC constantTimeEqualHex case insensitive") {
    expect(EdgeRelayHMAC.constantTimeEqualHex("ABCDEF", "abcdef"))
    expect(!EdgeRelayHMAC.constantTimeEqualHex("abcdef", "abcdeg"))
}

// MARK: - Edge Relay: private IP validation

test("EdgeRelayNetwork isPrivateIP ipv4") {
    expect(EdgeRelayNetwork.isPrivateIP("10.0.0.1"))
    expect(EdgeRelayNetwork.isPrivateIP("10.255.255.255"))
    expect(EdgeRelayNetwork.isPrivateIP("172.16.0.1"))
    expect(EdgeRelayNetwork.isPrivateIP("172.31.255.255"))
    expect(!EdgeRelayNetwork.isPrivateIP("172.15.0.1"))
    expect(!EdgeRelayNetwork.isPrivateIP("172.32.0.1"))
    expect(EdgeRelayNetwork.isPrivateIP("192.168.0.1"))
    expect(EdgeRelayNetwork.isPrivateIP("192.168.255.255"))
    expect(!EdgeRelayNetwork.isPrivateIP("192.169.0.1"))
    expect(EdgeRelayNetwork.isPrivateIP("127.0.0.1"))
    expect(EdgeRelayNetwork.isPrivateIP("169.254.1.1"))
    expect(!EdgeRelayNetwork.isPrivateIP("8.8.8.8"))
    expect(!EdgeRelayNetwork.isPrivateIP("1.2.3.4"))
    expect(EdgeRelayNetwork.isPrivateIP("100.64.0.1"), "Tailscale CGNAT")
    expect(EdgeRelayNetwork.isPrivateIP("100.127.255.255"), "Tailscale CGNAT upper bound")
    expect(!EdgeRelayNetwork.isPrivateIP("100.128.0.1"), "above CGNAT range")
    expect(!EdgeRelayNetwork.isPrivateIP("100.63.255.255"), "below CGNAT range")
}

test("EdgeRelayNetwork isPrivateIP ipv6") {
    expect(EdgeRelayNetwork.isPrivateIP("::1"))
    expect(EdgeRelayNetwork.isPrivateIP("fe80::1"))
    expect(EdgeRelayNetwork.isPrivateIP("fe80::1%en0"))
    expect(EdgeRelayNetwork.isPrivateIP("fd12:3456::1"))
    expect(EdgeRelayNetwork.isPrivateIP("fc00::1"))
    expect(!EdgeRelayNetwork.isPrivateIP("2001:db8::1"))
    expect(EdgeRelayNetwork.isPrivateIP("::ffff:192.168.1.1"))
    expect(!EdgeRelayNetwork.isPrivateIP("::ffff:8.8.8.8"))
}

// MARK: - Edge Relay: replay window

test("EdgeRelayReplayWindow accepts valid packet") {
    var w = EdgeRelayReplayWindow()
    let now = 1735500000.0
    expect(w.check(sender: "mac", timestamp: now, sequence: 1, now: now) == .ok)
}

test("EdgeRelayReplayWindow rejects old timestamp") {
    var w = EdgeRelayReplayWindow()
    let now = 1735500000.0
    expect(w.check(sender: "mac", timestamp: now - 60, sequence: 1, now: now) == .timestampTooOld)
}

test("EdgeRelayReplayWindow rejects future timestamp") {
    var w = EdgeRelayReplayWindow()
    let now = 1735500000.0
    expect(w.check(sender: "mac", timestamp: now + 60, sequence: 1, now: now) == .timestampTooNew)
}

test("EdgeRelayReplayWindow rejects replayed sequence") {
    var w = EdgeRelayReplayWindow()
    let now = 1735500000.0
    expect(w.check(sender: "mac", timestamp: now, sequence: 5, now: now) == .ok)
    expect(w.check(sender: "mac", timestamp: now, sequence: 5, now: now) == .sequenceReplay)
    expect(w.check(sender: "mac", timestamp: now, sequence: 4, now: now) == .sequenceReplay)
    expect(w.check(sender: "mac", timestamp: now, sequence: 6, now: now) == .ok)
}

test("EdgeRelayReplayWindow tracks per sender") {
    var w = EdgeRelayReplayWindow()
    let now = 1735500000.0
    expect(w.check(sender: "a", timestamp: now, sequence: 10, now: now) == .ok)
    expect(w.check(sender: "b", timestamp: now, sequence: 1, now: now) == .ok)
    expect(w.check(sender: "a", timestamp: now, sequence: 10, now: now) == .sequenceReplay)
    expect(w.check(sender: "b", timestamp: now, sequence: 2, now: now) == .ok)
}

test("EdgeRelayReplayWindow session ID allows sequence restart") {
    var w = EdgeRelayReplayWindow()
    let now = 1735500000.0
    expect(w.check(sender: "mac#abc123", timestamp: now, sequence: 10, now: now) == .ok)
    expect(w.check(sender: "mac#abc123", timestamp: now, sequence: 5, now: now) == .sequenceReplay)
    expect(w.check(sender: "mac#def456", timestamp: now, sequence: 1, now: now) == .ok, "new session ID resets sequence")
}

test("EdgeRelayReplayWindow evicts LRU senders when over cap") {
    var w = EdgeRelayReplayWindow(maxAgeSec: 5.0)
    let base = 1000.0
    for i in 0..<70 {
        let t = base + Double(i) * 0.01
        expect(w.check(sender: "s\(i)", timestamp: t, sequence: 1, now: t) == .ok)
    }
    let now = base + 1.0
    // s0 was the oldest — should have been evicted by LRU; can restart seq
    expect(w.check(sender: "s0", timestamp: now, sequence: 1, now: now) == .ok, "evicted sender can restart seq")
    // s69 was the newest — should still be tracked; replayed seq is rejected
    expect(w.check(sender: "s69", timestamp: now, sequence: 1, now: now) == .sequenceReplay, "retained sender rejects replay")
    expect(w.check(sender: "s69", timestamp: now, sequence: 2, now: now) == .ok, "retained sender accepts new seq")
}

// MARK: - Edge Relay: cross-platform test vector

test("EdgeRelayTestVector canonical JSON matches") {
    let json = EdgeRelayCodec.canonicalJSON(EdgeRelayTestVector.packet)
    expect(json == EdgeRelayTestVector.canonicalJSON, "test vector JSON: \(json) != \(EdgeRelayTestVector.canonicalJSON)")
}

// MARK: - Right Back Paddle: 0.5 s hold-to-toggle (local and Edge Relay share HoldGesture)

/// Feeds `samples` (time, down) at 1 kHz-ish and returns the times the gesture fired.
func holdFires(_ g: inout HoldGesture, _ id: String, _ samples: [(Double, Bool)]) -> [Double] {
    var fired: [Double] = []
    for (t, down) in samples where g.update(id, down: down, now: t) { fired.append(t) }
    return fired
}

func holdTrace(from: Double, to: Double, down: Bool, step: Double = 0.01) -> [(Double, Bool)] {
    stride(from: from, through: to, by: step).map { ($0, down) }
}

test("right paddle hold: default threshold is exactly 0.5 s") {
    expect(PaddleHold.modeToggleSeconds == 0.5)
    expect(HoldGesture().holdSeconds == 0.5)
}

test("right paddle hold: short tap < 0.5 s is ignored") {
    for id in ["edge-local", "relay"] {
        var g = HoldGesture()
        let fired = holdFires(&g, id, holdTrace(from: 0, to: 0.49, down: true) + [(0.495, false)])
        expect(fired.isEmpty, "\(id): short tap must not fire")
        expect(!g.isPending(id), "\(id): released press is cleared")
    }
}

test("right paddle hold: fires once at 0.5 s while still held, never again while held") {
    for id in ["edge-local", "relay"] {
        var g = HoldGesture()
        expect(!g.update(id, down: true, now: 10.0))
        expect(!g.update(id, down: true, now: 10.499))
        expect(g.update(id, down: true, now: 10.5), "\(id): fires at exactly 0.5 s")
        let more = holdFires(&g, id, holdTrace(from: 10.51, to: 15.0, down: true))
        expect(more.isEmpty, "\(id): staying held must not re-fire")
    }
}

test("right paddle hold: release resets for the next hold") {
    var g = HoldGesture()
    let first = holdFires(&g, "p", holdTrace(from: 0, to: 0.8, down: true) + [(0.81, false)])
    expect(first.count == 1)
    // A short re-press after a fired hold still needs its own 0.5 s.
    expect(holdFires(&g, "p", holdTrace(from: 1.0, to: 1.3, down: true) + [(1.31, false)]).isEmpty)
    let second = holdFires(&g, "p", holdTrace(from: 2.0, to: 3.0, down: true))
    expect(second.count == 1, "second full hold fires once")
    if let t = second.first { expect(t >= 2.5 && t < 2.52, "fires at 0.5 s of the new hold, got \(t)") }
}

test("right paddle hold: blocked press (console, passthrough, already down) is spent until release") {
    var g = HoldGesture()
    expect(!g.update("p", down: true, blocked: true, now: 0))
    expect(holdFires(&g, "p", holdTrace(from: 0.01, to: 2.0, down: true)).isEmpty)
    expect(!g.update("p", down: false, now: 2.1))
    expect(holdFires(&g, "p", holdTrace(from: 3.0, to: 3.6, down: true)).count == 1)
}

test("right paddle hold: pads are independent; keepOnly forgets departed pads") {
    var g = HoldGesture()
    expect(!g.update("a", down: true, now: 0))
    expect(!g.update("b", down: true, now: 0.3))
    expect(g.update("a", down: true, now: 0.5))
    expect(!g.update("b", down: true, now: 0.6))
    expect(g.update("b", down: true, now: 0.8))
    g.keepOnly(["a"])
    expect(!g.isPending("b"))
    expect(!g.update("b", down: true, now: 0.9), "a reconnected pad starts a fresh hold")
}

// MARK: - Stream passthrough: controller audio / HD haptics suspension

/// Mirrors ControllerAudioManager's use of HapticsPassthroughGate: event re-asserts now and after
/// delays (cancellable tokens), pulses that may open the output / send the mode report.
struct PassthroughSim {
    var gate = HapticsPassthroughGate()
    var keeper = assertedKeeper(at: 0)
    var pending: [(due: Double, token: UInt64, reason: HapticsAssertReason)] = []
    var sent: [(at: Double, reason: HapticsAssertReason)] = []
    var outputOpen = true

    mutating func event(_ r: HapticsAssertReason, delays: [Double], now: Double) {
        keeper.note(r)
        guard let t = gate.token() else { return }
        standalone(now: now)
        for d in delays { pending.append((now + d, t, r)) }
    }
    mutating func standalone(now: Double) {
        guard gate.allowsDeviceIO, outputOpen, let r = keeper.standalone(now: now) else { return }
        keeper.asserted(now: now, ok: true)
        sent.append((now, r))
    }
    /// True when the pulse played on the HD output.
    mutating func pulse(now: Double) -> Bool {
        guard gate.allowsDeviceIO else { return false }
        if !outputOpen { outputOpen = true; keeper.note(.outputReopened) }
        if let r = keeper.beforePulse(now: now) { keeper.asserted(now: now, ok: true); sent.append((now, r)) }
        return true
    }
    mutating func setPassthrough(_ on: Bool, now: Double) {
        guard let tr = gate.set(on) else { return }
        if tr == .entered { outputOpen = false; pending.removeAll() }   // releaseAllOutputs
        else { event(.passthroughEnded, delays: HapticsPassthroughGate.endedReassertDelays, now: now) }
    }
    mutating func advance(to now: Double) {
        let due = pending.filter { $0.due <= now }
        pending.removeAll { $0.due <= now }
        for p in due where gate.isCurrent(p.token) {
            keeper.note(p.reason)
            standalone(now: p.due)
        }
    }
}

test("passthrough gate: idempotent transitions, each bumps the generation") {
    var g = HapticsPassthroughGate()
    expect(g.allowsDeviceIO && !g.suspended)
    expect(g.set(false) == nil, "already active: no transition")
    let t0 = g.token()!
    expect(g.isCurrent(t0))
    expect(g.set(true) == .entered)
    expect(g.set(true) == nil, "repeated updatePause while streaming is a no-op")
    expect(!g.allowsDeviceIO && g.token() == nil, "nothing is scheduled while suspended")
    expect(!g.isCurrent(t0), "work scheduled before passthrough is stale")
    expect(g.set(false) == .left)
    expect(g.set(false) == nil)
    expect(g.allowsDeviceIO && g.token() != nil)
    expect(!g.isCurrent(t0), "and stays stale after passthrough ends")
    expect(HapticsPassthroughGate.endedReassertDelays == [0.4])
}

test("passthrough: entering cancels the pending dictationEnded re-asserts (12:33 Nightjar case)") {
    var s = PassthroughSim()
    s.event(.dictationEnded, delays: [0.4, 1.5], now: 10.0)
    expect(s.sent.count == 1 && s.sent[0].reason == .dictationEnded, "immediate re-assert")
    expect(s.pending.count == 2)
    s.setPassthrough(true, now: 10.2)             // Nightjar frontmost before the delayed ones fire
    s.advance(to: 20)
    expect(s.sent.count == 1, "no delayed re-assert fires during passthrough, got \(s.sent.map { $0.reason })")
    expect(!s.outputOpen, "the HD output is released at once, not on the idle timer")
}

test("passthrough: delayed work from before entry is dropped even if the item still fires") {
    var g = HapticsPassthroughGate()
    let token = g.token()!
    g.set(true)
    expect(!g.isCurrent(token))
    g.set(false)
    expect(!g.isCurrent(token), "a re-assert from before a stream never fires after it either")
}

test("passthrough: no plays, events, notices or re-asserts while suspended") {
    var s = PassthroughSim()
    s.setPassthrough(true, now: 1)
    expect(!s.pulse(now: 2), "play refused")
    s.event(.dictationStarted, delays: [0.4, 1.5], now: 3)
    s.event(.recovery, delays: [], now: 4)
    s.keeper.note(.notice); s.standalone(now: 5)
    s.advance(to: 30)
    expect(s.sent.isEmpty, "nothing sent, got \(s.sent.map { $0.reason })")
    expect(s.pending.isEmpty, "nothing scheduled")
    expect(!s.outputOpen, "the output is never reopened during passthrough")
}

test("passthrough: leaving re-enables plays and schedules the .passthroughEnded re-assert") {
    var s = PassthroughSim()
    s.setPassthrough(true, now: 1)
    s.setPassthrough(false, now: 50)
    s.setPassthrough(false, now: 50.01)           // updatePause again: no double fire
    expect(s.pending.count == 1 && s.pending[0].reason == .passthroughEnded && abs(s.pending[0].due - 50.4) < 1e-9)
    expect(s.sent.isEmpty, "the output is closed: no standalone report until a pulse reopens it")
    expect(s.pulse(now: 50.1), "plays again")
    // The pulse reopens the released output, so the pending event reads .outputReopened: same report.
    expect(s.sent.count == 1 && [.passthroughEnded, .outputReopened].contains(s.sent[0].reason),
           "first pulse re-asserts, got \(s.sent.map { $0.reason })")
    s.advance(to: 51)
    expect(s.sent.count == 2 && s.sent[1].reason == .passthroughEnded && abs(s.sent[1].at - 50.4) < 1e-9,
           "the delayed 0.4 s re-assert fires once")
    s.advance(to: 60)
    expect(s.sent.count == 2)
}

test("passthrough: a stream re-entered before the 0.4 s re-assert cancels it again") {
    var s = PassthroughSim()
    s.setPassthrough(true, now: 1)
    s.setPassthrough(false, now: 5)
    _ = s.pulse(now: 5.05)
    let before = s.sent.count
    s.setPassthrough(true, now: 5.2)
    s.advance(to: 10)
    expect(s.sent.count == before, "pending .passthroughEnded re-assert dropped")
}

test("rumble: passthrough suspension refuses new patterns and supersedes running ones") {
    let c = RumbleCoalescer()
    let a = c.begin(target: "a", isClick: false, now: 0)!
    let b = c.begin(target: "b", isClick: false, now: 0)!
    c.setSuspended(true)
    expect(c.isSuspended)
    expect(!c.isCurrent(a) && !c.isCurrent(b), "running patterns on every pad stop")
    expect(c.begin(target: "a", isClick: false, now: 1) == nil)
    expect(c.begin(target: "c", isClick: true, now: 1) == nil)
    c.setSuspended(false)
    expect(!c.isSuspended)
    let a2 = c.begin(target: "a", isClick: false, now: 2)
    expect(a2 != nil && c.isCurrent(a2!), "rumble resumes after passthrough")
    expect(!c.isCurrent(a))
}

// MARK: - Speech relay: test-only SHA-256 / HMAC (CryptoKit is not available to the pure tests)

func testSHA256(_ message: [UInt8]) -> [UInt8] {
    let k: [UInt32] = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2]
    var h: [UInt32] = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19]
    var msg = message
    let bitLen = UInt64(message.count) * 8
    msg.append(0x80)
    while msg.count % 64 != 56 { msg.append(0) }
    for i in (0..<8).reversed() { msg.append(UInt8((bitLen >> (UInt64(i) * 8)) & 0xff)) }
    func rotr(_ x: UInt32, _ n: UInt32) -> UInt32 { (x >> n) | (x << (32 - n)) }
    for chunk in stride(from: 0, to: msg.count, by: 64) {
        var w = [UInt32](repeating: 0, count: 64)
        for i in 0..<16 {
            w[i] = UInt32(msg[chunk + 4 * i]) << 24 | UInt32(msg[chunk + 4 * i + 1]) << 16
                | UInt32(msg[chunk + 4 * i + 2]) << 8 | UInt32(msg[chunk + 4 * i + 3])
        }
        for i in 16..<64 {
            let s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3)
            let s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10)
            w[i] = w[i - 16] &+ s0 &+ w[i - 7] &+ s1
        }
        var a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7]
        for i in 0..<64 {
            let s1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25)
            let ch = (e & f) ^ (~e & g)
            let t1 = hh &+ s1 &+ ch &+ k[i] &+ w[i]
            let s0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22)
            let maj = (a & b) ^ (a & c) ^ (b & c)
            let t2 = s0 &+ maj
            hh = g; g = f; f = e; e = d &+ t1; d = c; c = b; b = a; a = t1 &+ t2
        }
        h[0] = h[0] &+ a; h[1] = h[1] &+ b; h[2] = h[2] &+ c; h[3] = h[3] &+ d
        h[4] = h[4] &+ e; h[5] = h[5] &+ f; h[6] = h[6] &+ g; h[7] = h[7] &+ hh
    }
    return h.flatMap { v in (0..<4).map { UInt8((v >> (24 - 8 * UInt32($0))) & 0xff) } }
}

func testHMACSHA256Hex(_ message: String, key: String) -> String {
    var k = Array(key.utf8)
    if k.count > 64 { k = testSHA256(k) }
    k += [UInt8](repeating: 0, count: 64 - k.count)
    let inner = testSHA256(k.map { $0 ^ 0x36 } + Array(message.utf8))
    return EdgeRelayHMAC.hexEncode(testSHA256(k.map { $0 ^ 0x5c } + inner))
}

test("speech relay: test HMAC helper reproduces the legacy vector") {
    expect(testHMACSHA256Hex(EdgeRelayTestVector.canonicalJSON, key: EdgeRelayTestVector.secret) == EdgeRelayTestVector.hmacHex)
    expect(EdgeRelayHMAC.hexEncode(testSHA256(Array("abc".utf8))) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
}

// MARK: - Speech relay: protocol

test("speech relay: legacy packets encode exactly as before") {
    let p = EdgeRelayTestVector.packet
    expect(EdgeRelayCodec.canonicalJSON(p) == EdgeRelayTestVector.canonicalJSON)
    for (type, raw) in [(EdgeRelayPacketType.voiceDown, "voice_down"), (.voiceUp, "voice_up"), (.toggleMode, "toggle_mode"),
                        (.ping, "ping"), (.pong, "pong")] {
        let json = EdgeRelayCodec.canonicalJSON(EdgeRelayPacket(type: type, timestamp: 1000.5, sequence: 7, sender: "m"))
        expect(json == "{\"sender\":\"m\",\"seq\":7,\"ts\":1000.500,\"type\":\"\(raw)\",\"v\":1}", json)
        let d = EdgeRelayCodec.decode(json)
        expect(d?.type == type && d?.text == nil && d?.msgId == nil && d?.state == nil)
    }
}

test("speech relay: type_text cross-platform vector (canonical JSON + HMAC)") {
    let json = EdgeRelayCodec.canonicalJSON(EdgeRelaySpeechTestVector.typeText)
    expect(json == EdgeRelaySpeechTestVector.typeTextCanonicalJSON, json)
    expect(testHMACSHA256Hex(json, key: EdgeRelaySpeechTestVector.secret) == EdgeRelaySpeechTestVector.typeTextHmacHex)
    let d = EdgeRelayCodec.decode(json)
    expect(d?.type == .typeText)
    expect(d?.text == EdgeRelaySpeechTestVector.typeTextText, "text survives JSON round trip")
    expect(d?.msgId == "a1b2c3-0" && d?.sequence == 43 && d?.sender == "mac-mini")
}

test("speech relay: voice_status cross-platform vector (canonical JSON + HMAC)") {
    let json = EdgeRelayCodec.canonicalJSON(EdgeRelaySpeechTestVector.voiceStatus)
    expect(json == EdgeRelaySpeechTestVector.voiceStatusCanonicalJSON, json)
    expect(testHMACSHA256Hex(json, key: EdgeRelaySpeechTestVector.secret) == EdgeRelaySpeechTestVector.voiceStatusHmacHex)
    let d = EdgeRelayCodec.decode(json)
    expect(d?.type == .voiceStatus && d?.state == "done" && d?.preview == "已输入：你好" && d?.reason == nil)
}

test("speech relay: voice_status error with reason, key order") {
    let p = EdgeRelaySpeech.voiceStatusPacket(.error, reason: "请在 Mac 授权麦克风与语音识别", timestamp: 1, sequence: 2, sender: nil)
    let json = EdgeRelayCodec.canonicalJSON(p)
    expect(json == "{\"reason\":\"请在 Mac 授权麦克风与语音识别\",\"seq\":2,\"state\":\"error\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}", json)
    expect(EdgeRelayCodec.decode(json)?.reason == "请在 Mac 授权麦克风与语音识别")
    let all = EdgeRelayPacket(type: .voiceStatus, slot: "s", timestamp: 1, sequence: 2, sender: "x",
                              text: "t", msgId: "m", state: "done", preview: "p", reason: "r")
    expect(EdgeRelayCodec.canonicalJSON(all) ==
           "{\"msg_id\":\"m\",\"preview\":\"p\",\"reason\":\"r\",\"sender\":\"x\",\"seq\":2,\"slot\":\"s\",\"state\":\"done\",\"text\":\"t\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}")
}

test("speech relay: escaping of special characters") {
    let cases: [(String, String)] = [
        ("a\"b", "a\\\"b"), ("a\\b", "a\\\\b"), ("l1\nl2", "l1\\nl2"), ("crlf\r\n", "crlf\\r\\n"),
        ("t\tt", "t\\tt"), ("\u{0}\u{1}\u{1f}", "\\u0000\\u0001\\u001f"), ("\u{8}\u{c}", "\\u0008\\u000c"),
        ("中文，标点。😀 / ok", "中文，标点。😀 / ok"), ("\"\u{301}", "\\\"\u{301}"),
    ]
    for (raw, escaped) in cases {
        expect(EdgeRelayCodec.escapeJSON(raw) == escaped, "escape \(escaped)")
        let p = EdgeRelayPacket(type: .typeText, timestamp: 1, sequence: 1, text: raw, msgId: "m")
        expect(EdgeRelayCodec.decode(EdgeRelayCodec.canonicalJSON(p))?.text == raw, "round trip \(escaped)")
    }
    expect(EdgeRelayCodec.escapeJSON("mac-mini#a1f3") == "mac-mini#a1f3", "legacy sender unchanged")
}

test("speech relay: UTF-8 Chinese + punctuation wire round trip") {
    let text = "今天天气不错，我们去公园吧！（真的？）……“好的”"
    let p = EdgeRelayPacket(type: .typeText, timestamp: 1735500000.25, sequence: 9, sender: "s", text: text, msgId: "id-1")
    let json = EdgeRelayCodec.canonicalJSON(p)
    let wire = EdgeRelayCodec.encode(p, hmac: testHMACSHA256Hex(json, key: "k"))
    guard let split = EdgeRelayCodec.split(wire) else { expect(false, "split"); return }
    expect(split.json == json)
    expect(EdgeRelayHMAC.constantTimeEqualHex(split.hmac, testHMACSHA256Hex(split.json, key: "k")))
    expect(EdgeRelayCodec.decode(split.json)?.text == text)
    expect(Array(json.utf8).count == json.utf8.count && json.contains("今天"), "CJK stays raw UTF-8")
}

test("speech relay: decode rejects incomplete speech packets") {
    expect(EdgeRelayCodec.decode("{\"seq\":1,\"text\":\"hi\",\"ts\":1.000,\"type\":\"type_text\",\"v\":1}") == nil)
    expect(EdgeRelayCodec.decode("{\"msg_id\":\"x\",\"seq\":1,\"ts\":1.000,\"type\":\"type_text\",\"v\":1}") == nil)
    expect(EdgeRelayCodec.decode("{\"seq\":1,\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}") == nil)
}

test("speech relay: preview / reason clipped to 120 Characters") {
    let long = String(repeating: "长", count: 200)
    let p = EdgeRelaySpeech.voiceStatusPacket(.done, preview: long, timestamp: 1, sequence: 1, sender: nil)
    expect(p.preview?.count == 121 && p.preview?.hasSuffix("…") == true)
    expect(EdgeRelaySpeech.clip("  ") == nil)
    expect(EdgeRelaySpeech.clip(" 短 ") == "短")
    expect(EdgeRelaySpeech.clip(nil) == nil)
}

// MARK: - Speech relay: chunking and retransmit plan

test("speech relay: short text is one chunk") {
    expect(EdgeRelaySpeech.chunks("你好") == ["你好"])
    expect(EdgeRelaySpeech.chunks("") == [])
}

test("speech relay: chunks <= 900 bytes on Character boundaries, joined back exactly") {
    let text = String(repeating: "中文，", count: 200) + String(repeating: "👨‍👩‍👧", count: 50) + "end"
    let parts = EdgeRelaySpeech.chunks(text)
    expect(parts.count > 1)
    expect(parts.allSatisfy { $0.utf8.count <= 900 }, "every chunk <= 900 bytes")
    expect(parts.joined() == text, "nothing lost or reordered")
    // No grapheme is split: each chunk's Characters are whole family emoji / CJK.
    expect(parts.allSatisfy { $0.unicodeScalars.first != "\u{200D}" })
    expect(parts.reduce(0) { $0 + $1.count } == text.count, "Character count preserved")
}

test("speech relay: chunk boundary exactly at the limit") {
    let text = String(repeating: "a", count: 900) + "b"
    let parts = EdgeRelaySpeech.chunks(text)
    expect(parts.map { $0.utf8.count } == [900, 1])
    let cjk = String(repeating: "字", count: 300)   // 3 bytes each = 900
    expect(EdgeRelaySpeech.chunks(cjk).count == 1)
    expect(EdgeRelaySpeech.chunks(cjk + "字").map { $0.utf8.count } == [900, 3])
}

test("speech relay: an oversized single Character is split on scalars") {
    let zalgo = "e" + String(repeating: "\u{301}", count: 20)   // one Character, 41 bytes
    let parts = EdgeRelaySpeech.chunks(zalgo, maxBytes: 10)
    expect(parts.allSatisfy { $0.utf8.count <= 10 })
    expect(parts.joined() == zalgo)
}

test("speech relay: retransmit plan = 3 copies, same msg_id, 40 ms apart, chunk order kept") {
    let plan = EdgeRelaySpeech.plan(text: "你好世界", baseID: "q7")
    expect(plan.count == 3)
    expect(plan.allSatisfy { $0.msgId == "q7" && $0.text == "你好世界" })
    expect(plan.map { $0.copy } == [0, 1, 2])
    expect(zip(plan.map { $0.delay }, [0.0, 0.04, 0.08]).allSatisfy { abs($0 - $1) < 1e-9 })

    let long = String(repeating: "字", count: 700)   // 2100 bytes -> 3 chunks
    let p2 = EdgeRelaySpeech.plan(text: long, baseID: "z")
    expect(p2.count == 9)
    expect(p2.map { $0.msgId } == ["z-0", "z-0", "z-0", "z-1", "z-1", "z-1", "z-2", "z-2", "z-2"])
    expect(zip(p2, p2.dropFirst()).allSatisfy { $1.delay > $0.delay }, "strictly increasing send times")
    var seen: [String] = []
    for s in p2 where !seen.contains(s.msgId) { seen.append(s.msgId) }
    expect(seen == ["z-0", "z-1", "z-2"], "every copy of chunk i goes before chunk i+1")
    expect(Set(p2.map { $0.msgId }).count == 3)
    var typed = ""
    var ids = Set<String>()
    for s in p2 where ids.insert(s.msgId).inserted { typed += s.text }
    expect(typed == long)
}

test("speech relay: retransmits get new increasing seq and pass the PC replay window") {
    let plan = EdgeRelaySpeech.plan(text: String(repeating: "字", count: 400), baseID: "r")
    var w = EdgeRelayReplayWindow()
    var seq: UInt64 = 41
    let t0 = 1735500000.0
    var packets: [EdgeRelayPacket] = []
    for s in plan {
        seq += 1
        packets.append(EdgeRelaySpeech.typeTextPacket(s, timestamp: t0 + s.delay, sequence: seq, sender: "mac#1"))
    }
    expect(zip(packets, packets.dropFirst()).allSatisfy { $1.sequence > $0.sequence })
    expect(packets.allSatisfy { w.check(sender: "mac#1", timestamp: $0.timestamp, sequence: $0.sequence, now: $0.timestamp) == .ok },
           "every retransmit is accepted by the replay window")
    expect(packets[0].msgId == packets[1].msgId && packets[1].msgId == packets[2].msgId)
    // Re-sending the same datagram (same seq) is what the replay window rejects.
    expect(w.check(sender: "mac#1", timestamp: t0, sequence: packets[0].sequence, now: t0 + 0.5) == .sequenceReplay)
}

// MARK: - Speech relay: hybrid trigger state machine

struct VRDriver {
    var m = VoiceRelayMachine()
    var t = 0.0
    var log: [VoiceRelayCommand] = []
    var left = false, mic = false, create = false, blocked = false, passthrough = true
    @discardableResult
    mutating func step(_ dt: Double = 0.01) -> [VoiceRelayCommand] {
        t += dt
        let c = m.update(passthrough: passthrough, leftPaddle: left, mic: mic, create: create, createBlocked: blocked, now: t)
        log += c
        return c
    }
    mutating func run(_ seconds: Double) { let end = t + seconds; while t < end - 1e-9 { step() } }
}

func vrReady() -> VRDriver {
    var d = VRDriver()
    d.step()   // passthrough begins (seeding)
    return d
}

test("voice relay: hold >= 0.35 s is push-to-talk") {
    var d = vrReady()
    d.left = true
    expect(d.step() == [.start(.leftPaddle)], "listening starts on press")
    d.run(0.5)
    expect(d.m.phase == .listening(.pushToTalk))
    d.left = false
    expect(d.step() == [.finish(.pushToTalkRelease)])
    expect(d.m.phase == .finishing)
    d.m.finishCompleted()
    expect(d.m.phase == .idle)
}

test("voice relay: tap < 0.35 s toggles; the next press finishes") {
    var d = vrReady()
    d.left = true; d.step()
    d.run(0.1)
    d.left = false
    expect(d.step() == [], "a tap keeps listening")
    expect(d.m.phase == .listening(.tapToggle))
    d.run(3)
    expect(d.m.isListening, "no speech yet: no silence stop")
    d.left = true
    expect(d.step() == [.finish(.toggleStop)])
    d.run(0.5)
    d.left = false
    expect(d.step() == [], "release of the stopping press does nothing")
    d.m.finishCompleted()
    d.left = true
    expect(d.step() == [.start(.leftPaddle)], "ready for the next session")
}

test("voice relay: mic button has the same hybrid") {
    var d = vrReady()
    d.mic = true
    expect(d.step() == [.start(.mic)])
    d.run(0.6)
    d.mic = false
    expect(d.step() == [.finish(.pushToTalkRelease)])
}

// PR #24 (spec change): tap-to-toggle used to finish 2.5 s after the last speech. Jack's rule: until
// the second tap it never stops, whatever the pauses.
test("voice relay: tap-to-toggle is never ended by silence, only by the second tap") {
    var d = vrReady()
    d.left = true; d.step(); d.left = false; d.step()
    expect(d.m.phase == .listening(.tapToggle))
    d.run(5)
    expect(d.m.isListening, "silence before any speech never stops")
    d.m.noteSpeech(now: d.t)
    d.run(2.0)
    expect(d.m.isListening, "2.0 s of silence keeps listening")
    d.m.noteSpeech(now: d.t)
    d.run(30)
    expect(d.m.isListening, "30 s of silence after speech keeps listening")
    expect(d.m.silence(now: d.t).map { $0 >= 29.9 } == true, "the silence is only measured")
    expect(!d.log.contains(where: { if case .finish = $0 { return true }; return false }), "no finish at all so far")
    d.left = true
    expect(d.step() == [.finish(.toggleStop)], "the second tap ends it")
}

test("voice relay: PTT hold is never ended by silence") {
    var d = vrReady()
    d.left = true; d.step()
    d.m.noteSpeech(now: d.t)
    d.run(6)
    expect(d.m.phase == .listening(.pushToTalk))
}

// PR #24 (spec change): the forgotten-mic safety cap went from 30 s to 10 minutes.
test("voice relay: 10-minute safety cap for toggle and PTT (and nothing before it)") {
    var d = vrReady()
    d.left = true; d.step(); d.left = false; d.step()
    d.run(30.5)
    expect(d.m.isListening, "30 s is no longer a limit")
    for _ in 0..<56 { d.m.noteSpeech(now: d.t); d.run(10) }   // talking on and off for 9 more minutes
    expect(d.m.isListening, "still listening after 9.8 minutes")
    d.run(10.0)
    expect(d.log.last == .finish(.maxDuration), "the 600 s cap")

    var p = vrReady()
    p.mic = true; p.step()
    p.run(599)
    expect(p.m.phase == .listening(.pushToTalk), "a held button listens for up to 10 minutes")
    p.run(1.1)
    expect(p.log.last == .finish(.maxDuration))
    p.mic = false
    expect(p.step() == [], "release after the cap does nothing")
}

test("voice relay: leaving stream passthrough cancels the session") {
    var d = vrReady()
    d.left = true; d.step()
    d.passthrough = false
    expect(d.step() == [.cancel("stream passthrough ended")])
    expect(d.m.phase == .idle)
    expect(d.step() == [], "cancel is sent once")
    var f = vrReady()
    f.left = true; f.step(); f.run(0.5); f.left = false; f.step()
    expect(f.m.phase == .finishing)
    f.passthrough = false
    expect(f.step() == [.cancel("stream passthrough ended")], "finishing is cancelled too")
    var idle = vrReady()
    idle.passthrough = false
    expect(idle.step() == [], "idle leaves silently")
}

test("voice relay: a button already held when passthrough begins is not a fresh press") {
    var d = VRDriver()
    d.left = true; d.mic = true; d.create = true
    expect(d.step() == [], "seeding")
    d.run(3)
    expect(d.log.isEmpty, "held paddle / mic / Create never start")
    d.left = false; d.mic = false; d.create = false
    d.step()
    expect(d.log.isEmpty, "their release does nothing")
    d.left = true
    expect(d.step() == [.start(.leftPaddle)], "the next real press starts")

    // Re-entering passthrough re-seeds.
    var e = vrReady()
    e.passthrough = false; e.step()
    e.left = true; e.step()
    e.passthrough = true
    expect(e.step() == [], "paddle held across re-entry is spent")
    e.run(1)
    expect(e.log.isEmpty)
}

test("voice relay: Create held 2 s toggles; a short Create does nothing") {
    var d = vrReady()
    d.create = true
    d.run(1.0)
    d.create = false
    d.step()
    expect(d.log.isEmpty, "short Create: nothing on the Mac")
    d.create = true
    d.run(2.05)
    expect(d.log == [.start(.create)], "fires once at 2 s, still held")
    expect(d.m.phase == .listening(.tapToggle))
    d.run(1)
    d.create = false
    d.step()
    expect(d.m.isListening, "Create release does not stop")
    d.create = true
    d.run(2.05)
    expect(d.log.last == .finish(.toggleStop), "Create 2 s again stops")
}

test("voice relay: Fn / Options + Create never counts") {
    var d = vrReady()
    d.create = true; d.blocked = true
    d.step()
    d.blocked = false
    d.run(3)
    expect(d.log.isEmpty, "a blocked Create press is spent")
}

test("voice relay: Create 2 s or paddle press stops a session started elsewhere") {
    var d = vrReady()
    d.mic = true; d.step(); d.mic = false; d.step()   // tap-to-toggle via mic
    d.left = true
    expect(d.step() == [.finish(.toggleStop)])
    d.left = false; d.step()
    d.m.finishCompleted()
    d.create = true; d.run(2.05)
    expect(d.log.last == .start(.create))
    d.create = false; d.step()
    d.mic = true
    expect(d.step() == [.finish(.toggleStop)])
}

test("voice relay: presses while finishing are ignored; safety frees a stuck session") {
    var d = vrReady()
    d.left = true; d.step(); d.run(0.5); d.left = false; d.step()
    d.left = true
    expect(d.step() == [], "busy finishing")
    d.left = false; d.step()
    d.run(4.1)
    expect(d.m.phase == .idle, "finishing safety")
    d.left = true
    expect(d.step() == [.start(.leftPaddle)])
}

test("voice relay: startFailed returns to idle and the release is ignored") {
    var d = vrReady()
    d.left = true; d.step()
    d.m.startFailed()
    d.run(0.5)
    d.left = false
    expect(d.step() == [])
    expect(d.m.phase == .idle)
}

test("voice relay: sessionEnded frees a listening session (recognizer ended early)") {
    var d = vrReady()
    d.left = true; d.step(); d.left = false; d.step()
    expect(d.m.phase == .listening(.tapToggle))
    d.m.sessionEnded()
    expect(d.m.phase == .idle)
    d.left = true
    expect(d.step() == [.start(.leftPaddle)], "next press starts a new session")
}

test("voice relay: noteSpeech outside listening is ignored") {
    var d = vrReady()
    d.m.noteSpeech(now: d.t)
    d.left = true; d.step(); d.left = false; d.step()
    d.run(3)
    expect(d.m.isListening, "earlier speech note did not arm the silence timer")
}

test("voice relay: mode setting defaults to remote dictation") {
    expect(VoiceRelayMode.from(nil) == .remoteDictation)
    expect(VoiceRelayMode.from("junk") == .remoteDictation)
    expect(VoiceRelayMode.from("win-h") == .windowsVoiceTyping)
    expect(VoiceRelayMode.from("remote-dictation") == .remoteDictation)
}

test("voice relay: transcript choice prefers final, falls back to latest partial") {
    expect(VoiceRelayTranscript.choose(final: "最终。", latestPartial: "最") == "最终。")
    expect(VoiceRelayTranscript.choose(final: nil, latestPartial: " 部分 ") == "部分")
    expect(VoiceRelayTranscript.choose(final: "  ", latestPartial: "部分") == "部分")
    expect(VoiceRelayTranscript.choose(final: nil, latestPartial: nil) == nil)
    expect(VoiceRelayTranscript.choose(final: "", latestPartial: "\n") == nil)
}

// MARK: - Speech relay: capture device choice

test("voice relay device: prefers the input-only DualSense device") {
    let devices = [
        VoiceRelayInputDevice(id: 10, name: "USB Composite Device", inputChannels: 1, outputChannels: 2),
        VoiceRelayInputDevice(id: 20, name: "DualSense Edge Wireless Controller", inputChannels: 0, outputChannels: 4),
        VoiceRelayInputDevice(id: 21, name: "DualSense Edge Wireless Controller", inputChannels: 2, outputChannels: 0),
        VoiceRelayInputDevice(id: 30, name: "MacBook Speakers", inputChannels: 0, outputChannels: 2),
    ]
    expect(VoiceRelayDeviceChoice.choose(devices: devices, defaultInputID: 10)?.id == 21)
}

test("voice relay device: falls back to the system default input") {
    let devices = [
        VoiceRelayInputDevice(id: 10, name: "USB Composite Device", inputChannels: 1, outputChannels: 2),
        VoiceRelayInputDevice(id: 20, name: "DualSense Edge Wireless Controller", inputChannels: 0, outputChannels: 4),
    ]
    expect(VoiceRelayDeviceChoice.choose(devices: devices, defaultInputID: 10)?.id == 10)
    expect(VoiceRelayDeviceChoice.choose(devices: devices, defaultInputID: 0) == nil, "no default input")
    expect(VoiceRelayDeviceChoice.choose(devices: devices, defaultInputID: 20) == nil, "default without input channels")
}

test("voice relay device: never binds a combined DualSense in/out device") {
    let combined = [VoiceRelayInputDevice(id: 5, name: "DualSense Wireless Controller", inputChannels: 2, outputChannels: 4)]
    expect(VoiceRelayDeviceChoice.choose(devices: combined, defaultInputID: 0) == nil)
    expect(VoiceRelayDeviceChoice.choose(devices: combined, defaultInputID: 5) == nil, "not even as the default input")
}

test("voice relay device: prefers the Edge among several DualSense mics") {
    let devices = [
        VoiceRelayInputDevice(id: 1, name: "DualSense Wireless Controller", inputChannels: 2, outputChannels: 0),
        VoiceRelayInputDevice(id: 2, name: "DualSense Edge Wireless Controller", inputChannels: 2, outputChannels: 0),
    ]
    expect(VoiceRelayDeviceChoice.choose(devices: devices, defaultInputID: 0)?.id == 2)
}

test("voice relay config change: stale / completed / ending sessions ignore it") {
    typealias C = VoiceRelayConfigChange
    expect(C.decide(sessionCurrent: false, ending: false, completed: false, engineRunning: false, deviceAvailable: true, recoveriesUsed: 0) == .ignoreStale)
    expect(C.decide(sessionCurrent: true, ending: true, completed: false, engineRunning: false, deviceAvailable: true, recoveriesUsed: 0) == .ignoreStale, "finish in progress")
    expect(C.decide(sessionCurrent: true, ending: false, completed: true, engineRunning: false, deviceAvailable: true, recoveriesUsed: 0) == .ignoreStale)
    expect(C.decide(sessionCurrent: false, ending: false, completed: false, engineRunning: true, deviceAvailable: true, recoveriesUsed: 0) == .ignoreStale)
    expect(C.decide(sessionCurrent: true, ending: true, completed: false, engineRunning: false, deviceAvailable: false, recoveriesUsed: 1) == .ignoreStale, "never finishes twice")
}

test("voice relay config change: engine still running -> ignore, never abort") {
    typealias C = VoiceRelayConfigChange
    expect(C.decide(sessionCurrent: true, ending: false, completed: false, engineRunning: true, deviceAvailable: true, recoveriesUsed: 0) == .ignoreStillRunning)
    expect(C.decide(sessionCurrent: true, ending: false, completed: false, engineRunning: true, deviceAvailable: true, recoveriesUsed: 1) == .ignoreStillRunning, "even after the recovery")
}

test("voice relay config change: engine stopped -> one recovery, then finish") {
    typealias C = VoiceRelayConfigChange
    expect(C.maxRecoveries == 1)
    expect(C.decide(sessionCurrent: true, ending: false, completed: false, engineRunning: false, deviceAvailable: true, recoveriesUsed: 0) == .recover)
    expect(C.decide(sessionCurrent: true, ending: false, completed: false, engineRunning: false, deviceAvailable: true, recoveriesUsed: 1) == .finish, "stopped again")
    expect(C.decide(sessionCurrent: true, ending: false, completed: false, engineRunning: false, deviceAvailable: true, recoveriesUsed: 2) == .finish)
}

test("voice relay config change: device gone -> finish without recovering") {
    expect(VoiceRelayConfigChange.decide(sessionCurrent: true, ending: false, completed: false, engineRunning: false, deviceAvailable: false, recoveriesUsed: 0) == .finish)
}

test("voice relay config change: recovery result") {
    expect(VoiceRelayConfigChange.keepListening(after: .restarted))
    expect(!VoiceRelayConfigChange.keepListening(after: .startFailed), "start failed -> finish")
    expect(!VoiceRelayConfigChange.keepListening(after: .invalidFormat), "invalid format -> finish")
    expect(!VoiceRelayConfigChange.keepListening(after: .bindFailed), "re-bind failed -> finish")
}

test("voice relay config change: AVFAudio exception during recovery -> finish") {
    expect(!VoiceRelayConfigChange.keepListening(after: .audioException), "caught exception -> finish, never keep a half-built tap")
}

// Crash 2026-12-31 00:57:19: client 2 ch 44100 Hz (stale, from the default input) vs hardware 2 ch 48000 Hz.
let vrHw48 = VoiceRelayFormatFacts(sampleRate: 48_000, channels: 2)
let vrClient441 = VoiceRelayFormatFacts(sampleRate: 44_100, channels: 2)

test("voice relay tap format: usable formats") {
    expect(vrHw48.isUsable)
    expect(VoiceRelayFormatFacts(sampleRate: 16_000, channels: 1).isUsable)
    expect(!VoiceRelayFormatFacts(sampleRate: 0, channels: 2).isUsable, "0 Hz")
    expect(!VoiceRelayFormatFacts(sampleRate: 48_000, channels: 0).isUsable, "0 ch (agg device, sub-device #channels = 0)")
    expect(!VoiceRelayFormatFacts(sampleRate: .nan, channels: 2).isUsable, "NaN")
    expect(!VoiceRelayFormatFacts(sampleRate: .infinity, channels: 2).isUsable, "inf")
    expect(!VoiceRelayFormatFacts(sampleRate: 4_000, channels: 2).isUsable, "absurdly low")
    expect(!VoiceRelayFormatFacts(sampleRate: 48_000, channels: 200).isUsable, "absurd channel count")
    expect(vrHw48.matches(VoiceRelayFormatFacts(sampleRate: 48_000.2, channels: 2)), "rounding noise")
    expect(!vrHw48.matches(vrClient441), "the crash: 44.1 vs 48 kHz")
    expect(!vrHw48.matches(VoiceRelayFormatFacts(sampleRate: 48_000, channels: 1)), "channel count")
    expect(vrHw48.summary == "2 ch 48000 Hz", vrHw48.summary)
}

test("voice relay tap format: settled formats tap with the client format at once") {
    typealias T = VoiceRelayTapFormat
    expect(T.decide(device: vrHw48, hardware: vrHw48, client: vrHw48, canWait: true) == .useClient)
    expect(T.decide(device: nil, hardware: vrHw48, client: vrHw48, canWait: true) == .useClient, "device side unreadable")
    expect(T.decide(device: VoiceRelayFormatFacts(sampleRate: 0, channels: 0), hardware: vrHw48, client: vrHw48, canWait: true) == .useClient,
           "unusable device-side read is ignored")
    expect(T.decide(device: vrHw48, hardware: vrHw48, client: vrHw48, canWait: false) == .useClient)
}

test("voice relay tap format: the 00:57:19 mismatch never reaches installTap with 44.1 kHz") {
    typealias T = VoiceRelayTapFormat
    expect(T.decide(device: vrHw48, hardware: vrHw48, client: vrClient441, canWait: true) == .wait, "wait for the re-sync first")
    expect(T.decide(device: vrHw48, hardware: vrHw48, client: vrClient441, canWait: false) == .useHardware(vrHw48),
           "still stale: tap at the hardware rate, never the stale client rate")
    // AVFAudio's hardware view lagging behind the device: wait, then follow AVFAudio (what installTap checks).
    expect(T.decide(device: vrHw48, hardware: vrClient441, client: vrClient441, canWait: true) == .wait)
    expect(T.decide(device: vrHw48, hardware: vrClient441, client: vrClient441, canWait: false) == .useHardware(vrClient441))
}

test("voice relay tap format: unusable hardware is never tapped") {
    typealias T = VoiceRelayTapFormat
    let zero = VoiceRelayFormatFacts(sampleRate: 0, channels: 0)
    expect(T.decide(device: nil, hardware: zero, client: zero, canWait: true) == .wait)
    expect(T.decide(device: nil, hardware: zero, client: zero, canWait: false) == .invalid)
    expect(T.decide(device: vrHw48, hardware: zero, client: vrHw48, canWait: false) == .invalid, "0-ch hardware")
    expect(T.decide(device: nil, hardware: vrHw48, client: zero, canWait: false) == .useHardware(vrHw48), "0-ch client")
}

test("voice relay tap format: settle budget is short and bounded") {
    expect(VoiceRelayTapFormat.maxWaits >= 1 && VoiceRelayTapFormat.maxWaits <= 10)
    let total = Double(VoiceRelayTapFormat.maxWaits) * VoiceRelayTapFormat.settleInterval
    expect(total > 0 && total <= 0.5, "at most 0.5 s added before listening: \(total)")
}

test("voice relay AVFAudio fault: what the session does") {
    typealias F = VoiceRelayAudioFault
    expect(F.outcome(call: .installTap, phase: .starting) == .failStart)
    expect(F.outcome(call: .engineStart, phase: .starting) == .failStart)
    expect(F.outcome(call: .installTap, phase: .recovering) == .finishSession)
    expect(F.outcome(call: .engineStart, phase: .recovering) == .finishSession)
    for call in [VoiceRelayAudioCall.installTap, .removeTap, .engineStart, .engineStop] {
        expect(F.outcome(call: call, phase: .cleanup) == .logOnly, "cleanup never escalates: \(call)")
    }
    for phase in [VoiceRelayFaultPhase.starting, .recovering] {
        expect(F.outcome(call: .removeTap, phase: phase) == .logOnly, "defensive removeTap")
        expect(F.outcome(call: .engineStop, phase: phase) == .logOnly)
    }
}

test("voice relay AVFAudio fault: log line carries name and reason; HUD hint is short") {
    let f = VoiceRelayAudioFault(call: .installTap, name: "com.apple.coreaudio.avfaudio",
                                 reason: "Failed to create tap due to format mismatch, <AVAudioFormat 0x1:  2 ch,  44100 Hz, Float32, deinterleaved>\n")
    expect(f.logLine.contains("installTap"), f.logLine)
    expect(f.logLine.contains("com.apple.coreaudio.avfaudio"), f.logLine)
    expect(f.logLine.contains("Failed to create tap due to format mismatch"), f.logLine)
    expect(!f.logLine.hasSuffix("\n"), "trimmed")
    let empty = VoiceRelayAudioFault(call: .engineStart, name: "", reason: "  ")
    expect(empty.logLine == "voice relay: AVFAudio exception in engine.start caught: -: -", empty.logLine)
    expect(!VoiceRelayHint.audioFault.isEmpty && VoiceRelayHint.audioFault.count <= 40, "fits voice_status reason")
    expect(VoiceRelayHint.audioFault != VoiceRelayHint.nothingRecognized)
}

test("voice relay capture level: dBFS and session summary") {
    typealias L = VoiceRelayCaptureLevel
    expect(L.dbfs(peak: 1) == 0)
    expect(abs(L.dbfs(peak: 0.5) - (-6.0206)) < 0.01)
    expect(L.dbfs(peak: 0) == -160)
    expect(L.dbfs(peak: -1) == -160)
    expect(L.dbfs(peak: .nan) == -160)
    expect(L.dbfs(peak: 1e-12) == -160, "floored")
    expect(L.summary(buffers: 0, frames: 0, sampleRate: 48_000, peak: 0) == "no audio buffers captured")
    let loud = L.summary(buffers: 47, frames: 48_000, sampleRate: 48_000, peak: 0.25)
    expect(loud == "captured 47 buffers (1.0 s), peak -12 dBFS", loud)
    let silent = L.summary(buffers: 10, frames: 9_600, sampleRate: 48_000, peak: 0.0001)
    expect(silent.hasSuffix("(silent: mic muted / no signal?)"), silent)
    let noRate = L.summary(buffers: 1, frames: 1024, sampleRate: 0, peak: 0.5)
    expect(noRate.hasPrefix("captured 1 buffers (0.0 s)"), noRate)
}

// MARK: - Accessibility health (healthlogic.swift)

func axStep(_ h: inout AccessibilityHealth, _ trusted: Bool, stream: Bool = false, pad: Bool = true, held: Bool = false) -> AccessibilityHealthActions {
    h.update(trusted: trusted, streamPassthrough: stream, padAvailable: pad, buttonsHeld: held)
}

test("accessibility health: launch trusted is quiet, steady polls do nothing") {
    var h = AccessibilityHealth()
    expect(h.state == .unknown && !h.warning)
    let a = axStep(&h, true)
    expect(a.transition == .launchTrusted)
    expect(!a.releaseButtons && a.showAlert == nil && !a.buzz && !a.hideAlert && !a.flushStuckInput)
    expect(a.updateIcon)
    expect(h.state == .trusted && !h.warning)
    for _ in 0..<20 { expect(axStep(&h, true).isEmpty, "trusted poll is a no-op") }
}

test("accessibility health: launch untrusted -> release, warning, HUD, one buzz") {
    var h = AccessibilityHealth()
    let a = axStep(&h, false)
    expect(a.transition == .launchUntrusted)
    expect(a.releaseButtons && a.updateIcon)
    expect(a.showAlert == .missingAtLaunch)
    expect(a.buzz)
    expect(h.warning && h.reason == .missingAtLaunch && h.alertShown)
    for _ in 0..<20 { expect(axStep(&h, false).isEmpty, "no repeated HUD / buzz") }
}

test("accessibility health: launch untrusted before any pad connects buzzes once the pad arrives") {
    var h = AccessibilityHealth()
    let a = axStep(&h, false, pad: false)
    expect(a.showAlert == .missingAtLaunch && !a.buzz, "HUD right away, buzz waits for a pad")
    expect(axStep(&h, false, pad: false).isEmpty)
    let b = axStep(&h, false, pad: true)
    expect(b.buzz && b.showAlert == nil, "buzz once the controller connects, HUD not re-shown")
    expect(axStep(&h, false, pad: true).isEmpty)
    expect(axStep(&h, false, pad: false).isEmpty, "pad leaving changes nothing")
    expect(axStep(&h, false, pad: true).isEmpty, "and coming back does not buzz again")
}

test("accessibility health: trusted -> untrusted -> trusted, with a held drag") {
    var h = AccessibilityHealth()
    _ = axStep(&h, true)
    let lost = axStep(&h, false, held: true)
    expect(lost.transition == .lost)
    expect(lost.releaseButtons, "held buttons released immediately")
    expect(lost.showAlert == .lost && lost.buzz && lost.updateIcon)
    expect(lost.logLine?.contains("LOST") ?? false)
    expect(h.warning && h.reason == .lost && h.buttonsHeldAtLoss)
    let again = axStep(&h, false, held: true)
    expect(again.releaseButtons, "tick guard: still held while untrusted -> release again")
    expect(again.showAlert == nil && !again.buzz && !again.updateIcon, "but no new alert")
    expect(axStep(&h, false).isEmpty)
    let back = axStep(&h, true)
    expect(back.transition == .restored)
    expect(back.hideAlert && back.updateIcon)
    expect(back.flushStuckInput, "button was held at loss: flush stuck up events")
    expect(!back.releaseButtons && back.showAlert == nil && !back.buzz)
    expect(!h.warning && !h.alertShown && h.reason == nil && !h.buttonsHeldAtLoss)
    expect(axStep(&h, true).isEmpty)
}

test("accessibility health: loss without held buttons does not flush on recovery") {
    var h = AccessibilityHealth()
    _ = axStep(&h, true)
    _ = axStep(&h, false)
    let back = axStep(&h, true)
    expect(back.hideAlert && !back.flushStuckInput)
}

test("accessibility health: every new episode alerts again") {
    var h = AccessibilityHealth()
    _ = axStep(&h, true)
    for i in 0..<3 {
        let lost = axStep(&h, false)
        expect(lost.transition == .lost && lost.showAlert == .lost && lost.buzz, "episode \(i)")
        expect(axStep(&h, false).isEmpty)
        expect(axStep(&h, true).transition == .restored)
    }
    var l = AccessibilityHealth()
    _ = axStep(&l, false)
    _ = axStep(&l, true)
    expect(axStep(&l, false).showAlert == .lost, "after a launch episode, a later loss says 'lost'")
}

test("accessibility health: stream passthrough hides the HUD and holds the buzz") {
    var h = AccessibilityHealth()
    _ = axStep(&h, true)
    let lost = axStep(&h, false, stream: true, held: true)
    expect(lost.transition == .lost && lost.releaseButtons && lost.updateIcon)
    expect(lost.showAlert == nil && !lost.buzz, "no HUD over the stream, no buzz (stream owns haptics)")
    expect(axStep(&h, false, stream: true).isEmpty)
    let left = axStep(&h, false, stream: false)
    expect(left.showAlert == .lost && left.buzz, "stream left: HUD + buzz now")
    let streamAgain = axStep(&h, false, stream: true)
    expect(streamAgain.hideAlert && streamAgain.showAlert == nil && !streamAgain.buzz)
    let leftAgain = axStep(&h, false, stream: false)
    expect(leftAgain.showAlert == .lost && !leftAgain.buzz, "HUD back, buzz only once per episode")
    _ = axStep(&h, false, stream: true)
    let back = axStep(&h, true, stream: true)
    expect(back.transition == .restored && !back.hideAlert, "HUD already hidden by the stream")
    expect(!h.alertShown)
}

test("accessibility health: alert text, haptic pattern, icon state") {
    let zhLost = AccessibilityAlertText.title(.lost, chinese: true)
    expect(zhLost == "辅助功能权限已失效，请在系统设置中重新打开", zhLost)
    expect(AccessibilityAlertText.title(.lost, chinese: false).contains("System Settings"))
    expect(AccessibilityAlertText.title(.missingAtLaunch, chinese: true).contains("辅助功能"))
    expect(AccessibilityAlertText.title(.missingAtLaunch, chinese: false) != AccessibilityAlertText.title(.lost, chinese: false))
    expect(AccessibilityAlertHaptic.pulseOffsets.count == 3)
    expect(AccessibilityAlertHaptic.pulseOffsets == AccessibilityAlertHaptic.pulseOffsets.sorted() && AccessibilityAlertHaptic.pulseOffsets.first == 0)
    expect((AccessibilityAlertHaptic.pulseOffsets.last ?? 9) < 1.0, "short")
    expect(AccessibilityAlertHaptic.intent == .voiceOff, "gentle existing intent (Windows waveform parity)")
    expect(MenuBarIconState.resolve(trusted: false, active: true) == .warning, "never looks active without permission")
    expect(MenuBarIconState.resolve(trusted: false, active: false) == .warning)
    expect(MenuBarIconState.resolve(trusted: true, active: true) == .active)
    expect(MenuBarIconState.resolve(trusted: true, active: false) == .inactive)
}

test("accessibility prompt cooldown (KeepAlive restarts)") {
    let now = Date(timeIntervalSince1970: 1_000_000)
    expect(AccessibilityPromptPolicy.shouldPrompt(lastPromptAt: nil, now: now))
    expect(!AccessibilityPromptPolicy.shouldPrompt(lastPromptAt: now.addingTimeInterval(-5), now: now), "crash restart 5 s later: no prompt")
    expect(!AccessibilityPromptPolicy.shouldPrompt(lastPromptAt: now.addingTimeInterval(-599), now: now))
    expect(AccessibilityPromptPolicy.shouldPrompt(lastPromptAt: now.addingTimeInterval(-600), now: now))
    expect(AccessibilityPromptPolicy.shouldPrompt(lastPromptAt: now.addingTimeInterval(3600), now: now), "clock went backwards")
}

// MARK: - Single instance (healthlogic.swift)

test("single instance: lock decisions") {
    typealias P = SingleInstancePolicy
    expect(P.decide(.acquired, elapsed: 0) == .run(locked: true))
    expect(P.decide(.acquired, elapsed: 2.9) == .run(locked: true))
    expect(P.decide(.failed(errno: 13), elapsed: 0) == .run(locked: false), "cannot lock: fail open, still run")
    expect(P.decide(.heldByOther, elapsed: 0) == .retry(after: P.retryInterval), "holder may be exiting: wait")
    expect(P.decide(.heldByOther, elapsed: P.waitBudget - 2 * P.retryInterval) == .retry(after: P.retryInterval))
    expect(P.decide(.heldByOther, elapsed: P.waitBudget) == .exitDuplicate, "live holder: exit (status 0)")
    expect(P.decide(.heldByOther, elapsed: 60) == .exitDuplicate)
    expect(P.waitBudget >= 1 && P.waitBudget < 5, "below the LaunchAgent ThrottleInterval")
    // Simulated waits: a holder that exits after 1.2 s is waited for; one that never exits is not.
    func simulate(holderExitsAt: Double?) -> (InstanceLockDecision, Double) {
        func attempt(at t: Double) -> InstanceLockAttempt {
            if let exit = holderExitsAt, t >= exit { return .acquired }
            return .heldByOther
        }
        var t = 0.0
        var d = P.decide(attempt(at: 0), elapsed: 0)
        while case .retry(let after) = d {
            t += after
            d = P.decide(attempt(at: t), elapsed: t)
        }
        return (d, t)
    }
    let exiting = simulate(holderExitsAt: 1.2)
    expect(exiting.0 == .run(locked: true) && exiting.1 >= 1.2 && exiting.1 < 1.5, "\(exiting)")
    let live = simulate(holderExitsAt: nil)
    expect(live.0 == .exitDuplicate && live.1 <= P.waitBudget + 1e-9, "\(live)")
    let home = URL(fileURLWithPath: "/Users/jack")
    expect(P.lockURL(home: home).path == "/Users/jack/Library/Caches/GamepadMouseBar/instance.lock")
    expect(P.parsePID("4242\n") == 4242)
    expect(P.parsePID(" 17 ") == 17)
    expect(P.parsePID("") == nil && P.parsePID("abc") == nil && P.parsePID("0") == nil && P.parsePID("-3") == nil)
}

// MARK: - Code signing selection (healthlogic.swift; same goldens as scripts/test-signing.sh)

let sigHashA = "0123456789ABCDEF0123456789ABCDEF01234567"
let sigHashB = "89abcdef0123456789abcdef0123456789abcdef"
let sigNone = "     0 valid identities found\n"
let sigLocal = "  1) \(sigHashB) \"Apple Development: Someone (TEAMID)\"\n  2) \(sigHashA) \"GamepadMouseBar Local Signing\"\n     2 valid identities found\n"
let sigDupe = "  1) \(sigHashA) \"GamepadMouseBar Local Signing\"\n  2) \(sigHashB) \"GamepadMouseBar Local Signing\"\n     2 valid identities found\n"
let sigOther = "  1) \(sigHashB) \"My Own Cert\"\n     1 valid identities found\n"

test("signing: designated requirement string") {
    expect(SigningPolicy.designatedRequirement(commonName: "GamepadMouseBar Local Signing")
        == "designated => identifier \"io.github.jackliu27.GamepadMouseBar\" and certificate leaf[subject.CN] = \"GamepadMouseBar Local Signing\"")
    expect(SigningPolicy.designatedRequirement(commonName: "My Own Cert")
        == "designated => identifier \"io.github.jackliu27.GamepadMouseBar\" and certificate leaf[subject.CN] = \"My Own Cert\"")
    expect(!SigningPolicy.designatedRequirement(commonName: "X").contains("cdhash"), "no cdhash: stable across rebuilds")
    expect(SigningPolicy.bundleID == "io.github.jackliu27.GamepadMouseBar")
}

test("signing: parse find-identity output") {
    let ids = SigningPolicy.parseIdentities(sigLocal)
    expect(ids.count == 2)
    expect(ids.first?.hash == sigHashB.uppercased() && ids.first?.name == "Apple Development: Someone (TEAMID)")
    expect(ids.last?.hash == sigHashA && ids.last?.name == "GamepadMouseBar Local Signing")
    expect(SigningPolicy.parseIdentities(sigNone).isEmpty)
    expect(SigningPolicy.parseIdentities("").isEmpty)
    expect(SigningPolicy.parseIdentities("  1) nothex \"X\"\n  2) \(sigHashA)\n").isEmpty, "malformed lines ignored")
}

test("signing: identity selection (env override, keychain, ad-hoc fallback)") {
    typealias S = SigningPolicy
    if case .adhoc = S.choose(envIdentity: nil, findIdentityOutput: sigNone) {} else { expect(false, "CI: no identity -> ad-hoc") }
    if case .adhoc = S.choose(envIdentity: "", findIdentityOutput: sigOther) {} else { expect(false, "other identities only -> ad-hoc") }
    expect(S.choose(envIdentity: nil, findIdentityOutput: sigLocal) == .stable(identity: sigHashA, commonName: "GamepadMouseBar Local Signing"))
    expect(S.choose(envIdentity: nil, findIdentityOutput: sigDupe) == .stable(identity: sigHashA, commonName: "GamepadMouseBar Local Signing"), "duplicates: first, by hash")
    expect(S.choose(envIdentity: "-", findIdentityOutput: sigLocal) == .adhoc(reason: "GMB_SIGN_IDENTITY=- (forced ad-hoc)"))
    expect(S.choose(envIdentity: "My Own Cert", findIdentityOutput: sigOther) == .stable(identity: sigHashB.uppercased(), commonName: "My Own Cert"))
    expect(S.choose(envIdentity: "  My Own Cert ", findIdentityOutput: sigOther) == .stable(identity: sigHashB.uppercased(), commonName: "My Own Cert"))
    expect(S.choose(envIdentity: sigHashB, findIdentityOutput: sigOther) == .stable(identity: sigHashB.uppercased(), commonName: "My Own Cert"), "hash override")
    if case .error(let m) = S.choose(envIdentity: "My Own Cert", findIdentityOutput: sigNone) {
        expect(m.contains("My Own Cert"), m)
    } else { expect(false, "explicit identity missing -> error, never silent ad-hoc") }
}

test("signing: classify the running app's requirement") {
    typealias S = SigningPolicy
    expect(S.classify(requirement: "cdhash H\"0123abcd\"") == .adhoc)
    expect(S.classify(requirement: "# designated => cdhash H\"0123abcd\"") == .adhoc)
    expect(S.classify(requirement: "") == .adhoc)
    expect(S.classify(requirement: S.designatedRequirement(commonName: "GamepadMouseBar Local Signing")) == .stable(commonName: "GamepadMouseBar Local Signing"))
    expect(S.classify(requirement: "identifier \"io.github.jackliu27.GamepadMouseBar\" and certificate leaf[subject.CN] = \"My Own Cert\" and certificate leaf = H\"abc\"") == .stable(commonName: "My Own Cert"))
    expect(S.classify(requirement: "identifier \"x\" and anchor apple generic") == .other)
}

// MARK: - Hardening (hardeninglogic.swift): display clamping (P0-6 e)

func dr(_ x: Double, _ y: Double, _ w: Double, _ h: Double) -> DisplayRect { DisplayRect(x: x, y: y, width: w, height: h) }

test("display clamp: no displays leaves the point unchanged (never indexes [0])") {
    let p = DisplayClamp.clamp(x: 123.5, y: -40, displays: [])
    expect(p.x == 123.5 && p.y == -40, "\(p)")
    let zero = DisplayClamp.clamp(x: 5000, y: 5000, displays: [dr(0, 0, 0, 0)])
    expect(zero.x == 5000 && zero.y == 5000, "a 0 x 0 display mid-reconfiguration is not usable")
    let nan = DisplayClamp.clamp(x: 10, y: 10, displays: [dr(.nan, 0, 100, 100)])
    expect(nan.x == 10 && nan.y == 10)
    let inf = DisplayClamp.clamp(x: .infinity, y: 3, displays: [dr(0, 0, 100, 100)])
    expect(inf.x == .infinity && inf.y == 3, "non-finite input is passed through, not crashed on")
}

test("display clamp: single display") {
    let tv = [dr(0, 0, 3840, 2160)]
    let inside = DisplayClamp.clamp(x: 100, y: 200, displays: tv)
    expect(inside.x == 100 && inside.y == 200)
    let right = DisplayClamp.clamp(x: 5000, y: 300, displays: tv)
    expect(right.x == 3839 && right.y == 300, "\(right)")
    let corner = DisplayClamp.clamp(x: -50, y: -10, displays: tv)
    expect(corner.x == 0 && corner.y == 0)
    let bottom = DisplayClamp.clamp(x: 10, y: 99_999, displays: tv)
    expect(bottom.y == 2159)
}

test("display clamp: multiple displays, point on one, between, outside") {
    let ds = [dr(0, 0, 1920, 1080), dr(1920, 0, 2560, 1440)]
    let onSecond = DisplayClamp.clamp(x: 3000, y: 1300, displays: ds)
    expect(onSecond.x == 3000 && onSecond.y == 1300, "inside the taller second display stays")
    let belowFirst = DisplayClamp.clamp(x: 500, y: 1300, displays: ds)
    expect(belowFirst.x == 500 && belowFirst.y == 1079, "nearest = first display: \(belowFirst)")
    let farRight = DisplayClamp.clamp(x: 9000, y: 100, displays: ds)
    expect(farRight.x == 1920 + 2560 - 1 && farRight.y == 100)
    let skipBroken = DisplayClamp.clamp(x: 50, y: 50, displays: [dr(0, 0, 0, 0), dr(1000, 0, 800, 600)])
    expect(skipBroken.x == 1000 && skipBroken.y == 50, "unusable display ignored: \(skipBroken)")
}

test("display clamp: last known good layout while the TV is off") {
    let good = [dr(0, 0, 3840, 2160)]
    expect(DisplayClamp.effective(current: [], lastGood: good) == good)
    expect(DisplayClamp.effective(current: [dr(0, 0, 0, 0)], lastGood: good) == good)
    let now = [dr(0, 0, 1920, 1080)]
    expect(DisplayClamp.effective(current: now, lastGood: good) == now, "a real current layout wins")
    expect(DisplayClamp.effective(current: [], lastGood: []).isEmpty)
    let p = DisplayClamp.clamp(x: 9000, y: 9000, displays: DisplayClamp.effective(current: [], lastGood: good))
    expect(p.x == 3839 && p.y == 2159)
}

// MARK: - Hardening: Accessibility trust cache (P0-9)

test("AX trust cache: first call probes, then cached within the interval") {
    var c = AXTrustCache()
    var probes = 0
    var r = c.current(now: 10) { probes += 1; return true }
    expect(r.trusted && r.probed && r.changed && probes == 1)
    for i in 1..<288 {   // one second of 144 Hz ticks, twice per tick
        r = c.current(now: 10 + Double(i) / 288) { probes += 1; return true }
    }
    expect(probes == 2, "about one probe per 0.5 s, not 288 per second: \(probes)")
    r = c.current(now: 10.9) { probes += 1; return false }
    expect(r.trusted && !r.probed, "a cached value is not re-probed inside the interval")
}

test("AX trust cache: refresh after the interval; transitions detected") {
    var c = AXTrustCache(interval: 0.5)
    _ = c.current(now: 0) { true }
    var r = c.current(now: 0.49) { false }
    expect(r.trusted && !r.probed)
    r = c.current(now: 0.5) { false }
    expect(!r.trusted && r.probed && r.changed, "trusted -> untrusted seen after the interval")
    r = c.current(now: 1.2) { false }
    expect(r.probed && !r.changed, "same value: not a change")
    r = c.current(now: 1.8) { true }
    expect(r.trusted && r.changed, "untrusted -> trusted (recovery) seen")
}

test("AX trust cache: invalidation on activation / wake probes at once") {
    var c = AXTrustCache()
    _ = c.current(now: 5) { true }
    expect(!c.needsProbe(now: 5.1))
    c.invalidate()
    expect(c.needsProbe(now: 5.1))
    let r = c.current(now: 5.1) { false }
    expect(r.probed && !r.trusted && r.changed)
    expect(!c.needsProbe(now: 5.2), "the invalidation is consumed by one probe")
    expect(c.needsProbe(now: 4.0), "a clock that ran backwards forces a probe")
    var fresh = AXTrustCache()
    expect(fresh.needsProbe(now: 0) && fresh.value == nil)
    fresh.record(false, now: 0)
    expect(fresh.value == false && fresh.probes == 1)
}

test("AX trust cache feeds the health state machine: loss / recovery still acted on") {
    var c = AXTrustCache()
    var h = AccessibilityHealth()
    var trusted = true
    func step(_ now: Double) -> AccessibilityHealthActions {
        let t = c.current(now: now) { trusted }.trusted
        return h.update(trusted: t, streamPassthrough: false, padAvailable: true, buttonsHeld: true)
    }
    _ = step(0)
    trusted = false
    expect(step(0.1).isEmpty, "inside the interval: still the cached value")
    let lost = step(0.6)
    expect(lost.transition == .lost && lost.releaseButtons && lost.showAlert == .lost)
    trusted = true
    c.invalidate()   // e.g. System Settings closed -> app activation
    let back = step(0.7)
    expect(back.transition == .restored && back.hideAlert)
}

// MARK: - Hardening: sleep / wake recovery (P0-10)

test("wake recovery: full plan on wake, sleep releases input") {
    var w = WakeRecovery()
    let sleep = w.handle(.willSleep, now: 100)
    expect(sleep?.releaseInput == true && sleep?.cancelVoice == true && sleep?.refreshRelay == false)
    expect(w.asleep)
    guard let wake = w.handle(.didWake, now: 101) else { expect(false, "wake must recover"); return }
    expect(wake.releaseInput && wake.resetCursor && wake.cancelVoice && wake.invalidateTrust)
    expect(wake.recheckControllers && wake.refreshRelay && wake.recheckFrontApp)
    expect(wake.followUpAfter == WakeRecovery.followUpDelay)
    expect(wake.logLine != nil)
    expect(!w.asleep && w.fullRecoveries == 1)
    let f = w.followUp()
    expect(f.recheckControllers && f.invalidateTrust && !f.releaseInput && f.followUpAfter == nil,
           "the follow-up never re-fires (no loop) and does not touch held input")
}

test("wake recovery: repeated notifications are coalesced") {
    var w = WakeRecovery()
    expect(w.handle(.didWake, now: 10) != nil, "a wake without a seen sleep still recovers")
    expect(w.handle(.didWake, now: 11) == nil, "duplicate didWake")
    expect(w.handle(.screensDidWake, now: 12) == nil, "screens wake right after a system wake adds nothing")
    expect(w.fullRecoveries == 1)
    expect(w.handle(.didWake, now: 10 + WakeRecovery.coalesceWindow + 0.1) != nil, "after the window it runs again")
    _ = w.handle(.willSleep, now: 30)
    expect(w.handle(.didWake, now: 30.5) != nil, "a real sleep in between is never coalesced away")
}

test("wake recovery: display sleep only, and screen parameter changes") {
    var w = WakeRecovery()
    guard let screens = w.handle(.screensDidWake, now: 50) else { expect(false); return }
    expect(screens.invalidateTrust && screens.recheckControllers && screens.releaseInput)
    expect(!screens.refreshRelay && !screens.cancelVoice && screens.followUpAfter == nil, "network did not move")
    expect(w.handle(.screensDidWake, now: 51) == nil)
    let p1 = w.handle(.screenParametersChanged, now: 60)
    expect(p1?.resetCursor == true && p1?.logLine != nil && p1?.releaseInput == false)
    let p2 = w.handle(.screenParametersChanged, now: 60.5)
    expect(p2?.resetCursor == true && p2?.logLine == nil, "always handled, logged at most once per window")
    let p3 = w.handle(.screenParametersChanged, now: 60 + WakeRecovery.parametersLogWindow + 0.1)
    expect(p3?.logLine != nil)
}

// MARK: - Hardening: Edge Relay connection lifecycle (P0-10)

test("edge relay link: first send creates, ready keeps it") {
    var l = EdgeRelayLink()
    expect(l.phase == .idle)
    expect(l.handle(.send, now: 0) == .create(generation: 1))
    expect(l.phase == .connecting)
    expect(l.handle(.send, now: 0.01) == .none, "no second connection while connecting")
    expect(l.handle(.ready(generation: 1), now: 0.02) == .none)
    expect(l.phase == .ready)
    expect(l.handle(.send, now: 1) == .none)
}

test("edge relay link: waiting -> recreate on the next send (rate limited)") {
    var l = EdgeRelayLink()
    _ = l.handle(.send, now: 0)
    _ = l.handle(.waiting(generation: 1), now: 0.1)
    expect(l.phase == .waiting)
    expect(l.handle(.send, now: 0.5) == .none, "type_text copies 40 ms apart do not churn sockets")
    expect(l.handle(.send, now: EdgeRelayLink.waitingRecreateInterval) == .recreate(generation: 2))
    expect(l.phase == .connecting && l.generation == 2)
    expect(l.handle(.waiting(generation: 1), now: 2.1) == .none, "stale waiting of the old connection")
    expect(l.phase == .connecting)
}

test("edge relay link: failed -> torn down, next send recreates") {
    var l = EdgeRelayLink()
    _ = l.handle(.send, now: 0)
    _ = l.handle(.ready(generation: 1), now: 0)
    expect(l.handle(.failed(generation: 1), now: 1) == .tearDown)
    expect(l.phase == .idle)
    expect(l.handle(.failed(generation: 1), now: 1.1) == .none, "repeat failure of a dropped connection")
    expect(l.handle(.send, now: 1.2) == .create(generation: 2))
}

test("edge relay link: stale callbacks from an old connection are ignored") {
    var l = EdgeRelayLink()
    _ = l.handle(.send, now: 0)
    _ = l.handle(.wake, now: 1)
    _ = l.handle(.send, now: 2)
    expect(l.generation == 2)
    expect(l.handle(.failed(generation: 1), now: 2.1) == .none, "old failure must not tear down gen 2")
    expect(l.handle(.cancelled(generation: 1), now: 2.1) == .none)
    expect(l.handle(.ready(generation: 1), now: 2.1) == .none)
    expect(l.phase == .connecting)
    _ = l.handle(.ready(generation: 2), now: 2.2)
    expect(l.phase == .ready)
    expect(l.handle(.cancelled(generation: 2), now: 3) == .none)
    expect(l.phase == .idle, "the current connection cancelled -> next send creates")
    expect(l.handle(.send, now: 3.1) == .create(generation: 3))
}

test("edge relay link: wake / path change / config change refresh the connection") {
    var l = EdgeRelayLink()
    expect(l.handle(.wake, now: 0) == .none, "nothing to drop")
    expect(l.handle(.pathChanged(signature: "satisfied en0"), now: 0) == .none, "first path update = monitor start")
    _ = l.handle(.send, now: 1)
    _ = l.handle(.ready(generation: 1), now: 1)
    expect(l.handle(.pathChanged(signature: "satisfied en0"), now: 2) == .none, "same path is no change")
    expect(l.handle(.pathChanged(signature: "satisfied en1"), now: 3) == .tearDown, "Wi-Fi -> Ethernet")
    expect(l.handle(.send, now: 3.1) == .create(generation: 2))
    _ = l.handle(.ready(generation: 2), now: 3.2)
    expect(l.handle(.wake, now: 4) == .tearDown)
    expect(l.handle(.send, now: 4.1) == .create(generation: 3))
    expect(l.handle(.configChanged, now: 5) == .tearDown)
    expect(l.handle(.configChanged, now: 5.1) == .none)
    expect(l.handle(.pathChanged(signature: "unsatisfied"), now: 6) == .none, "idle: nothing to drop, signature kept")
    expect(l.pathSignature == "unsatisfied")
}

// MARK: - Hardening: single-press mouse mode toggle (P0-12)

/// Mirrors AppDelegate.toggleControllerMouseMode on a SeatManager + global switch.
func modeToggle(_ s: SeatManager, _ enabled: inout Bool, _ id: String, stream: Bool = false) -> MouseModeToggleDecision {
    let d = MouseModeToggle.decide(streamPassthrough: stream, globalEnabled: enabled, padEnabled: s.isEnabled(id))
    switch d {
    case .turnOn: s.setEnabled(id, true); enabled = true
    case .turnOff: s.setEnabled(id, false)
    case .ignoreStreaming: break
    }
    return d
}

test("mode toggle: global paused with the pad flag on -> the FIRST press turns mouse mode on") {
    let s = SeatManager()
    s.sync([pad("edge", rank: 2)], now: 0)
    var enabled = false   // menu Pause
    expect(s.isEnabled("edge"), "pad flag still on")
    expect(modeToggle(s, &enabled, "edge") == .turnOn, "first press: on (the old code turned the pad off)")
    expect(enabled && s.isEnabled("edge"))
    expect(modeToggle(s, &enabled, "edge") == .turnOff)
    expect(!s.isEnabled("edge") && enabled)
}

test("mode toggle: normal on / off, streaming ignored") {
    expect(MouseModeToggle.decide(streamPassthrough: false, globalEnabled: true, padEnabled: true) == .turnOff)
    expect(MouseModeToggle.decide(streamPassthrough: false, globalEnabled: true, padEnabled: false) == .turnOn)
    expect(MouseModeToggle.decide(streamPassthrough: false, globalEnabled: false, padEnabled: false) == .turnOn)
    expect(MouseModeToggle.decide(streamPassthrough: false, globalEnabled: false, padEnabled: true) == .turnOn)
    for g in [false, true] { for p in [false, true] {
        expect(MouseModeToggle.decide(streamPassthrough: true, globalEnabled: g, padEnabled: p) == .ignoreStreaming)
    } }
}

test("mode toggle: multi-pad stays additive; 2P never steals 1P") {
    let s = SeatManager()
    s.sync([pad("edge", rank: 2)], now: 0)
    s.sync([pad("edge", rank: 2), pad("xbox")], now: 5)
    var enabled = true
    expect(modeToggle(s, &enabled, "xbox") == .turnOn)
    expect(s.isEnabled("edge") && s.isEnabled("xbox"), "turning 2P on is additive")
    expect(s.isPrimary("edge"))
    expect(modeToggle(s, &enabled, "xbox") == .turnOff)
    expect(s.isEnabled("edge") && !s.isEnabled("xbox"))
    enabled = false
    expect(modeToggle(s, &enabled, "xbox") == .turnOn, "2P while globally paused: on with one press")
    expect(enabled && s.isEnabled("xbox") && s.isEnabled("edge"), "1P keeps its own flag")
    expect(s.isPrimary("edge"))
    expect(s.setEnabled("ghost", true) == nil, "unknown pad: no seat, nothing changes")
    expect(!s.isEnabled("ghost"))
    expect(s.toggle("edge") == false && s.toggle("edge") == true, "toggle() keeps its old semantics")
}

// MARK: - Hardening: log rotation policy (P0-9, same numbers as Windows)

test("log rotation: 5 MB threshold, one .1 backup") {
    let L = LogRotationPolicy.self
    expect(L.appMaxBytes == 5 * 1024 * 1024)
    expect(!L.shouldRotate(currentBytes: L.appMaxBytes - 100, appendBytes: 100, maxBytes: L.appMaxBytes), "exactly at the cap: no")
    expect(L.shouldRotate(currentBytes: L.appMaxBytes - 100, appendBytes: 101, maxBytes: L.appMaxBytes))
    expect(!L.shouldRotate(currentBytes: 0, appendBytes: 10 * 1024 * 1024, maxBytes: L.appMaxBytes), "an empty file never rotates")
    expect(!L.shouldRotate(currentBytes: 100, appendBytes: 100, maxBytes: 0), "0 = unlimited")
    expect(L.backupPath("/Users/jack/Library/Logs/GamepadMouseBar.log") == "/Users/jack/Library/Logs/GamepadMouseBar.log.1")
    expect(L.retryAfterBytes == 64 * 1024)
}

// MARK: - Hardening: voice relay permissions (P0-12)

test("voice permission: never asked while streaming -> request + immediate HUD hint (no hang)") {
    let P = VoicePermissionPolicy.self
    let both = P.decide(speech: .notDetermined, mic: .notDetermined, streamPassthrough: true)
    expect(both.requestSpeech && both.requestMic && !both.wait)
    expect(both.failHint == VoiceRelayHint.firstUsePermissions)
    expect(VoiceRelayHint.firstUsePermissions == "首次使用需在 Mac 桌面允许麦克风与语音识别权限")
    let micOnly = P.decide(speech: .authorized, mic: .notDetermined, streamPassthrough: true)
    expect(!micOnly.requestSpeech && micOnly.requestMic && micOnly.failHint == VoiceRelayHint.firstUseMicrophone)
    let speechOnly = P.decide(speech: .notDetermined, mic: .authorized, streamPassthrough: true)
    expect(speechOnly.requestSpeech && !speechOnly.requestMic && speechOnly.failHint == VoiceRelayHint.firstUseSpeech)
    for h in [VoiceRelayHint.firstUsePermissions, VoiceRelayHint.firstUseMicrophone, VoiceRelayHint.firstUseSpeech] {
        expect(h.count <= EdgeRelaySpeech.maxStatusChars, "fits voice_status reason")
    }
}

test("voice permission: granted proceeds; denied keeps the old hints; desktop waits (bounded)") {
    let P = VoicePermissionPolicy.self
    let ok = P.decide(speech: .authorized, mic: .authorized, streamPassthrough: true)
    expect(ok.proceed && ok == VoicePermissionPlan())
    let denied = P.decide(speech: .denied, mic: .denied, streamPassthrough: true)
    expect(denied.failHint == VoiceRelayHint.permissions && !denied.requestMic && !denied.requestSpeech)
    expect(P.decide(speech: .authorized, mic: .denied, streamPassthrough: true).failHint == VoiceRelayHint.microphone)
    expect(P.decide(speech: .restricted, mic: .authorized, streamPassthrough: false).failHint == VoiceRelayHint.speech)
    let mixed = P.decide(speech: .denied, mic: .notDetermined, streamPassthrough: true)
    expect(mixed.requestMic && mixed.failHint == VoiceRelayHint.permissions, "ask for the undetermined one meanwhile")
    let desktop = P.decide(speech: .notDetermined, mic: .authorized, streamPassthrough: false)
    expect(desktop.wait && desktop.requestSpeech && desktop.failHint == nil && !desktop.proceed)
    expect(P.requestTimeout > 0 && P.requestTimeout <= 60)
}

test("voice permission: pre-request only for relay users, on the desktop, with a cooldown") {
    let P = VoicePermissionPolicy.self
    let now = Date(timeIntervalSince1970: 1_000_000)
    func pre(_ speech: VoicePermissionStatus = .notDetermined, _ mic: VoicePermissionStatus = .notDetermined,
             relay: Bool = true, remote: Bool = true, stream: Bool = false, inFlight: Bool = false, last: Date? = nil) -> Bool {
        P.shouldPrerequest(speech: speech, mic: mic, relayConfigured: relay, remoteDictation: remote,
                           streamPassthrough: stream, requestInFlight: inFlight, lastAttemptAt: last, now: now)
    }
    expect(pre())
    expect(!pre(stream: true), "never while streaming")
    expect(!pre(relay: false), "no Edge Relay: never prompt")
    expect(!pre(remote: false), "win-h mode does not use the Mac mic")
    expect(!pre(inFlight: true))
    expect(!pre(.authorized, .authorized))
    expect(!pre(.denied, .authorized), "a refusal is not re-asked")
    expect(pre(.authorized, .notDetermined))
    expect(!pre(last: now.addingTimeInterval(-60)), "KeepAlive restarts do not re-prompt")
    expect(pre(last: now.addingTimeInterval(-P.prerequestCooldown - 1)))
    expect(pre(last: now.addingTimeInterval(3600)), "a clock that ran backwards does not block forever")
}

test("voice relay AVFAudio / Speech fault outcomes for the new guarded calls") {
    typealias F = VoiceRelayAudioFault
    for call in VoiceRelayAudioCall.allCases {
        expect(F.outcome(call: call, phase: .cleanup) == .logOnly, "cleanup never escalates: \(call)")
    }
    for call in [VoiceRelayAudioCall.inputNode, .audioUnit, .formats, .recognizer, .request, .recognitionTask] {
        expect(F.outcome(call: call, phase: .starting) == .failStart, "\(call)")
        expect(F.outcome(call: call, phase: .recovering) == .finishSession, "\(call)")
    }
    expect(F.outcome(call: .append, phase: .listening) == .finishSession, "tap append raised: finish with what we have")
    expect(F.outcome(call: .endAudio, phase: .listening) == .logOnly)
    expect(F.outcome(call: .taskCancel, phase: .starting) == .logOnly)
    expect(F(call: .append, name: "x", reason: "y").logLine.contains("request.append"))
}

// MARK: - Hardening: stall watchdog (P0-9)

test("stall watchdog: logs stalls > 100 ms, rate limited, ignores sleep gaps") {
    var w = StallWatchdog()
    expect(w.note(gap: 1.0 / 144, now: 0) == nil)
    expect(w.note(gap: 0.1, now: 0) == nil, "exactly 100 ms is not a stall")
    let first = w.note(gap: 0.25, now: 1)
    expect(first?.contains("250 ms") == true, first ?? "-")
    expect(w.note(gap: 0.4, now: 2) == nil, "rate limited")
    expect(w.note(gap: 0.3, now: 3) == nil)
    expect(w.pending == 2)
    expect(w.flush(now: 5) == nil)
    let later = w.flush(now: 11.5)
    expect(later?.contains("400 ms") == true && later?.contains("2 stall") == true, later ?? "-")
    expect(w.flush(now: 30) == nil, "nothing pending")
    expect(w.note(gap: 3600, now: 40) == nil, "sleep / suspension is not a stall")
    expect(w.note(gap: .nan, now: 40) == nil)
    expect(w.total == 3)
}

// MARK: - Edge Relay v2: shared protocol spec (protocol/edge-relay.json)

/// Walks up from the working directory and from the test binary to the repo root; GMB_PROTOCOL_SPEC
/// overrides. A missing or broken spec fails the whole run loudly (Swift and C# must never drift).
func loadEdgeRelaySpec() -> [String: Any] {
    var candidates: [URL] = []
    if let env = ProcessInfo.processInfo.environment["GMB_PROTOCOL_SPEC"], !env.isEmpty {
        candidates.append(URL(fileURLWithPath: env))
    }
    let roots = [URL(fileURLWithPath: FileManager.default.currentDirectoryPath),
                 URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()]
    for root in roots {
        var dir = root.standardizedFileURL
        for _ in 0..<16 {
            candidates.append(dir.appendingPathComponent("protocol").appendingPathComponent("edge-relay.json"))
            let parent = dir.deletingLastPathComponent()
            if parent.path == dir.path { break }
            dir = parent
        }
    }
    for url in candidates where FileManager.default.fileExists(atPath: url.path) {
        guard let data = try? Data(contentsOf: url),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            print("FATAL: \(url.path) is not valid JSON")
            exit(1)
        }
        print("  protocol spec: \(url.path)")
        return obj
    }
    print("FATAL: protocol/edge-relay.json not found from \(FileManager.default.currentDirectoryPath); set GMB_PROTOCOL_SPEC")
    exit(1)
}

let edgeRelaySpec = loadEdgeRelaySpec()

func specValue(_ path: String) -> Any? {
    var node: Any? = edgeRelaySpec
    for key in path.split(separator: ".") { node = (node as? [String: Any])?[String(key)] }
    return node
}
func specDouble(_ path: String) -> Double { (specValue(path) as? NSNumber)?.doubleValue ?? .nan }
func specInt(_ path: String) -> Int { (specValue(path) as? NSNumber)?.intValue ?? Int.min }
func specStrings(_ path: String) -> [String] { specValue(path) as? [String] ?? [] }
func approx(_ a: Double, _ b: Double) -> Bool { abs(a - b) < 1e-9 }

test("spec: wire constants match the Swift code") {
    expect(specInt("wire_version") == EdgeRelaySpec.wireVersion && EdgeRelaySpec.wireVersion == 1)
    expect(specInt("protocol_level") == EdgeRelaySpec.protocolLevel)
    expect(specInt("port") == Int(EdgeRelayConfig.defaultPort) && specInt("port") == Int(EdgeRelaySpec.port))
    expect(specInt("wire_format.max_packet_bytes") == EdgeRelaySpec.maxPacketBytes)
    expect(approx(specDouble("security.timestamp_window_seconds"), EdgeRelayReplayWindow.defaultMaxAgeSec))
    expect(approx(specDouble("security.timestamp_window_seconds"), EdgeRelayReplayWindow().maxAgeSec))
    expect(specInt("security.replay_window_entries") == EdgeRelayReplayWindow.capacity)
    expect(specInt("text.max_text_bytes") == EdgeRelaySpeech.maxTextBytes)
    expect(specInt("text.copies") == EdgeRelaySpeech.copies)
    expect(approx(specDouble("text.copy_spacing_seconds"), EdgeRelaySpeech.copySpacing))
    expect(specInt("text.max_status_chars") == EdgeRelaySpeech.maxStatusChars)
    expect(specValue("secret_for_vectors") as? String == EdgeRelayTestVector.secret)
}

// PR #24 (spec change): 600 s cap, no silence auto-stop; the PC pill is kept alive by a keepalive
// instead of outliving the whole (now much longer) session on its own.
test("spec: voice relay timeouts agree with the PC (600 s / 604 s / keepalive 5 s / 35 s / 60 s)") {
    let t = VoiceRelayTiming()
    expect(approx(specDouble("timeouts.voice_max_duration_seconds"), t.maxDuration))
    expect(approx(t.maxDuration, 600), "10 minutes")
    expect((specValue("timeouts.voice_auto_stop_on_silence") as? NSNumber)?.boolValue == false, "never stop on silence")
    expect(approx(specDouble("timeouts.voice_final_result_wait_seconds"), t.finalResultWait))
    expect(approx(specDouble("timeouts.voice_finishing_safety_seconds"), t.finishingSafety))
    let upper = t.maxDuration + t.finishingSafety
    expect(approx(specDouble("timeouts.mac_voice_session_upper_bound_seconds"), upper), "604 s")
    let keepalive = VoiceRelayKeepalive().interval
    expect(approx(specDouble("timeouts.voice_keepalive_interval_seconds"), keepalive))
    expect(3 * keepalive <= specDouble("timeouts.pc_listening_hud_safety_seconds"), "two lost keepalives never hide the PC pill")
    expect(specDouble("timeouts.pc_listening_hud_safety_seconds") < specDouble("timeouts.pc_voice_down_safety_seconds"))
    expect(approx(specDouble("timeouts.type_text_ack_wait_seconds"), EdgeRelaySpec.textAckWait))
}

test("spec: heartbeat and emergency constants") {
    expect(approx(specDouble("heartbeat.ping_interval_seconds"), EdgeRelaySpec.pingInterval))
    expect(approx(specDouble("heartbeat.ping_interval_seconds"), EdgeRelayHeartbeat().interval))
    expect(approx(specDouble("heartbeat.no_response_after_seconds"), EdgeRelaySpec.noResponseAfter))
    expect(approx(specDouble("heartbeat.controllers_zero_alert_after_seconds"), EdgeRelaySpec.controllersZeroAlertAfter))
    expect(specInt("heartbeat.skew_hint_after_packets") == EdgeRelaySpec.skewHintAfterPackets)
    expect(specStrings("remote.keys_allowed") == EdgeRelayRemote.allowedKeys)
    for k in specStrings("remote.keys_rejected_examples") { expect(!EdgeRelayRemote.isAllowedKey(k), "rejects '\(k)'") }
    expect(specStrings("remote.buttons_allowed") == EdgeRelayRemoteButton.allCases.map { $0.rawValue })
    expect(approx(specDouble("remote.move_send_interval_seconds"), EdgeRelaySpec.remoteMoveInterval))
    expect(approx(specDouble("remote.keepalive_interval_seconds"), EdgeRelaySpec.remoteKeepaliveInterval))
    expect(approx(specDouble("remote.button_release_timeout_seconds"), EdgeRelaySpec.remoteButtonReleaseTimeout))
    expect(approx(specDouble("remote.session_timeout_seconds"), EdgeRelaySpec.remoteSessionTimeout))
    expect(specInt("remote.max_move_delta") == EdgeRelaySpec.maxMoveDelta)
    expect(specInt("remote.max_scroll_delta") == EdgeRelaySpec.maxScrollDelta)
    expect(EmergencyChordSpec.holdSeconds == 1.0 && (specValue("remote.chord") as? String ?? "").contains("1.0 s"))
}

test("spec: every message type exists on the Mac and nothing else does") {
    let messages = specValue("messages") as? [[String: Any]] ?? []
    let wire = messages.compactMap { $0["type"] as? String }
    expect(wire.count == 15, "\(wire.count) types")
    expect(Set(wire) == Set(EdgeRelayPacketType.allCases.map { $0.rawValue }), "type tables agree")
    for m in messages {
        guard let raw = m["type"] as? String, let t = EdgeRelayPacketType(rawValue: raw) else { continue }
        let level = (m["level"] as? NSNumber)?.intValue ?? 0
        expect(level == 1 || level == 2)
        // A packet with only the header must be valid exactly when nothing is required.
        let required = m["required"] as? [String] ?? []
        let bare = EdgeRelayPacket(type: t, timestamp: 1, sequence: 1)
        expect(EdgeRelayCodec.hasRequiredFields(bare) == (required.isEmpty || t == .fnSlot), "\(raw) required \(required)")
    }
}

test("spec: every HMAC vector encodes, signs and round-trips byte for byte") {
    let vectors = specValue("vectors") as? [[String: Any]] ?? []
    expect(vectors.count >= 15, "vectors present")
    let secret = specValue("secret_for_vectors") as? String ?? ""
    var names: Set<String> = []
    for v in vectors {
        let name = v["name"] as? String ?? "?"
        names.insert(name)
        guard let fields = v["fields"] as? [String: Any], let canonical = v["canonical_json"] as? String,
              let mac = v["hmac"] as? String else { expect(false, "\(name) incomplete"); continue }
        guard let fromFields = EdgeRelayCodec.decode(object: fields) else { expect(false, "\(name) fields decode"); continue }
        expect(EdgeRelayCodec.canonicalJSON(fromFields) == canonical, "\(name) canonical: \(EdgeRelayCodec.canonicalJSON(fromFields))")
        expect(testHMACSHA256Hex(canonical, key: secret) == mac, "\(name) HMAC")
        guard let decoded = EdgeRelayCodec.decode(canonical) else { expect(false, "\(name) decode"); continue }
        expect(EdgeRelayCodec.canonicalJSON(decoded) == canonical, "\(name) decode/encode round trip")
        let wire = EdgeRelayCodec.encode(decoded, hmac: mac)
        let split = EdgeRelayCodec.split(wire)
        expect(split?.json == canonical && split?.hmac == mac, "\(name) wire split")
        expect(Array(canonical.utf8) == Array(EdgeRelayCodec.canonicalJSON(decoded).utf8), "\(name) bytes")
    }
    for n in ["fn_slot", "type_text_zh", "voice_status_done", "ping_v2", "pong_legacy", "pc_status", "type_text_ack",
              "remote_mode_on", "remote_move", "remote_click", "remote_scroll", "remote_key"] {
        expect(names.contains(n), "vector \(n)")
    }
}

test("spec: legacy hard-coded vectors are the spec's (no coverage lost)") {
    let vectors = specValue("vectors") as? [[String: Any]] ?? []
    func vec(_ n: String) -> [String: Any]? { vectors.first { $0["name"] as? String == n } }
    expect(vec("fn_slot")?["canonical_json"] as? String == EdgeRelayTestVector.canonicalJSON)
    expect(vec("fn_slot")?["hmac"] as? String == EdgeRelayTestVector.hmacHex)
    expect(vec("type_text_zh")?["canonical_json"] as? String == EdgeRelaySpeechTestVector.typeTextCanonicalJSON)
    expect(vec("type_text_zh")?["hmac"] as? String == EdgeRelaySpeechTestVector.typeTextHmacHex)
    expect(vec("voice_status_done")?["canonical_json"] as? String == EdgeRelaySpeechTestVector.voiceStatusCanonicalJSON)
    expect(vec("voice_status_done")?["hmac"] as? String == EdgeRelaySpeechTestVector.voiceStatusHmacHex)
    let zh = EdgeRelayCodec.decode(EdgeRelaySpeechTestVector.typeTextCanonicalJSON)
    expect(zh?.text == EdgeRelaySpeechTestVector.typeTextText, "Chinese text + escapes survive")
}

test("spec: decode cases (unknown types ignored, wrong-typed optional fields tolerated)") {
    for c in specValue("decode_cases") as? [[String: Any]] ?? [] {
        let name = c["name"] as? String ?? "?"
        let json = c["json"] as? String ?? ""
        let valid = (c["valid"] as? NSNumber)?.boolValue ?? false
        let d = EdgeRelayCodec.decode(json)
        expect((d != nil) == valid, name)
        if valid, let t = c["type"] as? String { expect(d?.type.rawValue == t, name) }
    }
    let tolerant = EdgeRelayCodec.decode("{\"sender\":7,\"seq\":1,\"slot\":5,\"ts\":1.000,\"type\":\"toggle_mode\",\"v\":1}")
    expect(tolerant?.slot == nil && tolerant?.sender == nil, "non-string optional fields are dropped, not fatal")
    expect(EdgeRelayCodec.decode("{\"controllers\":true,\"mouse_mode\":1,\"seq\":1,\"service_state\":\"ok\",\"ts\":1.000,\"type\":\"pc_status\",\"v\":1,\"version\":\"x\"}") == nil,
           "a bool is not a count and a number is not a bool")
}

// MARK: - Edge Relay v2: pc_status, heartbeat, reachability

func pcStatusPacket(controllers: Int, hidErr: Int? = nil, ts: Double = 1000, service: String = "ok", pingSeq: UInt64? = nil) -> EdgeRelayPacket {
    var p = EdgeRelayPacket(type: .pcStatus, timestamp: ts, sequence: 1, sender: "JACKPC#1")
    p.controllers = controllers; p.mouseMode = true; p.serviceState = service; p.appVersion = "2.0.1"
    p.hidError = hidErr; p.pingSeq = pingSeq
    return p
}

test("pc_status: decode into EdgeRelayPCStatus") {
    let p = pcStatusPacket(controllers: 0, hidErr: 1167, pingSeq: 9)
    let back = EdgeRelayCodec.decode(EdgeRelayCodec.canonicalJSON(p))
    let s = back.flatMap(EdgeRelayPCStatus.init)
    expect(s?.controllers == 0 && s?.hidError == 1167 && s?.mouseMode == true && s?.pingSeq == 9)
    expect(s?.service == .ok && s?.version == "2.0.1" && s?.remoteAccepted == false && s?.sender == "JACKPC#1")
    expect(EdgeRelayPCStatus(EdgeRelayPacket(type: .ping, timestamp: 1, sequence: 1)) == nil)
    expect(EdgeRelayServiceState(rawValue: "not_installed") == .notInstalled)
}

test("heartbeat: first ping at once, then every 2 s, no catch-up burst, stops when inactive") {
    var h = EdgeRelayHeartbeat()
    expect(!h.update(active: false, now: 0))
    expect(h.update(active: true, now: 1), "immediately when streaming starts")
    expect(!h.update(active: true, now: 2.9))
    expect(h.update(active: true, now: 3.0))
    expect(!h.update(active: true, now: 4.5))
    expect(h.update(active: true, now: 20), "after a stall: one ping")
    expect(!h.update(active: true, now: 20.1), "no burst")
    expect(!h.update(active: false, now: 21))
    expect(!h.running)
    expect(h.update(active: true, now: 21.5), "restart pings at once")
}

test("peer health: waiting -> no response after 6 s -> online -> no response again") {
    var h = EdgeRelayPeerHealth()
    expect(h.state(now: 0) == .idle)
    h.setActive(true, now: 0)
    expect(h.state(now: 1) == .waiting)
    expect(h.state(now: 6.5) == .noResponse)
    h.notePCStatus(EdgeRelayPCStatus(pcStatusPacket(controllers: 1, ts: 1000))!, rttMs: 4.2, macNow: 1000.5, now: 7)
    expect(h.state(now: 7) == .online && h.supportsV2)
    expect(h.controllersPresent(now: 7) && !h.controllersLost(now: 7))
    expect(h.consoleText(now: 7, chinese: true) == "已连接 · PC 在线 · 1 只手柄 · 延迟 4 ms", h.consoleText(now: 7, chinese: true))
    expect(h.consoleText(now: 7, chinese: false) == "Connected · PC online · 1 pad · 4 ms")
    expect(h.state(now: 12.9) == .online)
    expect(h.state(now: 13.1) == .noResponse, "nothing for > 6 s")
    expect(h.consoleText(now: 13.1, chinese: true).hasPrefix("PC 无响应"))
}

test("peer health: controllers == 0 alerts only after 3 s, recovery clears it") {
    var h = EdgeRelayPeerHealth()
    h.setActive(true, now: 0)
    let zero = EdgeRelayPCStatus(pcStatusPacket(controllers: 0, hidErr: 1167))!
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 1)
    expect(!h.controllersLost(now: 2), "not yet")
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 3)
    expect(!h.controllersLost(now: 4.0), "exactly 3 s is not more than 3 s")
    expect(h.controllersLost(now: 4.1))
    expect(h.consoleText(now: 4.1, chinese: true) == "PC 手柄未连接！ (err=1167)")
    let alert = EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: h, now: 4.1, chinese: true)
    expect(alert?.contains("Fn+L3") == true && alert?.contains("1167") == true, alert ?? "-")
    expect(!h.controllersLost(now: 9.5), "stale pc_status (no response) never claims 'no controller'")
    h.notePCStatus(EdgeRelayPCStatus(pcStatusPacket(controllers: 1))!, rttMs: nil, macNow: 1000, now: 5)
    expect(!h.controllersLost(now: 5) && h.zeroSince == nil, "controller back")
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: h, now: 5, chinese: true) == nil)
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: true, health: h, now: 5, chinese: true)?.contains("应急遥控鼠标：开") == true)
}

test("peer health: legacy pong, clock skew, idle summary, config reset") {
    var h = EdgeRelayPeerHealth()
    h.setActive(true, now: 0)
    h.notePong(pcTimestamp: 1000, rttMs: 3, macNow: 1000, now: 1)
    expect(h.state(now: 1) == .onlineLegacy && !h.supportsV2)
    expect(h.consoleText(now: 1, chinese: false).contains("older PC app"))
    var k = EdgeRelayPeerHealth()
    k.setActive(true, now: 0)
    let skewed = EdgeRelayPCStatus(pcStatusPacket(controllers: 0, ts: 1100))!
    k.notePCStatus(skewed, rttMs: nil, macNow: 1000, now: 1)
    expect(k.state(now: 1) == .waiting, "one skewed reply is not yet a hint")
    k.notePCStatus(skewed, rttMs: nil, macNow: 1000, now: 3)
    expect(k.state(now: 3) == .clockSkew && k.lastStatus == nil, "skewed data is never used")
    expect(k.consoleText(now: 3, chinese: true).contains("100 秒"))
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: k, now: 3, chinese: true)?.contains("时钟相差 100 秒") == true)
    expect(!k.controllersLost(now: 10))
    // Stream ends: the console shows what the last stream saw.
    var o = EdgeRelayPeerHealth()
    o.setActive(true, now: 0)
    o.notePCStatus(EdgeRelayPCStatus(pcStatusPacket(controllers: 0))!, rttMs: nil, macNow: 1000, now: 1)
    o.setActive(false, now: 2)
    expect(o.state(now: 2) == .idle && o.lastStatus == nil)
    expect(o.consoleText(now: 2, chinese: true).contains("上次串流：PC 手柄未连接"), o.consoleText(now: 2, chinese: true))
    expect(o.supportsV2, "support survives the stream")
    o.resetPeer(now: 3)
    expect(!o.supportsV2 && o.lastSession == nil)
}

test("ping clock: RTT by ping_seq, oldest for legacy pongs") {
    var c = EdgeRelayPingClock()
    c.noteSent(seq: 1, at: 10)
    c.noteSent(seq: 2, at: 12)
    expect(c.rtt(pingSeq: 2, now: 12.005).map { abs($0 - 5) < 0.001 } == true)
    expect(c.rtt(pingSeq: 1, now: 13) == nil, "answered / older pings are forgotten")
    c.noteSent(seq: 3, at: 20)
    expect(c.rtt(pingSeq: nil, now: 20.01).map { abs($0 - 10) < 0.001 } == true)
    expect(c.rtt(pingSeq: 99, now: 21) == nil)
}

// MARK: - Edge Relay v2: type_text_ack

test("type_text_ack: ack stops retransmits; no-ack only reported for a v2 PC") {
    var t = EdgeRelayTextAckTracker()
    t.register(msgId: "s-1-0", lastCopyAt: 10.08)
    t.register(msgId: "s-1-1", lastCopyAt: 10.2)
    expect(!t.isAcked("s-1-0"))
    expect(t.noteAck(msgId: "s-1-0"), "first ack of a pending chunk")
    expect(!t.noteAck(msgId: "s-1-0"), "copies' acks are idempotent")
    expect(t.isAcked("s-1-0"), "the remaining copies are skipped")
    expect(t.expire(now: 11.0, pcSupportsAcks: true).isEmpty, "before the deadline")
    expect(t.expire(now: 11.3, pcSupportsAcks: true) == ["s-1-1"], "never acked")
    expect(t.pendingCount == 0)
    // An old PC never acks: typing works as before, nothing is reported.
    var old = EdgeRelayTextAckTracker()
    old.register(msgId: "x", lastCopyAt: 0)
    expect(old.expire(now: 5, pcSupportsAcks: false).isEmpty && old.pendingCount == 0)
    expect(EdgeRelayHUDText.noAck(chinese: true) == "PC 未确认输入（文字可能丢失）")
}

test("type_text_ack: packet shape (msg_id + status)") {
    var p = EdgeRelayPacket(type: .typeTextAck, timestamp: 1, sequence: 3, sender: "PC")
    p.status = "accepted"
    expect(EdgeRelayCodec.decode(EdgeRelayCodec.canonicalJSON(p)) == nil, "msg_id is required")
    let q = EdgeRelayPacket(type: .typeTextAck, timestamp: 1, sequence: 3, sender: "PC", msgId: "m-0")
    expect(EdgeRelayCodec.decode(EdgeRelayCodec.canonicalJSON(q))?.msgId == "m-0")
}

// MARK: - Edge Relay v2: emergency chord and remote mouse

test("emergency chord: Fn + L3 held 1 s fires once, needs a fresh press") {
    var c = EmergencyChord()
    let chord = PadButtons.fnLeft | PadButtons.l3
    expect(!c.update(mask: chord, armed: true, now: 0))
    expect(!c.update(mask: chord, armed: true, now: 0.99))
    expect(c.update(mask: chord, armed: true, now: 1.0), "fires at 1 s while held")
    expect(!c.update(mask: chord, armed: true, now: 3), "once per press")
    expect(!c.update(mask: 0, armed: true, now: 3.1))
    expect(!c.update(mask: PadButtons.fnRight | PadButtons.l3, armed: true, now: 4))
    expect(c.update(mask: PadButtons.fnRight | PadButtons.l3, armed: true, now: 5.01), "FnR works too")
}

test("emergency chord: never collides with existing chords") {
    var c = EmergencyChord()
    // Return to desktop: L1 + R1 + L3 + R3 (with or without Fn) never toggles.
    let ret = PadButtons.l1 | PadButtons.r1 | PadButtons.l3 | PadButtons.r3
    for t in stride(from: 0.0, through: 3.0, by: 0.1) { expect(!c.update(mask: ret | PadButtons.fnLeft, armed: true, now: t)) }
    c.reset()
    // Fn + face buttons / Create / Options (Edge firmware), Fn + D-pad (fn_slot), paddles, mic, L3 alone.
    let others: [UInt32] = [PadButtons.fnLeft | PadButtons.cross, PadButtons.fnLeft | PadButtons.triangle,
                            PadButtons.fnLeft | PadButtons.create, PadButtons.fnLeft | PadButtons.options,
                            PadButtons.fnLeft | PadButtons.up, PadButtons.leftPaddle | PadButtons.rightPaddle,
                            PadButtons.mic, PadButtons.l3, PadButtons.fnLeft, PadButtons.create | PadButtons.options,
                            PadButtons.fnLeft | PadButtons.r3]
    for m in others {
        var k = EmergencyChord()
        var fired = false
        for t in stride(from: 0.0, through: 2.0, by: 0.05) { fired = fired || k.update(mask: m, armed: true, now: t) }
        expect(!fired, "mask \(String(m, radix: 2)) must not toggle")
    }
    // An L1 / R1 / R3 press during the hold spends it.
    var b = EmergencyChord()
    _ = b.update(mask: PadButtons.fnLeft | PadButtons.l3, armed: true, now: 0)
    _ = b.update(mask: PadButtons.fnLeft | PadButtons.l3 | PadButtons.r1, armed: true, now: 0.5)
    expect(!b.update(mask: PadButtons.fnLeft | PadButtons.l3, armed: true, now: 1.5), "spent")
    // Not streaming / relay off: the press is spent, also when streaming starts mid-hold.
    var n = EmergencyChord()
    _ = n.update(mask: PadButtons.fnLeft | PadButtons.l3, armed: false, now: 0)
    expect(!n.update(mask: PadButtons.fnLeft | PadButtons.l3, armed: true, now: 2))
}

func emSample(_ mask: UInt32 = 0, lx: Double = 0, ly: Double = 0, rx: Double = 0, ry: Double = 0) -> EmergencyPadSample {
    EmergencyPadSample(mask: mask, lx: lx, ly: ly, rx: rx, ry: ry)
}

test("emergency mouse: enter / exit, the chord buttons are not presses, held buttons released on exit") {
    var m = EmergencyRemoteMouse()
    let chord = PadButtons.fnLeft | PadButtons.l3 | PadButtons.cross
    expect(m.enter(sample: emSample(chord), now: 0) == [.mode(true)])
    expect(m.enter(sample: emSample(), now: 0) == [], "idempotent")
    expect(m.update(emSample(chord), dt: 0.007, now: 0.007).isEmpty, "✕ held at entry is not a click")
    _ = m.update(emSample(), dt: 0.007, now: 0.014)
    expect(m.update(emSample(PadButtons.cross), dt: 0.007, now: 0.021) == [.click(.left, down: true)])
    expect(m.update(emSample(PadButtons.cross | PadButtons.circle), dt: 0.007, now: 0.028) == [.click(.right, down: true)])
    expect(m.buttonsDown == [.left, .right])
    expect(m.exit() == [.click(.left, down: false), .click(.right, down: false), .mode(false)], "ups first, then off")
    expect(!m.active && m.exit() == [])
    expect(m.update(emSample(PadButtons.cross), dt: 0.007, now: 1).isEmpty, "inactive: nothing")
}

test("emergency mouse: mapping (✕ ○ □ buttons, △ ← → ↑ ↓ allowlisted keys), Fn owns face / D-pad") {
    var m = EmergencyRemoteMouse()
    _ = m.enter(sample: emSample(), now: 0)
    var t = 0.0
    func step(_ mask: UInt32) -> [EdgeRelayRemoteEvent] { t += 0.007; return m.update(emSample(mask), dt: 0.007, now: t) }
    expect(step(PadButtons.square) == [.click(.middle, down: true)])
    expect(step(0) == [.click(.middle, down: false)])
    expect(step(PadButtons.triangle) == [.key("enter")])
    expect(step(PadButtons.triangle) == [], "held: one tap")
    _ = step(0)
    expect(step(PadButtons.left) == [.key("escape")]); _ = step(0)
    expect(step(PadButtons.right) == [.key("tab")]); _ = step(0)
    expect(step(PadButtons.up) == [.key("win")]); _ = step(0)
    expect(step(PadButtons.down) == [.key("alt_tab")]); _ = step(0)
    // Fn + D-pad is fn_slot, Fn + ✕ is the Edge firmware: nothing here, also after Fn lets go.
    expect(step(PadButtons.fnLeft | PadButtons.up) == [])
    expect(step(PadButtons.fnLeft | PadButtons.up | PadButtons.cross) == [])
    expect(step(PadButtons.up | PadButtons.cross) == [], "held back until released")
    _ = step(0)
    expect(step(PadButtons.up) == [.key("win")], "a fresh press works again")
    for (_, key) in EmergencyRemoteMouse.keyMap { expect(EdgeRelayRemote.isAllowedKey(key), key) }
    // Paddles / mic / Create / Options / L1 / R1 are never emergency input (they keep their relay jobs).
    _ = step(0)
    for b in [PadButtons.leftPaddle, PadButtons.rightPaddle, PadButtons.mic, PadButtons.create, PadButtons.options,
              PadButtons.l1, PadButtons.r1, PadButtons.l3, PadButtons.r3] {
        expect(step(b).isEmpty, "bit \(b) unused"); _ = step(0)
    }
}

test("emergency mouse: pointer coalescing (~100 Hz), direction, clamping, scroll") {
    var m = EmergencyRemoteMouse()
    _ = m.enter(sample: emSample(), now: 0)
    var moves: [(Int, Int)] = []
    var scrolls: [(Int, Int)] = []
    var packets = 0
    var t = 0.0
    for _ in 0..<144 {   // one second at 144 Hz, full tilt right + up, right stick down
        t += 1.0 / 144
        for e in m.update(emSample(lx: 1, ly: 1 / 2, rx: 0, ry: -1), dt: 1.0 / 144, now: t) {
            if case .move(let dx, let dy) = e { moves.append((dx, dy)); packets += 1 }
            if case .scroll(let dx, let dy) = e { scrolls.append((dx, dy)) }
        }
    }
    let sx = moves.reduce(0) { $0 + $1.0 }, sy = moves.reduce(0) { $0 + $1.1 }
    expect(packets >= 60 && packets <= 125, "\(packets) move packets per second")
    expect(sx > 1000 && sx <= 1600, "x distance \(sx)")
    expect(sy < 0, "stick up moves the pointer up")
    let wheel = scrolls.reduce(0) { $0 + $1.1 }
    expect(wheel < -900 && wheel >= -1200, "stick down scrolls down: \(wheel)")
    expect(scrolls.allSatisfy { $0.0 == 0 })
    // Released stick: nothing more (no stray sub-pixel move).
    var later = 0
    for _ in 0..<30 { t += 1.0 / 144; later += m.update(emSample(), dt: 1.0 / 144, now: t).filter { if case .move = $0 { return true }; return false }.count }
    expect(later <= 1, "at most the last coalesced remainder after release")
    // Clamping on the wire and in the packet builder.
    let big = EdgeRelayRemoteEvent.move(dx: 99999, dy: -99999).packet(timestamp: 1, sequence: 1, sender: nil)
    expect(big.dx == 500 && big.dy == -500)
    let wheelBig = EdgeRelayRemoteEvent.scroll(dx: -99999, dy: 99999).packet(timestamp: 1, sequence: 1, sender: nil)
    expect(wheelBig.dx == -1200 && wheelBig.dy == 1200)
    // A huge dt (main thread stall) never produces a huge jump.
    var s = EmergencyRemoteMouse()
    _ = s.enter(sample: emSample(), now: 0)
    let burst = s.update(emSample(lx: 1), dt: 5, now: 5)
    for e in burst { if case .move(let dx, _) = e { expect(dx <= 100, "dt is capped: \(dx)") } }
}

test("emergency mouse: keepalive every 0.5 s re-asserts mode and every button") {
    var m = EmergencyRemoteMouse()
    _ = m.enter(sample: emSample(), now: 0)
    _ = m.update(emSample(PadButtons.cross), dt: 0.1, now: 0.1)
    let k = m.update(emSample(PadButtons.cross), dt: 0.45, now: 0.55)
    expect(k.contains(.mode(true)))
    expect(k.contains(.click(.left, down: true)) && k.contains(.click(.right, down: false)) && k.contains(.click(.middle, down: false)))
    expect(!m.update(emSample(PadButtons.cross), dt: 0.1, now: 0.65).contains(.mode(true)), "not every tick")
}

test("emergency mouse: packets carry exactly the allowlisted wire fields") {
    let mode = EdgeRelayRemoteEvent.mode(true).packet(timestamp: 1735500002, sequence: 101, sender: "mac-mini#1a2b")
    expect(EdgeRelayCodec.canonicalJSON(mode) == "{\"enabled\":true,\"sender\":\"mac-mini#1a2b\",\"seq\":101,\"ts\":1735500002.000,\"type\":\"remote_mode\",\"v\":1}")
    let click = EdgeRelayRemoteEvent.click(.left, down: true).packet(timestamp: 1735500002.020, sequence: 103, sender: "mac-mini#1a2b")
    expect(testHMACSHA256Hex(EdgeRelayCodec.canonicalJSON(click), key: EdgeRelayTestVector.secret) == "b6198d1d6c158323a23ddcbc1771f73d785fbe2c0cb62edae9553f9d3a26c11e", "remote_click vector")
    let key = EdgeRelayRemoteEvent.key("enter").packet(timestamp: 1, sequence: 1, sender: nil)
    expect(key.key == "enter" && key.type == .remoteKey)
    expect(EdgeRelayRemoteEvent.click(.middle, down: false).label == "remote_click middle up")
}

test("emergency HUD texts name the chord and the mapping") {
    expect(EdgeRelayHUDText.emergencyOn(chinese: true).hasPrefix("应急遥控鼠标：开"))
    expect(EdgeRelayHUDText.emergencyOff(chinese: true) == "应急遥控鼠标：关")
    expect(EdgeRelayHUDText.controllersLost(hidError: nil, chinese: true) == "PC 手柄未连接 · 按住 Fn+L3 1 秒开启应急遥控鼠标")
    expect(EdgeRelayHUDText.controllersLost(hidError: 1167, chinese: false).contains("err=1167"))
}

// MARK: - Voice relay polish (P1-2)

// PR #24 (spec change): the 6 s initial-silence auto-stop of tap-to-toggle is gone (the user may
// think first; only the second tap ends the session).
test("voice relay: tap-to-toggle with no speech keeps listening until the second tap") {
    var d = vrReady()
    d.left = true; d.step(); d.left = false; d.step()
    d.run(60)
    expect(d.m.isListening, "still listening after a silent minute")
    d.left = true
    expect(d.step() == [.finish(.toggleStop)])
    var c = vrReady()
    c.create = true; c.run(2.05); c.create = false
    c.run(60)
    expect(c.m.isListening, "Create-started sessions too")
    c.create = true; c.run(2.05)
    expect(c.log.last == .finish(.toggleStop), "Create held 2 s again finishes")
    var p = vrReady()
    p.left = true; p.step()
    p.run(120)
    expect(p.m.phase == .listening(.pushToTalk), "a PTT hold is never ended by initial silence")
}

test("voice relay: on-device preference and server fallback") {
    var pol = VoiceRelayRecognitionPolicy()
    expect(pol.choose(supportsOnDevice: true, now: 0) == .onDevice)
    expect(pol.choose(supportsOnDevice: false, now: 0) == .server)
    pol.noteOutcome(mode: .onDevice, gotText: false, errorCode: 1110, heardSound: false, now: 1)
    expect(pol.onDeviceFailures == 0, "silence ('No speech detected') is not an on-device failure")
    pol.noteOutcome(mode: .server, gotText: false, errorCode: 999, heardSound: true, now: 1)
    expect(pol.onDeviceFailures == 0, "server outcomes never count")
    pol.noteOutcome(mode: .onDevice, gotText: false, errorCode: nil, heardSound: true, now: 10)
    expect(pol.onDeviceFailures == 1)
    expect(pol.choose(supportsOnDevice: true, now: 11) == .server, "cool-down")
    expect(pol.choose(supportsOnDevice: true, now: 10 + VoiceRelayRecognitionPolicy.cooldown) == .onDevice, "retried after 30 min")
    pol.noteOutcome(mode: .onDevice, gotText: true, errorCode: nil, heardSound: true, now: 4000)
    expect(pol.onDeviceFailures == 0, "success resets")
    pol.noteOutcome(mode: .onDevice, gotText: false, errorCode: 1101, heardSound: false, now: 5000)
    pol.noteOutcome(mode: .onDevice, gotText: false, errorCode: 1101, heardSound: false, now: 9000)
    expect(pol.choose(supportsOnDevice: true, now: 1e9) == .server, "two failures: server for the rest of the run")
    typealias P = VoiceRelayRecognitionPolicy
    expect(P.shouldSwitchToServer(mode: .onDevice, listening: true, hasText: false, alreadySwitched: false, errorCode: 1101))
    expect(!P.shouldSwitchToServer(mode: .server, listening: true, hasText: false, alreadySwitched: false, errorCode: 1101))
    expect(!P.shouldSwitchToServer(mode: .onDevice, listening: false, hasText: false, alreadySwitched: false, errorCode: 1101), "finishing")
    expect(!P.shouldSwitchToServer(mode: .onDevice, listening: true, hasText: true, alreadySwitched: false, errorCode: 1101), "keep what was recognized")
    expect(!P.shouldSwitchToServer(mode: .onDevice, listening: true, hasText: false, alreadySwitched: true, errorCode: 1101), "once")
    expect(!P.shouldSwitchToServer(mode: .onDevice, listening: true, hasText: false, alreadySwitched: false, errorCode: 216), "our own cancel")
    expect(!P.shouldSwitchToServer(mode: .onDevice, listening: true, hasText: false, alreadySwitched: false, errorCode: 1110),
           "no speech in a silent pause is not an on-device failure (PR #24: sessions do not stop on silence)")
}

test("dictation: an unconfirmed start is reset, a confirmed one is not") {
    typealias C = DictationStartCheck
    expect(C.shouldReset(attempt: 3, currentAttempt: 3, confirmedAttempt: 2, stillMarkedActive: true, windowVisible: false, flowsInFlight: 0))
    expect(!C.shouldReset(attempt: 3, currentAttempt: 3, confirmedAttempt: 3, stillMarkedActive: true, windowVisible: false, flowsInFlight: 0), "DictationIM confirmed")
    expect(!C.shouldReset(attempt: 3, currentAttempt: 4, confirmedAttempt: 2, stillMarkedActive: true, windowVisible: false, flowsInFlight: 0), "newer start / stop")
    expect(!C.shouldReset(attempt: 3, currentAttempt: 3, confirmedAttempt: 2, stillMarkedActive: true, windowVisible: true, flowsInFlight: 0), "window visible")
    expect(!C.shouldReset(attempt: 3, currentAttempt: 3, confirmedAttempt: 2, stillMarkedActive: false, windowVisible: false, flowsInFlight: 0))
    expect(!C.shouldReset(attempt: 3, currentAttempt: 3, confirmedAttempt: 2, stillMarkedActive: true, windowVisible: false, flowsInFlight: 1), "flow still running")
}

// MARK: - Stream client screen: Nightjar lobby vs. live stream (relay "PC lost its controller" HUD)

let njPID: Int32 = 40952
let tvDisplay = [StreamDisplayRect(x: 0, y: 0, width: 1920, height: 1080)]
/// Live listing on Jack's Mac mini, Nightjar on its launcher (2026-12-31).
let njLobbyWindows: [StreamWindowInfo] = [
    StreamWindowInfo(ownerPID: njPID, layer: 0, x: 289, y: 76, width: 1280, height: 832, title: "Nightjar"),
    StreamWindowInfo(ownerPID: njPID, layer: 0, x: 0, y: 0, width: 1920, height: 30, title: ""),
    StreamWindowInfo(ownerPID: njPID, layer: 0, x: 0, y: 0, width: 1920, height: 30, title: ""),
    StreamWindowInfo(ownerPID: njPID, layer: 0, x: 0, y: 0, width: 1920, height: 30, title: ""),
    StreamWindowInfo(ownerPID: 500, layer: 0, x: 0, y: 0, width: 1920, height: 1080, title: "Safari"),
    StreamWindowInfo(ownerPID: 90, layer: 25, x: 0, y: 0, width: 1920, height: 30, title: "Menubar"),
]
/// Borderless stream window covering the whole display incl. the menu-bar strip; title unknown.
let njStreamWindow = StreamWindowInfo(ownerPID: njPID, layer: 0, x: 0, y: 0, width: 1920, height: 1080, title: nil)

test("stream screen: Nightjar lobby / stream from the live window geometry") {
    typealias C = StreamScreenClassifier
    expect(C.classify(pid: njPID, windows: njLobbyWindows, displays: tvDisplay).kind == .lobby,
           C.classify(pid: njPID, windows: njLobbyWindows, displays: tvDisplay).detail)
    expect(C.classify(pid: njPID, windows: njLobbyWindows, displays: tvDisplay).detail.contains("\"Nightjar\" 1280x832"))
    expect(C.classify(pid: njPID, windows: njLobbyWindows + [njStreamWindow], displays: tvDisplay).kind == .stream,
           "lobby still listed behind the stream: the covering window wins")
    expect(C.classify(pid: njPID, windows: [njStreamWindow], displays: tvDisplay).kind == .stream, "stream in a fullscreen Space")
    // Titles unavailable (no Screen Recording): same answers.
    let untitled = njLobbyWindows.map { w -> StreamWindowInfo in var c = w; c.title = nil; return c }
    expect(C.classify(pid: njPID, windows: untitled, displays: tvDisplay).kind == .lobby)
    expect(C.classify(pid: njPID, windows: untitled + [njStreamWindow], displays: tvDisplay).kind == .stream)
    // Maximized lobby: the visible frame (below the menu bar, above the Dock) never covers the display.
    let maximized = StreamWindowInfo(ownerPID: njPID, layer: 0, x: 0, y: 30, width: 1920, height: 976, title: "Nightjar")
    expect(C.classify(pid: njPID, windows: [maximized], displays: tvDisplay).kind == .lobby, "maximized lobby")
    let zoomed = StreamWindowInfo(ownerPID: njPID, layer: 0, x: 0, y: 30, width: 1920, height: 1050, title: "Nightjar")
    expect(C.classify(pid: njPID, windows: [zoomed], displays: tvDisplay).kind == .lobby, "Dock hidden, still below the menu bar")
    // Only the 1920x30 strips: neither (window teardown at a stream start / end).
    expect(C.classify(pid: njPID, windows: Array(njLobbyWindows[1...3]), displays: tvDisplay).kind == .unknown)
    expect(C.classify(pid: njPID, windows: [], displays: tvDisplay).kind == .unknown)
    expect(C.classify(pid: njPID, windows: nil, displays: tvDisplay).kind == .unknown, "window list unavailable")
    expect(C.classify(pid: njPID, windows: [njStreamWindow], displays: []).kind == .unknown, "no display")
    // Another app covering the display is not Nightjar's stream; another layer neither.
    expect(C.classify(pid: 1, windows: njLobbyWindows, displays: tvDisplay).kind == .unknown)
    var overlay = njStreamWindow; overlay.layer = 3
    expect(C.classify(pid: njPID, windows: [overlay], displays: tvDisplay).kind == .unknown)
    // Second display (global coordinates): a stream on it counts, a window only overlapping it does not.
    let two = tvDisplay + [StreamDisplayRect(x: 1920, y: 0, width: 2560, height: 1440)]
    let onSecond = StreamWindowInfo(ownerPID: njPID, layer: 0, x: 1920, y: 0, width: 2560, height: 1440, title: nil)
    expect(C.classify(pid: njPID, windows: [onSecond], displays: two).kind == .stream)
    let shifted = StreamWindowInfo(ownerPID: njPID, layer: 0, x: 1000, y: 0, width: 1920, height: 1080, title: nil)
    expect(C.classify(pid: njPID, windows: [shifted], displays: two).kind == .lobby)
    let nearly = StreamWindowInfo(ownerPID: njPID, layer: 0, x: 1, y: 0, width: 1918.5, height: 1080, title: nil)
    expect(C.classify(pid: njPID, windows: [nearly], displays: tvDisplay).kind == .stream, "2 pt tolerance")
}

test("stream screen: which clients and stream modes allow the lobby gate") {
    typealias C = StreamScreenClassifier
    expect(C.usesWindowGeometry(bundleID: "io.github.ramazankara.nightjar.macos", name: "Nightjar"))
    expect(C.usesWindowGeometry(bundleID: nil, name: "Nightjar"))
    expect(!C.usesWindowGeometry(bundleID: "com.moonlight-stream.Moonlight", name: "Moonlight"), "Moonlight: always a stream")
    expect(!C.usesWindowGeometry(bundleID: "tv.parsec.www", name: "Parsec"))
    expect(!C.usesWindowGeometry(bundleID: "com.example.notnightjar", name: "Nightjar"), "the bundle id decides when known")
    expect(C.streamCoversDisplay(windowMode: "Borderless"))
    expect(C.streamCoversDisplay(windowMode: nil), "settings unreadable: the observed default")
    expect(C.streamCoversDisplay(windowMode: "Fullscreen"))
    expect(C.streamCoversDisplay(windowMode: "Borderless Windowed"))
    expect(C.streamCoversDisplay(windowMode: "Exclusive"))
    expect(!C.streamCoversDisplay(windowMode: "Windowed"), "a windowed stream looks like the lobby: gate off")
    expect(!C.streamCoversDisplay(windowMode: "window"))
    let settings = #"{"window_mode": "Borderless", "windowed_launcher": true}"#.data(using: .utf8)!
    expect(C.windowMode(settingsJSON: settings) == "Borderless")
    let nested = #"{"video": {"window_mode": "Windowed"}}"#.data(using: .utf8)!
    expect(C.windowMode(settingsJSON: nested) == "Windowed")
    expect(C.windowMode(settingsJSON: Data("not json".utf8)) == nil)
    expect(C.windowMode(settingsJSON: Data("{}".utf8)) == nil)
}

func lobbyObs() -> StreamScreenObservation { .init(kind: .lobby, detail: "lobby") }
func streamObs() -> StreamScreenObservation { .init(kind: .stream, detail: "stream") }
func unknownObs() -> StreamScreenObservation { .init(kind: .unknown, detail: "?") }

test("stream screen tracker: lobby, stream start, stream end; logs each change once") {
    var t = StreamScreenTracker()
    expect(t.update(active: false, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 0) == nil)
    expect(t.screen == .stream && t.streamSince == nil)
    // Nightjar comes to the front on its lobby; the first probe is not back yet: fail-safe stream.
    expect(t.update(active: true, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 10) == nil)
    expect(t.screen == .stream && t.streamSince == 10)
    let l1 = t.update(active: true, gated: true, observation: lobbyObs(), observedAt: 10.4, client: "Nightjar", now: 10.5)
    expect(l1?.contains("Nightjar lobby") == true, l1 ?? "-")
    expect(t.screen == .lobby && t.streamSince == nil)
    expect(t.update(active: true, gated: true, observation: lobbyObs(), observedAt: 11, client: "Nightjar", now: 11) == nil, "no repeat")
    // Stream starts.
    let l2 = t.update(active: true, gated: true, observation: streamObs(), observedAt: 30, client: "Nightjar", now: 30.2)
    expect(l2?.contains("live stream") == true, l2 ?? "-")
    expect(t.screen == .stream && t.streamSince == 30.2)
    // Window teardown at the end: unknown keeps "stream" for the hold, then the lobby is back.
    expect(t.update(active: true, gated: true, observation: unknownObs(), observedAt: 60, client: "Nightjar", now: 60) == nil)
    expect(t.screen == .stream)
    expect(t.update(active: true, gated: true, observation: lobbyObs(), observedAt: 60.5, client: "Nightjar", now: 60.5) != nil)
    expect(t.screen == .lobby && t.streamSince == nil)
    // Lobby -> unknown for longer than the hold: fail-safe stream.
    expect(t.update(active: true, gated: true, observation: unknownObs(), observedAt: 64, client: "Nightjar", now: 64) == nil, "held")
    expect(t.screen == .lobby)
    let l3 = t.update(active: true, gated: true, observation: unknownObs(), observedAt: 66, client: "Nightjar", now: 66)
    expect(t.screen == .stream && t.streamSince == 66 && l3?.contains("assuming a live stream") == true, l3 ?? "-")
    // A stale probe reading (probe stalled) is not trusted.
    expect(t.update(active: true, gated: true, observation: lobbyObs(), observedAt: 66, client: "Nightjar", now: 80) == nil)
    expect(t.screen == .stream)
    // Passthrough ends: everything resets; the next session starts as "stream" again.
    expect(t.update(active: false, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 90) == nil)
    expect(!t.active && t.streamSince == nil)
    _ = t.update(active: true, gated: true, observation: lobbyObs(), observedAt: 99, client: "Nightjar", now: 100)
    expect(t.screen == .lobby, "a fresh lobby reading at entry applies at once")
}

test("stream screen tracker: the first reading is always logged; no reading for 2 s falls back to stream") {
    var t = StreamScreenTracker()
    _ = t.update(active: true, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 0)
    let first = t.update(active: true, gated: true, observation: streamObs(), observedAt: 0.5, client: "Nightjar", now: 0.5)
    expect(first?.contains("live stream") == true, "first reading logged even when it confirms the assumption")
    expect(t.streamSince == 0, "confirming the assumed stream keeps its start")
    var u = StreamScreenTracker()
    _ = u.update(active: true, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 0)
    expect(u.update(active: true, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 1.9) == nil)
    expect(u.update(active: true, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 2.1)?.contains("no window reading") == true)
    expect(u.screen == .stream && u.streamSince == 0)
}

test("stream screen tracker: ungated clients (Moonlight, windowed Nightjar) are always a live stream") {
    var t = StreamScreenTracker()
    let l = t.update(active: true, gated: false, observation: lobbyObs(), observedAt: 0, client: "Moonlight", now: 0)
    expect(l?.contains("Moonlight treated as a live stream") == true, l ?? "-")
    expect(t.screen == .stream && t.streamSince == 0)
    expect(t.update(active: true, gated: false, observation: lobbyObs(), observedAt: 1, client: "Moonlight", now: 1) == nil, "logged once")
    // Nightjar: the settings read finds a windowed stream mode after a lobby reading.
    var n = StreamScreenTracker()
    _ = n.update(active: true, gated: true, observation: lobbyObs(), observedAt: 0, client: "Nightjar", now: 0)
    expect(n.screen == .lobby)
    let flip = n.update(active: true, gated: false, observation: lobbyObs(), observedAt: 1, client: "Nightjar (window_mode Windowed)", now: 1)
    expect(n.screen == .stream && n.streamSince == 1 && flip?.contains("treated as a live stream") == true, flip ?? "-")
}

/// Mac log 2026-12-31 12:50:22-25: Nightjar frontmost on its lobby, PC controllers=0 hid_err=2.
test("relay HUD: no 'PC lost its controller' in the Nightjar lobby, prompt once a stream is live") {
    var h = EdgeRelayPeerHealth()
    var t = StreamScreenTracker()
    h.setActive(true, now: 0)
    _ = t.update(active: true, gated: true, observation: nil, observedAt: nil, client: "Nightjar", now: 0)
    let zero = EdgeRelayPCStatus(pcStatusPacket(controllers: 0, hidErr: 2))!
    func alert(_ now: Double) -> String? {
        EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: h, now: now, chinese: false,
                                        liveStreamSince: t.screen == .stream ? t.streamSince : nil)
    }
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 0.1)
    _ = t.update(active: true, gated: true, observation: lobbyObs(), observedAt: 0.5, client: "Nightjar", now: 0.5)
    for now in stride(from: 0.5, through: 120, by: 2.0) {
        h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: now)
        _ = t.update(active: true, gated: true, observation: lobbyObs(), observedAt: now, client: "Nightjar", now: now)
        expect(alert(now) == nil, "lobby at \(now)")
    }
    expect(h.controllersLost(now: 120.5), "health itself still knows (emergency mouse stays available)")
    // The stream starts at 121 and the PC never gets its virtual controller: the hint comes 3 s later,
    // not at once (the zero streak from the lobby does not count), and not later than ~3.5 s.
    _ = t.update(active: true, gated: true, observation: streamObs(), observedAt: 121, client: "Nightjar", now: 121)
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 121)
    expect(alert(121.1) == nil, "no flash at stream start")
    expect(alert(123.9) == nil)
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 123)
    expect(alert(124.2)?.contains("PC lost its controller (err=2)") == true, alert(124.2) ?? "-")
    // Back to the lobby: the hint goes away on the next reading.
    _ = t.update(active: true, gated: true, observation: lobbyObs(), observedAt: 130, client: "Nightjar", now: 130)
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 130)
    expect(alert(130) == nil, "stream ended -> lobby: cleared")
    // Emergency mouse ON keeps its own pill in the lobby too.
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: true, health: h, now: 130, chinese: false, liveStreamSince: nil)?.contains("Emergency remote mouse: ON") == true)
}

test("relay HUD: controller dropped mid-stream; normal stream start with the virtual pad coming up") {
    var h = EdgeRelayPeerHealth()
    h.setActive(true, now: 0)
    let one = EdgeRelayPCStatus(pcStatusPacket(controllers: 1))!
    let zero = EdgeRelayPCStatus(pcStatusPacket(controllers: 0, hidErr: 1167))!
    // Stream live since 0; PC had a pad, loses it at 50.
    h.notePCStatus(one, rttMs: nil, macNow: 1000, now: 1)
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: h, now: 40, chinese: false, liveStreamSince: 0) == nil)
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 50)
    h.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 52)
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: h, now: 52.9, chinese: false, liveStreamSince: 0) == nil)
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: h, now: 53.1, chinese: false, liveStreamSince: 0)?.contains("err=1167") == true)
    // Stream start where Vibepollo creates the pad within 2 s: never a hint.
    var k = EdgeRelayPeerHealth()
    k.setActive(true, now: 0)
    k.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 0.1)   // lobby streak
    k.notePCStatus(zero, rttMs: nil, macNow: 1000, now: 20)
    k.notePCStatus(one, rttMs: nil, macNow: 1000, now: 22)     // stream live at 20.5, pad at 22
    for now in [20.6, 21.0, 22.0, 24.0, 30.0] {
        expect(EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: k, now: now, chinese: false, liveStreamSince: 20.5) == nil, "\(now)")
    }
    // Default argument keeps the old behaviour (callers without a tracker).
    expect(EdgeRelayAlertPolicy.persistent(emergencyActive: false, health: h, now: 53.1, chinese: false)?.contains("Fn+L3") == true)
}

// MARK: - Remote dictation live caption (protocol level 3: voice_status partial + session)

test("live caption: livePreview is one clean line") {
    expect(EdgeRelaySpeech.livePreview(" a\nb\tc ") == "a b c")
    expect(EdgeRelaySpeech.livePreview("x\r\ny") == "x y", "CRLF is one space")
    expect(EdgeRelaySpeech.livePreview("a\u{1}b\u{7f}c") == "abc", "control characters dropped")
    expect(EdgeRelaySpeech.livePreview(nil) == nil)
    expect(EdgeRelaySpeech.livePreview("  \n ") == nil)
    expect(EdgeRelaySpeech.livePreview("今天天气不错，我们去公园吧") == "今天天气不错，我们去公园吧")
    let long200 = String(repeating: "长", count: 200)
    expect(EdgeRelaySpeech.livePreview(long200) == long200, "not clipped to 120 like done / error")
}

test("live caption: long text keeps its tail, cut on Character boundaries, head moves in steps") {
    func cjk(_ n: Int) -> String {
        String(String.UnicodeScalarView((0..<n).map { Unicode.Scalar(0x4E00 + UInt32($0))! }))
    }
    let max = EdgeRelaySpeech.maxLivePreviewBytes
    let t600 = cjk(600), t601 = cjk(601), t623 = cjk(623), t624 = cjk(624)
    guard let r600 = EdgeRelaySpeech.livePreview(t600), let r601 = EdgeRelaySpeech.livePreview(t601),
          let r623 = EdgeRelaySpeech.livePreview(t623), let r624 = EdgeRelaySpeech.livePreview(t624) else {
        expect(false, "long previews"); return
    }
    for r in [r600, r601, r623, r624] {
        expect(r.utf8.count <= max, "\(r.utf8.count) bytes")
        expect(r.hasPrefix("…"))
    }
    expect(r600 == "…" + String(Array(t600)[224...]), "cut at a multiple of 32 Characters")
    expect(r601.hasPrefix(r600) && r601.hasSuffix(String(Array(t601).last!)), "one more word: same head, new tail")
    expect(r623 == "…" + String(Array(t623)[224...]))
    expect(r624 == "…" + String(Array(t624)[256...]), "the head jumps by a whole step only")
    let family = "👨‍👩‍👧‍👦"
    expect(family.utf8.count == 25 && family.count == 1)
    let fam = EdgeRelaySpeech.livePreview(String(repeating: family, count: 100))
    expect(fam == "…" + String(repeating: family, count: 36), "ZWJ emoji never split")
    expect(EdgeRelaySpeech.livePreview("abcdef", maxBytes: 5) == "…ef", "exact fallback for tiny budgets")
    expect(EdgeRelaySpeech.livePreview("abc", maxBytes: 2) == nil)
}

test("live caption: partial packet, session key order, spec vectors") {
    let p = EdgeRelaySpeech.voiceStatusPacket(.partial, preview: "今天天气不错，我们去\"公园\"吧", session: 7,
                                              timestamp: 1735500010.150, sequence: 121, sender: "mac-mini#1a2b")
    let json = EdgeRelayCodec.canonicalJSON(p)
    let vectors = specValue("vectors") as? [[String: Any]] ?? []
    func vec(_ n: String) -> [String: Any]? { vectors.first { $0["name"] as? String == n } }
    expect(json == vec("voice_status_partial")?["canonical_json"] as? String, json)
    expect(testHMACSHA256Hex(json, key: EdgeRelayTestVector.secret) == vec("voice_status_partial")?["hmac"] as? String)
    let l = EdgeRelaySpeech.voiceStatusPacket(.listening, session: 7, timestamp: 1735500010.0, sequence: 120, sender: "mac-mini#1a2b")
    expect(EdgeRelayCodec.canonicalJSON(l) == vec("voice_status_listening_session")?["canonical_json"] as? String)
    let d = EdgeRelaySpeech.voiceStatusPacket(.done, preview: "今天天气不错，我们去\"公园\"吧。", session: 7,
                                              timestamp: 1735500012.0, sequence: 125, sender: "mac-mini#1a2b")
    expect(EdgeRelayCodec.canonicalJSON(d) == vec("voice_status_done_session")?["canonical_json"] as? String)
    let back = EdgeRelayCodec.decode(json)
    expect(back?.session == 7 && back?.state == "partial" && back?.preview == "今天天气不错，我们去\"公园\"吧")
    var all = EdgeRelayPacket(type: .voiceStatus, slot: "up", timestamp: 1, sequence: 2, state: "done")
    all.serviceState = "ok"
    all.session = 1
    expect(EdgeRelayCodec.canonicalJSON(all) ==
           "{\"seq\":2,\"service_state\":\"ok\",\"session\":1,\"slot\":\"up\",\"state\":\"done\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}")
    expect(EdgeRelayCodec.decode("{\"seq\":1,\"session\":\"3\",\"state\":\"listening\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}")?.session == nil,
           "a string session is ignored, the packet kept")
    expect(EdgeRelayCodec.decode("{\"seq\":1,\"session\":true,\"state\":\"listening\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}")?.session == nil)
    // Without a session the legacy bytes are unchanged.
    expect(EdgeRelayCodec.canonicalJSON(EdgeRelaySpeech.voiceStatusPacket(.done, preview: "已输入：你好", timestamp: 1735500000.5,
                                                                         sequence: 44, sender: "mac-mini")) == EdgeRelaySpeechTestVector.voiceStatusCanonicalJSON)
    expect(EdgeRelayVoiceState(rawValue: "partial") == .partial)
}

test("live caption: spec constants and one-datagram bound") {
    expect(specInt("text.max_live_preview_bytes") == EdgeRelaySpeech.maxLivePreviewBytes)
    expect(approx(specDouble("text.live_preview_min_interval_seconds"), EdgeRelaySpeech.livePreviewMinInterval))
    expect(specInt("text.live_preview_head_step_chars") == EdgeRelaySpeech.livePreviewHeadStep)
    expect(EdgeRelaySpec.protocolLevel == 3)
    let worst = EdgeRelaySpeech.voiceStatusPacket(.partial, preview: String(repeating: "\"", count: EdgeRelaySpeech.maxLivePreviewBytes),
                                                  session: Int(Int32.max), timestamp: 1735500010.15, sequence: UInt64.max,
                                                  sender: String(repeating: "s", count: 64))
    expect(worst.preview?.utf8.count == EdgeRelaySpeech.maxLivePreviewBytes)
    let wire = EdgeRelayCodec.encode(worst, hmac: String(repeating: "0", count: 64))
    expect(wire.count <= EdgeRelaySpec.maxPacketBytes, "\(wire.count) bytes")
}

test("live caption: throttle sends the first at once, then at most every 0.15 s, latest text wins") {
    var th = VoiceRelayPreviewThrottle()
    expect(th.offer("a", now: 0) == nil, "nothing before begin")
    th.begin()
    expect(th.offer("今", now: 1.0) == "今", "first update immediately")
    expect(th.offer("今", now: 1.2) == nil, "unchanged text is never resent")
    expect(th.offer("今天", now: 1.25) == "今天")
    expect(th.offer("今天天", now: 1.30) == nil && th.hasPending, "inside the interval: held")
    expect(th.poll(now: 1.35) == nil)
    expect(th.offer("今天天气", now: 1.36) == nil, "a newer one replaces the held one")
    expect(th.poll(now: 1.41) == "今天天气", "held update goes out when the interval is over")
    expect(th.poll(now: 1.9) == nil, "nothing pending")
    expect(th.offer(" \n", now: 2.0) == nil, "empty partials are dropped")
    // Revised back to already-sent text while an update is held: the held one is dropped.
    expect(th.offer("今天天气好", now: 2.5) == "今天天气好")
    expect(th.offer("今天天气好吗", now: 2.55) == nil)
    expect(th.offer("今天天气好", now: 2.56) == nil && !th.hasPending)
    th.stop()
    expect(th.offer("今天天气好吗？", now: 5) == nil && th.poll(now: 6) == nil, "nothing after stop (finish / cancel)")
    th.begin()
    expect(th.offer("今天天气好", now: 7) == "今天天气好", "a new session sends even text equal to the old one")
}

test("live caption: 144 Hz loop with a new word every tick stays within ~6.7 updates / s") {
    var th = VoiceRelayPreviewThrottle()
    th.begin()
    var text = ""
    var sends: [Double] = []
    var t = 0.0
    let dt = 1.0 / 144.0
    while t < 2.0 {
        text += "字"
        if th.offer(text, now: t) != nil { sends.append(t) }
        if th.poll(now: t) != nil { sends.append(t) }
        t += dt
    }
    expect(sends.count <= 14 && sends.count >= 12, "\(sends.count) updates in 2 s")
    for i in 1..<sends.count { expect(sends[i] - sends[i - 1] >= EdgeRelaySpeech.livePreviewMinInterval - 1e-9) }
    // Speech stops: the last text still arrives.
    let last = th.poll(now: t + 0.2)
    expect(last == text || th.lastSent == text, "the final partial is delivered")
}

// MARK: - Voice input pipeline (PR #24): pause-proof accumulator, rollover, keepalive, parity

func accOne() -> VoiceTranscriptAccumulator {
    var a = VoiceTranscriptAccumulator()
    a.begin(generation: 1, now: 0)
    return a
}

test("transcript: normal incremental Chinese partials") {
    var a = accOne()
    for (i, t) in ["今", "今天", "今天天气", "今天天气很", "今天天气很好"].enumerated() {
        a.update(generation: 1, text: t, now: 0.2 * Double(i + 1))
    }
    expect(a.text == "今天天气很好", a.text)
    expect(a.resets == 0)
}

test("transcript: Chinese homophone self-corrections are revisions, never duplicated") {
    var a = accOne()
    a.update(generation: 1, text: "在吗", now: 0.2)
    a.update(generation: 1, text: "再吗", now: 0.5)          // first character fixed
    expect(a.text == "再吗", a.text)
    a.update(generation: 1, text: "再吗我想去公园", now: 0.9)
    a.update(generation: 1, text: "再吗我想去公元", now: 1.1)  // last character fixed
    a.update(generation: 1, text: "在吗我想去公园玩", now: 1.4) // both again
    expect(a.text == "在吗我想去公园玩", a.text)
    // A late refinement after a pause (most of the text still there) is a revision too.
    a.update(generation: 1, text: "在吗，我想去公园玩。", now: 3.0)
    a.update(generation: 1, text: "在吗，我想出去公园玩。", now: 4.5)
    expect(a.text == "在吗，我想出去公园玩。", a.text)
    // A quick rewrite of a short phrase (no pause, no timestamps): still a revision.
    var b = accOne()
    b.update(generation: 1, text: "在吗", now: 0.2)
    b.update(generation: 1, text: "再见", now: 0.4)
    expect(b.text == "再见" && b.resets == 0, b.text)
}

test("transcript: pause, reset to empty, new phrase: everything is kept") {
    var a = accOne()
    a.update(generation: 1, text: "今天天气很好", now: 1.0)
    a.update(generation: 1, text: "今天天气很好。", now: 1.2)
    a.update(generation: 1, text: "", now: 3.2)
    expect(a.text == "今天天气很好。", "nothing lost at the reset")
    a.update(generation: 1, text: "我们", now: 3.6)
    a.update(generation: 1, text: "我们去公园吧", now: 4.0)
    expect(a.text == "今天天气很好。我们去公园吧", a.text)
}

test("transcript: pause, then a sudden reset to a new phrase (Jack's bug)") {
    var a = accOne()
    a.update(generation: 1, text: "今天", now: 0.5)
    a.update(generation: 1, text: "今天天气很好", now: 1.0)
    // ~2 s pause, then the recognizer only reports the words after the pause.
    a.update(generation: 1, text: "我们", now: 3.2)
    expect(a.text == "今天天气很好我们", a.text)
    expect(a.resets == 1)
    a.update(generation: 1, text: "我们去公园", now: 3.5)
    a.update(generation: 1, text: "我们去公元", now: 3.7)   // a correction inside the new phrase
    a.update(generation: 1, text: "我们去公园吧", now: 3.9)
    expect(a.text == "今天天气很好我们去公园吧", a.text)
    expect(a.resets == 1, "corrections inside the new phrase are not resets")
}

test("transcript: multiple pauses in one task") {
    var a = accOne()
    a.update(generation: 1, text: "第一句话", now: 1)
    a.update(generation: 1, text: "第二句", now: 4)
    a.update(generation: 1, text: "第二句话", now: 4.3)
    a.update(generation: 1, text: "", now: 7)
    a.update(generation: 1, text: "Hello world", now: 8)
    a.update(generation: 1, text: "第三句", now: 11)
    expect(a.text == "第一句话第二句话Hello world第三句", a.text)
    expect(a.resets == 2, "\(a.resets)")
}

test("transcript: timestamp-based reset detection (no wall-clock pause needed)") {
    var a = accOne()
    a.update(generation: 1, text: "今天天气很好", firstTimestamp: 0.5, lastEnd: 2.0, now: 2.0)
    // The new transcript starts after the old one ended: it covers none of the old audio.
    a.update(generation: 1, text: "我们去", firstTimestamp: 2.6, lastEnd: 3.1, now: 2.3)
    expect(a.text == "今天天气很好我们去", a.text)
    // Same start: a revision, whatever the text.
    var b = accOne()
    b.update(generation: 1, text: "在吗", firstTimestamp: 0.5, lastEnd: 1.0, now: 1.0)
    b.update(generation: 1, text: "再见", firstTimestamp: 0.5, lastEnd: 1.1, now: 1.2)
    expect(b.text == "再见", b.text)
    // Growth wins over odd timestamps.
    var c = accOne()
    c.update(generation: 1, text: "我们", firstTimestamp: 0.4, lastEnd: 0.9, now: 0.9)
    c.update(generation: 1, text: "我们去公园", firstTimestamp: 1.5, lastEnd: 2.0, now: 1.0)
    expect(c.text == "我们去公园", c.text)
}

test("transcript: abrupt shrink of a long transcript without a pause is a reset") {
    var a = accOne()
    a.update(generation: 1, text: "今天天气很好我们去公园吧", now: 1.0)
    a.update(generation: 1, text: "然后", now: 1.5)
    expect(a.text == "今天天气很好我们去公园吧然后", a.text)
    expect(VoicePauseReset.isReset(previous: "今天天气很好", next: "今天天气很好啊", previousFirst: nil, previousEnd: nil,
                                   nextFirst: nil, gap: 9) == false, "growth after a long pause is not a reset")
    expect(VoicePauseReset.isReset(previous: "今天天气很好", next: "今天天气很好。", previousFirst: nil, previousEnd: nil,
                                   nextFirst: nil, gap: 9) == false, "punctuation only")
}

test("transcript: after a pause only a small edit is a revision") {
    func reset(_ p: String, _ n: String) -> Bool {
        VoicePauseReset.isReset(previous: p, next: n, previousFirst: nil, previousEnd: nil, nextFirst: nil, gap: 3)
    }
    expect(!reset("今天天气很好", "今天天器很好我们去"), "an earlier word revised while new words are appended")
    expect(!reset("在吗", "再吗"), "a late single homophone fix")
    expect(!reset("我想去公园玩", "我想出去公园玩"), "one inserted character")
    expect(reset("第一句话", "第二句"), "shared characters are not enough after a pause")
    expect(reset("今天天气很好", "我们"), "a fresh segment")
    expect(VoiceTextJoin.prefixEditDistance(Array("今天天气很好"), Array("今天天器很好我们去")) == 1)
    expect(VoiceTextJoin.prefixEditDistance(Array("abc"), Array("")) == 3)
    expect(VoiceTextJoin.prefixEditDistance(Array(""), Array("abc")) == 0)
}

test("transcript: rollover across tasks accumulates, stale callbacks are ignored, no duplicates") {
    var a = accOne()
    a.update(generation: 1, text: "第一个任务说的话", now: 10)
    // Proactive rollover: task 2 takes the audio, task 1 drains (its final arrives later).
    a.begin(generation: 2, now: 50)
    a.update(generation: 2, text: "第二个", now: 50.6)
    a.update(generation: 1, text: "第一个任务说的话。", now: 50.8)   // task 1's final result
    a.finish(generation: 1, now: 50.8)
    expect(a.text == "第一个任务说的话。第二个", a.text)
    expect(!a.update(generation: 1, text: "迟到的", now: 51), "a late callback of the finished task")
    expect(!a.update(generation: 7, text: "不存在", now: 51), "a generation that never began")
    a.update(generation: 2, text: "第二个任务", now: 52)
    a.finish(generation: 2, now: 100)
    a.begin(generation: 3, now: 100)
    a.update(generation: 3, text: "第三个", now: 101)
    expect(a.text == "第一个任务说的话。第二个任务第三个", a.text)
    expect(a.generationText(2) == "第二个任务")
    // A boundary the recognizer repeated appears once.
    var b = accOne()
    b.update(generation: 1, text: "我们明天去公园", now: 1)
    b.finish(generation: 1, now: 50)
    b.begin(generation: 2, now: 50)
    b.update(generation: 2, text: "公园玩吧", now: 51)
    expect(b.text == "我们明天去公园玩吧", b.text)
    // The final text of every task survives a cancel of the draining one (finish keeps its partial).
    var c = accOne()
    c.update(generation: 1, text: "还没说完", now: 1)
    c.begin(generation: 2, now: 50)
    c.finish(generation: 1, now: 51.5)
    c.update(generation: 2, text: "继续说", now: 52)
    expect(c.text == "还没说完继续说", c.text)
    c.reset()
    expect(c.isEmpty)
}

test("transcript: CJK / Latin joining") {
    expect(VoiceTextJoin.join(["Hello", "world"]) == "Hello world")
    expect(VoiceTextJoin.join(["你好", "world"]) == "你好world")
    expect(VoiceTextJoin.join(["我用", "iPhone", "拍的"]) == "我用iPhone拍的")
    expect(VoiceTextJoin.join(["Hello,", "你好"]) == "Hello,你好")
    expect(VoiceTextJoin.join(["done", ", next"]) == "done, next")
    expect(VoiceTextJoin.join([" 今天 ", "", "  ", "明天"]) == "今天明天")
    expect(VoiceTextJoin.join(["hello world", "world peace"]) == "hello world peace", "whole-word overlap once")
    expect(VoiceTextJoin.join(["go", "good"]) == "go good", "a partial word is not an overlap")
    expect(VoiceTextJoin.join(["今天天气很好", "好的"]) == "今天天气很好好的", "one CJK character is not an overlap")
    expect(VoiceTextJoin.join(["今天天气很好。", "我们"]) == "今天天气很好。我们")
    expect(VoiceTextJoin.lcs(Array("在吗"), Array("再吗")) == 1)
    expect(VoiceTextJoin.normalized("Hi, 你好。") == Array("hi你好"))
}

test("rollover policy: quiet moment after 45 s, at the latest 50 s; agrees with the spec") {
    let r = VoiceRolloverPolicy()
    expect(!r.shouldRollOver(taskAge: 10, quietFor: 5))
    expect(!r.shouldRollOver(taskAge: 44.9, quietFor: 10))
    expect(!r.shouldRollOver(taskAge: 45.1, quietFor: 0.3), "mid-word: wait")
    expect(r.shouldRollOver(taskAge: 45.1, quietFor: 0.9), "a pause after 45 s")
    expect(r.shouldRollOver(taskAge: 50, quietFor: 0), "50 s: now, pause or not")
    expect(r.taskMax < 60, "before Apple's ~60 s task limit")
    expect(approx(specDouble("voice_rollover.task_max_seconds"), r.taskMax))
    expect(approx(specDouble("voice_rollover.quiet_rollover_after_seconds"), r.quietAfter))
    expect(approx(specDouble("voice_rollover.quiet_gap_seconds"), r.quietGap))
    expect(approx(specDouble("voice_rollover.previous_task_final_wait_seconds"), r.previousFinalWait))
    let b = VoiceTaskFailureBudget()
    expect(approx(specDouble("voice_rollover.rapid_failure_seconds"), b.rapidFailureSeconds))
    expect(specInt("voice_rollover.max_rapid_failures") == b.maxRapidFailures)
}

test("rollover: task generations, draining and stale callbacks") {
    var g = VoiceTaskGenerations()
    let first = g.next(drainPrevious: true)
    expect(first == 1 && g.draining.isEmpty, "nothing to drain at the start")
    let second = g.next(drainPrevious: true)
    expect(second == 2 && g.accepts(1) && g.accepts(2), "the rolled-over task may still deliver its final result")
    g.ended(1)
    expect(!g.accepts(1), "after its final result / cancel: ignored")
    let third = g.next(drainPrevious: false)
    expect(third == 3 && !g.accepts(2), "replaced without draining (ended by itself / server switch)")
}

test("rollover: failure budget only stops a recognizer that dies right after every start") {
    var b = VoiceTaskFailureBudget()
    for _ in 0..<4 { expect(b.taskEnded(age: 0.3, gotText: false)) }
    expect(!b.taskEnded(age: 0.3, gotText: false), "5 rapid failures in a row: give up")
    var c = VoiceTaskFailureBudget()
    for _ in 0..<20 { expect(c.taskEnded(age: 58, gotText: true), "normal ~60 s task ends: always continue") }
    for _ in 0..<20 { expect(c.taskEnded(age: 12, gotText: false), "a long silent pause (No speech detected): continue") }
    for _ in 0..<4 { _ = c.taskEnded(age: 0.2, gotText: false) }
    expect(c.taskEnded(age: 30, gotText: false), "one healthy task resets the count")
    expect(c.consecutive == 0)
}

test("keepalive: listening re-sent after 5 s without updates, never after stop") {
    var k = VoiceRelayKeepalive()
    expect(!k.poll(now: 100), "not active")
    k.begin(now: 0)
    expect(!k.poll(now: 4.9))
    expect(k.poll(now: 5.0))
    expect(!k.poll(now: 9.9))
    k.noteSent(now: 7)                 // a caption update renews the pill too
    expect(!k.poll(now: 11.9))
    expect(k.poll(now: 12.0))
    k.stop()
    expect(!k.poll(now: 100))
    // 10 minutes of silence: one keepalive per 5 s, about 120.
    var m = VoiceRelayKeepalive()
    m.begin(now: 0)
    var sent = 0
    var t = 0.0
    while t < 600 { if m.poll(now: t) { sent += 1 }; t += 1.0 / 144.0 }
    expect(sent >= 118 && sent <= 120, "\(sent)")
}

test("haptics: the same start / done / error table as the PC (spec voice_haptics)") {
    for cue in VoiceHapticCue.allCases {
        let spec = (specValue("voice_haptics.\(cue.rawValue)") as? [[Any]]) ?? []
        let ours = VoiceHapticPatterns.pulses(cue)
        expect(spec.count == ours.count, "\(cue)")
        for (i, p) in ours.enumerated() where i < spec.count {
            expect((spec[i].first as? String) == p.intent.rawValue, "\(cue) pulse \(i) intent")
            expect(approx((spec[i].last as? NSNumber)?.doubleValue ?? .nan, p.offset), "\(cue) pulse \(i) offset")
        }
    }
    expect(VoiceHapticPatterns.pulses(.start).map { $0.intent } == [.voiceOn], "local dictation start feel")
    expect(VoiceHapticPatterns.pulses(.done).map { $0.intent } == [.voiceOff], "local dictation stop feel")
}

test("Mac voice pill mirrors the PC HUD texts") {
    let l = VoiceIslandHud.listening(caption: nil)
    expect(l.style == .listening && l.title == "语音聆听中…" && l.caption == nil)
    expect(approx(l.hold, specDouble("timeouts.pc_listening_hud_safety_seconds")), "same safety as the PC pill (renewed by the keepalive)")
    expect(VoiceIslandHud.listening(caption: "  ").caption == nil)
    expect(VoiceIslandHud.listening(caption: "今天天气").caption == "今天天气")
    expect(VoiceIslandHud.processing(caption: "今天天气").caption == "今天天气")
    let d = VoiceIslandHud.done(text: String(repeating: "字", count: 40))
    expect(d.title.hasPrefix("已输入：") && d.title.hasSuffix("…") && d.title.count == 4 + 24 + 1, d.title)
    expect(VoiceIslandHud.done(text: "").title == "已输入")
    expect(VoiceIslandHud.error(hint: nil).title == "语音输入失败")
    expect(VoiceIslandHud.error(hint: VoiceRelayHint.cancelled).title == VoiceRelayHint.cancelled)
}

test("local typing: sanitize like the PC, chunks never split a character") {
    expect(VoiceTypedText.sanitize("你好\n世界\r") == "你好 世界")
    expect(VoiceTypedText.sanitize("a\t\tb") == "a b")
    expect(VoiceTypedText.sanitize("  \n ") == nil)
    expect(VoiceTypedText.sanitize("ok\u{7}") == "ok")
    let cjk = VoiceTypedText.chunks(String(repeating: "字", count: 25))
    expect(cjk.map { $0.count } == [20, 5])
    let emoji = VoiceTypedText.chunks(String(repeating: "a", count: 18) + "👍🏽b")
    expect(emoji.map { $0.count } == [18, 5], "\(emoji.map { $0.count })")
    expect(String(decoding: emoji.flatMap { $0 }, as: UTF16.self) == String(repeating: "a", count: 18) + "👍🏽b")
    expect(VoiceTypedText.chunks("").isEmpty)
}

test("local engine setting and the machine's toggle entry") {
    expect(VoiceLocalEngine.from(nil) == .speech, "default: the same pipeline as remote dictation")
    expect(VoiceLocalEngine.from("system-dictation") == .systemDictation)
    expect(VoiceLocalEngine.from("bogus") == .speech)
    var m = VoiceRelayMachine()
    expect(m.toggle(.create, now: 0) == [], "ignored before the context is active")
    _ = m.update(passthrough: true, leftPaddle: false, mic: false, create: false, now: 0)
    expect(m.toggle(.create, now: 1) == [.start(.create)])
    expect(m.phase == .listening(.tapToggle))
    expect(m.update(passthrough: true, leftPaddle: false, mic: false, create: false, now: 200).isEmpty, "no silence stop")
    expect(m.toggle(.create, now: 201) == [.finish(.toggleStop)])
    expect(m.toggle(.create, now: 202) == [], "finishing: ignored")
}

print("macOS logic tests: \(checks - failures)/\(checks) checks passed")
if failures > 0 {
    print("\(failures) check(s) FAILED")
    exit(1)
}
