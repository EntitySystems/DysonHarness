# DysonHarness

AI model harness.

## Todos

- [x] Define harness architecture
- [x] Add model provider interface
- [x] Wire up first provider (demo + OpenAI-compatible)
- [ ] Add evaluation / run loop
- [ ] Cloud hosting support (subject-scoped storage, shared model providers, forever subject cookie; see [docs/storage/cloud-hosting.md](docs/storage/cloud-hosting.md))
- [ ] Meta Agent mode (page-launched orchestrator; [docs/engine/meta-agent.md](docs/engine/meta-agent.md))

## Docs

- Engine: [docs/engine/README.md](docs/engine/README.md) · [api-surface](docs/engine/api-surface.md) · [meta-agent](docs/engine/meta-agent.md) · [extensions](docs/engine/extensions.md)
- OpenRules: [docs/openrules/README.md](docs/openrules/README.md) (`openrules.json` + Root/AutoInclude system prompt)
- Storage: [docs/storage/cloud-hosting.md](docs/storage/cloud-hosting.md) · [models](docs/storage/models.md) · [sessions](docs/storage/sessions.md) · [plans](docs/storage/plans.md) · [scratch](docs/storage/scratch.md) · [subagent-reports](docs/storage/subagent-reports.md) · [file-changes](docs/storage/file-changes.md) · [work-directories](docs/storage/work-directories.md)
- Inference providers: [docs/inference-providers/README.md](docs/inference-providers/README.md)
- UI: [docs/ui/README.md](docs/ui/README.md)
- Remote access: [docs/remote/README.md](docs/remote/README.md) (LAN API, mDNS, pairing, hub contract)
- Mobile: [docs/mobile/README.md](docs/mobile/README.md) (Android + iOS remote clients; build, run, emulator tips)
- Packaging: [docs/packaging/releases.md](docs/packaging/releases.md) (continuous downloads: zips + Windows MSI) · [webview.md](docs/packaging/webview.md) (Windows WebView2 host + macOS WKWebView host, each with an agent browser window)

## Rules

- Feature work must be performed on the `dev-bleeding-edge` branch. Before editing, agents must verify the current branch and switch to `dev-bleeding-edge` if necessary. If feature changes are already uncommitted on another branch, commit them there before switching so no work is lost, then move or cherry-pick the commit onto `dev-bleeding-edge` as appropriate.
- C#: [rules/rules_csharp.md](rules/rules_csharp.md)
- Engine/UI boundary: [rules/rules_engine_ui.md](rules/rules_engine_ui.md)
- Skills: [rules/rules_skills.md](rules/rules_skills.md)
- Docs: [rules/rules_docs.md](rules/rules_docs.md)
- UI restart: [rules/rules_ui_restart.md](rules/rules_ui_restart.md)
- Android restart: [rules/rules_android_restart.md](rules/rules_android_restart.md) (after `mobile/android` changes merge, install the debug build and relaunch the app on the user's devices; keep app data, skip agent test emulators)
- iOS restart: [rules/rules_ios_restart.md](rules/rules_ios_restart.md) (after `mobile/ios` changes merge, build on the Mac mini and install over the existing app on the user's iPhone, then relaunch; keep app data)
- UI CSS isolation: [rules/rules_ui_css.md](rules/rules_ui_css.md) (new CSS in `<Component>.razor.css`; tokens/keyframes stay in `app.css`)
- Blazor circuit: [rules/rules_blazor_circuit.md](rules/rules_blazor_circuit.md) (no sync or blocking work on the circuit without a thread-pool hop)
- Mobile parity: [rules/rules_mobile_parity.md](rules/rules_mobile_parity.md) (Android + iOS apps in mobile/ keep functional parity, each in native code; every change lands in both)
- A2UI mobile parity: [rules/rules_a2ui_mobile_parity.md](rules/rules_a2ui_mobile_parity.md) (every `DysonA2uiCatalog` component, kit function and built-in func has a native Android renderer; iOS is a PARITY.md `todo` until the app exists; adding one updates the `mobile/contract-fixtures/v1/a2ui-*.json` fixtures and the PARITY.md A2UI matrix; guarded by `A2uiMobileParityTests`)
- Android event bus: [rules/rules_android_event_bus.md](rules/rules_android_event_bus.md) (Android cross-component events, hub pushes, connection changes and notifications go through `AppEventBus` topics built by `Topics`; UI-only state and current values stay in Compose/ViewModel `StateFlow`)
- Ponytail (lazy senior, mandatory): [rules/rules_ponytail.md](rules/rules_ponytail.md)
- Management model (Dyson only): [rules/rules_management_model.md](rules/rules_management_model.md) (every root Meta Agent `StartAsyncMetaAgentDrone` and `BeginBuildPlan` sets both `modelSlug` and `reasoningEffort`; the latest Opus `high` for planning (purpose=plan drones, plan revisions) and orchestration (`BeginBuildPlan` coordinators, coordinator drones); UI work (any user-facing UI: Blazor UI, Android/iOS app UI, A2UI renderers, visual/UX polish; mixed work counts) must use the latest Opus `high` and beats the implementation/simple rows; the latest Sonnet `high` for non-UI, non-coordinator implementation, simple tasks and ops (`medium` for simple ops); when unsure: Opus for UI work, plan authoring and orchestration, Sonnet for everything else; omitting the model selects the Settings Meta Agent Drone default, not the parent; a coordinator MUST pass `modelSlug` the latest Sonnet and `reasoningEffort` `high` on its non-UI `StartSubagent` workers, and the latest Opus with `high` on UI-slice workers; "latest" of a type = the slug of that family with the highest version number in the session's available-models list, passed exactly, never invented; explores and reviews inherit the parent model)
- Bug review (Dyson only): [rules/rules_bug_review.md](rules/rules_bug_review.md) (every Meta Agent Drone with `useWorktree` true and commits calls `StartAsyncBugReviewAgent` on its diff after the final commit and before the completed report that merges; fix findings, add a "Bug review" section to the report; exception: a diff touching only markdown/docs/rules files (no code, project, config, script or build files) skips the review and the report says "Skipped: docs/rules-only diff")
- Cursor rules migration: [rules/rules_cursor_rules.md](rules/rules_cursor_rules.md) (aimed at Cursor; `.cursor/` is gitignored, rules live in `rules/`)
- Model roles: [rules/rules_model_roles.md](rules/rules_model_roles.md) (migrated from `.cursor/rules/model-roles.mdc`)

## Skills

All skills must live under [`skills/`](skills/).

- C# / .NET: [skills/csharp/SKILL.md](skills/csharp/SKILL.md)
- EF Core + SQLite: [skills/ef-core-sqlite/SKILL.md](skills/ef-core-sqlite/SKILL.md)
- Modern and fluid UI/UX styling: [skills/modern-fluid-ui-ux-styling/SKILL.md](skills/modern-fluid-ui-ux-styling/SKILL.md) (AgentOptional; LoadSkill `modern-fluid-ui-ux-styling`)
- Dyson A2UI (Meta Agent only): [skills/dyson-a2ui/SKILL.md](skills/dyson-a2ui/SKILL.md) (`RenderA2ui` format, kit, question forwarding; AutoInclude with `Modes: ["MetaAgent"]`; also embedded in Harness.Engine and built into every root Meta Agent prompt, deduped)

Repo-root [`openrules.json`](openrules.json) lists these rules/skills as AgentOptional for `LoadSkill` / `/skill-`, plus the EntitySystems openrules skill URL. Root `AGENTS.md` is always AutoIncluded into the session system prompt when this work directory is active.
