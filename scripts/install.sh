#!/bin/bash
# Install GamepadMouseBar.app into ~/Applications and start it at login via a LaunchAgent.
#   scripts/install.sh                          install build/GamepadMouseBar.app (or ./GamepadMouseBar.app;
#                                               builds from source first if neither exists)
#   scripts/install.sh path/to/GamepadMouseBar.app   install that copy, e.g. an unzipped CI artifact
#
# The app is staged, re-signed with the stable local identity when it is not already signed with it
# (ad-hoc CI builds; see scripts/setup-local-signing.sh), verified, and only then swapped in at the
# same path, so a failure never leaves a half-installed app. It warns only if the designated
# requirement changed, i.e. only when Accessibility may have to be re-enabled.
#
# Env: GMB_NO_RESIGN=1 keeps the source signature as is; GMB_SIGN_IDENTITY as for build.sh;
#      GMB_OPEN_SETTINGS=0 never opens System Settings (default: only when Accessibility may need it).
#
# LaunchAgent: KeepAlive { SuccessfulExit = false; Crashed = true } + ThrottleInterval 5, so a crash
# restarts the app within ~5 s while menu Quit (exit status 0) stays quit. The app itself refuses to
# run twice (single-instance lock), so do NOT also add it to Login Items.
set -euo pipefail
cd "$(dirname "$0")/.."
# shellcheck source=signing-lib.sh
source scripts/signing-lib.sh

APP_NAME="GamepadMouseBar"
LABEL="io.github.jackliu27.GamepadMouseBar"
APP_DIR="$HOME/Applications"
APP="$APP_DIR/$APP_NAME.app"
AGENT_DIR="$HOME/Library/LaunchAgents"
AGENT="$AGENT_DIR/$LABEL.plist"
LOG="$HOME/Library/Logs/$APP_NAME.log"
UID_="$(id -u)"

SRC_APP=""
if [[ $# -ge 1 ]]; then
  SRC_APP="${1%/}"
  if [[ ! -d "$SRC_APP" || ! -x "$SRC_APP/Contents/MacOS/$APP_NAME" ]]; then
    echo "error: $SRC_APP is not a $APP_NAME.app bundle" >&2
    exit 2
  fi
elif [[ -d "build/$APP_NAME.app" ]]; then
  SRC_APP="build/$APP_NAME.app"
elif [[ -d "$APP_NAME.app" ]]; then
  SRC_APP="$APP_NAME.app"
else
  echo "==> No prebuilt app found; building from source"
  bash scripts/build.sh
  SRC_APP="build/$APP_NAME.app"
fi
SRC_ABS="$(cd "$(dirname "$SRC_APP")" && pwd)/$(basename "$SRC_APP")"
if [[ "$SRC_ABS" == "$APP" ]]; then
  echo "error: the source is the installed app itself ($APP); pass a different copy" >&2
  exit 2
fi

mkdir -p "$APP_DIR" "$AGENT_DIR" "$HOME/Library/Logs"
OLD_DR="$(gmb_read_dr "$APP")"

# 1. Stage next to the target (same volume, so the final swap is a rename), then sign + verify.
STAGE_DIR="$(mktemp -d "$APP_DIR/.$APP_NAME-install.XXXXXX")"
BACKUP=""
cleanup() {
  # Interrupted between the two renames: put the previous app back before deleting the stage.
  if [[ -n "$BACKUP" && -d "$BACKUP" && ! -e "$APP" ]]; then mv "$BACKUP" "$APP" || true; fi
  rm -rf "$STAGE_DIR"
}
trap cleanup EXIT
STAGED="$STAGE_DIR/$APP_NAME.app"
echo "==> Staging $SRC_APP"
ditto "$SRC_APP" "$STAGED"
# Quarantine / Finder info from a downloaded zip: drop every xattr (also keeps --strict happy).
xattr -cr "$STAGED" 2>/dev/null || true

SRC_DR="$(gmb_read_dr "$STAGED")"
if [[ "${GMB_NO_RESIGN:-0}" == "1" ]]; then
  echo "==> Keeping the source signature (GMB_NO_RESIGN=1): ${SRC_DR:-<none>}"
else
  CHOICE="$(gmb_choose_identity)"
  IFS=$'\t' read -r MODE _ CHOICE_CN <<< "$CHOICE"
  case "$MODE" in
    stable)
      if [[ "$(gmb_dr "$GMB_BUNDLE_ID" "$CHOICE_CN")" == "$SRC_DR" ]]; then
        echo "==> Already signed with \"$CHOICE_CN\""
      else
        echo "==> Re-signing with the local identity (source was: ${SRC_DR:-unsigned})"
        gmb_sign_app "$STAGED" || { echo "error: re-signing failed; nothing was changed" >&2; exit 1; }
      fi
      ;;
    adhoc)
      echo "==> No local signing identity ($CHOICE_CN); keeping the source signature"
      ;;
    *)
      echo "error: $CHOICE_CN" >&2
      exit 1
      ;;
  esac
