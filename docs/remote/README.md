# Remote device access

Opt-in **Remote Device Access** for the desktop harness: a separate LAN-facing server (HTTPS controllers plus one SignalR hub), mDNS/DNS-SD advertising, and device pairing with an Allow/Deny modal on the desktop. The Android and iOS clients in [`mobile/`](../../mobile/README.md) use it to list work directories and sessions, follow live conversations, send prompts and answer question cards.

- The Blazor UI stays on loopback and is never exposed on the LAN.
- Off by default. Local hosting mode only (not available in Cloud, see [cloud-hosting.md](../storage/cloud-hosting.md)).
- Everything ships inside the existing desktop app: no new project, no NuGet package.
- Implementation status: the desktop server (persistence, pairing UI, mDNS, hub) shipped with plan 399; the Android and iOS apps follow plans 398 and 397. This page is the contract and feature doc. Mobile parity rules: [rules/rules_mobile_parity.md](../../rules/rules_mobile_parity.md).

**The Contract section below is the source of truth for the Android and iOS plans.** Any change bumps `api` and edits this section first.

## Contract (final, API version 1)

### Discovery (mDNS / DNS-SD)

- Service type `_dysonharness._tcp`, domain `local.`. The instance name is the display name from settings (default `Environment.MachineName`). On a name conflict the OS responder renames it, so clients key on `id`, never on the name.
- The port comes from the SRV record (default **47100**, configurable). It is not in TXT.
- TXT keys (all lowercase ASCII):
  - `id`: stable install id, a GUID "D" string from app setting `remote_install_id`.
  - `name`: display name, UTF-8, at most 63 bytes.
  - `ver`: app version (`DysonAppVersionInfo.Local.Version`).
  - `api`: `1`.
  - `tls`: `1`.
  - `fp`: lowercase hex SHA-256 of the server certificate DER (64 chars).
- Clients must also offer **manual entry** (`host:port`). Discovery can be blocked (guest Wi-Fi, AP isolation, Linux/CLI host with no advertiser).

### Versioning

- The API version is only ever read from TXT `api` and from `GET /api/remote/info` `api`. It is an integer major version (v1 = `1`).
- A client refuses a server whose `api` differs from the major version it implements, and shows "Update Dyson Harness or this app".
- There is no `X-Dyson-Api` header and no `426 Upgrade Required` (YAGNI). Additive changes (new optional fields, new hub methods or events) do not bump `api`. Clients ignore unknown JSON fields and unknown hub events.
- Narrowing the `ListSessions` result set (at most one Meta Agent root) did **not** bump `api`: no field or method changed, the DTO shape is the same, and clients already accept any number of rows, so v1 apps work unchanged. Only a change that breaks a v1 client's parsing or call shape bumps `api`.

### Transport

- **HTTPS only**, self-signed server certificate. Clients do not use CA validation. They accept the server only if the SHA-256 of the presented leaf certificate DER equals the pinned fingerprint, compared case-insensitively.
  - Before pairing, the pin comes from TXT `fp`, or from `GET /api/remote/info` for manual entry, where the user confirms the fingerprint shown in desktop settings (trust on first use).
  - After pairing, the pin is stored with the token and never replaced silently. A changed fingerprint makes the client show "server identity changed, re-pair".
- Hostname is not verified (clients connect by IP or `.local` host). Pinning replaces it.
- Consequences: no cleartext anywhere.
  - Android needs no `cleartextTrafficPermitted`. It uses a custom `X509TrustManager` (plus a `HostnameVerifier` that accepts because pinned) on its OkHttp client.
  - iOS sets only `NSAllowsLocalNetworking = YES` (no arbitrary loads, no cleartext); the key stays until a device run with it removed proves it unnecessary (validation log in `mobile/ios/README.md`). (Since iOS 17, ATS blocks connections to raw IP addresses by default, and clients connect to raw LAN IPs.) It does pinning in `URLSessionDelegate` `urlSession(_:didReceive:completionHandler:)` on `serverTrust`. iOS still needs `NSLocalNetworkUsageDescription` + `NSBonjourServices = [_dysonharness._tcp]`.
- JSON is camelCase UTF-8. Timestamps are ISO-8601 UTC strings with a `Z` suffix. Errors are `application/problem+json` (`{ type, title, status, detail }`).

### HTTP endpoints (remote host only)

| Method + path | Auth | Request | Response |
|---|---|---|---|
| `GET /api/remote/info` | none | | `200 { id, name, ver, api: 1, fingerprint }` |
| `POST /api/remote/auth/requests` | none | `{ deviceName, platform, appVersion }`. `deviceName` 1-64 chars with no control chars. `platform` is `"android"`, `"ios"` or `"desktop"` (C39: another desktop pairing with this PC). `appVersion` at most 32 chars. | `201 { ticketId, pairingCode, pollAfterMs: 2000, expiresInMs: 300000 }`. `400` on invalid input. `429` (with `Retry-After`) when rate-limited or when 3 requests are already pending. When remote access is disabled the listener is not running, so the connection is refused (no `503`). |
| `GET /api/remote/auth/requests/{ticketId}` | none (the ticket is the secret) | | `200 { status, retryAfterMs?, token?, deviceId? }`. `404` for an unknown, cancelled or already-delivered ticket. `429` if polled faster than once per second. |
| `DELETE /api/remote/auth/requests/{ticketId}` | none (the ticket is the secret) | | `204`. The phone cancels its own request while it is `pending`; the desktop modal closes via the bus event. Later polls return `404`. Returns `404` if the ticket is unknown or already terminal. |
| `GET /api/remote/me` | bearer | | `200 { deviceId, name, platform, createdUtc }`. `401` if revoked or invalid. |
| `DELETE /api/remote/me` | bearer | | `204`. The device unpairs itself (revokes its token). |
| `POST /api/remote/uploads?fileName=` | bearer | Raw file bytes (`application/octet-stream`), streamed, at most 25 MB. `fileName` is the leaf name (the server keeps only the sanitized leaf). | `201 { uploadId, fileName, size }`. `400` `bad_name` / `empty_file`, `413` `too_large`, `429` when rate-limited, `401` without bearer. A 9th staged upload for the same device evicts that device's oldest one. An old desktop answers `404`. See [C33](#c33-share-to-dyson-uploads). |

Poll `status` values:
- `pending` (with `retryAfterMs: 2000`): poll again after that delay.
- `denied`: terminal. Show "request denied".
- `expired`: terminal. Nobody answered within 5 minutes, or an accepted token was not collected within 5 minutes. Start a new request.
- `accepted` (with `token` and `deviceId`): terminal. **The token is minted at this moment and returned exactly once.** Any later poll of the same ticket returns `404`.

Ticket and token details:
- `ticketId`: 32 random bytes, base64url without padding (43 chars, 256-bit). The server stores only its SHA-256.
- `pairingCode`: 6 digits. The phone shows it, and the desktop Allow/Deny modal shows the same code next to the device name. The user checks they match. This blocks a LAN attacker who submits a look-alike device name at the same moment.
- `token`: a **single opaque bearer string**, `dyson1.{tokenId}.{secret}`. `tokenId` is 16 random bytes and `secret` is 32 random bytes, both base64url.
  - Why one string: clients store and send one secret (Keystore / Keychain) and never parse it.
  - The `tokenId` prefix gives the server an indexed lookup, and only `secret` is compared, as a hash.
- The token never expires on its own. It ends on Revoke (desktop) or `DELETE /api/remote/me`.

Rate limits (ASP.NET Core `AddRateLimiter`, per remote IP):
- `POST` auth requests: 5 per minute.
- Polls: 1 per second per ticket.
- Failed bearer auth: 10 per minute.
- At most 3 pending requests overall.
- At most 3 hub connections per device.
- `POST /api/remote/uploads` (C33): 30 per minute per device (partitioned by the `deviceId` claim; authentication runs before the rate limiter).

### SignalR hub `/hubs/remote` (v1)

- **Auth:** an `Authorization: Bearer <token>` header on **every** request, including `POST /hubs/remote/negotiate` and the WebSocket upgrade `GET`. Both mobile clients send the header. The `access_token` query parameter is accepted only as a fallback for clients that cannot set upgrade headers.
- **Transport:** WebSockets only, JSON hub protocol. The server accepts **both** modes:
  - With negotiate: the Android SignalR Java client always negotiates.
  - With `skipNegotiation` (a direct WebSocket to `wss://host:port/hubs/remote`, then the `{"protocol":"json","version":1}\u001e` handshake): the iOS hand-written client. A desktop client (C39) does the same: `skipNegotiation` WebSockets plus a bearer header, like iOS.
  - Server config: `HttpConnectionDispatcherOptions.Transports = WebSockets` only.
- **Auth failures** on negotiate and on the WebSocket upgrade return a readable `401` with `application/problem+json` before any upgrade. The `title` is `invalid_token` (missing, malformed or unknown) or `revoked`. Clients treat `revoked` as "wipe token, show re-pair". An already-open connection gets `Revoked()` and is then aborted.
- Keep-alive is 15 s and the client timeout is 30 s, the server defaults.

Client to server (invocations; results are DTOs or a `HubException` message):
- `GetServerInfo()` returns `{ id, name, ver, api }`.
- `ListWorkDirectories()` returns `[{ id, name, path, lastOpenedUtc }]`.
- `ListSessions(workDirectoryId)` returns root sessions, with **at most one** Meta Agent root:
  - `[{ id, title, agentMode, status, isMetaAgent, isBusy, queuedCount, lastActivityUtc }]`.
  - Every non-Meta root session is returned unchanged. The single Meta Agent root (`isMetaAgent` true) is the one the desktop Meta page uses: newest `lastActivityUtc`, then newest created, then id, regardless of status (an idle root is listed). Older Meta roots (legacy duplicates) are not listed but stay reachable by id through `GetConversation`, `SendPrompt` and `Subscribe`.
  - Order: `lastActivityUtc` descending, then created descending, then id. The server does not pin Meta first; a client may pin it locally. Clients must not assume a Meta row exists or that more than one can appear.
