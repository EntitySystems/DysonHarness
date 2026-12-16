# Contract fixtures v1

Shared JSON samples that both apps' unit tests decode (Android: JUnit, iOS: XCTest / Swift Testing). Source of truth: [docs/remote/README.md](../../../docs/remote/README.md) (contract version `api` 1), verified against the server code (`DysonRemoteDtos.cs`, `DysonRemoteTxtRecord.cs`, `DysonRemoteAccessService.cs`, `Harness.UI/Remote/*`).

**Null fields are omitted on purpose**, exactly as the server does (`JsonIgnoreCondition.WhenWritingNull` on HTTP and on the hub JSON protocol). A missing field means null. Clients must also ignore unknown fields (see `futureField` in `hub-conversation-page.json`). Timestamps are ISO-8601 UTC with `Z`; the fractional-second part varies (none, 3 digits, 7 digits), so parsers must accept all. GUIDs are lowercase "D" strings. The fingerprint, token, ticket id and GUIDs are fake.

| File | What it is | Contract section |
| ---- | ---------- | ---------------- |
| `txt-records.json` | mDNS TXT maps with the expected parse result (valid, compatible, `id`, `name`, `api`, lowercased `fp`) | Discovery, Versioning, Transport |
| `info.json` | `GET /api/remote/info` 200 | HTTP endpoints |
| `auth-request-body.json` | `POST /api/remote/auth/requests` body the phone sends | HTTP endpoints |
| `auth-request-created.json` | `201` response (43-char `ticketId`, 6-digit `pairingCode`) | HTTP endpoints, Ticket and token details |
| `auth-poll-pending.json` | poll `200`, `status` pending with `retryAfterMs` | Poll `status` values |
| `auth-poll-accepted.json` | poll `200`, accepted with `token` and `deviceId` (delivered once) | Poll `status` values |
| `auth-poll-denied.json` | poll `200`, denied | Poll `status` values |
| `auth-poll-expired.json` | poll `200`, expired | Poll `status` values |
| `me.json` | `GET /api/remote/me` 200 | HTTP endpoints |
| `problem-invalid-token.json` | `401` problem+json, title `invalid_token` | Hub auth failures, checklist 7 |
| `problem-revoked.json` | `401` problem+json, title `revoked` | Hub auth failures, checklist 7 |
| `problem-too-many-pending.json` | `429` (with `Retry-After: 30`), title `too_many_pending` | HTTP endpoints, Rate limits |
| `problem-rate-limited.json` | `429` (with `Retry-After`), title `rate_limited` | Rate limits |
| `problem-server-error.json` | `500` problem+json, title `server_error` | Transport (errors) |
| `problem-bad-request.json` | `400` problem+json, title `invalid_request` | HTTP endpoints |
| `hub-server-info.json` | hub `GetServerInfo()` result | SignalR hub |
| `hub-work-directories.json` | hub `ListWorkDirectories()` result | SignalR hub |
| `hub-sessions.json` | hub `ListSessions()` result: busy session with `queuedCount` 2, Meta Agent row, a session with no `title` | SignalR hub |
| `hub-conversation-page.json` | hub `GetConversation()` result, `hasMore` true: unknown kind, answered multi-select question with `customText`, unanswered single-select question, completed turn with `toolCallCount`, in-flight turn (no `completedUtc`), turn with `clientMessageId` | SignalR hub, `TurnDto` |
| `hub-conversation-minimal.json` | one turn with every optional field omitted | `TurnDto` |
| `hub-send-prompt-result.json` | hub `SendPrompt()` result, not queued | SignalR hub |
| `hub-send-prompt-result-queued.json` | hub `SendPrompt()` result, `queued` true | SignalR hub |
| `hub-session-status.json` | `SessionStatus` payload object `{ status, isBusy, queuedCount }` | Server to client |
| `hub-event-turn-upserted.json` | `TurnUpserted` event arguments array `[sessionId, TurnDto]` | Server to client |
| `hub-event-session-status.json` | `SessionStatus` event arguments array `[sessionId, { status, isBusy, queuedCount }]` | Server to client |
| `hub-pending-questions.json` | hub `ListPendingQuestions(sessionId)` result: two `{ turnId, message, postedUtc, question }` items, oldest first (a single-select with a custom answer, and a multi-select without), one with an unknown `futureField` | Meta panel Questions tab (C38, F53) |
| `hub-meta-agents.json` | hub `ListMetaAgents()` result `{ agents }`: two-level tree, top level newest first (`subagentId` 3, then 1), a running node with `modelLabel`, `activity` and todo counts, a persisted node with no live fields, a node with no `title`, nodes with empty `children` | Meta panel (C21) |
| `hub-plans.json` | hub `ListPlans()` result: one plan per status (`Draft`, `Building` with `buildAgentId`, `Completed`, `Stale`) plus one archived (`archivedUtc`), newest `updatedUtc` first, `id` as a JSON number | Meta panel (C22) |
| `hub-plan.json` | hub `GetPlan()` result: a `PlanDto` plus `markdown` | Meta panel (C22) |
| `hub-event-meta-agents-changed.json` | `MetaAgentsChanged` event arguments array `[sessionId, { agents }]` | Meta panel (C21) |
| `hub-event-plans-changed.json` | `PlansChanged` event arguments array `[workDirectoryId, [PlanDto]]` | Meta panel (C22) |
| `hub-session-model.json` | hub `GetSessionModel()` / `SetSessionModel()` result `{ current, models }`: `current` with `effort`, a model with efforts and `defaultEffort`, a model with no efforts | Mobile improvements (C24) |
| `hub-send-prompt-images-args.json` | `SendPromptWithImages` invocation arguments array `[sessionId, text, clientMessageId, [{ fileName?, dataBase64 }]]` (two 1x1 JPEGs, one without `fileName`) | Mobile improvements (C23) |
| `hub-conversation-meta.json` | hub `GetConversation()` result for a root Meta session: a voice-input turn as `instruction` with no `assistantText`, a `DisplayInfo` post, a Normal turn with `imageCount` 2, `images` (one with a presigned `url`, one without) and `clientMessageId`, an image-only turn (`instruction` `""`, `imageCount` 1) | Mobile improvements (C23, C26) |
| `hub-conversation-tool-calls.json` | hub `GetConversation()` result for a classic session: a completed turn whose `toolCallCount` (312) exceeds `toolCalls.length` (older calls omitted), and an in-flight turn over two rounds with `interimTexts`, one call each `Queued`, `Working` (`startedUtc`), `Completed` (`resultPreview`, `completedUtc`) and `Failed` (`isError`), a `redacted` call, an unknown `status` (`Paused`) and a `futureField` on a `ToolCallDto` | Tool-call log (C27) |
| `hub-tool-call.json` | hub `GetToolCall()` result: `ToolCallDetailDto` with `argumentsJson`, `result`, `argumentsTruncated` and `resultTruncated` true | Tool-call log (C27) |
| `hub-event-turn-upserted-tool-calls.json` | `TurnUpserted` event arguments array `[sessionId, TurnDto]` for a classic session with one `Working` call | Tool-call log (C27) |
| `hub-event-turn-upserted-actions.json` | `TurnUpserted` event arguments array `[sessionId, TurnDto]` for a root Meta `DisplayInfo` post with `actions`: the 5 built-ins (`open_plan:`, `open_scratch:`, `open_file:`, `open_folder:`, `open_url:`) as `phone`, a custom key and a built-in with an illegal payload (`open_file:../…`) as `pc`, an unknown `runsOn` (`watch`, treated as `pc`) with a `futureField` | Message actions (C28) |
| `hub-scratch-file.json` | hub `GetScratchFile()` result `{ id, title, markdown, updatedUtc }` | File viewer (C29) |
| `hub-work-file-text.json` | hub `GetWorkFile()` result, kind `text`, `textTruncated` true with `lineCount` (inline text is the first 256 KiB) | File viewer (C30) |
| `hub-work-file-image.json` | hub `GetWorkFile()` result, kind `image`: `mediaToken`, `etag` (`r1-` rendition version), source `width`/`height` | File viewer (C30), media (C32) |
| `hub-work-file-video.json` | hub `GetWorkFile()` result, kind `video` (mp4, > 1 GB) with `mediaToken` | File viewer (C30), media (C32) |
| `hub-work-file-unplayable.json` | hub `GetWorkFile()` result, kind `video`, `.avi` / `video/x-msvideo` (known media type the phone shows as "Can't play on phone") | File viewer (C30) |
| `hub-work-file-binary.json` | hub `GetWorkFile()` result, kind `binary` (no text, no token) | File viewer (C30) |
| `hub-work-directory-entries.json` | hub `ListWorkDirectoryEntries()` result: `parent` `""` (the work root), a folder, a file with `size`, a file without `modifiedUtc` | File viewer (C31) |
| `plan-comment-message.json` | `{ cases: [{ name, planId, title, comments: [{ selection, comment }], message }] }`: the exact `SendPrompt` text (LF) the plan sheet sends for a batch of plan comments. Checked by the Harness test `FormatPrompt_matches_mobile_plan_comment_fixture` against the real C# formatter and by both apps against their port. Cases: three-item batch, punctuation / `_` / `.` / space-run / non-ASCII title, blank title (`plan`), `\r\n` selection, selection over 120 chars, comment with surrounding whitespace and inner newlines | Plan comment messages (F39) |
| `plan-build-message.json` | `{ cases: [{ name, planId, title, message }] }`: the exact `SendPrompt` text the plan sheet's Build button sends (the desktop Build button's text). Checked by the Harness test `FormatBuildPrompt_matches_mobile_plan_build_fixture` against `DysonMetaPlanDisplayPath.FormatBuildPrompt` and by both apps against their port. Cases: plain title, padded title (trimmed), blank and `null` title (`Untitled`), punctuation / backticks / non-ASCII | Plan build message (F55) |
| `session-comment-message.json` | `{ cases: [{ name, sessionId, comments: [{ turnId, fromAgent, selection, comment }], message }] }`: the exact `SendPrompt` text (LF) the Meta chat sends for a batch of bubble comments, each item naming its turn id. Checked by the Harness test `FormatPrompt_matches_mobile_session_comment_fixture` against `DysonMetaSessionComments.FormatPrompt` and by both apps against their port. Cases: three items from two turns mixing user and Meta Agent, single item, `\r\n` selection, selection over 120 chars, comment with surrounding whitespace and inner newlines | Session comment messages (F40) |
| `a2ui-catalog.json` | `{ components: [101 names, sorted], functions: [email, formatString, length, not, required], funcPrefixes: [open_plan:, open_scratch:, open_file:, open_folder:, open_url:], icons: [A2uiIcons.Names, sorted] }`. Checked by the Harness test `Catalog_fixture_matches_engine_catalog` against the engine catalog, built-in functions, link prefixes and icon names | A2UI surfaces (F48–F52) |
| `a2ui-component-examples.json` | `{ "<Component>": { questionId?, components: [{ id: "root", component, ... }, ...helpers], dataModel } }`, one entry per catalog component (101). `questionId` is present only for Button / Pressable (question-bound surface). Checked by `Every_example_validates` (each applies through `DysonA2uiSurfaces.Apply`); the apps render every entry without throwing | A2UI surfaces (F48) |
| `a2ui-binding-cases.json` | `{ description, cases: [{ name, op, model?, scope?, input, expected }] }`. Ops: `resolveString`, `resolveNumber`, `resolveBool`, `resolveStringList`, `evaluate` (`input` is `{ "@call", args }`), `failedChecks` (`input` is a component with `@checks`, `expected` is the message list), `expandChildren` (`expected` is `[{ componentId, scope }]`), `write` (`input` is `{ pointer, value }`, `expected` is `{ ok, model? }`), `formatNumber`, `formatDate`, `questionCoupling` (`model` is the local model before the write, `input` is `{ pointer, value, multiSelect, hasCustom }`, `expected` is the model after the write plus the single-select coupling of C34c). `scope` is an absolute JSON pointer or `""`. Expected values are computed by the C# engine and checked by `Binding_cases_match_engine`; both apps check their port against them | A2UI bindings, checks and functions (F49, F51) |
| `a2ui-chart-cases.json` | `{ description, cases: [{ name, op, input, expected }] }`. Ops: `niceTicks`, `clampHeight`, `capViolation`, `normalize`, `geometry` (summary of kind, size, texts, legend, table, path / dot / rect / arc counts and rounded `arcDegrees`), `mapPlot`. Checked by `Chart_cases_match_engine` against the C# chart code and by both apps against their port | A2UI charts (F48) |
| `hub-event-turn-upserted-a2ui.json` | `TurnUpserted` args `[sessionId, TurnDto]` whose `a2ui` has a surface using layout, text, input and data components with `@path`, a template and `@checks` | A2UI turn payload (C34) |
| `hub-event-turn-upserted-a2ui-question.json` | A question-bound surface with `embeddedQuestions` (one open with its derived `card`, one withdrawn), plus a second turn carrying `questionEmbedded` | A2UI question binding (C34b, C34c) |
| `hub-event-turn-upserted-question-card.json` | A plain question turn: `question` plus its host-derived `a2ui` card (`dyson_question_<N>`, `questionId`) and one `actions` entry kept next to it. The `a2ui` is generated by the engine and checked by a Harness test | Question cards are A2UI (C34c) |
| `hub-event-turn-upserted-question-card-answered.json` | The same question answered: derived card without the submit Button, `selected` filled, a different `revision` | Question cards are A2UI (C34c) |
| `hub-event-turn-upserted-a2ui-deleted.json` | The same turn without `a2ui` (the surface was deleted) | A2UI turn payload (C34) |
| `hub-conversation-a2ui.json` | `GetConversation` page with surfaces of every Dyson-only component, with `@media` / `@mediaError` decoration | A2UI turn payload, media (C34, C37) |
| `hub-submit-a2ui-action-args.json` | Positional argument array of `SubmitA2uiAction(sessionId, turnId, surfaceId, sourceComponentId, localModel)` | A2UI actions (C35) |
| `hub-pipeline-card.json` | `GetPipelineCard` result `{ message?, groups: [{ run?, jobs[], hiddenJobs }], isActive }` | PipelineRun card (C36) |
| `auth-request-body-desktop.json` | `POST /api/remote/auth/requests` body with `platform` `"desktop"` (a desktop client pairing with another PC) | Remote workdir mode (C39) |
| `hub-scratch-files.json` | hub `ListScratchFiles(workDirectoryId)` result: `[{ id, title, updatedUtc, chars }]`, newest `updatedUtc` first, `id` a JSON number, no bodies | Remote workdir mode (C40) |
| `hub-event-scratch-changed.json` | `ScratchChanged` event arguments array `[workDirectoryId, [ScratchFileSummaryDto]]` | Remote workdir mode (C40) |
| `hub-session-todos.json` | hub `GetSessionTodos(sessionId)` result: `[{ taskCode, displayName, status, comments[], updatedUtc }]`, `status` the todo status name, creation order | Remote workdir mode (C41) |
| `hub-stop-agent-args.json` | hub `StopAgent` positional arguments `[sessionId]` | Remote workdir mode (C42) |
| `hub-meta-hud.json` | `GetMetaHud` result: `MetaHudDto` `{turnId, surface}` (the C34 wire surface; the result is null when there is no HUD) | Meta HUD (C45, F62) |
| `hub-event-meta-hud-changed.json` | `MetaHudChanged` arguments `[sessionId, MetaHudDto]` (the payload is null when the HUD was cleared) | Meta HUD (C45, F62) |
| `hub-event-desktop-active.json` | `DesktopActive` arguments `[active]` (a JSON bool; sent to every connection on connect and on each change) | Desktop presence (C46, F63) |

Notes: `problem-*` bodies are the exact shapes the server writes. The `401` and rate-limiter `429` bodies come from hand-written handlers (`type` is `about:blank`, no `traceId`); `400`, `404`, `500` and the controller `429` come from ASP.NET `Problem()` (they carry a `traceId`, and `type` is an RFC 9110 URL where ASP.NET has a default for the status, none for `429`). Clients rely on `title` and `status` only. `status` in session DTOs is the desktop `DysonSessionStatus` name (`Active`, `Completed`, `Stopped`, `Failed`, `Interrupted`, `Blocked`); `agentMode` is the desktop mode name (`Work`, `Plan`, `Meta Agent`, ...); `kind` is the `DysonAgentTurnKind` name.
