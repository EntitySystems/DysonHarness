# Mobile clients

Native remote-control apps for the Dyson desktop. They find a desktop on the LAN (mDNS `_dysonharness._tcp`, or manual `host:port`), pin its self-signed HTTPS certificate, pair with a 6-digit code approved on the desktop, then drive root sessions (Meta Agent first) over the SignalR hub `/hubs/remote`. v1 scope: work directories, sessions, live conversations, a prompt composer with Stop, and question cards.

- Android: Kotlin + Jetpack Compose, `mobile/android` (this page).
- iOS: SwiftUI, `mobile/ios` (parity twin; see [mobile/README.md](../../mobile/README.md)).

Meta chat: the server projects a root Meta transcript like the desktop (C26), so both apps show only user messages, comments injected during a turn (`TurnDto.comments`, one user bubble each) and the agent's posted messages and question cards. Harness prompts (subagent reports, parent events, pipeline batches, resume prompts) never reach the apps. Bubbles can be commented: select text in one bubble → Comment → pending sheet → one message that names each bubble's turn id (F40).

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
    src/main/                   # AndroidManifest.xml, res/, kotlin/co/entitysystems/dysonremote/
    src/test/                   # JVM + Robolectric unit tests
    src/androidTest/            # Compose UI tests (emulator)
