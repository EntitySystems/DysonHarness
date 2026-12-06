# Mobile clients

Native remote-control apps for the Dyson desktop. They find a desktop on the LAN (mDNS `_dysonharness._tcp`, or manual `host:port`), pin its self-signed HTTPS certificate, pair with a 6-digit code approved on the desktop, then drive root sessions (Meta Agent first) over the SignalR hub `/hubs/remote`. v1 scope: work directories, sessions, live conversations, a prompt composer with Stop, and question cards.

- Android: Kotlin + Jetpack Compose, `mobile/android` (this page).
- iOS: SwiftUI, `mobile/ios` (parity twin; see [mobile/README.md](../../mobile/README.md)).

Contract and shared artifacts:

- Server contract (source of truth): [docs/remote/README.md](../remote/README.md)
- Screen layout spec (S-ids, navigation graph, copy keys): [mobile/LAYOUT.md](../../mobile/LAYOUT.md)
- Feature matrix (F-ids, per-platform status): [mobile/PARITY.md](../../mobile/PARITY.md)
- Parity rule: [rules/rules_mobile_parity.md](../../rules/rules_mobile_parity.md)
- Shared strings: `mobile/strings/v1/strings.json`; contract fixtures: `mobile/contract-fixtures/v1/`

## Android layout

```
mobile/android/
  settings.gradle.kts, build.gradle.kts, gradle.properties, version.properties
  gradle/libs.versions.toml     # version catalog (all dependency versions)
  gradle/wrapper/               # Gradle wrapper (checked in)
  app/                          # the only module
    build.gradle.kts
    proguard-rules.pro          # R8 keep rules (SignalR / Gson)
    src/main/                   # AndroidManifest.xml, res/, kotlin/com/entitysystems/dyson/remote/
    src/test/                   # JVM + Robolectric unit tests
    src/androidTest/            # Compose UI tests (emulator)
```

Package and application id: `com.entitysystems.dyson.remote`. `minSdk` 29, `targetSdk` 36 (do not raise before slice A10, Local Network Protection), `compileSdk` 37.1 (Compose 1.13 requires it). `versionName` comes from `mobile/android/version.properties`; `versionCode` from `GITHUB_RUN_NUMBER` (1 locally).

## Prerequisites

- JDK 17 (`JAVA_HOME` set).
- Android SDK (`ANDROID_HOME`, or `sdk.dir` in the gitignored `mobile/android/local.properties`) with platform 37.1. AGP downloads missing platforms into the SDK on the first build if the licenses are accepted; otherwise run `sdkmanager "platforms;android-37.1"`.
- No Gradle install needed: use the wrapper.

## Build, test, lint

Run from `mobile/android` (`gradlew.bat` on Windows):

```
./gradlew --no-daemon :app:lintDebug :app:testDebugUnitTest :app:assembleDebug :app:assembleRelease :app:assembleDebugAndroidTest
```

- `:app:testDebugUnitTest` runs JVM tests, including Robolectric Compose tests and `SharedStringsTest`, which fails when `mobile/strings/v1/strings.json` and `res/values/strings.xml` drift apart.
- `:app:assembleRelease` runs R8 (signed with the debug key; no store signing yet).
- Debug APK: `app/build/outputs/apk/debug/app-debug.apk`.
- CI: `.github/workflows/mobile-android.yml` (lint, unit tests, debug and release builds; a manual emulator job runs `:app:connectedDebugAndroidTest`).

After a merge into `dev-bleeding-edge`, install and relaunch the app on the user's devices as described in [rules/rules_android_restart.md](../../rules/rules_android_restart.md).

## Run on an emulator

1. Start an AVD (API 34 or newer) and run `./gradlew :app:installDebug`, then launch "Dyson Remote".
2. NSD does not cross the emulator NAT, so discovery finds nothing. Use **Enter address** and type `10.0.2.2` with port `47100` (the desktop on the host machine; turn on Settings > Remote access in Dyson first), then confirm the fingerprint against the one on the desktop.
3. Instrumented tests: `./gradlew :app:connectedDebugAndroidTest` with the emulator running.

## App event bus (Android)

`events/AppEventBus.kt` (owned by `AppContainer`) carries cross-component *changes*; current values stay in owners' `StateFlow`s. Rule: [rules/rules_android_event_bus.md](../../rules/rules_android_event_bus.md).

- API: `publish(topic, event)`, `subscribe(topic): Flow<T>`, `on<R>(topic)` (narrows to a subtype). Topics are typed `Topic<T>(name, buffer)` values built only by `object Topics`.
- Policy: one `MutableSharedFlow` per live topic, created on its first collector and removed after the last. Replay 0, bounded buffer, drop oldest. `publish` never blocks and is a no-op without a collector. Subscribe before the action whose events you need.
- Plain class, never an `object`: tests build their own `AppEventBus()` and inject it by constructor.

| Topic (builder) | Payload | Buffer | Published by | Subscribed by |
|---|---|---|---|---|
| `hub/{hostId}` (`Topics.hub(id)`) | `HubEvent`, every push of that host's connection | 256 | `HubConnectionManager.push` | none yet (app-wide observers, e.g. a notifier) |
| `session/{sessionId}` (`Topics.session(id)`) | `HubEvent` (`TurnUpserted`, `SessionStatus` of that session) | 64 | `HubConnectionManager.push` | `ConversationViewModel` (via `ConversationRoute`) |
| `meta/{sessionId}/agents` (`Topics.metaAgents(id)`) | `MetaAgentsEvent.Snapshot` (full agents tree of that Meta root) | 16 | `HubConnectionManager.push` (`MetaAgentsChanged`) | `MetaPanelViewModel` (via `ConversationRoute`) |
| `plans/{workDirectoryId}` (`Topics.plans(id)`) | `PlansEvent.Snapshot` (full plan list of that work directory) | 16 | `HubConnectionManager.push` (`PlansChanged`) | `MetaPanelViewModel` (via `ConversationRoute`) |
| `connection` (`Topics.Connection`) | `ConnectionEvent.HubConnection(hostId, state, epoch)`, only on change | 64 | `HubConnectionManager.setState` | none yet |
| `app` (`Topics.App`) | `AppVisibility(visible)` | 8 | `HubLifecycle` ON_START / ON_STOP | none yet |

Every new topic updates this table.

iOS (future app): `struct Topic<T>: Hashable { name, buffer }` plus an `enum Topics` with the same names; `AppEventBus` keeps `[String: [UUID: continuation]]` under one lock, `subscribe` returns one `AsyncStream` per subscriber with `.bufferingNewest(topic.buffer)` and removes it (and the topic key when last) in `onTermination`; `publish` yields to each continuation and drops the event when there are none. Current values live in `@Observable` models.

## FakeDysonServer (dev server)

Test-only fakes in `app/src/test`: `testing/FakeDysonServer.kt` (HTTPS with a pinned self-signed certificate, `/info`, pairing and `/me` endpoints) and `hub/FakeHubServer.kt` (SignalR JSON hub over WebSocket). There is no runnable `main()` dev server yet (open question Q10).

## Real-desktop smoke test

`hub/RealServerSmokeTest.kt` is skipped unless `DYSON_REAL_HOST`, `DYSON_REAL_PORT` and `DYSON_REAL_FP` are set, plus `DYSON_REAL_TOKEN` (bearer negotiate over pinned TLS), `DYSON_REAL_REVOKED_TOKEN` (negotiate `401` wipes the token) or `DYSON_REAL_TOKEN_OUT` (pairing helper that writes an approved token to that file). Tokens are never printed; keep the token file outside the repo and delete it afterwards.