fi
if ! codesign --verify --strict "$STAGED"; then
  echo "error: $STAGED fails codesign --verify --strict; nothing was changed" >&2
  exit 1
fi
NEW_DR="$(gmb_read_dr "$STAGED")"

# 2. Stop every running copy. bootout first: it unloads the job, so KeepAlive cannot restart it;
#    then pkill catches copies started by hand / Login Items. Wait until they are really gone.
echo "==> Stopping any running copy"
launchctl bootout "gui/$UID_/$LABEL" 2>/dev/null || true
pkill -x "$APP_NAME" 2>/dev/null || true
for _ in 1 2 3 4 5 6 7 8 9 10; do
  pgrep -x "$APP_NAME" >/dev/null || break
  sleep 0.5
done
if pgrep -x "$APP_NAME" >/dev/null; then
  echo "    still running after 5 s; sending SIGKILL"
  pkill -9 -x "$APP_NAME" 2>/dev/null || true
  sleep 0.5
fi

# 3. Swap in: rename the old bundle away, rename the staged one in, restore on failure.
echo "==> Installing to $APP"
if [[ -e "$APP" ]]; then
  BACKUP="$STAGE_DIR/$APP_NAME.previous.app"
  mv "$APP" "$BACKUP"
fi
if ! mv "$STAGED" "$APP"; then
  echo "error: could not move the new app into place; restoring the previous one" >&2
  if [[ -n "$BACKUP" ]]; then mv "$BACKUP" "$APP" && BACKUP=""; fi
  exit 1
fi

echo "==> Writing LaunchAgent $AGENT"
cat > "$AGENT" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$LABEL</string>
  <key>ProgramArguments</key>
  <array><string>$APP/Contents/MacOS/$APP_NAME</string></array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key>
  <dict>
    <key>SuccessfulExit</key><false/>
    <key>Crashed</key><true/>
  </dict>
  <key>ThrottleInterval</key><integer>5</integer>
  <key>LimitLoadToSessionType</key><string>Aqua</string>
  <key>ProcessType</key><string>Interactive</string>
  <key>StandardOutPath</key><string>$LOG</string>
  <key>StandardErrorPath</key><string>$LOG</string>
</dict>
</plist>
PLIST
plutil -lint "$AGENT" >/dev/null
rm -f "$AGENT.disabled"

launchctl enable "gui/$UID_/$LABEL" 2>/dev/null || true
if ! launchctl bootstrap "gui/$UID_" "$AGENT"; then
  # A job that was still being torn down: retry once.
  sleep 1
  launchctl bootout "gui/$UID_/$LABEL" 2>/dev/null || true
  launchctl bootstrap "gui/$UID_" "$AGENT"
fi
sleep 2
if pgrep -x "$APP_NAME" >/dev/null; then
  echo "==> $APP_NAME is running. Look for its icon in the menu bar."
else
  echo "==> Installed, but $APP_NAME is not running yet. Check $LOG"
fi

# 4. Accessibility: only shout when the designated requirement actually changed.
echo
echo "    designated requirement: ${NEW_DR:-<none>}"
NEEDS_GRANT=0
if [[ -z "$OLD_DR" ]]; then
  NEEDS_GRANT=1
  echo "First install: grant Accessibility so the app can move the cursor:"
  echo "  System Settings > Privacy & Security > Accessibility > enable GamepadMouseBar"
  echo "  (If it is missing, click + and choose ~/Applications/GamepadMouseBar.app)"
elif [[ "$OLD_DR" != "$NEW_DR" ]]; then
  NEEDS_GRANT=1
  echo "WARNING: the code signature identity changed, so macOS may have dropped the Accessibility"
  echo "         grant (the menu bar icon turns into a yellow warning and a HUD appears if so)."
  echo "           before: $OLD_DR"
  echo "           after:  $NEW_DR"
  echo "         System Settings > Privacy & Security > Accessibility: turn GamepadMouseBar off and on"
  echo "         (or remove it with - and add ~/Applications/GamepadMouseBar.app again)."
else
  echo "Signature unchanged: the existing Accessibility grant stays valid."
fi
case "$NEW_DR" in
  *cdhash*)
    echo
    echo "Note: this copy is ad-hoc signed, so the NEXT update will change the signature again."
    echo "      Run scripts/setup-local-signing.sh once to get a stable signature."
    ;;
esac
if [[ "$NEEDS_GRANT" == "1" && "${GMB_OPEN_SETTINGS:-1}" != "0" ]]; then
  open "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility" 2>/dev/null || true
fi
