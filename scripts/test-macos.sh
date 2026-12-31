#!/bin/bash
# Unit tests for the pure (Foundation-only) macOS logic: seats / 1P-2P, HID pairing, Fn guard,
# rumble coalescing, Dictation input-source policy, the locked cursor feel, and the layered
# controller model (transport, identity / dedup, capabilities, renderer routing, HD haptics
# waveform, audio-route guard), and the Control Console (navigation, permissions, open gesture,
# slim menu, settings migration), Edge Relay (incl. the Mac speech relay protocol, chunking,
# retransmit plan, hybrid trigger state machine and capture device choice), and the health logic
# (Accessibility trust state machine, single-instance lock, signing identity selection), and the
# hardening logic (display clamping, AX trust cache, sleep / wake recovery, Edge Relay connection
# lifecycle, single-press mode toggle, log rotation, voice permissions, stall watchdog).
# Compiles those Sources files together with Tests/macos/main.swift and runs the result.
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
  Sources/paddlehold.swift
  Sources/voicerelaylogic.swift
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

echo "==> Running macOS logic tests"
"$OUT_DIR/gmb-logic-tests"
