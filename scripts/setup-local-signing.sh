#!/bin/bash
# One-time setup: create (or verify) a trusted, self-signed code signing certificate in your login
# keychain so every GamepadMouseBar build gets the SAME designated requirement and macOS keeps the
# Accessibility grant across updates.
#
#   scripts/setup-local-signing.sh            create it if needed (idempotent), then verify
#   scripts/setup-local-signing.sh --verify   status only, changes nothing (exit 0 = usable)
#
# Name: "GamepadMouseBar Local Signing" (override with GMB_SIGN_IDENTITY="Your CN"; then export the
# same GMB_SIGN_IDENTITY for build.sh / install.sh). Keychain: login (override with GMB_KEYCHAIN).
#
# Run it once at the Mac with a keyboard / mouse: two steps need you.
#   1. Your login keychain password (typed here, never echoed or stored) lets codesign use the new
#      private key without a dialog (set-key-partition-list, limited to this key). You may skip it;
#      then the first build shows "codesign wants to use key ..." -> enter the password -> Always Allow.
#   2. Trusting the certificate for code signing opens a macOS authentication dialog (password or
#      Touch ID). Without a GUI session (SSH) do it in Keychain Access instead (printed below).
# The private key is generated in a private temporary directory, imported into the keychain and
# deleted; it is never printed and never written into the repository.
set -euo pipefail
cd "$(dirname "$0")/.."
# shellcheck source=signing-lib.sh
source scripts/signing-lib.sh

MODE="setup"
case "${1:-}" in
  "") ;;
  --verify|--status|--check) MODE="verify" ;;
  -h|--help) sed -n '2,22p' "$0"; exit 0 ;;
  *) echo "usage: $0 [--verify]" >&2; exit 2 ;;
esac

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "error: run this on the Mac that runs GamepadMouseBar." >&2
  exit 1
fi

CN="${GMB_SIGN_IDENTITY:-$GMB_DEFAULT_SIGN_CN}"
if [[ "$CN" == "-" || "$CN" =~ ^[0-9A-Fa-f]{40}$ ]]; then
  echo "error: GMB_SIGN_IDENTITY must be a certificate name (CN) for this script, not \"$CN\"." >&2
  exit 2
fi
KC="${GMB_KEYCHAIN:-$HOME/Library/Keychains/login.keychain-db}"
DAYS=3650
OPENSSL="/usr/bin/openssl"
[[ -x "$OPENSSL" ]] || OPENSSL="$(command -v openssl || true)"

valid_hash() {   # SHA-1 of a VALID (trusted) codesigning identity named $CN, or empty
  local hash name
  while IFS=$'\t' read -r hash name; do
    [[ -n "$hash" && "$name" == "$CN" ]] && { echo "$hash"; return 0; }
  done <<< "$(gmb_find_identities | gmb_parse_identities)"
  return 0
}
any_identity() { # an identity (cert + private key) named $CN exists, trusted or not
  security find-identity -p codesigning "$KC" 2>/dev/null | grep -F "\"$CN\"" >/dev/null
}
cert_hashes() {  # SHA-1 of every certificate with this CN in the keychain
  security find-certificate -a -c "$CN" -Z "$KC" 2>/dev/null | awk '/SHA-1 hash:/ { print $3 }'
}
expiry() {
  [[ -n "$OPENSSL" ]] || return 0
  security find-certificate -c "$CN" -p "$KC" 2>/dev/null | "$OPENSSL" x509 -noout -enddate 2>/dev/null | sed 's/^notAfter=//' || true
}
test_sign() {    # signs a throwaway copy of /usr/bin/true with the identity
  local hash="$1" d rc=0
  d="$(mktemp -d "${TMPDIR:-/tmp}/gmb-signtest.XXXXXX")"
  cp /usr/bin/true "$d/gmb-signtest"
  codesign --force --sign "$hash" --timestamp=none "$d/gmb-signtest" >/dev/null 2>"$d/err" || rc=$?
  if [[ $rc -eq 0 ]]; then codesign --verify --strict "$d/gmb-signtest" 2>>"$d/err" || rc=$?; fi
  [[ $rc -eq 0 ]] || sed 's/^/    codesign: /' "$d/err" >&2
  rm -rf "$d"
  return $rc
}
trust_instructions() {
  cat <<EOF
    To trust it by hand: open Keychain Access > login > My Certificates > "$CN" >
    Get Info > Trust > Code Signing: Always Trust, close the window and confirm with your password.
    Then run: $0 --verify
EOF
}
in_search_list() {
  security list-keychains -d user 2>/dev/null | grep -F "$(basename "$KC")" >/dev/null
}

