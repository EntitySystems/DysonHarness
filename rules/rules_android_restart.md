# Android restart (user devices)

After Android app changes are merged, install the debug build on the user's device(s) and relaunch the app so the user sees the change quickly. This is the Android counterpart of [rules_ui_restart.md](rules_ui_restart.md).

Package `co.entitysystems.dysonremote`, launcher activity `.MainActivity` (checked against `mobile/android/app/src/main/AndroidManifest.xml` and `MainActivity.kt`). The earlier id `com.entitysystems.dyson.remote` is a different app to Android: installing this build does not update it and carries no data over, so the user re-pairs and may uninstall the old one.

## When this applies

- A change to `mobile/android/**` has been merged into local `dev-bleeding-edge`. Run after the coordinator's merge, not after each worker.
- A direct Android build the user asks to see.
- The root Meta Agent dispatches it once per merge as an ops drone: `useWorktree` false, the latest Sonnet, `reasoningEffort` `medium`. Batch several back-to-back merges into one restart.

Skip for docs-only or non-Android changes.

## Steps (`mobile/android` of the registered checkout, after the merge)

1. Use JDK 17. Set `ANDROID_HOME=%LOCALAPPDATA%\Android\Sdk` (`$env:LOCALAPPDATA` in PowerShell) if it is unset; `adb` is in `$ANDROID_HOME\platform-tools`.
2. List targets with `adb devices`. Target every device the user uses: a physical phone or the user's own emulator. Exclude agent test emulators (started with `-read-only` or on an agent-chosen port, e.g. `emulator-5570`). If you cannot tell an emulator is the user's own (the serial does not show launch flags), skip it and say so. If no device is attached, report that and stop. Never start an emulator for this.
3. Install the debug build. Always pin the target with `ANDROID_SERIAL=<serial>`, once per device:

```powershell
.\gradlew.bat --no-daemon :app:installDebug
```

4. Relaunch on each device (clear old crash lines first so step 5 only sees new ones):

```powershell
adb -s <serial> logcat -c
adb -s <serial> shell am force-stop co.entitysystems.dysonremote
adb -s <serial> shell am start -n co.entitysystems.dysonremote/.MainActivity
```

5. Confirm: `adb -s <serial> shell dumpsys activity activities` shows `topResumedActivity` as `co.entitysystems.dysonremote/.MainActivity`, and `adb -s <serial> logcat -d` has no `FATAL EXCEPTION`. A locked or off screen can leave the activity not resumed; report that instead of unlocking.

## Keep the user's data

- Never `pm clear`, never uninstall, never reinstall in a way that wipes app data. Pairing and the token must survive.
- If the install fails because the signature differs from an installed release build (or with `INSTALL_FAILED_VERSION_DOWNGRADE`), stop and report it. Do not uninstall.

## Do not

- Pair, open sessions, send prompts or tap through the UI.
- Touch the desktop, TLS, auth or the installed `DysonHarness.exe`.

This rule only installs and relaunches. Agent testing still uses the isolated emulator and fake server only.

## Report

The commit restarted, each device serial and model, and whether the install and relaunch succeeded.
