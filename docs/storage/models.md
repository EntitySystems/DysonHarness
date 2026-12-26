# Model providers, slugs & app data

EF Core SQLite under platform app data stores **model providers** and their **model slugs** (and sessions — see [sessions.md](sessions.md)). Persistence is subject-scoped; see [cloud-hosting.md](cloud-hosting.md). Providers stay **ephemeral**: build a live `DysonAgentProvider` from a selected slug (credentials via the parent provider) when starting or resuming a session; do not persist provider instances.

Contracts: `IDysonModelRepository`, `IDysonSubjectSettingsRepository`, `IDysonConfiguredShellRepository` in `Harness.Abstractions`. SQLite implementation: `Harness.LocalDb`.

For provider-specific slug catalogs, auth, and thinking/effort contracts, see [inference-providers/](../inference-providers/). This page remains the harness data model for providers and slugs.

## App mode

```csharp
public enum DysonAppMode { Dev = 0, Test = 1, Prod = 2 }
```

Prebuild scripts (`scripts/resolve-app-mode.sh` / `.ps1`) and MSBuild `GenerateAppMode` write `DysonBuildInfo.g.cs` with `Current` and `BranchName`. Branch resolution order:

1. `DYSON_APP_MODE` (`Dev` / `Test` / `Prod`) if set
2. `DYSON_BRANCH_NAME` if set (mapped like a git branch)
3. `GITHUB_REF_NAME` when `GITHUB_ACTIONS=true` and the ref is a branch (Actions checkouts are often detached `HEAD`)
4. `git rev-parse --abbrev-ref HEAD`
5. No git / failure → `Dev`

| Git branch | `DysonAppMode` | App-data folder |
| ---------- | -------------- | --------------- |
| `main`, `master`, `release-preview` | `Prod` | `DysonProd` |
| `develop`, `test`, `testing` | `Test` | `DysonTest` |
| anything else / no git | `Dev` | `DysonDev` |

`release-preview` shares **Prod** app data with `master`/`main`; the release **channel** (`stable` / `preview` in `version.json`) is independent of Dev/Test/Prod — see [packaging/releases.md](../packaging/releases.md).

## Platform paths (`DysonAppPaths`)

| OS | Base |
| ---- | ---- |
| Windows | `%LocalAppData%` (`LocalApplicationData`) |
| macOS | `~/Library/Application Support` |
| Linux | `$XDG_DATA_HOME` or `~/.local/share` |

