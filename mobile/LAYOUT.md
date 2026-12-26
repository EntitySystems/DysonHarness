# Shared screen layout (Android + iOS)

Canonical screen layout spec for both apps (screens S0–S12). Rules: [rules/rules_mobile_parity.md](../rules/rules_mobile_parity.md). Feature ids: [PARITY.md](PARITY.md). String values: [strings/v1/strings.json](strings/v1/strings.json).

## Shared screen layout spec (canonical; published as `mobile/LAYOUT.md`)

This section is the source of `mobile/LAYOUT.md`. Slice A0 copies it there verbatim. The iOS plan (397) mirrors it and does not fork it. Both apps have the same screens, navigation graph, region order and copy. Copy is given as string keys in backticks; the values live in `mobile/strings/v1/strings.json` (see Shared strings). The platform decides chrome and interaction (see Native rendering). The spec decides structure, order, content and copy. Ids are stable. A removed id is never reused, and a new element gets a new id in the same change on both apps. Each id is also the UI-test tag (Compose `testTag`, iOS `accessibilityIdentifier`).

**Rules for every screen**
- Regions are listed top to bottom. "Top bar" means the platform title bar. "Trailing" means its end actions.
- Every screen from S4 on shows S0.a directly under the top bar.
- At most one primary action per screen, placed where listed. The one screen with a conditional primary is S6: while an unanswered S7 card is visible, S7.e Submit is primary and S6.f Send is secondary; otherwise Send is primary (see S6.f and S7.e).
- Loading: a first load shows a centered progress indicator with `common_loading`. A refresh keeps the content and shows the platform refresh indicator.
- Error: S0.b with the message and `common_retry`.
- No snackbars or toasts. Transient status is inline, so both platforms match.

**Navigation graph (identical on both apps)**
```
start: paired host with token ? [S1, S4(host)] : [S1]
S1 --tap paired host--> S4          S1 --tap discovered host--> S3
S1 --hosts_enter_address--> S2 --manual_fp_matches--> S3
S3 --accepted--> S4 (replaces S3)
S4 --row (OpenMetaSession, C25)--> S6 Meta root (stack reset to [S6])
S6 Meta root --S6.a.menu--> S11 (left drawer) --S11.b row--> S6 Meta root of that directory (stack reset)
S11 --S11.c--> S5 (push)     S11 --S11.d--> S1 (stack reset)     S11 --S11.a.settings--> S12 (sheet over S6; drawer closes)
S5 --Meta row--> S6 Meta root (stack reset)     S5 --other row--> S6 (push)
S10 --agent card or nested row--> S6 read-only agent log (push; back returns to the Meta root)
S4/S5/S6 --revoked | identity changed | api mismatch--> S8.a | S8.b | S8.c (replaces everything above S1)
S8.a --blocked_pair_again--> S3     S8.b --blocked_forget_and_pair--> S3 (after wipe)
S8.* --blocked_back_hosts--> S1     S1 --overflow hosts_about--> S9 (sheet)
S1 --overflow hosts_settings--> S12 (sheet over S1)     S12 --back | swipe down | close--> the screen under it
S4 --workdirs_switch_host--> S1
(cold start keeps [S1, S4(host)]; picking a directory then resets the stack to the Meta root, so back from the Meta root leaves the app)
S6 --S6.g--> S10 (Meta root only; panel over S6; back closes the panel)
back: pops one level (leaving S3 while pending sends the ticket DELETE first)
```

**S0 Shared components**
- **S0.a Connection banner** (F14). A persistent strip, hidden while connected. It shows one of:
  - `banner_connecting`.
  - `banner_reconnecting` ("Reconnecting in {1} s") with the action `banner_retry_now`.
  - `banner_unreachable` ("Can't reach {1}. Check that Dyson is running with remote access on.") with `banner_retry_now`, for a refused connection or network error to the host (C20).
  - `banner_rate_limited` ("Too many attempts. Retrying in {1} s.") for a `429`.
  - `banner_offline` when the phone itself has no network.
  None of these wipes the token or leaves the current screen.
- **S0.b Inline error row.** Icon, message, `common_retry`. A `500` uses `common_server_error` ("The desktop hit an error. Try again.").
- **S0.c Empty state.** Icon, title, body, and at most one action.