report() {       # prints status; returns 0 if the identity is usable by codesign
  local hash
  hash="$(valid_hash)"
  echo "==> GamepadMouseBar local signing status"
  echo "    identity name:  $CN"
  echo "    keychain:       $KC"
  local certs
  certs="$(cert_hashes | tr '\n' ' ')"
  echo "    certificate(s): ${certs:-none}"
  if [[ -n "$certs" ]]; then echo "    expires:        $(expiry)"; fi
  in_search_list || echo "    warning: $KC is not in the user keychain search list; codesign will not find it"
  if [[ $(cert_hashes | wc -l) -gt 1 ]]; then
    echo "    warning: more than one certificate named \"$CN\". Builds use the first valid one; delete"
    echo "    the extras in Keychain Access so the choice never flips."
  fi
  if [[ -z "$hash" ]]; then
    if any_identity; then
      echo "    status:         certificate + key present but NOT trusted for code signing"
      trust_instructions
    else
      echo "    status:         no usable identity (run $0 without --verify to create it)"
    fi
    return 1
  fi
  echo "    valid identity: $hash"
  echo "    designated requirement for builds:"
  echo "      $(gmb_dr "$GMB_BUNDLE_ID" "$CN")"
  if test_sign "$hash"; then
    echo "    test signature: OK (codesign can use the key)"
  else
    echo "    test signature: FAILED. If a dialog asked for key access, choose Always Allow and retry;"
    echo "    or run: security set-key-partition-list -S apple-tool:,apple:,codesign: -s -l \"$CN\" \"$KC\""
    return 1
  fi
  if [[ "$CN" != "$GMB_DEFAULT_SIGN_CN" ]]; then
    echo "    note: custom name; export GMB_SIGN_IDENTITY=\"$CN\" for build.sh / install.sh / resign-local.sh"
  fi
  return 0
}

if [[ "$MODE" == "verify" ]]; then
  report
  exit $?
fi

# --- setup ---------------------------------------------------------------------------------------
if [[ -n "$(valid_hash)" ]]; then
  echo "==> \"$CN\" already exists and is trusted for code signing; nothing to create."
  report
  exit $?
fi

if ! any_identity; then
  if [[ -n "$(cert_hashes)" ]]; then
    echo "error: a certificate named \"$CN\" exists in $KC but without its private key." >&2
    echo "       Delete it in Keychain Access (login > Certificates) and run this script again." >&2
    exit 1
  fi
  [[ -n "$OPENSSL" ]] || { echo "error: openssl not found" >&2; exit 1; }
  echo "==> Creating self-signed code signing certificate \"$CN\" (valid $DAYS days)"
  umask 077
  WORK="$(mktemp -d "${TMPDIR:-/tmp}/gmb-signing.XXXXXX")"
  trap 'rm -rf "$WORK"' EXIT
  cat > "$WORK/openssl.cnf" <<EOF
