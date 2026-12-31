#!/bin/bash
# Re-sign a GamepadMouseBar.app (for example an ad-hoc GitHub Actions build) in place with the
# stable local identity from scripts/setup-local-signing.sh, so it keeps the Accessibility grant.
#   scripts/resign-local.sh path/to/GamepadMouseBar.app
# install.sh does this automatically for the copy it installs; use this for a copy you run elsewhere.
# Same rules as build.sh (scripts/signing-lib.sh): GMB_SIGN_IDENTITY overrides; without a local
# identity it falls back to ad-hoc and says so.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
# shellcheck source=signing-lib.sh
source "$HERE/signing-lib.sh"

if [[ $# -ne 1 || ! -d "${1:-}" || "${1:-}" != *.app && "${1:-}" != *.app/ ]]; then
  echo "usage: $0 path/to/GamepadMouseBar.app" >&2
  exit 2
fi
APP="${1%/}"
if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "error: codesign needs macOS." >&2
  exit 1
fi
OLD_DR="$(gmb_read_dr "$APP")"
echo "==> $APP"
echo "    designated requirement before: ${OLD_DR:-<none>}"
# Finder info / resource forks from unzipping make --strict verification fail; drop all xattrs.
xattr -cr "$APP" 2>/dev/null || true
gmb_sign_app "$APP"
