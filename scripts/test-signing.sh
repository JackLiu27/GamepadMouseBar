#!/bin/bash
# Optional tests for scripts/signing-lib.sh (identity selection + designated requirement). Pure
# bash with a mocked `security find-identity` output: runs anywhere, needs no keychain / codesign.
# The goldens match Tests/macos/main.swift (SigningPolicy in Sources/healthlogic.swift).
#   bash scripts/test-signing.sh
set -euo pipefail
cd "$(dirname "$0")/.."
# shellcheck source=signing-lib.sh
source scripts/signing-lib.sh

checks=0; failures=0
expect_eq() { # expect_eq <actual> <expected> <label>
  checks=$((checks + 1))
  if [[ "$1" != "$2" ]]; then
    failures=$((failures + 1))
    printf '  FAIL %s\n    expected: %s\n    actual:   %s\n' "$3" "$2" "$1"
  fi
}
TMP="$(mktemp -d "${TMPDIR:-/tmp}/gmb-signing-test.XXXXXX")"
trap 'rm -rf "$TMP"' EXIT
HASH_A="0123456789ABCDEF0123456789ABCDEF01234567"
HASH_B="89abcdef0123456789abcdef0123456789abcdef"
HASH_B_UP="89ABCDEF0123456789ABCDEF0123456789ABCDEF"
TAB=$'\t'

cat > "$TMP/none" <<OUT
     0 valid identities found
OUT
cat > "$TMP/local" <<OUT
  1) $HASH_B "Apple Development: Someone (TEAMID)"
  2) $HASH_A "GamepadMouseBar Local Signing"
     2 valid identities found
OUT
cat > "$TMP/dupe" <<OUT
  1) $HASH_A "GamepadMouseBar Local Signing"
  2) $HASH_B "GamepadMouseBar Local Signing"
     2 valid identities found
OUT
cat > "$TMP/other" <<OUT
  1) $HASH_B "My Own Cert"
     1 valid identities found
OUT

choose() { GMB_FIND_IDENTITY_OUTPUT_FILE="$TMP/$1" GMB_SIGN_IDENTITY="$2" gmb_choose_identity; }

# DR string
expect_eq "$(gmb_dr io.github.jackliu27.GamepadMouseBar "GamepadMouseBar Local Signing")" \
  'designated => identifier "io.github.jackliu27.GamepadMouseBar" and certificate leaf[subject.CN] = "GamepadMouseBar Local Signing"' "DR default CN"
expect_eq "$(gmb_dr io.github.jackliu27.GamepadMouseBar "My Own Cert")" \
  'designated => identifier "io.github.jackliu27.GamepadMouseBar" and certificate leaf[subject.CN] = "My Own Cert"' "DR custom CN"
expect_eq "$(gmb_dr com.example.x "CN" "$HASH_A")" \
  "designated => identifier \"com.example.x\" and certificate leaf[subject.CN] = \"CN\" and certificate leaf = H\"$HASH_A\"" "DR pinned"
expect_eq "$GMB_BUNDLE_ID" "io.github.jackliu27.GamepadMouseBar" "bundle id"

# parsing
expect_eq "$(gmb_parse_identities < "$TMP/local")" "$HASH_B_UP${TAB}Apple Development: Someone (TEAMID)
$HASH_A${TAB}GamepadMouseBar Local Signing" "parse two identities, hash upper-cased"
expect_eq "$(gmb_parse_identities < "$TMP/none")" "" "parse none"

# selection
expect_eq "$(choose none "")" "adhoc${TAB}-${TAB}no \"GamepadMouseBar Local Signing\" code signing identity in the keychain" "CI: no identity -> ad-hoc"
expect_eq "$(choose other "")" "adhoc${TAB}-${TAB}no \"GamepadMouseBar Local Signing\" code signing identity in the keychain" "other identities only -> ad-hoc"
expect_eq "$(choose local "")" "stable${TAB}$HASH_A${TAB}GamepadMouseBar Local Signing" "local identity -> stable, by hash"
expect_eq "$(choose dupe "")" "stable${TAB}$HASH_A${TAB}GamepadMouseBar Local Signing" "duplicate CN -> first one, by hash (never ambiguous)"
expect_eq "$(choose local "-")" "adhoc${TAB}-${TAB}GMB_SIGN_IDENTITY=- (forced ad-hoc)" "env - forces ad-hoc"
expect_eq "$(choose other "My Own Cert")" "stable${TAB}$HASH_B_UP${TAB}My Own Cert" "env CN override"
expect_eq "$(choose other "  My Own Cert ")" "stable${TAB}$HASH_B_UP${TAB}My Own Cert" "env CN override trimmed"
expect_eq "$(choose other "$HASH_B")" "stable${TAB}$HASH_B_UP${TAB}My Own Cert" "env hash override (lower case)"
expect_eq "$(choose none "My Own Cert")" "error${TAB}-${TAB}GMB_SIGN_IDENTITY=\"My Own Cert\" is not a valid code signing identity (security find-identity -v -p codesigning)" "env identity missing -> error, not ad-hoc"
expect_eq "$(GMB_FIND_IDENTITY_OUTPUT_FILE="$TMP/local" gmb_choose_identity)" "stable${TAB}$HASH_A${TAB}GamepadMouseBar Local Signing" "env unset"

echo "signing lib tests: $((checks - failures))/$checks checks passed"
[[ $failures -eq 0 ]]