**S1 Hosts** (F1, F2, F4, F12). Purpose: pick a desktop, paired ones first, then ones found on this network. Paired hosts are a section of this screen, not a separate screen. One screen keeps the graph shallow and identical on both apps.
- **S1.a Top bar.** A decorative DysonHarness logo mark (24–28 dp, no content description; F33) before the title `hosts_title` ("Dyson desktops"). Trailing: `hosts_enter_address`, and an overflow with `hosts_settings` (S1.a.settings, opens S12) above `hosts_about`.
- **S1.b Paired section.** Header `hosts_paired`. Rows show the name, then a status line (`hosts_online` or `hosts_offline`, plus the relative last-used time), with a trailing overflow holding `hosts_forget`. Forget asks to confirm with `hosts_forget_confirm_title` and `hosts_forget_confirm_body`; the actions are `common_cancel` and `hosts_forget` (destructive). The section is hidden when nothing is paired.
- **S1.c On this network section.** Header `hosts_on_network` with a scanning indicator. Rows show the name and `ver`. An incompatible host shows the chip `hosts_incompatible`; tapping it opens S8.c.
- **S1.d Empty state** (no paired hosts and none found). `hosts_empty_title` ("Looking for Dyson on this network…"), `hosts_empty_body` (tips: same Wi-Fi, desktop Settings › Remote access on), action `hosts_enter_address`.
- Actions: primary is tapping a row. Secondary: Enter address (top bar) and Forget (row overflow).
- Error: discovery failed shows S0.b with `hosts_discovery_failed`. A discovered host that cannot be resolved shows S0.b with `hosts_resolve_failed` ("Couldn't reach {1} on this network. Try again or enter its address.").
- Local network access denied (iOS only; Android has no such permission): an inline card with `hosts_local_network_denied`, then `hosts_settings` (opens the app's system Settings page) and `hosts_enter_address`.
- A paired host whose token is gone (wiped after a revoke) shows `hosts_needs_pairing` as its status line; tapping it goes to S3.

**S2 Manual entry** (sheet over S1) (F3, F5)
- **S2.a Address step.**
  - Title `manual_title`.
  - Fields `manual_host` (hint `manual_host_hint`, "192.168.1.10 or name.local") and `manual_port` (prefilled 47100).
  - Primary `manual_connect` at the sheet bottom. Secondary `common_cancel`.
  - Loading: progress inside the primary button, fields disabled.
  - Errors inline under the fields: `manual_error_unreachable`, `manual_error_not_dyson`, `manual_error_fingerprint_mismatch`.
- **S2.b Fingerprint step.**
  - Title `manual_fp_title` ("Check the fingerprint"). Body `manual_fp_body` ("Compare it with Settings › Remote access on the desktop.").
  - The host name and version.
  - The fingerprint in monospace, 4-character groups, 4 groups per line.
  - Primary `manual_fp_matches`, which saves the pin and goes to S3.
  - Secondary `manual_fp_no_match`, which closes and saves nothing.

**S3 Pairing** (F7, F8, F9, F10)
- **S3.a Request.**
  - Top bar title `pair_title` ("Pair with {1}"), with back.
  - Field `pair_device_name` with helper `pair_device_name_help`.
  - Primary `pair_request`, full width at the bottom. Loading: `pair_requesting`.
  - A `429` on the request shows an inline line above the button and retries automatically after `Retry-After`: `pair_too_many_pending` ("Other devices are waiting for approval on the desktop. Retrying in {1} s.") for `too_many_pending`, otherwise `pair_rate_limited`.
- **S3.b Waiting.**
  - Heading `pair_waiting_title` ("Approve on {1}").
  - Code block: label `pair_code_label`, then the 6-digit code large and grouped (`123 456`), then `pair_code_hint` ("Check the desktop shows this code.").
  - Indeterminate progress and the elapsed time `pair_elapsed` ("{1} s").
  - An inline `pair_rate_limited` line when needed ("Too many requests. Retrying in {1} s.").
  - Secondary `common_cancel` at the bottom.
- **S3.c Outcomes.** Each replaces the S3.b body with the same layout: icon, title, body, primary, secondary.
  - Denied: `pair_denied_title` and `pair_denied_body`. Primary `pair_request_again`, secondary `common_back`.
  - Expired: `pair_expired_title` and `pair_expired_body`. Same actions.
  - Ended (404): `pair_ended_title` and `pair_ended_body`. Same actions.
  - Unreachable (connection refused or network error; there is no `503`): `pair_unreachable_title` ("Can't reach {1}") and `pair_unreachable_body` ("Check that Dyson is running on the desktop with Settings › Remote access on, and that both devices are on the same network."). Primary `common_retry` (it resumes the same ticket if one exists), secondary `common_back`.
  - Error (`500` `server_error` or a malformed response): `pair_error_title` and `common_server_error` or the message. Primary `common_retry`.
- Exit: accepted goes to S4, replacing S3. Back or Cancel while pending sends the ticket DELETE and pops.

**S4 Work directories** (F15)
- **S4.a Top bar.** Title is the host name, subtitle `workdirs_title`. Trailing `workdirs_switch_host`.
- **S4.b** S0.a.
- **S4.c List.** No section header. Most recently opened first. (iOS posts `workdirs_connected`, "Connected to {1}", as a VoiceOver announcement when S4 becomes connected; nothing visible.) Each row: the name (headline), the path middle-ellipsized (supporting), and the relative last-opened time (trailing). Pull to refresh.
- **S4.d Notification rationale card** (F37). An inline card under S4.b, shown only when the system says a rationale applies for the notification permission (Android 13+), once after the first connect while `notifPromptShown` is false: `notif_rationale` ("Get notified when an agent asks you something.") with `notif_not_now` and `notif_allow`. Either action sets `notifPromptShown`; Allow then opens the system permission dialog. No snackbar. When no rationale applies, the system dialog opens directly and the card is not shown. S12.c1 is the way back.
- Empty: `workdirs_empty_title` and `workdirs_empty_body` ("Open a folder in Dyson on the desktop.").
- Primary: tap a row. It calls `OpenMetaSession` (C25, find-or-create the Meta root for that directory), shows a progress indicator on the row (S4.c.opening) while other taps are ignored, then resets the stack to the Meta root S6. A failure shows S0.b above the list with `common_retry` (Retry opens the same directory) and keeps the list (F31).

**S5 Sessions** (F16, F18)
- **S5.a Top bar.** Title is the work directory name, with back.
- **S5.b** S0.a.
- **S5.c Meta Agent section.** Header `sessions_meta`, holding the `isMetaAgent` rows.
- **S5.d Other sessions.** Header `sessions_other`, sorted by last activity.
- Each row: a leading status dot (spoken as `sessions_busy` or `sessions_idle`), the title, a supporting line with `agentMode` · relative time, and a trailing pill `sessions_queued` ("{1} queued") when above 0.
- Empty: `sessions_empty_title` and `sessions_empty_body`.
- Primary: tap a row to go to S6. Pull to refresh.

**S6 Conversation** (F14, F17, F18, F19)
- **S6.a Top bar.** Title:
  - A Meta Agent root (`isMetaAgent`) shows `conv_meta_title` ("Meta - {1}", {1} = the work directory name, `WorkDirectoryDto.name`). While the name is not known yet it shows `conv_meta_title_short` ("Meta").
  - Every other session shows its session title (fallback `agentMode`), unchanged.
  - Subtitle `conv_status_idle` or `conv_status_busy`, plus `conv_queued` when above 0 (unchanged for every session).
  - Leading button: on the Meta root it is a Menu button (S6.a.menu, content description `conv_menu_open`) that opens S11 (F31); every other conversation keeps Back. The Meta root is the stack root, so system back there leaves the app (or closes S10 / S11 first).
  - **Agent log** (F32). Opening an agent from S10 shows the same screen read-only: the title is the agent title (or `#subagentId`), there is no composer and no model button, the feed is live, and Back returns to the Meta root.
  - Trailing: S6.g, for a Meta root only. (The session comments badge S6.i moved out of the top bar into the floating bubble in the feed.)
- **S6.b** S0.a.
- **S6.c Busy strip.** A thin indeterminate progress bar while `isBusy`.
- **S6.d Feed**, oldest at the top, newest at the bottom:
  - **S6.d1** Older-history loader at the top while `hasMore` (`conv_load_older`; it also loads automatically on scroll).
  - Then for each turn, in this order:
    - **S6.d2** User bubble from `instruction`, trailing-aligned, accent. When the turn has `imageCount` > 0 the bubble shows the images when the turn's `images[]` carries a `url` (S6.d2b, below) and otherwise a text chip (`conv_image_one` / `conv_images`, tag `S6.d2a`). Pending and failed local bubbles (S6.d5) keep only the chip. A blank `instruction` with images shows only the chip. S6.d2 also renders one bubble per non-blank `comments[]` entry (user comments injected during a Meta turn), after the instruction bubble and before the assistant text; same on Android and iOS.
    - **S6.d9 Tool log** (F43; classic sessions only: never on a Meta root, yes on S10 agent logs and every other session). Drawn between S6.d2 and S6.d3, from `toolCalls[]` and `interimTexts[]` (C27). Per round, in round order: that round's interim text (muted, leading-aligned markdown, tag `S6.d9i`), then that round's call rows (S6.d9a). The in-flight turn and the newest turn are always expanded. Every other completed turn with calls collapses to the header **S6.d9h**: `conv_tool_calls` ("{1} tool calls"), plus `tool_calls_omitted` ("{1} earlier tool calls not shown") when `toolCallCount` > `toolCalls` size; tapping it toggles the log (action label `tool_expand` / `tool_collapse`). An expanded log whose calls were omitted shows `tool_calls_omitted` above its first row.
      - **S6.d9a Tool call row**, one line, 48 dp / 44 pt target: a category icon by tool name (file, search, shell, web, agent, todo, other), `name`, `summary` (ellipsized), the status (`Queued` outlined clock, `Working` 16 dp spinner, `Completed` check in the success color, `Failed` error icon in the error color, an unknown value as raw text) and the duration (`0.4 s`, `12 s`, `1 m 05 s`; ticking once a second while `Working`). A redacted call (`redacted`) shows no summary. Accessibility: label = name + summary, value = status (`tool_status_*`) + duration, action = expand/collapse (`tool_expand` / `tool_collapse`). Tapping toggles S6.d9b.
      - **S6.d9b Tool call detail** (expanded, inside the row's item): `tool_args` and `tool_result` blocks in monospace, selectable and horizontally scrollable, each at most about 400 dp / pt tall with its own vertical scroll. Args JSON is pretty-printed (raw text when it does not parse). Each block has a copy button (`tool_copy_args`, `tool_copy_result`; confirmation `tool_copied`), marked sensitive on the clipboard / pasteboard. Notes: `tool_truncated` when a block was cut at 64K characters, `tool_redacted` for a redacted call, `tool_detail_unavailable` when `GetToolCall` fails (old server); the row previews stay. A spinner shows while loading. Loaded through `GetToolCall` on first expand and fetched again when the call's `status` changes.
    - **S6.d3** Agent message from `assistantText` as markdown, leading-aligned, with the chip `conv_tool_calls` ("{1} tool calls") and progress while not complete. On classic sessions whose turn carries `toolCalls` or `interimTexts` the chip is not drawn here: S6.d9h carries the count. A turn without them (an old server) keeps today's single item with the chip and no S6.d9.
    - **S6.d4** Question fallback note (plan 488, C34c). The chat draws a question only through its A2UI card (S6.k): the bound form, else the host-derived card. Only a turn with `question` and no `a2ui` (an old server) shows this one-line note, `conv_question_answer_in_panel` ("Answer this question in Questions"); a tap opens the S10 Questions tab on a Meta root. The native S7 card is no longer drawn in the feed.
    - **S6.d10 Message actions** (F44; Meta root only, from `actions[]`, C28). A grid of buttons (1 to 3 columns, about 140 dp per column; every button the same width and the same height, set by the tallest; labels centred, at most 2 lines then an ellipsis) under the agent message (its own feed item, key `x-<turnId>`, right after S6.d3/S6.d4). `runsOn` `phone` with a func that passes the client's lexical check: an outlined button that opens the plan sheet (S10.f), the scratch sheet (S13.scratch), the file viewer (S13), the directory sheet (S13.dir) or the browser; it is disabled while its sheet loads. Anything else (`pc`, unknown `runsOn`, a func that fails the check): disabled, with the PC icon, accessibility label "{label}. Runs on PC only" (`pc_only`), still focusable; a tap shows `pc_only_hint`. A method missing on an old server shows `feature_unavailable`.
  - **S6.d8 Message comment** (Meta root with a send path only, F40; not on agent logs or non-Meta sessions). Each commentable bubble has its own selection container, so a selection never spans two bubbles and a comment has exactly one turn id. The native selection toolbar shows Copy and Select all, then `plan_comment_action` ("Comment"); it is skipped when the selection is blank, and the bubble's selection clears once Comment is chosen. Commentable: the instruction bubble and each `comments[]` bubble (turn `id`, from user) and the agent message from `assistantText` (turn `id`, from Meta Agent). Not commentable: the question card S7 (its question message is the S6.d3 text above it), pending/failed bubbles S6.d5/d6 and the chip S6.d7. Without a gesture, each commentable bubble exposes a `Comment` accessibility action (TalkBack Actions / VoiceOver custom action) that quotes the whole bubble. Opens the S10.f2 editor titled `chat_comment_title` ("Comment on message"; `plan_comment_edit_title` when editing).
  - **S6.d5** Optimistic bubble, showing `conv_sending` and then `conv_queued_bubble` when queued.
  - **S6.d6** Failed bubble with `conv_send_failed` and `common_retry`.
  - **S6.d7** Agent started chip (Meta roots only): `conv_agent_started` ("Drone #{1} started · {2}", `conv_agent_started_untitled` without a title), one line, drone icon, anchored right after the newest turn when the drone appeared (before the pending bubbles when no turn is held). Live-only: it is not restored after the screen is left. A tap opens S10 on Agents with that card expanded (action label `conv_agent_started_open`). No live region.
- **S6.e Jump to latest.** `conv_new_messages`, floating above the composer when not at the bottom.
- **Follow rule (S6.d / S6.e).** The feed lands on the newest turn once. It then follows new content (an appended turn or growth of the last item) only while the user is near the bottom (last item's bottom within 48 dp of the viewport end). Scrolling up stops following; scrolling back near the bottom resumes it. Prepending older history never moves the feed. Reduced motion jumps instead of animating. A new tool call row (S6.d9a) or a status change on the last row counts as new content; expanding or collapsing a row or a log header (S6.d9b, S6.d9h) never scrolls.
- **S6.f Composer.** Pinned to the bottom, above the keyboard. One rounded pill (24 dp radius, `surfaceContainerHigh`, 12 dp side padding): Attach on the left, a borderless field in the middle, Send/Stop on the right, all 48 dp targets aligned to the bottom row; the pill gets a subtle accent outline only while focused. The model picker is a quiet `labelMedium` row directly above the pill, aligned with the field text.
  - **Thumbnails row (S6.f.thumbs)** above the field while images are attached: one 192 px thumbnail per image (content description `conv_attach_image`), each with a remove button (`conv_attach_remove`, 48 dp / 44 pt). At most 4 images; `conv_attach_failed` shows inline when an image cannot be read.
  - **Attach (S6.f.attach)**, leading button, content description `conv_attach`: opens the system image picker (multi-select, images only). Images are scaled to at most 1600 px on the long edge and sent as JPEG (C23).
  - A multiline field with hint `conv_composer_hint`: 1 line minimum, 6 maximum, then it scrolls. Enter inserts a newline and never sends; only the Send button sends.
  - One trailing Send/Stop slot: `conv_stop` (S6.f.stop) when busy and the field is empty with no images, otherwise `conv_send` (S6.f.send), enabled when there is text or at least one image.
  - **Model button (S6.f.model)**, quiet text row above the pill showing the alias and effort (`Sonnet · medium`). Shown only when `GetSessionModel` succeeds (hidden on `model_switch_unsupported`). Opens S6.h.
  - **S6.h Model sheet** (C24), a modal bottom sheet: title `model_sheet_title`; a radio list of models (S6.h.models, label per option); `model_effort_title` with one chip per effort of the selected model (S6.h.efforts; none when the model has no efforts); an inline error `model_apply_failed` (S6.h.error); `model_apply` (S6.h.apply, primary). Selecting a model preselects its default effort. Apply calls `SetSessionModel`; success closes the sheet.
  - **Primary-action rule.** Send is the screen's primary action, except while an unanswered question card (an S6.k surface whose `questionId` is the turn's open `question`) is visible in the viewport. Then Send renders as a secondary (tonal / bordered) action and stays enabled, and S7.e Submit is the primary. Stop keeps its own style in both cases.
  - `conv_char_count` appears near the 20,000 limit. Errors show inline under the field.
- Empty: `conv_empty`, with the composer active. Loading: centered progress, composer disabled. Error: S0.b.
- **S6.d2b Image thumbnails** (user bubble, when `images[].url` is set). A wrapping grid of 96 dp / 96 pt thumbnails inside the bubble, accessibility label = the file name. A placeholder shows while loading; a failed or expired image shows the `conv_image_one` caption instead and is not tappable. Tap opens S6.d2c. Android loads the https presigned URL with OkHttp + `BitmapFactory` (no image library; 24 MB LRU, 2048 px max edge). iOS: `AsyncImage` or `URLSession` with the same placeholder and failed states.
- **S6.d2c Image viewer.** Full-screen dialog over the chat: a pager over the bubble's loaded images (page label "2 / 3"), pinch-zoom and pan (tag `S6.d2c.image`), a close button (`S6.d2c.close`), Back also dismisses. iOS: `.fullScreenCover` with a `TabView(.page)` and `MagnifyGesture`, Done button.
- **S6.i Comments bubble** (F40; Meta root only, shown only while the session batch has N > 0, absent at 0). A small floating pill at the bottom-start of the feed, just above the composer (it follows the keyboard and insets) and kept clear of the S6.e button at the bottom-end. Collapsed: comment icon, the count N and a compact Send icon (`plan_comment_send`, "Send comments (N)"), 48 dp / 44 pt targets. Content description `chat_comment_bubble_expand` ("Comments (N), expand"), expanded `chat_comment_bubble_collapse`; `stateDescription` open or closed. Tapping the pill expands it upward into S6.j; tapping it again, tapping outside, or Back collapses. It fades and scales in and out (none under reduced motion). The composer is not touched.
- **S6.j Pending session comments** (F40), the expanded card of S6.i, at most about half the feed tall. Same parts as S10.f3: rows with a small from label (`chat_comment_from_user` "You" / `chat_comment_from_agent` "Meta Agent"), the excerpt (2 lines), the comment text (3 lines), Edit and Remove; `plan_comment_discard` with the same confirmation; `plan_comment_error` inline above Send; a full-width `plan_comment_send` ("Send comments (N)"). States: hidden at 0, has items, sending (spinner, every action ignored), error (items kept; Send retries), sent (the bubble fades out and a Snackbar `plan_comment_sent` shows once, top-center in the feed so it never covers the composer or S6.e). Collapsing the card keeps the draft; the draft lives in the Meta panel model, so it survives rotation and opening S10, and is lost on process death. It is independent of the per-plan S10.f3 drafts. Sending goes through the conversation `sendMessage` as **one** message in the F40 format, and never touches the composer draft; the optimistic bubble S6.d5 appears.
- **S6.k A2UI surface** (F48–F52; any session whose turn carries `a2ui[]`, C34). Drawn inside the agent message item group, after S6.d3 and before S6.d4. One block per surface in server order, tag `S6.k`; each node carries the tag `a2ui:<Component>`. Components, bindings, checks, actions, built-in functions and work-dir media follow the matrix in [PARITY.md](PARITY.md#a2ui-component-matrix); the rule is [rules/rules_a2ui_mobile_parity.md](../rules/rules_a2ui_mobile_parity.md). Fixtures: `a2ui-catalog.json`, `a2ui-component-examples.json`, `a2ui-binding-cases.json`, `a2ui-chart-cases.json`. Buttons act through `SubmitA2uiAction` (C35) only on a question-bound surface (`questionEmbedded`, C34b). A question turn's card is always an S6.k surface (C34c): the bound form or the derived `dyson_question_<N>` card; a `QuestionSlot` draws `embeddedQuestions[].card` the same way. The S6.f primary-action rule treats an open question-bound surface in the viewport like an open S7 card.
  - **S6.k1 Unsupported component card.** A component name the app does not know renders a muted card with `a2ui_unsupported` ("Shown on desktop"); its children are not drawn.
  - **S6.k2 Surface error strip.** When the surface has `lastError`, a one-line error strip above the surface with `a2ui_error`; the rest of the surface still renders.
  - **S6.k3 Check messages.** Failed `@checks` messages show under the input as inline error text once the input is dirty (changed or blurred); never before.
  - **S6.k4 Disabled action note.** A Button or Pressable on a surface that is not question-bound is disabled and shows `a2ui_not_bound` ("Answer in the desktop").
  - New strings (prefix `a2ui_`): `a2ui_unsupported`, `a2ui_error`, `a2ui_not_bound`, `a2ui_question_withdrawn`, `a2ui_loading`, `a2ui_show_all`, `a2ui_agent_not_found`, `a2ui_agent_stopped`, `a2ui_show_agents`, `a2ui_hide_agents`, `a2ui_feature_unavailable`. Sheets, viewers, zoom and players opened from a surface are the plan 464 S13 rows.
- **S6.l HUD drawer** (F62, plan 522, C45; Meta root only, absent for other sessions and while `GetMetaHud` returns null). A drawer above the S6.d feed and below the S6.c busy strip. The pull tab is a button labelled `meta_hud_tab` ("HUD"), 48 dp / 44 pt, `stateDescription` `meta_hud_expanded` or `meta_hud_collapsed`. Collapsed by default; in Auto mode it auto-opens when the HUD `revision` goes up or the `turnId` changes between two snapshots (`DysonMetaHud.IsNewRevision`; the first snapshot does not open it). **S6.l.mode**: while expanded, an Auto / Manual segmented control (`meta_hud_mode`, options `meta_hud_mode_auto` / `meta_hud_mode_manual`) sits right of the pull tab with a small gap, the same height, pill shape and type as the tab; it is laid out off the tab's trailing edge so the tab stays centred and never moves, fades in and out with the drawer (no fade under reduce motion) and is hidden, untouchable and out of accessibility while collapsed. Auto (default) is the rule above; Manual never opens the drawer by itself, only the pull tab does (HUD updates still replace the content). Switching never opens or closes the drawer. The mode is a per-device preference (Android `SettingsStore`, iOS UserDefaults) that survives an app restart; it is independent of the desktop's per-meta-session mode (host DB) and never reads or changes it. Expanded, the panel is at most 30% of the screen height (`DysonMetaHud.MaxHeightPercent`) and scrolls. Its content is the S6.k A2UI renderer on `MetaHudDto.surface`, which takes every catalog component (a surface `lastError` shows the S6.k2 strip). The HUD itself is never question-bound (it has no `questionId`), but a `QuestionSlot` draws its `embeddedQuestions[].card` and answers through C35 under the card's `dyson_question_<N>` surface id with the HUD `turnId` (busy and the action error show on the HUD's own S6.k2 strip); the question's chat card stays in the feed. Image / ImageGallery / AudioPlayer / LocalVideo use the surface's C37 `@media` tokens like chat surfaces (image zoom, video player and Modal open as dialogs / sheets over the drawer); Model3D stays the info card. A same-`revision` re-push (an embedded question changed) replaces the content without auto-opening. `ActionButton` funcs go through the existing func router. The open state is kept per session across rotation (`rememberSaveable` / `@State`). There is no unseen dot on mobile. The HUD turn is never in the feed. New strings: `meta_hud_tab`, `meta_hud_expanded`, `meta_hud_collapsed`, `meta_hud_mode`, `meta_hud_mode_auto`, `meta_hud_mode_manual`.
- **S6.g Panel expander** (Meta root only; absent for other sessions). A trailing top bar button, content description `meta_panel_open`. It opens the S10 panel, or closes it while open. `stateDescription` is `meta_panel_state_open` or `meta_panel_state_closed`. At least 48 dp / 44 pt.
- Exit: back to S5, which unsubscribes. While the S10 panel is open as an overlay, back closes the panel first.

**S7 Question card** (F20), used by the S10 Questions tab (the chat uses the A2UI card since plan 488). Regions in order:
- **S7.a** Label `question_label`.
- **S7.b** The question text (markdown).
- **S7.c** Choices in server order: single-select or multi-select rows.
- **S7.d** The `question_other` field, when `allowCustomAnswer`. Single-select: typing non-blank text clears the selected choice, and picking a choice clears the typed text (the server rejects choice plus custom). Multi-select: choices and custom text coexist and are submitted together.
- **S7.e** `question_submit` at the card bottom, trailing. While the card is unanswered and visible it is the S6 screen's primary action, and S6.f Send is demoted to secondary. If several unanswered cards are visible, only the one lowest in the feed is primary; the others render secondary.
- **S7.f States.**
  - Submitting: controls disabled, `question_submitting`.
  - Error: `question_error` inline, controls unlocked again.
  - Answered: `question_answered`, then every choice as a disabled radio / checkbox row with the chosen ones selected (and semibold); custom text shows as a bullet line (S7.f.custom). Nothing is editable.
  - Already answered elsewhere: if `AnswerQuestion` fails with a message containing "already answered", the client refetches that turn (`GetConversation` anchored at the turn) and shows the answered state instead of `question_error`. A live `TurnUpserted` for the answered question does the same.

**S10 Meta panel** (F25), a side panel over S6, for a Meta Agent root. Nothing here changes an agent or a plan: plan comments (S10.f1–f3, F39) are sent as Meta chat messages, and the plan itself is not edited from mobile. Contract: C21 (agents) and C22 (plans) in [docs/remote/README.md](../docs/remote/README.md#meta-panel-additive); comments are plain `SendPrompt` messages (C11, Plan comment messages). UI follows [skills/modern-fluid-ui-ux-styling/SKILL.md](../skills/modern-fluid-ui-ux-styling/SKILL.md). Regions in order:
- **S10.a Header.** `meta_panel_title` ("Meta") and a close button (`meta_panel_close`).
- **S10.b Tabs.** `meta_panel_tab_agents`, `meta_panel_tab_plans` and `meta_panel_tab_questions` (F53), in that order. When a tab is loaded its label shows the count (`meta_panel_tab_count`, "Agents (4)"). The selected tab survives rotation.
- **S10.c Agents list.** Keyed by agent `id`. Top level is newest first; the order is the server's.
  - **S10.c1 Agent card.** In order:
    - A leading tinted mode tile (drone, explore, review, other) with the status badge (F57) at its bottom-end corner. Badge glyph and tone per cue (desktop `DysonAgentCardText.Cue`: `isRunning` or `Active` is Running): Running spinning ring, accent (no spin when animations are off); Completed check, success; Failed cross, danger; Blocked pause, warning; Stopped square, dim; Interrupted broken ring, dim; any other status a small dim dot. The badge is decorative; colour is never the only signal.
    - A bold one-line title (ellipsized; fallback the mode label) and a monospace `#subagentId` chip.
    - A meta line "{mode} · {status}" (mode label splits PascalCase, blank is `meta_agent_mode_default`; status word `meta_agent_status_*`: Running, Done, Failed, Blocked, Stopped, Interrupted, else the raw status or Unknown; the word is inked per cue) and, when the counts exist, the chip `meta_agents_todos` ("{1}/{2} todos").
    - Screen readers hear one name: "{title} #{id}, {mode}, {status}[, {1} of {2} tasks complete (`meta_agent_todos_a11y`)][, {activity}][, {model}]" (desktop `AccessibleName`).
    - A one-line `activity`. A trailing chevron button (S10.c1.expand, `meta_agent_toggle_activity`, shown only when there is an activity) expands it to 3 lines. Tapping the card itself opens the agent log (S6 read-only, F32).
    - A footer with the monospace `modelLabel`.
    - No running edge, no spinner and no failed tint: the badge and the status word carry the state.
  - **S10.c2 Nested rows.** One indented level under each card:
    - Mode tile with the same status badge, title and `#id`.
    - The meta line "{mode} · {status}", then " · {activity}" when there is one.
    - The model label only when it differs from the parent's (also left out of the spoken name then).
    - Tapping a row opens that agent's log (F32).
    - At most 3 rows, then `meta_agents_show_all` ("Show all ({1})") and `meta_agents_show_less`. Deeper levels are in the payload but are not drawn.
- **S10.d Plans list.** Keyed by plan `id`. An active section first, then a collapsed section `meta_plans_archived` ("Archived ({1})").
  - Each row: a status glyph (spinner for Building, check for Completed, warning for Stale, dot for Draft), the title (fallback `meta_plans_untitled`), and a supporting line: a monospace `#id` pill (F56; muted, same style as the S10.c1 `#subagentId` chip; read as `meta_plan_id` "Plan {1}"), then "status · relative time". Status text: `meta_plan_status_draft`, `meta_plan_status_building`, `meta_plan_status_completed`, `meta_plan_status_stale`.
  - Tapping a row opens S10.f.
- **S10.g Questions list** (F53; C38 `ListPendingQuestions`). The Meta root's open question cards, oldest first, keyed by `question.id`. The tab label counts them ("Questions (2)").
  - Row: the question text (2 lines), the turn's message preview (2 lines of its first 400 chars; inline markdown on iOS, plain text on Android; hidden when empty, equal to the question, or the row is open) and the relative posted time. Tapping toggles the row open (only one at a time).
  - Open row: the full message (`S10.g.message`, the chat markdown renderer, selectable, no truncation; hidden when empty or equal to the question), then the S7 question card unchanged (choices, multi-select, custom answer, Submit, submitting and error states) and a `meta_question_show_in_chat` ("Show in chat") button that closes the panel and scrolls S6 to that turn (skipped when the turn is not in the loaded page).
  - After a successful answer, or an "already answered" failure, the row disappears and the count drops. A failed answer keeps the row with the S7 error.
  - Live: `TurnUpserted` pushes of the session add, replace or remove rows (a pushed row keeps the whole turn text); the list is fetched again on every (re)connect and for a turn with `questionEmbedded` (one coalesced re-list loop per burst, never one per push).
- **S10.e States** (per tab):
  - Loading: a centered progress indicator.
  - Error: S0.b with `common_retry`.
  - Empty agents: S0.c with `meta_agents_empty_title` and `meta_agents_empty_body`.
  - Empty plans: S0.c with `meta_plans_empty_title` and `meta_plans_empty_body`.
  - Empty questions: S0.c with `meta_questions_empty_title` and `meta_questions_empty_body`. An old server without C38 also shows this.
  - Offline: the S0.a banner of S6 stays. The panel keeps its last snapshot while disconnected.
- **S10.f Plan body sheet.** A sheet over the panel that calls `GetPlan` and shows the plan markdown. The header row starts with the same `#id` pill (F56, `meta_plan_id`) before the title; the plan text itself is not editable. Loading: a centered progress indicator. Error: S0.b with `meta_plan_load_error` and `common_retry`. Comments (F39) are shown only when sending is available (not in read-only previews).
  - **S10.f1 Selection.** The body is selectable with the native handles. The native selection toolbar shows Copy and Select all, then `plan_comment_action` ("Comment"); it is skipped when the selection is blank. A header Comment button (content description `plan_comment_title`) is the way in without a gesture; it quotes the plan title.
  - **S10.f2 Comment editor.** A dialog (Android) or sheet (iOS). In order: title (`plan_comment_title`, or `plan_comment_edit_title` when editing), the quote (`plan_comment_quote_label`; the excerpt, max 6 lines with ellipsis), a multi-line field (`plan_comment_field_label`, 3–8 lines, focused on open so the keyboard shows), Cancel (`common_cancel`) and the confirm button `plan_comment_add` ("Add comment"; `plan_comment_save` when editing). States: new, editing, over cap (the confirm is disabled and the field shows `plan_comment_too_long`; the cap is 20,000 chars for the whole message). The confirm is disabled while the field is blank. Adding does not send.
  - **S10.f3 Pending comments.** The draft is kept per plan until it is sent or discarded; it survives closing the sheet and the panel. Parts:
    - A header badge toggle `plan_comment_pending` ("Comments (N)") that shows or hides the list.
    - List rows: the excerpt (2 lines), the comment text (3 lines), Edit (`plan_comment_edit`) and Remove (`plan_comment_remove`).
    - A `plan_comment_discard` ("Discard all") button that asks for confirmation (`plan_comment_discard_title` "Discard N comments?", `plan_comment_discard_confirm`, Cancel).
    - A bottom button `plan_comment_send` ("Send comments (N)") that sends all items as **one** message.
    - States: empty (badge, list and Send hidden), has items, sending (Send shows a spinner and every action is ignored), error (`plan_comment_error` inline above Send, announced politely; items kept; Send retries), sent (the draft and list are cleared, the selection is cleared, a transient `plan_comment_sent` confirmation shows).
    - A failed send never touches the composer draft.
  - **S10.f4 Build button** (F55). A full-width pill (max 480 dp, at least 56 dp tall, `plan_build` "Build plan" with a build icon) floating over the bottom of the plan body, above the navigation bar and the keyboard; the body gets bottom padding equal to the pill's height so its last lines scroll clear of it. Shown only when the body is loaded, the comment editor is closed and the desktop rule allows a build: the plan is not `Building` (the live plan list wins over the `GetPlan` status), and the Meta root is connected with a send path (not in read-only previews). States: ready; sending (spinner, disabled); requested (`plan_build_requested`, check icon, disabled; a Snackbar `plan_build_sent` shows once; kept across closing and reopening the sheet, so no second prompt goes out) until the `PlansChanged` push shows `Building`, which hides the button, or 2 minutes pass without it (the Meta Agent did not start the build), which gives Build back; failed (`plan_build_error` above the pill, announced politely; tapping retries). No confirmation and no model picker, like the desktop. Sends one `SendPrompt` in the Plan build message format (docs/remote) through the conversation `sendMessage`.
- Accessibility: each card and row reads as one item. The status is spoken as text and set as the state description on the dot. Spinners are hidden from screen readers. Tabs expose the selected state. List refreshes are not announced, so pushes do not spam the screen reader. Targets are at least 48 dp / 44 pt.
- Layout: on compact widths the panel is a modal side panel from the end edge (scrim, back closes). On wide widths (840 dp and up) it is a permanent pane on the end side, toggled by S6.g. Reduced motion skips the slide animation.

**S11 Work directory drawer** (F31), a start-side modal drawer over the Meta root S6, opened by S6.a.menu. Closing: scrim tap (the scrim is the TalkBack-reachable dismiss, "Close navigation menu"), swipe toward the start edge, system back (closes the drawer first), or choosing a row (S11.b, S11.c, S11.d, S11.a.settings closes it, then navigates or opens the sheet). A drag from the start edge opens it too (F54): a 32 dp wide, 200 dp tall strip (S6.a.edge, vertically centred, Meta root only) opens the drawer once the drag passes 24 dp and excludes itself from the system back gesture (Android honours at most 200 dp of exclusion per edge; the rest of the left edge and the whole end edge still go back). Drags elsewhere, e.g. inside A2UI carousels or tables, never open it; taps and vertical scrolls that start in the strip still reach the chat. Not offered while the Meta panel (S10) is open. Reduced motion snaps instead of sliding. The sheet is not composed while closed.
- **S11.a Header.** The host name (heading) and `workdirs_title`; trailing, aligned with the host name, a Settings cog icon button (S11.a.settings, outlined settings icon, label `settings_title`, 48 dp target; F60). It closes the drawer and opens the S12 sheet over the Meta root.
- **S11.b Work directories.** The host's directories in the S4 order. The current one is selected and also shows a check (`drawer_current`), so selection is never color alone. Tapping another one calls `OpenMetaSession` and resets the stack to that directory's Meta root. While opening it shows a progress badge (S11.b.opening) and ignores taps. A failure shows S0.b above the list with `common_retry`.
- **S11.c All sessions** (`drawer_all_sessions`). Pushes S5 for the current directory (an S5 already on the stack is popped back to instead of duplicated).
- **S11.d Switch desktop** (`workdirs_switch_host`). Resets the stack to S1.

**S8 Host blocked** (full screen; layout: icon, title, body, primary, secondary). S8 is only for revoked, identity changed and version mismatch. An unreachable host, a `429` or a `500` never opens S8; they stay on the current screen with S0.a or S0.b.
- **S8.a Access revoked** (F13). Opened by a `401` (`revoked` or `invalid_token`) or a `Revoked()` event. `blocked_revoked_title` and `blocked_revoked_body`. Primary `blocked_pair_again`, secondary `blocked_back_hosts`.
- **S8.b Server identity changed** (F6). `blocked_identity_title` and `blocked_identity_body` ("The desktop's certificate changed. If you regenerated it, pair again."). Primary `blocked_forget_and_pair` (confirm first), secondary `blocked_back_hosts`.
- **S8.c Version gate** (F4).
  - The app is older: `blocked_update_app_title` and `blocked_update_app_body`. Primary `blocked_update_app` opens the store or releases page.
  - The desktop is older: `blocked_update_desktop_title` and `blocked_update_desktop_body`. No primary.
  - Secondary for both: `blocked_back_hosts`.

**S9 About** (sheet from S1) (F4). `about_title`, `about_version` ("Version {1} (api {2})"), `about_licenses` (a plain licenses screen), and `common_close`. Settings live on S12 (F34), reached from the S1 overflow or the S11 cog (F60).

**S12 Settings** (F34, F60), a slide-up modal bottom sheet, the same presentation as S13.dir / S13.scratch: fully expanded (no half state) and full screen height like the S13 viewer, drag handle, dismissed by swiping down, the scrim, system back or the close button; it returns to the screen under it. Opened from the S1 overflow `hosts_settings` or the S11 header cog (S11.a.settings, which closes the drawer first). There is no full-screen Settings route. Open state survives rotation. Tasks: keep me connected, set how often it retries, control notifications. There is no primary action: rows apply immediately (no Save, no snackbars). The sheet content is one column capped at 600 dp and centered on wide windows. Persisted in DataStore `settings.json`. S12.b2–b4 behaviour is wired in plan 443 B3, S12.c in B4. iOS has no background connection, so it shows only S12.a and S12.c1–c2 (S12.b and S12.c3 are omitted; persisted in `UserDefaults`).
- **S12.a Header.** `settings_title` ("Settings", a heading) with a trailing close button (`common_close`). A loader (`common_loading`) shows under it until the stored settings are read.
- **S12.b Connection section** (`settings_section_connection`, a heading).
  - **S12.b1** Switch `settings_keep_connected` ("Stay connected in the background"), supporting `settings_keep_connected_body`. Default on.
  - **S12.b2** Switch `settings_auto_reconnect` ("Reconnect automatically"), supporting `settings_auto_reconnect_body`. Default on. Disabled when S12.b1 is off; the supporting text then reads `settings_requires_keep_connected`.
  - **S12.b3** Interval row `settings_reconnect_interval`, value `settings_interval_minutes` ("Every {1} min"). Tapping opens a dialog with radio choices 5, 10, 15, 30, 60 (default 5). Disabled when S12.b2 is off (`settings_requires_auto_reconnect`) or S12.b1 is off (`settings_requires_keep_connected`). Focus returns to the row when the dialog closes.
  - **S12.b4** Precision row `settings_exact_alarm`, supporting `settings_exact_alarm_body`. Android only, API 31+, shown only while exact alarms are not allowed; it opens the system alarms setting for this app. iOS has no equivalent and omits it.
  - **S12.b5** Footnote `settings_idle_note`.
- **S12.c Notifications section** (`settings_section_notifications`, a heading).
  - **S12.c1** Row `settings_notifications` with status `settings_notifications_on` or `settings_notifications_off`. A tap asks for the runtime permission when it was never asked or a rationale applies, otherwise it opens the system notification settings for the app.
  - **S12.c2** Switch `settings_notify_attention` ("Questions and finished runs"), supporting `settings_notify_attention_body`. Default on. Attention notifications play the Dyson notify sound (F41); the sound itself is changed in system notification settings.
  - **S12.c3** Row `settings_battery`, supporting `settings_battery_body`. Android only; shown only while the app is not exempt from battery optimization; it opens the system list, not the direct prompt.
- Accessibility: each switch row is one `Switch` item (whole row toggles, at least 48 dp / 44 pt); the state is a thumb icon and is also spoken (`settings_switch_on`, `settings_switch_off`), never color alone; section headers are headings; the interval dialog is a radio group. Permission, alarm and battery state are re-read when the app resumes.

**S13 File viewer** (F45, F46), a full-screen dialog over S6, opened by an S6.d10 action or an S13.dir file row. Contract: C30, C32.
- **S13.a Header.** File name, relative path and size; close button (`common_close`); a disabled **Open on PC** (`open_on_pc`, PC icon, "Runs on PC only"). Text kinds add **Copy** (`file_copy`, confirmation `file_copied`) and markdown adds the toggle `file_show_source` / `file_show_rendered`.
- **S13.b Body by `kind`:**
  - `text`: lines with a line-number gutter, monospace, one shared horizontal scroll, selectable; `textTruncated` shows the banner `file_truncated` with the PC icon. No syntax highlighting.
  - `markdown`: rendered markdown (http(s) links only); the toggle shows the source as the text view.
  - `image`: the 1080 px rendition with pinch zoom (up to 5x) and pan, the same viewer as S6.d2c; a load failure shows S0.b with `media_error`.
  - `audio` / `video`: play/pause (`media_play` / `media_pause`), a seek slider (`media_seek`), position / duration, a buffering indicator (`media_buffering`); video above the controls at its aspect ratio. Playback stops when the viewer closes or the app goes to the background.
  - Unplayable (`media_unplayable`, "Can't play on phone"): known-unplayable types up front, a missing decoder after a header probe, or any player error. Card with the PC icon, name, `file_info_size_type` (size · type) and the disabled Open on PC.
  - `zip`, `pdf`, `binary`, `tooLarge` (`file_too_large`), unknown: the same info card.
- **S13.dir Directory sheet** (`open_folder:`, C31): a bottom sheet with a breadcrumb, a parent row, then entries (folders first, server order) with size and date; `dir_truncated` when cut at 1,000, `dir_empty` when empty. A folder row navigates inside the sheet; a file row opens S13. Footer: disabled **Open in Explorer** (`open_in_explorer`, PC icon).
- **S13.scratch Scratch sheet** (`open_scratch:`, C29): a bottom sheet with the title (`scratch_title` when blank) and the markdown body.
- States: loading spinner; errors S0.b (`file_not_found` / `invalid_path` text from the server, `feature_unavailable` for an old server).

**S14 Share to Dyson** (F47). A separate entry point: the system share sheet opens it over whatever app shared (Android `ShareActivity`, excluded from recents; iOS: the `DysonShare` Share Extension). Contract: C33 in [docs/remote/README.md](../docs/remote/README.md#c33-share-to-dyson-uploads), plus C25 and C11.
- **S14.a Top bar.** Title "Share to Dyson", leading Close (cancel; deletes the local copies).
- S0.a directly under the top bar while a host is selected.
- **S14.b Not paired.** When no host is paired: "Pair Dyson with a PC first" and a button that opens the app on S1. Nothing else is shown. iOS: the extension cannot open its app, so the button is Done (closes the sheet, S14.b.done) under the hint `share_not_paired_hint` ("Open Dyson Remote and pair a desktop first.").
- **S14.c Host picker.** Shown only with 2 or more paired hosts; defaults to the last used host. Choosing one connects to it (one connection at a time, as in the app).
- **S14.d Work directory picker.** From `ListWorkDirectories`, most recently opened first, the first preselected.
- **S14.e Text.** Multiline field prefilled with the shared text (subject on its own line first when it differs), at most 20,000 chars with a counter.
- **S14.f Attachments.** One row per shared file: file icon, name, size, remove ✕ (S14.f.remove). A file over 25 MB is marked "Too large", files beyond 8 "Over 8 files", a file the phone could not read "Can't read this file", and an empty file "Empty file"; Send stays disabled until they are removed. Accessibility: each row reads "Attachment {name}, {size}, remove".
- **S14.g Send** (primary). `OpenMetaSession`, then one upload per file ("Uploading {i} of {n}…" with an overall progress bar, S14.g.progress; inputs disabled), then `SendPromptWithUploads` (or `SendPrompt` for text only). On success the app opens that Meta conversation (S6) and the share screen closes. iOS: a share extension cannot open its app, so it shows `share_sent` with `share_sent_hint` ("Open Dyson Remote to follow the reply.") and a Done button that closes the sheet (S14.sent.done).
- **S14.h Error.** Inline S0.b with Retry; the text and attachments are kept. Messages: host unreachable; `401` "This phone was unpaired"; `404` or unknown method "Update Dyson on your PC to share files"; `400` "The PC rejected this file"; `413` too large; `429` rate-limited; the server's message otherwise. A retry does not re-upload files that already uploaded (unless the server says `upload_not_found`).
- Native rendering: Android `Scaffold` + `TopAppBar`, `ExposedDropdownMenuBox` pickers, `OutlinedTextField`, `LazyColumn` rows, `LinearProgressIndicator`; iOS a Share Extension `UIHostingController` with a SwiftUI `Form` (`Picker`s, `TextField(axis: .vertical)`, `List`, `ProgressView`).

**S-id → F-id map.** S0.a F14 · S1 F1, F2, F4, F12 · S1.a F33, F34 · S2 F3, F5 · S3 F7–F10 · S4 F15, F31 · S4.d F37 · S5 F16, F18 · S6 F14, F17–F19, F24, F25, F26–F30, F31, F32, F38, F40, F42, F43 · S7 F20, F29 · S8.a F13 · S8.b F6 · S8.c F4 · S9 F4 · S10 F25, F32, F39, F53, F55 · S11 F31, F54, F60 · S12 F34, F35, F36, F37, F41, F60 · S6.d10 F44 · S13 F45, F46 · S14 F47 · S6.d4 F61 · S6.l F62 · S6.k F48–F52, F61 (S6.k1–S6.k4 included; plan 464 S13 rows reuse). F5 and F11 have no screen of their own (pinning and storage). F21 and F22 apply to every screen. F23 has no screen.

## Native rendering (Android vs iOS)

Platform conventions win on chrome and interaction: back behaviour, the typography scale (Material type in `sp` vs Dynamic Type text styles), system components, haptics, and icons (Material Symbols vs SF Symbols). The spec wins on structure, order, content and copy. Neither app restyles native controls to look custom.

| Spec element | Android (Compose Material 3) | iOS (SwiftUI / HIG) |
|---|---|---|
| Top bar title and subtitle (S1.a, S3.a, S4.a, S5.a, S6.a) | `TopAppBar` (`LargeTopAppBar` on S1); subtitle as a second `Text` in `bodySmall` | `.navigationTitle` (`.large` on S1, `.inline` elsewhere); subtitle via `.navigationSubtitle` or a `.principal` toolbar item |
| Trailing actions and overflow | `actions` `IconButton`s + `DropdownMenu` | `ToolbarItem(placement: .topBarTrailing)` + `Menu` |
| Back | system back and predictive-back gesture; navigation icon in the top bar | navigation bar back button + edge swipe-back |
| Sections and rows (S1.b, S1.c, S4.c, S5.c, S5.d) | `LazyColumn` + `ListItem` (headline / supporting / trailing) with `titleSmall` section headers | `List` (`.insetGrouped`) with `Section(header:)` rows |
| Row overflow (Forget) | trailing `IconButton` + `DropdownMenu` | `.swipeActions` + `.contextMenu` |
| Confirm (Forget, S8.b) | `AlertDialog` | `.confirmationDialog` with a `.destructive` button |
| Pull to refresh | `PullToRefreshBox` | `.refreshable` |
| Status dot, queued pill, chips | `Box` dot + `Badge` / `AssistChip` | `Circle` + capsule `Text` / `.badge` |
| Agent started chip (S6.d7) | `AssistChip` with a leading icon | small bordered capsule `Button` with a `Label` (`.buttonStyle(.bordered)`, `.controlSize(.small)`) |
| Settings (S12) | `ModalBottomSheet` (`skipPartiallyExpanded`, like S13.dir / S13.scratch) with a title row + close `IconButton`, then a `LazyColumn` of `ListItem`s with `Switch` (thumb icon), interval in an `AlertDialog` with radio rows | `Form` with `Section`s, `Toggle`, and a `Picker` |
| Sheets (S2, S9) | `ModalBottomSheet` | `.sheet` + `.presentationDetents` |
| Work directory drawer (S11), S6.a.menu | start-side `ModalNavigationDrawer` + `NavigationDrawerItem`s; Menu `IconButton` in the top bar; header Settings cog `IconButton` (`Icons.Outlined.Settings`) | custom leading overlay panel with a dimmed scrim over the `NavigationStack` (a modal drawer; `NavigationSplitView` is a sidebar, not a drawer, on iPhone); `line.3.horizontal` toolbar button |
| Side panel (S10) | end-side modal drawer on compact widths, permanent 360 dp pane from 840 dp | `.inspector` on iPad, trailing sheet on iPhone |
| Panel tabs (S10.b) | `PrimaryTabRow` | `Picker` with `.segmented` style |
| Agent card (S10.c1) | `Surface` card; status badge drawn on a `Canvas` (rotating ring via `rememberInfiniteTransition`) | `GroupBox`-style row; badge from SF Symbols or a `Shape`, ring rotation off under Reduce Motion |
| Plan body (S10.f) | `ModalBottomSheet` | `.sheet` |
| Message selection (S6.d8) | one `SelectionContainer` per bubble with `appendTextContextMenuComponents` adding Comment; `semantics { customActions }` for the no-gesture path | one selectable `UITextView` representable per bubble (`textView(_:editMenuForTextIn:suggestedActions:)` adds Comment); `.accessibilityAction(named: "Comment")` |
| Comments bubble S6.i, pending card S6.j | floating `Surface` pill bottom-start in the feed `Box` (`AnimatedVisibility`, `animateContentSize`), expands upward into a card with the S10.f3 rows and a filled Send, scrim tap and `BackHandler` collapse | `.overlay(alignment: .bottomLeading)` capsule button in the feed above the composer (`.safeAreaInset`), expands to a card with a `List` and a `.borderedProminent` Send; `.onTapGesture` scrim collapses |
| Tool log S6.d9, row S6.d9a, detail S6.d9b | one `LazyColumn` item per row (keys `c-<turnId>-<callId>`), interim texts and the S6.d9h header as their own items; `SelectionContainer` + `horizontalScroll` monospace blocks; copy via `LocalClipboard` with `ClipDescription.EXTRA_IS_SENSITIVE` | `LazyVStack` rows with `DisclosureGroup`-style expansion; `Text(...).textSelection(.enabled)` in a horizontal `ScrollView`; `UIPasteboard` with `localOnly` / sensitive options |
| Image thumbnails S6.d2b, viewer S6.d2c | `FlowRow` of `Image(bitmap)` tiles; full-screen `Dialog` with `HorizontalPager` and pinch/pan | `LazyVGrid` of `AsyncImage`; `.fullScreenCover` `TabView(.page)` with `MagnifyGesture` |
| Message actions S6.d10 | Equal-cell grid (`EqualGrid` `Layout`) of `OutlinedButton`s; PC-only = disabled `OutlinedButton` with the `ic_pc` vector icon and `contentDescription` "{label}. Runs on PC only" | equal-cell grid (custom `Layout`, 1-3 columns, tallest height) of `.bordered` buttons; PC-only = `.disabled(true)` with SF Symbol `desktopcomputer` and `.accessibilityLabel("{label}. Runs on PC only")` |
| HUD drawer S6.l | `Column` above the feed with `heightIn(max = 0.30 * screenHeight)` and `verticalScroll`, M3 `Surface`, pull tab `semantics { stateDescription; role = Role.Button }` | SwiftUI view above `feedView` with `.frame(maxHeight: geo.size.height * 0.30)`, `ScrollView`, tab `.accessibilityAddTraits(.isButton)` and `accessibilityValue` |
| A2UI surface S6.k | `A2uiSurface` composables per catalog component: Material 3 equivalents (`Row`/`Column`/`FlowRow`, `Card`, `Tab`s, `HorizontalPager`, `ModalBottomSheet` for Modal, `Canvas` charts, `MediaPlayer`); Model3D is an info card with a disabled Open on PC; Tooltip is a long-press | SwiftUI (`DysonKit/A2ui/`; Layout/Text/Inputs/Overlay in plan 477, Data/Tables/Charts/Media/Dyson in plan 478): custom `Layout`s for Row/Grid/Flow, `DisclosureGroup` Accordion, `.sheet` Modal (medium/large detents), `Canvas` charts drawn from the Swift `ChartGeometry` port (same viewbox geometry as Android), `AVPlayer`, Model3D is the same info card with a disabled Open on PC, `DatePicker`, `Menu`, `.popover` |
| File viewer S13, S13.dir, S13.scratch | full-screen `Dialog`; text in a `LazyColumn` with a gutter + `SelectionContainer`; image via the S6.d2c zoom composable; `MediaPlayer` + `MediaDataSource` (ranged reads through the pinned OkHttp client) with a `SurfaceView`; `ModalBottomSheet` for S13.dir / S13.scratch; image renditions cached in `cacheDir/work-images` (64 MiB LRU) | `.fullScreenCover`; `LazyVStack` text with line numbers; `AVPlayer` with an `AVAssetResourceLoaderDelegate` serving ranged reads through the pinned `URLSession`, `AVAsset.load(.isPlayable)`; `.sheet` for S13.dir / S13.scratch; renditions cached in `cachesDirectory` |
| Plan comment editor (S10.f2), also the S6.d8 chat editor | `AlertDialog` + `OutlinedTextField` (`minLines` 3, `maxLines` 8) | `.sheet` + `NavigationStack` + `TextField(axis: .vertical)` (`lineLimit(3...8)`) |
| Build button (S10.f4) | `Button` (`CircleShape`, elevated) aligned bottom-center in a `Box` over the scrolling body | `.safeAreaInset(edge: .bottom)` `.borderedProminent` capsule `Button` |
| Pending comments (S10.f3) | in-sheet list + `BadgedBox` header toggle + bottom `Button` (filled) | `List` (swipe to delete, Edit action) + toolbar badge + `.safeAreaInset(edge: .bottom)` `.borderedProminent` button |
| Discard comments confirm (S10.f3) | `AlertDialog` | `.confirmationDialog` with a `.destructive` button |
| Text fields | `OutlinedTextField` | `TextField` inside a `Form` |
| Primary / secondary buttons | `Button` (filled) / `TextButton` or `OutlinedButton` | `.borderedProminent` + `.controlSize(.large)` / `.bordered` or plain |
| Progress | `CircularProgressIndicator` / `LinearProgressIndicator` | `ProgressView()` / linear `ProgressView` |
| S0.a banner | full-width `Surface` strip under the top bar | `.safeAreaInset(edge: .top)` strip |
| S0.c empty state, S8 blocked screens | `Column` with icon, `Text`s, `Button`s | `ContentUnavailableView` with `actions` |
| Feed (S6.d) | `LazyColumn` with stable keys | `ScrollView` + `LazyVStack` + `.defaultScrollAnchor(.bottom)` |
| Markdown | `ui/common/Markdown.kt` (Q4); the plan body (S10.f1) is wrapped in `SelectionContainer` with a Comment item added to the native selection toolbar | `Text(AttributedString(markdown:))`; the plan body (S10.f1) is a non-editable selectable `UITextView` (SwiftUI `Text` selects the whole text only) whose `textView(_:editMenuForTextIn:suggestedActions:)` adds Comment |
| Jump to latest (S6.e) | `SmallFloatingActionButton` | overlay `Button` with SF Symbol `arrow.down` |
| Composer (S6.f), attach, model sheet (S6.h) | `OutlinedTextField` (`minLines` 2, `maxLines` 6, `ImeAction.Default`) + attach `IconButton` (`PickMultipleVisualMedia(4)`) + thumbnails row + model `TextButton` / `ModalBottomSheet` + send button in a bottom bar with `imePadding()`: `FilledIconButton` when Send is primary, `FilledTonalIconButton` while an unanswered S7 card is visible | `TextField(axis: .vertical)` + button in `.safeAreaInset(edge: .bottom)`: `.borderedProminent` when Send is primary, `.bordered` while an unanswered S7 card is visible |
| Question Submit (S7.e) | `Button` (filled) while it is the S6 primary; `FilledTonalButton` otherwise (for example, a second visible card) | `.borderedProminent` while it is the S6 primary; `.bordered` otherwise |
| Question choices (S7.c) | `RadioButton` / `Checkbox` rows in `selectableGroup()` | `Button` rows with a `checkmark` SF Symbol and `.isSelected` trait |
| Pairing code (S3.b) | `displaySmall`, monospace digits | `.largeTitle.monospacedDigit()` |
| Icons | Material Symbols (`Icons.Rounded.*`) | SF Symbols |
| Haptics (accepted, denied, send failed) | `performHapticFeedback(CONFIRM / REJECT)` | `.sensoryFeedback(.success / .error)` |

**Theme, natively.** Dark only, accent `#e25b5b`.
- Android: one Material 3 `darkColorScheme` built from the desktop tokens (see Theming), with stock M3 components on top.
- iOS: `.preferredColorScheme(.dark)`, the accent as the app `tint` / `AccentColor` asset, and system semantic colors for backgrounds and labels.
