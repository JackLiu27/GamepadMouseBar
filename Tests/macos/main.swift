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

test("brief dropout keeps each pad's setting") {
    let s = SeatManager()
    s.sync([pad("p1"), pad("p2")], now: 0)
    _ = s.toggle("p1"); _ = s.toggle("p2")
    s.sync([], now: 10)
    s.sync([pad("p1"), pad("p2")], now: 12)
    expect(!s.isEnabled("p1"))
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

print("macOS logic tests: \(checks - failures)/\(checks) checks passed")
if failures > 0 {
    print("\(failures) check(s) FAILED")
    exit(1)
}
