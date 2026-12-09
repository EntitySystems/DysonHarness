# Mobile parity matrix

One shared matrix for the Android (`mobile/android`) and iOS (`mobile/ios`) apps. The ids are canonical (from the Android plan, 398); the iOS plan maps its features onto them and does not invent its own. Rules: [rules/rules_mobile_parity.md](../rules/rules_mobile_parity.md). Contract refs point at the Android plan's digest tags of the wire contract in [docs/remote/README.md](../docs/remote/README.md). Screens ids (S0–S12) are defined in [LAYOUT.md](LAYOUT.md); the map is the S-id → F-id paragraph there.

Status values for the Android and iOS columns: `done` / `partial` / `n/a: reason`. Empty means not started. Each app's slices fill in only their own column. A new feature gets a new F-id row in the same change on both apps.

**iOS todo:** the future iOS app's bundle ID is `co.entitysystems.dysonremote` (same as the Android applicationId, registered on Google Play) and its display name is "Dyson Harness Remote".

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
| F14 | Hub connection: foreground, or held by the connection FGS (F35), reconnect with backoff, connection banner, catch-up resync after reconnect | C9, C11, C12 | [S0.a](LAYOUT.md), [S6](LAYOUT.md) | done |  | Android: SignalR Java client with negotiate + Bearer header (iOS plans `skipNegotiation`; both accepted by the server) |
| F15 | Work directories list | C11 | [S4](LAYOUT.md) | done |  |  |
| F16 | Sessions list per work dir: Meta Agent first, busy and queued indicators; every root session opens | C11, C12 | [S5](LAYOUT.md) | done |  | Server-side change: `ListSessions` returns at most one Meta Agent root (the desktop Meta page's current root); older Meta roots are not listed but stay addressable by id. Android: no app change needed (server filters). iOS: no app change needed (server filters); plan 397 on hold |
| F17 | Conversation view: turns (`instruction` + `assistantText`, tool-call count), older pages via `beforeTurnId`, unknown kinds as plain text; user comments injected during a Meta turn (`comments[]`) render as user bubbles, harness prompts (no `instruction`) never render | C11, C13, C26 | [S6](LAYOUT.md) | done |  | `comments` is additive and optional (defaults to empty); `toolCalls` / `interimTexts` (C27, F43) are additive and optional too; a turn with no instruction, images, text, comments or question shows nothing. iOS: no app code yet (plan 397 on hold); the S6.d2 spec binds the future app |
| F18 | Live updates: `TurnUpserted` idempotent upsert, `SessionStatus` | C12 | [S5](LAYOUT.md), [S6](LAYOUT.md) | done |  |  |
| F19 | Composer: `SendPrompt` with a `clientMessageId` optimistic bubble (also matched by `turnId`) and queued feedback; Stop via `CancelPrompt` | C11, C13 | [S6](LAYOUT.md) | done |  |  |
| F20 | Question cards: single/multi select, custom answer via `AnswerQuestion`, lock on submit, error unlocks, answered state | C11, C13 | [S7](LAYOUT.md) | done |  |  |
| F21 | Dark theme, accent #e25b5b, tokens from desktop `app.css` | — | all | done |  |  |
| F22 | Accessibility: screen-reader labels, polite live updates, dynamic type, 48 dp / 44 pt targets, reduced motion | — | all | done |  | Android: font-scale 200% not yet covered by a UI test |
| F23 | Shared contract fixtures (`mobile/contract-fixtures/v1/*.json`) parsed in unit tests, plus pinning and pairing state-machine tests | all | — | done |  |  |
| F24 | Meta session title: a Meta Agent root shows "Meta - {workspace name}" (fallback "Meta"); other sessions keep their title | existing `isMetaAgent` + `WorkDirectoryDto.name` (C11) | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Client-side only: no contract change |
| F25 | Meta side panel: Agents tree and Plans, live, read-only plan body | C21, C22 | [S6](LAYOUT.md), [S10](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Additive hub methods and events; `api` stays 1. Plan 444 |
| F26 | Composer: multi-line (2–6 lines), Enter inserts a newline, Send/Stop in one slot | C11 | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F27 | Image attachments: pick up to 4, thumbnails with remove, scaled JPEG sent with the prompt, image count chip on the user bubble (thumbnails + viewer: F42) | C23 | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446. Android: wired through `ConversationViewModel.actions()` |
| F28 | Session model and effort picker (sheet), hidden when the desktop cannot switch | C24 | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F29 | Answered question shows the chosen answer read-only; an "already answered" error or a live update refreshes the card | C13, `TurnUpserted` | [S6](LAYOUT.md), [S7](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F30 | Feed follows new content only near the bottom; Markdown headings capped (20/18/16 pt over 16 pt body) | — | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446. Client-side only. One row for both: they ship together |
| F31 | Meta-first navigation: picking a work directory opens its Meta root (find-or-create), and a left drawer on the Meta root switches directories, lists all sessions, or goes to Hosts | C25 `OpenMetaSession` | [S4](LAYOUT.md), [S6](LAYOUT.md), [S11](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F32 | Agent and subagent session log opened from an S10 agent card or nested row: read-only, live, no composer | C11 `GetConversation` / subscribe on child session ids | [S6](LAYOUT.md), [S10](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446 |
| F33 | DysonHarness logo: launcher icon and a decorative mark before the S1 title | — | [S1](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 446. Source `src/Harness/Harness.UI/wwwroot/dysonlogo.png` |
| F34 | Settings screen: stay connected in the background, reconnect automatically, reconnect interval 5–60 min, notification status and attention switch, battery optimization link | — | [S12](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 443 B1. Switches persist in DataStore `settings.json`; S12.b2–b4 behaviour wired in B3, S12.c in B4 |
| F35 | Background connection: while connected and Stay connected (S12.b1) is on, a connectedDevice foreground service holds the hub; it stops on user disconnect (S1, switch host, Forget, notification Disconnect), on a block, or after 2 min without a connection | C9 | [S12](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 443 B2. iOS note: iOS has no general foreground service. Use the WebSocket only while the app runs, plus beginBackgroundTask (about 30 s) on background entry; the hub disconnects when suspended. Parity is behavioural: the toggle exists and does the most the platform allows. |
| F36 | Periodic reconnect: while Reconnect automatically (S12.b2) is on and a last host is known, an alarm every 5–60 min (S12.b3; ±10% jitter, backoff to 60 min after 6 failures) scans for the last desktop and reconnects; exact alarms (S12.b4 opt-in) start the connection service, inexact ones post 'Tap to reconnect' | C9, C1 | [S12](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 443 B3. iOS note: BGAppRefreshTask (BGTaskScheduler): the system picks the time, typically ≥ 15 min and often hours; no 5-min guarantee; Bonjour needs NSLocalNetworkUsageDescription + NSBonjourServices. The interval setting shows 'as allowed by iOS'. |
| F37 | Notifications: permission asked once in context after the first connect (S4.d rationale card when needed; S12.c1 is the way back); connection channel (silent) and attention channel (question asked, run finished, agent blocked / failed / finished, plan built) while the app is not visible and S12.c2 is on; a tap opens that conversation | C12 (`TurnUpserted`, `SessionStatus`, `MetaAgentsChanged`, `PlansChanged`; no new contract) | [S4.d](LAYOUT.md), [S12](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 443 B4. iOS note: `UNUserNotificationCenter.requestAuthorization`; no FGS notification exists; attention notifications only while the app is running or in a background task, real background delivery needs APNs (future cloud). Event bus equivalent: `Topic<T>` and `Topics` with the same names, one `AsyncStream` per subscriber with `.bufferingNewest(topic.buffer)`, removed on termination; current state lives in `@Observable` models; no replay, bounded drop-oldest buffer per topic. The notifier subscribes to `hub/{hostId}` of the active host and to `app`, never to the hub client; the tap publishes `NotificationEvent.Opened` on `notifications`. |
| F38 | Agent started chip: when the Meta root starts a direct-child drone the Meta chat shows "Drone #N started · {title}" anchored after the newest turn; live-only; tap opens S10 on Agents with the card expanded | C21 `MetaAgentsChanged` (no new contract) | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 443 B6. iOS note: diff the snapshots in the panel model with the same rules (first snapshot per connection silent, known set only grows, drones only) and publish on Topics.metaAgents(id); the chat consumes one AsyncStream of that topic |
| F39 | Plan comments: select text in the plan sheet (S10.f1) → Comment → pending list (S10.f3) → Send comments (N) as one Meta chat message in the desktop plan-comment format | C11 `SendPrompt` (Plan comment messages format note; no new contract, `api` stays 1) | [S10](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 458. Fixture `contract-fixtures/v1/plan-comment-message.json`. iOS note: SwiftUI `Text` selection is whole-text only, so the plan body is a selectable `UITextView` with a `textView(_:editMenuForTextIn:suggestedActions:)` Comment action; the batch state machine lives in the `@Observable` Meta panel model and sends through the conversation model's `sendMessage(_:) async -> Bool` |
| F40 | Meta chat comments: select text in a Meta chat bubble (S6.d8) → Comment → floating comments bubble (S6.i) that expands into the pending card (S6.j) → Send comments (N) as one message that names each bubble's turn id | C11 `SendPrompt` (Session comment messages format note; no new contract, `api` stays 1) | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 459. Fixture `contract-fixtures/v1/session-comment-message.json`. One selection container per bubble, so a comment has exactly one turn id. iOS note: the S6.d bubbles become selectable `UITextView` representables whose `textView(_:editMenuForTextIn:suggestedActions:)` adds Comment, plus `.accessibilityAction(named: "Comment")`; a bottom-leading overlay capsule expands into a card with the pending `List` and a Send button; the batch (a `CommentTarget` of plan or session) lives in the `@Observable` Meta model; XCTest decodes the fixture. |
| F42 | Chat images: user bubbles show the attached images as thumbnails (S6.d2b) and tapping opens a full-screen viewer with paging, pinch-zoom and pan (S6.d2c); an expired or failed image keeps the count caption | C11 `TurnDto.images?` (additive optional `[{fileName, url?}]`; `url` is the presigned GET link, only while valid; `api` stays 1) | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Fixture `contract-fixtures/v1/hub-conversation-meta.json`. Android: `ChatImages.kt`, OkHttp + `BitmapFactory` loader (no Coil). Only user prompt images are carried; agent messages have no image payload. iOS: `AsyncImage` thumbnails, `.fullScreenCover` pager |
| F41 | Notification sound: attention notifications (F37) play the bundled Meta notify sound (`meta_notify`) through the system notification sound path, so DND / silent mode apply; Android migrates the attention channel to `attention_v2` (old channel deleted, a block carried over) | — | [S12](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 461. Asset `res/raw/meta_notify.mp3` (same bytes as desktop `wwwroot/sounds/meta-notify.mp3`). iOS: `meta_notify.caf` (afconvert from the mp3; UNNotificationSound needs caf/aiff/wav) set on `UNMutableNotificationContent.sound`; no channel migration |
| F43 | Live tool-call log on classic sessions (not the Meta root; yes on S10 agent logs): rows with status, duration, summary and result preview, interim assistant text per round, older turns collapsed to a header; expand a row for args/result via `GetToolCall`, copy (sensitive clipboard) | C27 (`TurnDto.toolCalls?` / `interimTexts?`, `GetToolCall`; additive, `api` stays 1) | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 463. Fixtures `contract-fixtures/v1/hub-conversation-tool-calls.json`, `hub-tool-call.json`, `hub-event-turn-upserted-tool-calls.json`. Live through the existing `TurnUpserted` (no new event, no new Android bus topic). iOS note: the feed is a `LazyVStack` with one row per call; the detail is fetched on expand and refetched when the status changes; copy uses `UIPasteboard` with sensitive options |
| F44 | Message action buttons under Meta agent messages (S6.d10): `runsOn` `phone` built-ins open natively (plan sheet, scratch sheet, file viewer, directory sheet, browser); everything else is disabled with a PC icon and "Runs on PC only" | C28 (`TurnDto.actions?`; additive, `api` stays 1) | [S6](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 464. Fixture `contract-fixtures/v1/hub-event-turn-upserted-actions.json`. The phone re-validates funcs lexically (Android `FuncRouter`); an unknown `runsOn` is PC-only. iOS: SF Symbol `desktopcomputer` on disabled buttons |
| F45 | File viewer (S13): text with line numbers and a 256 KB truncation banner, markdown with a source toggle, image with pinch zoom, info cards for zip / pdf / binary / too large; directory sheet (S13.dir) and scratch sheet (S13.scratch); "Open on PC" / "Open in Explorer" disabled with the PC icon | C29 `GetScratchFile`, C30 `GetWorkFile`, C31 `ListWorkDirectoryEntries` | [S13](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 464. No syntax highlighting, no download or share, no PDF rendering. iOS: `LazyVStack` text with line numbers, `.sheet` for the directory and scratch sheets |
| F46 | Streamed media: images recompressed by the PC on every request (≤ 1080 px) with a 64 MiB phone-side LRU temp cache keyed by etag; audio and video streamed through the pinned client with HTTP Range (seekable, nothing downloaded first); "Can't play on phone" when the phone has no decoder | C30 `mediaToken` / `etag`, C32 `GET /api/remote/media/{token}` | [S13](LAYOUT.md) | done | not started — plan 397 on hold; spec binds the future app | Plan 464. Android: `MediaPlayer` + `MediaDataSource` (`RangeDataSource`), no media3, no transcoding. iOS: `AVPlayer` with an `AVAssetResourceLoaderDelegate` serving ranged reads through the pinned `URLSession`; `AVAsset.load(.isPlayable)` for the unplayable check; images cached in `cachesDirectory` |
| F47 | Share to Dyson: the system share sheet target (text and any files) → pick host (when 2+ are paired) and work directory (most recent first) → edit the prefilled text, review and remove attachments (8 files, 25 MB each) → Send to that directory's root Meta session → the conversation opens | C33 (`POST /api/remote/uploads` + `SendPromptWithUploads`), C25, C11 | [S14](LAYOUT.md) | done | todo — Share Extension (`NSExtension` `com.apple.share-services`); App Group container to hand off the pairing token and pinned certificate; the extension uploads directly or hands off to the app | Plan 465. Images land as user images (S3 URL when the desktop has storage), other files in the desktop `.dyson/composer-uploads/` exactly like desktop composer attachments. Android: `share/` package, `ShareActivity` (`SEND` / `SEND_MULTIPLE`, `*/*`), opens the conversation through the existing `NotificationEvent.Opened` path (no new bus topic) |
| F48 | A2UI surfaces in the Meta chat: `TurnDto.a2ui` snapshot rendered natively (all catalog components, see the A2UI component matrix), live update by id-replace, delete, newest-50 window, unknown-component card, `lastError` strip | C34 (`TurnDto.a2ui?`; additive, `api` stays 1) | [S6](LAYOUT.md) (S6.k, S6.k1, S6.k2) | done (plan 462) | not started — plan 397 on hold; spec binds the future app | Plan 462. Fixtures `hub-event-turn-upserted-a2ui*.json`, `hub-conversation-a2ui.json`, `a2ui-catalog.json`, `a2ui-component-examples.json`, `a2ui-chart-cases.json`. Pipeline card via C36 `GetPipelineCard`. Android: `remote/a2ui/` Compose renderer, no new Gradle dependency |
| F49 | A2UI bindings and checks: `@path` (RFC 6901, relative scope), templates, `formatString`, `required`/`length`/`email`/`not`, `@checks` (messages after dirty), local writes, number/date formatting, against the shared fixture | C34 | [S6](LAYOUT.md) (S6.k3) | done (plan 462) | not started — plan 397 on hold; spec binds the future app | Plan 462. One behaviour spec for both apps: `a2ui-binding-cases.json` is generated from `DysonA2uiBinding` / `DysonA2uiFormat` and checked by `A2uiMobileParityTests.Binding_cases_match_engine` |
| F50 | A2UI actions: Button/Pressable → `SubmitA2uiAction` (only the component id and local model are sent; the server resolves the event); `QuestionSlot` embeds the native question card; `questionEmbedded` hides the standalone card; non-bound Buttons disabled with a note | C34b (`TurnDto.questionEmbedded?`), C35 (`SubmitA2uiAction`) | [S6](LAYOUT.md) (S6.k4) | done (plan 462) | not started — plan 397 on hold; spec binds the future app | Plan 462. Fixtures `hub-event-turn-upserted-a2ui-question.json`, `hub-submit-a2ui-action-args.json`. Errors: `unknown_surface`, `not_question_bound`, `already answered`, `checks_failed` |
| F51 | A2UI built-in funcs from ActionButton/Link/LinkCard/EntityCard/Citation/Video: `open_plan:` (plan sheet), `open_scratch:` (scratch sheet), `open_file:` (file viewer), `open_folder:` (directory sheet; never the OS file manager), `open_url:` (browser intent), routed through plan 464's func router and viewers; PC-only actions disabled with the PC icon | — (reuses C28–C31) | [S6](LAYOUT.md), [S13](LAYOUT.md) | done (plan 462) | not started — plan 397 on hold; spec binds the future app | Plan 462. The server stays authoritative; the client lexical check is defence in depth |
| F53 | Meta panel **Questions (N)** tab (after Plans): the Meta root's open question cards, oldest first; each row has the title, a short message preview and the posted time; tap answers inline with the same question card as the chat (S7: choices, multi-select, custom answer, submit); "Show in chat" closes the panel and scrolls the chat to that turn; the row disappears after an answer (also when answered elsewhere) and the count updates live from `TurnUpserted` pushes | C38 (`ListPendingQuestions`; additive, `api` stays 1), C11 (`AnswerQuestion`) | [S10](LAYOUT.md) (S10.g) | done | todo | Fixture `hub-pending-questions.json`. No new bus topic: pushes arrive on `Topics.session(id)`. An old server without C38 shows an empty tab |
| F54 | Meta root: dragging from the start (left) screen edge opens the work directory drawer (S11), same as the S6.a.menu button; the edge strip also claims the system back gesture there; other screens keep normal back-swipe; system back still closes the open drawer | — (client-only) | [S11](LAYOUT.md), [S6](LAYOUT.md) (S6.a.edge) | done | todo | iOS: the interactive-pop edge gesture and a drawer edge drag compete; pick one for the Meta root. Android: 32 × 200 dp strip with `systemGestureExclusion` (200 dp system cap per edge) |
| F52 | A2UI work-dir media: Image / ImageGallery / AudioPlayer / LocalVideo paths via `@media` tokens decorated into `TurnDto.a2ui` on plan 464's streaming path (1080 px rendition + phone cache, Range-streamed audio/video, no download); `@mediaError` shows the card text; Model3D info card with disabled "Open on PC" | C37 (`@media` / `@mediaError` inside C34), C32 | [S6](LAYOUT.md), [S13](LAYOUT.md) | done (plan 462) | not started — plan 397 on hold; spec binds the future app | Plan 462. Remote http(s) media is never loaded (desktop parity); tokens are per-device and short-lived |
| F53 | AI message marker: assistant messages have no bubble, so each gets 12 dp vertical margin and a small low-contrast robot icon on the right (content description "Sent by AI"); user bubbles unchanged. A2UI containers (Tabs content, Card, Column, Section, Grid/GridItem, Stat, Table family) fill the width their parent gives them; a Table shares the width between columns by content weight (min 80 dp) and wraps `_`-tokens at `_` | — | [S6](LAYOUT.md) (S6.d3, S6.d3a) | done | todo (no iOS app yet) | Android only until the iOS app exists |
| F54 | Composer rework: one rounded pill with Attach, a borderless 1-to-6-line field and Send/Stop inside it (48 dp targets, bottom aligned, filled accent send circle, muted when empty); model picker is a quiet text row above the pill. Message action buttons (S6.d10) form an equal-size grid (1-3 columns, same width and height, 2-line centred labels); markdown inline code wraps after `_` `/` `,` | - | [S6](LAYOUT.md) (S6.f) | done | todo (no iOS app yet) | Android only until the iOS app exists |
| C39 | Pairing request accepts `platform` `"desktop"` (another desktop pairing with this PC) | C39 (`POST /api/remote/auth/requests`) | — | todo (desktop-only consumer) | todo (desktop-only consumer) | Plan 468. Mobile never sends it; server-side only. Fixture `auth-request-body-desktop.json` |
| C40 | Scratch file list: `ListScratchFiles(workDirectoryId)` plus `ScratchChanged(workDirectoryId, [ScratchFileSummaryDto])` push on a Meta root subscription | C40 | — | todo (desktop-only consumer) | todo (desktop-only consumer) | Plan 468. Mobile reads single files through `GetScratchFile` (C29) and ignores the push. Fixtures `hub-scratch-files.json`, `hub-event-scratch-changed.json` |
| C41 | Agent todos: `GetSessionTodos(sessionId)` for a Meta root or any descendant (`not_meta_descendant` otherwise) | C41 | — | todo (desktop-only consumer) | todo (desktop-only consumer) | Plan 468. Mobile reads todo counts from `ListMetaAgents`. Fixture `hub-session-todos.json` |
| C42 | Stop agent: `StopAgent(sessionId)` stops a Meta root descendant recursively (the roster's "Cancel execution") | C42 | — | todo (desktop-only consumer) | todo (desktop-only consumer) | Plan 468. Fixture `hub-stop-agent-args.json` |

## A2UI component matrix

Plan 462, rule [rules_a2ui_mobile_parity.md](../rules/rules_a2ui_mobile_parity.md): one row per `DysonA2uiCatalog.Components` key (the guard `A2uiMobileParityTests.Parity_matrix_has_a_row_per_component` fails on a missing or extra row or an empty Android cell). Android values: `pending` (not built yet) / `done` / `partial: <reason + follow-up plan>`. iOS stays `todo` until the iOS app exists (plan 397 on hold; LAYOUT.md S6.k and its native rendering notes bind it). Mobile note = the mobile limit or fallback; desktop-only dependencies never fail silently.

| Component | Group | F-id | Android | iOS | Mobile note |
| --------- | ----- | ---- | ------- | --- | ----------- |
| `Accordion` | Layout | F48 | done | todo | — |
| `ActionButton` | Dyson | F51 | done | todo | `open_plan:` plan sheet, `open_scratch:` scratch sheet, `open_file:` file viewer, `open_folder:` directory sheet (not the OS file manager), `open_url:` browser intent; server stays authoritative |
| `Agenda` | Data | F48 | done | todo | — |
| `AreaChart` | Charts | F48 | done | todo | — |
| `AudioPlayer` | Media | F52 | done | todo | `path` Range-streamed over the pinned client, seekable, never downloaded; unplayable shows "Can't play on phone"; public http(s) `url` plays after the user presses play |
| `Avatar` | Data | F48 | done | todo | Initials circle + status dot; image never loaded (desktop parity) |
| `AvatarGroup` | Data | F48 | done | todo | Overlapped initials, +N |
| `Badge` | Text | F48 | done | todo | — |
| `BarChart` | Charts | F48 | done | todo | x labels skipped/rotated when crowded |
| `Blockquote` | Text | F48 | done | todo | — |
| `Bold` | Text | F48 | done | todo | — |
| `Box` | Layout | F48 | done | todo | — |
| `Button` | Inputs | F50 | done | todo | Needs a question-bound surface (as on desktop); otherwise disabled with the "Answer in the desktop" note; tap sends `SubmitA2uiAction`; disabled while `@checks` fail |
| `Caption` | Text | F48 | done | todo | — |
| `Card` | Layout | F48 | done | todo | — |
| `Carousel` | Layout | F48 | done | todo | visibleItems capped at 2 on phone; swipe + dots |
| `CarouselItem` | Layout | F48 | done | todo | — |
| `CarouselMediaItem` | Layout | F48 | done | todo | Placeholder card (title, caption, alt); the url is never loaded (desktop parity) |
| `Chart` | Charts | F48 | done | todo | Port of the chart geometry (shared a2ui-chart-cases.json); height clamped 120..480; tap shows the value label; contentDescription from the geometry description |
| `CheckBox` | Inputs | F49 | done | todo | — |
| `ChoicePicker` | Inputs | F49 | done | todo | — |
| `Citation` | Media | F51 | done | todo | Index chip; url goes through the func router |
| `Code` | Text | F48 | done | todo | Plain monospace, no highlighting |
| `CodeBlock` | Text | F48 | done | todo | Plain monospace, no highlighting |
| `Column` | Layout | F48 | done | todo | — |
| `ComparisonTable` | Data | F48 | done | todo | Feature column frozen, options scroll horizontally |
| `DataTable` | Data | F48 | done | todo | Search field (searchable) and paging (pageSize) |
| `DateTimeInput` | Inputs | F49 | done | todo | Material date/time picker dialogs, min/max enforced, writes ISO |
| `DirectoryView` | Dyson | F51 | done | todo | Inline list from `ListWorkDirectoryEntries`; tap folder navigates, tap file opens the viewer; "Show all" opens the directory sheet; "Open in Explorer" disabled (PC only) |
| `Divider` | Layout | F48 | done | todo | Horizontal or vertical divider |
| `EntityCard` | Media | F51 | done | todo | At most 3 action buttons through the func router |
| `Favicon` | Media | F48 | done | todo | Domain initial circle; no network |
| `FlashcardFlip` | Overlay | F48 | done | todo | Tap flips the card |
| `Flow` | Layout | F48 | done | todo | — |
| `FlowItem` | Layout | F48 | done | todo | Same as GridItem; rowSpan ignored |
| `Form` | Inputs | F49 | done | todo | — |
| `Gauge` | Charts | F48 | done | todo | — |
| `Grid` | Layout | F48 | done | todo | Effective columns = min(columns, width / max(minChildWidth, 120 dp)); 4 columns become 2 at 360 dp |
| `GridItem` | Layout | F48 | done | todo | rowSpan is ignored on phone (content kept); span maps to a width fraction |
| `Heading` | Text | F48 | done | todo | — |
| `Icon` | Media | F48 | done | todo | Fixed icon map (names in a2ui-catalog.json `icons`); unknown name falls back to a generic icon |
| `Image` | Media | F52 | done | todo | `path` via `@media` token (1080 px rendition, phone cache, tap opens zoom viewer); `url` placeholder only, never fetched; at most 20 MB server cap |
| `ImageGallery` | Text | F52 | done | todo | Path images via `@media` token, streamed 1080 px rendition + phone cache; one slide with title band, caption, Previous / "n / N" / Next (clamped) and swipe; public https urls load only after the per-gallery "Load N remote images (host, +N hosts)" tap (private hosts and http never); tap opens the full-screen viewer on that slide (swipe, wrapping Previous / Next, pinch and double-tap zoom); gallery height clamped to 60% of the screen |
| `ImageGrid` | Text | F48 | done | todo | Placeholder grid (same as desktop) |
| `Italic` | Text | F48 | done | todo | — |
| `Kbd` | Text | F48 | done | todo | — |
| `KeyValueList` | Data | F48 | done | todo | Columns capped at 1 below 600 dp |
| `Label` | Text | F48 | done | todo | `for` is ignored |
| `LineChart` | Charts | F48 | done | todo | Tap shows a value (no hover) |
| `Link` | Text | F51 | done | todo | Tap goes through the func router (`open_url:` opens the browser intent); `javascript:` never reaches it |
| `LinkCard` | Media | F51 | done | todo | Card opens `open_url`; image/favicon never loaded |
| `List` | Layout | F48 | done | todo | Horizontal list scrolls; non-lazy, at most 200 template items |
| `ListItem` | Data | F48 | done | todo | — |
| `LocalVideo` | Dyson | F52 | done | todo | Info card with play button; Range-streamed in the viewer; unplayable shows "Can't play on phone" + PC icon; no thumbnail |
| `Map` | Data | F48 | done | todo | No tiles (same as desktop): Canvas equirectangular plot + marker list; tap selects a row |
| `Markdown` | Text | F48 | done | todo | Links inert, images as alt text (desktop parity) |
| `Math` | Text | F48 | done | todo | TeX source shown as monospace text |
| `Modal` | Overlay | F48 | done | todo | Bottom sheet, not a centred dialog; maxWidth ignored |
| `Model3D` | Dyson | F52 | done | todo | Info card (title, file, size, format); "Open on PC" disabled with the PC icon; no in-app 3D and no download |
| `PieChart` | Charts | F48 | done | todo | At most 24 slices (desktop cap); donut via innerRadius |
| `PipelineRun` | Dyson | F48 | done | todo | Server snapshot via `GetPipelineCard`, polled every 10 s while active and visible; run url through the func router |
| `Popover` | Overlay | F48 | done | todo | Tap on the trigger opens the content popup |
| `PopoverContent` | Overlay | F48 | done | todo | — |
| `PopoverTrigger` | Overlay | F48 | done | todo | — |
| `Pressable` | Inputs | F50 | done | todo | Same as Button |
| `Progress` | Data | F48 | done | todo | — |
| `PulseIndicator` | Overlay | F48 | done | todo | Static when system animations are off |
| `QuestionSlot` | Dyson | F50 | done | todo | Embeds the native question card for `embeddedQuestions[id]`; withdrawn shows "Question withdrawn."; standalone card hidden via `questionEmbedded` |
| `Quote` | Text | F48 | done | todo | — |
| `RadialProgress` | Data | F48 | done | todo | — |
| `Radio` | Inputs | F49 | done | todo | — |
| `RadioGroup` | Inputs | F49 | done | todo | — |
| `Rating` | Data | F48 | done | todo | Star icons with a Canvas half star |
| `Row` | Layout | F48 | done | todo | Wider than the screen: horizontal scroll; gap/padding 0..12 map to a 4 dp scale |
| `Section` | Layout | F48 | done | todo | — |
| `SegmentedControl` | Inputs | F49 | done | todo | More than 4 options become scrollable chips |
| `Select` | Inputs | F49 | done | todo | Plain dropdown menu |
| `ShimmerText` | Text | F48 | done | todo | Static when system animations are off |
| `Slider` | Inputs | F49 | done | todo | — |
| `Spacer` | Layout | F48 | done | todo | size x 4 dp |
| `Sparkline` | Charts | F48 | done | todo | — |
| `Stat` | Data | F48 | done | todo | — |
| `StatGroup` | Data | F48 | done | todo | — |
| `Strikethrough` | Text | F48 | done | todo | — |
| `SubagentTasks` | Dyson | F48 | done | todo | Derived from the C21 agent tree; "Agent #N not found." / "Agent #N was stopped."; tap opens the agent log |
| `Table` | Data | F48 | done | todo | Horizontal scroll, at most 200 rows rendered non-lazily; cellComponents as nodes |
| `TableCell` | Data | F48 | done | todo | rowSpan ignored on phone (text kept); colSpan as width multiple |
| `TableRow` | Data | F48 | done | todo | Rows render in the same grid as Table |
| `TableSection` | Data | F48 | done | todo | Rows render in the same grid as Table |
| `Tabs` | Layout | F48 | done | todo | — |
| `TagList` | Data | F48 | done | todo | — |
| `Text` | Text | F48 | done | todo | Variant h1 capped to the phone type ladder |
| `TextArea` | Inputs | F49 | done | todo | — |
| `TextField` | Inputs | F49 | done | todo | longText multi-line, number numeric keyboard, obscured password mask; check messages after dirty |
| `Timeline` | Data | F48 | done | todo | — |
| `Title` | Text | F48 | done | todo | — |
| `Tooltip` | Text | F48 | done | todo | Long-press tooltip (no hover on a phone) |
| `TreeDiagram` | Dyson | F48 | done | todo | Compose port of the tree layout; horizontal flow scrolls in 2D |
| `Underline` | Text | F48 | done | todo | — |
| `Video` | Media | F51 | done | todo | Link card to `open_url` |
| `VideoEmbed` | Text | F51 | done | todo | Link card; thumbnail never loaded |

**iOS todo:** an XCTest twin of `A2uiMobileParityTests` (decode `a2ui-catalog.json`, run `a2ui-binding-cases.json` / `a2ui-chart-cases.json` against the Swift ports, render every `a2ui-component-examples.json` entry) lands with the iOS app (plan 397).
