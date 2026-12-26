# Mobile parity (Android + iOS)

The Dyson mobile clients live in `mobile/android` (Kotlin, Jetpack Compose) and `mobile/ios` (Swift, SwiftUI). They are two native apps, not one shared codebase.

- Both apps always offer the same functionality. A feature, fix, or contract change lands in **both** apps in the same change, or the change is not done.
- Each app implements it in its own native code, following that platform's current best practice (Compose + ViewModel + coroutines/Flow, Keystore, OkHttp on Android; SwiftUI + Observation + async/await, Keychain, URLSession on iOS). No cross-platform frameworks, no shared generated UI, no code ported line-by-line from the other app.
- The wire contract is `docs/remote/README.md` (mDNS TXT keys, HTTP endpoints, SignalR hub methods and DTOs, TLS pinning). Change the contract doc first, bump `api` when the change is breaking, then the desktop server, then both apps.
- Same behavior, native look: identical states, errors, and flows (pairing code, pending/denied/expired/accepted, revoke, identity-changed re-pair); platform-standard navigation, typography and controls.
- Shared layout, native look: both apps follow the shared screen layout spec in `mobile/LAYOUT.md`. It fixes the same screens, the same navigation graph, the same element order and the same copy, using the shared string keys in `mobile/strings/v1/`. Each app renders the spec with its own framework's native components and conventions: Material 3 on Android, SwiftUI and the Human Interface Guidelines on iOS. Every UI change updates `mobile/LAYOUT.md` and both apps in the same change.
- Security parity: both apps pin the server certificate SHA-256, store the token only in Keystore / Keychain, and never allow cleartext.
- Parity check before merge: update `mobile/PARITY.md` (one shared matrix, canonical F-ids) for both columns; list the user-visible change for each app in the PR/report; a change touching only one app must say why the other needs nothing.
- A2UI: every desktop A2UI catalog component, kit function and built-in func has a native renderer on Android (iOS `todo` until its part lands, plans 477/478), guarded by fixtures and tests; see [rules_a2ui_mobile_parity.md](rules_a2ui_mobile_parity.md).
- Tests: each app keeps unit tests for contract parsing, pinning and the pairing state machine in its native test framework (JUnit on Android, XCTest / Swift Testing on iOS).
