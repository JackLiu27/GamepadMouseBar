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

test("HD haptics waveform: crisp pulses in [-1,1] on channels 3/4, correct durations") {
    let allIntents: [FeedbackIntent] = [.click, .tick, .confirm, .modeChange, .mouseOn, .gamepadMode, .thock, .voiceOn, .voiceOff, .appLaunch]
    for intent in allIntents {
        let w = HapticWaveform.synthesize(intent)
        let spec = HapticWaveform.spec(intent)
        expect(!w.isEmpty, "\(intent) not empty")
        expect(Double(w.count) <= HapticWaveform.maxDuration * HapticWaveform.sampleRate, "\(intent) <= maxDuration")
        expect(w.allSatisfy { abs($0) <= 1 }, "\(intent) samples in [-1,1]")
        expect(abs(w.last ?? 1) < 0.05, "\(intent) ends near zero")
        let peak = w.map { abs($0) }.max() ?? 0
        expect(peak >= 0.5, "\(intent) has sufficient amplitude (peak=\(peak))")
    }
    // mouseOn: double-pulse structure
    let on = HapticWaveform.synthesize(.mouseOn)
    let spec = HapticWaveform.spec(.mouseOn)
    expect(spec.pulses.count == 2, "mouseOn has 2 pulses")
    let gapCenter = Int(0.055 * 48_000)
    let gapAmplitude = on[max(0, gapCenter - 10)..<min(on.count, gapCenter + 10)].map { abs($0) }.max() ?? 1
    let secondPulseStart = Int(0.095 * 48_000)
    let secondPulseAmp = secondPulseStart < on.count ? on[secondPulseStart..<min(on.count, secondPulseStart + Int(0.010 * 48_000))].map { abs($0) }.max() ?? 0 : 0
    expect(secondPulseAmp > gapAmplitude, "mouseOn second pulse louder than gap")
    // modeChange: double-tick
    let mc = HapticWaveform.spec(.modeChange)
    expect(mc.pulses.count == 2, "modeChange has 2 pulses")
    // gamepadMode: lower frequency
    let gm = HapticWaveform.spec(.gamepadMode)
    expect(gm.pulses[0].freq <= 120, "gamepadMode has lower frequency")
    // voiceOn vs voiceOff distinctness
    let von = HapticWaveform.spec(.voiceOn)
    let voff = HapticWaveform.spec(.voiceOff)
    expect(von.pulses[0].amp > voff.pulses[0].amp, "voiceOn is brighter than voiceOff")
    expect(von.pulses[0].freq > voff.pulses[0].freq, "voiceOn has higher freq than voiceOff")
    // Interleave unchanged
    let frames = HapticWaveform.interleave([0.5, -0.25], channels: 4, hapticChannels: [2, 3])
    expect(frames == [0, 0, 0.5, 0.5, 0, 0, -0.25, -0.25])
    expect(HapticWaveform.hapticChannels(outputChannels: 4) == [2, 3])
    expect(HapticWaveform.hapticChannels(outputChannels: 2) == nil)
    // All intents have identical params on both platforms (documented in this test)
    expect(HapticWaveform.spec(.click).pulses[0].freq == 145, "click freq matches Windows")
    expect(HapticWaveform.spec(.click).pulses[0].amp == 0.88, "click amp matches Windows")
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

print("macOS logic tests: \(checks - failures)/\(checks) checks passed")
if failures > 0 {
    print("\(failures) check(s) FAILED")
    exit(1)
}