[ req ]
distinguished_name = dn
prompt = no
x509_extensions = ext
[ dn ]
CN = $CN
[ ext ]
basicConstraints = critical,CA:false
keyUsage = critical,digitalSignature
extendedKeyUsage = critical,codeSigning
subjectKeyIdentifier = hash
EOF
  "$OPENSSL" req -x509 -new -newkey rsa:2048 -nodes -sha256 -days "$DAYS" \
    -config "$WORK/openssl.cnf" -keyout "$WORK/key.pem" -out "$WORK/cert.pem" >/dev/null 2>&1 \
    || { echo "error: openssl could not create the certificate" >&2; exit 1; }
  # Throwaway password for the temporary .p12 only (deleted with $WORK right after the import).
  GMB_P12_PASS="$("$OPENSSL" rand -hex 16)"
  export GMB_P12_PASS
  LEGACY=()
  # OpenSSL 3 (e.g. Homebrew) writes PKCS#12 that `security import` cannot read; LibreSSL is fine.
  if "$OPENSSL" version 2>/dev/null | grep -q '^OpenSSL 3'; then LEGACY=(-legacy); fi
  "$OPENSSL" pkcs12 -export ${LEGACY[@]+"${LEGACY[@]}"} -inkey "$WORK/key.pem" -in "$WORK/cert.pem" \
    -name "$CN" -out "$WORK/identity.p12" -passout env:GMB_P12_PASS \
    || { echo "error: openssl could not package the identity" >&2; exit 1; }
  rm -f "$WORK/key.pem"
  # -T: codesign (and security) may use the key without a per-use confirmation.
  security import "$WORK/identity.p12" -k "$KC" -f pkcs12 -P "$GMB_P12_PASS" \
    -T /usr/bin/codesign -T /usr/bin/security >/dev/null \
    || { echo "error: security import failed (is the login keychain unlocked?)" >&2; exit 1; }
  unset GMB_P12_PASS
  echo "    imported into $KC"

  # Step 1 (optional): partition list for this key only, so codesign never prompts.
  echo
  echo "==> Allow codesign to use the new key without a dialog"
  if [[ -t 0 ]]; then
    KCPW=""
    read -r -s -p "    Login keychain password (usually your Mac login password; Enter to skip): " KCPW || true
    echo
    if [[ -n "$KCPW" ]]; then
      if security set-key-partition-list -S apple-tool:,apple:,codesign: -s -l "$CN" -k "$KCPW" "$KC" >/dev/null 2>&1; then
        echo "    done"
      else
        echo "    could not update the key's partition list (wrong password, or the key has another"
        echo "    label). The first build may ask"
        echo "    \"codesign wants to use key ...\": enter the password and choose Always Allow."
      fi
    else
      echo "    skipped: the first build may ask \"codesign wants to use key ...\": choose Always Allow."
    fi
    KCPW=""
  else
    echo "    not a terminal: skipped. The first build may ask for key access: choose Always Allow."
  fi
else
  echo "==> \"$CN\" exists (certificate + key) but is not trusted for code signing yet"
  WORK="$(mktemp -d "${TMPDIR:-/tmp}/gmb-signing.XXXXXX")"
  trap 'rm -rf "$WORK"' EXIT
  security find-certificate -c "$CN" -p "$KC" > "$WORK/cert.pem"
fi

# Step 2: trust the certificate for code signing (user trust settings; macOS asks to authenticate).
echo
echo "==> Trusting \"$CN\" for code signing (macOS will ask for your password / Touch ID)"
if security add-trusted-cert -r trustRoot -p codeSign -k "$KC" "$WORK/cert.pem"; then
  echo "    trusted"
else
  echo "    could not set the trust automatically (no GUI session, or cancelled)."
  trust_instructions
fi

echo
if report; then
  cat <<EOF

==> Done. From now on:
    ./scripts/build.sh && ./scripts/install.sh            (build + install, signed with "$CN")
    ./scripts/install.sh /path/to/GamepadMouseBar.app      (install a CI build, re-signed locally)
    The first install with the new signature changes the designated requirement once: re-enable
    GamepadMouseBar in System Settings > Privacy & Security > Accessibility one last time.
    Later updates keep the grant.
EOF
  exit 0
fi
exit 1
