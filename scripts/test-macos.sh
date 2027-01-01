#!/bin/bash
# Unit tests for the pure (Foundation-only) macOS logic: seats / 1P-2P, HID pairing, Fn guard,
# rumble coalescing, Dictation input-source policy, the locked cursor feel, and the layered
# controller model (transport, identity / dedup, capabilities, renderer routing, HD haptics
# waveform, audio-route guard), and the Control Console (navigation, permissions, open gesture,
# slim menu, settings migration), Edge Relay (incl. the Mac speech relay protocol, chunking,
# retransmit plan, hybrid trigger state machine and capture device choice), and the health logic
# (Accessibility trust state machine, single-instance lock, signing identity selection), and the
# hardening logic (display clamping, AX trust cache, sleep / wake recovery, Edge Relay connection
# lifecycle, single-press mode toggle, log rotation, voice permissions, stall watchdog), and Edge
# Relay v2 (pc_status heartbeat / reachability, type_text_ack, emergency remote mouse chord and
# mapping, voice initial-silence timeout, on-device recognition fallback, stream-client lobby vs. live
# stream for the relay HUD) and the remote dictation live caption (voice_status partial + session, tail
# cut, throttle), and the voice input pipeline shared by local and remote dictation (pause-reset
# transcript accumulator, CJK / Latin joining, seamless task rollover, failure budget, PC HUD
# keepalive, start / done / error haptics, the Mac voice pill), all checked against the
# shared protocol spec protocol/edge-relay.json (the Windows tests load the same file).
# Compiles those Sources files together with Tests/macos/main.swift and runs the result.
#
# Not in PURE_SOURCES on purpose: touchpad.swift, kbnav.swift, toast.swift, padregistry.swift,
# edgerelaynet.swift, edgerelayapp.swift import AppKit / GameController / Network / CryptoKit and
# cannot build in this Foundation-only target; their decisions live in the pure files above
# (e.g. edgerelaynet.swift -> edgerelay.swift, edgerelayv2.swift, hardeninglogic.swift).
set -euo pipefail
cd "$(dirname "$0")/.."

if ! command -v swiftc >/dev/null 2>&1; then
  echo "error: swiftc not found. Install the Xcode Command Line Tools: xcode-select --install" >&2
  exit 1
fi

PURE_SOURCES=(
  Sources/controllerlock.swift
  Sources/padlogic.swift
  Sources/cursor.swift
  Sources/padmodel.swift
  Sources/hapticshealth.swift
  Sources/consolemodel.swift
  Sources/edgerelay.swift
  Sources/edgerelayv2.swift
  Sources/paddlehold.swift
  Sources/voicerelaylogic.swift
  Sources/voicetranscript.swift
  Sources/healthlogic.swift
  Sources/hardeninglogic.swift
)

OUT_DIR="$(mktemp -d "${TMPDIR:-/tmp}/gmb-macos-tests.XXXXXX")"
trap 'rm -rf "$OUT_DIR"' EXIT

TARGET_ARGS=()
if [[ "$(uname -s)" == "Darwin" ]]; then
  TARGET_ARGS=(-target "$(uname -m)-apple-macosx13.0")
fi

echo "==> Compiling macOS logic tests"
swiftc -swift-version 5 ${TARGET_ARGS[@]+"${TARGET_ARGS[@]}"} \
  "${PURE_SOURCES[@]}" Tests/macos/main.swift -o "$OUT_DIR/gmb-logic-tests"

SPEC="$PWD/protocol/edge-relay.json"
if [[ ! -f "$SPEC" ]]; then
  echo "error: $SPEC is missing (shared Edge Relay protocol spec)" >&2
  exit 1
fi

echo "==> Running macOS logic tests"
GMB_PROTOCOL_SPEC="$SPEC" "$OUT_DIR/gmb-logic-tests"
