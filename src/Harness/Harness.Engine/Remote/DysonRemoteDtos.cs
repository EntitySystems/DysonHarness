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
