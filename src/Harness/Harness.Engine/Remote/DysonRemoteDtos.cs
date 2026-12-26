using System.Text.Json.Nodes;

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

/// <summary>One image of <c>SendPromptWithImages</c> (C23). <see cref="DataBase64"/> is the raw image bytes, base64 (no data-URL prefix).</summary>
public sealed record PromptImageDto(string? FileName, string DataBase64);

/// <summary>
/// One selectable model (C24). <see cref="Efforts"/> are the slug's reasoning modes; <see cref="Effort"/> is the
/// session's current effort and only set on <see cref="SessionModelDto.Current"/>.
/// </summary>
public sealed record ModelOptionDto(
    string Slug,
    string Label,
    IReadOnlyList<string> Efforts,
    string? DefaultEffort,
    string? Effort);

/// <summary><c>GetSessionModel</c> / <c>SetSessionModel</c> result (C24).</summary>
public sealed record SessionModelDto(ModelOptionDto Current, IReadOnlyList<ModelOptionDto> Models);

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
    QuestionDto? Question,
    int? ImageCount = null,
    IReadOnlyList<string>? Comments = null,
    IReadOnlyList<TurnImageDto>? Images = null,
    IReadOnlyList<ToolCallDto>? ToolCalls = null,
    IReadOnlyList<InterimTextDto>? InterimTexts = null,
    IReadOnlyList<TurnActionDto>? Actions = null,
    JsonObject? A2ui = null,
    bool? QuestionEmbedded = null);

/// <summary>
/// <c>GetPipelineCard</c> result (C36): what a PipelineRun component draws, resolved on the PC. <see cref="Message"/> replaces
/// <see cref="Groups"/> when set; <see cref="IsActive"/> is true while a run or job is queued, waiting or running (poll again).
/// </summary>
public sealed record PipelineCardDto(string? Message, IReadOnlyList<PipelineGroupDto> Groups, bool IsActive);

/// <summary>One run (null for the trailing "not found" group) with its job rows and the count of job rows cut off (<see cref="HiddenJobs"/>).</summary>
public sealed record PipelineGroupDto(PipelineRunDto? Run, IReadOnlyList<PipelineJobDto> Jobs, int HiddenJobs);

/// <summary><see cref="StateClass"/> is the neutral/success/failure style name; <see cref="OpenFunc"/> is an <c>open_url:</c> func (https page) or omitted.</summary>
public sealed record PipelineRunDto(
    long RunId,
    string Header,
    string Title,
    string Meta,
    string StateLabel,
    string StateClass,
    bool IsRunning,
    bool IsActive,
    string? OpenFunc = null);

/// <summary><see cref="Message"/> set means a placeholder line ("Job 7 not found") and the other fields are empty.</summary>
public sealed record PipelineJobDto(
    long Id,
    string Name,
    string StateLabel,
    string StateClass,
    bool IsRunning,
    bool IsActive,
    string? Duration = null,
    string? OpenFunc = null,
    string? Message = null);

/// <summary><c>SubmitA2uiAction</c> result (C35).</summary>
public sealed record SubmitA2uiActionResultDto(bool Ok);

/// <summary>
/// One message action button of a root Meta turn (C28). <see cref="Label"/> is the button text, <see cref="Func"/> the func key,
/// <see cref="RunsOn"/> <c>phone</c> (a built-in the phone opens natively) or <c>pc</c> (everything else; shown disabled).
/// </summary>
public sealed record TurnActionDto(string Label, string Func, string RunsOn);

/// <summary><c>ListScratchFiles</c> item (C40) and <c>ScratchChanged</c> payload element: one Meta scratch file without its body. <see cref="Chars"/> is the body length.</summary>
public sealed record ScratchFileSummaryDto(long Id, string Title, DateTime UpdatedUtc, int Chars);

/// <summary>
/// <c>GetMetaHud</c> result and <c>MetaHudChanged</c> payload (C45): the Meta root's persistent HUD surface. <see cref="TurnId"/> is the
/// hosting turn (never in <c>GetConversation</c>); <see cref="Surface"/> is the C34 wire surface (<c>revision</c> drives auto-open).
/// A null result or payload means no HUD.
/// </summary>
public sealed record MetaHudDto(Guid TurnId, JsonObject Surface);

/// <summary><c>GetScratchFile</c> result (C29): one Meta scratch file with its markdown body.</summary>
public sealed record ScratchFileDto(long Id, string Title, string Markdown, DateTime UpdatedUtc);

