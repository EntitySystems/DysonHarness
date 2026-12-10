# Dyson Harness Remote (iOS)

SwiftUI twin of the Android app (`mobile/android`). Wire contract: [docs/remote/README.md](../../docs/remote/README.md). Screens: [LAYOUT.md](../LAYOUT.md). Features: [PARITY.md](../PARITY.md). Build docs: [docs/mobile/README.md](../../docs/mobile/README.md) § iOS.

Built in 7 parts: 397 (foundation: this skeleton, protocol, pinning, discovery, pairing, hub connection, hosts screens), 474 (work dirs, sessions, conversation, composer), 475 (Meta panel), 476 (message actions, file viewer, media), 477/478 (A2UI), 479 (share extension, settings, notifications, polish).

## Layout

```
project.yml          XcodeGen spec (the .xcodeproj is generated, git-ignored)
App/                 DysonRemote app target: entry point, Info.plist (URL scheme dysonremote), entitlements (App Group, Keychain group), privacy manifest, AppIcon/AccentColor, Sounds/meta_notify.caf
DysonShare/          Share Extension (S14): ShareViewController hosts DysonKit's ShareView
DysonKit/            framework with all logic and views (shared with the Part 7 share extension)
  Protocol/          DTOs, JSONValue, hub framing/messages, TXT, fingerprint, backoff, pairing state machine
  Net/               PinnedSessionDelegate, HttpClient, WebSocketChannel, HubClient
  Discovery/         NWBrowser host browser, manual probe, local-network status
  Storage/           TokenStore (Keychain, shared access group), KnownHostsStore (App Group UserDefaults), SettingsStore
  Background/        AttentionRules, AttentionNotifier, NotificationRouter (local notifications while the app runs)
  Pairing/ Hub/      PairingClient; RemoteRepository, ConnectionSupervisor
  Events/            AppEventBus + Topics (same topic names as Android)
  App/ Features/ UI/ environment, navigation, screens, theme, strings helper `L(key)`
  Resources/         Localizable.xcstrings (generated), DysonLogo
DysonKitTests/       Swift Testing unit tests; bundle has contract-fixtures/v1 and strings/v1 as folder references
DysonRemoteUITests/  XCUITest (app launched with -DysonFakeMode)
scripts/             ios-mac.ps1 (Windows driver), mac-build.sh (runs on the Mac), gen-xcstrings.py
```

Minimum iOS 18.0, iPhone only, Swift 6 language mode with complete strict concurrency, MainActor default isolation. No third-party dependencies.

Strings: `DysonKit/Resources/Localizable.xcstrings` is generated from `mobile/strings/v1/strings.json` (`python3 scripts/gen-xcstrings.py` after editing the shared file; `{N}` becomes `%N$@`, pass String arguments to `L(key, ...)`). `SharedStringsTests` fails when they drift.

## Build, test, install (from Windows)

The Mac mini (`ssh dyson-mac`, Xcode 27) builds everything. `ios-mac.ps1` tars `mobile/ios`, `mobile/contract-fixtures`, `mobile/strings` and `mobile/LAYOUT.md`, copies them to `~/dyson-ios/src` on the Mac and runs `mac-build.sh` there (DerivedData in `~/dyson-ios/dd`). Agents working in parallel each pass their own `-MacDir <folder under ~>` (tree, DerivedData and shots live there) and `-SimName <simulator>`; only one agent at a time may use the iPhone.

```powershell
powershell -File mobile/ios/scripts/ios-mac.ps1 -Action doctor                    # Xcode, simulators, iPhone, signing identities
powershell -File mobile/ios/scripts/ios-mac.ps1 -Action test                      # unit + UI tests, iOS 18.4 simulator
powershell -File mobile/ios/scripts/ios-mac.ps1 -Action test -SimOS 27.0         # newest simulator
powershell -File mobile/ios/scripts/ios-mac.ps1 -Action test -XcodebuildArgs '-only-testing:DysonKitTests'
powershell -File mobile/ios/scripts/ios-mac.ps1 -Action shot -ShotName ios-hosts -ShotOut E:\AIDev\DysonHarness\.dyson\screenshots
$pw = <path from WriteSecureDataToFile mac_ssh_password>
powershell -File mobile/ios/scripts/ios-mac.ps1 -Action install -PasswordFile $pw # signed build, install over the app, launch
```

