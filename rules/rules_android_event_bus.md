# Android app event bus (mobile/android)

The Android app has one event bus, `AppEventBus` (`events/AppEventBus.kt`), owned by `AppContainer`. Cross-component reactivity goes through it.

## Use the bus for

- Hub pushes. Subscribe to the narrowest topic: `Topics.session(id)`, `Topics.metaAgents(id)` or `Topics.plans(id)`. Use `Topics.hub(hostId)` only for app-wide observers such as the notifier. Never add a `conn.on` listener, callback or `SharedFlow` for a consumer; add the event to the `HubConnectionManager.push` routing.
- Connection state changes (`Topics.Connection`), app visibility (`Topics.App`), keeper transitions (`Topics.Keeper`) and user disconnects.
- Notifications. The notifier only subscribes; notification taps publish on `Topics.Notifications`.
- Any event that one component (ViewModel, service, receiver, notifier, activity) produces and another consumes.

Topics that are not in `Topics` yet (`metaAgents`, `plans`, `Keeper`, `Notifications`) are added by the slice that ships their publisher and subscriber.

## Keep off the bus

- UI-only state: `remember` / `rememberSaveable`, scroll, dialogs, text fields, expanded rows.
- Screen state: the ViewModel's `StateFlow<UiState>`.
- Current values: `hubManager.state`, `connectedEpoch`, the settings DataStore flow. The bus says what just happened; a `StateFlow` says what is true now. Read the `StateFlow` when you start, because the bus has no replay.
- Request/response hub calls (`RemoteHub`) and NSD discovery (a cold flow per scan).

## Topics

- Build topics only with `Topics`. No topic string literals anywhere else. Names are lower-case and `/`-separated, with ids as path segments (`meta/{sessionId}/agents`).
- Each topic has one payload type (`Topic<T>`). Narrow it with `bus.on<Sub>(topic)`.
- A new topic or event type ships with its publisher, at least one subscriber, a row in the topic table in `docs/mobile/README.md`, and a test.

## Mechanics

- `publish` never blocks (`tryEmit`). Call it from any thread. With no subscriber the event is dropped.
- Replay is 0 and the buffer drops the oldest event, per topic. A topic's flow exists only while it is collected.
- Collect in the owner's scope (`viewModelScope`, `appScope`, the service scope), so the subscription ends with the owner and the topic is cleaned up.
- Subscribe before you trigger the action whose events you need.
- Inject the bus by constructor, or pass a `Flow` from `bus.subscribe(...)` into a ViewModel. No global object. Tests create `AppEventBus()` per test.

## iOS

The future iOS app mirrors this with `Topic<T>` and one `AsyncStream` per subscriber (see `docs/mobile/README.md`).