```

Hub transport seam (`app/src/main/kotlin/co/entitysystems/dysonremote/hub/`): `HubTransport.kt` holds the `HubTransport` interface (one connection attempt: `start()`, `invoke()`, `closed`, `stop()`), `StartOutcome` and the `HubTransportFactory` typealias; `SignalRTransport.kt` is the SignalR wire (pinned TLS, bearer, push decoding). `HubConnectionManager` keeps the policy (reconnect, backoff, quick-close, block, held/foreground, push routing to `AppEventBus`) and takes the factory as its last constructor parameter `transportFactory`. Tests: `HubConnectionManagerPolicyTest` runs the manager over the scripted `FakeHubTransport` (no sockets); `HubConnectionManagerTest` stays the real SignalR integration proof. No new bus topics. A relay or mTLS transport would be another `HubTransport`.

Package and application id: `co.entitysystems.dysonremote` (launcher label "Dyson Harness Remote"; no `applicationIdSuffix`, debug and release share the id; the iOS bundle ID is the same, see [PARITY.md](../../mobile/PARITY.md)). It replaced `com.entitysystems.dyson.remote`, which is a different app to Android: reinstalling does not carry data over, so re-pair each desktop and uninstall the old app. `minSdk` 29, `targetSdk` 36 (do not raise before slice A10, Local Network Protection), `compileSdk` 37.1 (Compose 1.13 requires it). `versionName` comes from `mobile/android/version.properties`; `versionCode` from `GITHUB_RUN_NUMBER` (1 locally).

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

1. Start an AVD (API 34 or newer) and run `./gradlew :app:installDebug`, then launch "Dyson Harness Remote".
2. NSD does not cross the emulator NAT, so discovery finds nothing. Use **Enter address** and type `10.0.2.2` with port `47100` (the desktop on the host machine; turn on Settings > Remote access in Dyson first), then confirm the fingerprint against the one on the desktop.
3. Instrumented tests: `./gradlew :app:connectedDebugAndroidTest` with the emulator running.

## iOS

`mobile/ios` (SwiftUI, iOS 18.0+, iPhone only, Swift 6 strict concurrency, no third-party dependencies). Layout, recipe and validation log: [mobile/ios/README.md](../../mobile/ios/README.md). It is built in 7 parts: 397 (foundation: XcodeGen project, Mac build/install scripts, CI, protocol and all DTOs, pinning, discovery, pairing, Keychain, hub connection, S0–S3, S8, S9 and a placeholder S4), then 474–479.

- Prerequisites: the Mac mini build host (`ssh dyson-mac`, Xcode 27, Homebrew `xcodegen` + `xcbeautify`). Nothing iOS-specific is needed on Windows: `mobile/ios/scripts/ios-mac.ps1` ships the tree over scp and runs the build on the Mac.
- Project: XcodeGen `mobile/ios/project.yml`; the `.xcodeproj` is generated on the Mac and git-ignored. Targets `DysonRemote` (app), `DysonKit` (framework), `DysonKitTests` (Swift Testing, hosted in the app), `DysonRemoteUITests` (XCUITest with `-DysonFakeMode`).
- Test: `powershell -File mobile/ios/scripts/ios-mac.ps1 -Action test` (iOS 18.4 simulator; `-SimOS 27.0` for the newest). `FixtureDecodeTests` decodes every non-A2UI fixture in `mobile/contract-fixtures/v1`; `SharedStringsTests` checks `Localizable.xcstrings` (generated by `scripts/gen-xcstrings.py`) against `strings.json`.
- Device: `-Action install -PasswordFile <WriteSecureDataToFile mac_ssh_password>`; keep the iPhone unlocked. After a merge: [rules/rules_ios_restart.md](../../rules/rules_ios_restart.md).
- CI: `.github/workflows/mobile-ios.yml`, PRs to `master` / `release-preview` and manual dispatch only (macOS minutes), unit tests on the `macos-26` image's newest iPhone simulator.
- Transport seam (matches Android's `HubTransport`): `WebSocketChannel` (`DysonKit/Net/WebSocketChannel.swift`) is the wire; `HubClient` frames SignalR over any channel, and `ConnectionSupervisor` gets its channel from the injected `ChannelFactory`. `FakeHubServer` in the tests is a second implementation. No iOS code changed for the seam.
- Discovery and the Local Network prompt only work on a physical iPhone (the simulator has no Bonjour and does not enforce the permission).
- Parallel agents on the Mac: `-MacDir <folder under ~>` and `-SimName <simulator>` keep their trees, DerivedData and simulators apart.

### Connection, notifications, settings (iOS, plan 479)

- **No background connection** (user decision 2026-12-09): iOS cannot keep the hub alive in the background and there is no push relay or APNs server, so the hub closes cleanly on scene background (no `beginBackgroundTask`, no `UIBackgroundModes`, no `BGAppRefreshTask`) and reconnects and resyncs on foreground. F35 / F36 are `n/a`; S12 shows only the notification rows.
- **Notifications (F37, F41)**: `AttentionNotifier` is a bus subscriber (`app`, `connection`, `hub/{hostId}`) that feeds `AttentionRules.decide` (a port of Android's) and posts local notifications with `meta_notify.caf` while the app runs and you are not on that conversation. While the host says `DesktopActive(true)` (C46, F63: a Dyson window on that PC is focused) the notification still posts but `content.sound` stays nil (silent). The push is a `HubEvent.desktopActive` case on `hub/{hostId}` that `AttentionRules` ignores; the flag resets to false on disconnect, connection loss or host change. `NotificationRouter` (the `UNUserNotificationCenter` delegate) shows them in the foreground and publishes a tap as `NotificationEvent.opened` on `notifications`; `AppRootView` resets the stack to that conversation. Permission is asked once after the first connect (S4.d card first, since iOS has no rationale signal); S12.c1 is the way back.
- **Settings (F34, F60)**: `SettingsSheet` (S12) from the S1 overflow or the S11 header cog; rows apply immediately (`SettingsStore`, UserDefaults).
- **Edge drawer (F54)**: `EdgeDrawerGesture`, a simultaneous pan that opens S11 from the 32 x 200 pt leading band of the Meta root only; the Meta root is the stack root, so no interactive pop competes; other screens keep the system back swipe.

### Share to Dyson (F47, iOS)

- Target `DysonShare` (Share Extension, `com.apple.share-services`, bundle `co.entitysystems.dysonremote.share`) embedded in the app and linking `DysonKit` (`APPLICATION_EXTENSION_API_ONLY`). It reads the known hosts from the App Group `group.co.entitysystems.dysonremote` (the app migrates the list from `UserDefaults.standard` once) and the token and pin from the shared Keychain access group, so nothing is copied.
- Files are copied into the extension's temp folder at once and streamed (`URLSession.upload(for:fromFile:)`) through the pinned client to `POST /api/remote/uploads` (C33), then `OpenMetaSession` + `SendPromptWithUploads` (`SendPrompt` for text only). The extension never loads a file into memory (its limit is about 120 MB).
- A share extension cannot open its app (`extensionContext.open` is not available to it; the responder-chain workaround is an App Review risk), so after a send it shows "Sent" with the hint "Open Dyson Remote to follow the reply." and **Done**; not paired shows "Open Dyson Remote and pair a desktop first." and **Done**.
- The app keeps its URL scheme `dysonremote://open?host=&wd=&session=[&meta=1]` and routes it like a notification tap (`meta=1` opens a Meta root as the stack root).

