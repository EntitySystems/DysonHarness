# Extensions

Optional tools Dyson installs into its own app data and runs next to sessions (plan 558). Code: [`src/Harness/Harness.Engine/Extensions/`](../../src/Harness/Harness.Engine/Extensions) (namespace `DysonHarness`). The only extension today is **Gortex (Preview)**, a code-intelligence engine whose MCP tools reach sessions as `gortex__<tool>`.

Settings page: Settings → Extensions (`/settings/extensions`, see [ui/README.md](../ui/README.md)). Local hosting only: in Cloud mode `DysonUiWebHost` registers none of the types below, the nav link is hidden and the page says "Extensions are not available in cloud hosting". Desktop only: the remote hub has no extension surface (see [Cloud, remote and mobile](#cloud-remote-and-mobile)).

## Types

| Type | Role |
| ---- | ---- |
| `IDysonExtension` | One extension (`IAsyncDisposable`). `Id` (`^[a-z][a-z0-9-]{1,31}$`), `Changed`, `GetInfo()` (pure), `GetInstallStateAsync`, `InstallAsync(IProgress<DysonExtensionInstallProgress>?, ct)`, `UninstallAsync`, `GetSettingDescriptors()`, `GetSettings()`, `ValidateSettings(JsonObject?)` (pure, defaults merged), `Configure(JsonObject?)` (validate, apply, `RegisterMcp`; null = defaults), `EnableForWorkdirAsync(DysonExtensionWorkdir, startNow, ct)`, `DisableForWorkdirAsync(workDirectoryId, ct)`, `StopAsync(ct)` (forget work directories, stop background processes; does not unregister), `GetRuntimeStatus()`. Results are `VoidResult<string>` / `Result<JsonObject, string>`. Implemented by `DysonGortexExtension` |
| Records | `DysonExtensionInfo` (`Support`: `DysonExtensionPlatformSupport` `Supported` / `Emulated` / `Unsupported`, `SupportNote`, `IsPreview`, `PinnedVersion`), `DysonExtensionInstallState` (`Installed`, `InstalledVersion`, `UpdateAvailable`, `Error`), `DysonExtensionInstallProgress` (`DysonExtensionInstallStep` `Preparing` → `Downloading` → `Verifying` → `Extracting` → `Finalizing`, plus `DysonDownloadProgress`), `DysonExtensionSettingDescriptor` (`DysonExtensionSettingKind` `Bool` / `Int` / `Text` / `Choice` / `TextList`; `Restarts`: `DysonExtensionRestartScope` `Proxies` / `Daemon`), `DysonExtensionRuntimeStatus` (`DysonExtensionDaemonState` `Stopped` / `Starting` / `Running` / `Error`, per-work-directory `DysonExtensionTrackStatus` with `DysonExtensionTrackState` `Pending` / `Tracking` / `Ready` / `Error`) |
| `DysonRuntimeExtensionMcpPipeline` | Singleton, extension-facing MCP API. `RegisterMcp(extensionName, params DysonExtensionMcpServer[])` (ids follow `DysonCustomMcpConfigLoader.ValidateServerId`, unique across extensions; a repeat replaces), `UnregisterMcpAsync(extensionName)` (drops servers, records and holds; waits for host refreshes, 10 s cap), `EnableForWorkdirAsync(ext, DysonExtensionWorkdir, startNow, ct)` (idempotent; a repeat only updates the include mode; `startNow` takes a `DysonCustomMcpHostRegistry.Retain` hold so the server runs with no session open), `DisableForWorkdirAsync(ext, wdId, ct)` (refresh, then release the hold), `GetStatuses(ext)` → `DysonExtensionMcpWorkdirStatus`, `GetEnabledWorkdirs`, `IsEnabled`, `GetAttachedSessionCount`, `RequestRestart(ext, wdId)`, `Changed`, `DisposeAsync` (releases every hold). Internal `GetServerConfigs(wdId, workRoot)` is the host's refresh source. Every registry/host call runs inside `Task.Run` |
| `DysonExtensionMcpServer` | `(ServerId, Func<string, DysonMcpClientConnectionOptions> BuildLaunch)` plus optional `PrepareAsync` (`Func<Guid, string, CancellationToken, Task<VoidResult<string>>>`; the host awaits it, 60 s cap, before it (re)connects the slot; an error becomes the slot error) and `StatusNote` (`Func<Guid, string?>`; non-null → `note` on the `ListCustomMcps` row and `DysonCustomMcpServerStatus.Note`) |
| `DysonExtensionService` | Singleton (Local only) that owns persistence, one `SemaphoreSlim` per extension, and the install job. `GetExtensions()` (in-memory `DysonExtensionView`; `Installing` is an explicit flag set by `StartInstall` and cleared before the job's final `Changed`, so the card never shows a stale "installing" state), `InitializeAsync(stores, ct)`, `StartInstall(id)` / `CancelInstall(id)` (job survives page navigation; progress through `Changed`), `UninstallAsync`, `SetEnabledAsync`, `SaveSettingsAsync` (validate; `Configure` first when installed and enabled; a failed DB write rolls the live settings back), `ListWorkdirsAsync` → `DysonExtensionWorkdirRow`, `ApplyWorkdirChangesAsync(id, DysonExtensionWorkdirChange[])` (persist, then enable/disable live; one aggregated error names failed rows, good rows stay applied), static pure `DescribeImpact(rows, changes)` → `DysonExtensionImpact`, `OnWorkdirDeletedAsync(wdId, ct)` (a deleted work directory: disables every extension live-enabled there, inside each extension's gate on the pool; one aggregated error names failed extensions), `RestartWorkdir(id, wdId)`, `DisposeAsync` |
| `DysonExtensionStores` | `(IDysonSubjectSettingsRepository Settings, IDysonWorkDirectoryRepository WorkDirectories, IDysonWorkDirectoryConfigurationRepository WorkDirectoryConfigs)`. The repositories are scoped, so the singleton service takes them per call |
| `DysonExtensionWorkdirConfig` | `TryGet(config, id)` / `With(config, id, enabled, includeMode)` for the `extensions` key in `ConfigJson` (below) |
| `DysonExtensionInstaller` / `DysonVerifiedDownload` | Pinned single-binary installer and pinned-hash HTTPS download ([Security](#security)) |
| `DysonExtensionProcessSweep` | `KillOwnedOrphans(installRoot)` / pure `IsOwnedBinary(modulePath, installRoot)` |
| Gortex | `DysonGortexExtension` (`ExtensionId` `"gortex"`, `InstallRoot`, `BuildLaunch(workRoot)`), `DysonGortexDaemon`, `DysonGortexSettings` (descriptors, `DefaultToolsPreset` `"agent"`, `DefaultToolsDeny`, `Validate`, `CheckLaunchPath`, pure launch/env/config builders, `DaemonConfigSha`), `DysonGortexOptions`, `DysonGortexXdg`, `DysonGortexPins` |

The pipeline reuses `DysonCustomMcpHost`: each work directory's host merges `GetServerConfigs` with its `.dyson/mcp` files, so include mode, `ListCustomMcps` / `DiscoverCustomMcp`, the tool policy and the mode catalog apply to extension servers unchanged (see [README.md](README.md#mcp-access)). `DysonCustomMcpHostRegistry.ExtensionPipeline` is set once at startup; hosts created by `Retain` merge its servers. An extension server id wins over a file server with the same id in that work directory; the file server shows `Error`: "Server id 'gortex' is reserved by the gortex extension in this work directory." With `mcpActive` off, extension servers are off too.

## Gortex lifecycle

Gortex v0.64.14 runs as **one private daemon per Dyson app-data root** (Dev, Test and Prod each have their own) plus **one `gortex mcp --proxy` child per enabled work directory**. Dyson owns the daemon `Process`; the SDK `StdioClientTransport` owns each proxy.

- **Daemon:** `{InstallRoot}/{version}/gortex(.exe) daemon start` in the foreground, cwd = the xdg root, stdio redirected and drained.
- **Proxy:** `BuildLaunch(workRoot)` → command = the absolute binary (never resolved through PATH), args `["mcp", "--proxy", "--tools", <toolsPreset>, "--tools-mode", <toolsMode>]` (one element each), cwd = work root, env from `BuildProxyEnv`. On Windows the MCP SDK runs stdio servers through a `cmd.exe /c` shim, so the binary path is checked first (see [Security](#security)).
- **Track:** `gortex track --wait --wait-timeout 600s <workRoot>` as a short CLI child with the daemon env, on the thread pool (`ClassifyTrackExit`): exit 0 = indexed and queryable (`Ready`); exit **75** = the daemon is still resolving graph admission (it happens about 0.2 s after a daemon start), so the track is retried after `TrackRetryDelay` (1 s, 2 s, 4 s, 8 s, then 15 s) within 660 s in total; any other exit, a timeout or a failure to run = `Error(msg)`. The state stays `Tracking` ("Indexing…") while it retries; a retry stops when the work directory is disabled or the daemon stops. In practice the second attempt succeeds.
- **Untrack:** `gortex untrack <workRoot>` (60 s cap), only while the daemon runs.

| Event | What happens |
| ----- | ------------ |
| **App init** (Local only) | `ApplicationStarted` → `Task.Run`: (1) orphan sweep of `{extensions}/gortex`; (2) in a service scope, `DysonExtensionService.InitializeAsync(stores, ApplicationStopping)`. For each installed and enabled extension it loads the stored settings (unknown keys dropped; corrupt or invalid → defaults plus an error on the card), calls `Configure` (→ `RegisterMcp`) and `EnableForWorkdirAsync(startNow: false)` for every work directory with `extensions.gortex.enabled`. No process starts. Errors are logged and shown on the page, never thrown |
| **Session or settings modal opens a work directory** | The existing `Retain` builds the host. Refresh calls the server's `PrepareAsync`, which proceeds only while the pipeline has Gortex enabled for that work directory (otherwise it returns "Gortex is not enabled for this work directory.", so a prepare racing a disable never re-adds the folder) and only when `CheckLaunchPath` accepts the binary path. Then `DysonGortexDaemon.EnsureStartedAsync` (lazy daemon start: writes the config files, starts the daemon, waits up to 30 s for `cache/gortex/daemon.sock`) plus a background track kick, then the proxy connects |
| **User enables a work directory** | Persist, then `EnableForWorkdirAsync(startNow: true)`: a host hold plus a refresh, so the daemon and proxy start now. A running daemon gets `track` at once |
| **Daemon (re)start** | Re-runs `track` for every enabled work directory: idempotent, and the readiness probe. Track state `Pending` → `Tracking` (exit-75 retries stay here) → `Ready` / `Error(msg)`. The daemon never starts with no enabled work directory (`StartCoreAsync` returns "No work directory is enabled for Gortex." and stays `Stopped`) |
| **User disables a work directory** | Persist, then `DisableForWorkdirAsync`. The pipeline is disabled **first** (the slot and its tools leave every session, the proxy exits, the hold is released), then the folder is removed from the daemon, `gortex untrack` runs, and the daemon stops when it was the last enabled work directory |
| **Work directory deleted** | `DysonUiHost.DeleteWorkDirectoryAsync`, after a successful `DeleteAsync`, calls `DysonExtensionService.OnWorkdirDeletedAsync(wdId)`: every extension enabled there is disabled as above, so its processes stop and its tools leave sessions (the DB row is already gone) |
| **Include mode changed** | Record updated, host refreshed. Include mode is not in the fingerprint, so no process restarts; only exposure changes |
| **Settings saved** | Each descriptor's `Restarts` scope decides. `Proxies` (`toolsPreset`, `toolsMode`): the proxy args change, so the fingerprint reconnects only the proxies. `Daemon` (everything else): `DaemonConfigSha` (daemon env + operator config + `config.yaml` without repos) changes, so a running daemon is stopped, its files rewritten and started again; proxies reconnect by themselves and no session tool list changes |
| **Restart button** | `DysonExtensionService.RestartWorkdir` → pipeline `RequestRestart` → `host.RequestRestart("gortex")`: that slot only, crash backoff reset |
| **Proxy crash** | The slot goes to `Error` ("Process exited.") and its tools are stripped. Extension slots restart after 2 s, 10 s, 60 s, at most 3 times in 10 minutes (`DysonCustomMcpHost.NextRestartDelay`), then show "Stopped after repeated crashes; use Restart." File servers keep manual restart |
| **Daemon crash** | Unexpected exit while work directories are enabled: same 2 s / 10 s / 60 s, at most 3 in 10 minutes (`DysonGortexDaemon.NextRestartDelay`), then `Error` "The Gortex daemon stopped after repeated crashes." |
| **Install / update** | Before the version folder is swapped, the daemon stops. After success, `RequestRestart` on each enabled work directory reconnects the proxies (prepare restarts the daemon) |
| **Global disable** | `UnregisterMcpAsync("gortex")` (holds released, proxies exit), then `StopAsync` (daemon stops). Binary, settings and work-directory choices stay |
| **Uninstall** | `UnregisterMcpAsync`, daemon stop, `KillOwnedOrphans` (a proxy that did not exit in time locks the binary on Windows), then delete `{extensions}/gortex` including the private store. The enabled flag is cleared; settings and work-directory choices stay |
| **App shutdown** | `ApplicationStopping`, after `DysonSessionRuntimeRegistry` and `DysonCliProxyHost`: `DysonExtensionService.DisposeAsync` (cancel installs, dispose extensions → the short daemon stop below), then `DysonRuntimeExtensionMcpPipeline.DisposeAsync` (release holds), then `DysonCustomMcpHostRegistry.DisposeAllAsync()` (dispose every host, so every stdio child of file and extension servers exits). Each step is capped at 5 s (`StopWithCap`) |

**Daemon stop:** `StopAsync` runs `gortex daemon stop` (10 s cap), waits 5 s for the exit, then `Kill(entireProcessTree: true)` (1 s wait). The daemon does not exit when its stdin closes; the proxies do (within 0.01 s).

- **Stop generation.** Every intentional stop (`StopAsync`, `DisposeAsync`) bumps a stop generation before it takes the lifecycle lock. Queued crash restarts and settings restarts carry the generation they were queued under and are dropped ("The Gortex daemon was stopped.") if a stop happened since, so a stop that was requested first always wins.
- **No empty daemon.** A start with no enabled work directory returns `NoWorkdirsMessage` and leaves the daemon `Stopped`.
- **Shutdown caps.** `DisposeAsync` takes a shorter path that fits the 5 s host cap: wait at most 0.25 s for the lifecycle lock (a start holding it is cancelled; if it has not let go, the stop runs without the lock), `daemon stop` capped at 1.25 s, 1 s exit wait, then kill with a 1 s wait (4.5 s worst case).

**Model-facing errors.** A JSON-RPC error from `tools/call` (for example -32000 with `error_code: repo_not_tracked`) becomes an ordinary tool error whose text carries the server message, the code and `error_code`; it does not mark the slot crashed. A warming daemon answers `repo_loading` / `view_building`. While a work directory's track state is not `Ready`, its `ListCustomMcps` row carries `note`: "Gortex is still indexing this work directory; its tools return repo_loading / repo_not_tracked until indexing finishes. Retry later or use built-in file tools."

**Worktrees.** The host is keyed by work-directory id and Gortex tracks the work directory's root, the **main checkout**. Drone sessions that edit in `{repo}.dyson-worktrees/{id}` query the graph of the main checkout, not their own edits.

## Settings

Descriptor list in `DysonGortexSettings.Descriptors`; the Configure modal renders it generically. Validation rejects unknown keys, wrong types, out-of-range ints, unknown choices and bad list items, naming the key.

| Key | Kind | Default | Maps to | Restarts |
| --- | ---- | ------- | ------- | -------- |
| `toolsPreset` | Choice: `readonly`, `facade-v1`, `agent`, `core`, `nav`, `localization`, `edit`, `full` | `agent` | `--tools` | Proxies |
| `toolsMode` | Choice: `hide`, `defer` | `hide` | `--tools-mode` | Proxies |
| `toolsAllow` | TextList (`^[a-z0-9_]+$`) | empty | operator `mcp.tools.allow` (ignored by `facade-v1`) | Daemon |
| `toolsDeny` | TextList (`^[a-z0-9_]+$`) | `edit_file`, `write_file`, `read_file` (`DefaultToolsDeny`) | operator `mcp.tools.deny` (ignored by `facade-v1`) | Daemon |
| `semanticSearch` | Bool | true | operator `semantic.enabled` | Daemon |
| `lspSweep` | Choice: `demand`, `full`, `off` | `demand` | `GORTEX_LSP_SWEEP` | Daemon |
| `eagerLsp` | Bool | false | `GORTEX_LSP_EAGER` | Daemon |
| `indexWorkers` | Int 0–64 (0 = CPU count) | 0 | `GORTEX_INDEX_WORKERS` | Daemon |
| `memoryLimitMiB` | Int, 0 or 256–65536 (0 = Go default) | 4096 | `GOMEMLIMIT=<n>MiB` (daemon) | Daemon |
| `toolTimeoutSeconds` | Int 5–600 | 60 | `GORTEX_MCP_TOOL_TIMEOUT=<n>s` | Daemon |
| `exclude` | TextList (gitignore patterns) | empty | `config.yaml` `exclude` | Daemon |
| `allowModelDownloads` | Bool | false | without it, `GORTEX_POTION_DOWNLOAD=0` | Daemon |

**Default tool set.** The default preset is `agent` with the default `toolsDeny` of `edit_file`, `write_file` and `read_file`, so sessions use Dyson's own file tools and Gortex cannot write files behind Dyson's file-change tracking. Denied tools go through the operator `mcp.tools.deny`: they are hidden from `tools/list` and a call to one is refused (`-32602` tool not found). The deny list is user-editable in Configure; removing a name re-enables that tool. In v0.64.14 `agent` lists 20 tools, so the default exposes 17: `batch_symbols`, `explore`, `find_implementations`, `find_usages`, `get_call_chain`, `get_callers`, `get_dependencies`, `get_dependents`, `get_editing_context`, `get_file_summary`, `get_symbol_source`, `index_health`, `search_symbols`, `smart_context`, `tool_profile`, `tools_search`, `verify_change`.

The other presets stay selectable (v0.64.14 `tools/list` counts: `readonly` 141, `facade-v1` 21, `core` 36, `nav` 20, `localization` 13, `edit` 22, `full` 179). `readonly` contains none of `edit`, `refactor`, `edit_file`, `write_file`, `edit_symbol`, `rename_symbol`, `batch_edit` or `track_repository`. `core` with the same deny list still lists 34 tools and keeps `edit_symbol`, `rename_symbol` and `batch_edit`.

**Edit-bypass warning.** The Configure modal (`ExtensionConfigureModal.CanEdit`) warns under Tool preset whenever the pending tool set can edit files outside Dyson's file-change tracking, diffs and checkpoints: always for `facade-v1` (ignores the deny list), `core`, `edit` and `full`; for `agent` whenever `edit_file` or `write_file` is missing from Denied tools. `readonly`, `nav` and `localization` never warn. No raw `.gortex.yaml` editor is offered (several raw keys run commands).

## Persistence

No migration.

| Data | Where |
| ---- | ----- |
| Installed version | `{extensions}/gortex/{version}/install.json` (`DysonExtensionInstallStamp`: `version`, `rid`, `asset`, `assetSha256`, `binarySha256`, `installedUtc`). The disk is the truth |
| Globally enabled | `app_settings` `extensions.{id}.enabled` = `"true"` (absent = off); `DysonAppSettingKeys.ExtensionEnabled(id)` |
| Settings | `app_settings` `extensions.{id}.settings` = compact JSON of the validated settings; `DysonAppSettingKeys.ExtensionSettings(id)` |
| Per work directory | `work_directory_configurations.ConfigJson` → `"extensions": { "gortex": { "enabled": true, "includeMode": "Discover" } }` ([work-directories.md](../storage/work-directories.md)) |
| Processes, holds, track states, crash counters | memory only |

`DysonExtensionWorkdirConfig.TryGet` is fail-closed: only JSON `true` enables, only the exact string `"Include"` includes (anything else is Discover). `With` keeps every other key (`mcpActive`, `forkWorktree`, …).

## Private XDG layout

```
{app-data}/extensions/                      DysonAppPaths.GetExtensionsDirectory(mode)
  gortex/                                   DysonGortexExtension.InstallRoot
    v0.64.14/gortex(.exe), install.json     pinned binary + stamp
    staging-{guid}/                         in-progress install (stale ones swept)
    xdg/                                    DysonGortexXdg.Root (shared by the daemon and every proxy)
      config/gortex/config.yaml             JSON: { mcp: { allow_embedded: false }, exclude: [...], repos: [{ path }] }
      config/gortex/.gortex.yaml            JSON operator config: { mcp: { tools: { allow, deny } }, semantic: { enabled } }
      data/gortex/                          the daemon store (about 1 GB for the Dyson repo)
      cache/gortex/daemon.sock              readiness signal; must exist as a folder before start
```

Both config files are JSON (a YAML 1.2 subset Gortex parses), written atomically and only while the daemon is stopped; `repos` lists every enabled work directory whose folder exists. Gortex itself rewrites `config.yaml` on `track` / `untrack`; Dyson regenerates it on the next start (the DB is the source of truth). A stale `daemon.sock` is deleted before start.

**Env.** Children get the SDK's curated OS allowlist (`PATH`, `SYSTEMROOT`, `HOME`, …) with any inherited `GORTEX_*` removed, plus an overlay:

- Proxy and daemon: `XDG_CONFIG_HOME`, `XDG_DATA_HOME`, `XDG_CACHE_HOME` (the folders above), `GORTEX_AUTOSTART=0`, `DO_NOT_TRACK=1`, `GORTEX_MCP_TOOL_TIMEOUT`.
- Daemon and its track/untrack children also: `GORTEX_POTION_DOWNLOAD=0` (unless `allowModelDownloads`), `GOMEMLIMIT` (when > 0), `GORTEX_INDEX_WORKERS` (when > 0), `GORTEX_LSP_EAGER`, `GORTEX_LSP_SWEEP`.
- **Never** `GORTEX_ALLOW_LOCAL_EXTRACTOR_PLUGINS`, `…_TRANSFORMS`, `…_GRAMMARS`, `…_SEMANTIC_PROVIDERS` or `…_PROVIDERS`.

The private `XDG_CACHE_HOME` gives a different socket path, so the proxies never see a user's own Gortex daemon, and nothing is read from or written to the user's `~/.gortex` or the repository.

**Not used:** `--private-notebook` (unknown flag in v0.64.14) and `--index` (writes `<repo>/.gortex/sidecar.sqlite*`; `--index` and `--watch` are also "deprecated and ignored"). Embedded mode (`mcp.allow_embedded: true`) was rejected: its session workspace stays unresolved in v0.64.14, so every graph query returns 0 results.

## Pins

`DysonGortexPins.Version` = `v0.64.14` (released 2026-12-15). Base URL `https://github.com/zzet/gortex/releases/download/v0.64.14/`. Verification is mandatory; nothing auto-updates.

| RID | Asset | Binary | SHA-256 | Size (bytes) | Support |
| --- | ----- | ------ | ------- | ------------ | ------- |
| win-x64 | `gortex_windows_amd64.zip` | `gortex.exe` | `672a1603d33d60ce7d11eba975b94721e4d81af1c3f73510a08c00d0c682c037` | 63,527,575 | Supported |
| win-arm64 | same amd64 zip | `gortex.exe` | same | same | Emulated ("Windows ARM64 runs the x64 build under emulation.") |
| osx-arm64 | `gortex_darwin_arm64.tar.gz` | `gortex` | `748ecf1ed46fc943c0d5216b77ae112d8b9064e5d5fdbb66555ad7da6006a523` | 61,686,452 | Supported |
| osx-x64 | `gortex_darwin_amd64.tar.gz` | `gortex` | `efdcb4859964580069402bec54de7ae98159762758f5874248ffbf4dfa222e61` | 66,015,270 | Supported |
| linux-x64 | `gortex_linux_amd64.tar.gz` | `gortex` | `b7afa946a6411108de6edcc61a614b93078d8aa1a891c6582d90a69b4e391ff9` | 64,980,937 | Unsupported ("Not available on Linux yet.") |
| linux-arm64 | `gortex_linux_arm64.tar.gz` | `gortex` | `a107140a50ef0e82834bca8764dc1edb61c00e8febfe884110846c12d60afdd4` | 60,907,109 | Unsupported |

An unsupported platform disables Install with the note. Linux rows exist so enabling Linux later is a support-flag flip (plus a Linux chmod test).

### Bumping the pin

1. Edit `DysonGortexPins.Version` and every `Assets` row (asset, SHA-256, size) from the release `checksums.txt`, cross-checked against the GitHub API `digest` field.
2. Re-check on the real binary what Dyson relies on: `daemon start` / `daemon stop`, `track --wait --wait-timeout` and its exit 75, `untrack`, `mcp --proxy --tools --tools-mode`, the env names above, the archive layout (single binary entry at the root), and the preset tool lists.
3. Run the pin tests (`DysonExtensionInstallerTests`) and the full `Harness.Tests`.
4. Update the table above. On the next start existing installs show "Update available"; the user clicks **Update**.

Cosign `.sig` / `.pem` and the SLSA provenance are not verified: the SHA-256 in Dyson's source is the trust anchor.

## Security

- **Download** (`DysonVerifiedDownload.DownloadAsync`): the URL must be HTTPS and start with the pinned release prefix, or the request is never sent. A redirect that leaves HTTPS is discarded. The body streams to `{dest}.part` while `IncrementalHash` (SHA-256) runs; an announced `Content-Length` must equal the pinned size, more bytes than the pinned size abort at once, and the final size must match exactly. Only on a size and hash match is `.part` moved into place; it is deleted on every failure and on cancel ("Install cancelled."). Free space of asset size + 512 MiB is checked first.
- **Extract** (`DysonExtensionInstaller.ExtractSingleBinary`): only the one entry named `gortex` / `gortex.exe` is written, to a path Dyson chooses; **the entry path is validated, never used** (relative, at most 2 segments, no `..`, not rooted, no `:`). Zip symlink entries and tar entries other than regular files (symlinks, hardlinks, devices) are rejected. A missing or duplicate binary is an error. The binary is capped at 512 MiB (`MaxBinaryBytes`), checked on the header and while copying. Other entries are ignored.
- **Finalize:** `chmod 0755` on Unix, best-effort removal of `com.apple.quarantine` on macOS, `install.json` stamp, then `Directory.Move` of the staging folder into `{version}` on the same volume; older version folders are deleted.
- **Launch:** absolute binary path, argument list, `UseShellExecute=false`, curated env (above), private XDG roots, no `GORTEX_ALLOW_LOCAL_*`.
- **Windows `cmd.exe` shim** (security M1): the MCP SDK starts stdio servers on Windows as `cmd.exe /c <command> …` without escaping, so a binary path containing a cmd metacharacter (from the profile path or `DYSON_DATA_ROOT`) could run something else. `DysonGortexSettings.CheckLaunchPath` (pure) refuses, on Windows, a binary path containing any of `& | < > ^ % ! " ( )`. Both the daemon start and the proxy's `PrepareAsync` check it, so the proxy is never connected; the error names the character and the path: "Gortex cannot run from a path containing '&'; move Dyson's data folder (…)." The daemon and the track/untrack children are started by Dyson directly (no shell).
- **Deletes** (`DysonSpeechInstaller.DeleteTree`, used for uninstall, staging and old version folders): never follows reparse points. A root that is itself a link is removed as a link only; nested junctions and symlinks are skipped during enumeration and the links themselves are deleted (non-recursive) before the recursive delete, so a link inside `{extensions}/gortex` can never delete the target's contents.
- **Orphan sweep** (`DysonExtensionProcessSweep`): at startup and on uninstall, a `gortex` process is killed (`Kill(entireProcessTree: true)`) only when its `MainModule` path is readable and lies under `{extensions}/gortex` (case-insensitive on Windows and macOS). An unreadable path is left alone: unlike `DysonCliProxyHost.KillOrphanProcesses`, it **never matches by process name alone**, so a user's own Gortex daemon or editor integration is never touched. Different app modes have different roots, so their sweeps never touch each other. No Windows job object is used (ponytail; the sweep is the backstop).
- **`ListCustomMcps`** adds only `source` and the extension-authored `note`; no config, command, URL, header, env, path or `LastError` is serialized.

### Tool-call guard

All enabled work directories share one Gortex daemon. Gortex's search tools are scoped to one repo, but its file tools are not: before the guard existed, a proxy for repo A could `read_file` repo B by relative or absolute path. With `allow_secrets: true` it got the contents unmasked.

`DysonCustomMcpHost.CallToolAsync` therefore runs `DysonExtensionToolCallGuard` (`Extensions/DysonExtensionToolCallGuard.cs`) on every call to a server that belongs to an extension. The guard runs before the call is forwarded. File servers are not affected.

The guard decides from the **arguments** and the tool's own `inputSchema` (from `tools/list`, stored per slot), not from tool names, so new Gortex tools need no code change.

- **Key allowlist** (security F3 H1-a). Gortex fuzzy-matches argument names it does not know: `pathh`, `p_ath`, `filePath`, `ｐath` (fullwidth), `pаth` (Cyrillic), `pa\u200Bth` (zero-width), `projectt`, `allowSecrets`, `allow-secrets` and `allow_secret` all reach the real key. So:
  - every key must be listed, ordinally, in the tool's `inputSchema.properties`, at the top level and in every nested object whose schema declares properties; any other key is rejected ("Argument 'pathh' is not in this tool's input schema, …");
  - a tool whose schema cannot be found or parsed fails closed ("This tool's input schema is unknown, …");
  - a nested object whose schema declares no properties (Gortex's `view`) gets the look-alike rule: a key is rejected when it is non-ASCII, or when its normalised form (NFKC, Unicode format / zero-width characters and whitespace removed, lower-cased, `_` and `-` dropped) equals, or is one edit (insert, delete, substitute, adjacent swap) away from, the normalised form of a guarded key (path keys, repo-scope keys, `allow_secrets`, `all_repos`).
- **Duplicate keys** (`{"path":"a","path":"repoB/x"}`) are rejected by name at any depth before parsing ("Argument 'path' appears more than once, …").

- **Paths.** The guard walks all objects and arrays (depth cap 32, node cap 10,000; over a cap, it fails closed). A value counts as a path in two cases:
  - its key is one of `path, paths, file, files, file_path, filepath, filename, dir, directory, root, target, source, from, to, glob, include, exclude, cwd, location, path_prefix, file_prefix, focus_file, focus_files` (matched on the normalised form, so a schema-listed `filePath` still counts). Path keys are fail-closed: a value that cannot be resolved is rejected;
  - it is any one-line string that looks like a path: rooted, a drive path, UNC or `\\?\`, a leading `~`, or one containing `..`, `/` or `\`. Under these other keys a value that cannot be resolved as a path (e.g. "see http://x/y", which makes `GetFullPath` throw on Windows) passes as free text, after the other-repo, rooted, UNC and `~` checks.

  How a path is checked:
  - Comma lists are checked part by part.
  - A glob is checked on its literal prefix.
  - Each path resolves against the work root. Links are resolved on the deepest existing ancestor (`DysonOpenFolder.RealPath`).
  - Containment uses `DysonOpenFolder.IsUnder`, case-insensitive on Windows and macOS.
  - **Any string, under any key**, whose first segment (after normalising `\` to `/`, up to the first `/` or `:`) equals another enabled repo's identifier is rejected: Gortex resolves `repoB/x` and node ids such as `repoB/x.go::Sym` against repo B. Identifiers compare **exactly** (ordinal), because Gortex tracks `x\app` and `y\App` as two repos (H1-b). A bare identifier (`repoB`) counts only under path keys; as free text it is just a word.
- **Repo scope.** The keys are `repo`, `repos`, `project`, `workspace`, `workspace_id`, `scope` and `ref` (including `query_project.project`, `save_scope.repos` and `set_active_project.project`). Only this work directory's identifier or its absolute root is accepted, and it is rewritten to the identifier. The identifier is the folder basename Gortex uses as the repo prefix. `scope` mode values such as `staged` or `all` pass through.
- **Stripped:** `allow_secrets` and `all_repos`, at any depth.
- **Rejection** returns an ordinary tool error that names the argument key, never its value: "Path is outside this work directory: argument 'path'." The call never reaches Gortex.
- **Output.** Absolute paths under other enabled work directories are replaced with `[outside this work directory]` (raw, JSON-escaped and forward-slash forms), and so are relative `otherId/...` prefixes and node ids (`otherId/x.go::Sym`) at a token boundary only: preceded by the start, whitespace, a quote, `(`, `[`, `,` or `:`. Identifiers compare exactly.
- **Same folder name.** Enabling a work directory whose folder basename equals an already-enabled one, ignoring case, is refused with an error naming both folders, in `DysonExtensionService.ApplyWorkdirChangesAsync` (stored enablement, minus disables in the same batch) and in `DysonGortexExtension.EnableForWorkdirAsync` (live pipeline). The work-directory modal shows it in its error line.
- **Untrack failure** (H1-d). When `gortex untrack` fails or times out while other work directories stay enabled, the daemon is restarted (`DysonGortexDaemon.RestartNowAsync`). On start it rewrites `config.yaml` from the live list, so the folder drops out instead of staying tracked but unguarded. When none is left, the daemon stops.

**Limits** (also in the `ponytail:` comments in the code):
- The guard trusts the server's own `tools/list` schema for the key allowlist. A key the schema lists but the guard does not classify is only checked by value shape.
- A bare file name with no separator under a path key resolves against this root only. A tool that resolved such a name against another repo would not be caught.
- Multi-line strings are not inspected as paths.
- Output redaction is lexical. False-positive ceiling: this repo's own text that mentions `otherId/…` at a token boundary is redacted too. Bare repo names, and other-repo paths without the repo prefix, are not recognised.
- The upgrade path is one daemon per work directory.

`read_file` is also in the default `toolsDeny`, but the guard does not depend on that. Other agent tools such as `get_file_summary`, `get_symbol_source` and `get_editing_context` take paths.

**Live probe (v0.64.14, two tracked repos):** cross-repo `read_file` by relative and absolute path, `get_file_summary`, `get_symbol_source` with `id: repoB/...`, and `repo:"repoB"` are all rejected by Dyson. `allow_secrets` is stripped. In-root reads and searches work.

**Live probe F3 (v0.64.14; repoA, repoB, `x\app`, `y\App` tracked; through `DysonCustomMcpHost` with `--tools readonly`):**
- **Rejected by Dyson:**
  - `ｐath`, `pаth`, `p_ath`, `pathh`, `filePath` and `pa\u200Bth` on `read_file`;
  - `projectt`, `ｐroject`, `prоject` and plain `project:"repoB"` on `query_project`;
  - `allowSecrets`, `allow-secrets`, `allow_secret` and `allow_sеcrets`;
  - `view.pathh`;
  - `get_symbol_source` `id: repoB/...`;
  - duplicate `path`;
  - `App/main.go` and `App/...::Sym` from `x\app`.
- **Still working:**
  - own `.env` read with `allow_secrets: true` returns the values masked;
  - in-root `read_file`, `search_symbols` and `query_project` for the repo itself;
  - free-text `search_text "see http://x/y"`.

## Costs (Windows 11 x64, v0.64.14)

- First cold `track` of the Dyson repo: about 3 min (188 s).
- Warm daemon restart: the persisted store reloads and search returns hits after about 4 s, with no re-index. Proxy `initialize`: about 0.15 s.
- Memory: about 1 GB or more of daemon RAM per medium repository while indexing, and about 0.7 GB or more of disk per repository for the store (the card shows this note). Measured: about 760 MB with 2 repos (Dyson plus a tiny one) and a store of about 1 GB on disk.
- The store schema migrates one-way from 44 to 50 in v0.64.14. The store is Dyson-private, so the user's `~/.gortex` store is never touched.
- Every enable, disable, Include↔Discover change and proxy reconnect changes affected sessions' tool lists, so their next request rebuilds the prompt cache. The work-directories modal warns with `DescribeImpact`.

## Cloud, remote and mobile

- **Cloud:** off. Nothing is registered, `DysonCustomMcpHostRegistry.ExtensionPipeline` stays null and hosts merge nothing. Gortex would otherwise run as the server operator against server paths.
- **Remote / mobile:** desktop-only. `DysonRemoteHub` has no extension methods and no contract change; Gortex tool calls reach phones as ordinary tool cards. [mobile/PARITY.md](../../mobile/PARITY.md) records the decision.
