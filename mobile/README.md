# Dyson mobile clients

Two native apps that remote-control a Dyson Harness desktop over the LAN:

| App | Path | Stack |
| --- | ---- | ----- |
| Android | [`android/`](android/) | Kotlin, Jetpack Compose, Material 3 |
| iOS | [`ios/`](ios/) | Swift, SwiftUI |

They find the desktop with mDNS (`_dysonharness._tcp`) or manual `host:port`, pin its self-signed HTTPS certificate, pair with a 6-digit code approved on the desktop, then talk to the SignalR hub `/hubs/remote` to list work directories and sessions, follow live conversations, send prompts and answer question cards.

This folder is **not part of the desktop build**: it is not in `Harness.sln` and no desktop project references it.

## Contents

- [`PARITY.md`](PARITY.md): one shared feature matrix (canonical F-ids) with an Android and an iOS status column.
- [`LAYOUT.md`](LAYOUT.md): shared screen layout spec (S-ids, navigation graph, copy keys; authored by the Android plan, mirrored by iOS).
- [`strings/v1/strings.json`](strings/v1/strings.json): shared string keys and English values; each app keeps a native copy with the identical key list.
- [`contract-fixtures/v1/`](contract-fixtures/v1/): shared JSON samples of the wire contract that both apps' unit tests decode.
- `android/`, `ios/`: the app projects (Gradle root / XcodeGen `project.yml` root). iOS is built in 7 parts (plans 397, 474–479); see [`ios/README.md`](ios/README.md).

## Wire contract

The server API, mDNS TXT keys, pairing flow, TLS pinning and hub methods are defined in [`docs/remote/README.md`](../docs/remote/README.md). It is the source of truth for both apps.

## Building

See [`docs/mobile/README.md`](../docs/mobile/README.md) for build and run instructions (Android and iOS).

## Parity rule

Both apps always offer the same functionality and change together. See [`rules/rules_mobile_parity.md`](../rules/rules_mobile_parity.md).
