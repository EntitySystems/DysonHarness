namespace DysonHarness;

// Remote access wire DTOs (API v1, docs/remote contract). System.Text.Json camelCase; timestamps are UTC DateTime (ISO-8601 Z).

/// <summary>Hub <c>GetServerInfo()</c> result.</summary>
public sealed record ServerInfo(string Id, string Name, string Ver, int Api);

public sealed record WorkDirectoryDto(Guid Id, string Name, string Path, DateTime LastOpenedUtc);

public sealed record SessionDto(
    Guid Id,
    string? Title,
    string AgentMode,
    string Status,
    bool IsMetaAgent,
    bool IsBusy,
    int QueuedCount,
    DateTime LastActivityUtc);

public sealed record ConversationDto(IReadOnlyList<TurnDto> Turns, bool HasMore);

public sealed record SendPromptResultDto(Guid TurnId, bool Queued, string? ClientMessageId);

public sealed record SessionStatusDto(string Status, bool IsBusy, int QueuedCount);

/// <summary>Full snapshot of one turn. <see cref="Kind"/> is the <see cref="DysonAgentTurnKind"/> name.</summary>
public sealed record TurnDto(
    Guid Id,
    string Kind,
    string? Instruction,
    string? AssistantText,
    string? Title,
    DateTime StartedUtc,
    DateTime? CompletedUtc,
    int ToolCallCount,
    string? ClientMessageId,
    QuestionDto? Question);

public sealed record QuestionDto(
    Guid Id,
    string Question,
    IReadOnlyList<string> Choices,
    bool MultiSelect,
    bool AllowCustomAnswer,
    QuestionAnswerDto? Answer);

public sealed record QuestionAnswerDto(IReadOnlyList<string> Selected, string? CustomText, DateTime AnsweredUtc);

/// <summary>
/// One agent of a Meta root's tree. <see cref="Status"/> is the <see cref="DysonSessionStatus"/> name;
/// <see cref="ModelLabel"/>, <see cref="Activity"/> and the todo counts exist only for live nodes.
/// </summary>
public sealed record AgentNodeDto(
    Guid Id,
    int SubagentId,
    string AgentMode,
    string? Title,
    string Status,
    bool IsRunning,
    string? ModelLabel,
    string? Activity,
    int? TodoDone,
    int? TodoTotal,
    IReadOnlyList<AgentNodeDto> Children);

/// <summary>Meta panel agents snapshot: top level newest first, children ascending.</summary>
public sealed record MetaAgentsDto(IReadOnlyList<AgentNodeDto> Agents);

/// <summary><see cref="Status"/> is the <see cref="DysonPlanStatus"/> name.</summary>
public sealed record PlanDto(
    long Id,
    string Title,
    string Status,
    DateTime UpdatedUtc,
    DateTime? ArchivedUtc,
    Guid? BuildAgentId);

/// <summary><see cref="PlanDto"/> fields plus the plan body.</summary>
public sealed record PlanDetailDto(
    long Id,
    string Title,
    string Status,
    DateTime UpdatedUtc,
    DateTime? ArchivedUtc,
    Guid? BuildAgentId,
    string Markdown);
