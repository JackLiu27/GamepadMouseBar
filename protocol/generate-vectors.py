#!/usr/bin/env python3
"""Regenerates the "vectors" section of protocol/edge-relay.json.

Run from anywhere:  python3 protocol/generate-vectors.py
It rewrites protocol/edge-relay.json in place, keeping every other section unchanged, and fails
if a legacy vector (fn_slot / type_text / voice_status, frozen since v1) would change.

Canonical JSON rules (both apps implement them by hand, this mirrors them):
  * keys sorted by byte order, no whitespace, optional fields omitted when absent;
  * strings: \\" \\\\ \\n \\r \\t escaped, every other char < U+0020 as \\u00xx (lowercase hex),
    everything else raw UTF-8 (CJK, emoji, "/" are NOT escaped);
  * "ts" always with exactly three decimals; integers plain; booleans true / false.
Wire = canonical JSON + "\\n" + lowercase hex HMAC-SHA256(secret, canonical JSON bytes).
"""
import hashlib
import hmac
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
SPEC = os.path.join(HERE, "edge-relay.json")
SECRET = "test-shared-secret-2024"

LEGACY = {
    "fn_slot": "4fb6f10c06cd69de0e29af3cd8aa9334612bd8a3402dd7dfd8db8ebb2466cb1b",
    "type_text_zh": "8b1d1cf7c206b95ea06eb265f71cd414a6765e12ab7771256ad3e458060562ac",
    "voice_status_done": "5f43e6dc196980ca5557bc6690755bc31bf440181ff135a3c1ca5eabb04a4b2e",
}


def escape(s):
    out = []
    for ch in s:
        o = ord(ch)
        if ch == '"':
            out.append('\\"')
        elif ch == "\\":
            out.append("\\\\")
        elif ch == "\n":
            out.append("\\n")
        elif ch == "\r":
            out.append("\\r")
        elif ch == "\t":
            out.append("\\t")
        elif o < 0x20:
            out.append("\\u00%02x" % o)
        else:
            out.append(ch)
    return "".join(out)


def value(key, v):
    if key == "ts":
        return "%.3f" % v
    if isinstance(v, bool):
        return "true" if v else "false"
    if isinstance(v, int):
        return str(v)
    if isinstance(v, str):
        return '"' + escape(v) + '"'
    raise TypeError("%s: unsupported %r" % (key, v))


def canonical(fields):
    return "{" + ",".join('"%s":%s' % (k, value(k, fields[k])) for k in sorted(fields)) + "}"


def sign(js):
    return hmac.new(SECRET.encode("utf-8"), js.encode("utf-8"), hashlib.sha256).hexdigest()


