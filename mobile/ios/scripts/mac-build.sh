#!/usr/bin/env bash
# Runs on the Mac mini (bash, not zsh). Usage: bash mac-build.sh <doctor|setup|test|device|install|shot> [extra xcodebuild args]
# Called by scripts/ios-mac.ps1 after it ships the tree to ~/dyson-ios/src. setup/device/install read the
# login keychain password from stdin (never from argv, never echoed).
#   test     simulator build + unit/UI tests, no signing. SIM_OS (default 18.4) / SIM_NAME (default: first iPhone on that OS).
#   shot     simulator build, launch with SHOT_ARGS (default -DysonFakeMode), screenshot to <work dir>/shots/$SHOT_NAME.png
#   device   signed Debug build for the iPhone (automatic signing, provisioning updates allowed)
#   install  device + install over the existing app (keeps data and Keychain) + launch
set -euo pipefail
export PATH=/opt/homebrew/bin:$PATH

ACTION=${1:-doctor}
shift || true
UDID=${DEVICE_UDID:-00008030-000968191AF8C02E}
TEAM=${DEVELOPMENT_TEAM:-HCDTA26Z5A}
BUNDLE_ID=co.entitysystems.dysonremote
# The work folder (ios-mac.ps1 -MacDir) is four levels above this script: <dir>/src/mobile/ios/scripts.
WORK=$(cd "$(dirname "$0")/../../../.." && pwd)
DD=$WORK/dd
KEYCHAIN=~/Library/Keychains/login.keychain-db
SIM_SIGNING="CODE_SIGN_IDENTITY=- CODE_SIGN_STYLE=Manual DEVELOPMENT_TEAM= PROVISIONING_PROFILE_SPECIFIER="

cd "$(dirname "$0")/.."

unlock_keychain() {
  local pw=""
  IFS= read -r pw || true
  if [[ -z "$pw" ]]; then
    echo "mac-build: no keychain password on stdin; signing may prompt or fail" >&2
    return 0
  fi
  security unlock-keychain -p "$pw" "$KEYCHAIN"
  # Lets codesign use the private keys without a GUI prompt over SSH.
  security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$pw" "$KEYCHAIN" >/dev/null 2>&1 || true
  pw=""
}

generate() {
  brew list xcodegen >/dev/null 2>&1 || brew install xcodegen
  xcodegen generate --quiet
}

pretty() {
  if command -v xcbeautify >/dev/null 2>&1; then xcbeautify --quieter; else cat; fi
}

sim_destination() {
  local os=${SIM_OS:-18.4}
  local name=${SIM_NAME:-}
  if [[ -z "$name" ]]; then
    name=$(xcrun simctl list devices available | awk -v os="-- iOS $os --" '
      $0 == os { inside = 1; next }
      /^--/ { inside = 0 }
      inside && /iPhone/ { sub(/^ +/, ""); sub(/ \(.*$/, ""); print; exit }')
  fi
  [[ -n "$name" ]] || { echo "mac-build: no iPhone simulator for iOS $os" >&2; exit 2; }
  echo "platform=iOS Simulator,OS=$os,name=$name"
}

# Generic destination: the build does not wait for the device's developer disk image (it only mounts while the
# iPhone is unlocked). The iPhone is already registered on the team; devicectl installs onto it by UDID.
device_build() {
  xcodebuild build -project DysonRemote.xcodeproj -scheme DysonRemote -configuration Debug \
    -destination "generic/platform=iOS" -derivedDataPath "$DD" \
    -allowProvisioningUpdates -allowProvisioningDeviceRegistration \
    DEVELOPMENT_TEAM="$TEAM" CODE_SIGN_STYLE=Automatic "$@" 2>&1 | pretty
}

case "$ACTION" in
  doctor)
    sw_vers
    xcodebuild -version
    xcrun simctl list runtimes available
    xcrun devicectl list devices || true
    xcrun devicectl device info details --device "$UDID" 2>/dev/null | grep -E "osVersionNumber|developerModeStatus|pairingState|marketingName" || true
    security find-identity -v -p codesigning || true
    ;;
  setup)
    unlock_keychain
    brew list xcodegen >/dev/null 2>&1 || brew install xcodegen
    brew list xcbeautify >/dev/null 2>&1 || brew install xcbeautify
    echo "mac-build: keychain unlocked, tools installed"
    ;;
  test)
    generate
    DEST=$(sim_destination)
    echo "mac-build: testing on $DEST"
    # Ad-hoc signing (no certificate) keeps the entitlements, so Keychain tests run in the app-hosted test bundle.
    xcodebuild test -project DysonRemote.xcodeproj -scheme DysonRemote -destination "$DEST" \
      -derivedDataPath "$DD" $SIM_SIGNING "$@" 2>&1 | pretty
    ;;
  shot)
    generate
    DEST=$(sim_destination)
    xcodebuild build -project DysonRemote.xcodeproj -scheme DysonRemote -destination "$DEST" \
      -derivedDataPath "$DD" $SIM_SIGNING 2>&1 | pretty
    SIM_ID=$(xcrun simctl list devices available | awk -v os="-- iOS ${SIM_OS:-18.4} --" -v name="${DEST##*name=}" '
      $0 == os { inside = 1; next }
      /^--/ { inside = 0 }
      inside && index($0, "    " name " (") == 1 { match($0, /[0-9A-F-]{36}/); print substr($0, RSTART, RLENGTH); exit }')
    xcrun simctl boot "$SIM_ID" 2>/dev/null || true
    xcrun simctl bootstatus "$SIM_ID" -b >/dev/null
    xcrun simctl install "$SIM_ID" "$DD/Build/Products/Debug-iphonesimulator/DysonRemote.app"
    # shellcheck disable=SC2086
    xcrun simctl launch --terminate-running-process "$SIM_ID" "$BUNDLE_ID" ${SHOT_ARGS:--DysonFakeMode}
    sleep "${SHOT_DELAY:-4}"
    mkdir -p "$WORK/shots"
    xcrun simctl io "$SIM_ID" screenshot "$WORK/shots/${SHOT_NAME:-shot}.png"
    ;;
  device)
    unlock_keychain
    generate
    device_build "$@"
    ;;
  install)
    unlock_keychain
    generate
    device_build "$@"
    xcrun devicectl device install app --device "$UDID" "$DD/Build/Products/Debug-iphoneos/DysonRemote.app"
    xcrun devicectl device process launch --device "$UDID" --terminate-existing "$BUNDLE_ID"
    ;;
  *)
    echo "usage: mac-build.sh <doctor|setup|test|shot|device|install> [xcodebuild args]" >&2
    exit 2
    ;;
esac