`DYSON_DATA_ROOT` (runtime env var, `DysonAppPaths.DataRootEnvVar`) replaces the platform base when set; the value is made absolute with `Path.GetFullPath`. Use it to run two instances on one machine with separate data, e.g. a host and a client for a Remote PCs smoke test ([remote/README.md](../remote/README.md#desktop-client)). Only `DysonAppPaths` honours it: a few callers that read `LocalApplicationData` directly (`DysonZipArchives`, `DysonWindowsStaHost`, the GitHub provider) still share the real folder.

- `GetRoot(mode)` → `{base}/{DysonDev|DysonTest|DysonProd}`
- `GetDatabasePath(mode)` → `{root}/dyson.db`
- `GetLogFilePath(mode)` → `{root}/dyson.log` — host diagnostic file (not SQLite / not `session_logs`): UTF-8, Error+ only, written by the UI MEL `ILoggerProvider`; keeps the newest 5000 **physical** lines (`\n`)
- `GetPluginsDirectory(mode)` / `EnsurePluginsDirectory(mode)` → `{root}/plugins`
- `GetRuntimesDirectory(mode)` / `EnsureRuntimesDirectory(mode)` → `{root}/runtimes` (sibling of `dyson.db`; create on first install, not at UI startup)
- `GetExtensionsDirectory(mode)` / `EnsureExtensionsDirectory(mode)` → `{root}/extensions` (create on first install, not at UI startup)
- `GetPluginDataDirectory(mode)` / `EnsurePluginDataDirectory(mode)` → `{root}/plugin-data`
- `GetPluginSecurityDirectory(mode)` → `{root}/plugin-security`
- `GetPluginVariableProtectionKeyPath(mode)` → `{root}/plugin-security/variable-protection.key`
- The mode root/database directory is ensured at startup; plugin package/data roots, the protection-key directory, and `{root}/runtimes` are created only when their feature first writes them

Pinned Node/Python binaries (`DysonEmbeddedRuntimeInstaller.Pins`) unpack under `{root}/runtimes`. No pip/npm. Node download is x64 only (no arm64). Python download is Windows-only.

- Node v24.19.0: `{root}/runtimes/node/v24.19.0/node-v24.19.0-{win|darwin|linux}-x64/…` — Windows `node.exe`; macOS `bin/node`; Linux `bin/node` (official `.tar.gz`, not xz). URLs: `https://nodejs.org/dist/v24.19.0/node-v24.19.0-win-x64.zip`, `…-darwin-x64.tar.gz`, `…-linux-x64.tar.gz`. SHA best-effort: `https://nodejs.org/dist/v24.19.0/SHASUMS256.txt`.
- Python 3.14.7 Windows embed: `{root}/runtimes/python/3.14.7/python.exe` from `https://www.python.org/ftp/python/3.14.7/python-3.14.7-embed-amd64.zip`. Non-Windows `Probe` searches PATH for `python3` then `python` (not `python.exe` on Windows PATH).

Extensions (Settings → Extensions, Local only) install under `{root}/extensions/{id}`. Gortex: `gortex/{version}/gortex(.exe)` + `install.json` stamp (the disk is the install truth), transient `gortex/staging-{guid}/`, and the private Gortex state under `gortex/xdg/{config,data,cache}` (config files, the daemon store, `daemon.sock`). Uninstall deletes `{root}/extensions/gortex` whole. Layout and pins: [engine/extensions.md](../engine/extensions.md).

Speech (Settings → Voice) installs under `{root}/speech/{variant}` — `dev`, `test`, or for Prod the stamped channel `stable` / `preview` (unstamped Prod ⇒ `dev`). `DYSON_SPEECH_ROOT` overrides `{root}` in tests only. Layout: `install.json` (written last; shared python/torch/RID pins + one nullable package pin per model, so each model installs and uninstalls on its own; plan-97 stamps still read), `python/` (CPython 3.12.15), `torch/` (`torch==2.14.1+cpu`; `speech_torch_device` `rocm` uses a separate `torch-rocm/` of AMD ROCm 10.1.0 `torch==2.14.0+rocm10.1.0` plus the `rocm` 10.1.0 sdist, because that distribution is `import rocm_sdk` (built offline with the pinned setuptools and `--no-build-isolation`); Repair deletes a `torch-rocm/` whose `rocm_sdk/__init__.py` is missing and reinstalls the pins, and anything other than `rocm` stays on `torch/`), `phonon/{site,wheelhouse,model/model_phonon2_c4c_int6}`, `pocket/{site,wheelhouse,model/{model.safetensors,tokenizer.json,english.yaml},bridge.py,voices/alba.safetensors}`, `qwen/{site,wheelhouse,model/(7 files + speech_tokenizer/),bridge.py,voices/{VoiceId}.pt}`, `chatterbox/{site,wheelhouse,model/(9 files),bridge.py,voices/{turbo,VoiceId}.pt}`, `licenses/`, `staging/`, `install-gguf.json` (GGUF stamp, separate from the Python `install.json`), `nemotron/{runtime,model}` (`transcribe.dll` plus ggml modules, and the Nemotron Q5 GGUF), `crispasr/` (`crispasr.exe`, `openblas.dll`; CPU zip, stamp key `crispasr`), `crispasr-vulkan/` (Vulkan zip, stamp key `crispasr-vulkan`), and `{phonon,pocket,qwen,chatterbox}-gguf/{model,voices}`, `whisper-tiny/` and `whisper-base/` (`model/ggml-*.bin` plus `openvino/` IR), and `openvino/site` (Intel NPU wheels). Stamp keys in `install-gguf.json` include `whisper-tiny`, `whisper-base`, `openvino` (the openvino cp312 wheel sha), `whisper-tiny-openvino`, and `whisper-base-openvino`. GGUF installs other than Whisper do not use `python/` or `torch/`. Whisper uses the speech Python only for the NPU site, not torch. Never under the MSI install directory or beside the executable; an MSI upgrade does not touch it.

Single SQLite file holds providers, slugs, sessions, app settings, plugin installation metadata, and usage analytics for that mode. Plugin package/data payloads remain outside the database in their explicit project or global roots.

## Database

Shipped SQLite lives in **`Harness.LocalDb`** (not Engine). External hosts may implement the same Abstred repository interfaces against other backends.

- Packages: `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.EntityFrameworkCore.Design` (private) on LocalDb
- Connection: `DysonSqliteConfigurator` → `Data Source={path};Default Timeout=30`, plus `PRAGMA journal_mode=WAL` and `PRAGMA synchronous=NORMAL` on open
- `DysonDbContext` via `IDbContextFactory` at `DysonAppPaths.GetDatabasePath(DysonBuildInfo.Current)`
- Thread-safe entrypoint: singleton `DysonDbAccessor` (process-wide gate per DB path, fresh context per `RunAsync`)
- Repository impls depend on the accessor (or a pass-down context with single-thread ownership) — never a shared scoped long-lived `DbContext`
- DI: `AddDysonLocalDb(databasePath)` (UI / hosts); starts `DysonSqliteVacuumHostedService`
- Every 10 minutes, after a 10-minute initial delay, the hosted service `VACUUM`s through `DysonDbAccessor` when `PRAGMA freelist_count >= 64`
- Vacuum holds the writer gate for the duration (seconds on a large file). It reclaims **deleted** pages only; live `turns.ToolStateJson` / `session_logs` still dominate size
- `Database.Migrate()` **once** at startup; migrations under `Harness.LocalDb/Migrations/`
- Entity timestamps are `DateTime` (UTC). Do not use `DateTimeOffset` on EF entities or in EF `OrderBy` queries (SQLite limitation).
- `UpsertTurnAsync` retries EF concurrent-context / SQLITE_BUSY (5) / locked (6) before failing; other ops rely on the accessor gate + busy `SaveChanges` retry
- Existing rows migrate to `SubjectId = "local"` (`DysonSubjects.Local`)
- Change Stream rows (`file_changes`, per root session): [file-changes.md](file-changes.md)

### Subjects (`subjects`)

| Property | Notes |
| -------- | ----- |
| `Id` | string PK |
| `CreatedUtc` | `DateTime` UTC |
| `UserId` | string? — reserved for future user binding; unused now |

## Plugin installations (`plugin_installations`)

`DysonPluginInstallationEntity` / `IDysonPluginInstallationRepository` persist normalized installation state and provenance; package payloads and `PLUGIN_DATA` are filesystem-owned. Every row is subject-owned.

- `InstallScope = "Project"` requires a non-null `WorkDirectoryId` owned by the current subject and `PackageRoot` beneath that work directory's `.dyson/plugins/` tree.
- `InstallScope = "Global"` requires `WorkDirectoryId = null`.
- `ListAsync(null)` returns global records only. `ListAsync(workDirectoryId)` validates work-directory ownership and returns globals plus that project's records so later catalog code can apply project-over-global precedence.
- Component inventory, configuration schema, and diagnostics are JSON TEXT. Expected validation failures return `Result` / `VoidResult`; writes stamp UTC `InstalledUtc` / `UpdatedUtc`.
- Unique indexes prevent duplicate normalized ids in the same global or project scope and duplicate subject/package roots. Project rows cascade-delete when their work-directory registration is removed; filesystem package/data deletion remains an explicit lifecycle operation.

Migration `AddPluginInstallations` creates the table and filtered scope indexes. `AddDysonLocalDb` registers `IDysonPluginInstallationRepository`.

## Plugin protected variables and reviewed hooks

Plugin variable declarations remain package metadata in `plugin_installations.ConfigurationSchemaJson`; subject-owned values are separate rows in `plugin_variable_values`, keyed by installation and declared variable name. Values are AES-256-GCM envelopes, authenticated against subject id + installation id + variable name, and use a durable app-mode key at `DysonAppPaths.GetPluginVariableProtectionKeyPath(mode)` under `{root}/plugin-security/`. Ordinary APIs return declaration/presence metadata and redacted display text only. `ResolveAsync` returns a narrow redacted `DysonPluginSecretValue` wrapper for future trusted launch paths. No ambient environment fallback is used.

`plugin_hook_reviews` stores explicit subject-owned grants by installation + hook component + supported event, including permission strings, fail-open/fail-closed choice, timeout/output bounds, package checksum, reviewer timestamp, and revocation. Absence, revocation, disabled installations, undeclared hooks, and stale package checksums all deny activation. `plugin_hook_audits` is append-only through its repository API and contains bounded codes/counts/timing only—never variable values or raw hook output. This foundation does not execute hooks or intercept runtime events.

`AddPluginSecurityFoundations` creates all three tables. `AddDysonLocalDb` registers `IDysonPluginVariableValueRepository` and `IDysonPluginHookSecurityRepository`. A host that enables the Engine services must additionally create one mode-scoped `DysonPluginVariableProtector`, then register `DysonPluginVariableService` and `DysonPluginHookSecurityService` as scoped services. Future MCP/hook resolvers should call only `DysonPluginVariableService.ResolveAsync` at the final trusted launch boundary; they must not place plaintext in catalog models, diagnostics, events, logs, or persisted JSON.

Threat boundary: the app-mode key is deliberately shallow local-app protection, not a hardware/keychain or per-tenant cloud KMS. File permissions are restricted to the current Unix user where supported; compromise of the same OS account or app-data root can expose both key and ciphertext. Cloud hosts must replace this local key strategy with deployment-managed key protection before claiming tenant-grade secret isolation.

## MCP OAuth credentials (`mcp_oauth_credentials`, `mcp_oauth_clients`)

Created by migration `AddMcpOAuthCredentials`; `AddDysonLocalDb` registers `IDysonMcpOAuthCredentialRepository`. Both tables are subject-owned.

- **`mcp_oauth_credentials`** (`DysonMcpOAuthCredentialEntity`): one row per `(SubjectId, WorkDirectoryId, ServerId)` (unique index; FK to `work_directories`, cascade, so removing a work directory deletes its tokens). Columns: `ResourceUri` (normalized MCP endpoint; a changed `url` invalidates the row), `AuthorizationServer` (issuer, stored verbatim), `RevocationEndpoint?`, `CallbackPort?` (DCR only), `GrantedScopes?` (display only), `ExpiresUtc?` (access-token expiry), `ProtectedValue` (`byte[]`), `CreatedUtc` / `UpdatedUtc` (UTC).
- **`mcp_oauth_clients`** (`DysonMcpOAuthClientEntity`): the dynamically registered (DCR) client, one per `(SubjectId, Issuer)` (unique index), shared by every server and work directory using that issuer. Columns: `RegistrationEndpoint`, `RedirectUri` (including the registered loopback port), `TokenEndpointAuthMethod`, `ClientSecretExpiresUtc?`, `ProtectedValue` (client id + secret JSON), `CreatedUtc` / `UpdatedUtc`. Deleted on `invalid_client`, expiry, or a busy registered port. CIMD and pasted client ids need no row.
- **Encryption:** `ProtectedValue` is the AES-256-GCM envelope (same `DysonPluginVariableProtector`, key file and envelope v1 as plugin variables, via its generic `Protect` / `Unprotect(purpose, scope, …)`). Credentials: purpose `mcp-oauth`, scope `{subject}|{workDirId}|{serverId}|{resourceUri}` (the serialized SDK `TokenContainer`: access and refresh token, expiry, client registration). Clients: purpose `mcp-oauth-client`, scope `{subject}|{issuer}`. A row copied to another server, work directory, subject or resource fails to decrypt. Plaintext exists only in process memory (`DysonMcpOAuthTokenCache` mirrors it because the SDK reads it on every request) and is never logged or placed in status, errors, tool results or hub DTOs.
- **Threat boundary:** same as plugin variables above. The key file sits on the same disk as the DB, so this guards DB-only leaks and backups, not a local attacker with the whole user account (upgrade path: DPAPI / Keychain wrapping). The installed app and the 5181 debug UI use different app modes, hence different DBs and keys; each signs in separately.

## App settings (`app_settings`)

Subject-scoped key/value (`DysonAppSettingEntity`). Callers use `IDysonSubjectSettingsRepository` (`GetSettingAsync` / `SetSettingAsync`; null/whitespace value deletes). Composite PK `(SubjectId, Key)`.

| Property | Notes |
| -------- | ----- |
| `SubjectId` | Owning subject (composite PK with `Key`) |
| `Key` | Setting key |
| `Value` | text |

Known keys (`DysonAppSettingKeys`):
- `web_search_summarizer_model_slug_id` — Guid string of the model slug for web-search/fetch summarization; empty / missing ⇒ session model.
- `web_search_summarizer_reasoning_effort` — optional reasoning-effort override for that slug; empty / missing ⇒ the slug’s `DefaultReasoningEffort`. Edited via Settings → Agent behavior. Changing the companion slug clears this key.
- `fallback_chat_model_slug_id` — Guid string of the fallback chat model used after the session chat provider exhausts transient retries (11 attempts (10 retries); 429 after 2×10s), or immediately on **401 / 403**. Empty / missing ⇒ hop **disabled** (fail the turn after retries). Unlike other Agent behavior pickers, empty does **not** mean “use session model”. Edited via Settings → Agent behavior; hydrated onto `DysonAgentSessionConfig.FallbackChatProvider` at session create/resume. The hop is **per turn** and is **not persisted**: the session row keeps its chosen `ModelSlugId` / `ReasoningEffort`, the session reports the fallback model while that turn runs, and the next turn starts back on the chosen model, unless the model was explicitly changed (UI pick, `ChangeSubagentAIModel`) in between, in which case that pick stays.
- `fallback_chat_reasoning_effort` — optional reasoning-effort override for the fallback chat slug; empty / missing ⇒ the slug’s `DefaultReasoningEffort`. Cleared when the companion slug changes.
- Session model switch (user picker): allowed mid-turn within the same provider kind; persisted at once and applied at the next provider request of the running turn (the in-flight request finishes on the old model). A smaller `DefaultMaxTargetContextTokens` takes effect at that request through the existing compaction threshold.
- `turn_summarizer_model_slug_id` — Guid string of the model slug for the UI `/summarize` / turn-menu summarize worker only (not an agent tool); empty / missing ⇒ session model. Edited via Settings → Agent behavior.
- `turn_summarizer_reasoning_effort` — optional reasoning-effort override for the turn summarizer slug; empty / missing ⇒ the slug’s `DefaultReasoningEffort`. Cleared when the companion slug changes.
- `image_generation_model_slug_id` — Guid string of the dedicated model for `GenerateImage`. It is resolved only when the selected slug is enabled and its provider is credentialed, unmanaged direct OpenAI at `https://api.openai.com/v1`; empty, malformed, missing, disabled, or unsupported values leave image generation disabled. This has no reasoning-effort companion and never falls back to the session chat model. Edited via Settings → Agent behavior; hydrated onto `DysonAgentSessionConfig.ImageGenerationProvider` at session create/resume.
- `explore_model_slug_id` / `drone_model_slug_id` / `security_review_model_slug_id` / `bug_review_model_slug_id` — Guid strings of default model slugs for Explore / Drone / Security Review / Bug Review subagents when `StartSubagent.modelSlug` is omitted; empty / missing ⇒ inherit parent session model. Edited via Settings → Agent behavior; read from the database on each subagent start that omits `modelSlug` (`DysonAgentSessionConfig.AppSettings` → `TryGetSubagentDefaultWhenSlugOmittedAsync`; running children keep their model).
- `explore_reasoning_effort` / `drone_reasoning_effort` / `security_review_reasoning_effort` / `bug_review_reasoning_effort` — optional reasoning-effort overrides for those default slugs; empty / missing ⇒ the slug’s `DefaultReasoningEffort`. Cleared when the companion slug changes. Hydrate passes `null` (not `""`) for Default so `OpenAiCompatibleAgentProvider` still applies `slug.DefaultReasoningEffort`.
- `meta_agent_drone_model_slug_id` — Guid string of the default model slug for Meta Agent Drone subagents when the spawning tool omits `modelSlug` (not `StartSubagent`; that tool is not in the meta catalog); empty / missing ⇒ inherit parent session model. Edited via Settings → Agent behavior; read from the database on each subagent start that omits `modelSlug` (running children keep their model).
- `meta_agent_drone_reasoning_effort` — optional reasoning-effort override for that default slug; empty / missing ⇒ the slug’s `DefaultReasoningEffort`. Cleared when the companion slug changes. Hydrate passes `null` (not `""`) for Default so `OpenAiCompatibleAgentProvider` still applies `slug.DefaultReasoningEffort`.
- `tool_panel_width_percent` — chat tools column width as a percent of the turn content row (clamped 12–50, default 30); empty / missing ⇒ 30.
- `ui_rail_open` — `"true"` / `"false"`; right rail (files/git) open preference. Restored on desktop AppShell hydrate; narrow viewports still start with the rail closed (drawer UX) and re-apply this preference when returning to desktop. Intentional toggles (header button / backdrop close) persist. Missing ⇒ `"true"`.
- `ui_sidebar_open` — `"true"` / `"false"`; left sidebar open vs collapsed. Restored on AppShell hydrate; toggles persist. Missing ⇒ `"true"`.
- `ui_theme` — `"dark"` / `"light"`; Settings → General theme. Source of truth in `app_settings`; `theme.js` / `localStorage` (`dyson-theme`) is same-session cache + DOM apply. Missing ⇒ one-shot migrate from `localStorage`, then dark.
- `ui_accent` — `"blue"` / `"green"` / `"red"` / `"purple"` / `"amber"`; Settings → General accent. Same persistence as `ui_theme`. Missing ⇒ one-shot migrate from `localStorage`, then blue. Amber is honey (`#e09b58`), not a high-chroma orange.

- `agent_mode_tool_policy` — JSON `DysonToolPolicyDocument`: `modes.{Mode}.disabledTools` string arrays (denylist); optional `models.{slugGuid}.modes.{Mode}.disabledTools` plumbing for future per-model overlays (resolver ignores `models` in v1). Missing document / mode ⇒ all tools enabled. Edited via Settings → Agent modes (`DysonToolPolicyStore`).
- `automatic_code_review` — Automatic code review select: `"none"` / `"low"` / `"medium"` / `"high"` (`high` is display-only / unsupported and must not start a review). Edited via Settings → Agent behavior; host normalizes through `DysonTaskLifecycleFlow`.
- `automatic_code_review_action` — Automatic review follow-up: `"report_only"` (default) or `"automatically_fix"`; missing values are persisted as `"report_only"` without a schema migration.
- `preserve_reasoning_traces` — `"false"` turns off replay of stored reasoning items for finished turns; missing (or anything else) ⇒ on. The toggle deletes the row to turn it back on, so only `"false"` is ever stored. Read at the start of each prompt turn and held for that turn. Meta Agent ignores it (always on). Edited via Settings → Agent behavior.
- `tool_history_compaction` — experimental `DysonContextOptimizer` tool-history compaction; only `"true"` enables it. Missing ⇒ off (full tool history, cache-stable prefix). The toggle deletes the row to turn it off. Read at the start of each prompt turn in every mode, including Meta Agent. Turns already compacted stay compacted. Edited via Settings → Agent behavior.
- `end_of_task_auto_review` — **legacy** `"true"` / `"false"` (obsolete once `automatic_code_review` is written). Kept readable so first settings-page load can map false/missing → `none` and true + `self_review_intensity` → `low`/`medium`. Missing / other ⇒ off.
- `self_review_intensity` — **legacy** `"low"` / `"medium"` / `"high"` (obsolete once `automatic_code_review` is written). Missing / other ⇒ `"medium"`. Used only for the one-shot compatibility map.
- `cliproxy_api_key` / `cliproxy_management_key` / `cliproxy_port` — mirrors of the hard-coded `DysonCliProxyHost` constants (`DefaultApiKey` / `DefaultManagementKey` / `DefaultPort`) when a managed provider connects. Sidecar `keys.json` and these DB rows are not the authority.
- `xai_grok_credential:<guid>` — plaintext JSON of one native xAI OAuth credential (`type`, `access_token`, `refresh_token`, `id_token`, `token_type`, `expires_in`, `expired` / `last_refresh` as RFC 3339 UTC strings, `email`, `sub`, `base_url`, `token_endpoint`, `auth_kind`; same shape as CLIProxy `xai-*.json`). One row per credential, looked up **by handle** (the provider `ApiKey` `dyson-xai:<guid>`), never by subject, because the `IHttpClientFactory` handler has no subject scope; `SubjectId` is bookkeeping only (creator). Written by the singleton `IDysonXaiCredentialStore` / `DysonXaiCredentialStore` (over `DysonDbAccessor`, registered by `AddDysonLocalDb`); not reachable through `SetSettingAsync`. Never log the value.
- `xai_grok_consent_accepted` — `"true"` once the subject accepted the native xAI sign-in notice (unofficial Grok CLI identity, plaintext token storage); Connect is refused until set.
- `openai_codex_credential:<guid>` — plaintext JSON of one native ChatGPT Codex OAuth credential (`type`, `access_token`, `refresh_token`, `id_token`, `token_type`, `expires_in`, `expired` / `last_refresh` as RFC 3339 UTC strings, `email`, `account_id`, `plan_type`, `user_id`, `base_url`; same shape as CLIProxy `codex-*.json`, SIWC keys ignored). One row per credential, looked up **by handle** (the provider `ApiKey` `dyson-openai-codex:<guid>`), never by subject; `SubjectId` is bookkeeping only. Written by the singleton `IDysonOpenAiCodexCredentialStore` / `DysonOpenAiCodexCredentialStore` (registered by `AddDysonLocalDb`); not reachable through `SetSettingAsync`. Never log the value.
- `openai_codex_consent_accepted` — `"true"` once the subject accepted the native Codex sign-in notice (localhost redirect on port 1455, plaintext token storage); Connect is refused until set.
- `file_storage_s3` — JSON `{"endpointUrl","accessKeyId","secretAccessKey"}` for the subject-scoped S3-compatible image bucket. Empty/whitespace deletes the row. Read at each image call (`DysonS3FileStorage.ResolveAsync` via `DysonAgentSessionConfig.ResolveFileStorageAsync` and the composer upload), so root, child and already-running sessions see a save or disconnect immediately; nothing is hydrated or cached on the session. Secret is plaintext in SQLite (same as model API keys). Edited via Settings → File storage.
- `remote_access_enabled` — `"true"` turns on the LAN remote-access server ([remote README](../remote/README.md)); missing ⇒ off.
- `remote_access_port` — TCP port of the remote server; missing ⇒ 47100. A port in use is an error on the settings page (no fallback port).
- `remote_access_display_name` — name advertised over mDNS and shown on phones; missing ⇒ `Environment.MachineName`.
- `remote_install_id` — GUID "D" string, the stable install id (mDNS TXT `id`, `GET /api/remote/info`); created on first enable.
- `extensions.{id}.enabled` — `"true"` when the extension is globally enabled (`DysonAppSettingKeys.ExtensionEnabled(id)`); absent ⇒ off. Cleared on uninstall. Edited via Settings → Extensions.
- `extensions.{id}.settings` — compact JSON object of the extension's validated settings (`DysonAppSettingKeys.ExtensionSettings(id)`); written only after validation (and a live `Configure` when enabled). On read, unknown keys are dropped; corrupt or invalid ⇒ defaults plus an error on the card. Kept on uninstall. Per-work-directory choices live in `work_directory_configurations.ConfigJson` `extensions` ([work-directories.md](work-directories.md)).

`DysonToolPolicyStore` depends on `IDysonSubjectSettingsRepository` for the tool-policy document.

## Remote access (`remote_pairing_requests`, `remote_devices`)

Phone pairing for the LAN remote-access server ([docs/remote/README.md](../remote/README.md)). POCOs in `Harness.Abstractions/Storage/`, repository `IDysonRemoteDeviceRepository` (impl `DysonRemoteDeviceRepository` in LocalDb, Scoped; the Engine service uses it through `IServiceScopeFactory`). Local subject only (`DysonSubjects.Local`). Migration `AddRemoteDevices` (two `CreateTable` calls plus indexes).

`remote_pairing_requests` (`DysonRemotePairingRequestEntity`):

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK; also used by the desktop modal |
| `SubjectId` | required, indexed |
| `TicketHash` | string(64), required, **unique**: hex SHA-256 of the ticket bytes (the ticket itself is never stored) |
| `DeviceName`, `Platform`, `AppVersion` | validated input |
| `PairingCode` | string(6), shown on phone and desktop modal |
| `RemoteAddress` | shown in the modal |
| `Status` | int enum `DysonRemotePairingStatus` { `Pending`, `Accepted`, `Denied`, `Expired`, `Collected`, `Cancelled` }; `Cancelled` is set by the phone's `DELETE`, polls on it return 404 |
| `CreatedUtc`, `DecidedUtc?`, `ExpiresUtc` | `DateTime` UTC |
| `DeviceId?` | Guid FK to `remote_devices`, SetNull; set at collection |

Pending tickets are not durable across restart: on startup `Pending`/`Accepted` rows past `ExpiresUtc` become `Expired`; a sweep on each create/poll expires stale rows.

`remote_devices` (`DysonRemoteDeviceEntity`):

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK; the contract's `deviceId` |
| `SubjectId` | required, indexed |
| `Name`, `Platform`, `AppVersion` | |
| `TokenId` | string(22), required, **unique**: base64url of 16 bytes, the lookup key |
| `SecretHash` | string(64): hex SHA-256 of the secret bytes (the secret itself is never stored) |
| `CreatedUtc`, `LastSeenUtc?`, `RevokedUtc?` | `DateTime` UTC. `LastSeenUtc` is written at most once a minute. Revoked rows are kept for audit and hidden by default; the settings page offers Remove |

Settings keys: `remote_access_enabled`, `remote_access_port`, `remote_access_display_name`, `remote_install_id` (see [App settings](#app-settings-app_settings)). The self-signed certificate is a file, not a row: `{app-data}/remote/remote-cert.pfx`.

## Remote peers (`remote_peers`)

PCs this desktop has paired with as a **client** (plan 468; the server side above is the other direction). POCO `DysonRemotePeer` and `IDysonRemotePeerRepository` in `Harness.Abstractions/Storage/IDysonRemotePeerRepository.cs`, impl `DysonRemotePeerRepository` in LocalDb (`DbSet<DysonRemotePeer> RemotePeers`, registered by `AddDysonLocalDb`). Client state of this installation: there is no `SubjectId` column. Migration `AddRemotePeers` (one `CreateTable`, no extra indexes). The Connect to PC UI and the auto-reconnect run through `DysonRemotePeerConnector` ([api-surface.md](../engine/api-surface.md#master-machines)).

| Column | Notes |
| ------ | ----- |
| `PeerId` | Guid PK: the peer's install id (mDNS TXT `id`, `GET /api/remote/info`) |
| `Name` | required; the peer's display name |
| `LastHost`, `Port` | required host/IP that last answered, and its port |
| `Fingerprint` | required; the pinned lowercase hex SHA-256 of the peer's leaf certificate DER |
| `DeviceId?` | the `deviceId` the peer minted for this client at pairing |
| `TokenEnvelope?` | BLOB: the sealed bearer token. Null when unpaired or wiped (re-pair needed) |
| `CreatedUtc`, `LastConnectedUtc?` | `DateTime` UTC |
| `AutoReconnect` | true when the peer was connected at last exit; it reconnects at start. A peer left Offline never auto-connects |

**Token sealing.** `DysonRemotePeerTokenSealer` (Engine) wraps the plugin-variable protector `DysonPluginVariableProtector` (AES-GCM, 256-bit random key in a file under app data, written owner-only on Unix). `Seal(peerId, token)` produces the envelope `version(1) | nonce(12) | tag(16) | ciphertext`. The associated data is `DysonHarness.PluginVariable.v1`, the subject `local`, the peer id and the variable name `remote_peer_token`, so an envelope copied to another peer row fails to open. `Open` returns an error (never the envelope) when the row has no token or authentication fails. The token never appears in `app_settings`, logs, URLs or the Blazor circuit (the UI gets `DysonRemotePeerView`, which only says `HasToken`).

Repository semantics: `UpsertAsync` inserts, or updates only the identity fields (`Name`, `LastHost`, `Port`, `Fingerprint`, and `DeviceId` when non-null) of an existing row, which keeps its token, `CreatedUtc`, `LastConnectedUtc` and `AutoReconnect`. `SetTokenAsync`, `ClearTokenAsync` (also clears `AutoReconnect`), `MarkConnectedAsync` and `DeleteAsync` are separate calls; the first three return `unknown_peer` for a missing row.

## Configured shells (`configured_shells`)

Subject-owned shell catalog for MCP `ShellExecute` / long-running shell tools (`DysonConfiguredShellEntity` / `IDysonConfiguredShellRepository`). Not stored in `app_settings`.

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK |
| `SubjectId` | Owning subject |
| `Name` | Unique case-insensitive per subject (SQLite `NOCASE`); MCP `shell` enum value |
| `ExecutablePath` | Absolute path or PATH-resolvable file name |
| `FixedArgsJson` | Optional JSON string array of argv prefix before the command (e.g. `["-c"]`); null/empty ⇒ basename heuristics |
| `IsEnabled` | When false, omitted from session `AvailableShells` / MCP catalog |
| `SortOrder` | Stable UI / enum order (ascending) |
| `CreatedUtc`, `UpdatedUtc` | `DateTime` UTC |

Unique: `(SubjectId, Name)`. `EnsureDefaultsAsync` seeds Windows rows when the current subject has no rows: `Pwsh`→`pwsh`, `PowerShell`→`powershell.exe`, `Cmd`→`cmd.exe` (all enabled). Other platforms seed nothing until Bash/Zsh runners exist. Settings → Shells edits the table (optional Fixed args as space-separated tokens → `FixedArgsJson`); new/resume sessions load enabled specs into `DysonAgentSessionConfig.AvailableShells` (`Name`, `ExecutablePath`, optional `FixedArgs`). Settings → Shells **Embedded runtimes** download/register the pinned Node/Python binaries and upsert enabled subject-owned rows named `Node` (`FixedArgs` `["-e"]`) and `Python` (`["-c"]`) by name `OrdinalIgnoreCase`. Catalog rows are subject-owned; binaries live in host `{root}/runtimes`, not per-subject. No LocalDb/schema/`EnsureDefaults` changes. No `DysonShellType` values added.

## Speech models (`speech_models`, `speech_voices`)

Subject-owned (`IDysonSpeechModelRepository`). `EnsureBuiltInAsync` inserts when missing: `phonon-2` (Phonon 2, `Capability` Input = 1, `RuntimeKind` `phonon`, `SupportsVoicePrompt` false), `pocket-tts` (Pocket TTS, Output = 2, `pocket`, true), `qwen3-tts-0.6b-base` (Qwen3-TTS 0.6B Base, Output, `qwen`, true), and `chatterbox-turbo` (DisplayName **Chatterbox Turbo (English only)** — the English-only limit lives in the name; no language column; Output, `chatterbox`, true). Also inserts the GGUF rows from `DysonGgufSpeechModels` when missing: `nemotron-3.5-asr-streaming-0.6b`, `phonon-2-gguf`, `phonon-2-gguf-q8`, `whisper-tiny`, and `whisper-base` (Input, Whisper `RuntimeKind` `whisper`), `pocket-tts-gguf`, `pocket-tts-gguf-q8`, `qwen3-tts-0.6b-base-gguf`, `qwen3-tts-0.6b-base-gguf-q4`, `qwen3-tts-0.6b-base-gguf-f16`, `chatterbox-turbo-gguf`, and `chatterbox-turbo-gguf-q8` (Output, `SupportsVoicePrompt` true — Pocket GGUF can clone; the safetensors Pocket row cannot). Display names name the format, so the Voice page checkbox is the display name alone (Python: Phonon 2 · BPS packed (Python), Pocket / Qwen / Chatterbox · safetensors (Python); GGUF: quant and size, for example Pocket TTS · GGUF Q4_K, voice cloning). Pocket TTS, Chatterbox Turbo, and Phonon 2 each have a Q4_K GGUF row and a Q8_0 sibling (`pocket-tts-gguf-q8`, `chatterbox-turbo-gguf-q8`, `phonon-2-gguf-q8`); Qwen GGUF is the Q8_0 plus F16 codec row, a lower-quality Q4_K sibling (`qwen3-tts-0.6b-base-gguf-q4`), and a full-precision F16 talker (`qwen3-tts-0.6b-base-gguf-f16`); all three use the same F16 tokenizer (no safetensors Q4). No migration. Unique `(SubjectId, RuntimeId)`. `IsInstalled` / `InstalledVariant` flip at the installer `commit`; `MarkUninstalledAsync` clears them and deletes that subject's voices for the model. `DysonSpeechCapability` is `[Flags]` on the row, not a third interface.

`speech_voices`: `VoiceId`, `SubjectId`, `ModelRuntimeId`, `DisplayName`, `SourceFileName` (null for catalog voices; the upload name for enrolled voices), `Variant`, `CreatedUtc` (UTC). Unique `(SubjectId, ModelRuntimeId, VoiceId)`. No path column: the file is `{installRoot}/pocket/voices/{VoiceId}.safetensors`, `{installRoot}/qwen/voices/{VoiceId}.pt`, or `{installRoot}/chatterbox/voices/{VoiceId}.pt`. Catalog voices `alba` (Pocket) and `turbo` (Chatterbox, copy of `conds.pt`) are seeded at commit. Train TTS model enrolls a Qwen or Chatterbox voice prompt (speaker embedding, not a fine-tune) from an `.mp3` and stores its row; for safetensors Pocket it stores nothing. GGUF Pocket, Qwen, and Chatterbox enroll from one 16-bit PCM `.wav` (not a fine-tune) at `{installRoot}/{pocket,qwen,chatterbox}-gguf/voices/{VoiceId}.wav` (Q8 Pocket and Chatterbox use `{pocket,chatterbox}-gguf-q8/voices`; Qwen Q4 uses `qwen-gguf-q4/voices` and full-precision F16 uses `qwen-gguf-f16/voices`; Qwen's wav is stored as 24 kHz mono). A sibling `{VoiceId}.txt` is written when a non-blank transcript was passed. Train passes the editable box text for file and record (Python Qwen and Chatterbox beside the `.pt`; GGUF beside the `.wav`). A blank box writes no txt; record then falls back to speech-to-text except Python Qwen, which still enrolls with no transcript. Qwen GGUF enroll still rejects a blank transcript. GGUF output keeps CrispASR's AI watermark.

`speech_wake_names` (`DysonSpeechWakeNameEntity`): one row per subject. Columns: `Id`, `SubjectId` (unique index), `Variant1`–`Variant8` (required text), `CreatedUtc` and `UpdatedUtc` (UTC). `GetWakeNamesAsync` returns the eight texts in order, or an empty list when the subject has no row. `SaveWakeNamesAsync` requires exactly eight entries; each is trimmed, non-blank, and at most 200 characters (`"Wake name needs 8 variants."`, `"Variant 3 is empty."`). What is stored is what the user saw; matching normalizes at read time. The migration only creates the table.

Enrolled `DisplayName` defaults to `Voice #1`, `Voice #2`, … when enroll passes `displayName: null` (`n` = 1 + this subject's rows with `SourceFileName != null`, counted across all models). Duplicate names are allowed after a delete. Catalog seeds stay `Alba` and `Turbo default`. Existing enrolled rows keep their old names; there is no data migration. `RenameVoiceAsync` trims to 1–64 characters and can rename any voice, including catalog voices. Repository `DeleteVoiceAsync` refuses catalog voices (`SourceFileName == null`, `"Built-in voices cannot be deleted."`) and deletes the row only.

The row still holds no path. Beside the files above, a Python Qwen or Chatterbox enroll now keeps the clip as `{VoiceId}.source.mp3` or `{VoiceId}.source.wav` (previously deleted) next to the `.pt` and `.txt`. GGUF stays `{VoiceId}.wav` plus `{VoiceId}.txt` and does not use `.source.*`. Pocket catalog stays `alba.safetensors` (no clone). Engine delete removes every `{voiceId}.*` in that model's voices dir first (`foo.*` does not match `foo-2.pt`), then the row. A locked file returns the error and keeps the row, so a retry works and no row points at missing files. When `speech_output_voice_id` equals the deleted id, that setting is set to `""`.

App settings: `speech_input_model_id` = the **active** speech-to-text model (written by Settings → Voice and by the installer `commit` when missing; set but not installed ⇒ transcription error, no fallback to Phonon or to the other format; missing ⇒ the single installed Input row; two installed Input rows and no preference ⇒ choose in Settings → Voice); `speech_input_language` is written only when absent, value `en-US` (Nemotron requires a language; there is no language dropdown, and `auto` is not used); `speech_output_model_id` = the **active** text-to-speech model (written by Settings → Voice and by the installer `commit` when missing; set but not installed ⇒ synthesis error, no fallback; missing ⇒ single installed Output row); `speech_output_voice_id` = default voice, set by enrollment, used only when it names a voice of the engine speaking (else Pocket `alba`, Chatterbox `turbo`, Qwen newest voice); `speech_crisp_device` = `cpu` / `gpu` for the CrispASR sidecar (`gpu` ⇒ `crispasr-vulkan/` with `--gpu-backend vulkan`; missing or anything else ⇒ CPU); `speech_whisper_runtime` = `cpu` / `vulkan` / `npu` for Whisper tiny and base (the installer writes `cpu` when the key is missing and a Whisper row was installed; `gpu` and blank are errors, not CPU; `npu` is OpenVINO device `NPU` and never falls back); `speech_nemotron_device` = `cpu` / `vulkan` for Nemotron 3.5 on transcribe.cpp (missing or blank ⇒ `vulkan`, which loads on CPU when no Vulkan device registered — the earlier AUTO behaviour; `gpu` or anything else is an error; a change reloads a loaded, idle model); `speech_response_mode` = `low-latency` is one inference job per sentence for Python Qwen, Chatterbox, Pocket, and Crisp GGUF TTS; missing, blank, `reliable`, or any other value is one job of the full text. `speech_voice_mode` = `callsign`, `immediate`, or `ptt` (`DysonAppSettingKeys.SpeechVoiceModePushToTalk`; the Meta composer voice input mode; missing, blank, or unknown reads as `callsign`, so a bad row never blocks voice; an older build reads `ptt` as `callsign`). `speech_callsign_pause_ms` (default 3000) and `speech_immediate_pause_ms` (default 2000) are the per-mode pauses; a missing, blank, non-numeric, or out-of-range read uses that default, while `SetPauseAsync` rejects anything outside 1000–10000 ms. `speech_accept_sentence` = optional acceptance sentence (trimmed, at most 40 characters; missing or blank keeps the accept beep). The PCM is not a settings value: `{installRoot}/accept-sentence.wav` plus `{installRoot}/accept-sentence.txt` (the sentence). No path column in SQLite. A sidecar that does not match this subject's setting plays the beep. `speech_listen_sentence` = optional listen sentence (trimmed, at most 40 characters; missing or blank keeps the listen beep). The PCM is not a settings value: `{installRoot}/listen-sentence.wav` plus `{installRoot}/listen-sentence.txt` (the sentence). No path column in SQLite. A sidecar that does not match this subject's setting plays the listen chime. The voice-mode activation sentence has no settings key: the clip is `{installRoot}/activation-sentence.wav` plus `{installRoot}/activation-sentence.txt` (three lines: runtime id, resolved voice id (may be empty), the fixed sentence). A sidecar that does not match the active runtime and voice is re-synthesized once.

## Usage requests (`usage_requests`)

Append-only subject-owned token usage for OpenAI-compatible Completions/Responses rounds that returned a usage object (`DysonUsageRequestEntity` / `IDysonUsageAnalyticsRepository` / `OpenAiCompatibleAgentSession.AppendUsageAsync`). No FKs — snapshots survive workdir/session delete. A missing usage object does not insert a zero row. A real usage object of zeros still appends. Demo sessions write nothing. The turn summarizer and the web-search summarizer each append one row when their Completions reply includes usage (model identity is the summarizer provider). Fallback text with no usage object writes nothing.

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK |
| `SubjectId` | Owning subject |
| `WorkDirectoryName` | Snapshot of `DysonWorkDirectoryEntity.Name` at request time |
| `SessionId` | Persistence id of the session that issued the round |
| `RootSessionId` | Persistence id of that session’s root (equals `SessionId` on roots); recap query key |
| `ModelSlug` | API slug at request time |
| `ModelDisplayAlias` | UI alias snapshot (fallback to slug if empty) |
| `ReasoningEffort` | Effort snapshot; empty string when omit |
| `OccurredUtc` | `DateTime` UTC |
| `InputTokens` | `prompt_tokens` / `input_tokens` (missing → 0) |
| `CacheTokens` | `cached_tokens` / `cache_read_input_tokens` (missing → 0) |
| `WriteTokens` | `completion_tokens` / `output_tokens` (missing → 0) |
| `CacheWriteTokens` | `cache_write_tokens` / `cache_creation_input_tokens` (missing → 0) |
| `InputTokensAfterCache` | `max(0, InputTokens - CacheTokens)` |
| `WriteTokensAfterCache` | `WriteTokens`, or `max(0, WriteTokens - outputCache)` when the provider reports output cache |

Indexes: `(SubjectId, OccurredUtc)`, `(SubjectId, WorkDirectoryName)`, `(SubjectId, RootSessionId)`. `AppendAsync` stamps `SubjectId` from `IDysonSubjectContext`. `ListAsync(workDirectoryName?, fromUtc?, toUtc?, cancellationToken?, modelSlug?)` is newest-first; the trailing optional `modelSlug` preserves positional callers while allowing SQLite to apply the subject, work-directory, model, and inclusive UTC-window filters together. `ListByRootSessionAsync` feeds the Usage-rail recap (`DysonUsageSessionRecap.FromRows` nests Total → model → effort). Migration `AddUsageRequests`. `AddDysonLocalDb` registers `IDysonUsageAnalyticsRepository`.

Usage charts use Engine's pure `DysonUsageTimeSeries`: `FromRows(rows, fromUtc, toUtc, bucket)` emits every UTC-aligned hourly or daily bucket intersecting the inclusive window, including zero-valued points, and sums only `InputTokensAfterCache`, `CacheTokens`, and `WriteTokensAfterCache`. `ResolveBucket` selects hourly for 1-day and custom windows up to two days, and daily for 7-day, 30-day, and longer custom windows. The chart host obtains `GetFilterOptions(unfilteredWindowRows)` **before** work-directory/model filtering so selectors retain all distinct work-directory names and each model's slug plus latest display-alias snapshot.

## Model providers (`model_providers`)

Credentials and endpoint live on the provider only. Slugs are children; add/remove freely without duplicating `ApiKey` / `BaseUrl`. Each row is **subject-owned** (`SubjectId` = current subject) or **shared** (`SubjectId` = `DysonSubjects.Shared` / `"shared"`). See [cloud-hosting.md](cloud-hosting.md#shared-model-providers).

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK |
| `SubjectId` | Owning subject, or `"shared"` for deployment-wide providers |
| `DisplayName` | UI label (e.g. “OpenAI work”) |
| `ProviderKind` | Provider family string from `DysonProviderKinds` (`demo`, `OpenAICompatible`, `Anthropic`) |
| `BaseUrl` | Optional API root (OpenAI-compatible default `https://api.openai.com/v1`; keep `/vN` if already present, else `/v1` is appended) |
| `ApiKey` | Optional; **plaintext-local** (no OS keychain yet) |
| `OpenAiApiMode` | OpenAICompatible only: `Completions` (default) or `Responses` — see `DysonOpenAiApiModes` |
| `ManagedSource` | Optional managed-provider type tag: CLIProxy sources use `cliproxy-*`; native xAI OAuth uses `xai-grok`; native ChatGPT Codex uses `openai-codex`; direct managed uses `openrouter` or `orcarouter`. Unique when non-null within scope. Null = user-owned manual provider |
| `CreatedUtc`, `UpdatedUtc` | `DateTime` UTC |
| `Slugs` | Navigation to child `model_slugs` |

Cascade-delete: removing a provider deletes its slugs. Shared + per-subject rows may coexist (Guid PKs); list/display is a union.

### Managed providers

Managed rows cover two distinct lifecycles:

- **Direct managed (OpenRouter / OrcaRouter):** `ManagedSource=openrouter` or `orcarouter`, `ProviderKind=OpenAICompatible`, `OpenAiApiMode=Completions`, Completions base URL on `BaseUrl`, and the user-supplied Bearer API key on `ApiKey`. Import starts with no slugs. The Browse models modal reads the live catalog and persists only models the user enables; unchecking or card **Remove** deletes the slug row. Disable-without-delete remains CLIProxy-only. API keys remain plaintext-local in SQLite—there is no OS keychain in this change.
- **Native ChatGPT Codex (`openai-codex`):** `ProviderKind=OpenAICompatible`, `OpenAiApiMode=Responses`, `BaseUrl=https://chatgpt.com/backend-api/codex` (code-owned; `NormalizeBaseUrl` does **not** append `/v1`), `ApiKey` = opaque handle `dyson-openai-codex:<credential-guid>`. Tokens live as one plaintext JSON row per credential in `app_settings` (`openai_codex_credential:<guid>`; `IDysonOpenAiCodexCredentialStore`). Import creates the row with no slugs and no download; **Connect** runs the localhost PKCE redirect (engine binds `127.0.0.1:1455` on a pool thread); **Verify** syncs slugs from the live `GET /models?client_version=…` (`OpenAiCodexModelCatalog.ParseLiveModels`; no bundled table, a failed query is an error and leaves slugs untouched); **Sign out** / deleting the provider deletes the credential row. The legacy `cliproxy-codex` row converts in place via `ConvertManagedSourceAsync`. Tokens are plaintext in SQLite and are never logged. No EF migration.
- **Native xAI OAuth (`xai-grok`):** `ProviderKind=OpenAICompatible`, `OpenAiApiMode=Responses`, `BaseUrl=https://cli-chat-proxy.grok.com/v1` (code-owned), `ApiKey` = opaque handle `dyson-xai:<credential-guid>`. The OAuth tokens are **not** on the provider row: they live as one plaintext JSON row per credential in `app_settings` (`xai_grok_credential:<guid>`, see the key list; `IDysonXaiCredentialStore`). Import creates the row with no slugs and no download; **Connect** runs the device-code flow; **Verify** syncs slugs from live `GET /models` or the bundled `XaiGrokModelCatalog` (real per-model reasoning levels, no `grok-imagine-*`); **Sign out** / deleting the provider deletes the credential row. The legacy `cliproxy-grok` row converts in place via `IDysonModelRepository.ConvertManagedSourceAsync` (same provider `Id`, slug ids, `IsEnabled`, defaults, efforts). Tokens are plaintext in SQLite by decision (like `ApiKey` / `file_storage_s3`) and are never logged. No EF migration.
- **Managed CLIProxy:** Settings → Models can import ChatGPT Codex, Grok Build, Antigravity, Kimi, Claude Code, or Meta Muse through the pinned local [CLIProxyAPI](https://github.com/router-for-me/CLIProxyAPI) binary under `{AppContext.BaseDirectory}/external/cliproxy/{version}/` (lazy download; not LocalAppData). These `cliproxy-*` rows use `OpenAiApiMode=Responses`, `BaseUrl=http://127.0.0.1:{port}/v1`, and the local proxy Bearer key. OAuth goes through the CLIProxy Management API; **Verify** syncs `/v1/models`. Claude uses the proxy’s OpenAI/Responses surface, not Anthropic Messages. The active Claude account is the auth-file `disabled` flag under install-global `external/cliproxy/auths`, not a subject setting. That auth-file flag is separate from the process off switch below. Meta Muse uses the same device-code management path as Grok (`meta-auth-url`).

The CLIProxy process off switch is an install-global file, not a subject setting and not a SQLite row. `DysonCliProxyPaths.DisabledFlagFileName` is `disabled`. The path is `DysonCliProxyPaths.DisabledFlagPath`, `{AppContext.BaseDirectory}/external/cliproxy/disabled` (the install root, not a version directory). Absent means on. Present means off; the file contents are not read (`SetDisabledAsync(true)` writes `off\n`). **Turn CLI proxy off** creates the file and stops `cli-proxy-api` for that install. **Turn CLI proxy on** deletes the file and does not start the process. `EnsureRunningAsync` (Import, Connect, Verify, and `cliproxy-*` session resolve) refuses while the file exists: it does not start, it kills a running process for that install, and it returns `CLIProxy is turned off. Turn it on in Settings → Models.` Native Grok, OpenRouter, OrcaRouter, and other custom base URLs do not call `EnsureRunningAsync`. A custom row whose base URL is `http://127.0.0.1:8317` is that same process, so the switch stops it too. `PruneObsoleteVersionDirectories` skips files, including `disabled`.

`IDysonModelRepository.UpsertManagedProviderAsync(..., bool shared = false, bool syncSlugs = true, ...)` keeps an id-stable row per `ManagedSource`. With the default `syncSlugs: true`, used by CLIProxy Verify, it performs the full-catalog merge: existing rows keep `Id`, `IsEnabled`, and `DefaultReasoningEffort` while catalog fields refresh; new API models insert enabled with catalog default effort; missing API models are removed. Direct-managed API-key rotation calls `UpsertManagedProviderAsync(..., syncSlugs: false)`, which updates provider fields without merging or deleting any slug rows.

`UpsertManagedSlugAsync(Guid providerId, ManagedSlugSpec spec, bool enabled, ...)` enables a model selected from a direct managed catalog. It inserts or updates that managed slug by name, preserving its row id and user default effort while refreshing catalog alias/modes and setting `IsEnabled`. Browse uncheck and card **Remove** call `RemoveSlugAsync`, which deletes direct-managed (`openrouter` / `orcarouter`) slugs and still rejects `cliproxy-*`. `SetSlugEnabledAsync(false)` remains the CLIProxy disable-without-delete path, and is also allowed for manual OpenAI-compatible slugs (see below). `UpdateProviderAsync` and ordinary slug add/update reject when `ManagedSource` is set; managed-specific setters remain the mutation path.

### Manual OpenAI-compatible refresh

A user-added provider (`ManagedSource` null, `ProviderKind=OpenAICompatible`) does not use CLIProxy Verify or OpenRouter/OrcaRouter Browse. **Refresh models** calls `OpenAiCompatibleModelDiscovery.ListAsync`: one `GET {normalized base}/models` (Bearer only when an API key is set). `SyncManualProviderSlugsAsync(providerId, slugs)` then merges that list. Match is ordinal ignore-case. A matching row keeps `Id`, `IsEnabled`, `IsDefault`, `DisplayAlias`, `DefaultReasoningEffort`, `DefaultMaxTargetContextTokens`, and `ReasoningModes`. New ids insert with `IsEnabled=false`. Ids the server no longer returns are deleted; if that row was the default, it is not replaced. A null or empty list errors with `No models in response.` and writes nothing. Provider base URL, key, kind, and API mode stay as stored. Managed rows and non-OpenAI-compatible manual rows (`demo`, `Anthropic`) are rejected.

On `IDysonModelRepository`, create / update / managed upsert take an explicit `shared` flag (`false` = current subject; `true` = `DysonSubjects.Shared`, gated by `ManageSharedProviders`).

## Model slugs (`model_slugs`)

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK |
| `ProviderId` | FK → `model_providers` |
| `Slug` | API model id (e.g. `gpt-4o`) |
| `DisplayAlias` | UI label (e.g. “GPT-4o Fast”) |
| `IsDefault` | Global default selection for new sessions (one default across all providers) |
| `IsEnabled` | When false, omitted from new selection catalogs (picker, Composer `/model`, system-prompt catalog, `FindSlugByNameAsync`); Settings → Models still lists it. CLIProxy managed slugs expose Enable/Disable; direct-managed slugs use Remove (delete) instead. Manual OpenAI-compatible slugs can toggle; discovered inserts from **Refresh models** start disabled so a full `/v1/models` list does not flood the picker. Demo and Anthropic manual slugs still cannot toggle. Other manual inserts default `true` (migration + `AddSlugAsync`). |
| `DefaultReasoningEffort` | Optional freeform default effort (e.g. `high` / `low`); null/empty = omit. Completions normally uses top-level `reasoning_effort`, but OpenRouter Completions uses nested `reasoning.effort`; OrcaRouter Completions stays on top-level `reasoning_effort`; Responses also uses nested `reasoning.effort` |
| `DefaultMaxTargetContextTokens` | Optional default max target context for new sessions; null = harness 200K. Session override via `sessions.MaxTargetContextTokens` (0 = Off) |
| `ReasoningModes` | Freeform `List<string>` of effort values for the Composer dropdown; stored as JSON TEXT via `StringListJsonValueConverter` (normalize on write; empty list on bad JSON read); default `[]` |
| `CreatedUtc`, `UpdatedUtc` | `DateTime` UTC |

Unique index on `(ProviderId, Slug)`.

## Model favorites (`model_favorites`)

Subject-owned starred slugs for the Composer model picker (persisted per app-data DB). Favorites stay subject-owned even when they point at a shared provider’s slug.

| Property | Notes |
| -------- | ----- |
| `Id` | Guid PK |
| `SubjectId` | Owning subject |
| `ModelSlugId` | FK → `model_slugs` (cascade delete); unique per `(SubjectId, ModelSlugId)` |
| `CreatedUtc` | `DateTime` UTC — when favorited |

## `IDysonModelRepository`

Functional API over LocalDb (Result / VoidResult). Visibility: list/resolve providers and slugs where `SubjectId == current OR SubjectId == shared`. Shared writes require `IDysonAccessEvaluator.Can(ManageSharedProviders)`.

- **Providers:** list (include slugs), get, create (`shared` flag), update (incl. `ApiKey` / `BaseUrl` / `OpenAiApiMode`; rejected when `ManagedSource` set; `shared` flag), `UpsertManagedProviderAsync` (id-stable by source; `syncSlugs: true` full-catalog merge by default, `false` updates provider fields only; `shared` flag), `ConvertManagedSourceAsync` (re-tag a managed row in place, e.g. `cliproxy-grok` → `xai-grok`; errors if the target source already exists), delete
- **Slugs:** add under a provider (optional `defaultReasoningEffort` + `reasoningModes`; rejected when provider is managed), update (alias / slug / default effort / modes / is-default; rejected when managed), remove (allowed for direct-managed `openrouter` / `orcarouter`; rejected for CLIProxy), `UpsertManagedSlugAsync` (managed only; enable/refresh one catalog choice), `SyncManualProviderSlugsAsync` (manual `OpenAICompatible` only; keep user edits, insert disabled, delete absent; empty list does not write), `SetSlugEnabledAsync` (CLIProxy disable-without-delete, and manual `OpenAICompatible`; still rejects `demo` and `Anthropic`), `SetSlugDefaultReasoningEffortAsync` (managed only; blank → omit), `SetSlugDefaultMaxTargetContextTokensAsync` (managed or manual `OpenAICompatible`; still rejects `demo` and `Anthropic`; null → harness 200K)
- **Selection:** get/set default slug (get prefers enabled `IsDefault`, else first enabled; set rejects disabled), get slug by id (with provider loaded; works for disabled — resume), `FindSlugByNameAsync` (enabled only; case-insensitive exact match on `Slug` then `DisplayAlias`; visible = current + shared)
- **Favorites:** `ListFavoriteSlugIdsAsync`, `AddFavoriteAsync`, `RemoveFavoriteAsync`, `IsFavoriteAsync` (current subject only)

## Reasoning effort

Per-slug **default** (`DefaultReasoningEffort`) plus a **session override** (`sessions.ReasoningEffort` — see [sessions.md](sessions.md)):

1. New session / model slug change → session effort initialized from the slug’s default.
2. Models editor prefills new-slug / new-provider initial default effort to `high`; clearing the field saves **null** (omit).
3. Slug **`ReasoningModes`** registers freeform values for the Composer Effort dropdown (not a hard-coded enum; no requirement that slug default ∈ modes).
4. Composer can override for the current session only (does not rewrite the slug default).
5. Live `OpenAiCompatibleAgentProvider.ReasoningEffort` is built as session value when set (including empty = omit); if session value is null (legacy rows), fall back to slug default.
6. When non-empty, Completions request bodies normally include top-level `"reasoning_effort": "<value>"`; OpenRouter Completions and all Responses requests use nested `"reasoning": { "effort": "<value>" }`. OrcaRouter Completions stays on top-level `reasoning_effort`. Blank/null omits the field.
7. `StartSubagent.reasoningEffort` (optional) sets the child’s effort; omit/null uses the chosen slug’s default (or keeps the parent’s current effort when inheriting the parent model).

## Max target context

Per-slug **default** (`DefaultMaxTargetContextTokens`) plus a **session override** (`sessions.MaxTargetContextTokens`):

1. Cascade: session value if set → else slug default if set → else harness **200_000**. Session **0** = Off (unlimited; no context compaction). Meta Agent ignores the cascade and is pinned at **250K**.
2. New sessions leave session override null (inherit). Composer ±10K stepper writes the session override (floor 0 / Off, ceiling 1_000_000).
3. Models page: the same ±10K **context** stepper is on managed slugs and on manual OpenAI-compatible slug rows. Unset shows the harness default (`200K`). A step writes the clamped value (it never clears). On a manual row the summary `· context …` line appears only once a value is stored. Demo and Anthropic slugs stay rejected. A successful save publishes `DysonSlugDefaultMaxTargetContextChangedEvent` on the wildcard bus; live sessions of that slug copy the new default (a session override, including Off, still wins; Meta Agent and the voice sidecar stay pinned).
4. While a turn runs, when the live context count passes the effective max, the harness pauses the turn at a safe point, summarizes the session inline, and queues a Continuation ([context compaction](../engine/README.md#context-compaction)). Session log: `compaction: context limit reached (live=… max=…)` and the `compaction: …` lines that follow.
5. Footer readout: the live count while a turn runs, else the idle estimate from the same transcript-builder counter (`12.4K / 200K`, or just `12.4K` when Off).

If the limit is at or above the model's real window (for example a 200K Claude model on the 200K default), the summary request itself can be rejected; the harness then falls back to the turn summarizer over trimmed history. Set a slug default below the window for such models.

## System-prompt catalog

At session create / load / child spawn (when a model repository is available), `DysonAgentSystemPrompts.FormatAvailableModelsBlock` appends a same-kind **enabled** slug list to the system prompt: display alias, API slug, `defaultEffort`, and registered `modes`. That snapshot is persisted as `SystemPromptSnapshot`. Tests/stubs without a model repository skip the block.

## OpenAI-compatible API mode

Per-provider setting (`OpenAiApiMode`), not per slug. UI shows the Completions | Responses toggle only when `ProviderKind == OpenAICompatible`.

| Mode | Relative path (under normalized BaseUrl) |
| ---- | ---------------------------------------- |
| `Completions` (default) | `POST …/chat/completions` |
| `Responses` | `POST …/responses` |

Normalize BaseUrl to an absolute API root with no trailing slash (default `https://api.openai.com/v1`). If BaseUrl already ends with `/vN` (e.g. `/v1`, `/v4/`), keep that version; otherwise append `/v1` for OpenAI default compatibility. Clients then append `/chat/completions` or `/responses` only — never a second version segment. Auth: `Authorization: Bearer {ApiKey}` when set.

## Ephemeral providers

1. UI or host loads a model slug (or default), including its parent provider.
2. Constructs a short-lived concrete `DysonAgentProvider` from provider credentials + slug fields (`DemoDysonAgentProvider` or `OpenAiCompatibleAgentProvider`).
3. Passes it into the session for that run/resume; session persists `ModelSlugId`.
4. Discards the live provider when the session ends; provider/slug rows remain in SQLite.

Do not store secrets beyond local SQLite until a keychain story exists — document and treat `ApiKey` as machine-local plaintext.