## App event bus (Android)

`events/AppEventBus.kt` (owned by `AppContainer`) carries cross-component *changes*; current values stay in owners' `StateFlow`s. Rule: [rules/rules_android_event_bus.md](../../rules/rules_android_event_bus.md).

- API: `publish(topic, event)`, `subscribe(topic): Flow<T>`, `on<R>(topic)` (narrows to a subtype). Topics are typed `Topic<T>(name, buffer)` values built only by `object Topics`.
- Policy: one `MutableSharedFlow` per live topic, created on its first collector and removed after the last. Replay 0, bounded buffer, drop oldest. `publish` never blocks and is a no-op without a collector. Subscribe before the action whose events you need.
- Plain class, never an `object`: tests build their own `AppEventBus()` and inject it by constructor.

| Topic (builder) | Payload | Buffer | Published by | Subscribed by |
|---|---|---|---|---|
| `hub/{hostId}` (`Topics.hub(id)`) | `HubEvent`, every push of that host's connection | 256 | `HubConnectionManager.push` | `AttentionNotifier` (the active host's topic, via `flatMapLatest` on the connection host id) |
| `session/{sessionId}` (`Topics.session(id)`) | `HubEvent` (`TurnUpserted`, `SessionStatus` of that session) | 256 | `HubConnectionManager.push` | `ConversationViewModel` (via `ConversationRoute`) |
| `meta/{sessionId}/agents` (`Topics.metaAgents(id)`) | `MetaAgentsEvent`: `Snapshot` (full agents tree of that Meta root), `Started` (a direct-child drone the client saw appear, S6.d7) | 16 | `HubConnectionManager.push` (`Snapshot`, from `MetaAgentsChanged`); `MetaPanelViewModel` (`Started`) | `MetaPanelViewModel` (`Snapshot`); `ConversationViewModel` (`Started`), both via `ConversationRoute` |
| `hub/{hostId}/desktop-active` (`Topics.desktopActive(id)`) | `Boolean` (C46 `DesktopActive`: a Dyson window on that PC is focused; sent on connect and on each change) | 8 | `SignalRTransport` `onDesktopActive` (wired by `HubConnectionManager`'s transport factory) | `AttentionNotifier` (silent channel while true; resets to false on any non-Connected state or host change) |
| `meta/{sessionId}/hud` (`Topics.metaHud(id)`) | `HubEvent.MetaHudChanged(sessionId, hud?)` (C45: the Meta root's full HUD; null = cleared) | 16 | `HubConnectionManager.push` (`MetaHudChanged`) | `ConversationViewModel` (`hud` StateFlow, loaded with `GetMetaHud` on every (re)connect; via `ConversationRoute`; drawn by `MetaHudDrawer`, S6.l) |
| `plans/{workDirectoryId}` (`Topics.plans(id)`) | `PlansEvent.Snapshot` (full plan list of that work directory) | 16 | `HubConnectionManager.push` (`PlansChanged`) | `MetaPanelViewModel` (via `ConversationRoute`) |
| `connection` (`Topics.Connection`) | `ConnectionEvent`: `HubConnection(hostId, state, epoch)` (only on change; backoff countdowns change every second), `SourceChanged(sourceId, SourceState)` (coarse, only on change), `UserDisconnect(hostId, reason)` (S1 = `Hosts`, notification Disconnect = `Notification`) | 64 | `HubConnectionManager.setState`; `DesktopConnectionSource` (`SourceChanged`); `AppNav` `HostsRoute`, `ConnectionService` `ACTION_DISCONNECT` (`UserDisconnect`) | `DesktopConnectionSource` (`HubConnection`, `UserDisconnect`); `ConnectionKeeper` (`SourceChanged`, `UserDisconnect`); `AttentionNotifier` (`HubConnection`: host id, and `Connected` as the baseline reset) |
| `app` (`Topics.App`) | `AppVisibility(visible)` | 8 | `HubLifecycle` ON_START / ON_STOP | `ConnectionKeeper`, `AttentionNotifier` |
| `keeper` (`Topics.Keeper`) | `KeeperChanged(state, hostName)` (Off, Held, Waiting, Probing) | 8 | `ConnectionKeeper` | none yet (the service reads `keeper.model`) |
| `notifications` (`Topics.Notifications`) | `NotificationEvent.Opened(hostId, workDirId?, sessionId?)` (an attention notification was tapped) | 8 | `MainActivity` (`onCreate` / `onNewIntent` with the notification extras; also used by Share to Dyson, F47, which starts `MainActivity` with the same extras after a send) | `AppNav` (resets the stack to that conversation) |

Every new topic updates this table.

iOS (`mobile/ios/DysonKit/Events`): `struct Topic<T>: Hashable { name, buffer }` plus an `enum Topics` with the same names; `AppEventBus` keeps `[String: [UUID: continuation]]` under one lock, `subscribe` returns one `AsyncStream` per subscriber with `.bufferingNewest(topic.buffer)` and removes it (and the topic key when last) in `onTermination`; `publish` yields to each continuation and drops the event when there are none. Current values live in `@Observable` models.

## Tool log (F43, Android)

Classic sessions (not the Meta root; S10 agent logs included) show the live tool-call log (LAYOUT S6.d9, contract C27):
- The feed is built once by the pure `feedEntries(...)` (`conversation/ConversationScreen.kt`) into `FeedEntry` items (turn head, interim text, call row, log header, turn tail, chip, pending). The `LazyColumn` and the follow logic (`feedKeys()`, `expectedItems`) both consume that list, so the item count and last key cannot drift. A Meta root still gets one item per turn. A new per-turn kind (for example an A2UI surface) adds a `FeedEntry` subtype rather than a second splitting scheme.
- Rows live in `conversation/ToolLog.kt`. Expansion state (`expandedCalls`, `expandedTurnLogs`) and the loaded details (`toolDetails`) are UI state in the `ConversationViewModel` `StateFlow`; `GetToolCall` is an invocation fetched on first expand and again when the call's status changes.
- No new bus topic: `TurnUpserted` already reaches the ViewModel through `Topics.session(id)`. The topic table above is unchanged.
- Copy uses the platform clipboard (`LocalClipboard` + `ClipData`), the app's first clipboard use, with `ClipDescription.EXTRA_IS_SENSITIVE` set so Android 13+ hides the preview.

## Message actions and file viewer (F44–F46, Android)

Plan 464; contract C28–C32 in [docs/remote/README.md](../remote/README.md#c28-c32-message-actions-and-file-viewer); LAYOUT S6.d10 and S13.

- **Action row (S6.d10).** A Meta turn's `actions` render as a `FeedEntry.Actions` item (key `x-<turnId>`) after the turn's own entries, built by the same `feedEntries(...)`. `files/FuncRouter.kt` parses the five phone built-ins (`open_plan:`, `open_scratch:`, `open_file:`, `open_folder:`, `open_url:`) with the desktop's lexical rules. A button runs on the phone only when `runsOn == "phone"` **and** the router accepts the func; everything else (custom funcs, unknown `runsOn`) renders as a disabled `PcOnlyButton` with the PC icon ("Runs on PC only" toast and content description). No PC-only func is ever invoked from the phone.
- **Routing (`nav/AppNav.kt`, `ConversationRoute`).** `open_plan` opens the S10 panel's plan sheet (`MetaPanelViewModel.openPlanById`), `open_url` an `ACTION_VIEW` intent, the rest go to `files/FilesViewModel.open(route)`; `FilesHost` renders the viewer (S13), directory sheet (S13.dir) and scratch sheet (S13.scratch).
- **Images.** `GetWorkFile` returns a short-lived `mediaToken`; `files/WorkImageCache.kt` fetches `GET /api/remote/media/{token}` through the pinned client (`HttpClients.forHost`), which the desktop recompresses on every request (long edge ≤ 1080, no desktop cache). The phone keeps a 64 MiB LRU in `cacheDir/work-images` keyed by host, work directory, path and `etag`, plus a small in-memory bitmap cache. `HostStore(onCredentialsLost = …)` wipes it on Forget, revoke and 401 (all end in `clearToken`). Zoom reuses the `ChatImages.kt` viewer (`ZoomableImageContent`).
- **Audio and video.** Streamed, seekable, no transcoding and no media3: `files/RangeDataSource.kt` is a `MediaDataSource` reading HTTP Range windows over the same pinned client (a 404 refreshes the token once via `GetWorkFile`; 1 MiB windows in an 8-window ring, and after each window the next 4 are prefetched on two background threads so playback no longer waits on one blocking round trip per window; the server was not the bottleneck: ~320 MB/s full download and ~150 MB/s serial 1 MiB Range requests on loopback); `files/MediaPlayerView.kt` drives `MediaPlayer` (video on a `SurfaceView`, paused on ON_STOP, released on dispose). `files/MediaSupport.kt` allow-lists formats and probes with `MediaExtractor`; anything else, or a runtime player error, shows the "Can't play on phone" info card. The debug HTTP log redacts `/api/remote/media/<token>`.
- No new bus topic: everything is invocation-driven, owned by `FilesViewModel` `StateFlow`. The topic table above is unchanged.
- iOS: plan 476 (iOS Part 4); PARITY F44–F46 and the C28–C32 spec bind it.

## Share to Dyson (F47, Android)

Plan 465, LAYOUT S14, contract C33. Classes live in `share/`.
- `ShareActivity` is exported with `SEND` / `SEND_MULTIPLE` filters for `*/*` (text included), `excludeFromRecents`. No new permission: shared content URIs carry a temporary read grant.
- `ShareIntentReader` (pure) reads `EXTRA_TEXT` (with `EXTRA_SUBJECT` on its own line first), `EXTRA_STREAM` and `clipData` URIs (de-duplicated). Each file is copied right away into `cacheDir/share/` because the grant can end; only `content://` URIs are accepted; the copies are deleted when the share screen's ViewModel is cleared, and on app start (`DysonApp`).
- `ShareViewModel` holds the state (not paired, picking, uploading, error, done) behind small `ShareHub` / `ShareUpload` seams for tests. Picking a host reuses `HubConnectionManager.setEndpoint`, like the app's host switch (foreground is already handled process-wide by `HubLifecycle`). `ShareUploader` posts each file to `/api/remote/uploads` through the pinned `HttpClients.forHost` client with the bearer token, then `RemoteHub.sendPromptWithUploads` sends the prompt to the work directory's Meta root (`openMetaSession`).
- After a send it starts `MainActivity` with the notification extras (`hostId`, `workDirId`, `sessionId`), so the existing `NotificationEvent.Opened` path opens the conversation. No new bus topic.
- Limits are checked on the phone before Send (8 files, 25 MB each); the PC compresses images, the phone does not.
- Device checks (after install, keep data): share 1 photo from Gallery (the Meta chat opens and shows the image, a thumbnail with desktop storage, else the count chip); share 3 PDFs from Files (the turn lists `.dyson/composer-uploads/…` and the files exist on the PC); share a URL from Chrome (text prefilled, edited send arrives); a file over 25 MB (marked, Send disabled); desktop offline (error with Retry, text kept); 2 paired hosts (picker switches host).

## A2UI surfaces (F48–F52, Android)

Plan 462; contract C34–C37 in [docs/remote/README.md](../remote/README.md); LAYOUT S6.k–S6.k4; per-component status in the `## A2UI component matrix` of [mobile/PARITY.md](../../mobile/PARITY.md); rule [rules/rules_a2ui_mobile_parity.md](../../rules/rules_a2ui_mobile_parity.md).

- **Package `remote/a2ui/`.** `A2uiSurface` (host, parser, local data model reset on a new `surfaceId`/`revision`), `A2uiNode` (prop readers, `@path` bindings, templates, checks, actions), `A2uiContext` (hooks from the app), `A2uiRegistry` (one renderer per catalog component; `A2uiRegistryTest` asserts it equals `a2ui-catalog.json`). Group files: `A2uiLayout`, `A2uiText`, `A2uiOverlay`, `A2uiInputs`, `A2uiData`, `A2uiTables`, `A2uiCharts` (+ `ChartGeometry`, checked against `a2ui-chart-cases.json`), `A2uiMedia`, `A2uiDyson`. Bindings and formats are checked against `a2ui-binding-cases.json`; every entry of `a2ui-component-examples.json` must render.
- **Feed.** A Meta turn with `a2ui` adds a `FeedEntry.Surface` (key `k-<turnId>`) from the same `feedEntries(...)`; no second split. A turn with `questionEmbedded` hides its own question card because the surface draws it in a `QuestionSlot`. Since plan 488 (C34c) every chat question card is an A2UI surface on both apps: the bound form or the server-derived `dyson_question_<N>` card, answered through `SubmitA2uiAction`; the native question card lives only in the Meta panel Questions tab, and a question turn without `a2ui` (old server) shows a one-line "Answer this question in Questions" note.
- **Actions.** A question-bound Button/Pressable sends `SubmitA2uiAction` with the local model (`ConversationViewModel.onA2uiAction`); "already answered" refetches the turn; an old desktop without the method shows "feature unavailable". Funcs go through `files/FuncRouter` like the message action row; PC-only funcs stay disabled.
- **Media.** Work-directory images, audio and video reuse the plan 464 path (`A2uiAppMediaHooks` → `WorkImageCache`, `MediaPlayerView`) with the server-issued `@media` token; remote URLs are never loaded. No 3D viewer: `Model3D` is an info card.
- No new bus topic and no new dependency. iOS: plans 477/478 (iOS Parts 5–6); PARITY F48–F52 and the matrix bind them.

## Meta panel Questions tab (F53, Android)

Contract C38 (`ListPendingQuestions`) in [docs/remote/README.md](../remote/README.md#meta-panel-additive); LAYOUT S10.g. A third tab after Plans lists the Meta root's open question cards.

- `MetaPanelViewModel` lists them with `ListPendingQuestions` on every (re)connect (next to agents and plans) and keeps them live from the session's `TurnUpserted` pushes (`Topics.session(id)`, passed as `sessionEvents`). A list result older than a push is dropped, like the other tabs. A turn with `questionEmbedded` triggers a re-list because its wire form has no `question`; a burst of them runs one coalesced re-list loop (the call in flight plus one more pass), never one per push, so list calls cannot pile up ahead of `AnswerQuestion` (iOS `MetaPanelModel.scheduleRelist`, Android `MetaPanelViewModel.scheduleRelist`).
- Collapsed rows show a 2-line message preview. An expanded row shows the full message (whatever length the server sends; C38 `message`) with the chat markdown renderer, selectable, above the existing `QuestionCard` (S7); the answer goes through `AnswerQuestion` (`MetaPanelHub.answerQuestion`) and the row is removed on success or "already answered". "Show in chat" sets `scrollToTurn`; `ConversationScreen` scrolls once and calls `onScrolledToTurn`.
- No new bus topic and no new dependency. An old server without C38 shows an empty tab. iOS: plan 475 (iOS Part 3); PARITY F53 binds it.
- iOS: Submit drops the S7.d custom-answer focus first (and the card drops it whenever it locks). A vertical `TextField` left first responder while it is disabled and its row is removed could hang the main thread (the reported freeze when answering from the Questions list).

## Plan sheet Build button (F55, Android)

LAYOUT S10.f4; Plan build message (F55) in [docs/remote/README.md](../remote/README.md). The plan sheet shows a floating Build plan pill over the bottom of the body.

- `conversation/PlanBuild.kt` ports the desktop rule and text: `canBuildPlan` (`DysonMetaPlanDisplayPath.CanBuild`) and `planBuildMessage` (`FormatBuildPrompt`, checked against `plan-build-message.json` by `PlanBuildTest`). `planBuildShown()` adds the sheet conditions (body loaded, editor closed, send path, `connected`).
- `MetaPanelViewModel.onBuildPlan` sends the message through the conversation `sendMessage` (the same path as plan comments), so no new hub call. `PlanSheetState.build` is Idle → Sending → Requested (or Failed); Requested settles when the plan list (`PlansChanged` on `Topics.plans(id)`, or a re-list) shows `Building`, and the rule then hides the button.
- The body's bottom padding is the pill's measured height, so the last lines scroll clear of it at any font scale; the `ModalBottomSheet` content insets keep it above the navigation bar and the keyboard.
- No new bus topic and no new dependency. iOS: not started (plans 474/475 pick up PARITY F55).

## Background connection and notifications (Android)

Plan 443. Classes live in `background/`; settings are S12 (F34–F37).

- **Foreground service.** `ConnectionService` is a plain `Service` with `foregroundServiceType="connectedDevice"` (permissions `FOREGROUND_SERVICE` + `FOREGROUND_SERVICE_CONNECTED_DEVICE`; its prerequisite is the already declared `CHANGE_WIFI_MULTICAST_STATE`). Not `dataSync`: Android 15 caps it at 6 h per 24 h. It owns no connection: `ConnectionKeeper` calls `HubConnectionManager.setHeld(true)` and the manager's loop then outlives ON_STOP. It is started while the app is visible (the exemption for starting a foreground service) and shows "Connected to {host}" with a Disconnect action.
- **Keep connected.** While `keepConnected` (S12.b1) is on, the service runs while a connection is Connected. A connection lost for more than 2 minutes (a constant in `KeepPolicy`), a blocking state (revoked, identity changed, version) or a user disconnect (S1, switch host, Forget, notification Disconnect) stops it. Blocking states and user disconnects never schedule a reconnect.
- **Reconnect alarm.** With `autoReconnect` (S12.b2) on and a last host known, a single-shot alarm re-arms itself every 5–60 min (S12.b3; ±10 % jitter, doubling up to 60 min after 6 failed probes). *Exact* (`setExactAndAllowWhileIdle`, needs `SCHEDULE_EXACT_ALARM`, which is **not** pre-granted: the user opts in via S12.b4 / "Alarms & reminders") is an exemption for starting the service from the background, so the tick can reconnect and run the service. *Inexact* (the fallback) cannot start the service: it scans for the host and posts "{host} is available. Tap to reconnect."; the tap is the exemption. Doze limits both to one alarm per ~9 min. `USE_EXACT_ALARM` is deliberately not used (alarm clock and calendar apps only). `BOOT_COMPLETED` / `MY_PACKAGE_REPLACED` only re-arm the alarm; the service is never started from boot.
- **Battery optimisation.** S12.c3 opens the system list (`ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS`, not the direct prompt, which Play policy restricts). Exempt apps may start the service from the background.
- **Notification permission (API 33+).** `POST_NOTIFICATIONS` is requested once, in context: the first time S4 is shown connected while `notifPromptShown` is false (`workdirs/NotifPrompt.kt`). The system dialog opens directly; when Android says a rationale applies, the S4.d card (`notif_rationale`, Allow / Not now) shows first. `notifPromptShown` is set after either answer; S12.c1 is the way back. A denied permission never blocks the service (its notice stays in the task manager). API 29–32 have no prompt.
- **Channels.** `connection` (LOW, silent: the service notification and "available") and `attention_v2` (DEFAULT, `notif_channel_attention`: questions and updates), both created in `DysonApp.onCreate`. The attention channel plays the bundled Dyson notify sound (`res/raw/meta_notify.mp3`, the same bytes as the desktop chime; F41) through the system notification path, so Do Not Disturb and silent mode apply; the connection channel stays silent. Channel sounds are immutable once created, so the sound changed with a new id: `createChannels` creates `attention_v2` and deletes the legacy `attention` channel (a user block on it, `IMPORTANCE_NONE`, is carried over; a custom sound the user set on the old channel is not). Later launches find no legacy channel and leave the user's edits to `attention_v2` alone. To change the sound again, bump the suffix (`attention_v3`) and extend the same migration. The sound itself is changed in the system notification settings for the app. A third channel, `attention_silent_v1` (`notif_channel_attention_silent`, no sound, no vibration), carries the same attention notifications while the host reports `DesktopActive(true)` (C46, F63: someone is at the PC); a blocked `attention_v2` also suppresses those.
- **Attention notifications.** `AttentionNotifier` is a pure bus subscriber (no `HubConnectionManager`): it follows `Topics.App` (visibility), the active host from `Topics.Connection` and that host's `Topics.hub(id)`. `AttentionRules.decide` (pure) turns pushes into notifications, only while the app is not visible and S12.c2 is on: an unanswered question (once per question id), a session going busy → idle, a Meta agent leaving Active for Blocked / Failed / Completed and a plan going Building → Completed (the first snapshot after each connect is a baseline and never notifies). It also follows the host's `DesktopActive` push (C46) and picks the silent channel while it is true; the flag resets to false on disconnect or host change, and the host re-sends the current value on every connect. The desktop pushes only for sessions the connection subscribed to, so attention covers the conversations the app has open; there is no server-side push (FCM or similar is not planned). The tap carries `hostId`, `workDirId`, `sessionId`; `MainActivity` publishes `NotificationEvent.Opened` and `AppNav` opens that conversation (S4 when the work directory is unknown).
- **adb recipe** (package `co.entitysystems.dysonremote`; use `grep` instead of `findstr` on macOS/Linux):
  - `adb shell dumpsys activity services co.entitysystems.dysonremote`: is the service running, with which `foregroundServiceType`.
  - `adb shell dumpsys alarm | findstr dyson`: the pending reconnect alarm (empty when reconnect is off).
  - `adb shell cmd appops set co.entitysystems.dysonremote SCHEDULE_EXACT_ALARM allow` (or `deny`): grant or revoke the exact-alarm opt-in.
  - `adb shell dumpsys deviceidle force-idle` / `unforce`: Doze; no crash, and the next tick is at least 9 min later.
  - `adb shell pm revoke co.entitysystems.dysonremote android.permission.POST_NOTIFICATIONS` (then `pm clear-permission-flags … user-set user-fixed`): fresh-install prompt.
  - `adb shell dumpsys notification --noredact | findstr dyson`: posted notifications and their channels.
  - Use an isolated emulator with a fake host (`10.0.2.2:<port>`); never pair with a real desktop for these checks.

## FakeDysonServer (dev server)

Test-only fakes in `app/src/test`: `testing/FakeDysonServer.kt` (HTTPS with a pinned self-signed certificate, `/info`, pairing and `/me` endpoints) and `hub/FakeHubServer.kt` (SignalR JSON hub over WebSocket). There is no runnable `main()` dev server yet (open question Q10).

## Real-desktop smoke test

`hub/RealServerSmokeTest.kt` is skipped unless `DYSON_REAL_HOST`, `DYSON_REAL_PORT` and `DYSON_REAL_FP` are set, plus `DYSON_REAL_TOKEN` (bearer negotiate over pinned TLS), `DYSON_REAL_REVOKED_TOKEN` (negotiate `401` wipes the token) or `DYSON_REAL_TOKEN_OUT` (pairing helper that writes an approved token to that file). Tokens are never printed; keep the token file outside the repo and delete it afterwards.