VECTORS = [
    ("fn_slot", "legacy v1 vector (unchanged)",
     {"sender": "mac-mini", "seq": 42, "slot": "up", "ts": 1735500000.000, "type": "fn_slot", "v": 1}),
    ("type_text_zh", "legacy speech relay vector (unchanged): Chinese, quotes, backslash, control chars, emoji",
     {"msg_id": "a1b2c3-0", "sender": "mac-mini", "seq": 43,
      "text": "你好，世界！Hi \"GMB\" \\ 1\n2\t3\u0001😀", "ts": 1735500000.250, "type": "type_text", "v": 1}),
    ("voice_status_done", "legacy speech relay vector (unchanged)",
     {"preview": "已输入：你好", "sender": "mac-mini", "seq": 44, "state": "done", "ts": 1735500000.500,
      "type": "voice_status", "v": 1}),
    ("ping_v2", "Mac heartbeat (v2 use of the v1 ping type), every 2 s in stream passthrough",
     {"sender": "mac-mini#1a2b", "seq": 100, "ts": 1735500001.000, "type": "ping", "v": 1}),
    ("pong_legacy", "what a v1 PC answers to a ping (seq is always 0)",
     {"sender": "JACKPC", "seq": 0, "ts": 1735500001.004, "type": "pong", "v": 1}),
    ("pc_status", "PC reply to a ping: lost its virtual DualSense (HID open err 1167)",
     {"controllers": 0, "hid_err": 1167, "mouse_mode": True, "ping_seq": 100, "remote": False,
      "sender": "JACKPC", "seq": 7, "service_state": "ok", "ts": 1735500001.012, "type": "pc_status",
      "v": 1, "version": "2.0.1"}),
    ("pc_status_ok", "PC reply to a ping: one pad, service not installed, no HID error",
     {"controllers": 1, "mouse_mode": False, "ping_seq": 101, "remote": False, "sender": "JACKPC", "seq": 8,
      "service_state": "not_installed", "ts": 1735500003.000, "type": "pc_status", "v": 1,
      "version": "2.0.1"}),
    ("type_text_ack", "PC acknowledges one type_text chunk (every received copy is acked)",
     {"msg_id": "a1b2c3-0", "sender": "JACKPC", "seq": 9, "status": "accepted", "ts": 1735500000.300,
      "type": "type_text_ack", "v": 1}),
    ("remote_mode_on", "Mac enters emergency remote mouse (repeated every 0.5 s as keepalive)",
     {"enabled": True, "sender": "mac-mini#1a2b", "seq": 101, "ts": 1735500002.000, "type": "remote_mode", "v": 1}),
    ("remote_mode_off", "Mac leaves emergency remote mouse",
     {"enabled": False, "sender": "mac-mini#1a2b", "seq": 110, "ts": 1735500009.000, "type": "remote_mode", "v": 1}),
    ("remote_move", "relative pointer move (pixels, coalesced)",
     {"dx": 12, "dy": -7, "sender": "mac-mini#1a2b", "seq": 102, "ts": 1735500002.010, "type": "remote_move", "v": 1}),
    ("remote_click", "left button down",
     {"button": "left", "down": True, "sender": "mac-mini#1a2b", "seq": 103, "ts": 1735500002.020,
      "type": "remote_click", "v": 1}),
    ("remote_click_up", "right button up",
     {"button": "right", "down": False, "sender": "mac-mini#1a2b", "seq": 104, "ts": 1735500002.030,
      "type": "remote_click", "v": 1}),
    ("remote_scroll", "wheel, WHEEL_DELTA units (120 = one notch), dy > 0 scrolls up",
     {"dx": 0, "dy": -240, "sender": "mac-mini#1a2b", "seq": 105, "ts": 1735500002.040, "type": "remote_scroll", "v": 1}),
    ("remote_key", "allowlisted key tap",
     {"key": "enter", "sender": "mac-mini#1a2b", "seq": 106, "ts": 1735500002.050, "type": "remote_key", "v": 1}),
    ("voice_status_listening_session", "level 3: listening with the voice session id (a level-2 PC ignores session)",
     {"sender": "mac-mini#1a2b", "seq": 120, "session": 7, "state": "listening", "ts": 1735500010.000,
      "type": "voice_status", "v": 1}),
    ("voice_status_partial", "level 3: live caption while speaking (whole transcript so far, quotes escaped)",
     {"preview": "今天天气不错，我们去\"公园\"吧", "sender": "mac-mini#1a2b", "seq": 121, "session": 7,
      "state": "partial", "ts": 1735500010.150, "type": "voice_status", "v": 1}),
    ("voice_status_done_session", "level 3: done of the same session (short preview, as before)",
     {"preview": "今天天气不错，我们去\"公园\"吧。", "sender": "mac-mini#1a2b", "seq": 125, "session": 7,
      "state": "done", "ts": 1735500012.000, "type": "voice_status", "v": 1}),
]


def main():
    with open(SPEC, encoding="utf-8") as f:
        spec = json.load(f)
    out = []
    for name, note, fields in VECTORS:
        js = canonical(fields)
        mac = sign(js)
        if name in LEGACY and LEGACY[name] != mac:
            sys.exit("legacy vector %s changed: %s" % (name, mac))
        out.append({"name": name, "note": note, "fields": fields, "canonical_json": js, "hmac": mac})
    spec["vectors"] = out
    with open(SPEC, "w", encoding="utf-8") as f:
        json.dump(spec, f, ensure_ascii=False, indent=2)
        f.write("\n")
    print("wrote %d vectors to %s" % (len(out), SPEC))


if __name__ == "__main__":
    main()
