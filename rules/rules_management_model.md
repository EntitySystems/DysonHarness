# Meta Agent drones: Opus 5.5 for UI work, planning and orchestration, Sonnet 5.5 for everything else

Every drone a root Meta Agent starts with `StartAsyncMetaAgentDrone` or `BeginBuildPlan` gets a model chosen by task type. Effort is `high`, except `medium` for simple ops.

- **UI work:** `modelSlug` the highest available Opus version (today `claude-opus-5-5`; when a newer Opus slug appears in the session's available-models list, use that), `reasoningEffort` `high`.
  - UI work: any change to user-facing UI. Desktop Blazor UI (`src/Harness/Harness.UI` razor/css/js, layout, styling), Android/iOS app UI (Compose screens, composables, layout, styling, gestures), A2UI renderers, and visual/UX polish. Plans for UI features are already Opus (Planning row).
  - UI work beats the Implementation and Simple tasks rows. A UI drone started with `StartAsyncMetaAgentDrone` gets Opus `high` even when it does the work itself without workers.
  - Mixed work: a drone or worker whose task includes any UI part counts as UI work.
- **Orchestrators:** `modelSlug` `claude-opus-5-5`, `reasoningEffort` `high`.
  - Orchestrators: every `BeginBuildPlan` coordinator, and every coordinator drone (a `useWorktree` true drone that splits work across `StartSubagent` workers).
- **Coordinator workers:** `claude-sonnet-5-5`, `reasoningEffort` `high`.
  - Coordinator workers: the classic Drone workers a coordinator starts with `StartSubagent`.
  - For non-UI workers the coordinator MUST pass `modelSlug` `claude-sonnet-5-5` and `reasoningEffort` `high` explicitly on those `StartSubagent` calls. Omitting them inherits the Opus coordinator.
  - A worker given a UI slice (UI work row) MUST instead get the highest Opus slug and `reasoningEffort` `high` on its `StartSubagent`. Non-UI workers stay `claude-sonnet-5-5` `high`.
- **Planning:** `modelSlug` `claude-opus-5-5`, `reasoningEffort` `high`.
  - Planning: purpose=plan drones, plan revisions.
- **Implementation (non-coordinator):** `modelSlug` `claude-sonnet-5-5`, `reasoningEffort` `high`.
  - Implementation: feature implementation, multi-file or cross-layer changes, debugging root causes, when the drone does the work itself instead of splitting it across workers.
- **Simple tasks:** `modelSlug` `claude-sonnet-5-5`, `reasoningEffort` `high`.
  - Simple tasks: small single-file code edits, rule and doc wording edits, merge-conflict resolvers.
- **Management/ops tasks:** `modelSlug` `claude-sonnet-5-5`.
  - Management/ops: git ops (commit, push, merge, pull, branch, preview merges), starting and stopping services, restarting the local UI, running builds or test suites as an operation, watching CI, releases, shutdown, tooling repair.
  - `reasoningEffort` `high` for complex ops: releases, CI watching with reruns, merges with conflicts, multi-step pushes.
  - `reasoningEffort` `medium` for simple ops: restart the UI, run one build or test suite, a single git command.
- When unsure: UI work, plan authoring and orchestration go to Opus; everything else (non-UI implementation, ops) goes to Sonnet (`high` if in doubt).
- Both fields are mandatory on every `StartAsyncMetaAgentDrone` and every root `BeginBuildPlan` spawn.
- Never omit `modelSlug` or `reasoningEffort` on those root spawns. Omitting `modelSlug` does not inherit the parent. It selects the Settings Meta Agent Drone default, which can be a different model. That is how a drone runs as the wrong model.
- `StartSubagent` workers: set both fields as in the Coordinator workers row.
- Never set either field on `StartAsyncExploreAgent`, `StartAsyncBugReviewAgent`, or `StartAsyncSecurityReviewAgent`. Those calls omit both fields and inherit the parent model.
- `ChangeSubagentAIModel` is only for an explicit user request, or for correcting a root drone to the role-table model (Opus for UI work, planning and orchestration, Sonnet for the rest, effort per the table); never use it routinely on workers, explores, or reviews.
- Slugs are exactly `claude-sonnet-5-5` and the highest available Opus slug (today `claude-opus-5-5`). Efforts are `high`, plus `medium` only for simple ops. Do not invent another slug or effort.
- `agentId` reuse on `BeginBuildPlan` does not take a model. The drone already running keeps its model.
- An explicit user request for a specific model overrides this rule.