- `GetConversation(sessionId, beforeTurnId?, sinceTurnId?, limit = 50)` returns `{ turns: [TurnDto], hasMore }`, oldest first, in session order. Pass at most one cursor.
  - Neither cursor: the newest `limit` turns.
  - `beforeTurnId`: older history, exclusive.
  - `sinceTurnId`: **catch-up**, inclusive. It returns that turn and every newer one. `hasMore` true means call again with the last returned id.
  - An unknown cursor id is a `HubException` `unknown_turn`; the client then reloads with no cursor.
- `Subscribe(sessionId)` / `Unsubscribe(sessionId)`: joins or leaves the push group for that session. Any number of subscriptions, capped at 10.
- New in plan 446 (additive, see [Mobile improvements](#mobile-improvements-additive-plan-446)): `SendPromptWithImages(sessionId, text?, clientMessageId?, images)` (C23), `GetSessionModel(sessionId)` and `SetSessionModel(sessionId, slug, effort?)` (C24), `OpenMetaSession(workDirectoryId)` (C25).
- New in plan 463 (additive): `GetToolCall(sessionId, turnId, callId)` (C27) returns one tool call's full arguments and result. See [C27](#c27-tool-call-log-classic-sessions).
- New in plan 464 (additive): `GetScratchFile(workDirectoryId, scratchId)` (C29), `GetWorkFile(workDirectoryId, relativePath)` (C30), `ListWorkDirectoryEntries(workDirectoryId, relativePath)` (C31), plus the HTTP media endpoint `GET /api/remote/media/{token}` (C32). See [File viewer](#c28-c32-message-actions-and-file-viewer).
- New in plan 465 (additive): `SendPromptWithUploads(sessionId, text?, clientMessageId?, uploadIds)` (C33) sends a prompt with files staged through `POST /api/remote/uploads`. See [C33](#c33-share-to-dyson-uploads).
- New in plan 462 (additive): `TurnDto.a2ui?` / `questionEmbedded?` (C34, C34b), `SubmitA2uiAction(sessionId, turnId, surfaceId, sourceComponentId, localModel)` (C35), `GetPipelineCard(sessionId, turnId, componentId)` (C36) and per-device `@media` on surfaces (C37). See [C34-C37](#c34-c37-a2ui-surfaces).
- New with the Questions tab (additive): `ListPendingQuestions(sessionId)` (C38, see [Meta panel](#meta-panel-additive)). Desktop-only follow-up: `ListPendingUserQuestions(sessionId)` (C43) and `DismissPendingQuestion(sessionId, questionId)` (C44).
- New with the Meta HUD (additive, plan 522): `GetMetaHud(sessionId)` (C45) and the `MetaHudChanged` push, see [Meta panel](#meta-panel-additive). Only the desktop remote page consumes them so far.
- New with desktop presence (additive): the `DesktopActive` push (C46), see Server to client below. Android and iOS consume it.
- New with remote workdir mode (additive, plan 468): `ListScratchFiles(workDirectoryId)` (C40, see [Meta panel](#meta-panel-additive)), `GetSessionTodos(sessionId)` (C41) and `StopAgent(sessionId)` (C42, see [Agent todos and stop](#c41-c42-agent-todos-and-stop)) and `platform` `"desktop"` on pairing (C39). Only the desktop client consumes them; Android and iOS ignore them.
- `SendPrompt(sessionId, text, clientMessageId?)` returns `{ turnId, queued, clientMessageId? }`.
  - `text` is 1 to 20,000 chars. The prompt is queued if the session is busy.
  - `clientMessageId` is an optional client-generated UUID string, at most 64 chars. The server echoes it as `TurnDto.clientMessageId` on the turn created for this prompt (the user item: that turn's `instruction`). It appears in every `TurnUpserted` and `GetConversation` result for that turn, so the client can replace its optimistic bubble.
  - `ponytail:` echo is in-memory in the desktop process (bounded map, last 1,000). After a desktop restart, `GetConversation` returns that turn without `clientMessageId`. Clients also match by `turnId` from the `SendPrompt` result.
  - **Session comment messages (F40).** The mobile Meta chat sends comments on chat bubbles as a plain `SendPrompt` to the Meta root (same rules as F39: no new method, DTO or endpoint, `api` stays 1, one message per batch, LF line endings, a busy root queues it, 20,000-char limit for the whole message). The canonical formatter is `DysonMetaSessionComments.FormatPrompt`; the desktop Meta chat uses it too:
    - A heading line ``# Session comments on `metasession:{sessionId}` `` (`sessionId` is the Meta root id, lowercase `D` GUID), a blank line, then the fixed note `DysonMetaSessionComments.Note`.
    - For each comment, in the order added (not regrouped by turn): a blank line, ``**Turn:** `{turnId}` · {from}``, a blank line, `**On:** {excerpt}`, a blank line, the comment text; each item after the first is preceded by a blank line and a `---` line. The message ends with a newline.
    - `turnId` is the `TurnDto.id` of the bubble. `from` is `user` for an `instruction` or `comments[]` bubble and `Meta Agent` for an `assistantText` bubble. `excerpt` and the comment text follow the F39 rules.
    - The agent resolves a user turn through the `[turnId=…]` header in its history, and its own post through the `turnId` returned by the `PostConversationMessage` / `PostUserQuestion` / `RenderA2ui` call that posted it.
    - Fixture: [`mobile/contract-fixtures/v1/session-comment-message.json`](../../mobile/contract-fixtures/v1/session-comment-message.json). The Harness test `FormatPrompt_matches_mobile_session_comment_fixture` checks it against the C# formatter; both apps check it against their port.
  - **Plan comment messages (F39).** The mobile plan sheet sends comments on a Meta plan as a plain `SendPrompt` to the Meta root. There is no new method, DTO or endpoint, and `api` stays 1. One message per batch, in the order the comments were added, built exactly like the desktop `DysonFileViewerComments.FormatPrompt` (with LF line endings; the desktop uses the OS newline):
    - A heading line ``# Plan comments on `metaplan:{planId}/{slug}.md` ``. `slug` is the plan title lowercased, keeping ASCII letters and digits, with each run of space, `-`, `_` or `.` as one `-` (none leading or trailing), other characters dropped, and `plan` when empty.
    - A blank line, then `Plan {planId} can be edited in place with EditMetaPlan (ReadMetaPlan first for the exact text). Apply small fixes yourself; relay substantive revisions to the authoring drone. Do not ask for a new plan.`
    - For each comment: a blank line, `**On:** {excerpt}`, a blank line, the comment text, each comment after the first preceded by a blank line and a `---` line. The message ends with a newline.
    - `excerpt` is the selected text trimmed, `\r\n` and `\n` folded to a space, cut to 120 UTF-16 chars. The comment text is trimmed (inner newlines kept).
    - A busy Meta root queues the message like any prompt; the batch is handled after the current turn. The 20,000-char limit applies to the whole message.
    - Fixture: [`mobile/contract-fixtures/v1/plan-comment-message.json`](../../mobile/contract-fixtures/v1/plan-comment-message.json). The Harness test `FormatPrompt_matches_mobile_plan_comment_fixture` checks it against the C# formatter; both apps check it against their port.
  - **Plan build message (F55).** The mobile plan sheet's Build button starts a build exactly like the desktop Build button: a plain `SendPrompt` to the Meta root with the text of `DysonMetaPlanDisplayPath.FormatBuildPrompt` (the local desktop sends it through `DysonUiHost.PromptMetaPlanBuildAsync`, the desktop remote Meta page through `SendPrompt`). No new method, DTO or endpoint; `api` stays 1. The Meta Agent then calls `BeginBuildPlan`, which spawns the build drone, sets the plan `Building` and publishes `PlansChanged`.
    - Text: ``Begin build of plan `{planId}` ({title}). Call BeginBuildPlan with that planId.`` where `title` is the plan title trimmed, `Untitled` when null or blank.
    - Shown only when `DysonMetaPlanDisplayPath.CanBuild` holds: the status is not `Building` (any other status, unknown values included, may build) and the Meta root can take a message (connected).
    - Fixture: [`mobile/contract-fixtures/v1/plan-build-message.json`](../../mobile/contract-fixtures/v1/plan-build-message.json). The Harness test `FormatBuildPrompt_matches_mobile_plan_build_fixture` checks it against the C# formatter; both apps check it against their port.
- `CancelPrompt(sessionId)`.
- `AnswerQuestion(sessionId, questionId, selected: string[], customText?)` answers a Meta `PostUserQuestion` card.

Server to client:
- `TurnUpserted(sessionId, TurnDto)`: a new turn, or a changed live turn. Coalesced to at most one every 250 ms per turn, as a full snapshot (no deltas). **Idempotent:** a snapshot with the same `id` replaces the earlier one, so duplicates and replays are harmless.
- **Reconnect catch-up:** there is no per-event `seq`. After any (re)connect the client:
  1. calls `Subscribe(sessionId)` first, so no update is lost in between;
  2. calls `GetConversation(sessionId, sinceTurnId: X)`, where X is the id of the oldest turn it holds with no `completedUtc` (an in-flight turn may have changed), otherwise its newest turn id;
  3. applies the results and any `TurnUpserted` by id-replace.
- `SessionStatus(sessionId, { status, isBusy, queuedCount })`.
- `MetaAgentsChanged(sessionId, { agents })` (C21): the full agent tree of a Meta root. Sent only to a client subscribed to that Meta root. See [Meta panel](#meta-panel-additive).
- `PlansChanged(workDirectoryId, [PlanDto])` (C22): the full plan list of the Meta root's work directory. Same subscription. See [Meta panel](#meta-panel-additive).
- `ScratchChanged(workDirectoryId, [ScratchFileSummaryDto])` (C40): the full scratch file list (no bodies) of the Meta root's work directory. Same subscription. See [Meta panel](#meta-panel-additive).
- `MetaHudChanged(sessionId, MetaHudDto?)` (C45): the Meta root's HUD, or null when cleared. Same subscription. See [Meta panel](#meta-panel-additive).
- `DesktopActive(active: bool)` (C46): whether someone is using Dyson on the host PC right now, i.e. a Dyson desktop window or a `localhost` browser tab of the host's own UI is visible and focused. Sent to **every** authenticated connection, subscribed or not:
  - once right after the connection registers (the current value, so a late connect starts correct), then
  - on every change (transitions only; never repeated with the same value).
  - The host counts a window active while it is focused and visible and its page heartbeat (every 10 s) is fresh; 30 s without one, a closed window or a lost circuit counts as inactive. It is `false` when the host process starts.
  - Clients keep the value per host and reset it to `false` on disconnect. While it is `true` they still post attention notifications (F37) but **silently** (no sound, no vibration; F63). There is no setting. A remote desktop client viewing this host from another PC runs on its own server and does not count.
  - Older clients ignore the unknown event. Fixture `hub-event-desktop-active.json`.
- `Revoked()`: sent just before the server aborts the connection. The client wipes its token.

`TurnDto` fields:
- `{ id, kind, instruction, assistantText, title, startedUtc, completedUtc?, toolCallCount, clientMessageId?, question?, imageCount?, comments?, images?, toolCalls?, interimTexts?, actions? }`.
- `actions?` (C28) is `[{ label, func, runsOn }]` on root Meta turns that carry message action buttons. See [C28](#c28-c32-message-actions-and-file-viewer).
- `toolCalls?` and `interimTexts?` (C27) are sent for classic sessions only (not a root Meta session) and omitted when empty. See [C27](#c27-tool-call-log-classic-sessions).
- `imageCount?` (C23) is the number of images attached to the turn; omitted when 0.
- `images?` (additive, `api` stays 1) is `{ fileName, url? }[]`, one per attached image in `imageCount` order, omitted when there are none. `url` is the presigned HTTPS GET URL (file storage, e.g. an S3 or storage.googleapis.com link) and is omitted when the image has none or it has expired; clients load it directly (not through the pinned host client) and fall back to the `imageCount` chip when it is missing or fails. Image bytes are still never sent over the hub.
- `comments?` (C26) is `string[]`, root Meta session only, omitted when empty: the user comments injected while that turn ran, oldest first, plain text. Each is shown as a user bubble after the turn's `instruction` bubble (see [Mobile improvements](#mobile-improvements-additive-plan-446)).
- `question` is `{ id, question, choices[], multiSelect, allowCustomAnswer, answer?: { selected[], customText?, answeredUtc } }`.
- `kind` is the `DysonAgentTurnKind` name as a string. Clients render unknown kinds as plain text.
- v1 has **no** pending-questions count (on `ListSessions`, `SessionStatus` or elsewhere). Pending questions show as a `question` without an `answer`. A Meta root's open cards are listed by `ListPendingQuestions` ([C38](#meta-panel-additive)).

### Meta panel (additive)

The Meta panel shows a Meta root's agents and its work directory's plans. It is **additive**: `api` stays 1, old clients ignore the new events, and the panel is read-only. Every argument is positional. Null fields are omitted.

**Agents (C21)**
- `ListMetaAgents(sessionId)` returns `{ agents: [AgentNodeDto] }`. It fails with a `HubException` `not_meta_session` when `sessionId` is not a Meta root.
- `AgentNodeDto` is `{ id, subagentId, agentMode, title?, status, isRunning, modelLabel?, activity?, todoDone?, todoTotal?, children[] }`:
  - `id`: the persistence GUID (lowercase).
  - `subagentId`: an integer. Clients show it as `#id`.
  - `agentMode`: a string. Clients map it to an icon: drone, explore, review (a name ending in `Review`) or other.
  - `status`: the `DysonSessionStatus` name (`Active`, `Completed`, `Stopped`, `Failed`, `Interrupted`, `Blocked`). Clients render an unknown value as raw text.
  - `isRunning`: true when `status` is `Active`.
  - `modelLabel?`: `Alias · Provider / slug`. Live agents only.
  - `activity?`: one line. While running, it is the latest step title. Otherwise it is a preview (200 chars) of the last report. Live agents only.
  - `todoDone?`, `todoTotal?`: live agents only, and only when `todoTotal` is above 0.
  - `children`: the same shape, always present (may be empty).
- Order:
  - The top level is newest first (`subagentId` descending), like the desktop rail.
  - `children` are in ascending `subagentId` order.
  - The tree goes down to depth 8. Voice sidecars and deleted rows are excluded.
- Agents that are not loaded (finished in an earlier app run) have no `modelLabel`, `activity` or todo fields.
- The desktop local Meta page reads the same projection in process (`DysonRemoteSessionFacade.ListMetaAgentsAsync` + `SubscribeMetaPanelAsync`) and renders it with the shared `MetaAgentsList`, like the remote page.

**Plans (C22)**
- `ListPlans(workDirectoryId)` returns `[PlanDto]`.
  - Archived plans are included. They have `archivedUtc`.
  - Order: `updatedUtc` descending, then `id` descending.
  - An unknown work directory returns `[]`.
- `GetPlan(workDirectoryId, planId)` returns a `PlanDto` plus `markdown` (the plan body). It fails with a `HubException` `unknown_plan`. There is still no write call: mobile never edits a plan. Plan comments and the Build button are plain `SendPrompt` messages to the Meta root (see Plan comment messages (F39) and Plan build message (F55) under `SendPrompt`).
- `PlanDto` is `{ id, title, status, updatedUtc, archivedUtc?, buildAgentId? }`:
  - `id`: a JSON number (a 64-bit integer).
  - `status`: `Draft`, `Building`, `Completed` or `Stale`. Clients render an unknown value as raw text.
  - `buildAgentId?`: the GUID of the agent building the plan, while one is.

**Scratch files (C40)**
- `ListScratchFiles(workDirectoryId)` returns `[ScratchFileSummaryDto]`, newest `updatedUtc` first, then `id` descending. It fails with a `HubException` `unknown_work_directory` for an unknown work directory. Bodies are fetched with `GetScratchFile` (C29). Additive (`api` stays 1); an old server answers "method does not exist".
- `ScratchFileSummaryDto` is `{ id, title, updatedUtc, chars }`: `id` a JSON number (a 64-bit integer), `chars` the body length.
- Only the desktop client uses it (mobile has no scratch list); fixtures `hub-scratch-files.json` and `hub-event-scratch-changed.json`.

<a id="c41-c42-agent-todos-and-stop"></a>
**Agent todos and stop (C41, C42)**
- `GetSessionTodos(sessionId)` (C41) returns `[TodoDto]` for a **Meta root or any descendant of one**, in creation order. `TodoDto` is `{ taskCode, displayName, status, comments[], updatedUtc }`: `status` is `Pending`, `Ongoing` or `Complete`, `updatedUtc` is UTC. Errors (`HubException`): `unknown_session`, `not_meta_descendant` (a session that is not in any Meta agent's tree, for example a plain Work session). No new event: re-call it when `MetaAgentsChanged` reports a changed todo count.
- `StopAgent(sessionId)` (C42) stops a **descendant** of a Meta root and everything below it, the same as the desktop roster's "Cancel execution": queued prompts are dropped, running prompts cancelled, the agent is marked `Stopped` and persisted. Returns nothing; an agent that is already finished (or no longer live) is a success. Errors: `unknown_session`, `not_meta_descendant` (also for the Meta root itself: use `CancelPrompt` for that). The tree change arrives as `MetaAgentsChanged`.
- Both are additive (`api` stays 1); an old server answers "method does not exist". Only the desktop client uses them. Fixtures `hub-session-todos.json` and `hub-stop-agent-args.json`.

**Questions (C38)**
- `ListPendingQuestions(sessionId)` returns `[PendingQuestionDto]` for a **Meta root**; any other session fails with a `HubException` `not_meta_session`, an unknown one with `unknown_session`. It is additive (`api` stays 1); an old server answers "method does not exist".
- `PendingQuestionDto` is `{ turnId, message, postedUtc, question }`:
  - `turnId`: the chat turn that holds the card (the scroll target of "Show in chat").
  - `message`: the turn's full bubble text, trimmed (not truncated). May be empty.
  - `postedUtc`: the turn's start time (UTC).
  - `question`: the same `QuestionDto` as `TurnDto.question` (never has an `answer` here).
- It lists the unanswered, not withdrawn question cards (secure-data requests excluded; cards drawn inside an A2UI surface are included), **oldest first**.
- No new event. Live changes are the usual `TurnUpserted` on the subscribed session: a turn with an open `question` adds or replaces the row (by `question.id`), one with an `answer` or without a `question` removes it. A turn with `questionEmbedded` has no `question` on the wire, so re-list instead.
- Fixture: `hub-pending-questions.json`.

**Pending question rows (C43, C44)** (desktop client only; Android and iOS keep using C38)
- `ListPendingUserQuestions(sessionId)` (C43) returns `[PendingUserQuestionDto]` for a **Meta root**: the host's pending-question index, the same rows the host's own Questions list shows, **oldest first**, secure-data requests included. Errors: `not_meta_session`, `unknown_session`.
- `PendingUserQuestionDto` is `{ turnId, questionId, kind, message, question, choices, multiSelect, allowCustomAnswer, postedUtc, secureFields? }`:
  - `kind`: `question` or `secureData`.
  - `message`: the full bubble text (not truncated, like C38).
  - `secureData` rows have `choices: []` and `secureFields: [{ key, description }]`. A value is never sent, and none exists in the row; secrets are entered on the host only.
- `DismissPendingQuestion(sessionId, questionId)` (C44) drops one row (the chat card stays) and refreshes the host's list; a row that is already gone is a success. Errors: `not_meta_session`, `unknown_session`, `secure_data_host_only` (a secure-data request is cancelled on the host PC only). Void.
- Answering stays `AnswerQuestion(sessionId, questionId, selected, customText)`. Live changes: the root's usual `TurnUpserted` (a client re-lists).
- Both are additive (`api` stays 1); an old server answers "Method does not exist." and the desktop client falls back to C38 (questions only).

**Meta HUD (C45)** (plan 522; the desktop remote page consumes it first, Android and iOS follow as F62)
- `GetMetaHud(sessionId)` returns `MetaHudDto?` = `{ turnId, surface }` for a **Meta root**: the session's persistent HUD, a single A2UI surface (`surfaceId` `meta_hud_surface`) the agent writes with `RenderA2ui` and the UI draws in a drawer above the chat. `surface` is exactly the C34 wire surface (`surfaceId`, `components`, `dataModel`, `revision`, optional `lastError`), plus `embeddedQuestions` (C34 shape) and per-device C37 `@media` like chat surfaces (the HUD takes every catalog component). `MetaHudChanged` is also re-pushed when an embedded question changes. `turnId` is the hosting turn.
- The result is **null** when there is no HUD (never written, deleted, or empty) and for a session that is not a Meta root. Errors: `unknown_session`.
- The HUD turn is **never** in `GetConversation` or `TurnUpserted` (it is a drawer, not a bubble).
- A client auto-opens the drawer when `revision` goes up (or `turnId` changes) between two snapshots; the first snapshot after connecting does not auto-open. That is the default Auto open mode; an Auto / Manual switch next to the pull tab (shown while expanded, a per-device client preference, never sent to the server) selects Manual, where only the pull tab opens the drawer. The drawer is at most 30% of the screen height and scrolls.
- `ActionButton` funcs in the HUD go through the existing client func router: there is no new method.
- The drawer's Auto / Manual open mode is **not** on the hub. The desktop host stores it per meta session in its DB (`sessions.HudManual`); phones keep their own per-device local setting and never read or change the host value. The desktop remote page starts in Auto and keeps the pick only while bound to that session.
- Additive (`api` stays 1); an old server answers "Method does not exist." and the client treats that as no HUD (silent).

**Events** (full snapshots; idempotent; a new snapshot replaces the old one wholesale)
- `MetaAgentsChanged(sessionId, { agents })` (C21) is sent when an agent is added, ends or is deleted, or when a status, title, step activity, model or todo count changes anywhere in the tree.
- `PlansChanged(workDirectoryId, [PlanDto])` (C22) is sent when a plan is created, edited, changes status, starts a build, is archived or restored, or is deleted.
- `ScratchChanged(workDirectoryId, [ScratchFileSummaryDto])` (C40) is sent when a scratch file is created, edited, renamed, reordered or deleted.
- `MetaHudChanged(sessionId, MetaHudDto?)` (C45) is sent when the root's HUD turn changes. The payload is the full HUD, or **null** when it was cleared (`deleteSurface`).
- All are coalesced to at most one push per 500 ms per Meta root (leading and trailing). They are snapshots, not deltas, so a lost or repeated event is harmless.

**Subscription (no new method)**
- `Subscribe(sessionId)` on a **Meta root** also delivers `MetaAgentsChanged` and `MetaHudChanged` for that root and `PlansChanged` and `ScratchChanged` for the root's work directory.
- It uses the same lease and counts once toward the 10-subscription cap. `Unsubscribe(sessionId)` stops both.
- A non-Meta session gets nothing new.

**Reconnect resync** (extends checklist item 8):
1. `Subscribe(sessionId)` first.
2. Then `ListMetaAgents(sessionId)`, `ListPlans(workDirectoryId)`, `ListPendingQuestions(sessionId)` and (desktop client) `ListScratchFiles(workDirectoryId)` and `GetMetaHud(sessionId)`.
3. Replace the held lists wholesale with the newest snapshot, whether it came from a list result or an event.
   Invocation results are not ordered with server pushes, so a list result can arrive after a newer push. A client must therefore drop a list result when a push snapshot for the same list arrived while the list call was in flight.

**Auth.** Unchanged: the same bearer and `[Authorize]`, no new claims. A paired device already sees every work directory and session, so this adds no new trust boundary.

### Mobile improvements (additive, plan 446)

All additive: `api` stays 1, nulls are omitted, old clients ignore the new fields and events, and old servers answer a new method with a `HubException` (clients treat that as "feature unavailable").

**C23: image prompts**
- `SendPromptWithImages(sessionId, text?, clientMessageId?, images)` returns the same `{ turnId, queued, clientMessageId? }` as `SendPrompt`. It is a new method, because a fourth positional argument on `SendPrompt` would break the arity for old clients.
- `images` is `[{ fileName?, dataBase64 }]`, 1 to 4 entries. `dataBase64` is the raw image bytes in base64 (no `data:` prefix), at most 5 MB decoded. The server re-encodes each image to JPEG (`DysonUserImageFactory.CreateFromBytes`) and attaches it to the turn like a desktop composer image.
- `text` may be blank or null when at least one image is sent (the turn's `instruction` is then `""`). Otherwise the `SendPrompt` limits apply (20,000 chars, `clientMessageId` at most 64 chars).
- Errors are `HubException` messages: `At least one image is required.`, `At most 4 images per prompt.`, `Image N is empty.`, `Image N is not valid base64.`, `Image N is too large (max 5 MB).`, `Image N: Could not decode image: ...`.
- The hub's maximum receive message size is 50 MB (raised from 256 KB to 8 MB in plan 446, then to 50 MB in plan 465; paired, authenticated devices only). SignalR closes the connection on an oversized message instead of returning an error. Clients still downscale first (max edge 1600, JPEG) and keep the base64 of one prompt's images under 7 MB, so an old desktop (8 MB cap) keeps working. Files go through C33, not the hub.
- When file storage (S3) is configured on the desktop, the server also uploads each image like a desktop composer image (plan 465), so `TurnDto.images[].url` is set for phone-sent images too. Without storage, or when the S3 upload fails (logged, the send still succeeds), the images stay inline and only `imageCount` shows.
- `TurnDto.imageCount?` is the number of attached images, in every `TurnUpserted` and `GetConversation` result. Image bytes are never sent back; clients show the images from `TurnDto.images[].url` when present, else an attachment chip.

**C24: model and effort**
- `GetSessionModel(sessionId)` returns `{ current, models }`:
  - `ModelOptionDto` is `{ slug, label, efforts[], defaultEffort?, effort? }`. `label` is the desktop format `Alias · Provider / slug`. `efforts` are the slug's reasoning modes (may be empty: no effort choice). `effort?` is the session's current effort and appears only on `current`.
  - `models` lists the enabled slugs of the session's provider kind (OpenAI-compatible). `current.slug` is usually one of them.
- `SetSessionModel(sessionId, slug, effort?)` switches the session and returns the same `{ current, models }` shape. `slug` is a `models[].slug`. `effort` is one of that slug's `efforts`; omit it for the slug default. A busy session applies the change at its next provider request, and `current` already reports the new choice.
- Errors: `model_switch_unsupported` (the session's provider is not OpenAI-compatible), `unknown_model`, `unknown_effort`.

**C25: open the Meta root**
- `OpenMetaSession(workDirectoryId)` returns a `SessionDto` (same shape as `ListSessions` rows). It finds the work directory's current Meta Agent root (the one `ListSessions` returns) or creates it, so concurrent callers share one root. This is the only session creation mobile offers.
- It fails with a `HubException` carrying the engine's message (for example when no provider is configured on the desktop).

**C26: Meta transcript projection**
- For a **root Meta session** only (`agentMode` Meta Agent, no parent), `GetConversation` and `TurnUpserted` show the same transcript as the desktop Meta chat. Every other session is unchanged.
- A turn is **visible** when it makes at least one desktop chat bubble: a `Normal` turn with instruction text, images or a hidden attachment block that is not a pipeline status batch; a non-blank injected user comment; a `DisplayInfo` turn with text. Everything else (`SubagentReportProcessing`, other harness kinds, pipeline text) is hidden. Mobile also hides `DisplayInfo` text starting with `[spoken] ` (the desktop keeps it).
- Like the desktop, only a `DisplayInfo` turn carries `assistantText` in a root Meta session: a visible `Normal` turn sends its user `instruction` only (no `assistantText`, no streaming preview), and a pipeline batch instruction is omitted.
- `instruction` is sent only when it is the user's words: a `Normal` turn that is not a pipeline batch. Every other kind's instruction is a harness prompt (`SubagentReportProcessing`, `ParentEvent`, `ReportSummary`, resume and compaction prompts…) and is omitted. Such a turn is visible only through its injected user comments.
- `TurnDto.comments?` (additive, root Meta session only, omitted when empty): the non-blank user comments injected while that turn ran (`[User comment during turn]` and voice messages; never `[Pipeline status event]`), oldest first, plain text without the marker. Each is one user bubble, drawn after the turn's `instruction` bubble. Clients ignore an unknown field, so `api` stays 1.
- `[voice input] ` `DisplayInfo` turns keep `kind` `DisplayInfo`, but `instruction` is the text without the prefix and `assistantText` is omitted, so a client draws a user bubble.
- Paging counts visible turns: `limit` is a number of visible turns and `hasMore` is true when more visible turns exist in that direction.
- **Cursors** (`beforeTurnId`, `sinceTurnId`) resolve against the full turn list, so an id the client never received (a hidden turn) is still a valid cursor. Only an id absent from the session is `unknown_turn`.
- The live feed never pushes a hidden turn for a root Meta session.

<a id="c27-tool-call-log-classic-sessions"></a>
**C27: tool-call log (classic sessions)**
- For every session that is **not** a root Meta session (drones, planners, explores, Work roots, S10 agent logs), `TurnDto` carries the turn's tool calls and the assistant text written between tool rounds. Root Meta turns are unchanged (C26 hides tool calls). Additive: `api` stays 1, nulls are omitted.
- `toolCalls?` is `[ToolCallDto]` in the engine's order (round, then call order), omitted when the turn has none. Before the engine tracks a round, its calls appear as `Queued`.
  - `ToolCallDto` is `{ callId, name, stage, round, status, summary?, resultPreview?, isError?, startedUtc?, completedUtc?, redacted? }`.
  - `callId`: the provider call id, unique within the turn. `name`: the catalog tool name (`ReadFile`, `ShellExecute`, ...). `stage`: the harness stage.
  - `round`: the 0-based model round in the turn.
  - `status`: `Queued`, `Working`, `Completed` or `Failed`. Clients render an unknown value as raw text.
  - `summary?`: one line, at most 120 chars (`…` when cut), the desktop collapsed summary of the row.
  - `resultPreview?`: terminal calls only; the first line of the result, at most 160 chars.
  - `isError?`: true only when the result is an error. `redacted?`: true only when args and result are withheld (below).
  - `startedUtc?`: when the call went `Working`. `completedUtc?`: when it ended. Clients compute the duration (`completedUtc - startedUtc`, or now minus `startedUtc` while `Working`).
  - At most the **300** newest calls per turn are sent. A client shows `toolCallCount - toolCalls.length` older calls as "{1} earlier tool calls not shown".
- `interimTexts?` is `[{ round, text }]`: the assistant's words before or between tool rounds, each capped at 4,000 chars (`…` when cut). A client draws, per round, the interim text, then that round's calls, and the final `assistantText` last. The engine commits an interim text after its round's tools finish, so live it appears above its calls once the round ends.
- `GetToolCall(sessionId, turnId, callId)` returns `ToolCallDetailDto`: the `ToolCallDto` fields plus `argumentsJson` (raw, at most 65,536 UTF-16 chars, `argumentsTruncated?`), `result?` (at most 65,536 chars, `resultTruncated?`) and `argumentsError?`. Binary attachments, HTML visualizations and generated images are never sent. Works for any session (a root Meta session too). Errors (`HubException`): `unknown_session`, `unknown_turn`, `unknown_tool_call`. An old server answers "method does not exist"; clients show "details unavailable" and keep the previews.
- **Redaction** (server side, before any field is built):
  - Secure-data tools (`RequestSecureData`, `ListSecureDataKeys`, `WriteSecureDataToFile`, `DeleteSecureData`) are `redacted`: no previews, `summary` is the tool name only, and `GetToolCall` returns `argumentsJson` `{}` and `result` `[content not logged]`.
  - A call whose `path` argument is a secret-looking file (the file-change rule `DysonFileChangeDiff.ShouldRedact`: `.env*`, `*.pem`, `*.key`, `secrets.*`, ...) is redacted the same way.
  - Not masked (as on the desktop): a secret the model pasted into free-form arguments such as `ShellExecute.command`. A paired device is already trusted with the transcript.
- **Live and reconnect: no new event.** Every tool status change (Queued, Working, terminal) already pushes `TurnUpserted` (250 ms throttle, leading and trailing), so a call's start and result arrive within 250 ms. Catch-up is unchanged: `toolCalls` and `interimTexts` are on every `TurnDto`, so `GetConversation` pages carry the log. Clients refetch an expanded call's detail when its `status` changes.
- Fixtures: `hub-conversation-tool-calls.json`, `hub-tool-call.json`, `hub-event-turn-upserted-tool-calls.json`.

<a id="c28-c32-message-actions-and-file-viewer"></a>
**C28-C32: message actions and file viewer (plan 464)**

All additive: `api` stays 1, nulls are omitted, old servers answer the new methods with a `HubException` (clients show `feature_unavailable`) and send no `actions` (no buttons).

*C28: `TurnDto.actions?`*
- Root Meta turns with conversation actions (`PostConversationMessage` / `PostUserQuestion` / `UpdateUserQuestion` `actions`, at most 8) carry `[{ label, func, runsOn }]`: `label` is the button name, `func` the func key.
- `runsOn` is `phone` or `pc`, computed by the server from the lexical rule `DysonBuiltInConversationActions.Classify(func)`: the five built-ins with a legal payload (`open_plan:{id}`, `open_scratch:{id}`, `open_file:{path}`, `open_folder:{path}`, `open_url:{http(s) url}`) are `phone`; a reserved prefix with an illegal payload, a registered custom func and any future built-in kind are `pc`.
- Voice-input turns carry no actions (same rule as the desktop Meta chat).
- Clients treat an unknown `runsOn` as `pc`, re-validate `phone` funcs lexically (a failure renders the button PC-only) and never invoke a `pc` func: it renders disabled with a PC icon and the accessibility label "Runs on PC only".

*C29: `GetScratchFile(workDirectoryId, scratchId)`* returns `{ id, title, markdown, updatedUtc }` (body at most 131,072 chars). Errors: `unknown_work_directory`, `unknown_scratch`.

*C30: `GetWorkFile(workDirectoryId, relativePath)`* returns `WorkFileDto { relativePath, fileName, kind, contentType?, size, modifiedUtc, text?, textTruncated?, lineCount?, mediaToken?, etag?, width?, height? }`.
- `relativePath` follows the `open_file:` rules (not rooted, no `..`); the server then requires the real path (links resolved) to sit under the real work root. Errors: `unknown_work_directory`, `invalid_path`, `file_not_found`.
- `kind`, in the desktop viewer's order: `zip`, `audio` / `video` (desktop audio/video extensions plus the known-unplayable avi, wmv, flv, mpg, mpeg, wma), `pdf`, `image` (desktop image types; SVG stays text; heic/heif only when Magick decodes it natively), `binary`, `markdown` / `text`, and `tooLarge` (an image over 150 MP, an edge over 30,000 px or a file over 64 MiB). Clients render an unknown kind as an info card.
- Text kinds: `text` is the first 256 KiB of UTF-8, cut on a char boundary; `textTruncated` and `lineCount` describe the inline text.
- `image`: `mediaToken`, `etag` and the source `width` / `height` (header read, no pixel decode). `audio` / `video`: `mediaToken`.
- `etag` is `"r1-" + hex(SHA-256(realPath|size|mtimeUtcTicks))[0..32]`; `r1` is the rendition version (bumped when the 1080 px / quality policy changes).

*C31: `ListWorkDirectoryEntries(workDirectoryId, relativePath)`* returns `{ relativePath, parent?, entries: [{ name, relativePath, isDirectory, size?, modifiedUtc? }], truncated }`. `""` or `.` is the work root (`parent` omitted). Folders first, at most 1,000 entries, same containment as C30.

*C32: `GET /api/remote/media/{token}`* (bearer device auth, like the hub).
- Tokens come from `GetWorkFile`: 32 random bytes base64url, bound to the device, work directory, path and kind; sliding 15 min (renewed on each successful request), absolute 12 h, in memory (lost on a desktop restart). Another device's token, an unknown or expired token, a missing file or a path escape (re-resolved on every request) are all `404`. On a `404` the client calls `GetWorkFile` once for a fresh token.
- Audio / video: the file as is (no transcoding) with HTTP Range: `200` + `Accept-Ranges: bytes` without `Range`; `206` + `Content-Range` for one satisfiable range (`bytes=a-b`, `bytes=a-`, `bytes=-n`); `416` + `Content-Range: bytes */size` when unsatisfiable; a multi-range request gets the full `200`. `ETag` / `Last-Modified` are sent, so `If-Range` works.
- Image: recompressed on **every** request (no PC cache): auto-oriented, metadata stripped, long edge at most 1080 px (never upscaled), JPEG q82, or WebP q82 when the image has alpha; animated GIFs show frame 1. `ETag` is the C30 `etag`, `Cache-Control: private, no-cache`; `If-None-Match` equal is `304` without decoding; `Range` is ignored. Over the C30 caps is `413`; a decode failure is `422` (the original is never sent); a busy encoder (2 at a time, 10 s wait) or a 20 s timeout is `503` + `Retry-After: 2`.
- Clients fetch media only through the pinned client with the bearer header (never hand the URL to a platform player), and never log the token path.
- Fixtures: `hub-event-turn-upserted-actions.json`, `hub-scratch-file.json`, `hub-work-file-*.json`, `hub-work-directory-entries.json`.

<a id="c33-share-to-dyson-uploads"></a>
**C33: Share to Dyson (uploads)**
- Two steps. First, one `POST /api/remote/uploads?fileName=<leaf>` per file (HTTP table above): the body is streamed into a device-bound staging area in the desktop's OS temp folder (never a work directory) and the response is `201 { uploadId, fileName, size }`. Then one hub call `SendPromptWithUploads(sessionId, text?, clientMessageId?, uploadIds)` builds and queues the turn and returns the same `{ turnId, queued, clientMessageId? }` as `SendPrompt`.
- Limits: 1 to 8 `uploadIds`, each file at most 25 MB (the desktop composer limits). `text` may be blank or null when at least one upload is sent; otherwise the `SendPrompt` limits apply. A text-only share uses plain `SendPrompt`.
- Upload ids are random GUIDs, bound to the calling device, and expire 15 minutes after staging. At most 8 staged uploads per device; staging a 9th evicts the device's oldest. The ids are validated all-or-nothing before anything is written: an unknown, foreign or expired id fails the call with `upload_not_found` and queues nothing. Staged files are deleted when the turn is queued; when the call fails after the claim, the ids are released and stay usable for a retry until they expire.
- Server effect, exactly as the desktop composer:
  - an image (by file extension, `DysonComposerUploads.LooksLikeImage`) is re-encoded to JPEG and attached as a user image (with an S3 URL when storage is configured; an S3 failure is logged and the image stays inline), so it counts in `imageCount` / `images`;
  - any other file is written to `<work root>/.dyson/composer-uploads/` (name sanitized and de-duplicated; the work root is the session worktree, else its work directory), and the turn's hidden instruction lists it as `Attached paths:` lines.
- Other errors are `HubException` messages: `At most 8 uploads per prompt.`, `Prompt text or at least one upload is required.`, `Open this session on the desktop first.` (root Work session without its worktree yet), `Session has no work directory.`, or an image decode message prefixed with the file name.
- Old desktops: the upload `POST` returns `404` and the hub method is unknown. Clients show "Update Dyson on your PC to share files".
- Rate limit: 30 upload requests per minute per device.

<a id="c34-c37-a2ui-surfaces"></a>
**C34-C37: A2UI surfaces (plan 462)**

All additive: `api` stays 1, nulls are omitted. An old server sends no `a2ui` and answers the new methods with a `HubException` (clients show `feature_unavailable`).

*C34: `TurnDto.a2ui?`* (root Meta turns only; same rules as the desktop Meta chat, via the shared engine `DysonA2uiFeedProjection`)
- Keys, in order: `surfaceId`, `questionId?` (UUID `D` string; the surface is bound to that question), `components` (`[{ id, component, ...props }]`, the stored component objects, `@path` / `@call` / `@checks` / `@catalogId` kept as stored), `dataModel`, `revision`, `lastError?`, `embeddedQuestions?`.
- Only a surface with at least one component is sent: a stub (failed create, error only) is omitted. A voice utterance carries none. Only the newest 50 live surfaces are sent; an older turn loses its `a2ui` on its next snapshot. `ActualizeA2UISurface` (move a surface to the newest bubble) is not a contract change: the old turn is re-pushed (`TurnUpserted`) with no `a2ui` and a "Moved to the latest message." line, and the surface arrives on a new, newer turn. The phone pages all history, so there is no 100-interaction display cut.
- The surface wins over `actions`: a turn with an agent surface in `a2ui` carries no `actions`. A derived question card (C34c) keeps them.
- `embeddedQuestions?` lists each `QuestionSlot` question of the surface: `{ id, question, choices, multiSelect, allowCustomAnswer, answer? { selected, customText?, answeredUtc }, card? }` (the `question` object shape), or `{ id, withdrawn: true }` when the question was withdrawn or is unknown. An answered question renders read-only. `card` (plan 488) is the host-derived question card (C34c) in the `a2ui` shape (`surfaceId` `dyson_question_<N>`, `questionId`, `components`, `dataModel`, `revision`); the slot draws it with the generic A2UI renderer. No `card` (an old server): the slot shows the fallback note.
- A deleted surface (`deleteSurface`, a withdrawn or replaced bound question) is a `TurnUpserted` snapshot without `a2ui`: id-replace removes it.
- *C34b: `TurnDto.questionEmbedded?`*: `true` on a question turn whose card is drawn inside another surface (a `QuestionSlot`). Its `question` is then omitted (no standalone card). When the layout is deleted the turn is re-pushed with `question` and no `questionEmbedded`.
- Push rule: besides the changed turn, the server re-pushes other turns whose rendering flipped (embedded question set changed, or the newest-50 window moved), and the layout turn that slots an embedded question whenever that question changes (answered, updated), so its `embeddedQuestions[].answer` / `card` stay current. All pushes are full snapshots, so clients just id-replace; extra pushes are harmless.
- *C34c: question cards are A2UI (plan 488).* On a root Meta turn whose `question` is shown (no `questionEmbedded`, not a voice turn), `a2ui` is always the question's card:
  - the bound form when one is rendered (unchanged), else
  - the host-derived card (`DysonA2uiQuestionCard.Build`, the card the desktop draws): `surfaceId` `dyson_question_<questionId:N>` (32 hex digits, no dashes), `questionId` = `question.id`, basic-catalog components `Card > Column > Text (h5) + ChoicePicker (/selected) [+ TextField "Other" (/custom)] [+ Button (primary, event answer)]`, `dataModel { selected, custom }`, `revision` deterministic (it changes when the question is answered or replaced), and `lastError?` (a failed bound-form create). An answered card has no Button and `selected` filled. A bound form that aged out of the newest-50 window falls back to this card. Derived cards are not stored and do not count toward the window.
  - Client rule: in a chat feed a question is drawn only through `a2ui`. When `a2ui.questionId == question.id`, draw no other card. A turn with `question` and no `a2ui` (an old server) shows a one-line note ("Answer this question in Questions") instead of a card.
  - `question` is still sent: the Questions tab, notifications, the answered state and the answer flow use it. The Questions list keeps its native card.
  - `actions` stay next to a derived card; only an agent surface (the bound form or any other agent `RenderA2ui` surface) suppresses them.
  - Single-select coupling (same as desktop `DysonA2uiQuestionBridge`): on a question-bound surface whose `ChoicePicker` at `/selected` is `mutuallyExclusive` and which has a `TextField` at `/custom`, writing non-blank text to `/custom` clears `/selected`, and writing a non-empty `/selected` clears `/custom`. Pinned by the `questionCoupling` cases in `a2ui-binding-cases.json`.

*C35: `SubmitA2uiAction(sessionId, turnId, surfaceId, sourceComponentId, localModel)`* returns `{ ok: true }`.
- Argument order is exactly that; `localModel` is the surface's local data model object (client state, e.g. text field values). The server reads the event, context and `@checks` from the STORED surface; only the component id and the model are client input. The answer is recorded and the answer turn queued like `AnswerQuestion`.
- `surfaceId` may be `dyson_question_<N>`: a derived question card (C34c), from a turn's `a2ui` or from an `embeddedQuestions[].card`. The server rebuilds the card from the question and resolves the answer from it; `turnId` is the turn that carries the card and is ignored. An answer from either place (the card or the Questions tab) marks the question answered everywhere and re-pushes the turn.
- Limits: `localModel` at most 32,768 UTF-8 bytes and depth 32. Fixture: `hub-submit-a2ui-action-args.json` (the positional args array).
- Errors (`HubException` message): `not_meta_session`, `unknown_session`, `unknown_surface` (surface or turn not found, question unknown), `not_question_bound`, `unknown_component` (no Button / Pressable with that id), `already answered`, `checks_failed: <message>` (the failing `@checks` message), `local_model_too_large`, `local_model_too_deep`, `A2UI: data model is required.`; other `A2UI:` / `PostUserQuestion:` messages pass through.

*C36: `GetPipelineCard(sessionId, turnId, componentId)`* returns `{ message?, groups: [{ run?, jobs: [...], hiddenJobs }], isActive }` for a `PipelineRun` component, resolved on the PC (`gh` runs there). `run` is `{ runId, header, title, meta, stateLabel, stateClass, isRunning, isActive, openFunc? }`; a job is `{ id, name, stateLabel, stateClass, isRunning, isActive, duration?, openFunc?, message? }` (`message` set: a placeholder line such as "Job 7 not found"; `run` is omitted for the trailing not-found group). `message` set at card level replaces `groups` (for example "No GitHub repository for this work directory"). `stateClass` is `neutral`, `success` or `failure`; `openFunc` is an `open_url:` func. `runId` / `jobIds` come from the stored component. While `isActive` the client polls again. Errors: `not_meta_session`, `unknown_session`, `unknown_turn`, `unknown_surface` (turn has no surface), `unknown_component` (not a PipelineRun).

*C37: `@media` / `@mediaError`* (inside `a2ui`, only in `GetConversation` and the live feed of a device-authenticated call, never on stored surfaces).
- `Image`, `AudioPlayer` and `LocalVideo` with `path` (no `url`) get a sibling `"@media": { token, contentType, size, kind (image|audio|video), etag?, width?, height? }` or `"@mediaError": "<card text>"`. Fetch with the C32 endpoint using `token` (bound to the calling device).
- `ImageGallery` gets component-level maps keyed by the item's path string: `"@media": { "<path>": {...} }` and `"@mediaError": { "<path>": "<text>" }`; url items (http(s) or other scheme) get neither.
- `@mediaError` texts: `Invalid file path`, `File not found: <path>`, `Unknown work directory`, `File is too large: <path>` (also over 20 MB image / 500 MB audio), `Not an image: <path>` / `Not an audio file: <path>` / `Not a video file: <path>`, `Too many media files in this view` (more than 60 distinct paths per surface).
- Tokens expire (C32); on a `404` the client refetches the turn (`GetConversation(sinceTurnId)`) for fresh tokens.
- Fixtures: `hub-event-turn-upserted-a2ui.json`, `hub-event-turn-upserted-a2ui-question.json`, `hub-event-turn-upserted-a2ui-deleted.json`, `hub-event-turn-upserted-question-card.json`, `hub-event-turn-upserted-question-card-answered.json`, `hub-conversation-a2ui.json`, `hub-submit-a2ui-action-args.json`, `hub-pipeline-card.json`.

**Answered questions arrive live**
- `TurnUpserted` is also pushed when an existing turn changes without being appended, for example a question card answered on the desktop or on another phone. The pushed `TurnDto.question.answer` is set. Clients replace by id and render the card read-only. An `AnswerQuestion` call for an already answered question fails with a message containing `already answered`; the client refetches that turn instead of showing an error.

### Client checklist (both apps)

1. **Pin before anything.** TLS pinning to `fp` (TXT), or to the user-confirmed `info.fingerprint` for manual entry, is mandatory before any pairing call, and on every later request and WebSocket. On a mismatch, do not send anything.
2. **Refuse a different major `api`** (Versioning above).
3. **Shown only once.** The token arrives in exactly one `accepted` poll response. Store it in Keystore / Keychain right away, together with the pin, `id` and `deviceId`. It is never sent again.
4. **404 vs `expired`.** A `404` on poll means the ticket was already delivered, cancelled, or is unknown. Stop polling and start over; never retry the same ticket. `expired` is a distinct `200` status meaning nobody answered in time (or the token was not collected); offer "Request again".
5. **Cancel when leaving.** If the user leaves the pairing screen while `pending`, send `DELETE /api/remote/auth/requests/{ticketId}`.
6. **Poll pacing.** Poll at `pollAfterMs` / `retryAfterMs` (2 s) and honor `Retry-After` on `429`.
7. **401 handling.** A `401` with `revoked` (HTTP, negotiate or upgrade) or a `Revoked()` event means: wipe the token and show re-pair. `invalid_token` means the same unless the pin also changed, which shows "server identity changed".
8. **Reconnect.** Follow the catch-up order: `Subscribe`, then `GetConversation(sinceTurnId)`, then id-replace. For a Meta root, also resync the Meta panel (C21, C22): after `Subscribe`, call `ListMetaAgents` and `ListPlans`, then replace both lists wholesale.

**Follow-ups (not v1):**
- Blocking `AskQuestion` / `PromptUserDialog` answers.
- `RequestSecureData`.
- Todo lists and scratch.
- File attachments in the conversation composer (images shipped in C23; files from the system share sheet shipped in C33, which the composer can reuse).
- Mode switching (model and effort switching shipped in C24).
- Creating sessions other than the Meta root (C25 `OpenMetaSession`) and creating work directories.
- Push notifications. Server-side push (FCM or similar) is not planned; the Android app posts attention notifications itself, only while its process holds a connection and only for sessions it subscribed to (docs/mobile/README.md, "Background connection and notifications"). A host-wide "session needs attention" hub event would need a contract change first.

## Desktop client

Another DysonHarness desktop can act as a **client** of this hub, the same contract the Android and iOS apps use (plan 468). It discovers or enters a PC, pins its certificate, pairs, then works with that PC's work directories and Meta Agent. It never starts a second agent: the host runs everything and the client is a view. Client code: [api-surface.md, Master machines](../engine/api-surface.md#master-machines); pages and limits: [ui README, Remote PCs](../ui/README.md#remote-pcs-master-machines); the paired-PC table: [models.md](../storage/models.md#remote-peers-remote_peers).

Additive contract items only (`api` stays 1; Android and iOS ignore them, each has a `todo` row in `mobile/PARITY.md`):

- **C39:** `POST /api/remote/auth/requests` accepts `platform: "desktop"` (body fixture `auth-request-body-desktop.json`). The host's pairing modal and device list show a PC icon for it. A paired desktop is as trusted as a phone: it can run prompts, and so tools and shells, on the host.
- **C40:** `ListScratchFiles(workDirectoryId)` and the `ScratchChanged` push, see [Meta panel](#meta-panel-additive).
- **C41 / C42:** `GetSessionTodos` and `StopAgent`, see [Agent todos and stop](#c41-c42-agent-todos-and-stop) (kept there; not repeated here).
- **C45:** `GetMetaHud` and the `MetaHudChanged` push, see [Meta panel](#meta-panel-additive). Consumed by the desktop remote page; Android and iOS in plan 522 phase 3 (F62).
- **C43 / C44:** `ListPendingUserQuestions` and `DismissPendingQuestion`, see [Meta panel](#meta-panel-additive) (pending question rows incl. read-only secure-data requests).

Transport: the client uses `skipNegotiation` WebSockets with the bearer in the `Authorization` header, like iOS (`DysonLanHubTransport`, via the .NET SignalR client). It pins SHA-256 of the leaf certificate before sending anything, treats a different certificate as "server identity changed" (never replaced silently), and refuses a peer whose `api` is not 1. The token is stored sealed in the client's database. The client does not use: remote secure-data submission (answered on the host only), creating normal sessions, creating or deleting work directories, voice, the browser window, or HTML visualizations.

Discovery: the client browses `_dysonharness._tcp` through the OS responder (Windows `dnsapi.dll`, macOS `libsystem_dnssd`), excludes its own install id and reads the same TXT keys as the phones. The Windows browse is the tested path; the macOS browse is implemented but unverified on a Mac. Linux has no mDNS browse (a no-op, as for the advertiser), so a Linux client enters `host:port` manually.

### Manual test (two instances on one PC)

1. Build once: `$env:DYSON_APP_MODE='Test'; dotnet build src/Harness/Harness.UI` (the app mode is fixed at build time).
2. Host: `$env:DYSON_DATA_ROOT='<dirB>'; $env:ASPNETCORE_ENVIRONMENT='Development'; dotnet run --project src/Harness/Harness.UI --no-build --no-launch-profile --urls http://localhost:5191`. Client: the same with `<dirA>` and port 5190. `DYSON_DATA_ROOT` keeps the two databases apart ([models.md](../storage/models.md)); on two real PCs skip it.
3. Host: Settings → Remote access, set a name and a free port (not one an installed copy already uses), enable it, add a work directory. Settings → Demo gives plans, agents and question cards without a model.
4. Client: work-directory switcher → Connect to PC → pick the mDNS row or enter `127.0.0.1:<port>` → Pair. Manual entry first shows the host's certificate fingerprint: compare it with Settings → Remote access on the host, then Confirm and pair (an mDNS row is checked against its TXT `fp` automatically). Check the 6-digit code matches and Allow on the host.
5. Open the host's work directory from the client.

### Troubleshooting pairing

- **"That PC runs an older Dyson that can't pair with desktops yet."** The host predates C39 (stable 2026.12.211 and older). It answers `400` `application/problem+json` with `title: "invalid_request"` and `detail: "platform must be \"android\" or \"ios\"."`; the client maps a `platform…` detail to `desktop_unsupported`. Update Dyson on the host. Any other `400` stays `invalid_request` ("…It may run an older Dyson…").
- **"That's this Dyson."** The target is this running instance: same install id or the same certificate fingerprint as this instance's Settings → Remote access (`DysonRemotePeerConnector.IsSelf`). The mDNS row's button reads "This Dyson" and is disabled. Another Dyson on the same PC (installed copy vs a debug build, each with its own data root) has its own id and certificate and can be paired.

### Future transports (intent)

Not designed or built; this records the direction so the seams stay clean. A new way to find or reach a PC is a new `IDysonPeerDiscovery` and/or `IDysonPeerTransport` registered next to the LAN ones. The master machines, the UI and this hub contract stay unchanged, because they only speak the DTOs over an `IDysonPeerChannel`. Candidate providers:

- **Internet proxies / reverse tunnels** to reach a PC outside the LAN.
- **A VPN overlay** (Tailscale-like): mostly manual entry plus the same LAN transport.
- **Bluetooth:** discovery and a low-bandwidth channel.
- **A Dyson relay server:** rendezvous plus an end-to-end channel, where the pin and token stay end-to-end so the relay never sees the bearer.

Whatever the provider, three things hold: the pin is checked before any send, the token is sealed at rest, and the hub contract is unchanged.

**Server seams.** SignalR over the LAN is the only server transport, and it already sits behind Engine types (no wire change). A new server transport (relay, mTLS-direct) does three things:

- Implements `IDysonRemotePeer` (`ConnectionId`, `Caller`, `SendAsync(method, args)`, `Abort()`) for each open client link and registers it with `DysonRemoteConnections.TryAdd`. The registry owns the per-device connection cap, subscription leases, ordered pushes and revocation, so a new transport does not copy them.
- Maps its own auth to a `DysonRemoteDeviceIdentity` (the same record `ValidateTokenAsync` returns). For the Kestrel hosts that is `DysonDeviceAuthHandler.ToPrincipal` / `ReadCaller`.
- Calls `DysonRemoteDispatcher.InvokeAsync(caller, connectionId, method, IReadOnlyList<JsonElement> args, ct)`. It binds positional JSON like SignalR, then runs the same method-to-facade table the hub uses. Expected failures are error results (`Method does not exist.`, `invalid_arguments`).

HTTP side channels (pairing, info, `/me`, media with Range, uploads up to 25 MB) deliberately stay Kestrel controllers; they already delegate to Engine services and only read the caller through `ReadCaller`. mTLS-direct needs nothing more here (HTTPS stays HTTPS; only an auth scheme is added). A relay must choose between tunnelling those HTTP requests over its link to the same controllers and adding hub methods for chunked upload and media reads (a contract change, `api` stays 1, which also bounds the 50 MB inline frames). That choice depends on the relay protocol, so no HTTP abstraction exists yet.

Client seams: iOS `WebSocketChannel` / `ChannelFactory` ([WebSocketChannel.swift](../../mobile/ios/DysonKit/Net/WebSocketChannel.swift), injected into `ConnectionSupervisor`), Android `HubTransport` / `SignalRTransport` ([HubTransport.kt](../../mobile/android/app/src/main/kotlin/co/entitysystems/dysonremote/hub/HubTransport.kt), one instance per connection attempt, made by a `HubTransportFactory`), and the desktop `IDysonPeerTransport` ([IDysonMasterMachine.cs](../../src/Harness/Harness.Engine/Machines/IDysonMasterMachine.cs), chosen per endpoint by `CanReach`).

## Architecture

Code layout (all inside the existing desktop app, rules: [rules_engine_ui](../../rules/rules_engine_ui.md)):

| Where | What |
| ----- | ---- |
| `Harness.Engine/Remote/` | Pure domain logic: `DysonRemoteAccessService`, `DysonRemoteToken`, `DysonRemoteCertificate`, `DysonRemoteTxtRecord`, `DysonRemoteSessionFacade`, `DysonRemoteDtos`, and the transport seams `IDysonRemotePeer`, `DysonRemoteConnections` (connection registry) and `DysonRemoteDispatcher` (method-to-facade table). Namespace `DysonHarness`. The facade also feeds the Meta panel (`SubscribeMetaPanelAsync`). API list: [api-surface.md](../engine/api-surface.md#remote-access) |
| `Harness.Engine/Machines/` | The desktop-as-client side: master machines, peer connector, pairing client, LAN transport, mDNS discovery, turn mapper ([api-surface.md](../engine/api-surface.md#master-machines)) |
| `Harness.Abstractions/Storage/`, `Harness.LocalDb` | `remote_pairing_requests` + `remote_devices` entities, `IDysonRemoteDeviceRepository`, migration `AddRemoteDevices`; client side `remote_peers`, `IDysonRemotePeerRepository`, migration `AddRemotePeers` ([models](../storage/models.md#remote-peers-remote_peers)). See [models.md](../storage/models.md#remote-access-remote_pairing_requests-remote_devices) |
| `Harness.UI/Remote/` | Hosting and hooks only: `DysonRemoteAccessHost`, `DysonControllerNamespaceFilter`, `DysonDeviceAuthHandler` (also the one claim mapping: `ToPrincipal` / `ReadCaller` ↔ `DysonRemoteDeviceIdentity`), `DysonRemoteHub` (a thin SignalR adapter: typed methods delegate to `DysonRemoteDispatcher`; a Meta root's `Subscribe` also hooks the Meta panel feed) with `DysonSignalRRemotePeer` (the `IDysonRemotePeer` over `IHubContext`), `Controllers/` (remote controllers), `Controllers/UiHost/` (loopback file preview), `Mdns/` (native advertiser), `Components/` (settings page + pairing modal) |

Runtime shape:

- **Two Kestrel apps, one process.** The existing UI app stays on loopback, unchanged. A new **remote app** (`WebApplication.CreateBuilder`, its own `ServiceCollection`) is built and started by `DysonRemoteAccessHost` (singleton + `IHostedService`, registered by one `DysonRemoteAccessHost.Register(services, hostingMode)` call in `DysonUiWebHost.Create`).
  - It listens with `ListenAnyIP(port, l => l.UseHttps(cert))` (IPv4 and IPv6) and maps **only** `MapControllers()` (remote controllers) and `MapHub<DysonRemoteHub>("/hubs/remote")`.
  - No Razor, no static files, no file preview, no antiforgery. Enabling remote access can never expose the Blazor UI.
  - The app gets the shared singletons forwarded from the UI app's provider: `DysonRemoteAccessService`, `DysonRemoteSessionFacade`, `DysonMessageBus`.
- **Controller discovery.** Both apps use `AddControllers().ConfigureApplicationPartManager(...)` with `DysonControllerNamespaceFilter`, a `ControllerFeatureProvider` that requires an **exact** namespace match. The UI app takes `Harness.UI.Remote.Controllers.UiHost` (file preview); the remote app takes `Harness.UI.Remote.Controllers`. The file preview can therefore never be mapped on the LAN, and remote endpoints never appear on the UI host.
- **File preview controller.** `/__dyson/file-preview/{id}` moved from a minimal API `MapGet` in `DysonUiWebHost` to `FilePreviewController` (same URL, same Range/stream behavior). It is mapped on the loopback UI app only.
- **Auth.** One `AuthenticationHandler<AuthenticationSchemeOptions>` (`DysonDeviceAuthHandler`) reads `Authorization: Bearer` first, with an `access_token` query fallback only under `/hubs/remote`. It calls `DysonRemoteAccessService.ValidateTokenAsync` (distinct error for revoked vs invalid). `HandleChallengeAsync` writes the `401` problem+json (`invalid_token` / `revoked`). Controllers and the hub use `[Authorize]`, except info and the auth request endpoints. The claims are `deviceId` and `name`.
- **Prompt without a circuit.** The facade queues prompts through `DysonSessionRuntime.EnqueueAndDrainAsync`, which reuses the runtime's existing drain path: with an open circuit the prompt routes through `MetaPromptDrainHook` to the host's drain (full follow-up logic); with no circuit it goes through the runtime voice drain, which skips host follow-ups (build-plan and expand-thought continuations) until a circuit reattaches. Accepted for v1. A Work-mode worktree root with no worktree yet is rejected with "Open this session on the desktop first."
- **Answering a question card.** `DysonUserQuestionAnswerFlow` (Engine) holds the functional core lifted from `DysonUiHost.SubmitMetaUserQuestionAnswerAsync`; both the UI host and the facade call it.
- **Meta panel feed.** `DysonRemoteSessionFacade.SubscribeMetaPanelAsync` gives a ref-counted feed per Meta root. It takes a wildcard subscription on the message bus for the subagent and todo events (grandchild events never reach the root's scope), and a work-directory subscription for plan changes. An id filter drops events from other sessions. Each change re-projects the tree and plan list off the publisher thread, throttled to one push per 500 ms. Non-Meta sessions get a no-op lease.
- **Revocation.** `RevokeAsync(deviceId)` publishes `DysonRemoteAccessChangedEvent`. `DysonRemoteConnections` tracks connections per device (`ponytail:` single process); on revoke it sends `Revoked()` through the peer and aborts it. Every HTTP request and hub connect re-validates. `LastSeenUtc` is written at most once a minute per device.
- **Start/stop.** `DysonRemoteAccessHost.StartAsync` reads `remote_access_enabled` and, when true, starts in `Task.Run`. `ApplyAsync()` (called by the settings page after a save) stops the running app and advertiser, then starts with the current settings. A port in use is a Result error shown on the page; there is no silent fallback port, because mobile clients remember it. Stop runs on `ApplicationStopping`.
- **Cloud mode.** `DysonRemoteAccessHost` is registered only when `hostingMode == DysonHostingMode.Local`. The settings NavLink and page are hidden or redirect in Cloud. Subject is always `DysonSubjects.Local`.
- **Pending tickets** are not durable across restart. On startup the service marks `Pending`/`Accepted` rows older than `ExpiresUtc` as `Expired`; a sweep on each create/poll expires stale rows, so no timer is needed.
- **Other listeners are unaffected.** The Codex OAuth callback (port 1455), CLIProxy sidecar (8317) and speech sidecars stay separate loopback concerns.

## Settings and pairing UI

Settings → **Remote access** (`/settings/remote-access`, `Harness.UI/Remote/Components/RemoteAccess.razor`). Details: [ui/README.md](../ui/README.md#remote-access-settings-and-pairing).

- **Enable** checkbox, default **off** (a LAN listener is attack surface and most users never pair a phone).
- Display name, port (default 47100), and a status line ("Listening on https://192.168.1.10:47100 · advertised as `_dysonharness._tcp`", or the error).
- Certificate fingerprint, shown in groups for manual verification. **Regenerate certificate** revokes all devices (they pinned the old one) after a confirm.
- **Paired devices** table (name, platform, created, last seen, Revoke) plus "Show revoked".
- Copy states plainly that a paired device can run prompts, which can run tools and shells on this machine.
- Windows hint: "If phones can't connect, allow Dyson Harness on Private networks in Windows Firewall."
- `RemotePairingModal` (mounted in `MainLayout`) shows the oldest pending request: a device row (PC or phone icon, **{DeviceName}**, "{PC|Android|iOS} · {RemoteAddress}"), a large labelled **Pairing code** box ("123 456") with "Make sure this matches the code shown on {DeviceName}.", and a warning note that a paired PC or phone can run prompts, tools and shells on this computer, with **Deny** / **Allow**. Escape denies; the backdrop click does nothing. Every open circuit shows it and the first answer wins. With no circuit open (CLI host, no browser tab) the request stays `Pending` until a circuit opens or it expires after 5 minutes; there is no OS notification in v1.

## Settings keys and storage

App settings (`DysonAppSettingKeys`): `remote_access_enabled` (missing = off), `remote_access_port` (missing = 47100), `remote_access_display_name` (missing = machine name), `remote_install_id` (created on first enable). Tables: `remote_pairing_requests`, `remote_devices`. See [models.md](../storage/models.md#remote-access-remote_pairing_requests-remote_devices).

## Security

- **TLS + pinning** (the contract above). `DysonRemoteCertificate.LoadOrCreate` makes an ECDSA P-256 self-signed cert (CN `Dyson {installId}`, 10-year validity) stored as PKCS#12 at `{app-data}/remote/remote-cert.pfx`. The PFX password is random and protected with the existing `DysonPluginVariableProtector` key pattern. It is loaded with `X509CertificateLoader.LoadPkcs12FromFile`. Plain HTTP was rejected: the bearer would be sniffable on shared Wi-Fi and it grants prompt execution.
- **Token storage.** Only the hex SHA-256 of the 32-byte random secret is stored. Validation looks up by `TokenId`, hashes the presented secret, compares with `CryptographicOperations.FixedTimeEquals`, and rejects when `RevokedUtc != null`. SHA-256 rather than a slow KDF because the secret has 256 bits of entropy. Tickets are handled the same way.
- **Pairing abuse.** Rate limits and pending caps are in the contract. The pairing code is compared by a human. A `deviceName` with control chars or bidi overrides (U+202A–U+202E, U+2066–U+2069) is rejected. Tickets expire in 5 minutes; an accepted token is delivered once, then the row becomes `Collected`.
- **Surface.** The remote app maps only remote controllers and the hub. No static files, so even with a bug it cannot serve Razor pages, previews or the CLIProxy keys. Request body limit is 64 KB, except `POST /api/remote/uploads` (25 MB, enforced again while streaming; staging lives in the OS temp folder, and a file reaches a work directory only through C33 into `.dyson/composer-uploads/`).
- **Privilege.** A paired device can run prompts, which can run tools, which can run shells. The pairing gate is the security boundary.
- **Logging.** Never log tickets, tokens or secrets. Log `deviceId` and name only.
- **Bind scope.** `ListenAnyIP` exposes the port on every interface, including public Wi-Fi. Pairing still needs desktop approval and TLS. A follow-up may restrict to private-network addresses.

## Platform prompts and notes

- **Windows mDNS.** P/Invoke `dnsapi.dll` (`DnsServiceConstructInstance` / `DnsServiceRegister` / `DnsServiceDeRegister` / `DnsServiceFreeInstance`, Windows 10+). Goes through the OS mDNS responder, so there is no port 5353 conflict. Registration is tied to the process lifetime.
- **macOS mDNS.** P/Invoke `libsystem_dnssd.dylib` (`DNSServiceRegister`, `TXTRecord*`), in-process in the .NET exe that hosts the WKWebView shell. No Swift change.
- **Windows Firewall.** The first `ListenAnyIP` triggers the Windows Defender Firewall "allow access" prompt for `DysonHarness.exe`. The app does not run `netsh` (needs elevation). If dismissed, the listener works locally but phones time out; the settings page shows the hint above. See [webview.md](../packaging/webview.md#remote-access-prompts-windows-firewall-macos-local-network).
- **macOS Local Network privacy.** `src/native/macos/Info.plist` carries `NSLocalNetworkUsageDescription` and `NSBonjourServices = [_dysonharness._tcp]`. The prompt appears when the user first enables remote access. If denied, `DNSServiceRegister` returns `kDNSServiceErr_PolicyDenied` (-65570) and the page says to allow Dyson Harness in System Settings › Privacy & Security › Local Network (manual address still works). Ad-hoc signed dev builds behave unreliably; test with Developer-ID builds.
- **Linux / CLI `Harness.UI`.** The remote host works; the advertiser is a no-op ("mDNS not supported on this OS; use manual address").
- **iOS / Android.** iOS needs `NSLocalNetworkUsageDescription` + `NSBonjourServices = [_dysonharness._tcp]`. Android needs no runtime permission at targetSdk 36. Details live in the mobile plans.