- `-DysonFakeMode` runs the app against an in-process fake hub (`Hub/FakeHub.swift`). `-DysonFakeStart <screen>` opens a screen directly: `pairing`, `waiting`, `manual`, `about`, `workdirs` (S4), `sessions` (S5), or `meta` (the Meta root S6 with a markdown transcript, images and an open question). With `meta`, `-DysonFakePanel agents|plans|questions|plan` opens the S10 Meta panel on that tab (`plan` opens plan 14's sheet). Example: `-ShotArgs '-DysonFakeMode -DysonFakeStart meta'`.
- Simulator builds are ad-hoc signed (`CODE_SIGN_IDENTITY=-`), so the app-hosted unit tests keep the Keychain entitlement.
- `device` / `install` read the login keychain password from stdin (piped from the secret file; never on a command line), unlock the keychain and allow `codesign` to use the key over SSH, then build for `generic/platform=iOS` with automatic signing (`-allowProvisioningUpdates -allowProvisioningDeviceRegistration`, team `HCDTA26Z5A`). `install` runs `xcrun devicectl device install app` (over the existing app: data and Keychain items survive) and `devicectl device process launch --terminate-existing`.
- The iPhone must be **unlocked** for the install: a locked phone fails with CoreDeviceError 10003 ("The device is currently locked", "developer disk image could not be mounted").
- After a merge, [rules/rules_ios_restart.md](../../rules/rules_ios_restart.md) installs the build on the user's iPhone.
- CI: `.github/workflows/mobile-ios.yml` (PRs to master/release-preview and manual dispatch; `macos-26`, unit tests only).

## One-time setup (done 2026-12-09)

- `xcodegen` and `xcbeautify` installed with Homebrew (`-Action setup` installs them if missing).
- Xcode › Settings › Apple Accounts signed in with team "Multidimension" (`HCDTA26Z5A`); automatic signing created "Apple Development: Jayanta Chakrabarty (MA2YJ784VC)" and the "iOS Team Provisioning Profile: *" that includes the iPhone.
- First install on a phone: Settings › General › VPN & Device Management › trust the developer, if iOS asks.

## Validation log

| Date | Item | Result |
|---|---|---|
| 2026-12-09 | Mac | macOS 27.0.1, Xcode 27.0 (27A266a), simulators iOS 18.4–27.0 |
| 2026-12-09 | iPhone 11 (`00008030-000968191AF8C02E`) | iOS 26.5.2, Developer Mode on, paired over the cable |
| 2026-12-09 | Signed device build | succeeded (team HCDTA26Z5A) |
| 2026-12-10 | Tests (Part 1) | 125 pass on iOS 18.4 and 27.0 (110 DysonKit + 10 model + 7 UI). A 27.0 run once crashed two UI tests (signal term/kill, simulator flake); the rerun was green |
| 2026-12-10 | Install + launch on the iPhone | installed and launched (`-Action install -PasswordFile …`) |
| 2026-12-10 | Tests (Part 2, plan 474) | 220 pass on iOS 18.4 and 27.0 after two bug-review rounds (197 DysonKit + 23 UI: 7 hosts, 10 navigation, 6 conversation) |
| — | Part 2 install on the iPhone (S4–S7, S11) | deferred: phone locked overnight; the user runs the device checks |
| 2026-12-10 | Tests (Part 3, plan 475) | 284 pass on iOS 18.4 and 27.0 after the bug-review fixes (255 DysonKit + 29 UI: adds 6 Meta panel flow tests) |
| — | Part 3 install on the iPhone (S10, agent logs, tool log, comments) | deferred: phone locked overnight; the plan/chat Comment edit-menu path needs a manual check on the device |
| 2026-12-10 | Tests (Part 5, plan 477) | 452 pass on iOS 18.4 and 27.0 (403 DysonKit + 49 UI; 483 runs with parameters). Adds the A2UI guard tests `A2uiCatalogTests`, `A2uiBindingCasesTests` and `A2uiExamplesSmokeTests`, plus the surface, layout/overlay and text/inputs tests |
| — | Part 5 install on the iPhone (A2UI form surface, Tabs/Accordion vs Android) | deferred: phone locked overnight; the user runs the device checks |
| — | Live hub upgrade (401 / pin mismatch over `URLSessionWebSocketTask`), real Bonjour, local-network denied card | not run yet: needs a desktop with remote access on the iPhone's network |
| — | ATS without `NSAllowsLocalNetworking` (connect by raw IP on the iPhone) | not run yet: needs a paired desktop on the device; the key stays |
