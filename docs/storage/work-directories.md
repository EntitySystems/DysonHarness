# Work directories

Registered local folders that own agent sessions (Cursor-style workspace roots). Same SQLite DB as models/sessions ([models.md](models.md)). Work directories are **subject-owned**; see [cloud-hosting.md](cloud-hosting.md).

Contracts: `IDysonWorkDirectoryRepository` in `Harness.Abstractions`. Implementation: `Harness.LocalDb`.

## Schema

### `work_directories`

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK |
| `SubjectId` | Owning subject |
| `Name` | Display name (defaults to folder name) |
| `AbsolutePath` | Normalized full path; **unique** per `(SubjectId, AbsolutePath)` |
| `CreatedUtc`, `LastOpenedUtc` | `DateTime` UTC |
| `GitOrigin` | Raw `git remote get-url origin`, or null if not a git repo / no origin |
| `GitProvider` | Classified slug (`github` / `gitlab` / `azure-devops` / `cursor-origin` / `other`), or null |

### Sessions link

`sessions.WorkDirectoryId` → `work_directories.Id` (`OnDelete(SetNull)`). Existing rows may be null; **new sessions require** a selected work directory. Both session and workdir must belong to the same subject. The workdir's Meta Agent session tree is owned by the workdir and is deleted with it (see `DeleteAsync` below).

### `work_directory_configurations`

Per-workdir JSON config document (extensible `JsonNode`), cascade-deleted with the work directory.

| Property | Notes |
| -------- | ----- |
| `WorkDirectoryId` | Guid PK / FK → `work_directories.Id` (`OnDelete(Cascade)`) |
| `SubjectId` | Owning subject (same as workdir); indexed |
| `ConfigJson` | TEXT — serialized `JsonNode` |
| `UpdatedUtc` | `DateTime` UTC |

v1 keys:

```json
{ "mcpActive": true }
```

Missing row ⇒ treat as `{ "mcpActive": true }` (opt-out via settings). Helpers: `DysonWorkDirectoryConfig.TryGetMcpActive` / `WithMcpActive`.

`forkWorktree` (bool) is the per-workdir default for the composer **Worktree** checkbox. Missing key, null document, or non-boolean ⇒ **false** (opt-in only via explicit `true`). Helpers: `TryGetForkWorktree` / `WithForkWorktree`. `CreateDefault` stays `{ "mcpActive": true }` only — it does not write `forkWorktree`. The composer checkbox upserts this key on the **active** work directory (last value = default for **new** sessions on that workdir). New session create copies it into `sessions.WorktreeEnabled`. Do not store this default in `app_settings` (a git default must not leak onto a non-git workdir).

`extensions` (object) holds per-workdir extension choices ([engine/extensions.md](../engine/extensions.md)), written by Settings → Extensions → **Work directories**:

```json
{ "mcpActive": true, "extensions": { "gortex": { "enabled": true, "includeMode": "Discover" } } }
```

Fail-closed: only JSON `true` enables, only the exact string `"Include"` includes (anything else is Discover). Missing key ⇒ disabled. Helpers: `DysonExtensionWorkdirConfig.TryGet` / `With` (Engine; keeps every other key). Cascade-deleted with the row.

### `IDysonWorkDirectoryConfigurationRepository`

- `GetAsync(workDirectoryId)` — stored doc or default (does not materialize)
- `UpsertAsync(workDirectoryId, JsonNode config)` — insert/replace

## Custom MCP (`.dyson/mcp`)

One JSON file per server: `{workRoot}/.dyson/mcp/{serverId}.json` (Cursor/Claude-shaped: `type`/`command`/`args`/`env`/`cwd` or `url`/`headers`; optional `disabled`, `envFile`; `${env:VAR}` expansion).

