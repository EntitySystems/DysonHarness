# Mobile parity matrix

One shared matrix for the Android (`mobile/android`) and iOS (`mobile/ios`) apps. The ids are canonical (from the Android plan, 398); the iOS plan maps its features onto them and does not invent its own. Rules: [rules/rules_mobile_parity.md](../rules/rules_mobile_parity.md). Contract refs point at the Android plan's digest tags of the wire contract in [docs/remote/README.md](../docs/remote/README.md). Screens ids (S0–S10) are defined in [LAYOUT.md](LAYOUT.md); the map is the S-id → F-id paragraph there.

Status values for the Android and iOS columns: `done` / `partial` / `n/a: reason`. Empty means not started. Each app's slices fill in only their own column. A new feature gets a new F-id row in the same change on both apps.

| Id | Feature | Contract ref | Screens | Android | iOS | Notes |
| -- | ------- | ------------ | ------- | ------- | --- | ----- |
| F1 | Discover hosts via mDNS `_dysonharness._tcp`: live list, multiple hosts keyed by TXT `id`, port from SRV | C1 | [S1](LAYOUT.md) | done |  | Android: `NsdManager`, `registerServiceInfoCallback` on API 34+, serial `resolveService` below; multicast lock below T-ext 7 |
| F2 | Local-network permission UX | — | [S1](LAYOUT.md) | n/a: targetSdk 36 has an implicit grant; prompt lands with A10 (targetSdk 37) |  |  |
| F3 | Manual `host:port` entry (default 47100) via `GET /api/remote/info`, with fingerprint confirmation (TOFU) | C3, C16 | [S2](LAYOUT.md) | done |  |  |
| F4 | Contract version gate on TXT `api` and `/info` `api` (update app / update desktop) | C14 | [S1](LAYOUT.md), [S8.c](LAYOUT.md), [S9](LAYOUT.md) | done |  |  |
| F5 | HTTPS-only certificate pinning: SHA-256 of the leaf cert DER equals the pin; no cleartext | C2 | — (no screen) | done |  |  |
| F6 | Server identity changed: a pin mismatch after pairing blocks the host and asks to re-pair | C2 | [S8.b](LAYOUT.md) | done |  |  |
| F7 | Request access with an editable device name | C4 | [S3](LAYOUT.md) | done |  |  |
| F8 | Show the 6-digit pairing code to match against the desktop modal | C4 | [S3](LAYOUT.md) | done |  |  |
| F9 | Waiting screen: poll per `retryAfterMs` (2 s), elapsed time, Cancel or leaving sends `DELETE` on the ticket | C5, C7 | [S3](LAYOUT.md) | done |  |  |
| F10 | Pairing outcomes: denied, expired (status or local `expiresInMs`), `404` ended (never re-poll), accepted (token collected once), `429` backoff (`too_many_pending` / `rate_limited`), unreachable or remote access off (connection refused) | C4–C6, C19, C20 | [S3](LAYOUT.md) | done |  |  |
| F11 | Token stored encrypted per host (Keystore / Keychain), with pin, `id` and `deviceId` | C17 | — (no screen) | done |  | Android: Keystore AES-GCM (AAD = host id) + DataStore |
| F12 | Paired hosts list, online/offline; Forget host calls `DELETE /api/remote/me`, then wipes locally | C17 | [S1](LAYOUT.md) | done |  |  |
| F13 | Revocation: hub `Revoked()` or `401` (`revoked` / `invalid_token`) wipes the token and shows "Access revoked, pair again" | C10 | [S8.a](LAYOUT.md) | done |  | Android: fake-server tested; live check against a real desktop not run yet (needs an approved test pairing) |
| F14 | Hub connection: foreground only, reconnect with backoff, connection banner, catch-up resync after reconnect | C9, C11, C12 | [S0.a](LAYOUT.md), [S6](LAYOUT.md) | done |  | Android: SignalR Java client with negotiate + Bearer header (iOS plans `skipNegotiation`; both accepted by the server) |
| F15 | Work directories list | C11 | [S4](LAYOUT.md) | done |  |  |
| F16 | Sessions list per work dir: Meta Agent first, busy and queued indicators; every root session opens | C11, C12 | [S5](LAYOUT.md) | done |  | Server-side change: `ListSessions` returns at most one Meta Agent root (the desktop Meta page's current root); older Meta roots are not listed but stay addressable by id. Android: no app change needed (server filters). iOS: no app change needed (server filters); plan 397 on hold |
| F17 | Conversation view: turns (`instruction` + `assistantText`, tool-call count), older pages via `beforeTurnId`, unknown kinds as plain text | C11, C13 | [S6](LAYOUT.md) | done |  |  |
| F18 | Live updates: `TurnUpserted` idempotent upsert, `SessionStatus` | C12 | [S5](LAYOUT.md), [S6](LAYOUT.md) | done |  |  |
| F19 | Composer: `SendPrompt` with a `clientMessageId` optimistic bubble (also matched by `turnId`) and queued feedback; Stop via `CancelPrompt` | C11, C13 | [S6](LAYOUT.md) | done |  |  |
| F20 | Question cards: single/multi select, custom answer via `AnswerQuestion`, lock on submit, error unlocks, answered state | C11, C13 | [S7](LAYOUT.md) | done |  |  |
| F21 | Dark theme, accent #e25b5b, tokens from desktop `app.css` | — | all | done |  |  |
| F22 | Accessibility: screen-reader labels, polite live updates, dynamic type, 48 dp / 44 pt targets, reduced motion | — | all | done |  | Android: font-scale 200% not yet covered by a UI test |
| F23 | Shared contract fixtures (`mobile/contract-fixtures/v1/*.json`) parsed in unit tests, plus pinning and pairing state-machine tests | all | — | done |  |  |
| F24 | Meta session title: a Meta Agent root shows "Meta - {workspace name}" (fallback "Meta"); other sessions keep their title | existing `isMetaAgent` + `WorkDirectoryDto.name` (C11) | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Client-side only: no contract change |
| F25 | Meta side panel: Agents tree and Plans, live, read-only plan body | C21, C22 | [S6](LAYOUT.md), [S10](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Additive hub methods and events; `api` stays 1. Plan 444 |
| F26 | Composer: multi-line (2–6 lines), Enter inserts a newline, Send/Stop in one slot | C11 | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F27 | Image attachments: pick up to 4, thumbnails with remove, scaled JPEG sent with the prompt, image count chip on the user bubble | C23 | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446. Android: wired through `ConversationViewModel.actions()` |
| F28 | Session model and effort picker (sheet), hidden when the desktop cannot switch | C24 | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F29 | Answered question shows the chosen answer read-only; an "already answered" error or a live update refreshes the card | C13, `TurnUpserted` | [S6](LAYOUT.md), [S7](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F30 | Feed follows new content only near the bottom; Markdown headings capped (20/18/16 pt over 16 pt body) | — | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446. Client-side only. One row for both: they ship together |
| F31 | Meta-first navigation: picking a work directory opens its Meta root (find-or-create), and a left drawer on the Meta root switches directories, lists all sessions, or goes to Hosts | C25 `OpenMetaSession` | [S4](LAYOUT.md), [S6](LAYOUT.md), [S11](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F32 | Agent and subagent session log opened from an S10 agent card or nested row: read-only, live, no composer | C11 `GetConversation` / subscribe on child session ids | [S6](LAYOUT.md), [S10](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F33 | DysonHarness logo: launcher icon and a decorative mark before the S1 title | — | [S1](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446. Source `src/Harness/Harness.UI/wwwroot/dysonlogo.png` |
