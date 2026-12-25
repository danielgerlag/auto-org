#!/usr/bin/env bash
# Sign, notarize and repack the macOS archives made by publish_binaries.sh.
set -euo pipefail

if [ "$#" -ne 1 ]; then
  echo "Usage: $0 <dir with *.tar.gz>" >&2
  exit 1
fi
: "${APPLE_CERTIFICATE_P12_BASE64:?}" "${APPLE_CERTIFICATE_PASSWORD:?}"
: "${APPLE_NOTARY_KEY_P8_BASE64:?}" "${APPLE_NOTARY_KEY_ID:?}" "${APPLE_NOTARY_ISSUER_ID:?}"

DIST="$(cd "$1" && pwd)"
ENTITLEMENTS="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/packaging/agents/signing/entitlements.plist"
WORK="$PWD/signing"
KEYCHAIN="$WORK/signing.keychain-db"
KEYCHAIN_PASSWORD="$(openssl rand -hex 24)"

umask 077
mkdir "$WORK"
# Deleting the keychain also takes it off the search list.
trap 'security delete-keychain "$KEYCHAIN" >/dev/null 2>&1 || true; rm -rf "$WORK"' EXIT
printf '%s' "$APPLE_CERTIFICATE_P12_BASE64" | base64 --decode > "$WORK/certificate.p12"
printf '%s' "$APPLE_NOTARY_KEY_P8_BASE64" | base64 --decode > "$WORK/notary.p8"
security create-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN"
security set-keychain-settings -lut 3600 "$KEYCHAIN"
security unlock-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN"
security import "$WORK/certificate.p12" -k "$KEYCHAIN" -P "$APPLE_CERTIFICATE_PASSWORD" -T /usr/bin/codesign
security set-key-partition-list -S apple-tool:,apple: -s -k "$KEYCHAIN_PASSWORD" "$KEYCHAIN" >/dev/null
# codesign needs the keychain on the search list to reach the private key.
KEYCHAINS=("$KEYCHAIN")
while read -r existing; do KEYCHAINS+=("$existing"); done < <(security list-keychains -d user | tr -d '"')
security list-keychains -d user -s "${KEYCHAINS[@]}"
IDENTITY="$(security find-identity -v -p codesigning "$KEYCHAIN" | awk '/Developer ID Application/ { print $2; exit }')"
if [ -z "$IDENTITY" ]; then
  echo "error: APPLE_CERTIFICATE_P12_BASE64 holds no Developer ID Application identity" >&2
  exit 1
fi

umask 022
mkdir "$WORK/signed"
for archive in "$DIST"/*.tar.gz; do
  name="$(basename "$archive" .tar.gz)"
  mkdir "$WORK/signed/$name"
  tar -xzf "$archive" -C "$WORK/signed/$name"
  for binary in "$WORK/signed/$name"/*; do
    codesign --force --sign "$IDENTITY" --keychain "$KEYCHAIN" --timestamp --options runtime \
      --identifier "io.auto-org.$(basename "$binary")" --entitlements "$ENTITLEMENTS" "$binary"
    codesign --verify --strict --verbose=2 "$binary"
  done
done

ditto -c -k "$WORK/signed" "$WORK/notarize.zip"
NOTARY=(--key "$WORK/notary.p8" --key-id "$APPLE_NOTARY_KEY_ID" --issuer "$APPLE_NOTARY_ISSUER_ID")
RESULT="$(xcrun notarytool submit "$WORK/notarize.zip" "${NOTARY[@]}" --wait --timeout 30m --output-format json)"
echo "$RESULT"
# notarytool can exit with 0 for a rejected submission.
if [ "$(python3 -c 'import json, sys; print(json.loads(sys.argv[1])["status"])' "$RESULT")" != "Accepted" ]; then
  xcrun notarytool log "$(python3 -c 'import json, sys; print(json.loads(sys.argv[1])["id"])' "$RESULT")" "${NOTARY[@]}" >&2
  exit 1
fi

for folder in "$WORK"/signed/*; do
  name="$(basename "$folder")"
  binary="$(basename "$folder"/*)"
  # A bare executable cannot be stapled; Gatekeeper looks the ticket up online.
  codesign --verify -R="notarized" --check-notarization "$folder/$binary"
  case "$name-$(uname -m)" in
    *-osx-arm64-arm64 | *-osx-x64-x86_64) "$folder/$binary" --version ;;
  esac
  tar -C "$folder" -czf "$DIST/$name.tar.gz" "$binary"
done
