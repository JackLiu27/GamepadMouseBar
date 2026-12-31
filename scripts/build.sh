#!/bin/bash
# Build GamepadMouseBar.app (Apple Silicon) and package dist/GamepadMouseBar-v<version>-macos-arm64.zip
# Signing (scripts/signing-lib.sh): with the "GamepadMouseBar Local Signing" identity from
# scripts/setup-local-signing.sh (or GMB_SIGN_IDENTITY) the app gets a stable designated requirement
# and keeps its Accessibility grant across rebuilds; otherwise (e.g. CI) it is ad-hoc signed.
set -euo pipefail
cd "$(dirname "$0")/.."
# shellcheck source=signing-lib.sh
source scripts/signing-lib.sh

APP_NAME="GamepadMouseBar"
VERSION="${VERSION:-2.0.1}"
BUILD_NUMBER="${BUILD_NUMBER:-4}"
BUNDLE_ID="$GMB_BUNDLE_ID"
MIN_MACOS="13.0"
ARCH_TARGET="arm64-apple-macosx${MIN_MACOS}"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "error: GamepadMouseBar must be built on macOS (needs Xcode or the Command Line Tools)." >&2
  exit 1
fi
if ! command -v swiftc >/dev/null 2>&1; then
  echo "error: swiftc not found. Install the Xcode Command Line Tools: xcode-select --install" >&2
  exit 1
fi

BUILD_DIR="build"
APP="$BUILD_DIR/$APP_NAME.app"
rm -rf "$BUILD_DIR" dist
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources" dist

# Objective-C helpers (Sources/objc): the AVFAudio NSException guard (GMBAudioGuard.m). Swift cannot
# catch NSExceptions, so these must be Objective-C. -fobjc-arc-exceptions: ARC stays leak-free when
# an exception is caught.
OBJ_DIR="$BUILD_DIR/obj"
mkdir -p "$OBJ_DIR"
OBJC_OBJECTS=()
echo "==> Compiling Objective-C helpers (arm64)"
for m in Sources/objc/*.m; do
  o="$OBJ_DIR/$(basename "${m%.m}").o"
  clang -x objective-c -fobjc-arc -fobjc-arc-exceptions -fmodules -O2 -Wall -target "$ARCH_TARGET" \
    -c "$m" -o "$o"
  OBJC_OBJECTS+=("$o")
done

echo "==> Compiling $APP_NAME $VERSION (arm64)"
swiftc -O -swift-version 5 -target "$ARCH_TARGET" \
  -import-objc-header Sources/objc/GamepadMouseBar-Bridging-Header.h \
  -framework Cocoa -framework GameController -framework ApplicationServices -framework QuartzCore \
  -framework Carbon -framework CoreAudio -framework AudioToolbox -framework AVFoundation \
  -framework AVFAudio -framework CoreHaptics -framework IOKit -framework Speech -framework Security \
  Sources/*.swift "${OBJC_OBJECTS[@]}" -o "$APP/Contents/MacOS/$APP_NAME"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key><string>en</string>
  <key>CFBundleExecutable</key><string>$APP_NAME</string>
  <key>CFBundleIdentifier</key><string>$BUNDLE_ID</string>
  <key>CFBundleName</key><string>$APP_NAME</string>
  <key>CFBundleDisplayName</key><string>$APP_NAME</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$BUILD_NUMBER</string>
  <key>LSMinimumSystemVersion</key><string>$MIN_MACOS</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSMicrophoneUsageDescription</key><string>串流时用手柄（DualSense Edge）麦克风听写，识别出的文字通过 Edge Relay 输入到电脑。Records the DualSense Edge microphone while streaming so your dictation can be typed on the PC.</string>
  <key>NSSpeechRecognitionUsageDescription</key><string>把手柄麦克风的语音识别成中文文字，再通过 Edge Relay 输入到串流中的电脑。Turns your controller-mic speech into text that is typed on the streamed PC.</string>
</dict>
</plist>
PLIST

# TCC refuses microphone / speech recognition access without these usage strings.
for key in NSMicrophoneUsageDescription NSSpeechRecognitionUsageDescription; do
  /usr/libexec/PlistBuddy -c "Print :$key" "$APP/Contents/Info.plist" >/dev/null \
    || { echo "error: Info.plist is missing $key" >&2; exit 1; }
done

# No hardened runtime and no sandbox (no entitlements), so no audio-input entitlement is needed.
# Stable local identity if available, else ad-hoc; verifies --strict and logs the DR either way.
gmb_sign_app "$APP"

echo "==> Packaging"
ZIP="$APP_NAME-v$VERSION-macos-arm64.zip"
STAGE="$BUILD_DIR/stage/$APP_NAME-v$VERSION-macos-arm64"
mkdir -p "$STAGE/scripts"
ditto "$APP" "$STAGE/$APP_NAME.app"
/usr/libexec/PlistBuddy -c "Print :NSMicrophoneUsageDescription" "$STAGE/$APP_NAME.app/Contents/Info.plist" >/dev/null \
  || { echo "error: packaged app lost NSMicrophoneUsageDescription" >&2; exit 1; }
cp scripts/install.sh scripts/uninstall.sh scripts/signing-lib.sh scripts/resign-local.sh \
  scripts/setup-local-signing.sh "$STAGE/scripts/"
cp README.md LICENSE "$STAGE/"
( cd "$BUILD_DIR/stage" && COPYFILE_DISABLE=1 ditto -c -k --norsrc --keepParent "$APP_NAME-v$VERSION-macos-arm64" "../../dist/$ZIP" )
rm -rf "$BUILD_DIR/stage"
ZIP="dist/$ZIP"
echo "==> Done: $ZIP"
