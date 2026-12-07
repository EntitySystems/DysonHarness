namespace DysonHarness;

public sealed record DysonSubagentSpawnedEvent(
    Guid ParentPersistenceId,
    Guid ChildPersistenceId,
    int RuntimeId,
    string Title,
    string AgentMode) : IDysonMessageBusEvent;

public sealed record DysonSubagentStatusChangedEvent(
    Guid PersistenceId,
    Guid? ParentPersistenceId,
    int RuntimeId,
    DysonSessionStatus Status,
    bool IsRunning,
    string? Summary) : IDysonMessageBusEvent;

public sealed record DysonSubagentActivityChangedEvent(
    Guid PersistenceId,
    int RuntimeId,
    string Title,
    string? LatestTurnStepTitle,
    bool IsRunning) : IDysonMessageBusEvent;

/// <summary>Child SelectedProvider changed (immediate or pending pick applied). Not deduped.</summary>
public sealed record DysonSubagentModelChangedEvent(Guid PersistenceId, int RuntimeId) : IDysonMessageBusEvent;

/// <summary>A session's todo list changed (create/update/delete/restore/replace). Carries no rows; read DysonAgentSession.Todos.</summary>
public sealed record DysonSessionTodosChangedEvent(Guid PersistenceId, int RuntimeId) : IDysonMessageBusEvent;

/// <summary>
/// Remote Device Access state changed (pairing request created/decided/cancelled/collected, device revoked or
/// removed). Published on <see cref="DysonBusScopes.Subject"/>. <paramref name="RevokedDeviceIds"/> lists devices
/// whose open hub connections must be closed.
/// </summary>
public sealed record DysonRemoteAccessChangedEvent(
    string SubjectId,
    IReadOnlyList<Guid>? RevokedDeviceIds = null) : IDysonMessageBusEvent;

public sealed record DysonSessionTurnAddedEvent(
    Guid PersistenceId,
    Guid TurnId,
    DysonAgentTurnKind Kind) : IDysonMessageBusEvent;

/// <summary>
/// A root Meta Agent session added a visible chat bubble worth a background chime (see <see cref="DysonMetaChime"/>).
/// Published on <see cref="DysonBusScopes.Session"/> right after <see cref="DysonSessionTurnAddedEvent"/>, on the agent thread.
/// </summary>
public sealed record DysonMetaMessagePostedEvent(Guid PersistenceId, Guid TurnId) : IDysonMessageBusEvent;

/// <summary>Live outgoing-context count changed mid-turn (per request and per response). Limit 0 = Off.</summary>
public sealed record DysonSessionContextTokensChangedEvent(
    Guid PersistenceId,
    int Tokens,
    int Limit) : IDysonMessageBusEvent;

/// <summary>
/// A slug's <c>DefaultMaxTargetContextTokens</c> was saved (after normalize; null = cleared, inherit harness 200K).
/// Published on <see cref="DysonBusScopes.Wildcard"/>. Live sessions copy it; they are not interrupted.
/// </summary>
public sealed record DysonSlugDefaultMaxTargetContextChangedEvent(
    Guid SlugId, int? MaxTargetContextTokens) : IDysonMessageBusEvent;

/// <summary>Live context passed the effective limit; published at most once per turn.</summary>
public sealed record DysonSessionContextLimitReachedEvent(
    Guid PersistenceId,
    Guid TurnId,
    int Tokens,
    int Limit) : IDysonMessageBusEvent;

public sealed record DysonParentEventsChangedEvent(
    Guid PersistenceId,
    bool HasPendingAsk,
    bool HasPendingUserDialog) : IDysonMessageBusEvent;

public sealed record DysonHostStateChangedEvent(
    DysonHostChangeKind Kind,
    Guid? SessionId) : IDysonMessageBusEvent;

public sealed record DysonGitRepoChangedEvent(Guid WorkDirectoryId, string RepoRoot)
    : IDysonMessageBusEvent;

public sealed record DysonPlansChangedEvent(Guid WorkDirectoryId, long PlanId)
    : IDysonMessageBusEvent;

/// <summary>A work directory's pipeline snapshot changed. Carries no body; read <c>DysonVersionControlService.Snapshot</c>.</summary>
public sealed record DysonPipelinesChangedEvent(Guid WorkDirectoryId) : IDysonMessageBusEvent;

/// <summary>A ShellExecute call ran <c>gh</c> or <c>git</c> in this work directory (published on its work-dir scope).</summary>
public sealed record DysonShellVcsCommandRanEvent(Guid WorkDirectoryId) : IDysonMessageBusEvent;

/// <summary>A Meta scratch file was created, edited, deleted, or moved. Carries no body.</summary>
public sealed record DysonMetaScratchFilesChangedEvent(Guid WorkDirectoryId, long ScratchFileId)
    : IDysonMessageBusEvent;

/// <summary>
/// A <c>pending_user_questions</c> row was inserted or deleted for <paramref name="SessionId"/>.
/// Published on <see cref="DysonBusScopes.Session"/>. Carries no row; subscribers re-count.
/// </summary>
public sealed record DysonPendingUserQuestionsChangedEvent(Guid SessionId) : IDysonMessageBusEvent;

/// <summary>
/// A <c>file_changes</c> row <paramref name="ChangeId"/> was appended for root session <paramref name="RootSessionId"/>.
/// Published on <see cref="DysonBusScopes.Session"/> of the root, after the insert. Carries no diff; read the row by id.
/// </summary>
public sealed record DysonFileChangedEvent(Guid RootSessionId, ulong ChangeId) : IDysonMessageBusEvent;

/// <summary>Which end of a voice-sidecar pair a bus message is addressed to.</summary>
public enum DysonVoiceSidecarDirection
{
    ToSidecar,
    ToMeta,
}

/// <summary>
/// One text message between a root Meta session and its voice sidecar.
/// The handler only writes the event onto a per-target channel; delivery is ordered by the reader.
/// </summary>
public sealed record DysonVoiceSidecarMessageEvent(
    Guid FromSessionId,
    Guid ToSessionId,
    DysonVoiceSidecarDirection Direction,
    string Text) : IDysonMessageBusEvent;
