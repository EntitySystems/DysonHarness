# Subagent reports

Every `# Subagent report` turn delivered to a **root Meta Agent** session is also saved to the table `meta_subagent_reports` in the same EF Core SQLite DB as sessions and [scratch files](scratch.md). The newest 50 per root session are kept. The rows let the agent recover a report after context compaction or `DeleteMetaAgent`.

Contracts: `IDysonMetaSubagentReportRepository` in `Harness.Abstractions` (`Storage/`). Implementation: `DysonMetaSubagentReportRepository` in `Harness.LocalDb` (`DbSet<DysonMetaSubagentReportEntity> MetaSubagentReports`), registered with `AddScoped` in `DysonLocalDbServiceCollectionExtensions`. Runtime mirror: `DysonMetaSubagentReport {Id, Title, Report?, CreatedUtc}` (non-EF). Schema: migration `AddMetaSubagentReports`.

## Schema

### `meta_subagent_reports`

| Property | Notes |
| -------- | ----- |
| `Id` | `long` PK, SQLite autoincrement, never reused. The report `id` the tools use. Also the ordering key (newer = larger). |
| `SessionId` | Guid FK to `sessions.Id`, `OnDelete(Cascade)`. The **root Meta Agent** session `PersistenceId`. |
| `SubjectId` | Owner subject. Every lookup filters `Id`, `SessionId` and `SubjectId`. |
| `Title` | Required, at most 200 characters. `{child title or (untitled)} · #{subagentId} · {outcome}` (`DysonSubagentReportPrompt.BuildStoredTitle`). |
| `Report` | Required. The full `# Subagent report` block exactly as delivered (`FormatReportBlock`). No size cap beyond the 50-row trim. |
| `CreatedUtc` | UTC through the existing global converters. |

Indexes: `(SessionId, Id)` and `(SubjectId, SessionId)`.

## Cap and trim

`IDysonMetaSubagentReportRepository.MaxReportsPerSession` is **50**. `AddAsync` runs one transaction: check the session belongs to the subject, insert the row, then `ExecuteDeleteAsync` every row of that session below the 50th newest `Id`. Insert and trim commit together, so a failure leaves neither half. Trim is per session; other sessions are untouched. Deleting the session cascades its rows.

## `IDysonMetaSubagentReportRepository`

```csharp
const int MaxReportsPerSession = 50;
Task<Result<long, string>> AddAsync(Guid sessionId, string title, string report, …);
Task<Result<IReadOnlyList<DysonMetaSubagentReport>, string>> ListAsync(Guid sessionId, …);   // newest first, Report null
Task<Result<DysonMetaSubagentReport, string>> GetAsync(long id, Guid sessionId, …);          // full Report
Task<VoidResult<string>> DeleteAsync(long id, Guid sessionId, …);                            // hard delete
```

Error strings:

| Condition | Error |
| --------- | ----- |
| empty session id | `Session id is required.` |
| blank report | `Report is required.` |
| session missing or not owned | `Session '{id}' not found.` |
| `id <= 0` | `Subagent report id must be a positive integer.` |
| row missing | `Subagent report '{id}' not found.` |
| other exceptions | `Failed to {verb} subagent report: {message}` |

Errors are Results, never thrown. SQLite busy/locked contention is retried by `DysonDbAccessor`.

## Where it is recorded

`DysonAgentSession.RecordSubagentReportAsync` (protected) is called from `OpenAiCompatibleAgentSession.PromptSubagentReportProcessingAsync(interrupt, title, ct)` right after `MarkChildReportDelivered` and before the turn is created, and from `DemoDysonAgentSession`. It does nothing unless `Config.MetaSubagentReports` is set, the session has no `Parent`, `PersistenceId` is not empty, and `Mode == MetaAgent`. A store failure (error Result or exception other than cancellation) is logged as `Subagent report not stored: {error}` and never blocks delivery. The `string instruction` overload does not store.

## Engine tools

`ListSubagentReports`, `ReadSubagentReport` (`id`), and `DeleteSubagentReport` (`id`) are on the **root Meta Agent only**: added in `DysonMetaAgentTools.ApplyAllowlist` (`CreateSubagentReportTools()`), not in `ApplyDroneAllowlist`, not on the default catalog. Handlers live in `DysonWorkspaceToolExecutor.SubagentReports.cs` and also gate on Mode MetaAgent and no parent (`{Tool} is only available to the root Meta Agent.`). `ReadSubagentReport` returns the full block with no content clip. Messages when unavailable: `Subagent reports are not available in this session (no database).` and `Session is not persisted; no subagent reports.` The repository is `DysonAgentSessionConfig.MetaSubagentReports`, wired in `DysonUiHost` and `DysonUiAgentSessionRuntimeConfigBuilder`.

Behaviour: [meta-agent.md §Subagent reports](../engine/meta-agent.md#subagent-reports).
