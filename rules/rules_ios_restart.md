# iOS restart (user iPhone)

After iOS app changes are merged, build the debug app on the Mac mini, install it over the existing app on the user's iPhone and relaunch it so the user sees the change. This is the iOS counterpart of [rules_android_restart.md](rules_android_restart.md).

Bundle id `co.entitysystems.dysonremote`, scheme `DysonRemote`, team `HCDTA26Z5A`, iPhone 11 UDID `00008030-000968191AF8C02E`, Mac `ssh dyson-mac`.

## When this applies

- A change to `mobile/ios/**` (or the shared `mobile/strings`, `mobile/contract-fixtures` it bundles) has been merged into local `dev-bleeding-edge`. Run after the coordinator's merge, not after each worker.
- A direct iOS build the user asks to see.
- The root Meta Agent dispatches it once per merge as an ops drone: `useWorktree` false, the latest Sonnet, `reasoningEffort` `medium`. Batch back-to-back merges into one restart.

Skip for docs-only or non-iOS changes.

## Steps (registered checkout, after the merge)

1. `WriteSecureDataToFile` key `mac_ssh_password` → path. Never print, cat or log it.
2. `powershell -File mobile/ios/scripts/ios-mac.ps1 -Action install -PasswordFile <path>`. It ships the tree, runs `xcodegen`, unlocks the login keychain from stdin, builds for `generic/platform=iOS` with `-allowProvisioningUpdates -allowProvisioningDeviceRegistration`, then `devicectl device install app` and `devicectl device process launch --terminate-existing`.
3. Confirm: the script exits 0 and prints the launched process. `The device is currently locked` (CoreDeviceError 10003, "developer disk image could not be mounted") means the iPhone is locked: ask the user to unlock it and run step 2 once more; do not retry in a loop. If the iPhone is not connected, report that.

## Keep the user's data

- Never uninstall, never erase the app container, never delete Keychain items. Install over the existing app only.
- A signing or provisioning failure (`errSecInternalComponent`, "requires a development team", an expired certificate) is reported with the exact message; do not create certificates, revoke anything or change the team.

## Do not

- Pair, open sessions, send prompts or tap through the UI.
- Touch the desktop, TLS, auth or the installed `DysonHarness.exe`.
- Use the Mac for anything else, change its settings, or push from it.

## Report

The commit installed, the device and iOS version, and whether build, install and launch succeeded.
