#!/bin/bash
# Shared code-signing helpers for build.sh, install.sh, resign-local.sh and setup-local-signing.sh.
# Source it; it defines functions only (no side effects). The selection rules and the designated
# requirement string are mirrored in Sources/healthlogic.swift (SigningPolicy) and covered by
# scripts/test-signing.sh (shell) and Tests/macos/main.swift (Swift) with the same goldens.
#
# Identity selection (gmb_choose_identity):
#   GMB_SIGN_IDENTITY unset / ""  -> "GamepadMouseBar Local Signing" if it is a valid code signing
#                                    identity in the keychain, else ad-hoc (e.g. GitHub Actions CI)
#   GMB_SIGN_IDENTITY="-"         -> ad-hoc, always
#   GMB_SIGN_IDENTITY=<CN or SHA-1> -> that identity; an error if it is not valid (never a silent
#                                    ad-hoc fallback, which would quietly reset Accessibility)
# Stable designated requirement (no cdhash, so rebuilds keep the TCC grant):
#   designated => identifier "<bundle id>" and certificate leaf[subject.CN] = "<CN>"
# GMB_SIGN_PIN_CERT=1 additionally pins the certificate: ... and certificate leaf = H"<sha1>".

GMB_BUNDLE_ID="${GMB_BUNDLE_ID:-io.github.jackliu27.GamepadMouseBar}"
GMB_DEFAULT_SIGN_CN="GamepadMouseBar Local Signing"

# Overridable for tests: the command that prints `security find-identity -v -p codesigning`.
gmb_find_identities() {
  if [[ -n "${GMB_FIND_IDENTITY_OUTPUT_FILE:-}" ]]; then
    cat "$GMB_FIND_IDENTITY_OUTPUT_FILE"
    return 0
  fi
  command -v security >/dev/null 2>&1 || return 0
  security find-identity -v -p codesigning 2>/dev/null || true
}

# gmb_dr <bundle id> <common name> [sha1 to pin]
gmb_dr() {
  local dr="designated => identifier \"$1\" and certificate leaf[subject.CN] = \"$2\""
  if [[ -n "${3:-}" ]]; then dr="$dr and certificate leaf = H\"$3\""; fi
  printf '%s\n' "$dr"
}

# Valid identities as "HASH<TAB>NAME" lines (hash upper-cased), from find-identity output on stdin.
gmb_parse_identities() {
  sed -n -E 's/^[[:space:]]*[0-9]+\)[[:space:]]+([0-9A-Fa-f]{40})[[:space:]]+"(.*)"[[:space:]]*$/\1	\2/p' \
    | awk -F '\t' '{ printf "%s\t%s\n", toupper($1), $2 }'
}

# Prints one line: "stable<TAB>HASH<TAB>CN", "adhoc<TAB>-<TAB>reason" or "error<TAB>-<TAB>message".
# Always exits 0 (callers branch on the first field).
gmb_choose_identity() {
  local env="${GMB_SIGN_IDENTITY:-}"
  env="$(printf '%s' "$env" | sed -E 's/^[[:space:]]+//; s/[[:space:]]+$//')"
  if [[ "$env" == "-" ]]; then
    printf 'adhoc\t-\tGMB_SIGN_IDENTITY=- (forced ad-hoc)\n'
    return 0
  fi
  local ids
  ids="$(gmb_find_identities | gmb_parse_identities)"
  local hash name want_hash=""
  if [[ -z "$env" ]]; then
    while IFS=$'\t' read -r hash name; do
      [[ -z "$hash" ]] && continue
      if [[ "$name" == "$GMB_DEFAULT_SIGN_CN" ]]; then
        printf 'stable\t%s\t%s\n' "$hash" "$name"
        return 0
      fi
    done <<< "$ids"
    printf 'adhoc\t-\tno "%s" code signing identity in the keychain\n' "$GMB_DEFAULT_SIGN_CN"
    return 0
  fi
  want_hash="$(printf '%s' "$env" | tr '[:lower:]' '[:upper:]')"
  while IFS=$'\t' read -r hash name; do
    [[ -z "$hash" ]] && continue
    if [[ "$name" == "$env" || "$hash" == "$want_hash" ]]; then
      printf 'stable\t%s\t%s\n' "$hash" "$name"
      return 0
    fi
  done <<< "$ids"
  printf 'error\t-\tGMB_SIGN_IDENTITY="%s" is not a valid code signing identity (security find-identity -v -p codesigning)\n' "$env"
  return 0
}

# Designated requirement of a signed bundle, one line, "# " (implicit, ad-hoc) prefix removed.
# Empty if the bundle is unsigned / missing.
gmb_read_dr() {
  [[ -e "$1" ]] || return 0
  codesign -d -r- "$1" 2>&1 | sed -n -E 's/^#?[[:space:]]*(designated => .*)$/\1/p' | head -n 1
}

# gmb_sign_app <app> : signs per gmb_choose_identity, verifies strictly, logs the DR.
# Sets GMB_SIGN_MODE (stable|adhoc) and GMB_SIGN_CN. Returns non-zero on any failure.
gmb_sign_app() {
  local app="$1" choice mode ident cn dr actual
  choice="$(gmb_choose_identity)"
  IFS=$'\t' read -r mode ident cn <<< "$choice"
  GMB_SIGN_MODE="$mode"
  GMB_SIGN_CN=""
  case "$mode" in
    stable)
      GMB_SIGN_CN="$cn"
      if [[ "${GMB_SIGN_PIN_CERT:-0}" == "1" ]]; then
        dr="$(gmb_dr "$GMB_BUNDLE_ID" "$cn" "$ident")"
      else
        dr="$(gmb_dr "$GMB_BUNDLE_ID" "$cn")"
      fi
      echo "==> Signing with local identity \"$cn\" ($ident)"
      echo "    designated requirement: $dr"
      # --timestamp=none: no network round trip to Apple for a local certificate.
      codesign --force --sign "$ident" --timestamp=none --requirements "=$dr" "$app" || return 1
      ;;
    adhoc)
      echo "==> Ad-hoc signing ($cn)"
      echo "    note: ad-hoc builds get a new designated requirement (cdhash) on every build, so macOS"
      echo "    drops the Accessibility grant after each update. Run scripts/setup-local-signing.sh once"
      echo "    on the Mac that runs GamepadMouseBar to get a stable signature."
      codesign --force --sign - "$app" || return 1
      ;;
    *)
      echo "error: $cn" >&2
      return 1
      ;;
  esac
  codesign --verify --strict "$app" || { echo "error: codesign --verify --strict failed for $app" >&2; return 1; }
  actual="$(gmb_read_dr "$app")"
  echo "    signed; designated requirement now: ${actual:-<none>}"
  if [[ "$mode" == "stable" ]]; then
    # codesign may re-format the text; check the parts that matter.
    if [[ "$actual" != *"identifier \"$GMB_BUNDLE_ID\""* || "$actual" != *"leaf[subject.CN] = \"$cn\""* ]]; then
      echo "error: unexpected designated requirement after signing: $actual" >&2
      return 1
    fi
  fi
  return 0
}
