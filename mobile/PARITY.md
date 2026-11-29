# Mobile parity matrix

One shared matrix for the Android (`mobile/android`) and iOS (`mobile/ios`) apps. The ids are canonical (from the Android plan, 398); the iOS plan maps its features onto them and does not invent its own. Rules: [rules/rules_mobile_parity.md](../rules/rules_mobile_parity.md). Contract refs point at the Android plan's digest tags of the wire contract in [docs/remote/README.md](../docs/remote/README.md). Screens ids (S0–S9) are defined in [LAYOUT.md](LAYOUT.md); the map is the S-id → F-id paragraph there.

Status values for the Android and iOS columns: `done` / `partial` / `n/a: reason`. Empty means not started. Each app's slices fill in only their own column. A new feature gets a new F-id row in the same change on both apps.

| Id | Feature | Contract ref | Screens | Android | iOS | Notes |
| -- | ------- | ------------ | ------- | ------- | --- | ----- |
| F1 | Discover hosts via mDNS `_dysonharness._tcp`: live list, multiple hosts keyed by TXT `id`, port from SRV | C1 | [S1](LAYOUT.md) |  |  |  |
| F2 | Local-network permission UX | — | [S1](LAYOUT.md) |  |  |  |
| F3 | Manual `host:port` entry (default 47100) via `GET /api/remote/info`, with fingerprint confirmation (TOFU) | C3, C16 | [S2](LAYOUT.md) |  |  |  |
| F4 | Contract version gate on TXT `api` and `/info` `api` (update app / update desktop) | C14 | [S1](LAYOUT.md), [S8.c](LAYOUT.md), [S9](LAYOUT.md) |  |  |  |
| F5 | HTTPS-only certificate pinning: SHA-256 of the leaf cert DER equals the pin; no cleartext | C2 | — (no screen) |  |  |  |
| F6 | Server identity changed: a pin mismatch after pairing blocks the host and asks to re-pair | C2 | [S8.b](LAYOUT.md) |  |  |  |
| F7 | Request access with an editable device name | C4 | [S3](LAYOUT.md) |  |  |  |
| F8 | Show the 6-digit pairing code to match against the desktop modal | C4 | [S3](LAYOUT.md) |  |  |  |
| F9 | Waiting screen: poll per `retryAfterMs` (2 s), elapsed time, Cancel or leaving sends `DELETE` on the ticket | C5, C7 | [S3](LAYOUT.md) |  |  |  |
| F10 | Pairing outcomes: denied, expired (status or local `expiresInMs`), `404` ended (never re-poll), accepted (token collected once), `429` backoff (`too_many_pending` / `rate_limited`), unreachable or remote access off (connection refused) | C4–C6, C19, C20 | [S3](LAYOUT.md) |  |  |  |
| F11 | Token stored encrypted per host (Keystore / Keychain), with pin, `id` and `deviceId` | C17 | — (no screen) |  |  |  |
| F12 | Paired hosts list, online/offline; Forget host calls `DELETE /api/remote/me`, then wipes locally | C17 | [S1](LAYOUT.md) |  |  |  |
| F13 | Revocation: hub `Revoked()` or `401` (`revoked` / `invalid_token`) wipes the token and shows "Access revoked, pair again" | C10 | [S8.a](LAYOUT.md) |  |  |  |
| F14 | Hub connection: foreground only, reconnect with backoff, connection banner, catch-up resync after reconnect | C9, C11, C12 | [S0.a](LAYOUT.md), [S6](LAYOUT.md) |  |  |  |
| F15 | Work directories list | C11 | [S4](LAYOUT.md) |  |  |  |
| F16 | Sessions list per work dir: Meta Agent first, busy and queued indicators; every root session opens | C11, C12 | [S5](LAYOUT.md) |  |  |  |
| F17 | Conversation view: turns (`instruction` + `assistantText`, tool-call count), older pages via `beforeTurnId`, unknown kinds as plain text | C11, C13 | [S6](LAYOUT.md) |  |  |  |
| F18 | Live updates: `TurnUpserted` idempotent upsert, `SessionStatus` | C12 | [S5](LAYOUT.md), [S6](LAYOUT.md) |  |  |  |
| F19 | Composer: `SendPrompt` with a `clientMessageId` optimistic bubble (also matched by `turnId`) and queued feedback; Stop via `CancelPrompt` | C11, C13 | [S6](LAYOUT.md) |  |  |  |
| F20 | Question cards: single/multi select, custom answer via `AnswerQuestion`, lock on submit, error unlocks, answered state | C11, C13 | [S7](LAYOUT.md) |  |  |  |
| F21 | Dark theme, accent #e25b5b, tokens from desktop `app.css` | — | all |  |  |  |
| F22 | Accessibility: screen-reader labels, polite live updates, dynamic type, 48 dp / 44 pt targets, reduced motion | — | all |  |  |  |
| F23 | Shared contract fixtures (`mobile/contract-fixtures/v1/*.json`) parsed in unit tests, plus pinning and pairing state-machine tests | all | — |  |  |  |