- **Master switch:** workdir `mcpActive` (DB)
- **Per-server:** `disabled` in the JSON file
- **Include mode (per-server `includeMode`):** `"Include"` or `"Discover"` (exact, ordinal, case-sensitive). A missing key or JSON `null` means **Discover** — the default for every existing and new server, with no config rewrite or backfill (the new-server stub has no key). Only `"includeMode": "Include"` opts into automatic exposure: its tools are in every session catalog that mode, policy and server state permit. A **Discover** server still connects eagerly, but its tools stay out of a session's catalog until that session calls `DiscoverCustomMcp` (see [engine README](../engine/README.md)). Any other value (`"discover"`, `""`, `1`, `true`, an object…) is a parse error: `WriteAsync` rejects it, and on load the server is skipped and shows as `Error` (not connected, no tools); an invalid value never widens exposure. `includeMode` is independent of `disabled` (disabled means no tools in either mode). `DysonCustomMcpConfigLoader.SetIncludeModeAsync` writes `"includeMode": "Include"` for Include and removes the key for Discover, keeping every other key; the watcher-driven refresh re-applies it to all sessions. The modal shows an **Include mode** picker per server.
- **OAuth (`oauth`, http/sse/auto servers):** sign-in is on by default; no key is needed. `"oauth": false` turns it off, and so does an explicit `headers.Authorization` or a plain-http `url` that is not loopback (a 401 is then a plain error); OAuth needs an https endpoint or an http one on loopback. `"oauth": true` or `{ ... }` with optional keys: `clientId` (a pre-registered **public** client id, not a secret; honoured before CIMD/DCR), `scopes` (string array that trims the requested scopes), `callbackPort` (0..65535, 0 = random loopback port) and `clientMetadataUrl` (https; overrides Dyson's CIMD URL). Any other shape is a parse error. Keep `url` exactly as the server's `resource` (no trailing slash unless the server uses one): OAuth compares them exactly. **Tokens, refresh tokens and client secrets are never written to `.dyson/mcp/*.json`** (the file is copied into session worktrees and may be committed); they live encrypted in the app database, per subject, work directory and server ([models.md](models.md#mcp-oauth-credentials-mcp_oauth_credentials-mcp_oauth_clients)). Removing the work directory deletes its credentials. Flow and client order: [engine README](../engine/README.md#mcp-access).
- Engine: `DysonCustomMcpHost` (workdir refcount) + `DysonCustomMcpPromptUpdater` (FileSystemWatcher + debounce) merge `{serverId}__{toolName}` into session catalogs when active
- UI: cog on each workdir row → `WorkDirectorySettingsModal` (toggle, add/edit/restart/delete servers)
- **Extension rows:** servers an extension enables here (e.g. `gortex`) are not files; the host merges them from `DysonRuntimeExtensionMcpPipeline`. They have `ExtensionId` set, `ListCustomMcps` `source: "extension:{id}"` and an optional `note`. The modal shows them read-only ("Managed by Gortex · Settings → Extensions", plus **Restart**; no toggle, include picker, edit or delete). An extension id shadows a file server with the same id (that file server shows a reserved-id `Error`). `mcpActive` off turns extension servers off too. See [engine/extensions.md](../engine/extensions.md)

## `IDysonWorkDirectoryRepository`

Result-pattern functional repository (current subject only; cross-subject get-by-id → error). SQLite busy/locked contention on **every** method returns an error Result (never throws) after `DysonDbAccessor.SaveChangesAsync` retries are exhausted; other failures (not found, generic errors) still return error Results as before. This is defensive hardening for concurrent harness processes — measured boot reads/writes here are ~10-60ms and were never the app-boot bottleneck (see [ui/README.md](../ui/README.md#work-directories)).

- `CreateAsync(absolutePath, name?)` — normalize path, require directory exists, unique path within subject
- `GetAsync` / `ListAsync` (ordered by `LastOpenedUtc` desc)
- `TouchOpenedAsync` — bump `LastOpenedUtc` when switching active. `LastOpenedUtc` is bookkeeping and a failed bump is tolerable.
- `UpdateGitMetadataAsync(id, gitOrigin, gitProvider)` — persist or clear classified origin (both values may be null). Boot/activation (`RefreshGitOriginAsync`) is a write on the startup path; busy/locked must not throw.
- `DeleteAsync` — removes the registration (not the disk folder) in **one** `SaveChanges` transaction: every Meta Agent root on the workdir and its descendants (drones, explores, reviews) deepest-first (turns, session logs, todos cascade), then the workdir row (plans, meta scratch files, `work_directory_configurations`, plugin installations cascade). The Meta Agent and worktree-path guards of session delete do not apply here; drone git worktrees stay on disk. Any **other** session still on the workdir **blocks** the delete with `Cannot remove work directory while {n} session(s) still reference it. Delete those sessions from the sidebar first.` and nothing is deleted. `usage_requests` (no FK) is left as analytics.
- UI path: `WorkDirectorySwitcher` → `DysonUiHost.DeleteWorkDirectoryAsync` → `DysonSessionRuntime.ReleaseWorkDirectoryMetaTreesAsync` (stops live subagents, cancels prompts, clears queues, waits up to 10 s, flushes persistence, unregisters and disposes leases; on timeout returns `Could not stop the running agents for this work directory; nothing was deleted.`) → host unregisters/clears focus → `DeleteAsync`. After a successful delete the host also calls `DysonExtensionService.OnWorkdirDeletedAsync` (Local mode), which disables every extension enabled in that work directory, so its processes stop and its tools leave sessions ([engine/extensions.md](../engine/extensions.md)).

## Git origin refresh (`DysonWorkDirectoryService`)

Concrete Engine type (no extra interface). `RefreshGitOriginAsync` runs `DysonGitInfo.TryGetOriginAsync` on the registered `AbsolutePath`, classifies with `ClassifyProvider` / `ToStoredSlug`, and writes both columns via `UpdateGitMetadataAsync`. Detection failure (no git, timeout, no origin) writes `null`/`null` so a removed remote does not stay `github`. `GetAsync` failure is returned as-is (no invented row).

Refresh is **activation-only**, not every `GetAsync` (file tree, git rail, and settings stay hot reads):

1. `WorkDirectorySwitcher.AddAsync` after successful `CreateAsync`
2. `WorkDirectorySwitcher.SelectAsync` after successful `TouchOpenedAsync`
3. `Home.CompleteBootMetadataAsync` — stored-id boot defers `TouchOpenedAsync`, `RefreshGitOriginAsync`, and `RefreshGitBranchAsync` until after the splash dismisses, so none of them are on the awaited boot path. The fallback `ListAsync` activation path still refreshes inline.
4. `DysonUiAgentSessionRuntimeFactory.CreateRootAsync` / `LoadAsync` after a successful workdir `GetAsync`

`GetGitProvider(entity | stored, origin)` maps the stored slug (`cursor-origin` → `CursorOrigin`); empty stored classifies from origin; else `None`.

## Native folder pick

`DysonNativeFolderPicker.PickFolderAsync()` opens a host-process OS dialog (Windows `IFileOpenDialog` folders, macOS `osascript`, Linux `zenity`/`kdialog`). Blazor Interactive Server calls this from C# on the server machine — requires an interactive desktop session. Same API is intended for a future WebView2 host ([packaging/webview.md](../packaging/webview.md)).

## Git branch (UI)

`DysonGitInfo.TryGetBranchAsync` accepts a native absolute path or an initialized `IDysonWorkspaceFileSystem` (uses `NativeRootPath`). Runs `git -C path rev-parse --abbrev-ref HEAD`. The ≈2s budget covers the process and the stdout/stderr pipe drain (not only `WaitForExit`). Used for the composer branch chip; unrelated to build-time `DysonBuildInfo.BranchName`. When a session is focused, the chip (and the Files / Git rails) follow that session’s workspace root — the bound worktree path if set, otherwise the registered `AbsolutePath` — not only the work-directory row.

## Session git worktrees

A session may fork a **private git worktree** of the registered checkout. Project identity stays on `sessions.WorkDirectoryId` (sidebar, session list filter, MCP master switch, plugins). The session workspace root used by tools, shells, file tree, git rail, and the branch chip is `WorktreeAbsolutePath ?? registered AbsolutePath`.

Do **not** register the worktree as another `work_directories` row. Do **not** mutate `work_directories.AbsolutePath`.

Layout (engine `DysonSessionWorktree.EnsureAsync` / `MergeAsync` / `RemoveAsync`):

- Path: sibling `{parentOfRepo}/{repoName}.dyson-worktrees/{sessionId:N}` (git refuses a worktree inside the main tree)
- Branch: `dyson/{first 8 hex of sessionId:N}` from `HEAD`
- Untracked harness copy (dest-missing only): `openrules.json`, `AGENTS.md`, `.dyson/mcp/`, `.dyson/skills/`. Do not copy `.dyson/plans` or `.dyson/temp`.

Created only on the first **Work**-mode mutating start (`DysonUiHost.PromptAsync` user prompt, or `BuildPendingPlanAsync` before BeginBuildPlan) when the root has `WorktreeEnabled` and no path yet. Plan / Ask / Review never create one. A Meta Agent Drone spawn with `useWorktree` true also calls `EnsureAsync` (not only the first Work send). `useWorktree` false does not call `EnsureAsync`. Optional `existingWorktreePath` only changes that child’s work directory; it does not create a worktree or set worktree columns. Empty “Start new session” does not leave orphan checkouts. If enabled but the workdir is not a git repo, that send fails with the exact error `Worktree is enabled but this work directory is not a git repository.`

Custom MCP host stays **workdir-id** keyed (one `.dyson/mcp` config / refcount). Tool cwd is the session filesystem (`NativeRootPath` — worktree when bound).

v1 does **not** auto-remove the checkout on session delete. Merge or Remove first (composer, while locked). Persistence and delete guards: [sessions.md](sessions.md). Git helpers: [engine api-surface](../engine/api-surface.md)#git.

## Workspace filesystem

Sandboxed IO for tools, FileManager, file tree, and viewers goes through `IDysonWorkspaceFileSystem` (contracts in `Harness.Abstractions`):

- Call `InitializeAsync(subjectId)` before any IO or watcher creation. Local subject is fixed: `DysonWorkspaceSubjects.LocalFs` (`"local_fs"`). This is **not** the same as persistence `DysonSubjects.Local` (`"local"`) — see [cloud-hosting.md](cloud-hosting.md). Wrong subjects are rejected; IO before init fails.
- `NativeRootPath` is always the host-visible root for shells, `git -C`, and `Process.WorkingDirectory` (local path, mapped drive, or UNC/SMB mount — including Azure Files mounts).
- Prefer `DysonWorkspaceFileSystems.CreateLocalAsync(absolutePath)` — validates the directory exists, constructs `DysonLocalWorkspaceFileSystem`, and initializes with `"local_fs"`.
- Live updates: `CreateWatcher()` → `IDysonWorkspaceChangeWatcher` (`FileSystemWatcher` on the native root today).
- I/O members are TAP (`FileExistsAsync`, `ReadAllTextAsync`, `WriteAllTextAsync`, `EnumerateEntriesAsync`, …). Path math (`ResolvePath` / `GetRelativePath`) and `CreateWatcher()` stay sync. Sync syscalls inside those TAP methods run on four dedicated workspace IO threads, not the shared thread pool.
- `MoveAsync(sourceRelativePath, destinationRelativePath)` renames/moves files or directories inside the sandbox (rejects escape, destination collision, and moving a directory into itself). The rail file tree uses this for folder rename from the folder context menu; watcher `Renamed` events refresh the tree.

For Azure Files (and similar) on this product path: mount the share (credentials/lifecycle owned by the host), then use `CreateLocalAsync` over the mount path — not a separate byte-API backend. `work_directories.AbsolutePath` remains the native root string. Custom `IDysonWorkspaceFileSystem` implementations are for cloud hosts that need different storage semantics (see below).

### Cloud hosting / custom implementations

Persistence subjects, shared providers, cookies, and RBAC: [cloud-hosting.md](cloud-hosting.md).

Workspace FS note (not a shipped cloud host): Dyson ships **only** `DysonLocalWorkspaceFileSystem` — local disk, SMB, and UNC mounts (including Azure Files mounts). That is the desktop / single-host path.

Cloud or multi-tenant hosts **must implement** their own `IDysonWorkspaceFileSystem` (and usually `IDysonWorkspaceChangeWatcher`) to match their storage, auth, and isolation model. Wire it through the same session, tool, and UI call sites that today use `CreateLocalAsync`.

- Use `InitializeAsync(subjectId)` for auth and partitioning. Local uses `"local_fs"`; cloud subjects are host-defined.
- `NativeRootPath` remains required for shells and `git`. Cloud hosts that keep `ShellExecute` must still expose a host-visible path (e.g. per-session mount or sandbox cwd). If a host cannot provide that, it must gate or replace shell tools itself.
- Other host concerns cloud consumers typically own (not provided by the local desktop app): identity binding to persistence subjects, per-user/session shell isolation, folder-pick UX, and process-wide UI singletons (file tree / long-running shells). Shared/multi-tenant persistence uses the Abstred repository interfaces (LocalDb or an external provider) — not a second ad-hoc SQLite layout.

## Workspace artifacts (`.dyson`)

Plan mode publishes markdown under `{workRoot}/.dyson/plans/{slug}-{hash}.md` via `DysonFileManager` (constructed from an initialized workspace FS) / `SubmitPlan`. Paths stay sandboxed under the work root. See [engine README](../engine/README.md) (Plan artifacts).

`CreateFile(isTempFile: true)` creates visualization source artifacts under `{workRoot}/.dyson/temp/`. Temp mode accepts only a requested leaf name with an extension, sanitizes it, adds a cryptographically random 24-hex-character suffix before that extension, and returns the resulting workspace-relative path (for example, `.dyson/temp/chart-<random>.html`). The directory is git-ignored; files are bounded to 512 KiB UTF-8 each and are **not automatically cleaned up**. A later `RenderHtmlVisualization` call must use the exact returned path verbatim as its matching `tempFile`; it cannot infer or construct a temp path. There is no `CreateTempFile` MCP tool or automatic cleanup service. `WriteTempFile` is the Meta Agent-only caller of that same writer, and `ReadTempFile` reads only those generated paths.

Agent skills may live under `{workRoot}/.dyson/skills/{name}/` (entry `SKILL.md` or first `*.md`). `LoadSkill` / composer `/skill-` resolve **included** embedded `Resources/Skills` first, then `.dyson/skills`, then a literal work-relative path, then **openrules.json `AgentOptional`** Rules/Skills (local or http(s) `Path`; optional `Providers` filter). See [docs/openrules/README.md](../openrules/README.md). Work-root `openrules.json` (or implicit `AGENTS.md`) injects the raw `openrules.json` file (or a `(missing: openrules.json)` warning when implicit Root still applies) **before** Root and provider-filtered `AutoInclude` bodies into the session system prompt on create/load/mode change. MCP **`InitializeOpenRules`** creates a default manifest (EntitySystems openrules `SKILL.md` URL, no `Providers`) when the file is missing. Workdir settings (`WorkDirectorySettingsModal`) can flip Mode on existing Rules/Skills rows (`AgentOptional` ↔ `AutoInclude`) via `DysonOpenRules.SetEntryModeAsync`.

Composer **`/skill-search`** (Skills Directory and other explorer providers) installs registry packages into the same `.dyson/skills/{slug}/` tree **and** appends an openrules.json AgentOptional Skills reference to the installed `SKILL.md` (creates the default manifest if missing) — see [docs/ui](../ui/README.md)#skill-search.

### Project plugins

Composer **`/plugins`** can explicitly install a validated package for the active work directory:

- immutable package payload: `{workRoot}/.dyson/plugins/{normalized-plugin-id}/{version-or-content-id}/`
- client-managed persistent data: `{workRoot}/.dyson/plugin-data/{normalized-plugin-id}/`

A project install requires the active registered work-directory id plus its initialized `IDysonWorkspaceFileSystem`; the host never falls back to a global root or another work directory. The persisted installation row records that owning work-directory id, and repository/catalog reads expose project rows only for the requested subject-owned active work directory. For a duplicate normalized id, the project record shadows the global record for that workspace; components from the two scopes are never merged.

Preview is scope-independent and inert. The modal shows the exact project destination only after validation, leaves both project/global actions unselected, and disables project installation when there is no active work directory. Local folders are copied into staging rather than used in place. Package import does not mutate `.dyson/skills`, `.dyson/mcp`, or `openrules.json`, and does not execute package content.

Current limitation: project package inspection/enablement/uninstall APIs exist in the engine, but the UI currently exposes only the import flow; there is no installed-plugin work-directory settings panel yet.

## UI

Sidebar `WorkDirectorySwitcher` lists registered dirs in `ListAsync` order (`LastOpenedUtc` desc, same as `ListWorkdirs`) and filters `SessionList` by the active id. A successful switch or add moves that row to the front of the open panel. Both `Home` and the meta page write `localStorage` key `dyson-workdir` on switch; `Home.HydrateWorkDirectoryAsync` reapplies that key when Home mounts. The switcher itself does not write the key. Right-rail **Files** tree: right-click a **folder** for Rename (inline; `await` workspace `MoveAsync`) or Open in Explorer / Finder / file manager (`DysonOsLauncher.OpenFolderAsync`). See [docs/ui/README.md](../ui/README.md).