/// <summary>
/// <c>GetWorkFile</c> result (C30). <see cref="Kind"/> is <c>zip</c>, <c>audio</c>, <c>video</c>, <c>pdf</c>, <c>image</c>, <c>binary</c>,
/// <c>markdown</c>, <c>text</c> or <c>tooLarge</c>. Text kinds carry the first 256 KiB inline; image/audio/video carry a
/// <see cref="MediaToken"/> for <c>GET /api/remote/media/{token}</c> (C32); images also carry <see cref="Etag"/> and the source size.
/// </summary>
public sealed record WorkFileDto(
    string RelativePath,
    string FileName,
    string Kind,
    string? ContentType,
    long Size,
    DateTime ModifiedUtc,
    string? Text = null,
    bool? TextTruncated = null,
    int? LineCount = null,
    string? MediaToken = null,
    string? Etag = null,
    int? Width = null,
    int? Height = null);

/// <summary><c>ListWorkDirectoryEntries</c> result (C31). <see cref="RelativePath"/> is "" for the work root, whose <see cref="Parent"/> is null.</summary>
public sealed record WorkDirectoryListingDto(
    string RelativePath,
    string? Parent,
    IReadOnlyList<WorkDirectoryEntryDto> Entries,
    bool Truncated);

/// <summary>One row of <see cref="WorkDirectoryListingDto"/>; <see cref="Size"/> is files only.</summary>
public sealed record WorkDirectoryEntryDto(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long? Size = null,
    DateTime? ModifiedUtc = null);

/// <summary>
/// One tool call of a classic (non-Meta-root) turn (C27). <see cref="Status"/> is the <see cref="DysonToolCallStatus"/> name.
/// <see cref="Round"/> is the 0-based model round. <see cref="IsError"/> and <see cref="Redacted"/> are true or omitted.
/// </summary>
public sealed record ToolCallDto(
    string CallId,
    string Name,
    int Stage,
    int Round,
    string Status,
    string? Summary = null,
    string? ResultPreview = null,
    bool? IsError = null,
    DateTime? StartedUtc = null,
    DateTime? CompletedUtc = null,
    bool? Redacted = null);

/// <summary>Assistant text written before or between tool rounds of a classic turn (C27), capped at 4,000 chars.</summary>
public sealed record InterimTextDto(int Round, string Text);

/// <summary><c>GetToolCall</c> result (C27): the <see cref="ToolCallDto"/> fields plus the raw arguments and result, each capped at 64 Ki chars.</summary>
public sealed record ToolCallDetailDto(
    string CallId,
    string Name,
    int Stage,
    int Round,
    string Status,
    string ArgumentsJson,
    string? Summary = null,
    string? ResultPreview = null,
    bool? IsError = null,
    DateTime? StartedUtc = null,
    DateTime? CompletedUtc = null,
    bool? Redacted = null,
    bool? ArgumentsTruncated = null,
    string? Result = null,
    bool? ResultTruncated = null,
    string? ArgumentsError = null);

/// <summary>One image attached to a user turn. <see cref="Url"/> is the presigned HTTPS GET URL while it is valid; null when the image has none (no file storage, or expired).</summary>
public sealed record TurnImageDto(string FileName, string? Url);

public sealed record QuestionDto(
    Guid Id,
    string Question,
    IReadOnlyList<string> Choices,
    bool MultiSelect,
    bool AllowCustomAnswer,
    QuestionAnswerDto? Answer);

public sealed record QuestionAnswerDto(IReadOnlyList<string> Selected, string? CustomText, DateTime AnsweredUtc);

/// <summary>C38: one open question card of a Meta root. <see cref="TurnId"/> is the card's turn (scroll target); <see cref="Message"/> is its full bubble text.</summary>
public sealed record PendingQuestionDto(Guid TurnId, string Message, DateTime PostedUtc, QuestionDto Question);

/// <summary>
/// C43: one row of the Meta root's pending-question index (the desktop Questions list), secure-data requests included.
/// <see cref="Kind"/> is <c>question</c> or <c>secureData</c>. A secureData row has no <see cref="Choices"/> and lists its
/// <see cref="SecureFields"/> (key and description only, never a value). <see cref="Message"/> is the full bubble text.
/// </summary>
public sealed record PendingUserQuestionDto(
    Guid TurnId,
    Guid QuestionId,
    string Kind,
    string Message,
    string Question,
    IReadOnlyList<string> Choices,
    bool MultiSelect,
    bool AllowCustomAnswer,
    DateTime PostedUtc,
    IReadOnlyList<SecureFieldDto>? SecureFields = null);

/// <summary>One masked field of a secureData <see cref="PendingUserQuestionDto"/>. Never a value.</summary>
public sealed record SecureFieldDto(string Key, string Description);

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

/// <summary>C41: one session todo. <see cref="Status"/> is the <see cref="DysonSessionTodoStatus"/> name.</summary>
public sealed record TodoDto(
    string TaskCode,
    string DisplayName,
    string Status,
    IReadOnlyList<string> Comments,
    DateTime UpdatedUtc);

/// <summary>Answer of <c>POST /api/remote/uploads</c>: the id to pass to <c>SendPromptWithUploads</c>.</summary>
public sealed record RemoteUploadDto(Guid UploadId, string FileName, long Size);
